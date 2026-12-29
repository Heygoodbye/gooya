"""gooya: the daemon and the commands your keyboard shortcuts call.

Wayland has no global hotkeys for applications, so the compositor runs `gooya toggle` (or
`gooya start --hold` / `gooya stop`) and the command is sent to the daemon over a socket.
"""
import argparse
import math
import os
import socket
import subprocess
import sys
import threading
import time

from . import system


def socket_path():
    runtime = os.environ.get("XDG_RUNTIME_DIR") or f"/tmp/gooya-{os.getuid()}"
    os.makedirs(runtime, mode=0o700, exist_ok=True)
    return os.path.join(runtime, "gooya.sock")


class Daemon:
    def __init__(self):
        from . import overlay
        from .recognizer import Recognizer

        self.lock = threading.RLock()
        self.lang = system.load_language()
        self.id = self.cancelled = 0
        self.listening = self.hold = False
        self.held = []          # text waiting until a push-to-talk key is released
        self.mic = self.silence = None
        self.text = ""
        self.typer = system.Typer()
        self.ui = overlay.create(self.cycle_language, self.stop) or overlay.Notifications()
        self.recognizer = Recognizer(self.on_text, self.on_preview, self.on_language,
                                     self.on_finished, self.on_error)
        self.recognizer.warm(self.lang)

    # ---- commands ----
    def command(self, words):
        with self.lock:
            name, args = words[0], words[1:]
            if name == "toggle":
                self.stop() if self.listening else self.start()
            elif name == "start":
                self.start(hold="--hold" in args)
            elif name == "stop":
                self.stop()
            elif name == "cancel":
                self.cancel()
            elif name == "lang":
                if args and args[0] in ("fa", "en", "auto"):
                    self.set_language(args[0])
                else:
                    self.cycle_language()
            elif name == "reset-position":
                self.ui.reset_position()
            elif name == "quit":
                self.cancel()
                self.ui.quit()

    def start(self, hold=False):
        with self.lock:
            if self.listening:
                return
            self.id += 1
            rid = self.id
            self.listening, self.hold, self.held, self.text = True, hold, [], ""
            self.recognizer.start(rid, self.lang)
            try:
                self.mic = system.Microphone(lambda pcm: self.on_audio(rid, pcm),
                                             lambda: self.recognizer.stop(rid))
            except (OSError, RuntimeError) as e:
                self.listening = False
                self.recognizer.cancel()
                self.ui.show(f"میکروفون در دسترس نیست: {e}", self.lang, hide_after=4000)
                return
            self.ui.show("بگو، گوش می‌دم…", self.lang)
            self._watch_silence()

    def _watch_silence(self):
        if self.silence:
            self.silence.cancel()
        self.silence = threading.Timer(30, self.stop)
        self.silence.daemon = True
        self.silence.start()

    def _stop_microphone(self):
        if self.silence:
            self.silence.cancel()
        if self.mic:
            self.mic.stop()   # the reader then asks the recognizer to finish
            self.mic = None

    def stop(self):
        with self.lock:
            if not self.listening:
                return
            self.listening = False
            self.ui.show(self.text or "…", self.lang, busy=True)
            self._stop_microphone()

    def cancel(self):
        with self.lock:
            self.listening = False
            self.cancelled, self.id = self.id, self.id + 1
            self.held = []
            self._stop_microphone()
            self.recognizer.cancel()
            self.ui.hide()

    def set_language(self, lang):
        restart = self.listening
        if restart:
            self.stop()
        self.lang = lang
        system.save_language(lang)
        self.recognizer.warm(lang)
        if restart:
            self.start()
        else:
            label = {"fa": "زبان: فارسی", "en": "Language: English", "auto": "تشخیص خودکار زبان"}[lang]
            self.ui.show(label, lang, hide_after=1200)

    def cycle_language(self):
        with self.lock:
            self.set_language({"fa": "en", "en": "auto"}.get(self.lang, "fa"))

    # ---- events ----
    def on_audio(self, rid, pcm):
        if rid != self.id or not pcm:
            return
        db = 10 * math.log10(sum(s * s for s in pcm) / len(pcm) + 1e-10)
        self.ui.set_level((db + 55) / 40)
        self.recognizer.audio(rid, pcm)

    def on_text(self, rid, text):
        with self.lock:
            if rid <= self.cancelled:
                return
            if self.hold and self.listening and rid == self.id:
                self.held.append(text)
            else:
                self.typer.type(text)

    def on_preview(self, rid, text):
        with self.lock:
            if rid != self.id or text == self.text:
                return
            self.text = text
            self.ui.show(text, self.lang, busy=not self.listening)
            if self.listening:
                self._watch_silence()

    def on_language(self, rid, lang):
        if rid == self.id:
            self.ui.show(self.text or "…", lang, busy=not self.listening)

    def on_finished(self, rid, heard):
        with self.lock:
            if rid <= self.cancelled:
                return
            if self.held:
                time.sleep(0.15)   # let the released key settle
                self.typer.type("".join(self.held))
                self.held = []
            if rid == self.id:
                self.ui.show(self.text if heard else "صدایی نشنیدم", self.lang,
                             hide_after=500 if heard else 1200)

    def on_error(self, rid, message):
        print("gooya:", message, file=sys.stderr, flush=True)
        with self.lock:
            self.listening = False
            self._stop_microphone()
            self.ui.show(message, self.lang, hide_after=4000)

    # ---- socket ----
    def serve(self):
        path = socket_path()
        server = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        try:
            server.bind(path)
        except OSError:
            if send(["ping"]):
                return 0   # already running
            os.unlink(path)
            server.bind(path)
        server.listen()

        def accept():
            while True:
                connection, _ = server.accept()
                with connection:
                    words = connection.recv(256).decode(errors="replace").split()
                    if words:
                        self.command(words)

        threading.Thread(target=accept, daemon=True).start()
        try:
            self.ui.run()
        except KeyboardInterrupt:
            pass
        finally:
            self._stop_microphone()
            os.unlink(path)
        return 0


def send(words) -> bool:
    try:
        with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as client:
            client.connect(socket_path())
            client.sendall(" ".join(words).encode())
        return True
    except OSError:
        return False


def main():
    parser = argparse.ArgumentParser(prog="gooya", description="Offline Persian / English voice typing")
    commands = parser.add_subparsers(dest="command")
    commands.add_parser("daemon", help="run in the background (autostart)")
    commands.add_parser("toggle", help="start / stop listening")
    commands.add_parser("start", help="start listening").add_argument(
        "--hold", action="store_true", help="push to talk: type when stopped")
    commands.add_parser("stop", help="stop listening")
    commands.add_parser("cancel", help="throw the recording away")
    commands.add_parser("lang", help="set or cycle the language").add_argument(
        "value", nargs="?", choices=["fa", "en", "auto"])
    commands.add_parser("quit", help="stop the daemon")
    commands.add_parser("reset-position", help="put the overlay back at the bottom center")
    commands.add_parser("doctor", help="test microphone, recognition and typing tools")
    files = commands.add_parser("transcribe", help="video / audio files to .txt")
    files.add_argument("files", nargs="+")
    files.add_argument("--lang", default="auto", choices=["fa", "en", "auto"])
    args = parser.parse_args()

    if args.command == "transcribe":
        from . import transcribe
        return transcribe.command(args.files, args.lang)
    if args.command == "doctor":
        from . import doctor
        return doctor.run()
    if args.command in (None, "daemon"):
        return Daemon().serve()

    words = [args.command]
    if getattr(args, "hold", False):
        words.append("--hold")
    if getattr(args, "value", None):
        words.append(args.value)
    if send(words):
        return 0
    if args.command not in ("toggle", "start", "lang"):
        return 0
    subprocess.Popen([sys.executable, "-m", "gooya", "daemon"], start_new_session=True,
                     stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    for _ in range(100):
        time.sleep(0.1)
        if send(words):
            return 0
    print("gooya: the daemon did not start; run `gooya daemon` to see why", file=sys.stderr)
    return 1


if __name__ == "__main__":
    sys.exit(main())
