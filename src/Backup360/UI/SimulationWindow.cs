using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Backup360.Core;
using WUI = Wpf.Ui.Controls;

namespace Backup360.UI;

/// <summary>Yedek almadan sıradaki çalışmayı işlem işlem gösterir: kontroller, silinecekler, yazılacaklar ve diskte kalan yer.</summary>
public sealed class SimulationWindow : WUI.FluentWindow
{
    private sealed record Line(string Step, string What, string Size, string Free, string Detail, Brush Color, string Mark);

    private readonly Job _job;
    private readonly CancellationTokenSource _stop = new();
    private readonly StackPanel _top = new() { Margin = new Thickness(24, 4, 24, 12) };
    private readonly DataGrid _rows = new()
    {
        AutoGenerateColumns = false, IsReadOnly = true, HeadersVisibility = DataGridHeadersVisibility.Column, GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
        BorderThickness = new Thickness(0), Margin = new Thickness(24, 0, 24, 0), CanUserSortColumns = false, CanUserResizeRows = false, Visibility = Visibility.Collapsed,
    };
    private readonly WUI.Button _again = new() { Content = "Yeniden hesapla", Icon = Ui.Symbol(WUI.SymbolRegular.ArrowClockwise24), Margin = new Thickness(0, 0, 8, 0) };
    private readonly WUI.Button _copy = new() { Content = "Kopyala", Icon = Ui.Symbol(WUI.SymbolRegular.Copy24), Margin = new Thickness(0, 0, 8, 0), IsEnabled = false };
    private SimResult? _result;

    public SimulationWindow(Job job, SimResult? ready = null)
    {
        _job = job;
        Title = "Simülasyon · " + job.Name;
        Width = 980;
        Height = 720;
        MinWidth = 720;
        MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ExtendsContentIntoTitleBar = true;
        WindowBackdropType = WUI.WindowBackdropType.Mica;
        Ui.FitToScreen(this);

        _rows.Columns.Add(Column("", nameof(Line.Mark), 44, colored: true));
        _rows.Columns.Add(Column("İşlem", nameof(Line.Step), 88));
        _rows.Columns.Add(Column("Ne", nameof(Line.What), 230));
        _rows.Columns.Add(Column("Boyut", nameof(Line.Size), 100, right: true));
        _rows.Columns.Add(Column("Sonra boş", nameof(Line.Free), 110, right: true));
        _rows.Columns.Add(Column("Açıklama", nameof(Line.Detail), 0));

        var close = new WUI.Button { Content = "Kapat", IsCancel = true };
        close.Click += (_, _) => Close();
        _again.Click += (_, _) => Ui.Guard(LoadAsync);
        _copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(_result!.ToText()); _copy.Content = "Kopyalandı"; }
            catch (System.Runtime.InteropServices.ExternalException) { _copy.Content = "Kopyalanamadı"; }
        };
        _copy.MouseLeave += (_, _) => _copy.Content = "Kopyala";
        var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(24, 12, 24, 18) };
        foreach (var b in new[] { _again, _copy, close }) bar.Children.Add(b);

        var root = new DockPanel();
        var title = new WUI.TitleBar { Title = "Simülasyon", ShowMinimize = false };
        DockPanel.SetDock(title, Dock.Top);
        DockPanel.SetDock(_top, Dock.Top);
        DockPanel.SetDock(bar, Dock.Bottom);
        root.Children.Add(title);
        root.Children.Add(_top);
        root.Children.Add(bar);
        root.Children.Add(_rows);
        Content = root;

        Closed += (_, _) => _stop.Cancel();
        if (ready != null) Show(ready);
        else Loaded += (_, _) => Ui.Guard(LoadAsync);
    }

    private static DataGridTextColumn Column(string header, string path, double width, bool right = false, bool colored = false)
    {
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
        style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(8, 6, 8, 6)));
        style.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
        if (right) style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
        if (colored)
        {
            style.Setters.Add(new Setter(TextBlock.ForegroundProperty, new Binding(nameof(Line.Color))));
            style.Setters.Add(new Setter(TextBlock.FontWeightProperty, FontWeights.Bold));
        }
        return new DataGridTextColumn { Header = new TextBlock { Text = header, Margin = new Thickness(6, 0, 0, 0) }, Binding = new Binding(path), ElementStyle = style, Width = width > 0 ? new DataGridLength(width) : new DataGridLength(1, DataGridLengthUnitType.Star) };
    }

    private async Task LoadAsync()
    {
        _again.IsEnabled = _copy.IsEnabled = false;
        _rows.Visibility = Visibility.Collapsed;
        _top.Children.Clear();
        var stage = new TextBlock { Text = "Hazırlanıyor", FontSize = 14, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        var wait = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        wait.Children.Add(new WUI.ProgressRing { IsIndeterminate = true, Width = 24, Height = 24 });
        wait.Children.Add(stage);
        _top.Children.Add(wait);
        try
        {
            var token = _stop.Token;
            var result = await Task.Run(() => Simulation.RunAsync(_job, DateTime.Now, token, text => Dispatcher.BeginInvoke(() => stage.Text = text + "...")), token);
            Show(result);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }   // pencere kapatıldı
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _top.Children.Clear();
            _top.Children.Add(new TextBlock { Text = "Simülasyon tamamlanamadı: " + RunLog.Describe(e), Foreground = Fmt.Danger, TextWrapping = TextWrapping.Wrap, FontSize = 14 });
        }
        finally { _again.IsEnabled = true; }
    }

    private static Brush Tone(string level) => level switch { "error" => Fmt.Danger, "warning" => Fmt.Warning, _ => Fmt.Success };

    private void Show(SimResult r)
    {
        _result = r;
        _top.Children.Clear();
        _top.Children.Add(new TextBlock { Text = r.Verdict, FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = Tone(r.Level), TextWrapping = TextWrapping.Wrap });
        var turkish = System.Globalization.CultureInfo.GetCultureInfo("tr-TR");
        _top.Children.Add(Small($"{r.Job} · {r.At.ToString("dd.MM.yyyy HH:mm", turkish)} çalışması · {r.Items} öğe, yaklaşık {Simulation.Size(r.Bytes)}" +
            (r.Seconds > 0 ? $" · önceki çalışmalar yaklaşık {Fmt.Duration((long)r.Seconds)} sürdü" : "")));
        foreach (var d in r.Disks)
        {
            var line = Small(Simulation.Describe(d));
            if (d.Lowest < DiskSpace.LowFree) { line.Foreground = d.Lowest < 0 ? Fmt.Danger : Fmt.Warning; line.FontWeight = FontWeights.SemiBold; }
            _top.Children.Add(line);
        }
        foreach (var u in r.Usage) _top.Children.Add(Small(Simulation.Describe(u)));
        _top.Children.Add(Small("Yedek alınmadı, hiçbir dosya silinmedi. Boyutlar son yedeklerden alınır; ~ ile yazılanlar tahmindir."));
        _rows.ItemsSource = r.Rows.Select(x => new Line(x.Step, x.What, x.Bytes is { } b ? (x.Estimated ? "~" : "") + Simulation.Size(b) : "", x.FreeAfter is { } f ? Simulation.Size(f) : "",
            x.Detail, x.Level == "ok" && x.Step == Simulation.RoomStep ? Fmt.Warning : Tone(x.Level), x.Level switch { "error" => "✕", "warning" => "!", _ => x.Step is "Sil" or Simulation.RoomStep ? "−" : "✓" })).ToList();
        _rows.Visibility = Visibility.Visible;
        _copy.IsEnabled = true;
    }

    private static TextBlock Small(string text)
    {
        var t = new TextBlock { Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        return t;
    }
}
