using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Backup360.Core;
using WUI = Wpf.Ui.Controls;

namespace Backup360.UI;

/// <summary>Çizelgedeki bir iş: o işin çalışmaları ve zamanlanmış bir sonraki başlangıcı.</summary>
public sealed record TimelineRow(string Name, IReadOnlyList<RunRecord> Runs, DateTime? Next);

/// <summary>Günün 0-1 aralığına oranlanmış bir çalışma çubuğu.</summary>
public sealed record TimelineBar(double Start, double End, string Status, string Tip);

/// <summary>
/// Panodaki iş çizelgesi: bugünün 00:00-24:00 zaman çizgisinde her işin ne zaman çalıştığı, ne kadar sürdüğü
/// ve nasıl bittiği; bugün içindeki sıradaki başlangıç işaretle gösterilir.
/// </summary>
public static class JobTimelineView
{
    public const int MaxRows = 10;
    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");

    /// <summary>Bugüne değen çalışmalar. Dünden süren çalışma 00:00'dan, süren çalışma şu ana kadar çizilir; atlananlar çizilmez.</summary>
    public static List<TimelineBar> Bars(IEnumerable<RunRecord> runs, DateTime now)
    {
        var day = now.Date;
        var bars = new List<TimelineBar>();
        foreach (var r in runs)
        {
            if (r.Status == "skipped" || !DateTime.TryParse(r.Started, out var start)) continue;
            var end = DateTime.TryParse(r.Ended, out var e) ? e : r.Status == "running" ? now : start;
            if (end < day || start >= day.AddDays(1)) continue;
            var from = Math.Max(0, (start - day).TotalDays);
            var to = Math.Min(1, Math.Max(from, (end - day).TotalDays));
            var size = r.Bytes > 0 ? " · " + Fmt.Size(r.Bytes) : "";
            bars.Add(new(from, to, r.Status, $"{start:HH:mm} → {(r.Status == "running" ? "sürüyor" : end.ToString("HH:mm"))} · {Fmt.Duration((long)(end - start).TotalSeconds)} · {Fmt.Status(r.Status).Text}{size}"));
        }
        return bars.OrderBy(b => b.Start).ToList();
    }

    public static FrameworkElement Build(IReadOnlyList<TimelineRow> rows, DateTime now)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = $"İş çizelgesi · bugün ({now.ToString("dd MMMM dddd", Tr)})", FontSize = 13.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
        var shown = rows.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).Take(MaxRows).ToList();
        var nowAt = (now - now.Date).TotalDays;

        panel.Children.Add(Line("", Hours(), ""));
        foreach (var row in shown)
        {
            var track = new Grid { Height = 18 };
            var back = new Border { CornerRadius = new CornerRadius(4), Height = 8, VerticalAlignment = VerticalAlignment.Center };
            back.SetResourceReference(Border.BackgroundProperty, "ControlFillColorSecondaryBrush");
            track.Children.Add(back);
            foreach (var b in Bars(row.Runs, now))
                track.Children.Add(At(b.Start, b.End, new Border { CornerRadius = new CornerRadius(4), Height = 12, MinWidth = 4, Background = Fmt.Status(b.Status).Color, ToolTip = b.Tip, VerticalAlignment = VerticalAlignment.Center }));
            if (row.Next is { } next && next.Date == now.Date)
            {
                var at = (next - now.Date).TotalDays;
                track.Children.Add(At(at, at, new Border { Width = 9, Height = 9, CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(2), BorderBrush = Fmt.Indigo, ToolTip = $"Sıradaki başlangıç: {next:HH:mm}", VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(-4, 0, 0, 0) }));
            }
            var marker = new Border { Width = 1.5, Opacity = 0.7, HorizontalAlignment = HorizontalAlignment.Left, ToolTip = $"Şu an: {now:HH:mm}" };
            marker.SetResourceReference(Border.BackgroundProperty, "TextFillColorPrimaryBrush");
            track.Children.Add(At(nowAt, nowAt, marker));
            var upcoming = row.Next is { } n ? (n.Date == now.Date ? "bugün " : n.Date == now.Date.AddDays(1) ? "yarın " : n.ToString("dd.MM ", Tr)) + n.ToString("HH:mm", Tr) : "zamanlanmamış";
            panel.Children.Add(Line(row.Name, track, "sıradaki: " + upcoming));
        }
        if (rows.Count > MaxRows) panel.Children.Add(Muted($"ve {rows.Count - MaxRows} iş daha.", 11.5));

        var legend = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        foreach (var status in new[] { "success", "warning", "failed", "running", "canceled" })
        {
            var (text, color) = Fmt.Status(status);
            legend.Children.Add(new Border { Width = 11, Height = 11, CornerRadius = new CornerRadius(3), Background = color, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center });
            var label = Muted(text, 11.5);
            label.Margin = new Thickness(0, 0, 14, 0);
            legend.Children.Add(label);
        }
        legend.Children.Add(new Border { Width = 9, Height = 9, CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(2), BorderBrush = Fmt.Indigo, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center });
        legend.Children.Add(Muted("Sıradaki başlangıç", 11.5));
        panel.Children.Add(legend);
        return new WUI.Card { Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 8, 0, 0), VerticalContentAlignment = VerticalAlignment.Top, Content = panel };
    }

    /// <summary>Saat başlıkları: 00, 03, ... 21.</summary>
    private static FrameworkElement Hours()
    {
        var grid = new Grid();
        for (var h = 0; h < 24; h += 3)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            var label = Muted(h.ToString("00"), 11);
            Grid.SetColumn(label, h / 3);
            grid.Children.Add(label);
        }
        return grid;
    }

    /// <summary>Öğeyi izin 0-1 aralığında [start, end] konumuna yerleştirir.</summary>
    private static FrameworkElement At(double start, double end, FrameworkElement child)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0, start), GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = end > start ? new GridLength(end - start, GridUnitType.Star) : GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0, 1 - end), GridUnitType.Star) });
        Grid.SetColumn(child, 1);
        grid.Children.Add(child);
        return grid;
    }

    private static FrameworkElement Line(string name, FrameworkElement middle, string right)
    {
        var grid = new Grid { Margin = new Thickness(0, 1, 0, 1) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        grid.Children.Add(new TextBlock { Text = name, FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0), ToolTip = name });
        Grid.SetColumn(middle, 1);
        grid.Children.Add(middle);
        var note = Muted(right, 11.5);
        note.HorizontalAlignment = HorizontalAlignment.Right;
        note.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(note, 2);
        grid.Children.Add(note);
        return grid;
    }

    private static TextBlock Muted(string text, double size)
    {
        var t = new TextBlock { Text = text, FontSize = size };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        return t;
    }
}
