using System.Text.Json;

namespace WindowClip;

/// <summary>Every tunable, in one place, units in the names. Lives in %APPDATA%\WindowClip\settings.json and is edited from the Settings window.</summary>
public sealed class Settings
{
    /// <summary>Folder holding ffmpeg.exe and ffprobe.exe. Empty means search PATH.</summary>
    public string FfmpegDir { get; set; } = "";
    public string OutputDir { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "WindowClip");

    public string RecordHotkey { get; set; } = "Ctrl+Alt+R";
    public string BufferHotkey { get; set; } = "Ctrl+Alt+B";
    // Not Ctrl+Alt+S: another program on the dev machine already owns it.
    public string SaveClipHotkey { get; set; } = "Ctrl+Alt+C";

    public int ClipSeconds { get; set; } = 30;
    public int CaptureFps { get; set; } = 60;
    /// <summary>Constant QP for the live hardware encode. 22 keeps 1px UI text and code readable; the export step is where size comes down.</summary>
    public int CaptureQp { get; set; } = 22;
    public bool CaptureCursor { get; set; } = true;
    /// <summary>"auto" tries AMD, NVIDIA, Intel hardware encoders, then libx264.</summary>
    public string Encoder { get; set; } = "auto";

    /// <summary>Window captures: "App" (only that program's sound), "System" (everything you hear), or "Off".</summary>
    public string WindowAudio { get; set; } = "App";
    /// <summary>Whole-screen captures: "System" or "Off". There is no single app to isolate.</summary>
    public string ScreenAudio { get; set; } = "System";
    /// <summary>Endpoint ID of the microphone mixed in, "default" for the Windows default, or empty for none.</summary>
    public string MicDevice { get; set; } = "";

    public int ShareMaxWidthPx { get; set; } = 1280;
    /// <summary>Exports bigger than this are re-encoded to fit; 0 = no limit. 10 is Discord's upload cap without Nitro.</summary>
    public double ShareLimitMB { get; set; } = 10;
    /// <summary>libx264 CRF for "Smaller MP4". 28 roughly quarters a capture-QP file while text stays legible at 1280 wide.</summary>
    public int ShareMp4Crf { get; set; } = 28;
    public int WebmCrf { get; set; } = 36;
    public int GifMaxWidthPx { get; set; } = 720;
    public int GifFps { get; set; } = 15;

    public int PopupCloseAfterSec { get; set; } = 12;

    // Relaxed escaping so hotkeys read Ctrl+Alt+R in the file, with no + escapes.
    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WindowClip");
    public static string FilePath => Path.Combine(Dir, "settings.json");

    public static readonly string[] WindowAudioChoices = ["App", "System", "Off"];
    public static readonly string[] ScreenAudioChoices = ["System", "Off"];

    /// <summary>"7.5", "7.5 MB", "10 MB: Discord without Nitro", "no limit" or blank: the MB in it, 0 for none. Null if there is no number.</summary>
    public static double? ParseLimitMB(string text)
    {
        text = text.Trim();
        if (text.Length == 0 || text.StartsWith("no", StringComparison.OrdinalIgnoreCase)) return 0;
        var m = System.Text.RegularExpressions.Regex.Match(text, @"^\d+(?:[.,]\d+)?");
        return m.Success ? double.Parse(m.Value.Replace(',', '.'), System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    public static string LimitText(double mb) => mb.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " MB";

    public static Settings Load()
    {
        if (!File.Exists(FilePath))
        {
            var fresh = new Settings();
            fresh.Save();
            return fresh;
        }
        Settings s;
        try { s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Json) ?? throw new InvalidDataException("file is empty"); }
        catch (JsonException e) { throw new InvalidDataException($"{FilePath} is not valid JSON: {e.Message}"); }
        s.Validate();
        return s;
    }

    public void Validate()
    {
        if (ClipSeconds is < 4 or > 3600) throw new InvalidDataException($"ClipSeconds must be 4-3600, got {ClipSeconds}");
        if (CaptureFps is < 5 or > 240) throw new InvalidDataException($"CaptureFps must be 5-240, got {CaptureFps}");
        if (CaptureQp is < 10 or > 45) throw new InvalidDataException($"CaptureQp must be 10-45, got {CaptureQp}");
        if (ShareLimitMB is < 0 or > 2000) throw new InvalidDataException($"The size limit must be 0 (no limit) to 2000 MB, got {ShareLimitMB}");
        if (GifFps is < 1 or > 50) throw new InvalidDataException($"GifFps must be 1-50, got {GifFps}");
        if (!WindowAudioChoices.Contains(WindowAudio)) throw new InvalidDataException($"WindowAudio must be one of {string.Join(", ", WindowAudioChoices)}, got {WindowAudio}");
        if (!ScreenAudioChoices.Contains(ScreenAudio)) throw new InvalidDataException($"ScreenAudio must be one of {string.Join(", ", ScreenAudioChoices)}, got {ScreenAudio}");
        foreach (var hk in new[] { RecordHotkey, BufferHotkey, SaveClipHotkey }) Hotkey.Parse(hk);
    }

    public void Save()
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
    }

    public Settings Clone() => JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(this, Json), Json)!;
}
