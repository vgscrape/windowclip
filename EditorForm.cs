using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace WindowClip;

/// <summary>
/// Opens any MP4, WebM or GIF (old clips included) to trim it, drop its sound and export it through <see cref="Exporter"/>, so a
/// clip that was never shrunk can still be made to fit. The page (editor.html) is the whole window; playback is the browser's.
/// </summary>
sealed class EditorForm : Form
{
    public const string OpenFilter = "Videos and GIFs|*.mp4;*.webm;*.gif;*.mkv;*.mov;*.m4v;*.avi|All files|*.*";
    // Played as they are; anything else (GIF, MKV, odd codecs) gets a quick H.264 stand-in first, since <video> cannot seek a GIF.
    static readonly string[] PlaysDirectly = [".mp4", ".webm", ".m4v"];
    const int StripFrames = 24, StripHeightPx = 56, ProxyMaxWidthPx = 1280;
    static readonly (string label, int mb)[] Limits = [("No size limit", 0), ("Under 5 MB", 5), ("Under 10 MB", 10), ("Under 25 MB", 25), ("Under 50 MB", 50)];
    static Task<CoreWebView2Environment>? _env;

    readonly WebView2 _web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(0x20, 0x20, 0x20) };
    readonly Settings _s;
    string _file;
    Exporter.SourceInfo _info;
    string? _lastExport;
    int _loadId;
    bool _usingProxy;
    readonly TaskCompletionSource _ready = new();

    /// <summary>Set when the page has the video decoded and on screen; the probe waits on it.</summary>
    internal TaskCompletionSource<(int w, int h)> Loaded { get; private set; } = new();
    /// <summary>Completes with the export's path (or null on failure); the probe waits on it.</summary>
    internal TaskCompletionSource<string?> Exported { get; private set; } = new();
    internal CoreWebView2? Core => _web.CoreWebView2;
    internal string? LastExport => _lastExport;

    public EditorForm(string file, Settings s)
    {
        _file = Path.GetFullPath(file);
        _s = s;
        Text = "WindowClip editor";
        Icon = TrayApp.Tally(TrayApp.OnAir, filled: true, size: 32);
        BackColor = Color.FromArgb(0x20, 0x20, 0x20);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        float k = DeviceDpi / 96f;
        ClientSize = new Size((int)(1100 * k), (int)(720 * k));
        MinimumSize = new Size((int)(760 * k), (int)(480 * k));
        Controls.Add(_web);
        Load += async (_, _) => await GuardAsync(InitAsync);
    }

    /// <summary>Asks for a file and opens an editor on it; null if the dialog was cancelled.</summary>
    public static EditorForm? OpenWithDialog(Settings s, IWin32Window? owner = null)
    {
        using var d = new OpenFileDialog { Filter = OpenFilter, Title = "Open a clip to edit or shrink", InitialDirectory = Directory.Exists(s.OutputDir) ? s.OutputDir : "" };
        if (d.ShowDialog(owner) != DialogResult.OK) return null;
        var f = new EditorForm(d.FileName, s);
        f.Show();
        return f;
    }

    async Task InitAsync()
    {
        // One environment for every editor window; its profile lives beside the log rather than next to the exe.
        _env ??= CoreWebView2Environment.CreateAsync(null, Path.Combine(Paths.Work, "WebView2"));
        await _web.EnsureCoreWebView2Async(await _env);
        var core = _web.CoreWebView2;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
        string appDir = Path.Combine(Paths.Work, "editor");
        Directory.CreateDirectory(appDir);
        using (var res = Assembly.GetExecutingAssembly().GetManifestResourceStream("editor.html")!)
        using (var f = File.Create(Path.Combine(appDir, "editor.html"))) await res.CopyToAsync(f);
        core.WebMessageReceived += (_, e) => _ = GuardAsync(() => OnMessageAsync(e));
        // A page loaded from disk may play any local file by its file:/// URL. A virtual host mapping was tried first and its
        // <video> failed with "Format error" on both WebM and MP4.
        core.Navigate(new Uri(Path.Combine(appDir, "editor.html")).AbsoluteUri);
        await _ready.Task;
        await LoadFileAsync(_file);
    }

    async Task OnMessageAsync(CoreWebView2WebMessageReceivedEventArgs e)
    {
        using var doc = JsonDocument.Parse(e.WebMessageAsJson);
        var m = doc.RootElement;
        switch (m.GetProperty("type").GetString())
        {
            case "ready": _ready.TrySetResult(); break;
            case "loaded": Loaded.TrySetResult((m.GetProperty("width").GetInt32(), m.GetProperty("height").GetInt32())); break;
            case "open":
                using (var d = new OpenFileDialog { Filter = OpenFilter, InitialDirectory = Path.GetDirectoryName(_file) })
                    if (d.ShowDialog(this) == DialogResult.OK) await LoadFileAsync(d.FileName);
                break;
            case "drop":
                if (e.AdditionalObjects.FirstOrDefault() is CoreWebView2File dropped) await LoadFileAsync(dropped.Path);
                break;
            case "videoError":
                // The browser could not decode it after all (HEVC, an odd profile): fall back to the stand-in.
                if (!_usingProxy) await ShowAsync(_loadId, proxy: true);
                break;
            case "reveal":
                if (_lastExport != null) Process.Start("explorer.exe", $"/select,\"{_lastExport}\"");
                break;
            case "export":
                await ExportAsync(Enum.Parse<ExportKind>(m.GetProperty("kind").GetString()!), m.GetProperty("label").GetString()!,
                    m.GetProperty("start").GetDouble(), m.GetProperty("end").GetDouble(), m.GetProperty("mute").GetBoolean(),
                    m.GetProperty("limitMB").GetInt32(), m.GetProperty("whole").GetBoolean());
                break;
        }
    }

    async Task LoadFileAsync(string file)
    {
        _file = Path.GetFullPath(file);
        int id = ++_loadId;
        // Only a finished signal is replaced, so a waiter that took it before the first file loaded still hears about that file.
        if (Loaded.Task.IsCompleted) Loaded = new();
        Text = $"{Path.GetFileName(_file)} · WindowClip editor";
        try { _info = await Exporter.ProbeAsync(_file); }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            Post(new { type = "done", ok = false, error = true, text = $"Can't open {Path.GetFileName(_file)}: not a video ffmpeg can read" });
            Paths.Write($"editor open {_file}: {ex.Message}");
            return;
        }
        string ext = Path.GetExtension(_file).ToLowerInvariant();
        await ShowAsync(id, proxy: !PlaysDirectly.Contains(ext));
        _ = GuardAsync(() => StripAsync(id));
    }

    /// <summary>Points the page at the file itself, or at a stand-in MP4 for formats the browser cannot seek.</summary>
    async Task ShowAsync(int id, bool proxy)
    {
        _usingProxy = proxy;
        string play = _file;
        if (proxy)
        {
            Post(new { type = "preparing", text = $"Preparing a preview of the {Path.GetExtension(_file).TrimStart('.').ToUpperInvariant()}…" });
            play = await ProxyAsync(_file, _info.HasAudio);
            if (id != _loadId) return;
        }
        int limit = _s.ShareLimitMB;
        var limits = Limits.Any(l => l.mb == limit) ? Limits : [.. Limits, ($"Under {limit} MB", limit)];
        Post(new
        {
            type = "load",
            // The query string keeps the browser from replaying a cached copy of a file that has since been overwritten.
            url = $"{new Uri(play).AbsoluteUri}?v={File.GetLastWriteTimeUtc(play).Ticks}",
            duration = _info.DurationSec, hasAudio = _info.HasAudio, limitMB = limit,
            limits = limits.Select(l => new { l.label, l.mb }),
            note = $"{Path.GetFileName(_file)} · {_info.Width}×{_info.Height} · {Mb(new FileInfo(_file).Length)}",
        });
    }

    static async Task<string> ProxyAsync(string file, bool hasAudio)
    {
        string dir = Path.Combine(Paths.Work, "preview");
        Directory.CreateDirectory(dir);
        string dst = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(file)}-{Hash(file)}.mp4");
        if (File.Exists(dst)) return dst;
        string tmp = dst + ".part.mp4";
        await Ffmpeg.RunAsync(["-i", file, "-vf", $"scale='min({ProxyMaxWidthPx},iw)':-2,format=yuv420p", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "20",
            .. (hasAudio ? new[] { "-c:a", "aac" } : ["-an"]), "-movflags", "+faststart", tmp]);
        File.Move(tmp, dst, overwrite: true);
        return dst;
    }

    /// <summary>One image of evenly spaced frames for the timeline. Keyframes only, so an hour-long clip does not decode end to end.</summary>
    async Task StripAsync(int id)
    {
        string dir = Path.Combine(Paths.Work, "preview");
        Directory.CreateDirectory(dir);
        string png = Path.Combine(dir, $"strip-{Hash(_file)}.png");
        if (!File.Exists(png))
        {
            double every = Math.Max(_info.DurationSec / StripFrames, 0.04);
            // Keyframes are 2 s apart in WindowClip's own captures; on shorter clips that would leave most of the strip blank.
            string[] skip = _info.DurationSec > StripFrames * 4 ? ["-skip_frame", "nokey"] : [];
            await Ffmpeg.RunAsync([.. skip, "-i", _file, "-vf",
                $"fps=1/{every.ToString("0.###", CultureInfo.InvariantCulture)},scale=-2:{StripHeightPx},tile={StripFrames}x1:padding=0", "-frames:v", "1", "-an", png]);
        }
        if (id != _loadId || IsDisposed) return;
        Post(new { type = "strip", url = $"{new Uri(png).AbsoluteUri}?v={File.GetLastWriteTimeUtc(png).Ticks}" });
    }

    async Task ExportAsync(ExportKind kind, string label, double start, double end, bool mute, int limitMB, bool whole)
    {
        var s = _s.Clone();
        s.ShareLimitMB = limitMB;
        Edit? edit = whole && !mute ? null : new Edit(start, end, mute);
        var sw = Stopwatch.StartNew();
        if (Exported.Task.IsCompleted) Exported = new();
        Post(new { type = "status", text = $"Making {label}…" });
        try
        {
            string path = await Exporter.ExportAsync(_file, kind, s, edit);
            _lastExport = path;
            long bytes = new FileInfo(path).Length;
            Clipboard.SetFileDropList(new StringCollection { path });
            Paths.Write($"editor {kind} {_file} {(edit == null ? "whole" : $"{start:0.00}-{end:0.00}{(mute ? " muted" : "")}")} -> {path} {bytes / 1e6:0.00} MB in {sw.Elapsed.TotalSeconds:0.0}s");
            Post(new { type = "done", ok = true, text = $"{Path.GetFileName(path)} · {Mb(bytes)}, copied" });
            Exported.TrySetResult(path);
        }
        catch (TooLongForLimitException ex)
        {
            Paths.Write($"editor {kind} of {_file}: {ex.Message}");
            Post(new { type = "done", ok = false, error = true, text = ex.Short + ". Trim it shorter or raise the limit." });
            Exported.TrySetResult(null);
        }
        catch (InvalidOperationException ex) // ffmpeg exited non-zero
        {
            Paths.Write($"editor {kind} of {_file}: {ex.Message}");
            Post(new { type = "done", ok = false, error = true, text = $"{label} failed, details in log.txt" });
            Exported.TrySetResult(null);
        }
    }

    /// <summary>Message handlers have no caller to throw to; an exception escaping one would take the tray app down.</summary>
    async Task GuardAsync(Func<Task> work)
    {
        try { await work(); }
        catch (Exception ex)
        {
            Paths.Write("editor error: " + ex);
            if (!IsDisposed && Core != null) Post(new { type = "done", ok = false, error = true, text = ex.Message });
        }
    }

    void Post(object message)
    {
        if (!IsDisposed && Core != null) Core.PostWebMessageAsJson(JsonSerializer.Serialize(message));
    }

    static string Hash(string file)
    {
        var fi = new FileInfo(file);
        return Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes($"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}")))[..12];
    }

    static string Mb(long bytes) => bytes < 1024 * 1024 ? $"{bytes / 1024.0:0} KB" : $"{bytes / 1048576.0:0.0} MB";

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Native.StyleFlyout(Handle);
    }
}
