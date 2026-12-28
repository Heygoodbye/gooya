using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using Cursors = System.Windows.Input.Cursors;
using FlowDirection = System.Windows.FlowDirection;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace Gooya;

/// <summary>The bottom-center pill. Never takes focus, so the caret stays where the user clicked.</summary>
public sealed class Overlay : Window
{
    private const double W = 620, H = 150;
    private const int BarCount = 9;

    private readonly Border _pill;
    private readonly TextBlock _text = new(), _chipText = new();
    private readonly Rectangle[] _bars = new Rectangle[BarCount];
    private readonly TranslateTransform _move = new(0, 60);
    private readonly ScaleTransform _scale = new(0.85, 0.85);
    private double _level, _shown, _phase;
    private bool _visible, _rendering, _busy;
    private int _generation;

    public event Action? LanguageClicked;
    public event Action? StopClicked;

    public Overlay()
    {
        Width = W; Height = H;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        ResizeMode = ResizeMode.NoResize;

        var bars = new StackPanel { Orientation = Orientation.Horizontal, Height = 34, Margin = new Thickness(0, 0, 14, 0), Cursor = Cursors.Hand };
        var gradient = new LinearGradientBrush(Color.FromRgb(0x5E, 0xEA, 0xD4), Color.FromRgb(0x81, 0x8C, 0xF8), 90);
        for (int i = 0; i < BarCount; i++)
        {
            _bars[i] = new Rectangle { Width = 4, Height = 5, RadiusX = 2, RadiusY = 2, Fill = gradient, Margin = new Thickness(1.5, 0, 1.5, 0), VerticalAlignment = VerticalAlignment.Center };
            bars.Children.Add(_bars[i]);
        }
        bars.Background = Brushes.Transparent;
        bars.MouseLeftButtonUp += (_, _) => StopClicked?.Invoke();

        _text.Foreground = Brushes.White;
        _text.FontSize = 15;
        _text.FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        _text.TextWrapping = TextWrapping.NoWrap;
        _text.VerticalAlignment = VerticalAlignment.Center;
        _text.MaxWidth = 400;
        _text.MinWidth = 120;

        _chipText.Foreground = new SolidColorBrush(Color.FromRgb(0xC7, 0xD2, 0xFE));
        _chipText.FontSize = 12;
        _chipText.FontWeight = FontWeights.SemiBold;
        _chipText.HorizontalAlignment = HorizontalAlignment.Center;
        var chip = new Border
        {
            CornerRadius = new CornerRadius(12), Padding = new Thickness(10, 4, 10, 5), MinWidth = 46,
            Background = new SolidColorBrush(Color.FromArgb(0x33, 0x81, 0x8C, 0xF8)),
            Margin = new Thickness(14, 0, 0, 0), Cursor = Cursors.Hand, Child = _chipText,
            VerticalAlignment = VerticalAlignment.Center,
        };
        chip.MouseLeftButtonUp += (_, _) => LanguageClicked?.Invoke();

        var row = new StackPanel { Orientation = Orientation.Horizontal, FlowDirection = FlowDirection.LeftToRight };
        row.Children.Add(bars);
        row.Children.Add(_text);
        row.Children.Add(chip);

        _pill = new Border
        {
            Child = row,
            CornerRadius = new CornerRadius(28),
            Padding = new Thickness(22, 10, 14, 10),
            MinHeight = 56,
            Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x14, 0x16, 0x1F)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 26),
            Effect = new DropShadowEffect { BlurRadius = 24, ShadowDepth = 6, Opacity = 0.45, Color = Colors.Black, Direction = 270 },
            RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
            RenderTransform = new TransformGroup { Children = { _scale, _move } },
            Opacity = 0,
        };
        Content = new Grid { Children = { _pill } };

        SourceInitialized += (_, _) =>
        {
            var source = (HwndSource)PresentationSource.FromVisual(this)!;
            int style = Native.GetWindowLong(source.Handle, -20);
            Native.SetWindowLong(source.Handle, -20, style | 0x08000000 | 0x00000080);  // NOACTIVATE | TOOLWINDOW
            source.AddHook((IntPtr h, int msg, IntPtr wp, IntPtr lp, ref bool handled) =>
            {
                if (msg != 0x21) return IntPtr.Zero;   // WM_MOUSEACTIVATE
                handled = true;
                return (IntPtr)3;                      // MA_NOACTIVATE
            });
        };
    }

    public void Appear()
    {
        _generation++;
        if (!IsVisible) Show();
        if (!_visible) Place();
        _visible = true;
        if (!_rendering) { CompositionTarget.Rendering += Animate; _rendering = true; }
        var spring = new BackEase { Amplitude = 0.55, EasingMode = EasingMode.EaseOut };
        var smooth = new CubicEase { EasingMode = EasingMode.EaseOut };
        _move.BeginAnimation(TranslateTransform.YProperty, To(0, 420, spring));
        _scale.BeginAnimation(ScaleTransform.ScaleXProperty, To(1, 420, spring));
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty, To(1, 420, spring));
        _pill.BeginAnimation(OpacityProperty, To(1, 200, smooth));
    }

    public void Disappear()
    {
        if (!_visible) return;
        _visible = false;
        int generation = ++_generation;
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        _move.BeginAnimation(TranslateTransform.YProperty, To(50, 240, ease));
        _scale.BeginAnimation(ScaleTransform.ScaleXProperty, To(0.9, 240, ease));
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty, To(0.9, 240, ease));
        var fade = To(0, 240, ease);
        fade.Completed += (_, _) =>
        {
            if (generation != _generation) return;
            CompositionTarget.Rendering -= Animate;
            _rendering = false;
            Hide();
        };
        _pill.BeginAnimation(OpacityProperty, fade);
    }

    private static DoubleAnimation To(double value, int ms, IEasingFunction ease) =>
        new(value, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease };

    /// <summary>Bottom center of the screen that holds the focused window.</summary>
    private void Place()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var area = System.Windows.Forms.Screen.FromHandle(Native.GetForegroundWindow()).WorkingArea;
        const uint flags = 0x0001 | 0x0010 | 0x0004;   // NOSIZE | NOACTIVATE | NOZORDER
        Native.SetWindowPos(hwnd, IntPtr.Zero, area.Left + area.Width / 2, area.Top + area.Height / 2, 0, 0, flags);
        double k = Native.GetDpiForWindow(hwnd) / 96.0;
        Native.SetWindowPos(hwnd, IntPtr.Zero, area.Left + (area.Width - (int)(W * k)) / 2, area.Bottom - (int)(H * k), 0, 0, flags);
    }

    public void SetLanguage(string label) => _chipText.Text = label;

    /// <summary>Shows the end of the text (what was just said), right-to-left for Persian.</summary>
    public void SetText(string text, bool hint = false)
    {
        bool rtl = false;
        foreach (char c in text)
            if (char.IsLetter(c)) { rtl = c >= 0x0590 && c <= 0x08FF || c >= 0xFB50; break; }
        const int keep = 46;
        if (text.Length > keep)
        {
            int cut = text.IndexOf(' ', text.Length - keep);
            text = "… " + text[(cut < 0 ? text.Length - keep : cut + 1)..];
        }
        _text.FlowDirection = rtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        _text.TextAlignment = TextAlignment.Left;
        _text.Opacity = hint ? 0.55 : 1;
        _text.Text = text;
    }

    public void SetLevel(double level) => _level = Math.Clamp(level, 0, 1);

    /// <summary>Busy: the recording ended and the last words are still being recognized.</summary>
    public void SetBusy(bool busy) => _busy = busy;

    private void Animate(object? sender, EventArgs e)
    {
        _phase += 0.14;
        _shown += (_level - _shown) * (_level > _shown ? 0.45 : 0.12);
        for (int i = 0; i < BarCount; i++)
        {
            double middle = 1 - Math.Abs(i - (BarCount - 1) / 2.0) / BarCount * 1.3;
            double wave = 0.65 + 0.35 * Math.Sin(_phase * 1.7 + i * 0.9);
            double h = _busy
                ? 5 + 12 * Math.Max(0, Math.Sin(_phase * 1.5 - i * 0.55))
                : 5 + 29 * _shown * middle * wave + 2 * Math.Max(0, Math.Sin(_phase * 0.6 - i * 0.6));
            _bars[i].Height = Math.Min(34, h);
        }
    }
}
