using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Backup360.Core;

namespace Backup360.UI;

/// <summary>
/// Veritabanlarının veri ve günlük (log) dosyası boyutlarını silindirlerle gösterir. Silindir yüksekliği boyutun
/// kareköküyle orantılıdır: küçük veritabanları da görünür kalır. Günlük silindiri saydamdır, içindeki dolu kısım
/// günlüğün doluluk oranıdır. Açılışta silindirler tabandan yükselir.
/// </summary>
public static class DbSizeView
{
    private const double Width = 58, Radius = 9, MaxHeight = 120, MinHeight = 8;
    public static readonly Color DataColor = Color.FromRgb(59, 130, 246), LogColor = Color.FromRgb(245, 158, 11), FullColor = Color.FromRgb(239, 68, 68);
    public static readonly Color GrowthColor = Color.FromRgb(16, 185, 129), ShrinkColor = Color.FromRgb(148, 163, 184);
    public const double LogFullPercent = 90;
    private const double GrowthTrack = 168;

    public static FrameworkElement Build(IReadOnlyList<DbSize> list, bool animate = true)
    {
        var root = new StackPanel();
        if (list.Count == 0)
        {
            root.Children.Add(Muted("Bu işte gösterilecek veritabanı yok."));
            return root;
        }

        var growing = list.Where(d => d.DailyGrowth != null).ToList();
        var summary = $"{list.Count} veritabanı  ·  Veri {Fmt.Size(list.Sum(d => d.DataBytes))}  ·  Log {Fmt.Size(list.Sum(d => d.LogBytes))}";
        if (growing.Count > 0) summary += $"  ·  Günde yaklaşık {Signed(growing.Sum(d => d.DailyGrowth!.Value))}";
        root.Children.Add(new TextBlock { Text = summary, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 0, 0, 6) });

        var legend = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 0, 0, 4) };
        legend.Children.Add(Key(DataColor, "Veri dosyaları"));
        legend.Children.Add(Key(LogColor, "Log dosyası (dolu kısmı koyu)"));
        legend.Children.Add(Key(FullColor, $"Log %{LogFullPercent:0} ve üzeri dolu"));
        legend.Children.Add(Key(GrowthColor, "Günlük büyüme hızı"));
        root.Children.Add(legend);
        root.Children.Add(Muted("Günlük büyüme, SQL Server'ın yedek geçmişindeki son 60 günün ilk ve son tam yedeği arasındaki farktan hesaplanır.", 12));

        var max = Math.Max(1, list.Max(d => Math.Max(d.DataBytes, d.LogBytes)));
        double Height(long bytes) => bytes <= 0 ? 0 : Math.Max(MinHeight, Math.Sqrt(bytes / (double)max) * MaxHeight);

        var maxGrowth = Math.Max(1, list.Max(d => Math.Abs(d.DailyGrowth ?? 0)));
        var cards = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        for (var i = 0; i < list.Count; i++)
        {
            var d = list[i];
            var delay = animate ? Math.Min(i, 20) * 60 : -1;
            var full = d.LogUsedPercent >= LogFullPercent;

            var pair = new Grid { Height = MaxHeight + 2 * Radius + 4, Margin = new Thickness(0, 8, 0, 4) };
            pair.ColumnDefinitions.Add(new ColumnDefinition());
            pair.ColumnDefinitions.Add(new ColumnDefinition());
            var data = Cylinder(Height(d.DataBytes), DataColor, null, delay);
            var log = Cylinder(Height(d.LogBytes), full ? FullColor : LogColor, d.LogUsedPercent is { } used ? Math.Clamp(used / 100, 0, 1) : 1, delay);
            Grid.SetColumn(log, 1);
            pair.Children.Add(data);
            pair.Children.Add(log);

            var labels = new Grid();
            labels.ColumnDefinitions.Add(new ColumnDefinition());
            labels.ColumnDefinitions.Add(new ColumnDefinition());
            var dataText = Value("Veri", Fmt.Size(d.DataBytes), null);
            var logText = Value("Log", Fmt.Size(d.LogBytes) + (d.LogUsedPercent is { } p ? " · %" + (p >= 99.95 ? 100 : Math.Floor(p * 10) / 10).ToString("0.#", System.Globalization.CultureInfo.GetCultureInfo("tr-TR")) : ""), full ? new SolidColorBrush(FullColor) : null);
            Grid.SetColumn(logText, 1);
            labels.Children.Add(dataText);
            labels.Children.Add(logText);

            var growth = Growth(d.DailyGrowth, maxGrowth, delay);

            var stack = new StackPanel();
            stack.Children.Add(new TextBlock { Text = d.Name, FontWeight = FontWeights.SemiBold, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Center, ToolTip = d.Name });
            stack.Children.Add(pair);
            stack.Children.Add(labels);
            stack.Children.Add(growth);

            var card = new Border { Width = 196, Padding = new Thickness(12, 10, 12, 12), Margin = new Thickness(0, 0, 10, 10), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Child = stack };
            card.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
            if (delay >= 0) card.Loaded += (_, _) => card.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(350)) { BeginTime = TimeSpan.FromMilliseconds(delay) });
            cards.Children.Add(card);
        }
        root.Children.Add(cards);
        return root;
    }

    /// <summary>
    /// Günlük büyüme hızı: en hızlı büyüyen veritabanına göre ölçekli çubuk ve işaretli miktar. Çubuk açılışta
    /// soldan dolar; büyüyen veritabanında ok hafifçe yukarı aşağı oynar. Küçülme gri gösterilir.
    /// </summary>
    private static FrameworkElement Growth(long? daily, long max, int delay)
    {
        var stack = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        if (daily is not { } g)
        {
            var none = Muted("Büyüme: yedek geçmişi yok", 12.5);
            none.HorizontalAlignment = HorizontalAlignment.Center;
            stack.Children.Add(none);
            return stack;
        }

        var color = g < 0 ? ShrinkColor : GrowthColor;
        var track = new Grid { Width = GrowthTrack, Height = 6, HorizontalAlignment = HorizontalAlignment.Center };
        var rail = new Border { CornerRadius = new CornerRadius(3), Background = new SolidColorBrush(color), Opacity = 0.2 };
        var width = g == 0 ? 0 : Math.Max(4, Math.Sqrt(Math.Abs(g) / (double)max) * GrowthTrack);
        var bar = new Border { CornerRadius = new CornerRadius(3), Background = new SolidColorBrush(color), Width = width, HorizontalAlignment = HorizontalAlignment.Left };
        track.Children.Add(rail);
        track.Children.Add(bar);
        stack.Children.Add(track);

        var line = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 5, 0, 0) };
        var arrow = new TextBlock { Text = g > 0 ? "▲" : g < 0 ? "▼" : "•", FontSize = 10, Foreground = new SolidColorBrush(color), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0) };
        line.Children.Add(arrow);
        line.Children.Add(new TextBlock { Text = $"Günde {Signed(g)}", FontSize = 12.5, FontWeight = FontWeights.SemiBold });
        stack.Children.Add(line);

        if (delay >= 0)
        {
            var grow = new ScaleTransform(0, 1);
            bar.RenderTransform = grow;
            bar.Loaded += (_, _) => grow.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(900)) { BeginTime = TimeSpan.FromMilliseconds(delay + 500), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            if (g > 0)
            {
                var move = new TranslateTransform();
                arrow.RenderTransform = move;
                arrow.Loaded += (_, _) => move.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(1.5, -2.5, TimeSpan.FromMilliseconds(700)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });
            }
        }
        return stack;
    }

    /// <summary>"+120,5 MB" ya da "−3,2 GB": işaretli günlük büyüme.</summary>
    public static string Signed(long bytes) => (bytes < 0 ? "−" : "+") + Fmt.Size(Math.Abs((double)bytes));

    /// <summary>
    /// Tabana oturan silindir. fill null ise dolu gövde; değilse saydam gövdenin içinde fill oranında dolu kısım.
    /// delay &gt;= 0 ise açılışta tabandan yükselir.
    /// </summary>
    private static FrameworkElement Cylinder(double height, Color color, double? fill, int delay)
    {
        var total = MaxHeight + 2 * Radius;
        var canvas = new Canvas { Width = Width, Height = total, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom };
        if (height <= 0) return canvas;
        if (fill is { } part)
        {
            Solid(canvas, total, height, color, 0.26);
            if (part > 0) Solid(canvas, total, Math.Max(2, height * part), color, 1);
        }
        else Solid(canvas, total, height, color, 1);

        if (delay >= 0)
        {
            var scale = new ScaleTransform(1, 0);
            canvas.RenderTransformOrigin = new Point(0.5, 1);
            canvas.RenderTransform = scale;
            canvas.Loaded += (_, _) => scale.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(800)) { BeginTime = TimeSpan.FromMilliseconds(delay), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }
        return canvas;
    }

    private static void Solid(Canvas canvas, double total, double height, Color color, double opacity)
    {
        var side = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        side.GradientStops.Add(new GradientStop(Shade(color, -0.28), 0));
        side.GradientStops.Add(new GradientStop(Shade(color, 0.30), 0.32));
        side.GradientStops.Add(new GradientStop(color, 0.62));
        side.GradientStops.Add(new GradientStop(Shade(color, -0.38), 1));
        var bottom = total - Radius;   // gövdenin alt kenarı
        Add(canvas, new Ellipse { Width = Width, Height = 2 * Radius, Fill = side, Opacity = opacity }, bottom - Radius);
        Add(canvas, new Rectangle { Width = Width, Height = height, Fill = side, Opacity = opacity }, bottom - height);
        Add(canvas, new Ellipse { Width = Width, Height = 2 * Radius, Fill = new SolidColorBrush(Shade(color, 0.42)), Opacity = opacity, Stroke = new SolidColorBrush(Shade(color, -0.2)), StrokeThickness = 0.6 }, bottom - height - Radius);
    }

    private static void Add(Canvas canvas, Shape shape, double top)
    {
        Canvas.SetTop(shape, top);
        canvas.Children.Add(shape);
    }

    /// <summary>amount &gt; 0 açar, &lt; 0 koyulaştırır.</summary>
    private static Color Shade(Color c, double amount)
    {
        byte Mix(byte v) => (byte)Math.Clamp(amount >= 0 ? v + (255 - v) * amount : v * (1 + amount), 0, 255);
        return Color.FromRgb(Mix(c.R), Mix(c.G), Mix(c.B));
    }

    private static FrameworkElement Value(string label, string value, Brush? brush)
    {
        var caption = Muted(label, 11.5);
        caption.HorizontalAlignment = HorizontalAlignment.Center;
        var text = new TextBlock { Text = value, FontSize = 12.5, HorizontalAlignment = HorizontalAlignment.Center };
        if (brush != null) { text.Foreground = brush; text.FontWeight = FontWeights.SemiBold; }
        return new StackPanel { Children = { caption, text } };
    }

    private static FrameworkElement Key(Color color, string text)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 18, 0) };
        panel.Children.Add(new Border { Width = 11, Height = 11, CornerRadius = new CornerRadius(3), Background = new SolidColorBrush(color), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(Muted(text, 12.5));
        return panel;
    }

    private static TextBlock Muted(string text, double size = 13)
    {
        var t = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        return t;
    }
}
