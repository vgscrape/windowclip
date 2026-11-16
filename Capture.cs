using System.Diagnostics;
using System.Globalization;

namespace WindowClip;

/// <summary>A window, or a whole monitor when <see cref="Monitor"/> is set.</summary>
public sealed record CaptureTarget(IntPtr Hwnd, IntPtr Monitor, uint Pid, string Name, string Title, Rectangle WorkArea)
{
    public bool IsScreen => Monitor != 0;
    public string Key => IsScreen ? $"screen-{Monitor.ToInt64()}" : $"window-{Hwnd.ToInt64()}";

    public static CaptureTarget FromWindow(IntPtr hwnd)
    {
        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        string exe;
        try { using var p = Process.GetProcessById((int)pid); exe = p.ProcessName; }
        catch (ArgumentException) { exe = "window"; } // process exited while we looked
        return new CaptureTarget(hwnd, 0, pid, exe, Native.WindowTitle(hwnd), Screen.FromHandle(hwnd).WorkingArea);
    }

    public static CaptureTarget FromMonitor(IntPtr hmonitor)
    {
        var screens = Screen.AllScreens;
        int i = Array.FindIndex(screens, sc => Native.MonitorAt(Center(sc.Bounds)) == hmonitor);
        if (i < 0) throw new InvalidOperationException("That monitor is no longer connected");
        var b = screens[i].Bounds;
        return new CaptureTarget(0, hmonitor, 0, $"Screen {i + 1}", $"{b.Width}×{b.Height}{(screens[i].Primary ? ", main display" : "")}", screens[i].WorkingArea);
    }

    static Point Center(Rectangle r) => new(r.X + r.Width / 2, r.Y + r.Height / 2);

    /// <summary>2026-11-12_00-31-07_brave: sorts by time in Explorer, and the app name says what it was.</summary>
    public string FileStem(DateTime at)
    {
        string safe = string.Concat(Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c == ' ' ? '-' : c));
        return $"{at:yyyy-MM-dd_HH-mm-ss}_{safe}";
    }

    /// <summary>Windows.Graphics.Capture delivers a frame only when something redraws. Covered Chromium and Electron apps stop redrawing entirely.</summary>
    public string NoFramesMessage => IsScreen
        ? $"{Name} hasn't sent a frame. Nothing on it has redrawn since capture started."
        : $"{Name} hasn't sent a frame. Windows only captures a window when it redraws, and browsers and Electron apps stop drawing while they are covered or minimised.";
}

static class Paths
{
    public static string Work => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WindowClip");
    public static string Log => Path.Combine(Work, "log.txt");

    public static void Write(string line)
    {
        Directory.CreateDirectory(Work);
        lock (typeof(Paths)) File.AppendAllText(Log, $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}");
    }
}

/// <summary>
/// Records until stopped, with no length limit. Video goes to MPEG-TS while live: every packet reaches disk as it is encoded, so a
/// killed ffmpeg (a window that stops painting never lets it finish) loses nothing. Matroska held the open cluster in memory and an
/// .mp4 is unreadable without its closing index. Each audio source goes to its own raw file. Finishing joins them into one MP4.
/// </summary>
sealed class Recording
{
    public CaptureTarget Target { get; }
    public DateTime StartedAt { get; } = DateTime.Now;
    public IReadOnlyList<string> AudioFailures => _audio.Failures;
    public IReadOnlyList<AudioKind> AudioKinds => _audio.Tracks.Select(t => t.Kind).ToList();
    public bool MicSilent => _audio.MicSilent;
    /// <summary>Raised on the ffmpeg thread when ffmpeg exits without being asked (usually the window closed).</summary>
    public event Action<Recording>? ExitedOnItsOwn;

    readonly string _id = DateTime.Now.Ticks.ToString(CultureInfo.InvariantCulture);
    readonly Dictionary<AudioKind, string> _rawPaths = [];
    AudioRig _audio = null!;
    LiveFfmpeg _ff = null!;
    string _live = "";
    bool _stopping;

    Recording(CaptureTarget target) => Target = target;

    public static async Task<Recording> StartAsync(CaptureTarget target, Settings s)
    {
        var r = new Recording(target);
        Directory.CreateDirectory(Paths.Work);
        // Audio starts first so its timeline (anchored at start) always covers the video's first frame.
        r._audio = await AudioRig.StartAsync(target, s, (kind, _) =>
        {
            string path = Path.Combine(Paths.Work, $"rec-{r._id}-{kind}.raw");
            r._rawPaths[kind] = path;
            return new RawFileSink(path);
        });
        r._live = Path.Combine(Paths.Work, $"rec-{r._id}.ts");
        r._ff = Ffmpeg.StartLive([.. Ffmpeg.SourceArgs(target, s), .. Ffmpeg.LiveEncodeArgs(s), r._live],
            line => Paths.Write($"[rec {target.Name}] {line}"));
        r._ff.Exited += () => { if (!r._stopping) r.ExitedOnItsOwn?.Invoke(r); };
        return r;
    }

    public TimeSpan Elapsed => DateTime.Now - StartedAt;
    public bool GotFrames => _ff.FirstFrameTicks != 0;

    /// <summary>Stops and writes the MP4. Video is copied, not re-encoded; only audio is encoded, at about 100x real time.</summary>
    public async Task<string> FinishAsync(string outDir)
    {
        // ffmpeg goes on encoding for about 0.5 s between the stop press and exiting; that tail is after you meant to stop
        // (often you have already switched windows), so the file is cut at this moment.
        long stopTicks = Stopwatch.GetTimestamp();
        _stopping = true;
        long first = _ff.FirstFrameTicks;
        string how = await _ff.StopAsync(Target.IsScreen ? null : () => Native.Repaint(Target.Hwnd));
        Paths.Write($"[rec {Target.Name}] {how} after {_ff.FramesIn} captured frames, ts {(File.Exists(_live) ? new FileInfo(_live).Length : -1)} bytes");
        await _audio.DisposeAsync();
        try
        {
            if (first == 0) throw new InvalidOperationException(Target.NoFramesMessage);
            Directory.CreateDirectory(outDir);
            string mp4 = Path.Combine(outDir, Target.FileStem(StartedAt) + ".mp4");
            string[] upToStop = ["-t", ((stopTicks - first) / (double)Stopwatch.Frequency).ToString("0.###", CultureInfo.InvariantCulture)];
            if (_audio.Tracks.Count == 0)
            {
                await Ffmpeg.RunAsync(["-i", _live, "-c", "copy", .. upToStop, "-movflags", "+faststart", mp4]);
                return mp4;
            }
            // The raw audio starts at the rig's anchor; the video starts at its first frame, a moment later.
            double skip = (first - _audio.AnchorTicks) / (double)Stopwatch.Frequency;
            var (inputs, map) = AudioRig.MuxArgs(_audio.Tracks.Select(t => (t, _rawPaths[t.Kind], skip)).ToList());
            await Ffmpeg.RunAsync(["-i", _live, .. inputs, .. map, "-shortest", .. upToStop, "-movflags", "+faststart", mp4]);
            return mp4;
        }
        finally
        {
            if (File.Exists(_live)) File.Delete(_live);
            foreach (var p in _rawPaths.Values) if (File.Exists(p)) File.Delete(p);
        }
    }
}

/// <summary>
/// Keeps the last N seconds on disk: video as a ring of 2-second MPEG-TS chunks that ffmpeg overwrites in place, audio as ring files.
/// Raw frames would need about 14 GB for 30 s of 1440p60; encoded chunks need about 15 MB (130 MB for a busy game).
/// </summary>
sealed class ReplayBuffer
{
    const int ChunkSec = 2;

    public CaptureTarget Target { get; }
    public int ClipSeconds { get; }
    public IReadOnlyList<string> AudioFailures => _audio.Failures;
    public IReadOnlyList<AudioKind> AudioKinds => _audio.Tracks.Select(t => t.Kind).ToList();
    public bool MicSilent => _audio.MicSilent;
    public event Action<ReplayBuffer>? ExitedOnItsOwn;

    readonly string _dir;
    AudioRig _audio = null!;
    LiveFfmpeg _ff = null!;
    bool _stopping;

    ReplayBuffer(CaptureTarget target, Settings s)
    {
        Target = target;
        ClipSeconds = s.ClipSeconds;
        _dir = Path.Combine(Paths.Work, "buffer", target.Key);
    }

    string ListPath => Path.Combine(_dir, "chunks.csv");

    public static async Task<ReplayBuffer> StartAsync(CaptureTarget target, Settings s)
    {
        var b = new ReplayBuffer(target, s);
        if (Directory.Exists(b._dir)) Directory.Delete(b._dir, true);
        Directory.CreateDirectory(b._dir);
        // Two spare slots: the chunk being written is partial, and a save copies while ffmpeg keeps writing.
        int wrap = (int)Math.Ceiling(b.ClipSeconds / (double)ChunkSec) + 2;
        double audioSec = wrap * ChunkSec + 10;
        b._audio = await AudioRig.StartAsync(target, s, (kind, f) =>
            new RingFileSink(Path.Combine(b._dir, $"audio-{kind}.raw"), (long)(audioSec * f.SampleRate) * f.BlockAlign));
        // The chunk list gives each chunk's start in seconds since the first frame, which is how a save finds its audio.
        // A size limit makes ffmpeg rewrite the whole file each chunk, so it is never stuck in a write buffer.
        b._ff = Ffmpeg.StartLive(
            [.. Ffmpeg.SourceArgs(target, s), .. Ffmpeg.LiveEncodeArgs(s),
             "-f", "segment", "-segment_time", ChunkSec.ToString(), "-segment_wrap", wrap.ToString(), "-reset_timestamps", "1",
             "-segment_list", b.ListPath, "-segment_list_type", "csv", "-segment_list_size", wrap.ToString(),
             Path.Combine(b._dir, "chunk%03d.ts")],
            line => Paths.Write($"[buf {target.Name}] {line}"));
        b._ff.Exited += () => { if (!b._stopping) b.ExitedOnItsOwn?.Invoke(b); };
        return b;
    }

    public bool Running => !_ff.HasExited;
    public bool GotFrames => _ff.FirstFrameTicks != 0;

    /// <summary>Saves the newest chunks covering the clip length (up to one chunk more), with matching audio, as an MP4. The buffer keeps running.</summary>
    public async Task<string> SaveAsync(string outDir)
    {
        long first = _ff.FirstFrameTicks;
        if (first == 0) throw new InvalidOperationException(Target.NoFramesMessage);
        var chunks = new DirectoryInfo(_dir).GetFiles("chunk*.ts")
            .Where(f => f.Length > 0)
            .OrderBy(f => f.LastWriteTimeUtc)
            .TakeLast(ClipSeconds / ChunkSec + 1) // the newest chunk is still being written, so it holds 0-2 s
            .ToList();
        if (chunks.Count == 0) throw new InvalidOperationException($"The {Target.Name} buffer started under {ChunkSec} s ago; nothing is on disk yet.");

        // Copy first: ffmpeg will overwrite the oldest slot while we are still joining.
        string snap = Path.Combine(_dir, "save-" + DateTime.Now.Ticks);
        Directory.CreateDirectory(snap);
        try
        {
            var lines = new List<string>();
            foreach (var c in chunks)
            {
                string dst = Path.Combine(snap, c.Name);
                await using (var src = new FileStream(c.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                await using (var dstStream = File.Create(dst))
                    await src.CopyToAsync(dstStream);
                lines.Add($"file '{dst.Replace('\\', '/').Replace("'", "'\\''")}'");
            }
            double clipStartSec = ChunkStartSec(chunks[0].Name);

            string list = Path.Combine(snap, "list.txt");
            await File.WriteAllLinesAsync(list, lines);
            Directory.CreateDirectory(outDir);
            string mp4 = Path.Combine(outDir, Target.FileStem(DateTime.Now) + ".mp4");
            if (_audio.Tracks.Count == 0)
            {
                await Ffmpeg.RunAsync(["-f", "concat", "-safe", "0", "-i", list, "-c", "copy", "-movflags", "+faststart", mp4]);
                return mp4;
            }

            string video = Path.Combine(snap, "video.mp4");
            await Ffmpeg.RunAsync(["-f", "concat", "-safe", "0", "-i", list, "-c", "copy", video]);
            double videoSec = await Ffmpeg.DurationSecAsync(video);
            double fromAnchorSec = (first - _audio.AnchorTicks) / (double)Stopwatch.Frequency + clipStartSec;
            var parts = new List<(AudioTrack, string, double)>();
            foreach (var t in _audio.Tracks)
            {
                string raw = Path.Combine(snap, $"{t.Kind}.raw");
                ((RingFileSink)t.Sink).CopyRange(t.BytesAt(fromAnchorSec), t.BytesAt(videoSec), raw);
                parts.Add((t, raw, 0));
            }
            var (inputs, map) = AudioRig.MuxArgs(parts);
            await Ffmpeg.RunAsync(["-i", video, .. inputs, .. map, "-shortest", "-movflags", "+faststart", mp4]);
            return mp4;
        }
        finally { Directory.Delete(snap, true); }
    }

    /// <summary>Start of a chunk, in seconds since the first frame. The chunk being written is not listed yet; it starts where the last listed one ended.</summary>
    double ChunkStartSec(string name)
    {
        string[] rows = [];
        for (int attempt = 0; ; attempt++)
        {
            // ffmpeg rewrites this file every 2 s; a read can land mid-rewrite.
            try { rows = File.ReadAllLines(ListPath); if (rows.Length > 0) break; }
            catch (IOException) when (attempt < 5) { }
            catch (FileNotFoundException) { break; }
            if (attempt >= 5) break;
            Thread.Sleep(20);
        }
        double lastEnd = 0;
        foreach (var row in rows)
        {
            var cols = row.Split(',');
            if (cols.Length < 3) continue;
            double start = double.Parse(cols[1], CultureInfo.InvariantCulture), end = double.Parse(cols[2], CultureInfo.InvariantCulture);
            if (cols[0] == name) return start;
            lastEnd = Math.Max(lastEnd, end);
        }
        return lastEnd;
    }

    public async Task StopAsync()
    {
        _stopping = true;
        await _ff.StopAsync();
        await _audio.DisposeAsync();
        Directory.Delete(_dir, true);
    }
}
