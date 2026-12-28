using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace Gooya;

/// <summary>Turns a video / audio file into a .txt next to it.</summary>
public static class FileTranscript
{
    /// <param name="lang">fa, en or auto</param>
    /// <returns>(path of the .txt, language used); path is null when there is no speech</returns>
    public static (string? Path, string Language) Run(string file, string lang, Action<double> progress,
        Action<string> heard, CancellationToken cancel)
    {
        using var media = new Media(file);
        using var engine = new Engine(Path.Combine(AppContext.BaseDirectory, "assets"));
        using var stop = cancel.Register(media.Dispose);   // unblocks a waiting read

        var text = new StringBuilder();
        double lastEnd = 0;
        int paragraph = 0;
        void Add(IEnumerable<Piece> pieces)
        {
            foreach (var p in pieces)
            {
                if (text.Length > 0)
                {
                    double gap = p.Start - lastEnd;
                    bool sentence = ".?!؟…".Contains(text[^1]);
                    if (gap > 2 || sentence && (gap > 0.8 || text.Length - paragraph > 500))
                    {
                        text.Append("\r\n\r\n");
                        paragraph = text.Length;
                    }
                    else text.Append(' ');
                }
                text.Append(p.Text);
                lastEnd = p.End;
                heard(p.Text);
            }
        }

        Engine.FileJob? job = null;
        var held = new List<float>();   // audio waiting for language detection
        long read = 0;
        try
        {
            foreach (var chunk in media.Chunks())
            {
                cancel.ThrowIfCancellationRequested();
                read += chunk.Length;
                if (job == null && lang == "auto")
                {
                    held.AddRange(chunk);
                    if (held.Count % (Media.Rate * 60) >= chunk.Length) continue;   // decide once a minute is in
                    var found = engine.Detect(held.Skip(held.Count - Media.Rate * 60).ToArray());
                    if (found == null) continue;
                    lang = found;
                    job = engine.StartFile(lang);
                    Add(job.Push(held.ToArray()));
                    held.Clear();
                }
                else
                {
                    job ??= engine.StartFile(lang);
                    Add(job.Push(chunk));
                }
                if (media.Seconds > 0) progress(Math.Min(0.99, read / (double)Media.Rate / media.Seconds));
            }
            cancel.ThrowIfCancellationRequested();
            if (job == null && lang == "auto" && held.Count > 0)   // shorter than a minute
            {
                var found = engine.Detect(held.ToArray());
                if (found != null)
                {
                    lang = found;
                    job = engine.StartFile(lang);
                    Add(job.Push(held.ToArray()));
                }
            }
            if (job != null) Add(job.Finish());
        }
        finally { job?.Dispose(); }

        cancel.ThrowIfCancellationRequested();
        progress(1);
        if (text.Length == 0) return (null, lang);
        return (Save(file, text.ToString()), lang);
    }

    /// <summary>name.txt beside the file, never over an existing one; in Documents if that folder is read-only.</summary>
    private static string Save(string file, string text)
    {
        try { return WriteNew(Path.GetDirectoryName(Path.GetFullPath(file))!, file, text); }
        catch (Exception e) when (e is UnauthorizedAccessException or DirectoryNotFoundException)
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Gooya", "transcripts");
            Directory.CreateDirectory(folder);
            return WriteNew(folder, file, text);
        }
    }

    private static string WriteNew(string folder, string file, string text)
    {
        string name = Path.GetFileNameWithoutExtension(file);
        for (int i = 1; ; i++)
        {
            var path = Path.Combine(folder, i == 1 ? name + ".txt" : $"{name} ({i}).txt");
            if (File.Exists(path)) continue;
            using var stream = new FileStream(path, FileMode.CreateNew);
            using var writer = new StreamWriter(stream, new UTF8Encoding(true));
            writer.WriteLine(text);
            return path;
        }
    }
}

public record struct Piece(string Text, double Start, double End);
