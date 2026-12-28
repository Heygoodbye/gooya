using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NAudio.Wave;

namespace Gooya;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // "Transcript with Gooya" from the right-click menu (--quit: close the window when done)
        if (args.Length >= 2 && args[0] == "--file")
        {
            var window = new FileWindow(args[1], args.Length > 2 && args[2] == "--quit");
            if (args.Length == 4 && args[2] == "--snapshot") window.SnapshotTo = args[3];   // diagnostics
            return new System.Windows.Application().Run(window);
        }
        if (args.Length == 1 && args[0] is "--register" or "--unregister")
        {
            ExplorerMenu.Set(args[0] == "--register");
            return 0;
        }
        // diagnostics: Gooya.exe --transcribe in.wav fa|en|auto out.txt
        if (args.Length == 4 && args[0] == "--transcribe") return Transcribe(args[1], args[2], args[3]);
        // diagnostics: Gooya.exe --stream in.wav fa|en|auto out.txt   (the live pipeline, in real time)
        if (args.Length == 4 && args[0] == "--stream") return Stream(args[1], args[2], args[3]);
        // diagnostics: Gooya.exe --keytest out.txt   (the shortcut state machine)
        if (args.Length == 2 && args[0] == "--keytest") return KeyTest(args[1]);
        // diagnostics: Gooya.exe --snapshot out.png   (renders the overlay)
        if (args.Length == 2 && args[0] == "--snapshot") return Snapshot(args[1]);
        // diagnostics: Gooya.exe --typetest out.txt   (types into its own test window)
        if (args.Length == 2 && args[0] == "--typetest") return TypeTest(args[1]);

        using var once = new Mutex(true, "Gooya.SingleInstance", out bool first);
        if (!first) return 0;

        var app = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        System.Windows.Forms.Application.EnableVisualStyles();
        Controller? controller = null;
        app.Startup += (_, _) => controller = new Controller();
        app.Exit += (_, _) => controller?.Dispose();
        app.DispatcherUnhandledException += (_, e) =>
        {
            File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "error.log"), $"{DateTime.Now:s} {e.Exception}\n");
            e.Handled = controller != null;
        };
        return app.Run();
    }

    private static int Transcribe(string wav, string lang, string output)
    {
        try
        {
            float[] pcm;
            using (var reader = new WaveFileReader(wav))
            {
                if (reader.WaveFormat.SampleRate != 16000 || reader.WaveFormat.Channels != 1 || reader.WaveFormat.BitsPerSample != 16)
                    throw new InvalidDataException("need 16 kHz mono 16-bit WAV");
                var bytes = new byte[reader.Length];
                int n = reader.Read(bytes, 0, bytes.Length);
                pcm = Enumerable.Range(0, n / 2).Select(i => BitConverter.ToInt16(bytes, i * 2) / 32768f).ToArray();
            }
            var clock = System.Diagnostics.Stopwatch.StartNew();
            using var engine = new Engine(Path.Combine(AppContext.BaseDirectory, "assets"));
            var detected = lang == "auto" ? engine.Detect(pcm) ?? "en" : lang;
            engine.Model(detected);
            double load = clock.Elapsed.TotalSeconds;
            clock.Restart();
            var text = engine.Transcribe(detected, pcm);
            File.WriteAllText(output,
                $"lang={detected}\naudio={pcm.Length / 16000.0:F1}s load={load:F2}s decode={clock.Elapsed.TotalSeconds:F2}s\n{text}\n");
            return 0;
        }
        catch (Exception e)
        {
            File.WriteAllText(output, e.ToString());
            return 1;
        }
    }

    private static int Stream(string wav, string lang, string output)
    {
        using var reader = new WaveFileReader(wav);
        var bytes = new byte[reader.Length];
        int n = reader.Read(bytes, 0, bytes.Length) / 2;
        var log = new System.Text.StringBuilder();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var done = new ManualResetEventSlim();
        using var recognizer = new Recognizer(Path.Combine(AppContext.BaseDirectory, "assets"));
        void Note(string kind, string text) { lock (log) log.AppendLine($"{clock.Elapsed.TotalSeconds,6:F2}s {kind}: {text}"); }
        recognizer.Committed += (_, t) => Note("TYPE", t);
        recognizer.Preview += (_, t) => Note("preview", t);
        recognizer.Failed += (_, t) => { Note("error", t); done.Set(); };
        recognizer.Finished += (_, _) => { Note("finished", ""); done.Set(); };
        recognizer.Warm(lang);
        recognizer.Start(1, lang);
        Thread.Sleep(2000);
        clock.Restart();
        for (int i = 0; i < n; i += 960)
        {
            var pcm = new float[Math.Min(960, n - i)];
            for (int k = 0; k < pcm.Length; k++) pcm[k] = BitConverter.ToInt16(bytes, (i + k) * 2) / 32768f;
            recognizer.Audio(1, pcm);
            var ahead = (i + 960) / 16000.0 - clock.Elapsed.TotalSeconds;
            if (ahead > 0) Thread.Sleep(TimeSpan.FromSeconds(ahead));
        }
        Note("audio end", "");
        recognizer.Stop(1);
        done.Wait(60000);
        lock (log) File.WriteAllText(output, log.ToString());
        return 0;
    }

    private static int KeyTest(string output)
    {
        var app = new System.Windows.Application();
        app.Startup += async (_, _) =>
        {
            var seen = new System.Collections.Generic.List<string>();
            bool listening = false;
            using var keys = new Hotkeys(new Shortcut(0xA3, 0)) { IsListening = () => listening };
            keys.Toggle += () => { seen.Add("toggle"); listening = !listening; };
            keys.HoldStart += () => { seen.Add("start"); listening = true; };
            keys.HoldEnd += () => { seen.Add("end"); listening = false; };
            keys.Cancel += () => { seen.Add("cancel"); listening = false; };
            var log = new System.Text.StringBuilder();
            async System.Threading.Tasks.Task Check(string name, string expected, params (int key, bool down, int wait)[] steps)
            {
                seen.Clear();
                foreach (var s in steps) { keys.Handle(s.key, s.down); await System.Threading.Tasks.Task.Delay(s.wait); }
                var got = string.Join(",", seen);
                log.AppendLine($"{(got == expected ? "PASS" : "FAIL")} {name}: {got}");
            }
            await Check("tap starts", "toggle", (0xA3, true, 80), (0xA3, false, 50));
            await Check("tap stops", "toggle", (0xA3, true, 80), (0xA3, false, 50));
            await Check("hold to talk", "start,end", (0xA3, true, 700), (0xA3, false, 50));
            await Check("Ctrl+C is left alone", "", (0xA3, true, 50), ('C', true, 50), ('C', false, 50), (0xA3, false, 50));
            File.WriteAllText(output, log.ToString());
            app.Shutdown();
        };
        return app.Run();
    }

    private static int Snapshot(string png)
    {
        var app = new System.Windows.Application();
        app.Startup += (_, _) =>
        {
            var overlay = new Overlay();
            overlay.SetLanguage("فارسی");
            overlay.SetText("سلام، این یک متن آزمایشی برای گویا است.");
            overlay.SetLevel(0.8);
            overlay.Appear();
            var wait = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            wait.Tick += (_, _) =>
            {
                wait.Stop();
                var bmp = new RenderTargetBitmap(1240, 300, 192, 192, PixelFormats.Pbgra32);
                bmp.Render((Visual)overlay.Content);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bmp));
                using (var file = File.Create(png)) encoder.Save(file);
                app.Shutdown();
            };
            wait.Start();
        };
        return app.Run();
    }

    private static int TypeTest(string output)
    {
        const string sample = "سلام دنیا، می‌خوام تست کنم. Hello world 123!";
        var app = new System.Windows.Application();
        app.Startup += (_, _) =>
        {
            var box = new System.Windows.Controls.TextBox { FontSize = 18 };
            var window = new Window { Content = box, Width = 520, Height = 120, Title = "Gooya type test", Topmost = true };
            var overlay = new Overlay();
            window.Show();
            window.Activate();
            box.Focus();
            var wait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            wait.Tick += async (_, _) =>
            {
                wait.Stop();
                overlay.SetText("test");
                overlay.Appear();   // must not steal focus
                await System.Threading.Tasks.Task.Delay(500);
                var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
                if (Native.GetForegroundWindow() != handle)
                {
                    // a background launch may not take the foreground by itself: click into our own box
                    var p = box.PointToScreen(new System.Windows.Point(box.ActualWidth / 2, box.ActualHeight / 2));
                    Native.SetCursorPos((int)p.X, (int)p.Y);
                    Native.mouse_event(2, 0, 0, 0, IntPtr.Zero);
                    Native.mouse_event(4, 0, 0, 0, IntPtr.Zero);
                    await System.Threading.Tasks.Task.Delay(400);
                }
                if (Native.GetForegroundWindow() != handle)
                {
                    File.WriteAllText(output, "SKIPPED: test window is not in the foreground");
                }
                else
                {
                    await Typer.Type(sample);
                    await System.Threading.Tasks.Task.Delay(600);
                    File.WriteAllText(output, $"{(box.Text == sample ? "PASS" : "FAIL")}\n{box.Text}");
                }
                app.Shutdown();
            };
            wait.Start();
        };
        return app.Run();
    }
}
