"""The pill (GTK 4 + gtk4-layer-shell): bottom center, or wherever it was dragged. Never takes keyboard focus.

Works on compositors with layer-shell (Hyprland, Sway, KDE Plasma, ...). Elsewhere (GNOME, X11)
create() returns None and the daemon uses notifications.
"""
import ctypes
import math

from .system import load_setting, notify, save_setting

CSS = b"""
window { background: transparent; }
.pill { background: rgba(18, 20, 28, 0.96); border: 1px solid rgba(255,255,255,0.14);
        border-radius: 28px; padding: 10px 14px 10px 22px; color: white; }
.chip { background: rgba(47, 85, 255, 0.35); color: #dbe2ff; border-radius: 999px;
        padding: 4px 14px; font-weight: 600; font-size: 12px; }
"""
LABELS = {"fa": "فارسی", "en": "EN", "auto": "AUTO"}


def create(on_chip, on_stop):
    try:
        # must be loaded before libwayland-client, i.e. before GTK
        ctypes.CDLL("libgtk4-layer-shell.so", mode=ctypes.RTLD_GLOBAL)
        import gi
        gi.require_version("Gtk", "4.0")
        gi.require_version("Gdk", "4.0")
        gi.require_version("Gtk4LayerShell", "1.0")
        from gi.repository import Gdk, GLib, Gtk, Gtk4LayerShell, Pango
    except (OSError, ImportError, ValueError):
        return None
    if not Gtk.init_check() or not Gtk4LayerShell.is_supported():
        return None
    return Overlay(Gdk, GLib, Gtk, Gtk4LayerShell, Pango, on_chip, on_stop)


class Overlay:
    def __init__(self, Gdk, GLib, Gtk, LayerShell, Pango, on_chip, on_stop):
        self.GLib, self.LayerShell, self.Gdk, self.Gtk = GLib, LayerShell, Gdk, Gtk
        provider = Gtk.CssProvider()
        provider.load_from_data(CSS)
        Gtk.StyleContext.add_provider_for_display(
            Gdk.Display.get_default(), provider, Gtk.STYLE_PROVIDER_PRIORITY_USER + 1)

        self.window = window = Gtk.Window()
        LayerShell.init_for_window(window)
        LayerShell.set_namespace(window, "gooya")
        LayerShell.set_layer(window, LayerShell.Layer.OVERLAY)
        LayerShell.set_anchor(window, LayerShell.Edge.BOTTOM, True)
        LayerShell.set_keyboard_mode(window, LayerShell.KeyboardMode.NONE)

        row = Gtk.Box(spacing=14)
        row.add_css_class("pill")
        self.bars = Gtk.DrawingArea(content_width=62, content_height=34)
        self.bars.set_draw_func(self._draw)
        click = Gtk.GestureClick()
        click.connect("released", lambda *a: on_stop())
        self.bars.add_controller(click)
        self.label = Gtk.Label(width_chars=18, max_width_chars=44, ellipsize=Pango.EllipsizeMode.START)
        self.chip = Gtk.Label(valign=Gtk.Align.CENTER)
        self.chip.add_css_class("chip")
        self.chip.set_cursor_from_name("pointer")
        press = Gtk.GestureClick()
        press.connect("released", lambda *a: on_chip())
        self.chip.add_controller(press)
        for child in (self.bars, self.label, self.chip):
            row.append(child)
        window.set_child(row)
        self.row = row
        row.set_direction(Gtk.TextDirection.LTR)   # so that "start" means left, whatever the locale

        # Drag the pill to move it; [center x, distance from the bottom] is remembered. The gesture is on
        # the window: while dragging the window covers the screen and only the pill moves inside it.
        self.spot = load_setting("position")
        self.dragging = False
        self.grab = (0, 0)   # where on the pill it was taken
        drag = Gtk.GestureDrag()
        drag.connect("drag-update", self._drag)
        drag.connect("drag-end", self._drag_end)
        drag.connect("cancel", self._drag_end)
        window.add_controller(drag)

        self.level = self.shown = self.phase = self.position = 0.0
        self.target, self.busy, self.timer, self.hide_timer = 0.0, False, 0, 0
        self.loop = GLib.MainLoop()

    def run(self):
        self.loop.run()

    def quit(self):
        self.GLib.idle_add(self.loop.quit)

    # ---- thread-safe interface used by the daemon ----
    def show(self, text, lang, busy=False, hide_after=0):
        self.GLib.idle_add(self._show, text, lang, busy, hide_after)

    def set_level(self, level):
        self.level = max(0.0, min(1.0, level))

    def reset_position(self):
        self.GLib.idle_add(self._reset_position)

    def hide(self):
        self.GLib.idle_add(self._hide)

    # ---- GTK thread ----
    def _screen(self):
        """(width, height) of the monitor the pill is on."""
        display = self.Gdk.Display.get_default()
        surface = self.window.get_surface()
        monitor = (surface and display.get_monitor_at_surface(surface)) or display.get_monitors().get_item(0)
        area = monitor.get_geometry()
        return area.width, area.height

    def _cover_screen(self, on):
        """Anchored to all four edges the window stops moving, so pointer coordinates are absolute."""
        layer = self.LayerShell
        for edge in (layer.Edge.LEFT, layer.Edge.RIGHT, layer.Edge.TOP, layer.Edge.BOTTOM):
            layer.set_anchor(self.window, edge, on or edge == layer.Edge.BOTTOM)
            layer.set_margin(self.window, edge, 0)
        for child, align in ((self.row.set_halign, self.Gtk.Align.START), (self.row.set_valign, self.Gtk.Align.START)):
            child(align if on else self.Gtk.Align.FILL)
        if not on:
            self.row.set_margin_start(0)
            self.row.set_margin_top(0)
            self.window.set_default_size(1, 1)   # shrink back to the pill

    def _drag(self, gesture, dx, dy):
        found, x, y = gesture.get_start_point()
        if not found:
            return
        if not self.dragging:
            if abs(dx) + abs(dy) < 6:
                return   # still a click
            self.dragging = True
            gesture.set_state(self.Gtk.EventSequenceState.CLAIMED)   # no click on release
            self.grab = (x, y)   # the window is still just the pill
            self._cover_screen(True)
            return
        screen_width = self._screen()[0]
        width, height = self.window.get_width(), self.window.get_height()
        own_width, own_height = self.row.get_width(), self.row.get_height()
        if width < screen_width * 0.8 or height <= own_height * 2:
            return   # the compositor has not resized the window yet
        # an absolute position, not a step: a late event is simply corrected by the next one
        left = max(0, min(width - own_width, x + dx - self.grab[0]))
        top = max(0, min(height - own_height, y + dy - self.grab[1]))
        self.row.set_margin_start(int(left))
        self.row.set_margin_top(int(top))
        self.spot = [int(left + own_width / 2), int(height - top - own_height)]

    def _drag_end(self, *args):
        if self.dragging:
            self.dragging = False
            self._cover_screen(False)
            if self.spot:
                save_setting("position", self.spot)

    def _reset_position(self):
        self.spot = None
        save_setting("position", None)
        self.LayerShell.set_anchor(self.window, self.LayerShell.Edge.LEFT, False)
        self.LayerShell.set_margin(self.window, self.LayerShell.Edge.LEFT, 0)
        return False

    def _place(self):
        rest = 32
        if self.spot:
            # keep a spot saved on a larger monitor, or off screen by an older version, inside this one
            screen_width, screen_height = self._screen()
            own_width, own_height = self.window.get_width(), self.window.get_height()
            left = max(0, min(screen_width - own_width, self.spot[0] - own_width // 2))
            rest = max(0, min(screen_height - own_height, self.spot[1]))
            self.LayerShell.set_anchor(self.window, self.LayerShell.Edge.LEFT, True)
            self.LayerShell.set_margin(self.window, self.LayerShell.Edge.LEFT, int(left))
        # slides up into place
        self.LayerShell.set_margin(self.window, self.LayerShell.Edge.BOTTOM, int(rest - 62 * (1 - self.position)))

    def _show(self, text, lang, busy, hide_after):
        self.label.set_text(text)
        self.chip.set_label(LABELS[lang])
        self.busy, self.target = busy, 1.0
        if self.hide_timer:
            self.GLib.source_remove(self.hide_timer)
            self.hide_timer = 0
        if hide_after:
            self.hide_timer = self.GLib.timeout_add(hide_after, self._expired)
        self.window.set_visible(True)
        if not self.timer:
            self.timer = self.GLib.timeout_add(16, self._tick)
        return False

    def _expired(self):
        self.hide_timer = 0
        self.target = 0.0
        return False

    def _hide(self):
        self.target = 0.0
        return False

    def _tick(self):
        # slide and fade toward the target (ease-out); stays put and visible while being dragged
        self.position += ((1.0 if self.dragging else self.target) - self.position) * 0.18
        if not self.dragging:
            self._place()
        self.window.set_opacity(min(1.0, self.position * 1.2))
        self.phase += 0.14
        self.shown += (self.level - self.shown) * (0.45 if self.level > self.shown else 0.12)
        self.bars.queue_draw()
        if not self.dragging and self.target == 0 and self.position < 0.03:
            self.window.set_visible(False)
            self.timer = 0
            return False
        return True

    def _draw(self, area, cairo, width, height):
        cairo.set_source_rgb(0.36, 0.55, 1.0)
        cairo.set_line_width(4)
        cairo.set_line_cap(1)   # round
        for i in range(9):
            middle = 1 - abs(i - 4) / 9 * 1.3
            if self.busy:
                h = 5 + 12 * max(0.0, math.sin(self.phase * 1.5 - i * 0.55))
            else:
                h = 5 + 25 * self.shown * middle * (0.65 + 0.35 * math.sin(self.phase * 1.7 + i * 0.9))
            x = 3 + i * 7
            cairo.move_to(x, (height - h) / 2 + 1)
            cairo.line_to(x, (height + h) / 2 - 1)
            cairo.stroke()


class Notifications:
    """Fallback without layer-shell: a single notification that is updated in place."""

    def __init__(self):
        import threading
        self.done = threading.Event()
        self.last = ""

    def run(self):
        self.done.wait()

    def quit(self):
        self.done.set()

    def show(self, text, lang, busy=False, hide_after=0):
        if text != self.last:
            self.last = text
            notify(f"Gooya · {LABELS[lang]}", text, replace=True)

    def set_level(self, level):
        pass

    def hide(self):
        self.last = ""

    def reset_position(self):
        pass
