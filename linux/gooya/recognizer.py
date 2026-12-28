"""Live dictation: the recording is cut at pauses; each piece is recognized with full context and
typed, and the open piece is re-recognized now and then for the preview. Same logic as Recognizer.cs.
"""
import array
import math
import queue
import threading

from .engine import RATE, Engine

PAUSE, LONGEST, PREVIEW = RATE * 7 // 10, RATE * 25, RATE


class Recognizer:
    def __init__(self, on_text, on_preview, on_language, on_finished, on_error):
        """Callbacks run on the recognizer thread; the first argument is the recording id."""
        self.on_text, self.on_preview = on_text, on_preview
        self.on_language, self.on_finished, self.on_error = on_language, on_finished, on_error
        self.jobs = queue.Queue()
        self.engine = None
        self.id, self.active, self.lang, self.done = 0, False, None, ""
        self.floor = -50.0
        self._reset()
        threading.Thread(target=self._run, daemon=True).start()

    def _run(self):
        while True:
            job, args = self.jobs.get()
            try:
                if self.engine is None:
                    self.engine = Engine()
                job(*args)
            except Exception as e:   # report, keep serving
                self.active = False
                self.on_error(self.id, str(e))

    def _reset(self):
        self.piece = array.array("f")
        self.silent = self.voiced = self.previewed = 0

    def warm(self, lang):
        self.jobs.put((lambda: self.engine.model("en" if lang == "en" else "fa"), ()))

    def start(self, rid, lang):
        self.jobs.put((self._start, (rid, lang)))

    def audio(self, rid, pcm):
        self.jobs.put((self._audio, (rid, pcm)))

    def stop(self, rid):
        self.jobs.put((self._stop, (rid,)))

    def cancel(self):
        self.jobs.put((self._cancel, ()))

    def _start(self, rid, lang):
        if self.active and len(self.piece) > RATE // 4:
            self._commit()   # the previous recording's Stop is still on the way
        self.id, self.lang, self.done, self.active = rid, None if lang == "auto" else lang, "", True
        self._reset()

    def _audio(self, rid, pcm):
        if not self.active or rid != self.id or not pcm:
            return
        self.piece.extend(pcm)
        db = 10 * math.log10(sum(s * s for s in pcm) / len(pcm) + 1e-10)
        self.floor = db if db < self.floor else self.floor + 0.05
        if db > max(self.floor + 10, -55):
            self.voiced += len(pcm)
            self.silent = 0
        else:
            self.silent += len(pcm)

        said = self.voiced > RATE // 4
        if said and (self.silent >= PAUSE or len(self.piece) >= LONGEST):
            self._commit()
        elif said and self.jobs.empty() and len(self.piece) - self.previewed >= PREVIEW:
            self.previewed = len(self.piece)
            lang = self._language(len(self.piece) >= RATE * 2)
            if lang:
                self.on_preview(rid, self._join(self.engine.transcribe(lang, self.piece)))
        elif not said and len(self.piece) > RATE * 20:
            self.piece = self.piece[-RATE * 10:]

    def _language(self, detect):
        if self.lang or not detect:
            return self.lang
        self.lang = self.engine.detect(self.piece)
        if self.lang:
            self.on_language(self.id, self.lang)
        return self.lang

    def _join(self, text):
        return " ".join(t for t in (self.done, text) if t)

    def _commit(self):
        lang = self._language(True)
        text = self.engine.transcribe(lang, self.piece) if lang else ""
        self._reset()
        if text:
            self.done = self._join(text)
            self.on_text(self.id, text + " ")
            self.on_preview(self.id, self.done)

    def _stop(self, rid):
        if not self.active or rid != self.id:
            return
        self.active = False
        if len(self.piece) > RATE // 4:
            self._commit()
        self.on_finished(rid, bool(self.done))

    def _cancel(self):
        self.active = False
        self._reset()
