using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Gooya;

/// <summary>"Transcript with Gooya" in the right-click menu of video and audio files (current user only).</summary>
public static class ExplorerMenu
{
    private static readonly string[] Extensions =
    {
        ".mp4", ".mkv", ".mov", ".avi", ".wmv", ".webm", ".m4v", ".flv", ".ts", ".mpg", ".mpeg", ".3gp",
        ".mp3", ".wav", ".m4a", ".aac", ".ogg", ".oga", ".opus", ".flac", ".wma",
    };

    private static string Key(string extension) =>
        $@"Software\Classes\SystemFileAssociations\{extension}\shell\Gooya.Transcribe";

    public static bool IsOn
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(Key(".mp4"));
            return key != null;
        }
    }

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

    public static void Set(bool on)
    {
        foreach (var extension in Extensions)
        {
            if (!on) { Registry.CurrentUser.DeleteSubKeyTree(Key(extension), false); continue; }
            using var verb = Registry.CurrentUser.CreateSubKey(Key(extension));
            verb.SetValue("MUIVerb", "Transcript with Gooya");
            // the .ico itself, unquoted: Explorer reads that most reliably
            verb.SetValue("Icon", Path.Combine(AppContext.BaseDirectory, "assets", "gooya.ico"));
            using var command = verb.CreateSubKey("command");
            command.SetValue("", $"\"{Environment.ProcessPath}\" --file \"%1\"");
        }
        SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);   // associations changed: reload menu icons
    }
}
