using System.Globalization;

namespace WindowClip;

enum ExportKind { SmallMp4, Gif, Webm }

/// <summary>The clip cannot fit the size limit at any watchable setting. <see cref="Short"/> fits the popup status line.</summary>
sealed class TooLongForLimitException(string shortText, string message) : Exception(message)
{
    public string Short { get; } = shortText;
}

static class Exporter
{
    // Aim this far under the limit. Two-pass landed 0.3-6.6 % over its target bitrate on a worst-case clip (container
    // overhead plus rate control), and 0.94 made a 5 MB WebM come out at 5.01 MB and encode twice.
    const double FitHeadroom = 0.92;
    // VP9 ran a steady 8 % over its 2-pass target on that clip where x264 ran 3 %, so WebM aims lower still.
    const double Vp9Headroom = 0.88;
    // Bits per pixel per frame below which a 2-pass encode smears UI text; the width steps down instead. A judgement, not a standard.
    const double MinBitsPerPixel = 0.035;
    const int SizeLimitedFps = 30, SizeLimitedAudioKbps = 64, MinFitWidthPx = 480, MinGifWidthPx = 240, MinGifFps = 6;

    public static string OutputPath(string source, ExportKind kind) =>
        Path.Combine(Path.GetDirectoryName(source)!, Path.GetFileNameWithoutExtension(source) + kind switch
        {
            ExportKind.SmallMp4 => "-small.mp4",
            ExportKind.Gif => ".gif",
            ExportKind.Webm => ".webm",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        });

    /// <summary>
    /// Encodes at the quality settings first. If that comes out over <see cref="Settings.ShareLimitMB"/>, MP4 and WebM are re-encoded
    /// in two passes at the bitrate that fills the limit, and a GIF is made smaller and choppier until it fits.
    /// </summary>
    public static async Task<string> ExportAsync(string source, ExportKind kind, Settings s)
    {
        string dst = OutputPath(source, kind);
        int fps = kind == ExportKind.Gif ? s.GifFps : 0;
        int width = kind == ExportKind.Gif ? s.GifMaxWidthPx : s.ShareMaxWidthPx;
        long limit = (long)s.ShareLimitMB * 1_000_000;
        var src = await ProbeAsync(source);
        long size;
        if (kind == ExportKind.Gif)
        {
            // No -fs for GIF: palettegen reads the whole clip before anything is written, so cutting the output saves no time,
            // and the size of a cut-short GIF predicted the whole one badly (an extra attempt in testing).
            await Ffmpeg.RunAsync(GifArgs(source, width, fps, dst));
            size = new FileInfo(dst).Length;
        }
        else size = await RunCappedAsync(QualityArgs(source, kind, s, dst), dst, src, limit);
        if (limit == 0 || size <= limit) return dst;
        if (kind == ExportKind.Gif) await ShrinkGifAsync(source, dst, src, width, fps, size, limit);
        else await FitVideoAsync(source, kind, dst, src, s.ShareMaxWidthPx, limit);
        return dst;
    }

    /// <summary>
    /// Runs an encode that stops writing at <paramref name="limit"/> bytes (-fs), so an attempt that will not fit ends early instead
    /// of encoding the whole clip. Returns the file size, or for a cut-short file the size the whole clip would have had.
    /// </summary>
    static async Task<long> RunCappedAsync(string[] args, string dst, SourceInfo src, long limit)
    {
        await Ffmpeg.RunAsync(limit == 0 ? args : [.. args[..^1], "-fs", limit.ToString(CultureInfo.InvariantCulture), dst]);
        long size = new FileInfo(dst).Length;
        if (limit == 0 || size < limit * 0.98) return size;
        double got = await Ffmpeg.DurationSecAsync(dst);
        return got < src.DurationSec - 0.25 ? (long)(size * src.DurationSec / Math.Max(got, 0.1)) : size;
    }

    // Decoding the 1440p60 capture is about half of each pass; on the GPU it gives the same frames about a third faster.
    // ffmpeg decodes in software by itself where d3d11va is unavailable.
    static string[] In(string source) => ["-hwaccel", "d3d11va", "-i", source];

    // Never upscale: min() keeps a small window at its own size. -2 keeps height even, which yuv420p needs.
    static string Fit(int width) => $"scale='min({width},iw)':-2:flags=lanczos";

    static string[] QualityArgs(string source, ExportKind kind, Settings s, string dst) => kind switch
    {
        // CPU x264 here, not the GPU encoder: the share copy is made once, so spend time on size instead.
        ExportKind.SmallMp4 => [.. In(source), "-vf", Fit(s.ShareMaxWidthPx), "-c:v", "libx264", "-preset", "slow", "-crf", s.ShareMp4Crf.ToString(),
                                "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "128k", "-movflags", "+faststart", dst],
        ExportKind.Webm => [.. In(source), "-vf", Fit(s.ShareMaxWidthPx), "-c:v", "libvpx-vp9", "-crf", s.WebmCrf.ToString(), "-b:v", "0",
                            "-row-mt", "1", "-deadline", "good", "-cpu-used", "4", "-c:a", "libopus", "-b:a", "96k", dst],
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    // One palette per clip (stats_mode=diff weights pixels that change, which is what a bug clip is about);
    // rectangle diff_mode re-dithers only the changed area, so static UI does not shimmer between frames.
    static string[] GifArgs(string source, int width, int fps, string dst) => [.. In(source), "-vf",
        $"fps={fps},scale='min({width},iw)':-1:flags=lanczos,split[a][b];[a]palettegen=stats_mode=diff[p];[b][p]paletteuse=dither=bayer:bayer_scale=4:diff_mode=rectangle",
        "-loop", "0", dst];

    readonly record struct SourceInfo(double DurationSec, int Width, int Height, bool HasAudio);

    static async Task<SourceInfo> ProbeAsync(string file)
    {
        string v = await Ffmpeg.ProbeAsync(["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height:format=duration", "-of", "default=nw=1", file]);
        string a = await Ffmpeg.ProbeAsync(["-v", "error", "-select_streams", "a", "-show_entries", "stream=index", "-of", "csv=p=0", file]);
        var kv = v.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                  .Select(l => l.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1]);
        return new(double.Parse(kv["duration"], CultureInfo.InvariantCulture), int.Parse(kv["width"]), int.Parse(kv["height"]), a.Trim().Length > 0);
    }

    /// <summary>Two-pass at the bitrate that fills the limit, at 30 fps, with the width stepped down until each pixel gets enough bits.</summary>
    static async Task FitVideoAsync(string source, ExportKind kind, string dst, SourceInfo src, int maxWidth, long limit)
    {
        int audioKbps = src.HasAudio ? SizeLimitedAudioKbps : 0;
        double headroom = kind == ExportKind.Webm ? Vp9Headroom : FitHeadroom;
        double videoKbps = limit * 8 * headroom / src.DurationSec / 1000 - audioKbps;
        // 50 kb/s is a slideshow; better to say so than hand over mush.
        if (videoKbps < 50)
            throw new TooLongForLimitException($"Too long for {limit / 1_000_000} MB", $"{src.DurationSec:0} s is too long to fit in {limit / 1_000_000} MB. Raise the limit in Settings or save a shorter clip.");

        int width = Math.Min(maxWidth, src.Width);
        while (width > MinFitWidthPx && videoKbps * 1000 / (width * (double)src.Height / src.Width * width * SizeLimitedFps) < MinBitsPerPixel)
            width = Math.Max(MinFitWidthPx, width * 3 / 4 / 2 * 2);

        string log = Path.Combine(Paths.Work, "2pass-" + Path.GetFileNameWithoutExtension(dst));
        for (int attempt = 0; ; attempt++)
        {
            string kbps = ((int)videoKbps).ToString(CultureInfo.InvariantCulture) + "k";
            string vf = $"fps={SizeLimitedFps}," + Fit(width);
            // VP9 pass 1 only gathers statistics: speed 8 there cut it from 29 s to 17 s on a 30 s 1440p clip. Pass 2, where quality is decided, stays at 4.
            string[] Codec(int vp9Speed) => kind == ExportKind.Webm
                ? ["-c:v", "libvpx-vp9", "-b:v", kbps, "-row-mt", "1", "-deadline", "good", "-cpu-used", vp9Speed.ToString(CultureInfo.InvariantCulture)]
                : ["-c:v", "libx264", "-preset", "slow", "-b:v", kbps, "-pix_fmt", "yuv420p"];
            string[] audio = !src.HasAudio ? ["-an"]
                : kind == ExportKind.Webm ? ["-c:a", "libopus", "-b:a", $"{audioKbps}k"] : ["-c:a", "aac", "-b:a", $"{audioKbps}k"];
            try
            {
                await Ffmpeg.RunAsync([.. In(source), "-vf", vf, .. Codec(8), "-pass", "1", "-passlogfile", log, "-an", "-f", "null", "NUL"]);
                await Ffmpeg.RunAsync([.. In(source), "-vf", vf, .. Codec(4), "-pass", "2", "-passlogfile", log, .. audio,
                                       .. (kind == ExportKind.SmallMp4 ? new[] { "-movflags", "+faststart" } : []), dst]);
            }
            finally
            {
                foreach (var f in Directory.GetFiles(Paths.Work, Path.GetFileName(log) + "*")) File.Delete(f);
            }
            long size = new FileInfo(dst).Length;
            Paths.Write($"fit {kind} {Path.GetFileName(dst)}: {width}px {kbps} -> {size / 1e6:0.00} MB (limit {limit / 1e6:0} MB, {size / (limit * headroom) - 1:+0%;-0%} vs target)");
            if (size <= limit) return;
            if (attempt == 2) throw new InvalidOperationException($"could not get {Path.GetFileName(dst)} under {limit / 1_000_000} MB (last try {size / 1e6:0.0} MB)");
            videoKbps *= (double)limit / size * headroom;
        }
    }

    /// <summary>GIF size has no bitrate knob, but it scales with pixels times frames: shrink the area by the overshoot, then the frame rate.</summary>
    static async Task ShrinkGifAsync(string source, string dst, SourceInfo src, int width, int fps, long size, long limit)
    {
        width = Math.Min(width, src.Width);
        for (int attempt = 0; attempt < 6; attempt++)
        {
            double ratio = (double)limit / size * FitHeadroom;
            int next = (int)(width * Math.Sqrt(ratio));
            if (next >= MinGifWidthPx) width = next;
            else
            {
                if (fps <= MinGifFps) break;
                double areaLeft = ratio * width * width / ((double)MinGifWidthPx * MinGifWidthPx);
                width = MinGifWidthPx;
                fps = Math.Max(MinGifFps, (int)(fps * areaLeft));
            }
            await Ffmpeg.RunAsync(GifArgs(source, width, fps, dst));
            size = new FileInfo(dst).Length;
            Paths.Write($"fit Gif {Path.GetFileName(dst)}: {width}px {fps} fps -> {size / 1e6:0.00} MB (limit {limit / 1e6:0} MB)");
            if (size <= limit) return;
        }
        File.Delete(dst);
        throw new TooLongForLimitException($"Too long for a {limit / 1_000_000} MB GIF; try WebM", $"a {src.DurationSec:0} s GIF does not fit in {limit / 1_000_000} MB even at {MinGifWidthPx} px and {MinGifFps} fps. Use WebM, which is far smaller.");
    }

    /// <summary>Last frame of the clip, which is usually where the thing you wanted to show just happened.</summary>
    public static async Task<string> ThumbnailAsync(string source)
    {
        string png = Path.Combine(Paths.Work, "thumb-" + Path.GetFileNameWithoutExtension(source) + ".png");
        await Ffmpeg.RunAsync(["-sseof", "-0.5", "-i", source, "-frames:v", "1", "-update", "1", "-vf", "scale=320:-2", png]);
        return png;
    }
}
