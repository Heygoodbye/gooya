"""A video or audio file to a .txt next to it (decoded with ffmpeg, one second at a time)."""
import array
import fcntl
import os
import subprocess
import tempfile
from pathlib import Path

from .engine import RATE, Engine
from .system import notify


def chunks(path):
    command = ["ffmpeg", "-v", "error", "-nostdin", "-i", str(path), "-vn", "-ac", "1", "-ar", str(RATE),
               "-f", "f32le", "pipe:1"]
    total = 0
    with tempfile.TemporaryFile() as errors, \
            subprocess.Popen(command, stdout=subprocess.PIPE, stderr=errors) as ffmpeg:
        while data := ffmpeg.stdout.read(RATE * 4):
            pcm = array.array("f")
            pcm.frombytes(data[:len(data) // 4 * 4])
            total += len(pcm)
            yield pcm
        if ffmpeg.wait() != 0 and not total:
            errors.seek(0)
            raise RuntimeError(errors.read().decode(errors="replace").strip() or "ffmpeg failed")


def run(path, lang="auto"):
    """Returns (path of the .txt or None when there is no speech, language)."""
    engine = Engine()
    text, last_end, paragraph = "", 0.0, 0

    def add(pieces):
        nonlocal text, last_end, paragraph
        for piece, start, end in pieces:
            if text:
                gap = start - last_end
                sentence = text[-1] in ".?!؟…"
                if gap > 2 or (sentence and (gap > 0.8 or len(text) - paragraph > 500)):
                    text += "\n\n"
                    paragraph = len(text)
                else:
                    text += " "
            text += piece
            last_end = end

    job, held = None, array.array("f")
    for chunk in chunks(path):
        if job is None and lang == "auto":
            held.extend(chunk)
            if len(held) % (RATE * 60) >= len(chunk):
                continue   # decide once a minute is in
            found = engine.detect(held[-RATE * 60:])
            if not found:
                continue
            lang = found
            job = engine.file_job(lang)
            add(job.push(held))
            held = array.array("f")
        else:
            job = job or engine.file_job(lang)
            add(job.push(chunk))
    if job is None and lang == "auto" and held:
        found = engine.detect(held)
        if found:
            lang = found
            job = engine.file_job(lang)
            add(job.push(held))
    if job:
        add(job.finish())
    return (save(Path(path).resolve(), text) if text else None), lang


def save(source: Path, text: str) -> Path:
    """name.txt beside the file, never over an existing one; in ~/Gooya if that folder is read-only."""
    folder = source.parent
    if not os.access(folder, os.W_OK):
        folder = Path.home() / "Gooya"
        folder.mkdir(exist_ok=True)
    number = 1
    while True:
        name = source.stem + (".txt" if number == 1 else f" ({number}).txt")
        try:
            with open(folder / name, "x", encoding="utf-8") as f:
                f.write(text + "\n")
            return folder / name
        except FileExistsError:
            number += 1


def command(files, lang):
    """`gooya transcribe`: one file at a time, also across several runs."""
    runtime = os.environ.get("XDG_RUNTIME_DIR") or tempfile.gettempdir()
    failed = 0
    with open(os.path.join(runtime, f"gooya-files-{os.getuid()}.lock"), "w") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX)
        for file in files:
            name = os.path.basename(file)
            notify("Gooya Transcript", f"در حال تبدیل: {name}")
            try:
                out, used = run(file, lang)
                message = f"آماده شد: {out}" if out else f"گفتاری پیدا نشد: {name}"
                if out:
                    print(out)
            except Exception as e:
                failed = 1
                message = f"خطا در {name}: {e}"
            notify("Gooya Transcript", message)
            if failed:
                print(message)
    return failed
