using System.Globalization;

namespace WindowClip;

enum ExportKind { SmallMp4, Gif, Webm }

/// <summary>The clip cannot fit the size limit at any watchable setting. <see cref="Short"/> fits the popup status line.</summary>
/// <summary>The editor's cut: keep <see cref="StartSec"/> to <see cref="EndSec"/> of the source, optionally without its sound.</summary>
sealed record Edit(double StartSec, double EndSec, bool Mute);

sealed class TooLongForLimitException(string shortText, string message) : Exception(message)
{
    public string Short { get; } = shortText;
}

static class Exporter
{
    // Aim this far under the limit so 1-pass rate control + container overhead lands cleanly below it on the first try.
    const double FitHeadroom = 0.90;
    // Realtime VP9 rate control swings a little wider than x264 VBV, so WebM leaves a bit more room.
    const double Vp9Headroom = 0.85;
    // Bits per pixel per frame below which a size-limited encode smears UI text; the width steps down instead. A judgement, not a standard.
    const double MinBitsPerPixel = 0.035;
    // Above this video budget (kb/s) a short clip has plenty of room to keep its original frame rate instead of dropping to 30 fps.
    const double KeepFpsAboveKbps = 8000;
    // GIF LZW bytes scale closer to width^1.65 than width^2 (smaller frames have less run-length redundancy); 1/1.65 ≈ 0.60.
    const double GifWidthExponent = 0.60;
    const double GifSampleSec = 2.0;
    const int SizeLimitedFps = 30, SizeLimitedAudioKbps = 64, MinFitWidthPx = 480, MinGifWidthPx = 240, MinGifFps = 6;

    public static string OutputPath(string source, ExportKind kind)
    {
        string dir = Path.GetDirectoryName(source)!, name = Path.GetFileNameWithoutExtension(source);
        string ext = kind switch
        {
            ExportKind.SmallMp4 => "-small.mp4",
            ExportKind.Gif => ".gif",
            ExportKind.Webm => ".webm",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        string dst = Path.Combine(dir, name + ext);
        // A WebM or GIF opened in the editor and exported as itself would otherwise be overwritten while ffmpeg reads it.
        return string.Equals(dst, Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase) ? Path.Combine(dir, name + "-small" + Path.GetExtension(ext)) : dst;
    }

    /// <summary>A cut is its own file next to the source: name-cut.gif, then name-cut-2.gif, so trimming never replaces an earlier export.</summary>
    static string CutPath(string source, ExportKind kind)
    {
        string dir = Path.GetDirectoryName(source)!, name = Path.GetFileNameWithoutExtension(source) + "-cut";
        string ext = kind switch { ExportKind.SmallMp4 => ".mp4", ExportKind.Gif => ".gif", ExportKind.Webm => ".webm", _ => throw new ArgumentOutOfRangeException(nameof(kind)) };
        string dst = Path.Combine(dir, name + ext);
        for (int n = 2; File.Exists(dst); n++) dst = Path.Combine(dir, $"{name}-{n}{ext}");
        return dst;
    }

    /// <summary>
    /// Encodes MP4/WebM in a single pass capped under <see cref="Settings.ShareLimitMB"/> (or unconstrained CRF when 0),
    /// and GIFs with a quick sample on longer clips so the full encode lands under the limit on the first try.
    /// </summary>
    public static async Task<string> ExportAsync(string source, ExportKind kind, Settings s, Edit? edit = null)
    {
        string dst = edit == null ? OutputPath(source, kind) : CutPath(source, kind);
        long limit = (long)(s.ShareLimitMB * 1_000_000);
        var src = await ProbeAsync(source);
        if (edit != null) src = src with { DurationSec = edit.EndSec - edit.StartSec, HasAudio = src.HasAudio && !edit.Mute };
        string[] input = In(source, edit);
        if (kind == ExportKind.Gif) await ExportGifAsync(source, input, dst, src, s, edit, limit);
        else if (limit == 0) await Ffmpeg.RunAsync(QualityArgs(input, src, kind, s, dst));
        else await FitVideoAsync(input, kind, dst, src, s, limit);
        return dst;
    }

    // Decoding the 1440p60 capture is most of each encode; on the GPU it gives the same frames faster.
    // ffmpeg decodes in software by itself where d3d11va is unavailable.
    // The editor's cut seeks before -i (fast, and exact since ffmpeg decodes from the keyframe before it); -t is the kept length.
    static string[] In(string source, Edit? edit) => edit == null ? ["-hwaccel", "d3d11va", "-i", source]
        : ["-hwaccel", "d3d11va", "-ss", Sec(edit.StartSec), "-t", Sec(edit.EndSec - edit.StartSec), "-i", source];

    static string Sec(double s) => s.ToString("0.###", CultureInfo.InvariantCulture);

    // Never upscale: min() keeps a small window at its own size. Both sides land on multiples of 16: at 946x684 the AMD decoder
    // painted the top 9 rows of a VP9 frame solid green in Brave, and frames that size from h264_amf got a green right column;
    // 944x688 was clean on both. -16 rounds the height to keep the aspect within half a percent; setsar=1 stops players
    // stretching the frame back by that half a percent.
    internal const int Align = 16;
    static string Fit(int width) => $"scale='trunc(min({width},iw)/{Align})*{Align}':-{Align}:flags=lanczos,setsar=1";

    static string[] QualityArgs(string[] input, SourceInfo src, ExportKind kind, Settings s, string dst) => kind switch
    {
        ExportKind.SmallMp4 => [.. input, "-vf", Fit(s.ShareMaxWidthPx), "-c:v", "libx264", "-preset", "veryfast", "-crf", s.ShareMp4Crf.ToString(CultureInfo.InvariantCulture),
                                "-pix_fmt", "yuv420p", .. (src.HasAudio ? new[] { "-c:a", "aac", "-b:a", "128k" } : ["-an"]), "-movflags", "+faststart", dst],
        // yuv420p for both: a GIF decodes to RGB with alpha, which libvpx refuses outright ("gbrap is not widely supported").
        ExportKind.Webm => [.. input, "-vf", Fit(s.ShareMaxWidthPx), "-c:v", "libvpx-vp9", "-pix_fmt", "yuv420p", "-crf", s.WebmCrf.ToString(CultureInfo.InvariantCulture), "-b:v", "0",
                            "-row-mt", "1", "-deadline", "realtime", "-cpu-used", "8", .. (src.HasAudio ? new[] { "-c:a", "libopus", "-b:a", "96k" } : ["-an"]), dst],
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    // One palette per clip (stats_mode=diff weights pixels that change, which is what a bug clip is about);
    // rectangle diff_mode re-dithers only the changed area, so static UI does not shimmer between frames.
    // bilinear instead of lanczos: indistinguishable after 256-colour Bayer dithering, and faster.
    static string[] GifArgs(string[] input, int width, int fps, string dst) => [.. input, "-vf",
        $"fps={fps},scale='min({width},iw)':-1:flags=bilinear,split[a][b];[a]palettegen=stats_mode=diff[p];[b][p]paletteuse=dither=bayer:bayer_scale=4:diff_mode=rectangle",
        "-loop", "0", dst];

    internal readonly record struct SourceInfo(double DurationSec, int Width, int Height, bool HasAudio);

    internal static async Task<SourceInfo> ProbeAsync(string file)
    {
        string v = await Ffmpeg.ProbeAsync(["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height:format=duration", "-of", "default=nw=1", file]);
        string a = await Ffmpeg.ProbeAsync(["-v", "error", "-select_streams", "a", "-show_entries", "stream=index", "-of", "csv=p=0", file]);
        var kv = v.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                  .Select(l => l.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1]);
        if (!kv.ContainsKey("width")) throw new InvalidDataException($"{Path.GetFileName(file)} has no video in it");
        double dur = double.TryParse(kv.GetValueOrDefault("duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : await DecodedDurationAsync(file);
        return new(dur, int.Parse(kv["width"]), int.Parse(kv["height"]), a.Trim().Length > 0);
    }

    /// <summary>WebMs written by browsers (MediaRecorder, OBS's browser source) carry no duration; reading the packets through finds it.</summary>
    static async Task<double> DecodedDurationAsync(string file)
    {
        string err = await Ffmpeg.StderrAsync(["-i", file, "-map", "0:v:0", "-c", "copy", "-f", "null", "-"]);
        var m = System.Text.RegularExpressions.Regex.Matches(err, @"time=(\d+):(\d+):(\d+(?:\.\d+)?)");
        if (m.Count == 0) throw new InvalidDataException($"could not read the length of {Path.GetFileName(file)}");
        var g = m[^1].Groups;
        return int.Parse(g[1].Value) * 3600 + int.Parse(g[2].Value) * 60 + double.Parse(g[3].Value, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Single-pass constrained CRF capped at the bitrate that fits the limit, with width stepped down until each pixel gets enough bits.
    /// Simple clips stay smaller than the limit; busy clips hit the cap in one pass. If rate control ever drifts over, a tighter retry catches it.
    /// </summary>
    static async Task FitVideoAsync(string[] input, ExportKind kind, string dst, SourceInfo src, Settings s, long limit)
    {
        int audioKbps = src.HasAudio ? SizeLimitedAudioKbps : 0;
        double headroom = kind == ExportKind.Webm ? Vp9Headroom : FitHeadroom;
        double videoKbps = limit * 8 * headroom / src.DurationSec / 1000 - audioKbps;
        // 50 kb/s is a slideshow; better to say so than hand over mush.
        if (videoKbps < 50)
            throw new TooLongForLimitException($"Too long for {Settings.LimitText(limit / 1e6)}", $"{src.DurationSec:0} s is too long to fit in {Settings.LimitText(limit / 1e6)}. Raise the limit or save a shorter clip.");

        int width = Math.Min(s.ShareMaxWidthPx, src.Width);
        while (width > MinFitWidthPx && videoKbps * 1000 / (width * (double)src.Height / src.Width * width * SizeLimitedFps) < MinBitsPerPixel)
            width = Math.Max(MinFitWidthPx, width * 3 / 4 / Align * Align);

        string vf = videoKbps >= KeepFpsAboveKbps ? Fit(width) : $"fps={SizeLimitedFps}," + Fit(width);
        string[] audio = !src.HasAudio ? ["-an"]
            : kind == ExportKind.Webm ? ["-c:a", "libopus", "-b:a", $"{audioKbps}k"] : ["-c:a", "aac", "-b:a", $"{audioKbps}k"];

        for (int attempt = 0; ; attempt++)
        {
            int k = Math.Max(50, (int)videoKbps);
            string kbps = k.ToString(CultureInfo.InvariantCulture) + "k";
            string buf = (attempt == 0 ? k * 2 : k).ToString(CultureInfo.InvariantCulture) + "k";
            string[] codec = kind == ExportKind.Webm
                ? attempt == 0
                    ? ["-c:v", "libvpx-vp9", "-pix_fmt", "yuv420p", "-crf", s.WebmCrf.ToString(CultureInfo.InvariantCulture), "-b:v", kbps, "-maxrate", kbps, "-bufsize", buf, "-row-mt", "1", "-deadline", "realtime", "-cpu-used", "8"]
                    : ["-c:v", "libvpx-vp9", "-pix_fmt", "yuv420p", "-b:v", kbps, "-maxrate", kbps, "-bufsize", buf, "-row-mt", "1", "-deadline", "realtime", "-cpu-used", "8"]
                : attempt == 0
                    ? ["-c:v", "libx264", "-preset", "veryfast", "-crf", s.ShareMp4Crf.ToString(CultureInfo.InvariantCulture), "-maxrate", kbps, "-bufsize", buf, "-pix_fmt", "yuv420p"]
                    : ["-c:v", "libx264", "-preset", "veryfast", "-b:v", kbps, "-maxrate", kbps, "-bufsize", buf, "-pix_fmt", "yuv420p"];
            await Ffmpeg.RunAsync([.. input, "-vf", vf, .. codec, .. audio,
                                   .. (kind == ExportKind.SmallMp4 ? new[] { "-movflags", "+faststart" } : []), dst]);
            long size = new FileInfo(dst).Length;
            Paths.Write($"fit {kind} {Path.GetFileName(dst)}: {width}px {kbps} -> {size / 1e6:0.00} MB (limit {limit / 1e6:0} MB, {size / (limit * headroom) - 1:+0%;-0%} vs target)");
            if (size <= limit) return;
            if (attempt == 2) throw new InvalidOperationException($"could not get {Path.GetFileName(dst)} under {Settings.LimitText(limit / 1e6)} (last try {size / 1e6:0.0} MB)");
            videoKbps *= (double)limit / size * headroom;
        }
    }

    /// <summary>
    /// On longer size-limited clips, samples a 2 s middle slice first to predict the target width/fps so we skip encoding a
    /// huge full-size GIF only to throw it away. Retries shrink width (then fps) with the empirical LZW scaling exponent.
    /// </summary>
    static async Task ExportGifAsync(string source, string[] input, string dst, SourceInfo src, Settings s, Edit? edit, long limit)
    {
        int width = Math.Min(s.GifMaxWidthPx, src.Width), fps = s.GifFps;
        if (limit > 0 && src.DurationSec > GifSampleSec * 2)
        {
            double mid = (edit?.StartSec ?? 0) + (src.DurationSec - GifSampleSec) / 2;
            string sample = Path.Combine(Paths.Work, "gifsample-" + Path.GetFileNameWithoutExtension(dst) + ".gif");
            try
            {
                await Ffmpeg.RunAsync(GifArgs(["-hwaccel", "d3d11va", "-ss", Sec(mid), "-t", Sec(GifSampleSec), "-i", source], width, fps, sample));
                long est = (long)(new FileInfo(sample).Length * src.DurationSec / GifSampleSec);
                if (est > limit) StepGifDown(ref width, ref fps, est, limit);
            }
            finally
            {
                if (File.Exists(sample)) File.Delete(sample);
            }
        }

        for (int attempt = 0; attempt < 6; attempt++)
        {
            await Ffmpeg.RunAsync(GifArgs(input, width, fps, dst));
            long size = new FileInfo(dst).Length;
            if (limit > 0) Paths.Write($"fit Gif {Path.GetFileName(dst)}: {width}px {fps} fps -> {size / 1e6:0.00} MB (limit {limit / 1e6:0} MB)");
            if (limit == 0 || size <= limit) return;
            int prevW = width, prevF = fps;
            StepGifDown(ref width, ref fps, size, limit);
            if (width == prevW && fps == prevF) break;
        }
        File.Delete(dst);
        throw new TooLongForLimitException($"Too long for a {Settings.LimitText(limit / 1e6)} GIF; try WebM", $"a {src.DurationSec:0} s GIF does not fit in {Settings.LimitText(limit / 1e6)} even at {MinGifWidthPx} px and {MinGifFps} fps. Use WebM, which is far smaller.");
    }

    static void StepGifDown(ref int width, ref int fps, long size, long limit)
    {
        double ratio = (double)limit / size * FitHeadroom;
        int next = (int)(width * Math.Pow(ratio, GifWidthExponent));
        if (next >= MinGifWidthPx)
        {
            // Always step down by at least 8 px when overshooting slightly so we never stall on the same width.
            width = Math.Max(MinGifWidthPx, Math.Min(next, width - 8));
        }
        else
        {
            double widthShrink = Math.Pow((double)MinGifWidthPx / width, 1.0 / GifWidthExponent);
            double fpsRatio = ratio / Math.Max(widthShrink, 0.05);
            width = MinGifWidthPx;
            fps = Math.Max(MinGifFps, Math.Min(fps - 1, (int)(fps * fpsRatio)));
        }
    }

    /// <summary>Last frame of the clip, which is usually where the thing you wanted to show just happened.</summary>
    public static async Task<string> ThumbnailAsync(string source)
    {
        string png = Path.Combine(Paths.Work, "thumb-" + Path.GetFileNameWithoutExtension(source) + ".png");
        await Ffmpeg.RunAsync(["-sseof", "-0.5", "-i", source, "-frames:v", "1", "-update", "1", "-vf", "scale=320:-2", png]);
        return png;
    }
}
