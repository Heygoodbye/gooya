using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace Gooya;

/// <summary>Owns the engine on its own thread. The recording is cut at pauses; each piece is recognized with full
/// context and typed, and the open piece is re-recognized now and then for the preview.</summary>
public sealed class Recognizer : IDisposable
{
    private const int Rate = 16000;
    private const int PauseSamples = Rate * 7 / 10, MaxSamples = Rate * 25, PreviewSamples = Rate;

    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _thread;
    private Engine? _engine;
    private readonly List<float> _piece = new();   // audio since the last cut
    private string _mode = "fa";                   // fa, en or auto
    private string? _lang;                         // language of this recording, once known
    private string _done = "";                     // text already typed
    private int _id, _silent, _voiced, _previewAt;
    private double _floor = -50;                   // background noise level, dB
    private bool _active;

    // Raised on the recognizer thread. The int is the recording id given to Start.
    public event Action<int, string>? Committed;          // final text to type
    public event Action<int, string>? Preview;            // everything heard so far
    public event Action<int, string>? LanguageDetected;
    public event Action<int, bool>? Finished;             // bool: something was recognized
    public event Action<int, string>? Failed;

    public Recognizer(string assets)
    {
        _thread = new Thread(() =>
        {
            foreach (var job in _queue.GetConsumingEnumerable())
            {
                try { job(); }
                catch (Exception ex) { _active = false; Failed?.Invoke(_id, ex.Message); }
            }
            _engine?.Dispose();
        }) { IsBackground = true, Name = "tinyasr", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
        _queue.Add(() => _engine = new Engine(assets));
    }

    private Engine E => _engine ?? throw new InvalidOperationException("Engine is not available (check the assets folder).");

    public void Warm(string lang) => _queue.Add(() => E.Model(lang == "en" ? "en" : "fa"));

    public void Start(int id, string lang) => _queue.Add(() =>
    {
        // its Stop may still be on the way: finish the previous recording first
        if (_active && _piece.Count > Rate / 4) Commit();
        _id = id;
        _mode = lang;
        _lang = lang == "auto" ? null : lang;
        _done = "";
        _active = true;
        Reset();
    });

    private void Reset()
    {
        _piece.Clear();
        _silent = _voiced = _previewAt = 0;
    }

    public void Audio(int id, float[] pcm) => _queue.Add(() =>
    {
        if (!_active || id != _id || pcm.Length == 0) return;
        _piece.AddRange(pcm);

        double sum = 0;
        foreach (float s in pcm) sum += s * s;
        double db = 10 * Math.Log10(sum / pcm.Length + 1e-10);
        _floor = db < _floor ? db : _floor + 0.05;       // follows quiet moments quickly, rises slowly
        bool speech = db > Math.Max(_floor + 10, -55);
        if (speech) { _voiced += pcm.Length; _silent = 0; }
        else _silent += pcm.Length;

        bool said = _voiced > Rate / 4;
        if (said && (_silent >= PauseSamples || _piece.Count >= MaxSamples)) Commit();
        else if (said && _queue.Count == 0 && _piece.Count - _previewAt >= PreviewSamples)
        {
            _previewAt = _piece.Count;
            var lang = Language(_piece.Count >= Rate * 2);
            if (lang != null) Preview?.Invoke(_id, Join(_done, E.Transcribe(lang, _piece.ToArray())));
        }
        else if (!said && _piece.Count > Rate * 20)
            _piece.RemoveRange(0, _piece.Count - Rate * 10);  // nothing said yet: don't pile up silence
    });

    /// <summary>The recording's language; in auto mode detected from the first speech and then kept.</summary>
    private string? Language(bool detect)
    {
        if (_lang != null || !detect) return _lang;
        _lang = E.Detect(_piece.ToArray());
        if (_lang != null) LanguageDetected?.Invoke(_id, _lang);
        return _lang;
    }

    private void Commit()
    {
        var lang = Language(true);
        var text = lang == null ? "" : E.Transcribe(lang, _piece.ToArray());
        Reset();
        if (text.Length == 0) return;
        _done = Join(_done, text);
        Committed?.Invoke(_id, text + " ");
        Preview?.Invoke(_id, _done);
    }

    private static string Join(string a, string b) => a.Length == 0 ? b : b.Length == 0 ? a : a + " " + b;

    public void Stop(int id) => _queue.Add(() =>
    {
        if (!_active || id != _id) return;
        _active = false;
        if (_piece.Count > Rate / 4) Commit();
        Finished?.Invoke(_id, _done.Length > 0);
    });

    public void Cancel() => _queue.Add(() =>
    {
        _active = false;
        Reset();
    });

    public void Dispose()
    {
        _queue.CompleteAdding();
        _thread.Join(2000);
    }
}
