using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Wasmtime;

namespace Gooya;

/// <summary>TinyASR (WebAssembly build) hosted in Wasmtime. Not thread-safe: use from one thread.</summary>
public sealed class Engine : IDisposable
{
    private readonly string _assets;
    private readonly Wasmtime.Engine _engine;
    private readonly Module _module;
    private readonly Linker _linker;
    private readonly Store _store;
    private readonly Instance _instance;
    private readonly Memory _memory;
    private readonly Dictionary<string, Function> _functions = new();
    private readonly Dictionary<string, int> _models = new();
    private int _lid;

    public Engine(string assets)
    {
        _assets = assets;
        using var config = new Config()
            .WithSIMD(true)
            .WithRelaxedSIMD(true, false)
            .WithOptimizationLevel(OptimizationLevel.Speed);
        _engine = new Wasmtime.Engine(config);
        _module = Module.FromFile(_engine, Path.Combine(assets, "tinyasr.wasm"));
        _linker = new Linker(_engine);
        _store = new Store(_engine);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        _linker.Define("env", "now", Function.FromCallback(_store, () => clock.Elapsed.TotalSeconds));   // imported by the module
        _instance = _linker.Instantiate(_store, _module);
        _memory = _instance.GetMemory("memory") ?? throw new InvalidOperationException("no wasm memory");
    }

    private int Call(string name, params ValueBox[] args) => (int)(Invoke(name, args) ?? 0);

    private object? Invoke(string name, params ValueBox[] args)
    {
        if (!_functions.TryGetValue(name, out var f))
            _functions[name] = f = _instance.GetFunction(name) ?? throw new MissingMethodException(name);
        return f.Invoke(args);
    }

    // ---- wasm memory helpers (addresses are unsigned 32-bit) ----
    private static long Address(int p) => (uint)p;

    private int Put(ReadOnlySpan<byte> bytes)
    {
        int p = Call("tinyasr_alloc", bytes.Length);
        bytes.CopyTo(_memory.GetSpan(Address(p), bytes.Length));
        return p;
    }

    private void Free(int p, int n) => Invoke("tinyasr_dealloc", p, n);

    private string Text(int p) => p == 0 ? "" : _memory.ReadNullTerminatedString(Address(p));

    private int WithPcm(float[] pcm, Func<int, int> use)
    {
        int bytes = Math.Max(1, pcm.Length) * sizeof(float);
        int p = Call("tinyasr_alloc", bytes);
        pcm.AsSpan().CopyTo(_memory.GetSpan<float>(Address(p), pcm.Length));
        try { return use(p); }
        finally { Free(p, bytes); }
    }

    private byte[] Asset(string name)
    {
        using var file = File.OpenRead(Path.Combine(_assets, name + ".gz"));
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var all = new MemoryStream();
        gzip.CopyTo(all);
        return all.ToArray();
    }

    // ---- models ----
    public int Model(string lang)
    {
        if (_models.TryGetValue(lang, out int m)) return m;
        var asr = Asset(lang == "fa" ? "fa.tzf" : "en-es-it-pt.tzf");
        var vad = Asset("silero_vad.onnx");
        int a = Put(asr), v = Put(vad), err = Call("tinyasr_alloc", 256);
        _memory.GetSpan(Address(err), 256).Clear();
        m = Call("tinyasr_load", a, asr.Length, v, vad.Length, err, 256);
        string reason = Text(err);
        Free(a, asr.Length); Free(v, vad.Length); Free(err, 256);
        if (m == 0) throw new InvalidOperationException("Model load failed: " + reason);
        return _models[lang] = m;
    }

    /// <summary>"fa" or "en" for the speech in pcm; null when there is no speech.</summary>
    public string? Detect(float[] pcm)
    {
        if (_lid == 0)
        {
            var model = Asset("tinylid.bin");
            var vad = Asset("silero_vad.onnx");
            int a = Put(model), v = Put(vad);
            _lid = Call("tinylid_load", a, model.Length);
            if (_lid == 0) throw new InvalidOperationException("Language model load failed");
            Call("tinylid_set_vad", _lid, v, vad.Length);
            Free(a, model.Length); Free(v, vad.Length);
        }
        var candidates = Encoding.UTF8.GetBytes("en,fa\0");
        int c = Put(candidates), o = Call("tinyasr_alloc", 32), prob = Call("tinyasr_alloc", 4);
        try
        {
            int found = WithPcm(pcm, p => Call("tinylid_detect", _lid, p, pcm.Length, c, o, 32, prob));
            return found == 1 ? Text(o) : null;
        }
        finally { Free(c, candidates.Length); Free(o, 32); Free(prob, 4); }
    }

    // ---- recognition ----
    /// <summary>Full-context recognition of one stretch of audio (TinyASR's "file" pass, far faster than its
    /// streaming session in WebAssembly). Returns "" when there is no speech.</summary>
    public string Transcribe(string lang, float[] pcm)
    {
        if (pcm.Length == 0) return "";
        using var job = StartFile(lang);
        var pieces = job.Push(pcm);
        pieces.AddRange(job.Finish());
        return string.Join(' ', pieces.ConvertAll(x => x.Text));
    }

    /// <summary>A long recording, fed in pieces; memory stays flat however long it is.</summary>
    public FileJob StartFile(string lang)
    {
        int model = Model(lang);
        var code = Encoding.UTF8.GetBytes(lang + "\0");
        int l = Put(code), err = Call("tinyasr_alloc", 512);
        _memory.GetSpan(Address(err), 512).Clear();
        int f = Call("tinyasr_file_new", model, l, 4, err, 512);
        string reason = Text(err);
        Free(l, code.Length); Free(err, 512);
        if (f == 0) throw new InvalidOperationException(reason);
        return new FileJob(this, f);
    }

    public sealed class FileJob : IDisposable
    {
        private readonly Engine _e;
        private int _f;

        internal FileJob(Engine e, int f) { _e = e; _f = f; }

        public List<Piece> Push(float[] pcm)
        {
            _e.WithPcm(pcm, p => { _e.Invoke("tinyasr_file_push", _f, p, pcm.Length); return 0; });
            return Ready();
        }

        public List<Piece> Finish()
        {
            _e.Invoke("tinyasr_file_finish", _f);
            return Ready();
        }

        private List<Piece> Ready()
        {
            var pieces = new List<Piece>();
            for (int json; (json = _e.Call("tinyasr_file_next", _f)) != 0;)
            {
                using var doc = JsonDocument.Parse(_e.Text(json));
                foreach (var piece in doc.RootElement.EnumerateArray())
                {
                    string text = piece.GetProperty("text").GetString()?.Trim() ?? "";
                    if (text.Length > 0)
                        pieces.Add(new Piece(text, piece.GetProperty("start").GetDouble(), piece.GetProperty("end").GetDouble()));
                }
            }
            return pieces;
        }

        public void Dispose()
        {
            if (_f == 0) return;
            _e.Invoke("tinyasr_file_free", _f);
            _f = 0;
        }
    }

    public void Dispose()
    {
        _store.Dispose();
        _linker.Dispose();
        _module.Dispose();
        _engine.Dispose();
    }
}
