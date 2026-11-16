using System.Diagnostics;
using System.Globalization;

namespace WindowClip;

static class Ffmpeg
{
    public static string Exe { get; private set; } = "";
    public static string ProbeExe { get; private set; } = "";
    public static string Encoder { get; private set; } = "";
    // Never closed: the handle closing at process exit is what kills the live captures.
    static readonly Lazy<IntPtr> Job = new(Native.CreateKillOnCloseJob);

    public static void Init(Settings s)
    {
        string dir = s.FfmpegDir.Length > 0 ? s.FfmpegDir : FindOnPath("ffmpeg.exe")
            ?? throw new FileNotFoundException("ffmpeg.exe is not on PATH. Install FFmpeg 8 or newer (winget install Gyan.FFmpeg) or set FfmpegDir in " + Settings.FilePath);
        Exe = Path.Combine(dir, "ffmpeg.exe");
        ProbeExe = Path.Combine(dir, "ffprobe.exe");
        if (!File.Exists(Exe) || !File.Exists(ProbeExe)) throw new FileNotFoundException($"ffmpeg.exe and ffprobe.exe must both be in {dir}");

        // gfxcapture (Windows.Graphics.Capture) arrived in FFmpeg 8.0. Older builds only have gdigrab, which records black for GPU-drawn windows.
        if (!RunSync("-hide_banner -filters").Contains(" gfxcapture "))
            throw new NotSupportedException($"{Exe} has no gfxcapture filter. WindowClip needs FFmpeg 8.0 or newer.");

        Encoder = s.Encoder != "auto" ? s.Encoder
            : new[] { "h264_amf", "h264_nvenc", "h264_qsv" }.FirstOrDefault(EncoderOpens) ?? "libx264";
    }

    static string? FindOnPath(string file) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(d => File.Exists(Path.Combine(d.Trim(), file)))?.Trim();

    // Listing an encoder only means it was compiled in; it opens only if this machine has the matching GPU and driver.
    static bool EncoderOpens(string enc)
    {
        using var p = Process.Start(Info(["-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=black:s=256x256:d=0.2", "-c:v", enc, "-f", "null", "-"]))!;
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode == 0;
    }

    /// <summary>Live encode settings. An IDR frame every 2 s is what lets the replay buffer cut exact 2 s chunks.</summary>
    public static string[] LiveEncodeArgs(Settings s)
    {
        string q = s.CaptureQp.ToString(CultureInfo.InvariantCulture), q2 = (s.CaptureQp + 2).ToString(CultureInfo.InvariantCulture);
        string[] rc = Encoder switch
        {
            // -latency 1: without it AMF held frames back in its lookahead, and a killed capture lost them (5 of 7 s in testing).
            // -vbaq 0: AMF turns it off under cqp anyway, and says so as a warning on every capture.
            "h264_amf" => ["-rc", "cqp", "-qp_i", q, "-qp_p", q2, "-latency", "1", "-vbaq", "0"],
            "h264_nvenc" => ["-rc", "constqp", "-qp", q],
            "h264_qsv" => ["-global_quality", q],
            _ => ["-preset", "veryfast", "-crf", q],
        };
        // -flush_packets 1: write every packet as it comes rather than in 32 KB blocks, so a killed capture keeps everything up to that moment.
        // Keyframes by clock, not frame count: a window that paints slowly still gets one every 2 s, which is where buffer chunks cut.
        // The IDR switch is spelt forced_idr on AMF and QSV, forced-idr on NVENC and x264.
        string idr = Encoder is "h264_amf" or "h264_qsv" ? "-forced_idr" : "-forced-idr";
        return ["-c:v", Encoder, .. rc, "-force_key_frames", "expr:gte(t,n_forced*2)", idr, "1", "-flush_packets", "1"];
    }

    /// <summary>
    /// Windows.Graphics.Capture source for a window or a whole monitor. Frames only arrive when something repaints, so fps= pads to a
    /// constant rate: players and editors expect it, and it keeps keyframes (and buffer chunks) on a fixed clock.
    /// Frames are copied to system memory and converted there: 0.5-0.7 of a core at 1440p60. GPU-only routes were measured and fail in
    /// FFmpeg N-126374: AMF rejects gfxcapture's textures (SubmitInput error 18), scale_d3d11 cannot create its NV12 texture
    /// (E_INVALIDARG, also with its own video device), and hwmap to AMF is not implemented. Handing AMF downloaded BGRA halves the CPU
    /// but its colour conversion is wrong (26 dB PSNR against SMPTE bars, 47 dB for this path), so it stays on swscale.
    /// gfxcapture timestamps count from its own first frame, so showinfo prints each captured frame as it arrives and
    /// <see cref="LiveFfmpeg.FirstFrameTicks"/> notes when frame 0 did: the only link between the video's t=0 and the audio clock.
    /// The crop takes a window to multiples of 16, centred, so at most 8 px go from each edge: h264_amf gave a 946 px wide window a
    /// green right-hand column in Brave (see <see cref="Exporter.Align"/>).
    /// It runs inline at up to CaptureFps short lines a second. A split branch that kept only frame 0 stalled the encoder
    /// (select) or ended the whole capture (trim) in FFmpeg 8.
    /// </summary>
    public static string[] SourceArgs(CaptureTarget t, Settings s)
    {
        string what = t.IsScreen ? $"hmonitor={t.Monitor.ToInt64()}" : $"hwnd={t.Hwnd.ToInt64()}";
        return ["-filter_complex",
            $"gfxcapture={what}:max_framerate={s.CaptureFps}:capture_cursor={(s.CaptureCursor ? 1 : 0)}:width=-2:height=-2," +
            $"showinfo=checksum=0,hwdownload,format=bgra,crop=trunc(iw/{Exporter.Align})*{Exporter.Align}:trunc(ih/{Exporter.Align})*{Exporter.Align},fps={s.CaptureFps},format=nv12[video]",
            "-map", "[video]"];
    }

    public static ProcessStartInfo Info(IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(Exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    public static LiveFfmpeg StartLive(IEnumerable<string> args, Action<string> onStderr) => new(args, onStderr);

    public static async Task RunAsync(IEnumerable<string> args)
    {
        using var p = Process.Start(Info(["-hide_banner", "-loglevel", "error", "-y", "-nostdin", .. args]))!;
        var err = p.StandardError.ReadToEndAsync();
        _ = p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        if (p.ExitCode != 0) throw new InvalidOperationException($"ffmpeg failed ({p.ExitCode}): {Tail(await err)}");
    }

    static string RunSync(string args)
    {
        using var p = Process.Start(new ProcessStartInfo(Exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        var err = p.StandardError.ReadToEndAsync();
        string output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return output + err.Result;
    }

    public static async Task<double> DurationSecAsync(string file)
    {
        var psi = new ProcessStartInfo(ProbeExe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", file }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        string text = await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        return double.Parse(text.Trim(), CultureInfo.InvariantCulture);
    }

    static string Tail(string s) => s.Length <= 600 ? s.Trim() : s[^600..].Trim();

    // Output-reading runs for the probes, which measure files rather than make them.
    public static async Task<byte[]> StdoutBytesAsync(IEnumerable<string> args)
    {
        using var p = Process.Start(Info(["-hide_banner", "-loglevel", "error", "-nostdin", .. args]))!;
        var err = p.StandardError.ReadToEndAsync();
        using var ms = new MemoryStream();
        await p.StandardOutput.BaseStream.CopyToAsync(ms);
        await p.WaitForExitAsync();
        if (p.ExitCode != 0) throw new InvalidOperationException($"ffmpeg failed ({p.ExitCode}): {Tail(await err)}");
        return ms.ToArray();
    }

    public static async Task<string> StdoutAsync(IEnumerable<string> args) => System.Text.Encoding.UTF8.GetString(await StdoutBytesAsync(args));

    /// <summary>Info-level stderr, where analysis filters such as volumedetect print their results.</summary>
    public static async Task<string> StderrAsync(IEnumerable<string> args)
    {
        using var p = Process.Start(Info(["-hide_banner", "-nostdin", .. args]))!;
        _ = p.StandardOutput.ReadToEndAsync();
        string err = await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return err;
    }

    public static async Task<string> ProbeAsync(IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(ProbeExe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        _ = p.StandardError.ReadToEndAsync();
        string text = await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        return text;
    }

    internal static void TieToApp(Process p)
    {
        if (!Native.AssignProcessToJobObject(Job.Value, p.Handle)) { p.Kill(); throw new InvalidOperationException("Could not tie ffmpeg's lifetime to WindowClip"); }
    }
}

/// <summary>A long-running capture ffmpeg that reports when its first video frame arrived.</summary>
sealed class LiveFfmpeg
{
    readonly Process _p;
    long _firstFrameTicks, _framesIn;

    /// <summary>Frames the window actually delivered (before padding to a constant rate).</summary>
    public long FramesIn => Interlocked.Read(ref _framesIn);

    public event Action? Exited;

    public LiveFfmpeg(IEnumerable<string> args, Action<string> onProblem)
    {
        // level+info: the showinfo line is info level. Every line carries its level, so only warnings and errors reach the log.
        _p = new Process
        {
            StartInfo = Ffmpeg.Info(["-hide_banner", "-loglevel", "level+info", "-nostats", "-y", .. args]),
            EnableRaisingEvents = true,
        };
        _p.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not { } line) return;
            if (line.Contains("Parsed_showinfo", StringComparison.Ordinal))
            {
                if (!line.Contains(" n:", StringComparison.Ordinal)) return; // showinfo's config and colour lines
                Interlocked.Increment(ref _framesIn);
                if (_firstFrameTicks == 0 && line.Contains(" n:   0 ", StringComparison.Ordinal))
                    Interlocked.CompareExchange(ref _firstFrameTicks, Stopwatch.GetTimestamp(), 0);
            }
            else if (line.Contains("[warning]", StringComparison.Ordinal) || line.Contains("[error]", StringComparison.Ordinal) || line.Contains("[fatal]", StringComparison.Ordinal))
                onProblem(line);
        };
        _p.Exited += (_, _) => Exited?.Invoke();
        _p.Start();
        Ffmpeg.TieToApp(_p);
        // Both pipes are drained continuously; a full pipe would stall the encoder.
        _p.BeginErrorReadLine();
        _p.BeginOutputReadLine();
    }

    /// <summary>Stopwatch ticks when the first frame reached ffmpeg (video t = 0), or 0 if none has. Accurate to the few ms the stderr line takes.</summary>
    public long FirstFrameTicks => Interlocked.Read(ref _firstFrameTicks);
    public bool HasExited => _p.HasExited;

    /// <summary>
    /// Asks ffmpeg to finish cleanly (the 'q' key) so the file gets its index written.
    /// ffmpeg only reads keys once a first frame has arrived, and only finishes after one more frame comes through
    /// (a still window sends none), so <paramref name="nudge"/> asks for a repaint and a kill follows after 3 s.
    /// Live outputs use -flush_packets 1, so a kill loses nothing already captured.
    /// </summary>
    /// <returns>How it ended, for the log: "exited", "stopped", "killed" (no frame came to let it finish), or "never started".</returns>
    public async Task<string> StopAsync(Action? nudge = null)
    {
        if (_p.HasExited) return "exited";
        if (FirstFrameTicks == 0) { _p.Kill(); await _p.WaitForExitAsync(); return "never started"; }
        try { await _p.StandardInput.WriteAsync('q'); await _p.StandardInput.FlushAsync(); }
        catch (IOException) { /* exited between the check and the write */ }
        nudge?.Invoke();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await _p.WaitForExitAsync(cts.Token); return "stopped"; }
        catch (OperationCanceledException) { _p.Kill(); await _p.WaitForExitAsync(); return "killed"; }
    }
}
