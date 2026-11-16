using System.Runtime.InteropServices;

namespace WindowClip;

/// <summary>What the picker chose: a window, or a whole monitor (<see cref="Monitor"/> set).</summary>
readonly record struct Picked(IntPtr Hwnd, IntPtr Monitor)
{
    public CaptureTarget ToTarget() => Monitor != 0 ? CaptureTarget.FromMonitor(Monitor) : CaptureTarget.FromWindow(Hwnd);
}

/// <summary>
/// "Click a window" picking. Low-level mouse and keyboard hooks see the click before the window under it does,
/// so the pick click is swallowed and never presses a button in the app being picked.
/// Hovering the desktop or taskbar outlines the whole screen; Space picks the screen under the cursor even over a fullscreen game.
/// The hooks exist only while picking, so nothing watches input the rest of the time.
/// </summary>
sealed class WindowPicker
{
    readonly Native.HookProc _mouseProc, _keyProc; // fields: Windows keeps calling these, so the GC must not collect them
    readonly IntPtr _mouseHook, _keyHook;
    readonly PickFrame _frame;
    readonly Action<Picked?> _done;
    readonly uint _ownPid = (uint)Environment.ProcessId;
    Picked _hovered;
    Picked? _result;
    int _swallowUp; // the button-up message that belongs to the swallowed down; 0 = none
    bool _swallowSpaceUp, _ended;

    public static bool Active { get; private set; }

    WindowPicker(Color color, string hint, Action<Picked?> done)
    {
        _done = done;
        _frame = new PickFrame(color, hint);
        _mouseProc = MouseProc;
        _keyProc = KeyProc;
        IntPtr mod = Native.GetModuleHandleW(null);
        _mouseHook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, _mouseProc, mod, 0);
        _keyHook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, _keyProc, mod, 0);
        if (_mouseHook == 0 || _keyHook == 0) throw new InvalidOperationException($"SetWindowsHookEx failed: {Marshal.GetLastWin32Error()}");
        Active = true;
        var p = Cursor.Position;
        Hover(new Native.POINT { X = p.X, Y = p.Y });
    }

    public static void Begin(Color color, string hint, Action<Picked?> done) => _ = new WindowPicker(color, hint, done);

    Picked TargetAt(Native.POINT pt)
    {
        IntPtr screen = Native.MonitorAt(new Point(pt.X, pt.Y));
        IntPtr root = Native.GetAncestor(Native.WindowFromPoint(pt), Native.GA_ROOT);
        if (root == 0 || root == Native.GetShellWindow() || root == Native.GetDesktopWindow()) return new Picked(0, screen);
        string cls = Native.WindowClass(root);
        if (cls is "WorkerW" or "Progman" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return new Picked(0, screen); // desktop and taskbar
        Native.GetWindowThreadProcessId(root, out uint pid);
        return pid == _ownPid ? new Picked(0, screen) : new Picked(root, 0);
    }

    static Picked ScreenAt(Native.POINT pt) => new(0, Native.MonitorAt(new Point(pt.X, pt.Y)));

    void Hover(Native.POINT pt)
    {
        var h = TargetAt(pt);
        if (h == _hovered) return;
        _hovered = h;
        _frame.Bounds = h.Monitor != 0 ? Screen.FromPoint(new Point(pt.X, pt.Y)).Bounds : Native.FrameBounds(h.Hwnd);
        if (!_frame.Visible) _frame.Show();
        _frame.Invalidate();
    }

    IntPtr MouseProc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code < 0 || _ended) return Native.CallNextHookEx(_mouseHook, code, wParam, lParam);
        int msg = wParam.ToInt32();
        var info = Marshal.PtrToStructure<Native.MSLLHOOKSTRUCT>(lParam);

        if (_swallowUp != 0)
        {
            if (msg != _swallowUp) return 1;
            _swallowUp = 0;
            End();
            return 1;
        }
        switch (msg)
        {
            case Native.WM_MOUSEMOVE:
                var pt = info.pt;
                // Repositioning a window inside a low-level hook risks the hook timeout, after which Windows silently drops the hook.
                _frame.BeginInvoke(() => { if (!_ended) Hover(pt); });
                break;
            case Native.WM_LBUTTONDOWN:
                _result = TargetAt(info.pt);
                _swallowUp = Native.WM_LBUTTONUP;
                _frame.Hide();
                return 1;
            case Native.WM_RBUTTONDOWN:
                _result = null;
                _swallowUp = Native.WM_RBUTTONUP; // otherwise the target app opens a context menu
                _frame.Hide();
                return 1;
        }
        return Native.CallNextHookEx(_mouseHook, code, wParam, lParam);
    }

    IntPtr KeyProc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code < 0) return Native.CallNextHookEx(_keyHook, code, wParam, lParam);
        uint vk = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam).vkCode;
        bool down = wParam.ToInt32() is Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN;
        if (_swallowSpaceUp && !down && vk == (uint)Keys.Space) { _swallowSpaceUp = false; return 1; }
        if (_ended || !down) return Native.CallNextHookEx(_keyHook, code, wParam, lParam);
        if (vk == (uint)Keys.Escape) { _result = null; _frame.BeginInvoke(End); return 1; }
        if (vk == (uint)Keys.Space)
        {
            // The space-up comes after the hooks would be gone, so it is swallowed by flag; a game must not see a lone key-up.
            var p = Cursor.Position;
            _result = ScreenAt(new Native.POINT { X = p.X, Y = p.Y });
            _swallowSpaceUp = true;
            _frame.BeginInvoke(End);
            return 1;
        }
        return Native.CallNextHookEx(_keyHook, code, wParam, lParam);
    }

    void End()
    {
        if (_ended) return;
        _ended = true;
        _frame.BeginInvoke(async () =>
        {
            Native.UnhookWindowsHookEx(_mouseHook);
            _frame.Close();
            Active = false;
            _done(_result);
            // Keep the keyboard hook a moment longer so the Space key-up is swallowed too.
            if (_swallowSpaceUp) await Task.Delay(400);
            Native.UnhookWindowsHookEx(_keyHook);
        });
    }
}

/// <summary>Click-through outline drawn over the hovered window, in the tally colour of the mode being started.</summary>
sealed class PickFrame : Form
{
    const int BorderPx = 4;
    static readonly Color Key = Color.FromArgb(255, 0, 255);
    readonly Color _color;
    readonly string _hint;
    readonly Font _font = new("Segoe UI Variable Text", 10f, FontStyle.Regular);

    public PickFrame(Color color, string hint)
    {
        _color = color;
        _hint = hint;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Key;
        TransparencyKey = Key;
        DoubleBuffered = true;
        CreateControl();
        _ = Handle; // BeginInvoke needs a handle before the first Show
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // TRANSPARENT + LAYERED makes WindowFromPoint and clicks pass straight through to the window underneath.
            cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST;
            return cp;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        using var pen = new Pen(_color, BorderPx) { Alignment = System.Drawing.Drawing2D.PenAlignment.Inset };
        g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);

        var size = TextRenderer.MeasureText(_hint, _font);
        int lamp = size.Height / 2;
        var pill = new Rectangle(BorderPx + 8, BorderPx + 8, size.Width + lamp + 24, size.Height + 8);
        using (var bg = new SolidBrush(Color.FromArgb(0x20, 0x20, 0x20))) g.FillRectangle(bg, pill);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var tally = new SolidBrush(_color)) g.FillEllipse(tally, pill.X + 8, pill.Y + (pill.Height - lamp) / 2, lamp, lamp);
        TextRenderer.DrawText(g, _hint, _font, new Point(pill.X + lamp + 14, pill.Y + 4), Color.White, Color.FromArgb(0x20, 0x20, 0x20));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _font.Dispose();
        base.Dispose(disposing);
    }
}
