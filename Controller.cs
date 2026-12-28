using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Text.Json;
using System.Windows.Forms;
using System.Windows.Threading;
using Microsoft.Win32;
using NAudio.Wave;

namespace Gooya;

public sealed class Settings
{
    public string Language { get; set; } = "fa";
    public int Key { get; set; } = 0xA3;   // right Ctrl
    public int Mods { get; set; }

    private static string File_ => Path.Combine(AppContext.BaseDirectory, "settings.json");

    public static Settings Load()
    {
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(File_)) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    public void Save()
    {
        try { File.WriteAllText(File_, JsonSerializer.Serialize(this)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>Tray icon, microphone, and the flow between hotkey, recognizer, overlay and typing.</summary>
public sealed class Controller : IDisposable
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private readonly Settings _settings = Settings.Load();
    private readonly Overlay _overlay = new();
    private readonly Recognizer _recognizer;
    private readonly Hotkeys _hotkeys;
    private readonly NotifyIcon _tray = new();
    private readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer _hideTimer = new();
    private readonly DispatcherTimer _silenceTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private WaveInEvent? _mic;
    private int _id, _cancelled;
    private bool _listening;
    private string _lastText = "", _lastPreview = "";

    public Controller()
    {
        _recognizer = new Recognizer(Path.Combine(AppContext.BaseDirectory, "assets"));
        // text is typed even if the next recording has already begun; only cancelled recordings are dropped
        _recognizer.Committed += (id, text) => _ui.BeginInvoke(() =>
        {
            if (id <= _cancelled) return;
            _lastText += text;
            _ = Typer.Type(text);
        });
        _recognizer.Preview += (id, text) => On(id, () =>
        {
            if (text.Length == 0 || text == _lastPreview) return;
            _lastPreview = text;
            _overlay.SetText(text);
            if (_listening) { _silenceTimer.Stop(); _silenceTimer.Start(); }
        });
        _recognizer.LanguageDetected += (id, lang) => On(id, () => _overlay.SetLanguage(Label(lang)));
        _recognizer.Finished += (id, any) => On(id, () =>
        {
            _overlay.SetBusy(false);
            if (!any) _overlay.SetText(Say("صدایی نشنیدم", "I didn't hear anything"), true);
            HideIn(any ? 500 : 1200);
        });
        _recognizer.Failed += (id, message) => On(id, () =>
        {
            StopMic();
            _listening = false;
            _overlay.Appear();
            _overlay.SetBusy(false);
            _overlay.SetText(message, true);
            HideIn(4000);
        });

        _hotkeys = new Hotkeys(new Shortcut(_settings.Key, _settings.Mods)) { IsListening = () => _listening };
        _hotkeys.Toggle += () => { if (_listening) Stop(); else Start(); };
        _hotkeys.HoldStart += Start;
        _hotkeys.HoldEnd += Stop;
        _hotkeys.Cancel += Cancel;
        _hotkeys.CycleLanguage += CycleLanguage;
        _overlay.LanguageClicked += CycleLanguage;
        _overlay.StopClicked += Stop;

        _hideTimer.Tick += (_, _) => { _hideTimer.Stop(); _overlay.Disappear(); };
        _silenceTimer.Tick += (_, _) => Stop();

        _tray.Icon = MicIcon();
        _tray.Visible = true;
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) { if (_listening) Stop(); else Start(); } };
        BuildMenu();
        _recognizer.Warm(_settings.Language);

        _overlay.Appear();
        _overlay.SetLanguage(Label(_settings.Language));
        _overlay.SetText(Say($"گویا آماده‌ست · {_hotkeys.Talk}", $"Gooya is ready · {_hotkeys.Talk}"), true);
        HideIn(2500);
    }

    private void On(int id, Action action) => _ui.BeginInvoke(() => { if (id == _id) action(); });

    private string Say(string fa, string en) => _settings.Language == "en" ? en : fa;

    private static string Label(string lang) => lang switch { "fa" => "فارسی", "en" => "EN", _ => "AUTO" };

    private void HideIn(int ms)
    {
        _hideTimer.Stop();
        _hideTimer.Interval = TimeSpan.FromMilliseconds(ms);
        _hideTimer.Start();
    }

    private void Start()
    {
        if (_listening) return;
        _hideTimer.Stop();
        int id = ++_id;
        _lastText = _lastPreview = "";
        _listening = true;
        _overlay.SetBusy(false);
        _overlay.SetLevel(0);
        _overlay.SetLanguage(Label(_settings.Language));
        _overlay.SetText(Say("بگو، گوش می‌دم…", "Listening…"), true);
        _overlay.Appear();
        _recognizer.Start(id, _settings.Language);
        try
        {
            _mic = new WaveInEvent { WaveFormat = new WaveFormat(16000, 16, 1), BufferMilliseconds = 60, NumberOfBuffers = 4 };
            _mic.DataAvailable += (_, e) =>
            {
                var pcm = new float[e.BytesRecorded / 2];
                double sum = 0;
                for (int i = 0; i < pcm.Length; i++)
                {
                    pcm[i] = BitConverter.ToInt16(e.Buffer, i * 2) / 32768f;
                    sum += pcm[i] * pcm[i];
                }
                if (pcm.Length == 0) return;
                double db = 10 * Math.Log10(sum / pcm.Length + 1e-10);
                _ui.BeginInvoke(() => { if (id == _id && _listening) _overlay.SetLevel((db + 55) / 40); });
                _recognizer.Audio(id, pcm);
            };
            // Stop once the last buffer has been delivered, so the final word is not cut off
            _mic.RecordingStopped += (s, e) =>
            {
                _recognizer.Stop(id);
                (s as IDisposable)?.Dispose();
                if (e.Exception != null) _ui.BeginInvoke(() => { if (id == _id) ShowMicError(); });
            };
            _mic.StartRecording();
            _silenceTimer.Start();
        }
        catch (Exception)   // no microphone, or blocked in Windows privacy settings
        {
            _mic?.Dispose();
            _mic = null;
            _listening = false;
            _recognizer.Cancel();
            ShowMicError();
        }
    }

    private void ShowMicError()
    {
        _listening = false;
        _overlay.SetText(Say("میکروفون در دسترس نیست", "Microphone is not available"), true);
        HideIn(3000);
    }

    private void StopMic()
    {
        _silenceTimer.Stop();
        var mic = _mic;
        _mic = null;
        mic?.StopRecording();
    }

    private void Stop()
    {
        if (!_listening) return;
        _listening = false;
        _overlay.SetBusy(true);
        StopMic();
    }

    private void Cancel()
    {
        _listening = false;
        _cancelled = _id++;  // ignore whatever is still on its way
        StopMic();
        _recognizer.Cancel();
        _overlay.Disappear();
    }

    private void CycleLanguage() => SetLanguage(_settings.Language switch { "fa" => "en", "en" => "auto", _ => "fa" });

    private void SetLanguage(string lang)
    {
        bool restart = _listening;
        if (restart) Stop();
        _settings.Language = lang;
        _settings.Save();
        BuildMenu();
        _recognizer.Warm(lang);
        if (restart) { Start(); return; }
        _overlay.SetBusy(false);
        _overlay.SetLanguage(Label(lang));
        _overlay.SetText(lang switch { "fa" => "زبان: فارسی", "en" => "Language: English", _ => "تشخیص خودکار زبان" }, true);
        _overlay.Appear();
        HideIn(1200);
    }

    private void SetShortcut(Shortcut s)
    {
        _hotkeys.Talk = s;
        _settings.Key = s.Key;
        _settings.Mods = s.Mods;
        _settings.Save();
        BuildMenu();
        _overlay.SetText(Say($"کلید جدید: {s}", $"Shortcut: {s}"), true);
        _overlay.Appear();
        HideIn(1800);
    }

    private void BuildMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem($"گویا — {_hotkeys.Talk}") { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());

        foreach (var (code, name) in new[] { ("fa", "فارسی"), ("en", "English"), ("auto", "تشخیص خودکار (Auto)") })
            menu.Items.Add(new ToolStripMenuItem(name, null, (_, _) => SetLanguage(code)) { Checked = _settings.Language == code });
        menu.Items.Add(new ToolStripMenuItem("تغییر سریع زبان: Ctrl + Alt + L") { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());

        var keys = new ToolStripMenuItem("کلید میانبر");
        var presets = new List<Shortcut> { new(0xA3, 0), new(0x20, 3), new(0x78, 0) };
        foreach (var s in presets)
            keys.DropDownItems.Add(new ToolStripMenuItem(s.ToString(), null, (_, _) => SetShortcut(s)) { Checked = _hotkeys.Talk == s });
        keys.DropDownItems.Add(new ToolStripMenuItem("کلید دلخواه…", null, (_, _) =>
        {
            Cancel();
            _overlay.SetText(Say("کلید جدید رو بزن (Esc: انصراف)", "Press the new shortcut (Esc: cancel)"), true);
            _hideTimer.Stop();
            _overlay.Appear();
            _hotkeys.Capture = SetShortcut;
        }));
        menu.Items.Add(keys);

        menu.Items.Add(new ToolStripMenuItem("کپی آخرین متن", null, (_, _) =>
        {
            if (_lastText.Trim().Length > 0) Clipboard.SetText(_lastText.Trim());
        }));

        using (var run = Registry.CurrentUser.OpenSubKey(RunKey))
        {
            bool on = run?.GetValue("Gooya") != null;
            menu.Items.Add(new ToolStripMenuItem("اجرا با روشن شدن ویندوز", null, (_, _) =>
            {
                using var key = Registry.CurrentUser.CreateSubKey(RunKey);
                if (on) key.DeleteValue("Gooya", false);
                else key.SetValue("Gooya", $"\"{Environment.ProcessPath}\"");
                BuildMenu();
            }) { Checked = on });
        }

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("خروج", null, (_, _) => System.Windows.Application.Current.Shutdown());

        var old = _tray.ContextMenuStrip;
        _tray.ContextMenuStrip = menu;
        if (old != null) _ui.BeginInvoke(old.Dispose);
        _tray.Text = $"گویا · {Label(_settings.Language)} · {_hotkeys.Talk}";
    }

    private static Icon MicIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var back = new SolidBrush(Color.FromArgb(99, 102, 241));
            g.FillEllipse(back, 0, 0, 31, 31);
            using var pen = new Pen(Color.White, 2.5f);
            g.FillEllipse(Brushes.White, 12, 6, 8, 8);
            g.FillRectangle(Brushes.White, 12, 10, 8, 6);
            g.FillEllipse(Brushes.White, 12, 12, 8, 8);
            g.DrawArc(pen, 9, 9, 14, 15, 0, 180);
            g.DrawLine(pen, 16, 24, 16, 27);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    public void Dispose()
    {
        Cancel();
        _hotkeys.Dispose();
        _recognizer.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
    }
}
