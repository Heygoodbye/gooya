"""`gooya doctor`: records a few seconds and shows where the chain from microphone to typing breaks."""
import array
import math
import os
import shutil
import subprocess

from .engine import RATE, Engine
from .system import load_language, record_command

SECONDS = 6


def run():
    wayland = bool(os.environ.get("WAYLAND_DISPLAY"))
    print("desktop:", os.environ.get("XDG_CURRENT_DESKTOP"), "| wayland:", wayland)
    for tool in ("parec", "pw-record", "wtype", "wl-copy", "ydotool", "xdotool"):
        print(f"  {tool}: {shutil.which(tool) or '-'}")

    command = record_command()
    print("recording with:", " ".join(command))
    print(f"speak now ({SECONDS} seconds)...")
    recorder = subprocess.Popen(command, stdout=subprocess.PIPE)
    data = recorder.stdout.read(RATE * 2 * SECONDS)
    recorder.terminate()
    samples = array.array("h")
    samples.frombytes(data[:len(data) // 2 * 2])
    if not samples:
        print("FAIL: the recorder produced no audio")
        return 1
    pcm = array.array("f", (s / 32768 for s in samples))
    level = 10 * math.log10(sum(s * s for s in pcm) / len(pcm) + 1e-10)
    print(f"got {len(pcm) / RATE:.1f} s, level {level:.0f} dB, peak {max(map(abs, pcm)):.2f}")

    lang = load_language()
    engine = Engine()
    if lang == "auto":
        lang = engine.detect(pcm) or "fa"
    text = engine.transcribe(lang, pcm)
    print(f"recognized ({lang}):", text or "(nothing)")

    if wayland and shutil.which("wtype"):
        result = subprocess.run(["wtype", ""], capture_output=True, text=True)
        print("wtype:", "ok" if result.returncode == 0 else "not usable here: " + result.stderr.strip())
    return 0
