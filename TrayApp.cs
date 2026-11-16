using System.Diagnostics;
using System.Drawing.Drawing2D;

namespace WindowClip;

sealed class TrayApp : ApplicationContext
{
    public static readonly Color Idle = Color.FromArgb(0x6B, 0x6B, 0x6B), Armed = Color.FromArgb(0x2D, 0xBE, 0x4E), OnAir = Color.FromArgb(0xE8, 0x20, 0x2A);
    const string PickHint = "Click a window, or press Space for the whole screen    Esc cancels";

    Settings _s;
    readonly NotifyIcon _tray;
    readonly HotkeyWindow _hotkeys = new();
    readonly SynchronizationContext _ui;
    readonly Icon _idleIcon = Tally(Idle), _armedIcon = Tally(Armed), _onAirIcon = Tally(OnAir);
    readonly System.Windows.Forms.Timer _tick = new() { Interval = 1000 };
    Recording? _rec;
    ReplayBuffer? _buf;
    SettingsForm? _settingsForm;
    bool _starting, _saving;

    // Read-only views for the tray probe, which drives this class the way a person would.
    internal HotkeyWindow Hotkeys => _hotkeys;
    internal Recording? CurrentRecording => _rec;
    internal Settings CurrentSettings => _s;
    internal void OpenSettings() => ShowSettings();

    public TrayApp(Settings s)
    {
        _s = s;
        _ui = SynchronizationContext.Current ?? throw new InvalidOperationException("TrayApp must be created on the UI thread");

        _tray = new NotifyIcon { Icon = _idleIcon, Visible = true, ContextMenuStrip = new ContextMenuStrip() };
        _tray.ContextMenuStrip.Opening += (_, _) => BuildMenu(_tray.ContextMenuStrip);
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowSettings(); };
        BuildMenu(_tray.ContextMenuStrip);

        var taken = RegisterHotkeys(_s);
        if (taken.Count > 0) Notify($"{string.Join(", ", taken)} already belongs to another program. Pick another in Settings (click the tray icon).");

        _tick.Tick += (_, _) => RefreshStatus();
        _tick.Start();
        RefreshStatus();
        Paths.Write($"started; encoder {Ffmpeg.Encoder}; ffmpeg {Ffmpeg.Exe}");
    }

    /// <summary>Registers the three hotkeys from <paramref name="s"/>; returns the ones another program already owns.</summary>
    List<string> RegisterHotkeys(Settings s)
    {
        _hotkeys.UnregisterAll();
        var taken = new List<string>();
        foreach (var (text, action) in new (string, Action)[] { (s.RecordHotkey, OnRecordKey), (s.BufferHotkey, OnBufferKey), (s.SaveClipHotkey, OnSaveKey) })
            if (!_hotkeys.Register(Hotkey.Parse(text), action)) taken.Add(text);
        return taken;
    }

    // ---- hotkeys ----

    void OnRecordKey()
    {
        if (WindowPicker.Active || _starting) return;
        if (_rec != null) { Guard(StopRecordingAsync); return; }
        WindowPicker.Begin(OnAir, PickHint, picked =>
        {
            if (picked is not { } p) return;
            Guard(async () =>
            {
                _starting = true;
                try
                {
                    var rec = await Recording.StartAsync(p.ToTarget(), _s);
                    rec.ExitedOnItsOwn += r => _ui.Post(_ => { if (_rec == r) Guard(StopRecordingAsync); }, null);
                    _rec = rec;
                    RefreshStatus();
                    ReportAudio(rec.Target, rec.AudioFailures);
                    WarnIfSilent(rec.Target, () => _rec == rec && !rec.GotFrames);
                }
                finally { _starting = false; }
            });
        });
    }

    void OnBufferKey()
    {
        if (WindowPicker.Active || _starting) return;
        if (_buf != null) { Guard(StopBufferAsync); return; }
        WindowPicker.Begin(Armed, PickHint, picked =>
        {
            if (picked is not { } p) return;
            Guard(async () =>
            {
                _starting = true;
                try
                {
                    var buf = await ReplayBuffer.StartAsync(p.ToTarget(), _s);
                    buf.ExitedOnItsOwn += b => _ui.Post(_ =>
                    {
                        if (_buf != b) return;
                        _buf = null;
                        RefreshStatus();
                        Notify($"Stopped buffering {b.Target.Name}: the window closed or stopped sending frames.");
                    }, null);
                    _buf = buf;
                    RefreshStatus();
                    ReportAudio(buf.Target, buf.AudioFailures);
                    WarnIfSilent(buf.Target, () => _buf == buf && !buf.GotFrames);
                }
                finally { _starting = false; }
            });
        });
    }

    void OnSaveKey()
    {
        if (_buf == null) { Notify($"Nothing is being buffered. Press {_s.BufferHotkey} and click a window first."); return; }
        if (_saving) return; // a second press while joining would save the same seconds twice
        Guard(async () =>
        {
            _saving = true;
            try
            {
                var buf = _buf;
                string mp4 = await buf.SaveAsync(_s.OutputDir);
                Paths.Write($"saved buffer clip {mp4}");
                await ClipPopup.ShowForAsync(mp4, buf.Target, buf.AudioKinds, _s, buf.MicSilent);
            }
            finally { _saving = false; }
        });
    }

    async Task StopRecordingAsync()
    {
        var rec = _rec!;
        _rec = null;
        RefreshStatus();
        var kinds = rec.AudioKinds;
        string mp4 = await rec.FinishAsync(_s.OutputDir);
        Paths.Write($"saved recording {mp4}");
        await ClipPopup.ShowForAsync(mp4, rec.Target, kinds, _s, rec.MicSilent);
    }

    async Task StopBufferAsync()
    {
        var buf = _buf!;
        _buf = null;
        RefreshStatus();
        await buf.StopAsync();
    }

    void ReportAudio(CaptureTarget target, IReadOnlyList<string> failures)
    {
        if (failures.Count > 0) Notify($"Capturing {target.Name} without some sound. {string.Join(" ", failures)}");
    }

    /// <summary>Capture start-up takes about a second; 4 s without a frame means nothing is drawing, and you should know before you need the clip.</summary>
    void WarnIfSilent(CaptureTarget target, Func<bool> stillSilent) => Guard(async () =>
    {
        await Task.Delay(4000);
        if (stillSilent()) Notify(target.NoFramesMessage);
    });

    /// <summary>Hotkey handlers have no caller to throw to; an unhandled exception here would take the tray app down with it.</summary>
    async void Guard(Func<Task> work)
    {
        try { await work(); }
        catch (Exception e) { Report(e); }
    }

    /// <summary>Also wired to Application.ThreadException, for what a hotkey throws before its first await: a tray balloon and the log, not the WinForms crash dialog.</summary>
    internal void Report(Exception e)
    {
        Paths.Write("error: " + e);
        // Some exceptions carry no message (a missing assembly gave an empty FileNotFoundException), and the tray balloon refuses
        // blank text, which turned one error into a second, unreadable one.
        Notify(e.Message.Trim().Length > 0 ? e.Message : $"Something went wrong ({e.GetType().Name}). Details are in {Paths.Log}");
    }

    // ---- settings ----

    void ShowSettings()
    {
        if (_settingsForm is { IsDisposed: false }) { _settingsForm.Activate(); return; }
        // Global hotkeys would swallow the very combination being typed into a hotkey box, so they pause while Settings is open.
        _hotkeys.UnregisterAll();
        _settingsForm = new SettingsForm(_s, ApplySettings, _rec != null || _buf != null);
        _settingsForm.FormClosed += (_, _) =>
        {
            _settingsForm = null;
            var taken = RegisterHotkeys(_s);
            if (taken.Count > 0) Notify($"{string.Join(", ", taken)} already belongs to another program.");
        };
        _settingsForm.Show();
        _settingsForm.Activate();
    }

    /// <summary>Called by the Settings window. Returns hotkeys that are taken; on an empty list the new settings are live and saved.</summary>
    List<string> ApplySettings(Settings next)
    {
        var taken = RegisterHotkeys(next);
        _hotkeys.UnregisterAll(); // only a test: Settings is still open, and closing it registers for real
        if (taken.Count > 0) return taken;
        _s = next;
        _s.Save();
        RefreshStatus();
        return taken;
    }

    // ---- tray ----

    void RefreshStatus()
    {
        _tray.Icon = _rec != null ? _onAirIcon : _buf != null ? _armedIcon : _idleIcon;
        string text = _rec != null ? $"Recording {_rec.Target.Name} {Clock(_rec.Elapsed)}  ({_s.RecordHotkey} stops)"
            : _buf != null ? $"Keeping last {Clock(TimeSpan.FromSeconds(_buf.ClipSeconds))} of {_buf.Target.Name}  ({_s.SaveClipHotkey} saves)"
            : $"WindowClip  {_s.RecordHotkey} record, {_s.BufferHotkey} buffer";
        _tray.Text = text.Length > 127 ? text[..127] : text;
    }

    static string Clock(TimeSpan t) => t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

    void BuildMenu(ContextMenuStrip m)
    {
        m.Items.Clear();
        m.Items.Add(_rec != null ? $"Stop recording {_rec.Target.Name}\t{_s.RecordHotkey}" : $"Record…\t{_s.RecordHotkey}", null, (_, _) => OnRecordKey());
        m.Items.Add(_buf != null ? $"Stop buffering {_buf.Target.Name}\t{_s.BufferHotkey}" : $"Buffer…\t{_s.BufferHotkey}", null, (_, _) => OnBufferKey());
        var save = m.Items.Add($"Save last {Clock(TimeSpan.FromSeconds(_buf?.ClipSeconds ?? _s.ClipSeconds))}\t{_s.SaveClipHotkey}", null, (_, _) => OnSaveKey());
        save.Enabled = _buf != null;
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add("Edit or shrink a video…", null, (_, _) => EditorForm.OpenWithDialog(_s));
        m.Items.Add("Open clips folder", null, (_, _) => OpenFolder());
        m.Items.Add("Settings…", null, (_, _) => ShowSettings());
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add("Quit", null, (_, _) => Guard(QuitAsync));
    }

    void OpenFolder()
    {
        Directory.CreateDirectory(_s.OutputDir);
        Process.Start("explorer.exe", $"\"{_s.OutputDir}\"");
    }

    void Notify(string message)
    {
        Paths.Write("notice: " + message);
        _tray.ShowBalloonTip(5000, "WindowClip", message, ToolTipIcon.None);
    }

    async Task QuitAsync()
    {
        // Quitting mid-recording still saves it: losing a take because you closed the tray is worse than an extra file.
        if (_rec != null) { var rec = _rec; _rec = null; Paths.Write("saved on quit " + await rec.FinishAsync(_s.OutputDir)); }
        if (_buf != null) { var buf = _buf; _buf = null; await buf.StopAsync(); }
        _tray.Visible = false;
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _hotkeys.Dispose(); _tray.Dispose(); _tick.Dispose(); _idleIcon.Dispose(); _armedIcon.Dispose(); _onAirIcon.Dispose(); }
        base.Dispose(disposing);
    }

    /// <summary>The app icon (tally lamp in its housing) for windows and the taskbar; the tray keeps the bare state dot.</summary>
    public static Icon AppIcon() => new(System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("WindowClip.ico")!);

    /// <summary>Tray icon: the app icon's lamp (tools/make-icon.ps1) with the lens in the state's colour: grey idle, green buffering, red recording.</summary>
    public static Icon Tally(Color lens, int size = 0)
    {
        using var bmp = TallyBitmap(lens, size == 0 ? SystemInformation.SmallIconSize.Width : size);
        return Icon.FromHandle(bmp.GetHicon());
    }

    /// <summary>Same geometry as make-icon.ps1 at small sizes: housing edge to edge (a margin would cost the lens whole pixels at 16 px),
    /// lens 0.34 of the box, lit from above and a third darker at the rim. The 1 px edge keeps the housing visible on a dark taskbar.</summary>
    public static Bitmap TallyBitmap(Color lens, int size)
    {
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        float r = size * 0.22f, d = r * 2, e = size - 0.5f;
        using (var box = new GraphicsPath())
        {
            box.AddArc(0.5f, 0.5f, d, d, 180, 90); box.AddArc(e - d, 0.5f, d, d, 270, 90);
            box.AddArc(e - d, e - d, d, d, 0, 90); box.AddArc(0.5f, e - d, d, d, 90, 90);
            box.CloseFigure();
            using var fill = new SolidBrush(Color.FromArgb(0x2D, 0x2D, 0x2D));
            using var edge = new Pen(Color.FromArgb(0x4A, 0x4A, 0x4A), 1f);
            g.FillPath(fill, box);
            g.DrawPath(edge, box);
        }
        float lr = size * 0.34f, c = size / 2f;
        var rim = Color.FromArgb(lens.R * 2 / 3, lens.G * 2 / 3, lens.B * 2 / 3);
        // A gradient fill is never antialiased, so a smooth rim-coloured disc goes down first and the gradient sits half a pixel inside it.
        using (var rimBrush = new SolidBrush(rim)) g.FillEllipse(rimBrush, c - lr, c - lr, lr * 2, lr * 2);
        float ir = lr - 0.5f;
        using var disc = new GraphicsPath();
        disc.AddEllipse(c - ir, c - ir, ir * 2, ir * 2);
        using var glow = new PathGradientBrush(disc) { CenterPoint = new PointF(c, c - lr * 0.25f), CenterColor = lens, SurroundColors = [rim] };
        g.FillPath(glow, disc);
        return bmp;
    }
}
