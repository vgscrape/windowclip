using System.Collections.Specialized;
using System.Diagnostics;

namespace WindowClip;

/// <summary>
/// Shown after every saved clip: a thumbnail of the clip's last frame and one button per thing you do next.
/// It never takes focus, so a game keeps its input while the popup is up.
/// </summary>
sealed class ClipPopup : Form
{
    static readonly Color Bg = Color.FromArgb(0x20, 0x20, 0x20), ButtonBg = Color.FromArgb(0x2D, 0x2D, 0x2D),
        ButtonHover = Color.FromArgb(0x38, 0x38, 0x38), ButtonEdge = Color.FromArgb(0x3A, 0x3A, 0x3A), Secondary = Color.FromArgb(0xA0, 0xA0, 0xA0);
    static readonly List<ClipPopup> Open = [];

    readonly string _clip;
    readonly Settings _s;
    readonly Label _status;
    readonly System.Windows.Forms.Timer _closeTimer = new() { Interval = 500 };
    readonly DateTime _shownAt = DateTime.Now;
    readonly Font _titleFont = new("Segoe UI Semibold", 12f), _bodyFont = new("Segoe UI", 9f);
    int _running;

    ClipPopup(string clip, CaptureTarget target, string audio, double durationSec, Image? thumb, Settings s)
    {
        _clip = clip;
        _s = s;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Bg;
        ForeColor = Color.White;
        Font = _bodyFont;
        AutoScaleMode = AutoScaleMode.None;

        float k = DeviceDpi / 96f;
        int D(int px) => (int)Math.Round(px * k);
        ClientSize = new Size(D(516), D(152));

        var pic = new PictureBox { Image = thumb, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Black, Bounds = new Rectangle(D(12), D(12), D(160), D(90)) };
        var title = new Label
        {
            Text = $"{target.Name} · {Length(durationSec)}",
            Font = _titleFont, AutoSize = false, AutoEllipsis = true, Bounds = new Rectangle(D(184), D(10), D(296), D(26)),
        };
        var detail = new Label
        {
            Text = $"{Mb(new FileInfo(clip).Length)} · {audio}",
            ForeColor = Secondary, AutoSize = false, AutoEllipsis = true, Bounds = new Rectangle(D(184), D(38), D(320), D(18)),
        };
        var windowTitle = new Label
        {
            Text = target.Title, ForeColor = Secondary, AutoSize = false, AutoEllipsis = true, Bounds = new Rectangle(D(184), D(58), D(320), D(18)),
        };
        var close = MakeButton("✕", D(484), D(8), D(24), D(24), (_, _) => Close());
        close.FlatAppearance.BorderSize = 0;
        close.BackColor = Bg;

        _status = new Label
        {
            Text = "Copy puts the file on the clipboard.",
            ForeColor = Secondary, AutoSize = false, AutoEllipsis = true, Bounds = new Rectangle(D(184), D(80), D(320), D(18)),
        };

        int y = D(112), h = D(28), x = D(12);
        Button Row(string text, int w, EventHandler click) { var b = MakeButton(text, x, y, w, h, click); x += w + D(6); return b; }
        Controls.AddRange([
            pic, title, detail, windowTitle, close, _status,
            Row("Copy", D(64), (_, _) => CopyFile(_clip, "Clip copied")),
            Row("Smaller MP4", D(100), (s1, _) => Export((Button)s1!, ExportKind.SmallMp4)),
            Row("GIF", D(56), (s1, _) => Export((Button)s1!, ExportKind.Gif)),
            Row("WebM", D(64), (s1, _) => Export((Button)s1!, ExportKind.Webm)),
            // Trimming happens in the editor, so the popup closes rather than sitting over it.
            Row("Edit", D(58), (_, _) => { new EditorForm(_clip, _s).Show(); Close(); }),
            Row("Show in folder", D(116), (_, _) => Process.Start("explorer.exe", $"/select,\"{_clip}\"")),
        ]);

        // Stack above popups that are still open, on the monitor of the capture, where you are already looking.
        var area = target.WorkArea;
        int stackedHeight = Open.Sum(p => p.Height + D(8));
        Location = new Point(area.Right - Width - D(12), area.Bottom - Height - D(12) - stackedHeight);

        _closeTimer.Tick += (_, _) =>
        {
            bool hovered = ClientRectangle.Contains(PointToClient(Cursor.Position));
            if (!hovered && _running == 0 && (DateTime.Now - _shownAt).TotalSeconds > _s.PopupCloseAfterSec) Close();
        };
    }

    static string Length(double sec) => sec >= 3600 ? TimeSpan.FromSeconds(sec).ToString(@"h\:mm\:ss") : TimeSpan.FromSeconds(sec).ToString(@"m\:ss");

    /// <summary>"deadlock sound + mic", "system sound", "no sound": what you will hear, in words.</summary>
    public static string DescribeAudio(CaptureTarget target, IReadOnlyList<AudioKind> kinds, bool micSilent = false)
    {
        var parts = kinds.Select(k => k switch
        {
            AudioKind.App => $"{target.Name} sound",
            AudioKind.System => "system sound",
            _ => micSilent ? "silent mic" : "mic",
        }).ToList();
        return parts.Count == 0 ? "no sound" : string.Join(" + ", parts);
    }

    public static async Task ShowForAsync(string clip, CaptureTarget target, IReadOnlyList<AudioKind> audio, Settings s, bool micSilent = false)
    {
        double dur = await Ffmpeg.DurationSecAsync(clip);
        string thumbPath = await Exporter.ThumbnailAsync(clip);
        Image thumb;
        using (var fs = File.OpenRead(thumbPath)) thumb = Image.FromStream(fs); // a stream, so the PNG file is not held open
        File.Delete(thumbPath);
        var popup = new ClipPopup(clip, target, DescribeAudio(target, audio, micSilent), dur, thumb, s);
        Open.Add(popup);
        popup.FormClosed += (_, _) => Open.Remove(popup);
        // The tip about Copy gives way to the one thing that needs doing before the next take.
        if (micSilent) popup._status.Text = "The mic sent only silence. Muted or off?";
        popup.Show();
        popup._closeTimer.Start();
    }

    Button MakeButton(string text, int x, int y, int w, int h, EventHandler click)
    {
        var b = new Button
        {
            Text = text, Bounds = new Rectangle(x, y, w, h), FlatStyle = FlatStyle.Flat, BackColor = ButtonBg, ForeColor = Color.White,
            UseVisualStyleBackColor = false, TabStop = false, Cursor = Cursors.Hand,
        };
        b.FlatAppearance.BorderColor = ButtonEdge;
        b.FlatAppearance.MouseOverBackColor = ButtonHover;
        b.FlatAppearance.MouseDownBackColor = ButtonEdge;
        b.Click += click;
        return b;
    }

    async void Export(Button b, ExportKind kind)
    {
        string label = b.Text;
        b.Enabled = false;
        b.Text = label + "…";
        _running++;
        _status.Text = $"Making {label}…";
        try
        {
            string path = await Exporter.ExportAsync(_clip, kind, _s);
            CopyFile(path, $"{label} {Mb(new FileInfo(path).Length)}, copied");
        }
        catch (TooLongForLimitException e)
        {
            _status.Text = e.Short;
            Paths.Write($"export {kind} of {_clip}: {e.Message}");
        }
        catch (InvalidOperationException e) // ffmpeg exited non-zero: say so here instead of crashing the tray app
        {
            _status.Text = $"{label} failed, details in log.txt";
            Paths.Write($"export {kind} of {_clip}: {e.Message}");
        }
        finally
        {
            _running--;
            if (!IsDisposed) { b.Text = label; b.Enabled = true; }
        }
    }

    void CopyFile(string path, string status)
    {
        Clipboard.SetFileDropList(new StringCollection { path });
        if (!IsDisposed) _status.Text = status;
    }

    // Decimal MB, the unit the size limit and Discord use, so a file under "10 MB" never reads as more.
    static string Mb(long bytes) => bytes < 1_000_000 ? $"{bytes / 1000.0:0} KB" : $"{bytes / 1e6:0.00} MB";

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Native.StyleFlyout(Handle);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _closeTimer.Dispose(); _titleFont.Dispose(); _bodyFont.Dispose(); }
        base.Dispose(disposing);
    }
}
