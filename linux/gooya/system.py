"""Everything that talks to the Linux desktop: microphone, typing, notifications, settings."""
import array
import json
import os
import queue
import shutil
import subprocess
import threading
import time
from pathlib import Path

from .engine import RATE

LOGO = Path(__file__).resolve().parent.parent / "assets" / "logo.png"
if not LOGO.is_file():
    LOGO = Path(__file__).resolve().parent.parent.parent / "assets" / "logo.png"

CONFIG = Path(os.environ.get("XDG_CONFIG_HOME") or Path.home() / ".config") / "gooya" / "settings.json"


def _settings() -> dict:
    try:
        data = json.loads(CONFIG.read_text())
        return data if isinstance(data, dict) else {}
    except (OSError, ValueError):
        return {}


def load_setting(key, default=None):
    return _settings().get(key, default)


def save_setting(key, value):
    """Keeps the other settings; None removes the key."""
    data = _settings()
    if value is None:
        data.pop(key, None)
    else:
        data[key] = value
    CONFIG.parent.mkdir(parents=True, exist_ok=True)
    CONFIG.write_text(json.dumps(data))


def load_language() -> str:
    return load_setting("language", "fa")


def save_language(lang: str):
    save_setting("language", lang)


def notify(title, body, replace=False):
    if not shutil.which("notify-send"):
        return
    command = ["notify-send", "-a", "Gooya", "-i", str(LOGO), "-t", "4000"]
    if replace:   # keep one bubble for the live dictation
        command += ["-h", "string:x-canonical-private-synchronous:gooya"]
    subprocess.Popen(command + [title, body])


def record_command():
    """A command that writes raw 16 kHz mono signed 16-bit little-endian samples to stdout."""
    if shutil.which("parec"):
        return ["parec", "--raw", f"--rate={RATE}", "--channels=1", "--format=s16le", "--latency-msec=60"]
    if shutil.which("pw-record"):
        command = ["pw-record", "--rate", str(RATE), "--channels", "1", "--format", "s16"]
        # PipeWire 1.4+ writes a big-endian .au stream to "-" unless told --raw; older ones have no such option
        help_text = subprocess.run(["pw-record", "--help"], capture_output=True, text=True).stdout
        if "--raw" in help_text:
            command.append("--raw")
        return command + ["-"]
    raise RuntimeError("Install libpulse (parec) or pipewire (pw-record)")


class Microphone:
    """16 kHz mono from PulseAudio / PipeWire."""

    def __init__(self, on_audio, on_closed):
        command = record_command()
        self.process = subprocess.Popen(command, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
        threading.Thread(target=self._read, args=(on_audio, on_closed), daemon=True).start()

    def _read(self, on_audio, on_closed):
        while data := self.process.stdout.read(960 * 2):
            samples = array.array("h")
            samples.frombytes(data[:len(data) // 2 * 2])
            on_audio(array.array("f", (s / 32768 for s in samples)))
        self.process.wait()
        on_closed()

    def stop(self):
        self.process.terminate()


class Typer:
    """Types into the focused window, in order, on its own thread.

    X11: xdotool. Wayland: wtype (Hyprland, Sway and other wlroots compositors). GNOME and KDE do not
    accept wtype, so there the text is put on the clipboard and pasted with ydotool.
    """

    def __init__(self):
        self.texts = queue.Queue()
        threading.Thread(target=self._run, daemon=True).start()

    def type(self, text):
        self.texts.put(text)

    def _run(self):
        while True:
            text = self.texts.get()
            try:
                self._send(text)
            except OSError as e:
                notify("Gooya", f"Typing failed: {e}")

    def _send(self, text):
        wayland = bool(os.environ.get("WAYLAND_DISPLAY"))
        if not wayland and shutil.which("xdotool"):
            subprocess.run(["xdotool", "type", "--clearmodifiers", "--delay", "2", "--", text], check=False)
            return
        if wayland and shutil.which("wtype") and \
                subprocess.run(["wtype", "--", text], stderr=subprocess.DEVNULL).returncode == 0:
            return
        if wayland and shutil.which("wl-copy"):
            subprocess.run(["wl-copy"], input=text.encode(), check=False)
            if shutil.which("ydotool"):
                time.sleep(0.05)
                # Ctrl down, V down, V up, Ctrl up
                if subprocess.run(["ydotool", "key", "29:1", "47:1", "47:0", "29:0"]).returncode == 0:
                    time.sleep(0.15)
                    return
            notify("Gooya", "متن کپی شد؛ با Ctrl+V بچسبان")
            return
        notify("Gooya", "Install wtype, or wl-clipboard + ydotool (Wayland), or xdotool (X11)")
