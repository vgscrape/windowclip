using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace WindowClip;

enum AudioKind { App, System, Mic }

/// <summary>Where one audio track's bytes go: an endless raw file for recordings, or a fixed-size ring file for the replay buffer.</summary>
interface IAudioSink : IDisposable
{
    void Write(ReadOnlySpan<byte> data);
    void WriteSilence(long bytes);
}

sealed class RawFileSink(string path) : IAudioSink
{
    // Headerless raw PCM, not WAV: WAV's 32-bit size fields cap a float stereo track at about 3 hours.
    readonly FileStream _fs = new(path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
    static readonly byte[] Zeros = new byte[1 << 16];

    public void Write(ReadOnlySpan<byte> data) => _fs.Write(data);

    public void WriteSilence(long bytes)
    {
        for (; bytes > 0; bytes -= Zeros.Length) _fs.Write(Zeros, 0, (int)Math.Min(bytes, Zeros.Length));
    }

    public void Dispose() => _fs.Dispose();
}

/// <summary>
/// The last N seconds of one track, on disk rather than in memory: 30 minutes of float stereo is 690 MB.
/// Byte k of the stream lives at offset k mod capacity.
/// </summary>
sealed class RingFileSink : IAudioSink
{
    readonly FileStream _fs;
    readonly long _capacity;
    readonly object _lock = new();
    long _total;
    static readonly byte[] Zeros = new byte[1 << 16];

    public RingFileSink(string path, long capacityBytes)
    {
        _capacity = capacityBytes;
        _fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1 << 16);
        _fs.SetLength(capacityBytes);
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        lock (_lock)
        {
            while (data.Length > 0)
            {
                long pos = _total % _capacity;
                int n = (int)Math.Min(data.Length, _capacity - pos);
                _fs.Position = pos;
                _fs.Write(data[..n]);
                _total += n;
                data = data[n..];
            }
        }
    }

    public void WriteSilence(long bytes)
    {
        for (; bytes > 0; bytes -= Zeros.Length) Write(Zeros.AsSpan(0, (int)Math.Min(bytes, Zeros.Length)));
    }

    /// <summary>Copies stream bytes [from, from+count) to a file; anything not (or no longer) in the ring comes out as silence.</summary>
    public void CopyRange(long from, long count, string dstPath)
    {
        using var dst = new FileStream(dstPath, FileMode.Create, FileAccess.Write);
        var buf = new byte[1 << 16];
        lock (_lock)
        {
            _fs.Flush();
            long oldest = Math.Max(0, _total - _capacity);
            for (long at = from, end = from + count; at < end;)
            {
                int n = (int)Math.Min(buf.Length, end - at);
                if (at < oldest || at >= _total)
                {
                    long gapEnd = at < oldest ? Math.Min(end, oldest) : end;
                    n = (int)Math.Min(n, gapEnd - at);
                    Array.Clear(buf, 0, n);
                }
                else
                {
                    n = (int)Math.Min(n, _total - at);
                    long pos = at % _capacity;
                    n = (int)Math.Min(n, _capacity - pos);
                    _fs.Position = pos;
                    _fs.ReadExactly(buf, 0, n);
                }
                dst.Write(buf, 0, n);
                at += n;
            }
        }
    }

    public void Dispose() => _fs.Dispose();
}

/// <summary>
/// One captured source laid onto a continuous timeline whose sample 0 is <see cref="AnchorTicks"/>.
/// Packets are placed by their capture timestamp, so gaps (system loopback goes quiet when nothing plays) become silence
/// and device clock drift is corrected by inserting or dropping a few samples, instead of sliding out of sync over a long recording.
/// </summary>
sealed class AudioTrack : IAsyncDisposable
{
    public AudioKind Kind { get; }
    public WaveFormat Format { get; }
    public long AnchorTicks { get; }
    public IAudioSink Sink { get; }

    readonly WasapiRecorder _rec;
    readonly object _lock = new();
    readonly System.Threading.Timer _gapTimer;
    long _writtenFrames, _lastDataTicks;
    bool _stopped;
    volatile bool _heard;

    /// <summary>Whether any non-zero sample has arrived. A muted or switched-off mic delivers exact zeros, never noise.</summary>
    public bool HeardSound => _heard;

    // QPC timestamps are exact, so 10 ms of disagreement is real drift. Arrival times jitter by a few buffers, so only act on 60 ms.
    const double QpcToleranceSec = 0.010, ArrivalToleranceSec = 0.060;
    // How far behind real time the gap filler stays, so a late packet can still land in its slot instead of being dropped.
    const double GapFillLagSec = 0.150;

    AudioTrack(AudioKind kind, WasapiRecorder rec, long anchorTicks, Func<WaveFormat, IAudioSink> makeSink)
    {
        Kind = kind;
        _rec = rec;
        Format = rec.WaveFormat;
        AnchorTicks = anchorTicks;
        Sink = makeSink(Format);
        _lastDataTicks = Stopwatch.GetTimestamp();
        _rec.DataAvailable += OnData;
        _gapTimer = new System.Threading.Timer(_ => FillGap(), null, 100, 100);
        _rec.StartRecording();
    }

    public static async Task<AudioTrack> StartAsync(AudioKind kind, uint pid, string micDeviceId, long anchorTicks, Func<WaveFormat, IAudioSink> makeSink)
    {
        var b = new WasapiRecorderBuilder();
        switch (kind)
        {
            case AudioKind.App:
                // Include the process tree: browsers play sound from a child process, not the one that owns the window.
                b.WithProcessLoopback(pid, ProcessLoopbackMode.IncludeTargetProcessTree).WithFormat(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2));
                break;
            case AudioKind.System:
                b.WithLoopbackCapture();
                break;
            case AudioKind.Mic:
                if (micDeviceId != "default")
                {
                    using var en = new MMDeviceEnumerator();
                    b.WithDevice(en.GetDevice(micDeviceId));
                }
                break;
        }
        var rec = await b.BuildAsync();
        return new AudioTrack(kind, rec, anchorTicks, makeSink);
    }

    int BlockAlign => Format.BlockAlign;
    double Rate => Format.SampleRate;

    void OnData(ReadOnlySpan<byte> data, AudioClientBufferFlags flags, long devicePosition, long qpc)
    {
        long now = Stopwatch.GetTimestamp();
        long frames = data.Length / BlockAlign;
        if (!_heard && !flags.HasFlag(AudioClientBufferFlags.Silent) && data.IndexOfAnyExcept((byte)0) >= 0) _heard = true;
        double startSec, tol;
        if (qpc != 0 && !flags.HasFlag(AudioClientBufferFlags.TimestampError))
        {
            startSec = (qpc * (Stopwatch.Frequency / 1e7) - AnchorTicks) / Stopwatch.Frequency; // QPC position is in 100 ns units
            tol = QpcToleranceSec;
        }
        else
        {
            startSec = (now - AnchorTicks) / (double)Stopwatch.Frequency - frames / Rate;
            tol = ArrivalToleranceSec;
        }
        long startFrame = (long)Math.Round(startSec * Rate);

        lock (_lock)
        {
            if (_stopped) return;
            _lastDataTicks = now;
            long diff = startFrame - _writtenFrames;
            if (diff > tol * Rate)
            {
                Sink.WriteSilence(diff * BlockAlign);
                _writtenFrames += diff;
            }
            else if (diff < -tol * Rate)
            {
                long drop = -diff;
                if (drop >= frames) return;
                data = data[(int)(drop * BlockAlign)..];
                frames -= drop;
            }
            if (flags.HasFlag(AudioClientBufferFlags.Silent)) Sink.WriteSilence(frames * BlockAlign);
            else Sink.Write(data[..(int)(frames * BlockAlign)]);
            _writtenFrames += frames;
        }
    }

    void FillGap()
    {
        long now = Stopwatch.GetTimestamp();
        lock (_lock)
        {
            if (_stopped || (now - _lastDataTicks) / (double)Stopwatch.Frequency < GapFillLagSec) return;
            long target = (long)(((now - AnchorTicks) / (double)Stopwatch.Frequency - GapFillLagSec) * Rate);
            if (target <= _writtenFrames) return;
            Sink.WriteSilence((target - _writtenFrames) * BlockAlign);
            _writtenFrames = target;
        }
    }

    static readonly Guid KsFloat = new("00000003-0000-0010-8000-00aa00389b71"); // KSDATAFORMAT_SUBTYPE_IEEE_FLOAT

    /// <summary>ffmpeg input options describing this track's raw bytes.</summary>
    public string[] RawInputArgs()
    {
        bool isFloat = Format.Encoding == WaveFormatEncoding.IeeeFloat
            || (Format is WaveFormatExtensible ext && ext.SubFormat == KsFloat);
        string fmt = (isFloat, Format.BitsPerSample) switch
        {
            (true, 32) => "f32le",
            (false, 16) => "s16le",
            (false, 24) => "s24le",
            (false, 32) => "s32le",
            _ => throw new NotSupportedException($"{Kind} audio is {Format}, which WindowClip does not convert"),
        };
        return ["-f", fmt, "-ar", Format.SampleRate.ToString(), "-ac", Format.Channels.ToString()];
    }

    public long BytesAt(double secondsFromAnchor) => (long)Math.Round(secondsFromAnchor * Rate) * BlockAlign;

    public async ValueTask DisposeAsync()
    {
        _rec.StopRecording();
        await _gapTimer.DisposeAsync();
        lock (_lock) { _stopped = true; Sink.Dispose(); }
        await _rec.DisposeAsync();
    }
}

/// <summary>The audio tracks for one capture, all sharing one anchor so they line up with each other and with the video.</summary>
sealed class AudioRig : IAsyncDisposable
{
    public long AnchorTicks { get; } = Stopwatch.GetTimestamp();
    public List<AudioTrack> Tracks { get; } = [];
    /// <summary>Sources that were asked for but could not start, with the reason. The capture goes on without them.</summary>
    public List<string> Failures { get; } = [];
    /// <summary>A mic track that has delivered nothing but zeros: muted, a headset switched off, or the wrong default device.</summary>
    public bool MicSilent => Tracks.Any(t => t.Kind == AudioKind.Mic && !t.HeardSound);

    public static async Task<AudioRig> StartAsync(CaptureTarget target, Settings s, Func<AudioKind, WaveFormat, IAudioSink> makeSink)
    {
        var rig = new AudioRig();
        var kinds = new List<AudioKind>();
        string choice = target.IsScreen ? s.ScreenAudio : s.WindowAudio;
        if (choice == "App" && !target.IsScreen) kinds.Add(AudioKind.App);
        else if (choice is "System" or "App") kinds.Add(AudioKind.System);
        if (s.MicDevice.Length > 0) kinds.Add(AudioKind.Mic);

        foreach (var kind in kinds)
        {
            // A protected game, an unplugged mic or a pre-2004 Windows should cost the audio, not the video.
            try { rig.Tracks.Add(await AudioTrack.StartAsync(kind, target.Pid, s.MicDevice, rig.AnchorTicks, f => makeSink(kind, f))); }
            catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException or NotSupportedException or ArgumentException)
            {
                rig.Failures.Add($"{kind}: {e.Message}");
                Paths.Write($"audio {kind} for {target.Name} failed: {e}");
            }
        }
        return rig;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var t in Tracks) await t.DisposeAsync();
    }

    /// <summary>Audio inputs plus the filter that mixes them, appended after a video input at index 0.</summary>
    public static (string[] inputs, string[] mapAndCodec) MuxArgs(IReadOnlyList<(AudioTrack track, string path, double skipSec)> parts)
    {
        var inputs = new List<string>();
        foreach (var (track, path, skip) in parts)
        {
            if (skip > 0) inputs.AddRange(["-ss", skip.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture)]);
            inputs.AddRange(track.RawInputArgs());
            inputs.AddRange(["-i", path]);
        }
        string[] codec = ["-c:v", "copy", "-c:a", "aac", "-b:a", "160k"];
        if (parts.Count == 1) return ([.. inputs], ["-map", "0:v", "-map", "1:a", .. codec]);
        // normalize=0: amix otherwise halves each input, so game audio would come out at half volume next to an idle mic.
        string mix = string.Concat(Enumerable.Range(1, parts.Count).Select(i => $"[{i}:a]aresample=48000,aformat=channel_layouts=stereo[a{i}];"))
                     + string.Concat(Enumerable.Range(1, parts.Count).Select(i => $"[a{i}]")) + $"amix=inputs={parts.Count}:normalize=0:duration=longest[aout]";
        return ([.. inputs], ["-filter_complex", mix, "-map", "0:v", "-map", "[aout]", .. codec]);
    }

    public static List<(string id, string name)> Microphones()
    {
        using var en = new MMDeviceEnumerator();
        return en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).Select(d => (d.ID, d.FriendlyName)).ToList();
    }
}
