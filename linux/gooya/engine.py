"""TinyASR (the same WebAssembly build as the Windows app) hosted in wasmtime.

Not thread-safe: use one Engine from one thread.
"""
import array
import ctypes
import gzip
import json
import os
import time
from pathlib import Path

from wasmtime import Config, Engine as WasmEngine, FuncType, Linker, Module, Store, ValType

RATE = 16000


def assets_dir() -> Path:
    here = Path(__file__).resolve().parent
    candidates = [os.environ.get("GOOYA_ASSETS"), here.parent / "assets", here.parent.parent / "assets"]
    for c in candidates:
        if c and (Path(c) / "tinyasr.wasm").is_file():
            return Path(c)
    raise FileNotFoundError("Gooya assets (tinyasr.wasm and models) not found; set GOOYA_ASSETS")


class Engine:
    def __init__(self):
        self.assets = assets_dir()
        engine = WasmEngine(Config())
        self.store = Store(engine)
        module = Module.from_file(engine, str(self.assets / "tinyasr.wasm"))
        linker = Linker(engine)
        linker.define_func("env", "now", FuncType([], [ValType.f64()]), time.monotonic)
        self.exports = linker.instantiate(self.store, module).exports(self.store)
        self.memory = self.exports["memory"]
        self.models = {}
        self.lid = 0

    # ---- wasm helpers ----
    def call(self, name, *args):
        result = self.exports[name](self.store, *args)
        # wasm i32 comes back signed; addresses are unsigned
        return result & 0xFFFFFFFF if isinstance(result, int) else result

    def _signed(self, value):
        return value - (1 << 32) if value >= 1 << 31 else value

    def ptr_call(self, name, *args):
        return self.call(name, *[self._signed(a) if isinstance(a, int) else a for a in args])

    def put(self, data: bytes) -> int:
        p = self.call("tinyasr_alloc", max(1, len(data)))
        self.memory.write(self.store, data, p)
        return p

    def free(self, p, n):
        self.ptr_call("tinyasr_dealloc", p, max(1, n))

    def text(self, p) -> str:
        if not p:
            return ""
        base = ctypes.addressof(self.memory.data_ptr(self.store).contents)
        return ctypes.string_at(base + p).decode("utf-8", "replace")

    def asset(self, name) -> bytes:
        with gzip.open(self.assets / (name + ".gz"), "rb") as f:
            return f.read()

    # ---- models ----
    def model(self, lang):
        if lang not in self.models:
            asr = self.asset("fa.tzf" if lang == "fa" else "en-es-it-pt.tzf")
            vad = self.asset("silero_vad.onnx")
            a, v, err = self.put(asr), self.put(vad), self.put(bytes(256))
            m = self.ptr_call("tinyasr_load", a, len(asr), v, len(vad), err, 256)
            reason = self.text(err)
            self.free(a, len(asr)), self.free(v, len(vad)), self.free(err, 256)
            if not m:
                raise RuntimeError("Model load failed: " + reason)
            self.models[lang] = m
        return self.models[lang]

    def detect(self, pcm: array.array):
        """'fa' or 'en' for the speech in pcm; None when there is no speech."""
        if not self.lid:
            model, vad = self.asset("tinylid.bin"), self.asset("silero_vad.onnx")
            a, v = self.put(model), self.put(vad)
            self.lid = self.ptr_call("tinylid_load", a, len(model))
            if not self.lid:
                raise RuntimeError("Language model load failed")
            self.ptr_call("tinylid_set_vad", self.lid, v, len(vad))
            self.free(a, len(model)), self.free(v, len(vad))
        raw = pcm.tobytes()
        p, c, out, prob = self.put(raw), self.put(b"en,fa\0"), self.put(bytes(32)), self.put(bytes(4))
        try:
            found = self.ptr_call("tinylid_detect", self.lid, p, len(pcm), c, out, 32, prob)
            return self.text(out) if found == 1 else None
        finally:
            self.free(p, len(raw)), self.free(c, 6), self.free(out, 32), self.free(prob, 4)

    # ---- recognition ----
    def file_job(self, lang):
        return FileJob(self, lang)

    def transcribe(self, lang, pcm: array.array) -> str:
        if not pcm:
            return ""
        with self.file_job(lang) as job:
            pieces = job.push(pcm) + job.finish()
        return " ".join(p[0] for p in pieces)


class FileJob:
    """A recording fed in chunks. push / finish return [(text, start, end), ...]."""

    def __init__(self, engine: Engine, lang: str):
        self.e = engine
        model = engine.model(lang)
        code = lang.encode() + b"\0"
        l, err = engine.put(code), engine.put(bytes(512))
        self.f = engine.ptr_call("tinyasr_file_new", model, l, 4, err, 512)
        reason = engine.text(err)
        engine.free(l, len(code)), engine.free(err, 512)
        if not self.f:
            raise RuntimeError(reason)

    def push(self, pcm: array.array):
        raw = pcm.tobytes()   # float32, little-endian
        p = self.e.put(raw)
        try:
            self.e.ptr_call("tinyasr_file_push", self.f, p, len(pcm))
        finally:
            self.e.free(p, len(raw))
        return self._ready()

    def finish(self):
        self.e.ptr_call("tinyasr_file_finish", self.f)
        return self._ready()

    def _ready(self):
        pieces = []
        while True:
            p = self.e.ptr_call("tinyasr_file_next", self.f)
            if not p:
                return pieces
            for piece in json.loads(self.e.text(p)):
                text = piece["text"].strip()
                if text:
                    pieces.append((text, piece["start"], piece["end"]))

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        if self.f:
            self.e.ptr_call("tinyasr_file_free", self.f)
            self.f = 0
