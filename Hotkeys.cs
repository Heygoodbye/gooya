using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Windows.Threading;

namespace Gooya;

/// <summary>A shortcut: a main key plus modifier flags (1 Ctrl, 2 Alt, 4 Shift, 8 Win).
/// A lone modifier key (e.g. right Ctrl) has Mods = 0.</summary>
public record struct Shortcut(int Key, int Mods)
{
    public bool IsLoneModifier => Mods == 0 && Flag(Key) != 0;

    public static int Flag(int vk) => vk switch
    {
        0xA2 or 0xA3 or 0x11 => 1,
        0xA4 or 0xA5 or 0x12 => 2,
        0xA0 or 0xA1 or 0x10 => 4,
        0x5B or 0x5C => 8,
        _ => 0,
    };

    public override string ToString()
    {
        var parts = new List<string>();
        if ((Mods & 1) != 0) parts.Add("Ctrl");
        if ((Mods & 2) != 0) parts.Add("Alt");
        if ((Mods & 4) != 0) parts.Add("Shift");
        if ((Mods & 8) != 0) parts.Add("Win");
        parts.Add(Key switch
        {
            0xA3 => "Right Ctrl", 0xA2 => "Left Ctrl", 0xA5 => "Right Alt", 0xA4 => "Left Alt",
            0xA1 => "Right Shift", 0xA0 => "Left Shift", 0x5B => "Left Win", 0x5C => "Right Win",
            _ => ((Keys)Key).ToString(),
        });
        return string.Join(" + ", parts);
    }
}

/// <summary>Global keyboard hook: tap the shortcut to start / stop, or hold it to talk.</summary>
public sealed class Hotkeys : IDisposable
{
    private readonly Native.HookProc _proc;
    private readonly IntPtr _hook;
    private readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer _holdTimer;
    private readonly HashSet<int> _down = new();
    private bool _armed, _holding, _spoiled, _swallow;
    private DateTime _pressed;

    public Shortcut Talk { get; set; }
    public Func<bool> IsListening { get; set; } = () => false;
    public Action<Shortcut>? Capture { get; set; }    // set to record a new shortcut

    public event Action? Toggle;
    public event Action? HoldStart;
    public event Action? HoldEnd;
    public event Action? Cancel;
    public event Action? CycleLanguage;

    public Hotkeys(Shortcut talk)
    {
        Talk = talk;
        _holdTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _holdTimer.Tick += (_, _) =>
        {
            _holdTimer.Stop();
            if (!_armed || _spoiled || IsListening()) return;
            _holding = true;
            HoldStart?.Invoke();
        };
        _proc = Hook;
        _hook = Native.SetWindowsHookEx(13, _proc, Native.GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero) throw new InvalidOperationException("Could not install the keyboard hook.");
    }

    private void Raise(Action? a) { if (a != null) _ui.BeginInvoke(a); }

    private int Modifiers()
    {
        int m = 0;
        foreach (int k in _down) m |= Shortcut.Flag(k);
        return m;
    }

    private IntPtr Hook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var k = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
            if ((k.flags & 0x10) == 0)   // ignore injected input, including our own typing
            {
                int msg = (int)wParam;
                bool down = msg is 0x100 or 0x104;
                if (Handle(k.vkCode, down)) return (IntPtr)1;
            }
        }
        return Native.CallNextHookEx(_hook, code, wParam, lParam);
    }

    /// <returns>true to swallow the key</returns>
    internal bool Handle(int vk, bool down)
    {
        bool repeat = down && _down.Contains(vk);
        // drop keys whose release we never saw (lock screen, UAC prompt)
        _down.RemoveWhere(k => k != vk && (Native.GetAsyncKeyState(k) & 0x8000) == 0);
        if (down) _down.Add(vk); else _down.Remove(vk);

        if (Capture != null) return Record(vk, down, repeat);

        if (down && !repeat && vk == 0x1B && IsListening()) { Raise(Cancel); return true; }
        if (down && !repeat && vk == 'L' && Modifiers() == 3 && Talk != new Shortcut('L', 3)) { Raise(CycleLanguage); return true; }

        var talk = Talk;
        if (vk == talk.Key)
        {
            bool lone = talk.IsLoneModifier;
            if (down)
            {
                if (repeat) return _swallow;
                _swallow = false;
                if (!lone && Modifiers() != talk.Mods) return false;
                if (lone && _down.Count > 1) return false;
                _armed = true; _holding = false; _spoiled = false; _swallow = !lone;
                _pressed = DateTime.UtcNow;
                if (lone) _holdTimer.Start();
                else if (!IsListening()) { _holding = true; Raise(HoldStart); }
                else { Raise(Toggle); _armed = false; }
                return !lone;
            }
            _holdTimer.Stop();
            if (!_armed) return false;
            _armed = false;
            bool quick = (DateTime.UtcNow - _pressed).TotalMilliseconds < 400;
            if (lone)
            {
                if (_holding) Raise(HoldEnd);
                else if (!_spoiled) Raise(Toggle);
            }
            else if (!quick) Raise(HoldEnd);   // held: push-to-talk; quick tap: keep listening
            return !lone;
        }

        // another key while a lone modifier is down means it is a normal shortcut (Ctrl+C), not us
        if (down && _armed && talk.IsLoneModifier)
        {
            _spoiled = true;
            _holdTimer.Stop();
            if (_holding) { _holding = false; _armed = false; Raise(Cancel); }
        }
        return false;
    }

    private int _captureCandidate;

    private bool Record(int vk, bool down, bool repeat)
    {
        if (down)
        {
            if (repeat) return true;
            if (Shortcut.Flag(vk) != 0) { _captureCandidate = vk; return false; }
            var done = Capture!;
            Capture = null;
            var s = vk == 0x1B ? Talk : new Shortcut(vk, Modifiers());
            _ui.BeginInvoke(() => done(s));
            return true;
        }
        if (vk == _captureCandidate && Modifiers() == 0)
        {
            var done = Capture!;
            Capture = null;
            _captureCandidate = 0;
            var s = new Shortcut(vk, 0);
            _ui.BeginInvoke(() => done(s));
        }
        return false;
    }

    public void Dispose()
    {
        _holdTimer.Stop();
        Native.UnhookWindowsHookEx(_hook);
    }
}
