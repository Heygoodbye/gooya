"""'Transcript with Gooya' in the right-click menu of GNOME Files (needs python-nautilus)."""
import subprocess

from gi.repository import GObject, Nautilus


class GooyaMenu(GObject.GObject, Nautilus.MenuProvider):
    def get_file_items(self, *args):
        files = [f.get_location().get_path() for f in args[-1]
                 if f.get_mime_type().startswith(("video/", "audio/"))]
        files = [f for f in files if f]
        if not files:
            return []
        item = Nautilus.MenuItem(name="Gooya::transcript", label="Transcript with Gooya")
        item.connect("activate", lambda *a: subprocess.Popen(["gooya", "transcribe", *files]))
        return [item]
