namespace WindowClip;

readonly record struct Hotkey(uint Mods, Keys Key, string Text)
{
    public static Hotkey Parse(string text)
    {
        uint mods = 0;
        Keys key = Keys.None;
        foreach (var raw in text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl" or "control": mods |= Native.MOD_CONTROL; break;
                case "alt": mods |= Native.MOD_ALT; break;
                case "shift": mods |= Native.MOD_SHIFT; break;
                case "win": mods |= Native.MOD_WIN; break;
                default:
                    if (key != Keys.None || !Enum.TryParse(raw.Length == 1 && char.IsDigit(raw[0]) ? "D" + raw : raw, true, out key))
                        throw new InvalidDataException($"Hotkey \"{text}\": \"{raw}\" is not a key name (examples: Ctrl+Alt+R, Shift+F9, Ctrl+PrintScreen)");
                    break;
            }
        }
        if (key == Keys.None) throw new InvalidDataException($"Hotkey \"{text}\" has no key, only modifiers");
        return new Hotkey(mods, key, text);
    }
}

/// <summary>Global hotkeys via RegisterHotKey. They fire even while a fullscreen game has focus, without a keyboard hook running all the time.</summary>
sealed class HotkeyWindow : NativeWindow, IDisposable
{
    readonly Dictionary<int, Action> _actions = [];
    readonly Dictionary<string, int> _ids = new(StringComparer.OrdinalIgnoreCase);
    int _nextId = 1;

    public HotkeyWindow() => CreateHandle(new CreateParams());

    /// <summary>Returns false when another program already owns the combination.</summary>
    public bool Register(Hotkey hk, Action action)
    {
        int id = _nextId++;
        if (!Native.RegisterHotKey(Handle, id, hk.Mods | Native.MOD_NOREPEAT, (uint)hk.Key)) return false;
        _actions[id] = action;
        _ids[hk.Text] = id;
        return true;
    }

    public bool IsRegistered(string text) => _ids.ContainsKey(text);

    /// <summary>Delivers the same WM_HOTKEY a key press would, without sending keys to whatever app has focus. For the tray probe.</summary>
    public void Fire(string text)
    {
        if (!Native.PostMessageW(Handle, Native.WM_HOTKEY, _ids[text], 0)) throw new InvalidOperationException("PostMessage WM_HOTKEY failed");
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WM_HOTKEY && _actions.TryGetValue(m.WParam.ToInt32(), out var action)) action();
        base.WndProc(ref m);
    }

    public void UnregisterAll()
    {
        foreach (var id in _actions.Keys) Native.UnregisterHotKey(Handle, id);
        _actions.Clear();
        _ids.Clear();
    }

    public void Dispose()
    {
        UnregisterAll();
        DestroyHandle();
    }
}
