# گویا روی لینوکس (Arch)

> ✅ **تست‌شده:** روی Arch Linux با [Omarchy](https://omarchy.org) (Hyprland) امتحان شده و بدون مشکل کار کرده است. روی دسکتاپ‌ها و توزیع‌های دیگر هنوز تست نشده؛ اگر خطایی دیدی، خروجی `gooya daemon` را در یک Issue بفرست.

## نصب روی Arch

```bash
git clone https://github.com/Heygoodbye/gooya.git
cd gooya/linux
makepkg -si
```

بعد بسته‌ی مخصوص دسکتاپ خودت را نصب کن:

| دسکتاپ | برای تایپ |
|---|---|
| Hyprland، Sway و بقیه‌ی wlroots | `sudo pacman -S wtype` |
| KDE Plasma و GNOME (Wayland) | `sudo pacman -S wl-clipboard ydotool` و بعد `systemctl --user enable --now ydotool` |
| X11 | `sudo pacman -S xdotool` |

یک بار خارج و وارد شو (یا `gooya daemon &` را اجرا کن).

## جابه‌جا کردن نوار
نوار را با ماوس بگیر و هر جا خواستی بکش؛ دفعه‌ی بعد همان‌جا باز می‌شود.
برگشت به پایین‌وسط: `gooya reset-position`.

## اگر متنی تایپ نشد
```bash
gooya doctor
```
چند ثانیه حرف بزن و خروجی را در Issue بفرست: نشان می‌دهد مشکل از میکروفون است، از تشخیص یا از تایپ.

برای گرفتن نسخه‌ی جدید: `git pull` و بعد `makepkg -sif` و `gooya quit; gooya daemon &`.

## کلید میانبر

در Wayland برنامه‌ها کلید سراسری ندارند، پس کلید را در خود دسکتاپ تعریف کن.

Hyprland (`~/.config/hypr/hyprland.conf`):

```ini
bind = , Control_R, exec, gooya toggle
bind = CTRL ALT, L, exec, gooya lang
# یا نگه‌داشتن برای حرف زدن:
# bind  = , F8, exec, gooya start --hold
# bindr = , F8, exec, gooya stop
```

Sway (`~/.config/sway/config`):

```
bindsym Ctrl+Alt+space exec gooya toggle
bindsym Ctrl+Alt+l exec gooya lang
```

GNOME: Settings ← Keyboard ← Custom Shortcuts، دستور `gooya toggle`.
KDE: System Settings ← Shortcuts ← Add Command، دستور `gooya toggle`.

## متنِ ویدیو و فایل صوتی

راست‌کلیک ← **Transcript with Gooya** (در Dolphin؛ در GNOME Files با بسته‌ی `python-nautilus`)،
یا در هر فایل‌منیجر «Open With ← Gooya Transcript». از ترمینال:

```bash
gooya transcribe video.mp4 --lang fa
```

## تفاوت‌ها با نسخه‌ی ویندوز

- نوار پایین صفحه روی دسکتاپ‌هایی که `layer-shell` دارند (Hyprland، Sway، KDE) دیده می‌شود؛ روی GNOME و X11 به‌جای آن اعلان می‌آید.
- پیشرفت ترنسکریپت فایل با اعلان نشان داده می‌شود و پنجره ندارد.
- در KDE و GNOME متن با `Ctrl+V` چسبانده می‌شود (و جای محتوای کلیپ‌بورد را می‌گیرد)؛ ترمینال‌ها که `Ctrl+Shift+V` می‌خواهند آن را دریافت نمی‌کنند.

## بقیه‌ی توزیع‌ها

`python-gobject`، `python-cairo` (در Debian/Ubuntu: `python3-gi-cairo`)، `gtk4`، `gtk4-layer-shell`، `ffmpeg` و `libnotify` را از مخزن توزیع نصب کن، بعد داخل ریپو:

```bash
python -m venv --system-site-packages ~/.local/share/gooya-venv
~/.local/share/gooya-venv/bin/pip install wasmtime
PYTHONPATH=linux ~/.local/share/gooya-venv/bin/python -m gooya daemon
```
