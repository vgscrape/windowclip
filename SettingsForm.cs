using Microsoft.Win32;

namespace WindowClip;

/// <summary>The settings window: every option in settings.json, applied on Save without a restart.</summary>
sealed class SettingsForm : Form
{
    static readonly Color Bg = Color.FromArgb(0x20, 0x20, 0x20), Rule = Color.FromArgb(0x3A, 0x3A, 0x3A),
        Secondary = Color.FromArgb(0xA0, 0xA0, 0xA0), ErrorText = Color.FromArgb(0xFF, 0x8A, 0x80);
    // Measured on a busy 1440p60 game at the default quality: 26 MB per 6 s. Quiet windows use a small fraction of this.
    const double BusyGameMBPerSec = 4.4;

    readonly Settings _orig;
    readonly Func<Settings, List<string>> _apply;
    readonly Font _headFont = new("Segoe UI Semibold", 11f), _bodyFont = new("Segoe UI", 9.5f), _hintFont = new("Segoe UI", 8.5f);
    readonly TableLayoutPanel _grid;
    readonly Label _error;

    readonly HotkeyBox _recordKey, _bufferKey, _saveKey;
    readonly ComboBox _fps, _quality, _windowAudio, _screenAudio, _mic, _limit;
    readonly CheckBox _cursor, _autostart;
    readonly NumericUpDown _clipSec, _shareWidth, _gifWidth, _gifFps;
    readonly Label _clipHint;
    readonly TextBox _outDir;
    readonly List<(string id, string name)> _mics;

    // Sharp must equal the default CaptureQp (22), or a fresh install opens on a Custom entry. Steps of 4 QP are roughly 0.6x the size each.
    static readonly (string label, int qp)[] Qualities = [("Sharp: text stays crisp, bigger files", 22), ("Balanced", 26), ("Small: softer detail", 30)];
    static readonly (string label, string value)[] WindowAudioLabels = [("That app only", "App"), ("Everything you hear", "System"), ("No sound", "Off")];
    static readonly (string label, string value)[] ScreenAudioLabels = [("Everything you hear", "System"), ("No sound", "Off")];
    static readonly (string label, double mb)[] Limits = [("No limit", 0), ("5 MB", 5), ("10 MB: Discord without Nitro", 10), ("25 MB", 25), ("50 MB: Discord with Nitro Basic", 50)];
    static string LimitLabel(double mb) => Limits.FirstOrDefault(l => l.mb == mb).label ?? Settings.LimitText(mb);

    public SettingsForm(Settings current, Func<Settings, List<string>> apply, bool captureRunning)
    {
        _orig = current;
        _apply = apply;
        Text = "WindowClip settings";
        Icon = TrayApp.Tally(TrayApp.OnAir, filled: true, size: 32);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Bg;
        ForeColor = Color.White;
        Font = _bodyFont;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(20, 12, 20, 16);

        _grid = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top };
        _grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 200));
        _grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 340));

        Section("Hotkeys", "Click a box, then press the keys you want.");
        _recordKey = Row("Record", new HotkeyBox(current.RecordHotkey));
        _bufferKey = Row("Start or stop the buffer", new HotkeyBox(current.BufferHotkey));
        _saveKey = Row("Save from the buffer", new HotkeyBox(current.SaveClipHotkey));

        Section("Video", null);
        _fps = Row("Frame rate", Combo(["30 fps", "60 fps", "120 fps"], $"{current.CaptureFps} fps"));
        _quality = Row("Quality", Combo(Qualities.Select(q => q.label), Qualities.FirstOrDefault(q => q.qp == current.CaptureQp).label ?? $"Custom (QP {current.CaptureQp})"));
        _cursor = Row("", new CheckBox { Text = "Show the mouse pointer", Checked = current.CaptureCursor, AutoSize = true });

        Section("Sound", "Recordings of a window can take just that app's sound, so music or Discord in the background stays out.");
        _windowAudio = Row("Window captures", Combo(WindowAudioLabels.Select(a => a.label), WindowAudioLabels.First(a => a.value == current.WindowAudio).label));
        _screenAudio = Row("Whole-screen captures", Combo(ScreenAudioLabels.Select(a => a.label), ScreenAudioLabels.First(a => a.value == current.ScreenAudio).label));
        _mics = AudioRig.Microphones();
        var micNames = new List<string> { "None", "Windows default microphone" };
        micNames.AddRange(_mics.Select(m => m.name));
        string micNow = current.MicDevice switch
        {
            "" => "None",
            "default" => "Windows default microphone",
            var id => _mics.FirstOrDefault(m => m.id == id).name ?? "None",
        };
        _mic = Row("Microphone", Combo(micNames, micNow));

        Section("Replay buffer", captureRunning ? "Changes apply the next time you start a buffer or recording." : null);
        _clipSec = Row("Keep the last (seconds)", new NumericUpDown { Minimum = 4, Maximum = 3600, Increment = 10, Value = current.ClipSeconds, Width = 100 });
        _clipHint = Hint("");
        _grid.Controls.Add(new Label(), 0, _grid.RowCount);
        _grid.Controls.Add(_clipHint, 1, _grid.RowCount++);
        _clipSec.ValueChanged += (_, _) => UpdateClipHint();
        UpdateClipHint();

        Section("Files", null);
        _outDir = new TextBox { Text = current.OutputDir, Width = 250 };
        var browse = new Button { Text = "Browse…", AutoSize = true, FlatStyle = FlatStyle.System };
        browse.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { InitialDirectory = _outDir.Text, UseDescriptionForTitle = true, Description = "Save clips to" };
            if (dlg.ShowDialog(this) == DialogResult.OK) _outDir.Text = dlg.SelectedPath;
        };
        var dirRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        dirRow.Controls.AddRange([_outDir, browse]);
        Row("Save clips to", dirRow);
        _autostart = Row("", new CheckBox { Text = "Start WindowClip when I sign in", Checked = Autostart.Enabled, AutoSize = true });

        Section("Sharing", "Sizes for the Smaller MP4, WebM and GIF buttons. Clips are never upscaled.");
        _limit = Row("Keep each file under", Combo(Limits.Select(l => l.label), LimitLabel(current.ShareLimitMB)));
        _limit.DropDownStyle = ComboBoxStyle.DropDown; // pick a preset or type any size, such as 7.5
        _grid.Controls.Add(new Label(), 0, _grid.RowCount);
        _grid.Controls.Add(Hint("Pick one or type any size in MB. Only a file that comes out bigger is redone: lower bitrate for MP4 and WebM, smaller and choppier for GIF."), 1, _grid.RowCount++);
        _shareWidth = Row("MP4 and WebM width (px)", new NumericUpDown { Minimum = 320, Maximum = 3840, Increment = 160, Value = current.ShareMaxWidthPx, Width = 100 });
        _gifWidth = Row("GIF width (px)", new NumericUpDown { Minimum = 160, Maximum = 1920, Increment = 80, Value = current.GifMaxWidthPx, Width = 100 });
        _gifFps = Row("GIF frame rate", new NumericUpDown { Minimum = 1, Maximum = 50, Value = current.GifFps, Width = 100 });

        _error = new Label { ForeColor = ErrorText, AutoSize = true, MaximumSize = new Size(520, 0), Margin = new Padding(0, 12, 0, 0) };
        var save = new Button { Text = "Save", AutoSize = true, FlatStyle = FlatStyle.System, Margin = new Padding(8, 0, 0, 0) };
        var cancel = new Button { Text = "Cancel", AutoSize = true, FlatStyle = FlatStyle.System, Margin = new Padding(8, 0, 0, 0) };
        save.Click += (_, _) => Save();
        cancel.Click += (_, _) => Close();
        AcceptButton = save;
        CancelButton = cancel;
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Top, Margin = new Padding(0), Padding = new Padding(0, 16, 0, 0) };
        buttons.Controls.AddRange([cancel, save]);

        var stack = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Dock = DockStyle.Fill };
        stack.Controls.AddRange([_grid, _error, buttons]);
        buttons.Anchor = AnchorStyles.Right;
        Controls.Add(stack);
    }

    void Section(string title, string? hint)
    {
        bool first = _grid.RowCount == 0;
        var head = new Label { Text = title, Font = _headFont, AutoSize = true, Margin = new Padding(0, first ? 4 : 18, 0, 2) };
        _grid.Controls.Add(head, 0, _grid.RowCount);
        _grid.SetColumnSpan(head, 2);
        _grid.RowCount++;
        var rule = new Panel { Height = 1, BackColor = Rule, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 6) };
        _grid.Controls.Add(rule, 0, _grid.RowCount);
        _grid.SetColumnSpan(rule, 2);
        _grid.RowCount++;
        if (hint == null) return;
        var h = Hint(hint);
        _grid.Controls.Add(h, 0, _grid.RowCount);
        _grid.SetColumnSpan(h, 2);
        _grid.RowCount++;
    }

    Label Hint(string text) => new() { Text = text, Font = _hintFont, ForeColor = Secondary, AutoSize = true, MaximumSize = new Size(530, 0), Margin = new Padding(0, 0, 0, 6) };

    T Row<T>(string label, T control) where T : Control
    {
        _grid.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 6, 8, 6) }, 0, _grid.RowCount);
        control.Anchor = AnchorStyles.Left;
        control.Margin = new Padding(0, 4, 0, 4);
        _grid.Controls.Add(control, 1, _grid.RowCount++);
        return control;
    }

    /// <summary>A value hand-edited into settings.json that is not one of the choices is added as its own item, so opening and saving never changes it.</summary>
    static ComboBox Combo(IEnumerable<string> items, string selected)
    {
        var c = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300, FlatStyle = FlatStyle.Flat };
        c.Items.AddRange([.. items]);
        if (!c.Items.Contains(selected)) c.Items.Add(selected);
        c.SelectedItem = selected;
        return c;
    }

    void UpdateClipHint()
    {
        int sec = (int)_clipSec.Value;
        string len = sec >= 120 ? $"{sec / 60} min {sec % 60} s".Replace(" 0 s", "") : $"{sec} s";
        double gb = sec * BusyGameMBPerSec / 1024;
        _clipHint.Text = $"{len}. Uses up to {(gb >= 1 ? $"{gb:0.0} GB" : $"{gb * 1024:0} MB")} of disk for a busy game while buffering.";
    }

    void Save()
    {
        var next = _orig.Clone();
        next.RecordHotkey = _recordKey.Text;
        next.BufferHotkey = _bufferKey.Text;
        next.SaveClipHotkey = _saveKey.Text;
        next.CaptureFps = int.Parse(((string)_fps.SelectedItem!).Split(' ')[0]);
        var q = Qualities.FirstOrDefault(x => x.label == (string)_quality.SelectedItem!);
        if (q.label != null) next.CaptureQp = q.qp;
        next.CaptureCursor = _cursor.Checked;
        next.WindowAudio = WindowAudioLabels.First(a => a.label == (string)_windowAudio.SelectedItem!).value;
        next.ScreenAudio = ScreenAudioLabels.First(a => a.label == (string)_screenAudio.SelectedItem!).value;
        next.MicDevice = _mic.SelectedIndex switch { 0 => "", 1 => "default", var i => _mics[i - 2].id };
        next.ClipSeconds = (int)_clipSec.Value;
        next.OutputDir = _outDir.Text.Trim();
        next.ShareMaxWidthPx = (int)_shareWidth.Value;
        if (Settings.ParseLimitMB(_limit.Text) is not { } limitMB) { _error.Text = "Type a size in MB for the file limit, such as 8 or 7.5, or pick No limit."; return; }
        next.ShareLimitMB = limitMB;
        next.GifMaxWidthPx = (int)_gifWidth.Value;
        next.GifFps = (int)_gifFps.Value;

        var keys = new[] { next.RecordHotkey, next.BufferHotkey, next.SaveClipHotkey };
        if (keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() < 3) { _error.Text = "Each action needs its own hotkey."; return; }
        if (next.OutputDir.Length == 0 || !Path.IsPathFullyQualified(next.OutputDir)) { _error.Text = "Choose a full folder path to save clips to."; return; }
        try { next.Validate(); }
        catch (InvalidDataException e) { _error.Text = e.Message; return; }

        var taken = _apply(next);
        if (taken.Count > 0) { _error.Text = $"{string.Join(", ", taken)} is already used by another program. Pick a different combination."; return; }
        Autostart.Enabled = _autostart.Checked;
        Close();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Native.StyleFlyout(Handle);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _headFont.Dispose(); _bodyFont.Dispose(); _hintFont.Dispose(); }
        base.Dispose(disposing);
    }
}

/// <summary>A box that shows a key combination and takes a new one when you press it, including Alt combos a TextBox would hand to the menu.</summary>
sealed class HotkeyBox : TextBox
{
    string _committed;

    public HotkeyBox(string value)
    {
        _committed = value;
        Text = value;
        ReadOnly = true;
        Width = 180;
        Cursor = Cursors.Hand;
        ShortcutsEnabled = false;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        Keys key = keyData & Keys.KeyCode;
        if (key == Keys.Tab && (keyData & (Keys.Control | Keys.Alt)) == 0) return base.ProcessCmdKey(ref msg, keyData);
        if (key == Keys.Escape) { Text = _committed; return true; }
        if (key is Keys.ControlKey or Keys.ShiftKey or Keys.Menu or Keys.LWin or Keys.RWin) return true; // wait for the real key

        bool hasMod = (keyData & (Keys.Control | Keys.Alt)) != 0;
        bool fKey = key is >= Keys.F1 and <= Keys.F24;
        // A bare letter as a global hotkey would fire on every keypress in every app.
        if (!hasMod && !fKey && key != Keys.PrintScreen) { Text = "Add Ctrl or Alt"; return true; }

        var parts = new List<string>();
        if (keyData.HasFlag(Keys.Control)) parts.Add("Ctrl");
        if (keyData.HasFlag(Keys.Alt)) parts.Add("Alt");
        if (keyData.HasFlag(Keys.Shift)) parts.Add("Shift");
        parts.Add(key switch { >= Keys.D0 and <= Keys.D9 => ((int)key - (int)Keys.D0).ToString(), _ => key.ToString() });
        _committed = string.Join("+", parts);
        Text = _committed;
        return true;
    }

    protected override void OnLeave(EventArgs e)
    {
        Text = _committed; // drop an unfinished "Add Ctrl or Alt"
        base.OnLeave(e);
    }
}

/// <summary>Sign-in start, via the per-user Run key: no admin rights and no scheduled task.</summary>
static class Autostart
{
    const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run", Name = "WindowClip";

    public static bool Enabled
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(Key);
            return k?.GetValue(Name) is string;
        }
        set
        {
            using var k = Registry.CurrentUser.CreateSubKey(Key);
            if (value) k.SetValue(Name, $"\"{Environment.ProcessPath}\"");
            else if (k.GetValue(Name) != null) k.DeleteValue(Name);
        }
    }
}
