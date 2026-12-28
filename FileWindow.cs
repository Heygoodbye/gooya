using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;
using FontFamily = System.Windows.Media.FontFamily;
using FlowDirection = System.Windows.FlowDirection;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Image = System.Windows.Controls.Image;
using Orientation = System.Windows.Controls.Orientation;

namespace Gooya;

/// <summary>Progress of one "Transcript with Gooya" job: a frameless card.</summary>
public sealed class FileWindow : Window
{
    private const double BarWidth = 424;

    private readonly string _file;
    private readonly bool _closeWhenDone;
    private readonly TextBlock _status = new(), _heard = new(), _percent = new();
    private readonly Border _fill = new() { Height = 4, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TranslateTransform _slide = new();
    private readonly StackPanel _buttons = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
    private CancellationTokenSource _cancel = new();
    private string _language = "auto";

    /// <summary>Diagnostics: render the finished window to this png and close.</summary>
    public string? SnapshotTo { get; set; }

    public FileWindow(string file, bool closeWhenDone)
    {
        _file = file;
        _closeWhenDone = closeWhenDone;
        Title = "Transcript with Gooya";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Foreground = Brushes.White;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        FontSize = 13;
        UseLayoutRounding = true;

        var logo = new BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "assets", "logo.png")));
        Icon = logo;

        // header: logo, title + file name, window buttons
        var mark = new Image { Source = logo, Width = 40, Height = 40, Margin = new Thickness(0, 0, 12, 0) };
        RenderOptions.SetBitmapScalingMode(mark, BitmapScalingMode.HighQuality);
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock { Text = "Gooya Transcript", FontSize = 15, FontWeight = FontWeights.SemiBold });
        titles.Children.Add(new TextBlock { Text = Path.GetFileName(file), Opacity = 0.5, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = file });
        var window = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
        window.Children.Add(Glyph("\uE921", () => WindowState = WindowState.Minimized));
        window.Children.Add(Glyph("\uE8BB", Close));
        var header = new DockPanel();
        DockPanel.SetDock(mark, Dock.Left);
        DockPanel.SetDock(window, Dock.Right);
        header.Children.Add(mark);
        header.Children.Add(window);
        header.Children.Add(titles);

        // status line with percentage
        _status.FlowDirection = FlowDirection.RightToLeft;
        _status.TextTrimming = TextTrimming.CharacterEllipsis;
        _percent.Opacity = 0.5;
        var line = new DockPanel { Margin = new Thickness(0, 22, 0, 8), LastChildFill = true };
        DockPanel.SetDock(_percent, Dock.Left);
        line.Children.Add(_percent);
        _status.TextAlignment = TextAlignment.Left;   // right edge, in right-to-left flow
        line.Children.Add(_status);

        _fill.Background = new LinearGradientBrush(Color.FromRgb(0x2F, 0x55, 0xFF), Color.FromRgb(0x7C, 0x9B, 0xFF), 0);
        _fill.RenderTransform = _slide;
        var track = new Border
        {
            Width = BarWidth, Height = 4, CornerRadius = new CornerRadius(2), ClipToBounds = true,
            Background = new SolidColorBrush(Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF)), Child = _fill,
        };

        _heard.Opacity = 0.45;
        _heard.Height = 38;
        _heard.LineHeight = 19;
        _heard.TextWrapping = TextWrapping.Wrap;
        _heard.TextTrimming = TextTrimming.CharacterEllipsis;
        _heard.Margin = new Thickness(0, 14, 0, 16);

        var card = new Border
        {
            CornerRadius = new CornerRadius(20),
            Padding = new Thickness(23),
            Margin = new Thickness(24),   // room for the shadow
            Background = new SolidColorBrush(Color.FromRgb(0x12, 0x14, 0x1C)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { BlurRadius = 28, ShadowDepth = 8, Direction = 270, Opacity = 0.45 },
            Child = new StackPanel { Children = { header, line, track, _heard, _buttons } },
            RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
        };
        card.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
        Content = card;

        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Loaded += (_, _) =>
        {
            var scale = new ScaleTransform(0.94, 0.94);
            card.RenderTransform = scale;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var grow = new DoubleAnimation(1, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
            Begin("auto");
        };
        Closed += (_, _) => _cancel.Cancel();
    }

    private void Begin(string lang)
    {
        _cancel = new CancellationTokenSource();
        var cancel = _cancel.Token;
        Progress(null);
        _heard.Text = "";
        _status.Text = "در صف…";
        Buttons(("انصراف", Close));
        var recent = "";
        new Thread(() =>
        {
            try
            {
                // one file at a time, also across several selected files (each gets its own process)
                using var turn = new Mutex(false, "Gooya.Files");
                try { while (!turn.WaitOne(200)) cancel.ThrowIfCancellationRequested(); }
                catch (AbandonedMutexException) { }
                try
                {
                    Post(cancel, () => _status.Text = "در حال تبدیل گفتار به متن…");
                    var (path, used) = FileTranscript.Run(_file, lang,
                        p => Post(cancel, () => Progress(p)),
                        words =>
                        {
                            recent = (recent + " " + words).Trim();
                            if (recent.Length > 120) recent = recent[^120..];
                            var shown = recent;
                            Post(cancel, () => Show(shown));
                        }, cancel);
                    Post(cancel, () => Done(path, used));
                }
                finally { turn.ReleaseMutex(); }
            }
            catch (Exception e)
            {
                Post(cancel, () =>
                {
                    Progress(0);
                    _status.Text = "خطا در خواندن فایل";
                    Show(e.Message);
                    Buttons(("بستن", Close));
                    if (_closeWhenDone) Close();
                });
            }
        }) { IsBackground = true }.Start();
    }

    private void Post(CancellationToken cancel, Action action) =>
        Dispatcher.BeginInvoke(() => { if (!cancel.IsCancellationRequested) action(); });

    /// <summary>null: length unknown yet, show a moving segment.</summary>
    private void Progress(double? value)
    {
        _slide.BeginAnimation(TranslateTransform.XProperty, null);
        _slide.X = 0;
        if (value is double v)
        {
            _fill.Width = BarWidth * v;
            _percent.Text = $"{v * 100:F0}%";
            return;
        }
        _fill.Width = 110;
        _percent.Text = "";
        _slide.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(-110, BarWidth, TimeSpan.FromSeconds(1.3)) { RepeatBehavior = RepeatBehavior.Forever });
    }

    private void Show(string words)
    {
        bool rtl = false;
        foreach (char c in words)
            if (char.IsLetter(c)) { rtl = c >= 0x0590 && c <= 0x08FF || c >= 0xFB50; break; }
        _heard.FlowDirection = rtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        _heard.Text = words;
    }

    private void Done(string? path, string used)
    {
        _language = used;
        Progress(1);
        string other = _language == "fa" ? "en" : "fa";
        var again = (other == "fa" ? "دوباره به فارسی" : "دوباره به انگلیسی", (Action)(() => Begin(other)));
        if (path == null)
        {
            _status.Text = "گفتاری در فایل پیدا نشد";
            Buttons(("بستن", Close), again);
        }
        else
        {
            _status.Text = $"آماده شد · {(used == "fa" ? "فارسی" : "انگلیسی")}";
            // the first one is the primary button, at the far right
            Buttons(again,
                    ("نمایش در پوشه", () => Process.Start("explorer.exe", $"/select,\"{path}\"")),
                    ("باز کردن متن", () => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })));
        }
        if (SnapshotTo != null) Snapshot(SnapshotTo);
        else if (_closeWhenDone) Close();
    }

    /// <summary>The last button is the primary one.</summary>
    private void Buttons(params (string Text, Action Click)[] buttons)
    {
        _buttons.Children.Clear();
        for (int i = 0; i < buttons.Length; i++)
        {
            var (text, click) = buttons[i];
            bool primary = i == buttons.Length - 1 && buttons.Length > 1;
            var b = new Button
            {
                Content = text, Template = ButtonTemplate, Cursor = Cursors.Hand, Foreground = Brushes.White,
                FlowDirection = FlowDirection.RightToLeft, Margin = new Thickness(8, 0, 0, 0),
                Background = new SolidColorBrush(primary ? Color.FromRgb(0x2F, 0x55, 0xFF) : Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF)),
                FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal,
            };
            b.Click += (_, _) => click();
            _buttons.Children.Add(b);
        }
    }

    private Button Glyph(string glyph, Action click)
    {
        var b = new Button
        {
            Content = glyph, Template = GlyphTemplate, Cursor = Cursors.Hand, Foreground = Brushes.White,
            Background = Brushes.Transparent, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 10,
        };
        b.Click += (_, _) => click();
        return b;
    }

    // rounded, flat; a light veil on hover, a dark one while pressed
    private static readonly ControlTemplate ButtonTemplate = Template("10", "16,8,16,9", "");
    private static readonly ControlTemplate GlyphTemplate = Template("8", "0", "Width='30' Height='28'");

    private static ControlTemplate Template(string radius, string padding, string size) => (ControlTemplate)XamlReader.Parse($@"
<ControlTemplate TargetType='Button' xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
  <Grid {size}>
    <Border Background='{{TemplateBinding Background}}' CornerRadius='{radius}'/>
    <Border x:Name='veil' Background='White' Opacity='0' CornerRadius='{radius}'/>
    <ContentPresenter Margin='{padding}' HorizontalAlignment='Center' VerticalAlignment='Center'/>
  </Grid>
  <ControlTemplate.Triggers>
    <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='veil' Property='Opacity' Value='0.10'/></Trigger>
    <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='veil' Property='Opacity' Value='0.14'/></Trigger>
    <Trigger Property='IsPressed' Value='True'>
      <Setter TargetName='veil' Property='Background' Value='Black'/><Setter TargetName='veil' Property='Opacity' Value='0.18'/>
    </Trigger>
  </ControlTemplate.Triggers>
</ControlTemplate>");

    private async void Snapshot(string png)
    {
        await System.Threading.Tasks.Task.Delay(500);
        var root = (FrameworkElement)Content;
        double w = ActualWidth, h = ActualHeight;
        var bmp = new RenderTargetBitmap((int)(w * 2), (int)(h * 2), 192, 192, PixelFormats.Pbgra32);
        bmp.Render(this);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using (var file = File.Create(png)) encoder.Save(file);
        Close();
    }
}
