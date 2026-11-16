namespace WindowClip;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        // Dark common controls (combo boxes, scroll bars, menus) to match the flyout-styled popup and settings window.
#pragma warning disable WFO5001 // experimental API: the colour mode switch is still marked preview in .NET 10
        Application.SetColorMode(SystemColorMode.Dark);
#pragma warning restore WFO5001
        Settings s;
        try
        {
            s = Settings.Load();
            Ffmpeg.Init(s);
        }
        catch (Exception e) when (e is InvalidDataException or FileNotFoundException or NotSupportedException)
        {
            MessageBox.Show(e.Message, "WindowClip can't start", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }

        if (args.Length > 0 && args[0] == "--test") return Probes.Run(args[1..], s);

        using var mutex = new Mutex(true, @"Local\WindowClip.Tray", out bool first);
        if (!first) return 0; // already in the tray; a second copy would fight it for the hotkeys

        // WinForms installs this lazily on the first control; the tray app needs it earlier to marshal ffmpeg exit events back to the UI thread.
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        var tray = new TrayApp(s);
        Application.ThreadException += (_, e) => tray.Report(e.Exception);
        Application.Run(tray);
        return 0;
    }
}
