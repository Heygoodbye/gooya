using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Gooya;

/// <summary>Types text into whatever has keyboard focus, as Unicode (independent of the keyboard layout).</summary>
public static class Typer
{
    private static Task _last = Task.CompletedTask;

    /// <summary>Queued, so chunks arrive in order. Call from the UI thread.</summary>
    public static Task Type(string text) => _last = Send(_last, text);

    private static async Task Send(Task previous, string text)
    {
        await previous;
        // typing while Ctrl / Alt / Win is held would fire shortcuts in the target app
        for (int i = 0; i < 500 && ModifierDown(); i++) await Task.Delay(20);
        if (ModifierDown()) return;
        const int chunk = 40;
        for (int start = 0; start < text.Length; start += chunk)
        {
            var inputs = new List<Native.INPUT>();
            foreach (char c in text.Substring(start, Math.Min(chunk, text.Length - start)))
            {
                inputs.Add(Key(c, 0x0004));            // KEYEVENTF_UNICODE
                inputs.Add(Key(c, 0x0004 | 0x0002));   // + KEYEVENTF_KEYUP
            }
            Native.SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<Native.INPUT>());
            await Task.Delay(4);
        }
    }

    private static Native.INPUT Key(char c, uint flags) => new()
    {
        type = 1,
        u = new Native.InputUnion { key = new Native.KEYBDINPUT { scan = c, flags = flags } },
    };

    private static bool ModifierDown()
    {
        foreach (int key in new[] { 0x10, 0x11, 0x12, 0x5B, 0x5C })
            if ((Native.GetAsyncKeyState(key) & 0x8000) != 0) return true;
        return false;
    }
}
