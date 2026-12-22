using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Backup360.Core;
using WUI = Wpf.Ui.Controls;

namespace Backup360.UI;

/// <summary>
/// Tarih bazlı işte kaynak klasörün içindekiler: işaretli olanlar yedeklenir, üstteki önce sıkıştırılıp gönderilir.
/// Kaynağa sonradan eklenen klasör işaretli sayılır ve sonra gelir.
/// </summary>
public sealed class ItemPickerWindow : WUI.FluentWindow
{
    private readonly ListBox _list = new() { Height = 380, SelectionMode = SelectionMode.Single };
    private readonly Func<bool, List<BackupRunner.ItemChoice>> _load;
    private readonly CheckBox _eachFile = new() { Content = "Klasörün kendi dosyalarını tek tek yedekle (her dosya ayrı yedek olur, sıralanabilir)", Margin = new Thickness(0, 0, 0, 10) };
    private readonly TextBlock _empty = new() { Text = "Kaynak klasörlerde öğe bulunamadı. Önce Kaynaklar sekmesinden klasör ekleyin.", Opacity = 0.75, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private List<string> _oldOff, _oldOrder;

    public List<string> ItemsOff { get; private set; } = new();
    public List<string> ItemOrder { get; private set; } = new();
    public bool EachFile => _eachFile.IsChecked == true;

    public ItemPickerWindow(IReadOnlyList<string> sources, IReadOnlyList<string> off, IReadOnlyList<string> order, bool eachFile = false)
        : this(each => BackupRunner.ItemChoices(sources, each), off, order, eachFile,
            "İşaretli olanlar yedeklenir. Üstteki önce sıkıştırılır ve gönderilir; sırayı sağdaki düğmelerle değiştirin. Kaynağa sonradan eklenen klasörler de yedeklenir.") { }

    /// <summary>Eşitleme işi için: kaynak klasörlerdeki dosyalar. Seçim ve sıra tarihsiz adla tutulur.</summary>
    public static ItemPickerWindow ForSync(IReadOnlyList<string> sources, IReadOnlyList<string> off, IReadOnlyList<string> order) =>
        new(_ => Cloud.SyncChoices(sources), off, order, null,
            "İşaretli dosyalar gönderilir; üstteki önce gider. Sırayı sağdaki düğmelerle değiştirin. Adındaki tarih her gün değişen yedek dosyaları tarihsiz adıyla tutulur: ertesi günün dosyası da aynı sırada gider. Klasöre sonradan eklenen dosyalar da gönderilir.");

    private ItemPickerWindow(Func<bool, List<BackupRunner.ItemChoice>> load, IReadOnlyList<string> off, IReadOnlyList<string> order, bool? eachFile, string help)
    {
        (_load, _oldOff, _oldOrder) = (load, off.ToList(), order.ToList());
        _eachFile.IsChecked = eachFile == true;
        if (eachFile == null) _eachFile.Visibility = Visibility.Collapsed;
        Title = "Klasör içindekiler ve sıra";
        Width = 620;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ExtendsContentIntoTitleBar = true;
        WindowBackdropType = WUI.WindowBackdropType.Mica;

        var root = new StackPanel();
        root.Children.Add(new WUI.TitleBar { Title = Title, ShowMaximize = false, ShowMinimize = false });
        var body = new StackPanel { Margin = new Thickness(24, 8, 24, 20) };
        body.Children.Add(new TextBlock
        {
            Text = help,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10),
        });
        body.Children.Add(_eachFile);
        body.Children.Add(_empty);
        Fill(off, order);
        // Seçenek değişince liste yeniden kurulur; o ana kadarki işaretler ve sıra korunur.
        _eachFile.Click += (_, _) => { Collect(); Fill(ItemsOff, ItemOrder); };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(_list);
        var side = new StackPanel { Margin = new Thickness(10, 0, 0, 0) };
        WUI.Button Side(string text, WUI.SymbolRegular icon, Action<int> move)
        {
            var b = new WUI.Button { Content = text, Icon = new WUI.SymbolIcon(icon), HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 0, 8) };
            b.Click += (_, _) => { if (_list.SelectedIndex >= 0) move(_list.SelectedIndex); };
            side.Children.Add(b);
            return b;
        }
        Side("En üste", WUI.SymbolRegular.ArrowUpload24, i => Move(i, 0));
        Side("Yukarı", WUI.SymbolRegular.ArrowUp24, i => Move(i, i - 1));
        Side("Aşağı", WUI.SymbolRegular.ArrowDown24, i => Move(i, i + 1));
        Side("En alta", WUI.SymbolRegular.ArrowDownload24, i => Move(i, _list.Items.Count - 1));
        var all = new WUI.Button { Content = "Tümünü seç", HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 12, 0, 8) };
        all.Click += (_, _) => SetAll(true);
        var none = new WUI.Button { Content = "Hiçbirini", HorizontalAlignment = HorizontalAlignment.Stretch };
        none.Click += (_, _) => SetAll(false);
        side.Children.Add(all);
        side.Children.Add(none);
        Grid.SetColumn(side, 1);
        grid.Children.Add(side);
        body.Children.Add(grid);

        var ok = new WUI.Button { Content = "Tamam", Appearance = WUI.ControlAppearance.Primary, IsDefault = true, MinWidth = 100, Margin = new Thickness(0, 18, 8, 0) };
        ok.Click += (_, _) => { Collect(); DialogResult = true; };
        var cancel = new WUI.Button { Content = "Vazgeç", IsCancel = true, MinWidth = 100, Margin = new Thickness(0, 18, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        body.Children.Add(buttons);
        root.Children.Add(body);
        Content = root;
    }

    private void Fill(IReadOnlyList<string> off, IReadOnlyList<string> order)
    {
        var hidden = off.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var known = order.Concat(off).ToList();
        var choices = BackupRunner.InOrder(_load(EachFile), c => Cloud.KnownKey(c.Name, known), order);
        _list.Items.Clear();
        foreach (var c in choices)
        {
            var row = new DockPanel { Tag = c.Name };
            var when = new TextBlock { Text = c.Changed.ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture), Opacity = 0.7, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(when, Dock.Right);
            row.Children.Add(when);
            // Metin düz yazı olarak verilir: dize olarak verilince WPF ilk alt çizgiyi kısayol işareti sayıp siliyordu.
            row.Children.Add(new CheckBox { Content = new TextBlock { Text = c.Label }, IsChecked = !hidden.Contains(Cloud.KnownKey(c.Name, known)) });
            _list.Items.Add(row);
        }
        _empty.Visibility = choices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Move(int from, int to)
    {
        if (to < 0 || to >= _list.Items.Count || to == from) return;
        var item = _list.Items[from];
        _list.Items.RemoveAt(from);
        _list.Items.Insert(to, item);
        _list.SelectedIndex = to;
        _list.ScrollIntoView(item);
    }

    private void SetAll(bool on)
    {
        foreach (var row in _list.Items.OfType<DockPanel>()) row.Children.OfType<CheckBox>().First().IsChecked = on;
    }

    /// <summary>Şu an görünmeyen (kaynağı erişilemeyen) öğelerin eski seçimi ve sırası korunur.</summary>
    private void Collect()
    {
        var rows = _list.Items.OfType<DockPanel>().Select(r => ((string)r.Tag, r.Children.OfType<CheckBox>().First().IsChecked == true)).ToList();
        var shown = rows.Select(r => r.Item1).ToHashSet(StringComparer.OrdinalIgnoreCase);
        ItemsOff = rows.Where(r => !r.Item2).Select(r => r.Item1).Concat(_oldOff.Where(n => !shown.Contains(n))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        ItemOrder = rows.Select(r => r.Item1).Concat(_oldOrder.Where(n => !shown.Contains(n))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        (_oldOff, _oldOrder) = (ItemsOff, ItemOrder);
    }
}
