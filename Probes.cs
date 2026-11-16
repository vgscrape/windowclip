using System.Diagnostics;
using System.Globalization;

namespace WindowClip;

/// <summary>
/// Headless checks of every capture path, run against real windows: WindowClip.exe --test &lt;probe&gt; ...
/// tools/smoke.ps1 runs them all. Output goes to stdout as "OK ..." lines; any failure exits non-zero.
/// A target is a window handle, or screen:N for the Nth monitor.
/// </summary>
static class Probes
{
    const string Usage = "probes: record <target> <sec> <outDir> [App|System|Off] | buffer <target> <runSec> <clipSec> <outDir> [App|System|Off] | " +
                         "sync <outDir> | export <file> [limitMB] | popup <file> <target> <png> | settings <png> | tray <outDir> | trayicons <png> | " +
                         "editor <file> <outDir> <startSec> <endSec> <SmallMp4|Gif|Webm> [mute] [limit=<MB>]";

    public static int Run(string[] a, Settings s)
    {
        try
        {
            switch (a.ElementAtOrDefault(0))
            {
                case "record": Record(Target(a[1]), Num(a[2]), a[3], WithAudio(s, a.ElementAtOrDefault(4))).GetAwaiter().GetResult(); break;
                case "buffer": Buffer(Target(a[1]), int.Parse(a[2]), int.Parse(a[3]), a[4], WithAudio(s, a.ElementAtOrDefault(5))).GetAwaiter().GetResult(); break;
                case "sync": Sync(a[1], s); break;
                case "export": if (a.Length > 2) s.ShareLimitMB = Num(a[2]); Export(a[1], s).GetAwaiter().GetResult(); break;
                case "popup": Popup(a[1], Target(a[2]), a[3], s); break;
                case "settings": SettingsShot(a[1], s); break;
                case "trayicons": TrayIcons(a[1]); break;
                case "tray": return Tray(a[1], s);
                case "editor":
                    // Extra words after the kind: "mute", and "limit=7.5" for the size the editor opens with.
                    if (a.Skip(6).FirstOrDefault(x => x.StartsWith("limit=", StringComparison.Ordinal)) is { } lim) s.ShareLimitMB = Num(lim[6..]);
                    return Editor(a[1], a[2], Num(a[3]), Num(a[4]), Enum.Parse<ExportKind>(a[5]), a.Skip(6).Contains("mute"), s);
                default: throw new ArgumentException(Usage);
            }
            return 0;
        }
        catch (Exception e)
        {
            Console.WriteLine("FAIL " + e.Message);
            return 1;
        }
    }

    static double Num(string x) => double.Parse(x, CultureInfo.InvariantCulture);

    static CaptureTarget Target(string arg) => arg.StartsWith("screen:", StringComparison.Ordinal)
        ? CaptureTarget.FromMonitor(Native.MonitorAt(Center(Screen.AllScreens[int.Parse(arg[7..]) - 1].Bounds)))
        : CaptureTarget.FromWindow((IntPtr)long.Parse(arg));

    static Point Center(Rectangle r) => new(r.X + r.Width / 2, r.Y + r.Height / 2);

    static Settings WithAudio(Settings s, string? audio)
    {
        if (audio == null) return s;
        // "+Mic" adds the Windows default microphone (System+Mic, App+Mic, Off+Mic); "+Mic=fifine" the first one whose name contains that.
        int mic = audio.IndexOf("+Mic", StringComparison.Ordinal);
        if (mic >= 0)
        {
            string want = audio[(mic + 4)..].TrimStart('=');
            s.MicDevice = want.Length == 0 ? "default"
                : AudioRig.Microphones().FirstOrDefault(m => m.name.Contains(want, StringComparison.OrdinalIgnoreCase)).id
                  ?? throw new ArgumentException($"no microphone named like \"{want}\"");
            audio = audio[..mic];
        }
        s.WindowAudio = audio;
        s.ScreenAudio = audio == "App" ? "System" : audio;
        return s;
    }

    static async Task Record(CaptureTarget t, double sec, string outDir, Settings s)
    {
        var rec = await Recording.StartAsync(t, s);
        var kinds = rec.AudioKinds;
        // Time from the first frame: capture start-up (about 1 s) is not part of the recording.
        for (int i = 0; i < 50 && !rec.GotFrames; i++) await Task.Delay(100);
        await Task.Delay(TimeSpan.FromSeconds(sec));
        string mp4 = await rec.FinishAsync(outDir);
        await Report("record", mp4, expectSec: sec, toleranceSec: 0.5);
        await ReportAudio(mp4, kinds, rec.AudioFailures, rec.MicSilent);
    }

    static async Task Buffer(CaptureTarget t, int runSec, int clipSec, string outDir, Settings s)
    {
        s.ClipSeconds = clipSec;
        var buf = await ReplayBuffer.StartAsync(t, s);
        await Task.Delay(TimeSpan.FromSeconds(runSec));
        string mp4;
        bool stillRunning;
        try { mp4 = await buf.SaveAsync(outDir); stillRunning = buf.Running; }
        finally { await buf.StopAsync(); }
        // Saved length is the clip length plus the partial chunk being written: clipSec .. clipSec + 2.
        await Report("buffer", mp4, expectSec: clipSec + 1, toleranceSec: 1.1);
        await ReportAudio(mp4, buf.AudioKinds, buf.AudioFailures, buf.MicSilent);
        if (!stillRunning) throw new InvalidOperationException("buffer stopped after saving; it should keep running");
        Console.WriteLine("OK buffer kept running after save");
    }

    static async Task ReportAudio(string mp4, IReadOnlyList<AudioKind> kinds, IReadOnlyList<string> failures, bool micSilent)
    {
        foreach (var f in failures) Console.WriteLine("NOTE audio source failed: " + f);
        if (micSilent) Console.WriteLine("NOTE mic delivered only silence; the popup says so");
        string streams = await Ffmpeg.ProbeAsync(["-v", "error", "-show_entries", "stream=codec_type", "-of", "csv=p=0", mp4]);
        bool hasAudio = streams.Contains("audio");
        if (kinds.Count > 0 != hasAudio) throw new InvalidOperationException($"expected {(kinds.Count > 0 ? "an" : "no")} audio stream, file has: {streams.Trim().Replace('\n', ' ')}");
        if (!hasAudio) { Console.WriteLine("OK no audio, as configured"); return; }
        string vol = await Ffmpeg.StderrAsync(["-i", mp4, "-map", "0:a", "-af", "volumedetect", "-f", "null", "-"]);
        string max = vol.Split('\n').FirstOrDefault(l => l.Contains("max_volume"))?.Split(':')[^1].Trim() ?? "?";
        Console.WriteLine($"OK audio ({string.Join(" + ", kinds)}), peak {max}");
    }

    /// <summary>
    /// A/V sync: a test window flashes white and beeps in the same instant, three times; this records it with its own app audio
    /// and measures beep onset minus flash onset in the file. Positive means sound arrives after the picture.
    /// </summary>
    static void Sync(string outDir, Settings s)
    {
        s.WindowAudio = "App";
        s.MicDevice = "";
        var screen = Screen.AllScreens.OrderBy(sc => sc.Primary).First(); // a secondary monitor if there is one, to stay out of the way
        var form = new Form
        {
            FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual, BackColor = Color.Black, TopMost = true, ShowInTaskbar = false,
            Bounds = new Rectangle(screen.WorkingArea.Right - 340, screen.WorkingArea.Top + 20, 320, 200),
        };
        // 1 kHz, 120 ms, quiet: loud enough to detect, not enough to startle.
        var beep = new MemoryStream(Tone(1000, 0.12, 0.08));
        using var player = new System.Media.SoundPlayer(beep);
        player.Load();
        string? result = null;
        form.Shown += async (_, _) =>
        {
            try
            {
                var rec = await Recording.StartAsync(CaptureTarget.FromWindow(form.Handle), s);
                await Task.Delay(1500);
                for (int i = 0; i < 3; i++)
                {
                    form.BackColor = Color.White;
                    form.Refresh();
                    player.Play();
                    await Task.Delay(250);
                    form.BackColor = Color.Black;
                    form.Refresh();
                    await Task.Delay(1250);
                }
                string mp4 = await rec.FinishAsync(outDir);
                result = await MeasureSync(mp4);
            }
            catch (Exception e) { result = "FAIL " + e.Message; }
            form.Close();
        };
        Application.Run(form);
        Console.WriteLine(result);
        if (result == null || result.StartsWith("FAIL", StringComparison.Ordinal)) throw new InvalidOperationException("sync probe failed");
    }

    static async Task<string> MeasureSync(string mp4)
    {
        // Picture: frames whose mean brightness jumps from dark to bright.
        string luma = await Ffmpeg.StdoutAsync(["-i", mp4, "-vf", "signalstats,metadata=print:key=lavfi.signalstats.YAVG:file=-", "-an", "-f", "null", "-"]);
        var flashes = new List<double>();
        double t = 0, prev = 0;
        foreach (var line in luma.Split('\n'))
        {
            if (line.Contains("pts_time:")) t = Num(line[(line.IndexOf("pts_time:", StringComparison.Ordinal) + 9)..].Trim());
            else if (line.StartsWith("lavfi.signalstats.YAVG=", StringComparison.Ordinal))
            {
                double y = Num(line.Split('=')[1]);
                if (y > 128 && prev < 64) flashes.Add(t);
                prev = y;
            }
        }
        // Sound: first 1 ms window above a threshold after at least 300 ms of quiet.
        byte[] pcm = await Ffmpeg.StdoutBytesAsync(["-i", mp4, "-map", "0:a", "-ac", "1", "-ar", "48000", "-f", "f32le", "-"]);
        var beeps = new List<double>();
        double lastLoud = -1;
        for (int i = 0; i + 48 * 4 <= pcm.Length; i += 48 * 4)
        {
            float peak = 0;
            for (int j = 0; j < 48; j++) peak = Math.Max(peak, Math.Abs(BitConverter.ToSingle(pcm, i + j * 4)));
            double at = i / 4 / 48000.0;
            if (peak > 0.02)
            {
                if (lastLoud < 0 || at - lastLoud > 0.3) beeps.Add(at);
                lastLoud = at;
            }
        }
        if (flashes.Count == 0 || beeps.Count == 0) return $"FAIL sync: found {flashes.Count} flashes and {beeps.Count} beeps in {mp4}";
        var offsets = flashes.Select(f => beeps.OrderBy(b => Math.Abs(b - f)).First() - f).ToList();
        string list = string.Join(", ", offsets.Select(o => $"{o * 1000:+0;-0} ms"));
        bool ok = offsets.All(o => o is > -0.045 and < 0.125); // ITU-R BT.1359 detectability window: sound up to 45 ms early, 125 ms late
        return $"{(ok ? "OK" : "FAIL")} sync: {flashes.Count} flashes, {beeps.Count} beeps, sound minus picture = {list}";
    }

    static byte[] Tone(double hz, double sec, double amp)
    {
        int n = (int)(48000 * sec);
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write("RIFF"u8); w.Write(36 + n * 2); w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
        w.Write(48000); w.Write(96000); w.Write((short)2); w.Write((short)16); w.Write("data"u8); w.Write(n * 2);
        for (int i = 0; i < n; i++) w.Write((short)(Math.Sin(2 * Math.PI * hz * i / 48000) * amp * short.MaxValue));
        return ms.ToArray();
    }

    static async Task Export(string file, Settings s)
    {
        foreach (var kind in Enum.GetValues<ExportKind>())
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string path;
            try { path = await Exporter.ExportAsync(file, kind, s); }
            catch (TooLongForLimitException e) { Console.WriteLine($"OK export {kind} refused: {e.Message}"); continue; }
            long bytes = new FileInfo(path).Length;
            await CheckAligned(kind, path);
            if (s.ShareLimitMB > 0 && bytes > s.ShareLimitMB * 1_000_000) throw new InvalidOperationException($"{kind} is {bytes / 1e6:0.00} MB, over the {s.ShareLimitMB} MB limit");
            Console.WriteLine($"OK export {kind} {bytes / 1e6:0.00} MB in {sw.Elapsed.TotalSeconds:0.0}s -> {path}");
        }
    }

    static void Popup(string file, CaptureTarget target, string png, Settings s)
    {
        s.PopupCloseAfterSec = 3;
        Shoot(() => Application.OpenForms.OfType<ClipPopup>().Single(), png, () =>
            _ = ClipPopup.ShowForAsync(file, target, [AudioKind.App, AudioKind.Mic], s, micSilent: true)); // the longest audio line it can show
    }

    /// <summary>
    /// The whole tray app as a person uses it: record hotkey, Space in the picker (whole screen under the mouse), record hotkey again,
    /// the popup's GIF button and the clipboard, then Settings changed through its own controls and Save.
    /// Hotkeys arrive as WM_HOTKEY posted to the app, so no keys reach the focused program; the injected Space is swallowed by the
    /// picker's hook. settings.json and clipboard text are put back afterwards.
    /// </summary>
    static int Tray(string outDir, Settings s)
    {
        if (Process.GetProcessesByName("WindowClip").Any(p => p.Id != Environment.ProcessId))
            throw new InvalidOperationException("quit the running WindowClip first: it owns the hotkeys this probe needs");
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        // An exception inside a window procedure otherwise becomes a WinForms error dialog and the probe just times out.
        Application.ThreadException += (_, e) => Console.WriteLine("FAIL in a window procedure: " + e.Exception);
        byte[]? savedSettings = File.Exists(Settings.FilePath) ? File.ReadAllBytes(Settings.FilePath) : null;
        string? savedClip = Clipboard.ContainsText() ? Clipboard.GetText() : null;
        s.OutputDir = outDir;
        s.PopupCloseAfterSec = 60;
        var tray = new TrayApp(s);
        int code = 1;
        SynchronizationContext.Current!.Post(async _ =>
        {
            try { await TrayFlow(tray, outDir); code = 0; }
            catch (Exception e) { Console.WriteLine("FAIL " + e.Message); }
            finally
            {
                foreach (var f in Application.OpenForms.Cast<Form>().ToList()) f.Close();
                tray.Dispose();
                Application.ExitThread();
            }
        }, null);
        try { Application.Run(tray); }
        finally
        {
            if (savedSettings != null) File.WriteAllBytes(Settings.FilePath, savedSettings);
            if (savedClip != null) Clipboard.SetText(savedClip);
        }
        return code;
    }

    static async Task TrayFlow(TrayApp tray, string outDir)
    {
        var s = tray.CurrentSettings;
        foreach (var hk in new[] { s.RecordHotkey, s.BufferHotkey, s.SaveClipHotkey })
            if (!tray.Hotkeys.IsRegistered(hk)) throw new InvalidOperationException($"{hk} did not register");
        Console.WriteLine("OK hotkeys registered");

        tray.Hotkeys.Fire(s.RecordHotkey);
        await Until(() => WindowPicker.Active, 2000, "picker to open after the record hotkey");
        Native.keybd_event((byte)Keys.Space, 0, 0, 0);
        Native.keybd_event((byte)Keys.Space, 0, Native.KEYEVENTF_KEYUP, 0);
        await Until(() => tray.CurrentRecording is { GotFrames: true }, 6000, "recording to start and get frames after Space");
        var target = tray.CurrentRecording!.Target;
        Console.WriteLine($"OK Space picked {target.Name}; recording");
        await Task.Delay(3000);

        tray.Hotkeys.Fire(s.RecordHotkey);
        await Until(() => Application.OpenForms.OfType<ClipPopup>().Any(), 15000, "popup after the second record hotkey");
        var popup = Application.OpenForms.OfType<ClipPopup>().Single();
        string clip = new DirectoryInfo(outDir).GetFiles("*.mp4").OrderByDescending(f => f.LastWriteTimeUtc).First().FullName;
        double dur = await Ffmpeg.DurationSecAsync(clip);
        if (dur is < 2.5 or > 4.5) throw new InvalidOperationException($"recording is {dur:0.00} s, expected about 3");
        Console.WriteLine($"OK popup for {Path.GetFileName(clip)} ({dur:0.00} s)");

        var gif = popup.Controls.OfType<Button>().Single(b => b.Text == "GIF");
        gif.PerformClick();
        string gifPath = Exporter.OutputPath(clip, ExportKind.Gif);
        await Until(() => Clipboard.ContainsFileDropList() && Clipboard.GetFileDropList().Contains(gifPath), 30000, "GIF on the clipboard");
        Console.WriteLine($"OK GIF button: {new FileInfo(gifPath).Length / 1024} KB on the clipboard");
        popup.Close();

        tray.OpenSettings();
        var form = Application.OpenForms.OfType<SettingsForm>().Single();
        if (tray.Hotkeys.IsRegistered(s.RecordHotkey)) throw new InvalidOperationException("hotkeys stayed registered while Settings is open");
        var all = Descendants(form).ToList();
        all.OfType<ComboBox>().Single(c => c.Items.Contains("Balanced")).SelectedItem = "Balanced";
        all.OfType<NumericUpDown>().Single(n => n.Maximum == 3600).Value = 45;
        all.OfType<Button>().Single(b => b.Text == "Save").PerformClick();
        await Until(() => form.IsDisposed, 2000, "Settings to close on Save");

        var live = tray.CurrentSettings;
        var onDisk = Settings.Load();
        if (live.CaptureQp != 26 || live.ClipSeconds != 45) throw new InvalidOperationException($"live settings not applied: QP {live.CaptureQp}, clip {live.ClipSeconds} s");
        if (onDisk.CaptureQp != 26 || onDisk.ClipSeconds != 45) throw new InvalidOperationException($"settings.json not saved: QP {onDisk.CaptureQp}, clip {onDisk.ClipSeconds} s");
        if (!tray.Hotkeys.IsRegistered(live.RecordHotkey)) throw new InvalidOperationException("hotkeys not registered again after Save");
        Console.WriteLine("OK Settings Save: Balanced (QP 26) and 45 s are live and in settings.json; hotkeys back on");
    }

    static IEnumerable<Control> Descendants(Control c) => c.Controls.Cast<Control>().SelectMany(x => Descendants(x).Prepend(x));

    static async Task Until(Func<bool> done, int ms, string what)
    {
        var sw = Stopwatch.StartNew();
        while (!done())
        {
            if (sw.ElapsedMilliseconds > ms) throw new TimeoutException($"waited {ms} ms for {what}");
            await Task.Delay(50);
        }
    }

    /// <summary>Video exports must be multiples of 16 on both sides; anything else came out with a green edge in Brave (see Exporter.Align).</summary>
    static async Task CheckAligned(ExportKind kind, string path)
    {
        if (kind == ExportKind.Gif) return;
        var info = await Exporter.ProbeAsync(path);
        if (info.Width % Exporter.Align != 0 || info.Height % Exporter.Align != 0)
            throw new InvalidOperationException($"{Path.GetFileName(path)} is {info.Width}x{info.Height}, not a multiple of {Exporter.Align}");
    }

    /// <summary>
    /// The editor as a person uses it, in a window placed off-screen: waits for the clip to play, moves the playhead and presses I and O
    /// on the page, ticks No sound, clicks an export button, then checks the file's length, size and sound. Saves the window before
    /// and after the export (editor-loaded.png, editor-done.png in outDir).
    /// </summary>
    static int Editor(string file, string outDir, double start, double end, ExportKind kind, bool mute, Settings s)
    {
        Directory.CreateDirectory(outDir);
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        int code = 1;
        var f = new EditorForm(file, s) { StartPosition = FormStartPosition.Manual, Location = new Point(-20000, -20000), ShowInTaskbar = false };
        f.Shown += async (_, _) =>
        {
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var (w, h) = await f.Loaded.Task.WaitAsync(TimeSpan.FromSeconds(20));
                Console.WriteLine($"OK editor loaded {Path.GetFileName(file)} ({w}x{h}) in {sw.Elapsed.TotalSeconds:0.0}s");
                await Task.Delay(1500); // the filmstrip lands after the video
                await Shot(f, Path.Combine(outDir, "editor-loaded.png"));
                string js = string.Create(CultureInfo.InvariantCulture, $$"""
                    (() => {
                      const key = k => dispatchEvent(new KeyboardEvent('keydown', { key: k, bubbles: true }));
                      const v = document.getElementById('v');
                      v.currentTime = {{end}}; key('o');
                      v.currentTime = {{start}}; key('i');
                      if ({{(mute ? "true" : "false")}}) document.getElementById('mute').click();
                      document.querySelector('.export[data-kind="{{kind}}"]').click();
                      return document.getElementById('kept').textContent;
                    })()
                    """);
                string kept = await f.Core!.ExecuteScriptAsync(js);
                Console.WriteLine($"OK editor kept {kept}, exporting {kind}{(mute ? " without sound" : "")}");
                sw.Restart();
                string path = await f.Exported.Task.WaitAsync(TimeSpan.FromMinutes(5)) ?? throw new InvalidOperationException("export failed; see log.txt");
                await Task.Delay(300);
                await Shot(f, Path.Combine(outDir, "editor-done.png"));
                await CheckAligned(kind, path);
                var info = await Exporter.ProbeAsync(path);
                // A GIF's frames are 1/15 s apart and a cut lands on the frame before; video cuts land within a frame or two.
                double tol = kind == ExportKind.Gif ? 0.2 : 0.12;
                if (Math.Abs(info.DurationSec - (end - start)) > tol) throw new InvalidOperationException($"export is {info.DurationSec:0.00}s, expected {end - start:0.00}s");
                if (mute && info.HasAudio) throw new InvalidOperationException("export still has sound after No sound");
                Console.WriteLine($"OK editor {kind} {info.Width}x{info.Height} {info.DurationSec:0.00}s{(info.HasAudio ? " with sound" : " silent")} " +
                                  $"{new FileInfo(path).Length / 1e6:0.00} MB in {sw.Elapsed.TotalSeconds:0.0}s -> {path}");
                code = 0;
            }
            catch (Exception e)
            {
                // Say what the page itself saw: a video that never loads gives no other clue.
                string page = f.Core == null ? "no WebView2" : await f.Core.ExecuteScriptAsync(
                    "(() => { const v = document.getElementById('v'); return JSON.stringify({ src: v.src, ready: v.readyState, net: v.networkState, err: v.error?.code, " +
                    "msg: v.error?.message, shown: document.getElementById('empty').textContent, status: document.getElementById('status').textContent }); })()");
                Console.WriteLine($"FAIL editor: {e.Message} page {page}");
            }
            finally { f.Close(); Application.ExitThread(); }
        };
        f.Show();
        Application.Run(new ApplicationContext());
        return code;
    }

    static async Task Shot(EditorForm f, string png)
    {
        using (var fs = File.Create(png)) await f.Core!.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, fs);
        Console.WriteLine($"OK editor shot -> {png}");
    }

    /// <summary>Idle, buffering and recording tray icons at 16, 20, 24 and 32 px, 1:1 and 8x, on a dark and a light taskbar.</summary>
    static void TrayIcons(string png)
    {
        int[] sizes = [16, 20, 24, 32];
        Color[] states = [TrayApp.Idle, TrayApp.Armed, TrayApp.OnAir];
        const int Zoom = 8, Cell = 32 * Zoom + 16;
        using var sheet = new Bitmap(sizes.Length * Cell + 16, states.Length * 2 * (Cell + 48));
        using var g = Graphics.FromImage(sheet);
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
        int y = 0;
        foreach (var bg in new[] { Color.FromArgb(0x1C, 0x1C, 0x1C), Color.FromArgb(0xEE, 0xEE, 0xEE) })
            foreach (var st in states)
            {
                using (var b = new SolidBrush(bg)) g.FillRectangle(b, 0, y, sheet.Width, Cell + 48);
                for (int i = 0; i < sizes.Length; i++)
                {
                    using var icon = TrayApp.TallyBitmap(st, sizes[i]);
                    g.DrawImage(icon, 16 + i * Cell, y + 8);
                    g.DrawImage(icon, new Rectangle(16 + i * Cell, y + 48, sizes[i] * Zoom, sizes[i] * Zoom));
                }
                y += Cell + 48;
            }
        sheet.Save(png);
        Console.WriteLine($"OK tray icons -> {png}");
    }

    static void SettingsShot(string png, Settings s) =>
        Shoot(() => Application.OpenForms.OfType<SettingsForm>().Single(), png, () => new SettingsForm(s, _ => [], false).Show());

    /// <summary>Runs a message loop, opens a window, and after 2 s saves what it draws. PrintWindow rather than a screen copy:
    /// a fullscreen game on top made the screen copy save the game instead.</summary>
    static void Shoot(Func<Form> find, string png, Action open)
    {
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        var timer = new System.Windows.Forms.Timer { Interval = 2000 };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            var f = find();
            using var bmp = new Bitmap(f.Width, f.Height);
            using (var g = Graphics.FromImage(bmp))
            {
                IntPtr hdc = g.GetHdc();
                bool drawn = Native.PrintWindow(f.Handle, hdc, Native.PW_RENDERFULLCONTENT);
                g.ReleaseHdc(hdc);
                if (!drawn) throw new InvalidOperationException($"PrintWindow failed for {f.GetType().Name}");
            }
            bmp.Save(png);
            Console.WriteLine($"OK {f.GetType().Name} {f.Width}x{f.Height} -> {png}");
            Application.ExitThread();
        };
        timer.Start();
        open();
        Application.Run(new ApplicationContext());
    }

    static async Task Report(string name, string mp4, double expectSec, double toleranceSec)
    {
        double dur = await Ffmpeg.DurationSecAsync(mp4);
        if (Math.Abs(dur - expectSec) > toleranceSec)
            throw new InvalidOperationException($"{name}: expected about {expectSec:0.0}s, got {dur:0.00}s ({mp4})");
        Console.WriteLine($"OK {name} {dur:0.00}s {new FileInfo(mp4).Length / 1024} KB -> {mp4}");
    }
}
