using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Backup360.Core;
using LiveChartsCore;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using LiveChartsCore.SkiaSharpView.WPF;
using SkiaSharp;
using WUI = Wpf.Ui.Controls;

namespace Backup360.UI;

/// <summary>Bir işin son çalışmalarından çıkan özet. Başarı oranı ve ortalamalar yalnızca biten çalışmalardan hesaplanır.</summary>
public sealed record JobBoard(RunRecord? Last, RunRecord? LastGood, int Finished, int Good, double AverageSeconds, double AverageBytes, double BytesPerSecond)
{
    public const int Window = 30;

    public static JobBoard From(IReadOnlyList<RunRecord> runs)
    {
        // "Atlandı" ve "İptal" sonuç sayılmaz; başarı oranını bozmasınlar.
        var finished = runs.Where(r => r.Ended != null && r.Status is not ("running" or "skipped" or "canceled")).Take(Window).ToList();
        var good = finished.Where(r => r.Status == "success").ToList();
        var seconds = good.Sum(Fmt.RunSeconds);
        var bytes = good.Sum(r => (double)r.Bytes);
        return new(runs.FirstOrDefault(), runs.FirstOrDefault(r => r.Status == "success"), finished.Count, good.Count,
            good.Count > 0 ? seconds / good.Count : 0, good.Count > 0 ? bytes / good.Count : 0, seconds > 0 ? bytes / seconds : 0);
    }
}

/// <summary>İş ayrıntısındaki "Pano" sekmesi: en üstte son durum, altında özet kutuları ve iki grafik.</summary>
public static class JobBoardView
{
    public const int DurationRuns = 20;
    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");

    public static FrameworkElement Build(Job job, IReadOnlyList<RunRecord> runs, DateTime now)
    {
        var board = JobBoard.From(runs);
        var root = new StackPanel();
        root.Children.Add(LastStatus(board.Last, now));
        if (runs.Count == 0) return root;

        var tiles = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1, Margin = new Thickness(-4, 8, -4, 0) };
        tiles.Children.Add(Tile("Son başarılı yedek", board.LastGood is { } g && Parse(g.Started) is { } when ? Ago(now - when) : "Hiç yok",
            board.LastGood is { } lg ? Parse(lg.Started)?.ToString("dd.MM.yyyy HH:mm", Tr) ?? "" : "Bu iş henüz başarıyla bitmedi", board.LastGood == null ? Fmt.Danger : null));
        tiles.Children.Add(Tile("Başarı oranı", board.Finished > 0 ? $"%{100.0 * board.Good / board.Finished:0}" : "—",
            board.Finished > 0 ? $"son {board.Finished} çalışmanın {board.Good} tanesi başarılı" : "biten çalışma yok", board.Finished > 0 && board.Good < board.Finished ? Fmt.Warning : null));
        tiles.Children.Add(Tile("Ortalama süre", board.Good > 0 ? Fmt.Duration((long)board.AverageSeconds) : "—",
            board.BytesPerSecond > 0 ? $"ortalama hız {Fmt.Size(board.BytesPerSecond)}/sn" : "başarılı çalışmalardan"));
        tiles.Children.Add(Tile("Ortalama boyut", board.Good > 0 ? Fmt.Size(board.AverageBytes) : "—", "çalışma başına gönderilen"));
        tiles.Children.Add(Tile("Zamanlama", job.Schedule.Type == "none" ? "Elle" : "Zamanlı", job.Schedule.Describe()));
        root.Children.Add(tiles);

        var charts = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        charts.ColumnDefinitions.Add(new ColumnDefinition());
        charts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        charts.ColumnDefinitions.Add(new ColumnDefinition());
        charts.Children.Add(ChartCard("Gönderilen veri · son 14 gün", SizeChart(runs, now)));
        var duration = ChartCard($"Süre · son {DurationRuns} çalışma", DurationChart(runs));
        Grid.SetColumn(duration, 2);
        charts.Children.Add(duration);
        root.Children.Add(charts);
        return root;
    }

    private static FrameworkElement LastStatus(RunRecord? last, DateTime now)
    {
        var (text, brush) = Fmt.Status(last?.Status);
        var panel = new StackPanel();
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        line.Children.Add(new TextBlock { Text = "Son durum", FontSize = 13.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        line.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 2, 10, 3), Margin = new Thickness(10, 0, 10, 0), Background = brush, VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = text, FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White },
        });
        if (last != null)
        {
            var parts = new List<string>();
            if (Parse(last.Started) is { } started) parts.Add($"{started.ToString("dd.MM.yyyy HH:mm", Tr)} ({Ago(now - started)})");
            if (last.Ended != null) parts.Add("süre " + Fmt.Duration((long)Fmt.RunSeconds(last)));
            if (last.Bytes > 0) parts.Add(Fmt.Size(last.Bytes) + " gönderildi");
            line.Children.Add(Muted(string.Join(" · ", parts), 12.5, VerticalAlignment.Center));
        }
        panel.Children.Add(line);
        var detail = last == null ? "Bu iş henüz hiç çalışmadı." : last.Detail.Trim();
        if (detail.Length > 0)
        {
            var note = Muted(detail.Length > 400 ? detail[..400] + "…" : detail, 12.5);
            note.Margin = new Thickness(0, 6, 0, 0);
            if (last?.Status is "failed" or "corrupt" or "ransomware") note.Foreground = Fmt.Danger;
            panel.Children.Add(note);
        }
        return new WUI.Card { Padding = new Thickness(14, 10, 14, 10), Content = panel };
    }

    private static CartesianChart SizeChart(IReadOnlyList<RunRecord> runs, DateTime now)
    {
        var buckets = RunStats.Build(runs, "daily", now.Date);
        var (ink, grid) = Paints();
        return new CartesianChart
        {
            Height = 190, Background = Brushes.Transparent, LegendPosition = LiveChartsCore.Measure.LegendPosition.Hidden,
            Series = new ISeries[]
            {
                new ColumnSeries<double> { Name = "Gönderilen", Values = buckets.Select(b => (double)b.Bytes).ToArray(), Fill = new SolidColorPaint(SKColor.Parse("#6366F1")), MaxBarWidth = 30, Rx = 4, Ry = 4,
                    YToolTipLabelFormatter = p => Fmt.Size(p.Coordinate.PrimaryValue) },
            },
            XAxes = new[] { new Axis { Labels = buckets.Select(b => b.Label).ToArray(), LabelsPaint = ink, TextSize = 11 } },
            YAxes = new[] { new Axis { MinLimit = 0, Labeler = v => v <= 0 ? "0" : Fmt.Size(v), LabelsPaint = ink, SeparatorsPaint = grid, TextSize = 12 } },
        };
    }

    /// <summary>Son çalışmaların süresi, eskiden yeniye. Sorunlu çalışmalar ayrı renkte; lejant ikisini adlandırır.</summary>
    private static CartesianChart DurationChart(IReadOnlyList<RunRecord> runs)
    {
        var list = runs.Where(r => r.Ended != null && r.Status != "skipped").Take(DurationRuns).Reverse().ToList();
        var (ink, grid) = Paints();
        double[] Of(Func<RunRecord, bool> pick) => list.Select(r => pick(r) ? Fmt.RunSeconds(r) : 0).ToArray();
        string Tip(LiveChartsCore.Kernel.ChartPoint p) => Fmt.Duration((long)p.Coordinate.PrimaryValue);
        return new CartesianChart
        {
            Height = 190, Background = Brushes.Transparent, LegendPosition = LiveChartsCore.Measure.LegendPosition.Top, LegendTextPaint = ink,
            Series = new ISeries[]
            {
                new StackedColumnSeries<double> { Name = "Başarılı", Values = Of(r => r.Status == "success"), Fill = new SolidColorPaint(SKColor.Parse("#6366F1")), MaxBarWidth = 22, Rx = 4, Ry = 4, YToolTipLabelFormatter = Tip },
                new StackedColumnSeries<double> { Name = "Hata / uyarı / iptal", Values = Of(r => r.Status != "success"), Fill = new SolidColorPaint(SKColor.Parse("#D97706")), MaxBarWidth = 22, Rx = 4, Ry = 4, YToolTipLabelFormatter = Tip },
            },
            XAxes = new[] { new Axis { Labels = list.Select(r => Parse(r.Started)?.ToString("dd.MM HH:mm", Tr) ?? "").ToArray(), LabelsPaint = ink, TextSize = 10, LabelsRotation = 45 } },
            YAxes = new[] { new Axis { MinLimit = 0, MinStep = 60, Labeler = v => v <= 0 ? "0" : Fmt.Duration((long)v), LabelsPaint = ink, SeparatorsPaint = grid, TextSize = 12 } },
        };
    }

    private static (SolidColorPaint Ink, SolidColorPaint Grid) Paints() =>
        (new SolidColorPaint(ThemeService.IsDark ? SKColor.Parse("#CBD5E1") : SKColor.Parse("#475569")),
         new SolidColorPaint(ThemeService.IsDark ? SKColor.Parse("#334155") : SKColor.Parse("#E2E8F0")) { StrokeThickness = 1 });

    private static WUI.Card ChartCard(string title, FrameworkElement chart)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = title, FontSize = 13.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        panel.Children.Add(chart);
        return new WUI.Card { Padding = new Thickness(12, 10, 12, 8), VerticalContentAlignment = VerticalAlignment.Top, Content = panel };
    }

    private static FrameworkElement Tile(string label, string value, string note, Brush? color = null)
    {
        var panel = new StackPanel();
        panel.Children.Add(Muted(label, 12));
        var text = new TextBlock { Text = value, FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 2, 0, 2), TextTrimming = TextTrimming.CharacterEllipsis };
        if (color != null) text.Foreground = color;
        panel.Children.Add(text);
        var small = Muted(note, 11.5);
        small.TextWrapping = TextWrapping.NoWrap;
        small.TextTrimming = TextTrimming.CharacterEllipsis;
        small.ToolTip = note;
        panel.Children.Add(small);
        return new WUI.Card { Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(4, 0, 4, 0), VerticalAlignment = VerticalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Top, Content = panel };
    }

    public static string Ago(TimeSpan t) =>
        t.TotalMinutes < 1 ? "az önce" : t.TotalHours < 1 ? $"{(int)t.TotalMinutes} dk önce" : t.TotalDays < 1 ? $"{(int)t.TotalHours} saat önce" : $"{(int)t.TotalDays} gün önce";

    private static DateTime? Parse(string? s) => DateTime.TryParse(s, out var d) ? d : null;

    private static TextBlock Muted(string text, double size, VerticalAlignment align = VerticalAlignment.Top)
    {
        var t = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, VerticalAlignment = align };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        return t;
    }
}
