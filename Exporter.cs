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
    // Aim this far under the limit. Two-pass landed 0.3-6.6 % over its target bitrate on a worst-case clip (container
    // overhead plus rate control), and 0.94 made a 5 MB WebM come out at 5.01 MB and encode twice.
    const double FitHeadroom = 0.92;
    // VP9 ran a steady 8 % over its 2-pass target on that clip where x264 ran 3 %, so WebM aims lower still.
    const double Vp9Headroom = 0.88;
    // Bits per pixel per frame below which a 2-pass encode smears UI text; the width steps down instead. A judgement, not a standard.
    const double MinBitsPerPixel = 0.035;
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
    /// Encodes at the quality settings first. If that comes out over <see cref="Settings.ShareLimitMB"/>, MP4 and WebM are re-encoded
    /// in two passes at the bitrate that fills the limit, and a GIF is made smaller and choppier until it fits.
    /// </summary>
    public static async Task<string> ExportAsync(string source, ExportKind kind, Settings s, Edit? edit = null)
    {
        string dst = edit == null ? OutputPath(source, kind) : CutPath(source, kind);
        int fps = kind == ExportKind.Gif ? s.GifFps : 0;
        int width = kind == ExportKind.Gif ? s.GifMaxWidthPx : s.ShareMaxWidthPx;
        long limit = (long)(s.ShareLimitMB * 1_000_000);
        var src = await ProbeAsync(source);
        if (edit != null) src = src with { DurationSec = edit.EndSec - edit.StartSec, HasAudio = src.HasAudio && !edit.Mute };
        string[] input = In(source, edit);
        long size;
        if (kind == ExportKind.Gif)
        {
            // No -fs for GIF: palettegen reads the whole clip before anything is written, so cutting the output saves no time,
            // and the size of a cut-short GIF predicted the whole one badly (an extra attempt in testing).
            await Ffmpeg.RunAsync(GifArgs(input, width, fps, dst));
            size = new FileInfo(dst).Length;
        }
        else size = await RunCappedAsync(QualityArgs(input, src, kind, s, dst), dst, src, limit);
        if (limit == 0 || size <= limit) return dst;
        if (kind == ExportKind.Gif) await ShrinkGifAsync(input, dst, src, width, fps, size, limit);
        else await FitVideoAsync(input, kind, dst, src, s.ShareMaxWidthPx, limit);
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
        // CPU x264 here, not the GPU encoder: the share copy is made once, so spend time on size instead.
        ExportKind.SmallMp4 => [.. input, "-vf", Fit(s.ShareMaxWidthPx), "-c:v", "libx264", "-preset", "slow", "-crf", s.ShareMp4Crf.ToString(),
                                "-pix_fmt", "yuv420p", .. (src.HasAudio ? new[] { "-c:a", "aac", "-b:a", "128k" } : ["-an"]), "-movflags", "+faststart", dst],
        // yuv420p for both: a GIF decodes to RGB with alpha, which libvpx refuses outright ("gbrap is not widely supported").
        ExportKind.Webm => [.. input, "-vf", Fit(s.ShareMaxWidthPx), "-c:v", "libvpx-vp9", "-pix_fmt", "yuv420p", "-crf", s.WebmCrf.ToString(), "-b:v", "0",
                            "-row-mt", "1", "-deadline", "good", "-cpu-used", "4", .. (src.HasAudio ? new[] { "-c:a", "libopus", "-b:a", "96k" } : ["-an"]), dst],
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    // One palette per clip (stats_mode=diff weights pixels that change, which is what a bug clip is about);
    // rectangle diff_mode re-dithers only the changed area, so static UI does not shimmer between frames.
    static string[] GifArgs(string[] input, int width, int fps, string dst) => [.. input, "-vf",
        $"fps={fps},scale='min({width},iw)':-1:flags=lanczos,split[a][b];[a]palettegen=stats_mode=diff[p];[b][p]paletteuse=dither=bayer:bayer_scale=4:diff_mode=rectangle",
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

    /// <summary>Two-pass at the bitrate that fills the limit, at 30 fps, with the width stepped down until each pixel gets enough bits.</summary>
    static async Task FitVideoAsync(string[] input, ExportKind kind, string dst, SourceInfo src, int maxWidth, long limit)
    {
        int audioKbps = src.HasAudio ? SizeLimitedAudioKbps : 0;
        double headroom = kind == ExportKind.Webm ? Vp9Headroom : FitHeadroom;
        double videoKbps = limit * 8 * headroom / src.DurationSec / 1000 - audioKbps;
        // 50 kb/s is a slideshow; better to say so than hand over mush.
        if (videoKbps < 50)
            throw new TooLongForLimitException($"Too long for {Settings.LimitText(limit / 1e6)}", $"{src.DurationSec:0} s is too long to fit in {Settings.LimitText(limit / 1e6)}. Raise the limit or save a shorter clip.");

        int width = Math.Min(maxWidth, src.Width);
        while (width > MinFitWidthPx && videoKbps * 1000 / (width * (double)src.Height / src.Width * width * SizeLimitedFps) < MinBitsPerPixel)
            width = Math.Max(MinFitWidthPx, width * 3 / 4 / Align * Align);

        string log = Path.Combine(Paths.Work, "2pass-" + Path.GetFileNameWithoutExtension(dst));
        for (int attempt = 0; ; attempt++)
        {
            string kbps = ((int)videoKbps).ToString(CultureInfo.InvariantCulture) + "k";
            string vf = $"fps={SizeLimitedFps}," + Fit(width);
            // VP9 pass 1 only gathers statistics: speed 8 there cut it from 29 s to 17 s on a 30 s 1440p clip. Pass 2, where quality is decided, stays at 4.
            string[] Codec(int vp9Speed) => kind == ExportKind.Webm
                ? ["-c:v", "libvpx-vp9", "-pix_fmt", "yuv420p", "-b:v", kbps, "-row-mt", "1", "-deadline", "good", "-cpu-used", vp9Speed.ToString(CultureInfo.InvariantCulture)]
                : ["-c:v", "libx264", "-preset", "slow", "-b:v", kbps, "-pix_fmt", "yuv420p"];
            string[] audio = !src.HasAudio ? ["-an"]
                : kind == ExportKind.Webm ? ["-c:a", "libopus", "-b:a", $"{audioKbps}k"] : ["-c:a", "aac", "-b:a", $"{audioKbps}k"];
            try
            {
                await Ffmpeg.RunAsync([.. input, "-vf", vf, .. Codec(8), "-pass", "1", "-passlogfile", log, "-an", "-f", "null", "NUL"]);
                await Ffmpeg.RunAsync([.. input, "-vf", vf, .. Codec(4), "-pass", "2", "-passlogfile", log, .. audio,
                                       .. (kind == ExportKind.SmallMp4 ? new[] { "-movflags", "+faststart" } : []), dst]);
            }
            finally
            {
                foreach (var f in Directory.GetFiles(Paths.Work, Path.GetFileName(log) + "*")) File.Delete(f);
            }
            long size = new FileInfo(dst).Length;
            Paths.Write($"fit {kind} {Path.GetFileName(dst)}: {width}px {kbps} -> {size / 1e6:0.00} MB (limit {limit / 1e6:0} MB, {size / (limit * headroom) - 1:+0%;-0%} vs target)");
            if (size <= limit) return;
            if (attempt == 2) throw new InvalidOperationException($"could not get {Path.GetFileName(dst)} under {Settings.LimitText(limit / 1e6)} (last try {size / 1e6:0.0} MB)");
            videoKbps *= (double)limit / size * headroom;
        }
    }

    /// <summary>GIF size has no bitrate knob, but it scales with pixels times frames: shrink the area by the overshoot, then the frame rate.</summary>
    static async Task ShrinkGifAsync(string[] input, string dst, SourceInfo src, int width, int fps, long size, long limit)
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
            await Ffmpeg.RunAsync(GifArgs(input, width, fps, dst));
            size = new FileInfo(dst).Length;
            Paths.Write($"fit Gif {Path.GetFileName(dst)}: {width}px {fps} fps -> {size / 1e6:0.00} MB (limit {limit / 1e6:0} MB)");
            if (size <= limit) return;
        }
        File.Delete(dst);
        throw new TooLongForLimitException($"Too long for a {Settings.LimitText(limit / 1e6)} GIF; try WebM", $"a {src.DurationSec:0} s GIF does not fit in {Settings.LimitText(limit / 1e6)} even at {MinGifWidthPx} px and {MinGifFps} fps. Use WebM, which is far smaller.");
    }

    /// <summary>Last frame of the clip, which is usually where the thing you wanted to show just happened.</summary>
    public static async Task<string> ThumbnailAsync(string source)
    {
        string png = Path.Combine(Paths.Work, "thumb-" + Path.GetFileNameWithoutExtension(source) + ".png");
        await Ffmpeg.RunAsync(["-sseof", "-0.5", "-i", source, "-frames:v", "1", "-update", "1", "-vf", "scale=320:-2", png]);
        return png;
    }
}
