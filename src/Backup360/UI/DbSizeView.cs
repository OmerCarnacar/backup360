using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Backup360.Core;
using WUI = Wpf.Ui.Controls;

namespace Backup360.UI;

/// <summary>
/// Veritabanlarının veri ve günlük (log) dosyası boyutlarını silindirlerle, günlük büyümeyi çubukla ve yapılması
/// gerekenleri listeyle gösterir. Silindir yüksekliği boyutun kareköküyle orantılıdır: küçük veritabanları da
/// görünür kalır. Log silindiri saydamdır, içindeki dolu kısım logun doluluk oranıdır. Açılışta silindirler
/// tabandan yükselir. Karta tıklanınca o veritabanının ayrıntısı açılır.
/// </summary>
public static class DbSizeView
{
    private const double Radius = 9, MinHeight = 8;
    public static readonly Color DataColor = Color.FromRgb(59, 130, 246), LogColor = Color.FromRgb(245, 158, 11), FullColor = Color.FromRgb(239, 68, 68);
    public static readonly Color GrowthColor = Color.FromRgb(16, 185, 129), ShrinkColor = Color.FromRgb(148, 163, 184);
    public const double LogFullPercent = 90;
    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");

    public static Color PriorityColor(int priority) => priority switch { DbHealth.High => FullColor, DbHealth.Medium => LogColor, _ => ShrinkColor };

    // ---- genel görünüm

    public static FrameworkElement Build(IReadOnlyList<DbReport> reports, bool animate = true, Action<DbReport>? open = null, Action? createLogJob = null, Action? plan = null)
    {
        var root = new StackPanel();
        if (reports.Count == 0)
        {
            root.Children.Add(Muted("Bu işte gösterilecek veritabanı yok."));
            return root;
        }

        var list = reports.Select(r => r.Size).ToList();
        var growing = list.Where(d => d.DailyGrowth != null).ToList();
        var summary = $"{list.Count} veritabanı  ·  Veri {Fmt.Size(list.Sum(d => d.DataBytes))}  ·  Log {Fmt.Size(list.Sum(d => d.LogBytes))}";
        if (growing.Count > 0) summary += $"  ·  Günde yaklaşık {Signed(growing.Sum(d => d.DailyGrowth!.Value))}";
        var top = new Grid { Margin = new Thickness(2, 0, 0, 6) };
        top.ColumnDefinitions.Add(new ColumnDefinition());
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.Children.Add(new TextBlock { Text = summary, FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        if (plan != null)
        {
            // Tam + fark + log düzeni: veritabanlarına göre öneri ve hazır işler.
            var planButton = new WUI.Button { Content = "Yedekleme planı öner (tam + fark + log)", Padding = new Thickness(12, 5, 12, 5) };
            planButton.Click += (_, _) => plan();
            Grid.SetColumn(planButton, 1);
            top.Children.Add(planButton);
        }
        root.Children.Add(top);

        var findings = reports.SelectMany(r => r.Findings.Select(f => (Report: r, Finding: f))).OrderBy(x => x.Finding.Priority).ThenBy(x => x.Report.Size.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var todo = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 0, 0, 8) };
        if (findings.Count == 0) todo.Children.Add(Key(GrowthColor, "Sağlık denetimi: yapılması gereken bir şey bulunmadı"));
        else
        {
            todo.Children.Add(new TextBlock { Text = "Yapılması gerekenler:", FontSize = 13, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 10, 0) });
            foreach (var g in findings.GroupBy(x => x.Finding.Priority))
                todo.Children.Add(Key(PriorityColor(g.Key), $"{g.Count()} {DbHealth.PriorityName(g.Key).ToLower(Tr)}"));
        }
        root.Children.Add(todo);

        // Log dosyalarının büyümesinin çözümü: düzenli log yedeği. Tek tıkla hazır iş açılır.
        var needLog = reports.Where(r => r.Findings.Any(f => f.NeedsLogBackup)).Select(r => r.Size.Name).ToList();
        if (needLog.Count > 0 && createLogJob != null)
        {
            var bar = new Grid();
            bar.ColumnDefinitions.Add(new ColumnDefinition());
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var message = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
            message.Inlines.Add(new System.Windows.Documents.Run($"{needLog.Count} veritabanının log dosyası büyüyor, çünkü log yedeği alınmıyor: ") { FontWeight = FontWeights.SemiBold });
            message.Inlines.Add(new System.Windows.Documents.Run(string.Join(", ", needLog.Take(6)) + (needLog.Count > 6 ? " …" : "") + $". {DbHealth.LogBackupMinutes} dakikada bir alınan log yedeği logu boşaltır ve büyümeyi durdurur; Always On'da da geçerli tek çözümdür."));
            bar.Children.Add(message);
            var create = new WUI.Button { Content = "Log yedeği işi oluştur", Appearance = WUI.ControlAppearance.Primary, Margin = new Thickness(14, 0, 0, 0), Padding = new Thickness(12, 6, 12, 6) };
            create.Click += (_, _) => createLogJob();
            Grid.SetColumn(create, 1);
            bar.Children.Add(create);
            root.Children.Add(new Border
            {
                Padding = new Thickness(14, 10, 12, 10), Margin = new Thickness(0, 0, 0, 10), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
                Background = new SolidColorBrush(Color.FromArgb(34, FullColor.R, FullColor.G, FullColor.B)), BorderBrush = new SolidColorBrush(Color.FromArgb(90, FullColor.R, FullColor.G, FullColor.B)), Child = bar,
            });
        }

        var legend = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 0, 0, 4) };
        legend.Children.Add(Key(DataColor, "Veri dosyaları"));
        legend.Children.Add(Key(LogColor, "Log dosyası (dolu kısmı koyu)"));
        legend.Children.Add(Key(FullColor, $"Log %{LogFullPercent:0} ve üzeri dolu"));
        legend.Children.Add(Key(GrowthColor, "Günlük büyüme hızı"));
        root.Children.Add(legend);
        root.Children.Add(Muted("Ayrıntı için veritabanına tıklayın. Günlük büyüme, SQL Server'ın yedek geçmişindeki son 60 günün ilk ve son tam yedeği arasındaki farktan hesaplanır.", 12));

        var max = Math.Max(1, list.Max(d => Math.Max(d.DataBytes, d.LogBytes)));
        var maxGrowth = Math.Max(1, list.Max(d => Math.Abs(d.DailyGrowth ?? 0)));
        var cards = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        for (var i = 0; i < reports.Count; i++)
        {
            var report = reports[i];
            var d = report.Size;
            var delay = animate ? Math.Min(i, 20) * 60 : -1;

            var stack = new StackPanel();
            var title = new Grid();
            title.ColumnDefinitions.Add(new ColumnDefinition());
            title.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            title.Children.Add(new TextBlock { Text = d.Name, FontWeight = FontWeights.SemiBold, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = d.Name });
            if (report.Findings.Count > 0)
            {
                var worst = PriorityColor(report.Findings.Min(f => f.Priority));
                var badge = new Border
                {
                    CornerRadius = new CornerRadius(9), Padding = new Thickness(7, 0, 7, 1), Background = new SolidColorBrush(Color.FromArgb(48, worst.R, worst.G, worst.B)),
                    Child = new TextBlock { Text = $"{report.Findings.Count} iş", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(worst) },
                    ToolTip = string.Join(Environment.NewLine, report.Findings.Select(f => "• " + f.Title)),
                };
                Grid.SetColumn(badge, 1);
                title.Children.Add(badge);
            }
            stack.Children.Add(title);
            stack.Children.Add(Pair(d, max, 120, 58, delay));
            stack.Children.Add(Labels(d));
            stack.Children.Add(Growth(d.DailyGrowth, maxGrowth, delay, 168));

            var card = new Border { Width = 196, Padding = new Thickness(12, 10, 12, 12), Margin = new Thickness(0, 0, 10, 10), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Child = stack };
            card.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
            if (open != null)
            {
                card.Cursor = Cursors.Hand;
                card.ToolTip = "Ayrıntı: dosyalar, büyüme ve yapılması gerekenler";
                card.MouseLeftButtonUp += (_, _) => open(report);
            }
            if (delay >= 0) card.Loaded += (_, _) => card.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(350)) { BeginTime = TimeSpan.FromMilliseconds(delay) });
            cards.Children.Add(card);
        }
        root.Children.Add(cards);

        if (findings.Count > 0)
        {
            root.Children.Add(new TextBlock { Text = "Yapılması gerekenler", FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 10, 0, 8) });
            if (CommandArea(reports) is { } commands) root.Children.Add(commands);
            foreach (var (report, finding) in findings) root.Children.Add(FindingRow(finding, report.Size.Name, open == null ? null : () => open(report)));
        }
        return root;
    }

    // ---- tek veritabanı

    public static FrameworkElement Detail(DbReport report, bool animate = true, Action? back = null)
    {
        var d = report.Size;
        var root = new StackPanel();
        var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        if (back != null)
        {
            var button = new WUI.Button { Content = "Tüm veritabanları", Icon = new WUI.SymbolIcon(WUI.SymbolRegular.ArrowLeft24), Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 14, 0) };
            button.Click += (_, _) => back();
            head.Children.Add(button);
        }
        head.Children.Add(new TextBlock { Text = d.Name, FontSize = 20, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        if (report.Facts is { } facts) head.Children.Add(Muted($"   {facts.State} · kurtarma modu {facts.Recovery}", 13, VerticalAlignment.Center));
        root.Children.Add(head);

        var top = new Grid();
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(300) });
        top.ColumnDefinitions.Add(new ColumnDefinition());
        var visual = new StackPanel { Margin = new Thickness(0, 0, 24, 0) };
        visual.Children.Add(Pair(d, Math.Max(1, Math.Max(d.DataBytes, d.LogBytes)), 180, 92, animate ? 0 : -1));
        visual.Children.Add(Labels(d));
        visual.Children.Add(Growth(d.DailyGrowth, Math.Max(1, Math.Abs(d.DailyGrowth ?? 0)), animate ? 0 : -1, 240));
        top.Children.Add(visual);

        var now = DateTime.Now;
        string When(DateTime? t, string none) => t is not { } v || v.Year <= 1900 ? none : $"{v:dd.MM.yyyy HH:mm} ({Ago(v, now)})";
        var known = report.Facts is { BackupHistoryKnown: true };
        var rows = new List<(string, string, Brush?)>
        {
            ("Veri dosyaları", Fmt.Size(d.DataBytes), null),
            ("Log dosyası", Fmt.Size(d.LogBytes) + (d.LogUsedPercent is { } p ? $" · %{Percent(p)} dolu" : ""), d.LogUsedPercent >= LogFullPercent ? new SolidColorBrush(FullColor) : null),
            ("Günlük büyüme", d.DailyGrowth is { } g ? Signed(g) + $"  (ayda yaklaşık {Signed(g * 30)})" : "Yedek geçmişi yok", null),
            ("Büyüme alanı", report.DataDaysLeft is { } left ? $"Bu hızla yaklaşık {Math.Floor(left).ToString("N0", Tr)} gün sonra biter" : d.DailyGrowth is > 0 ? "Hesaplanamadı (disk bilgisi okunamadı)" : "Büyümüyor ya da büyüme bilinmiyor",
                report.DataDaysLeft < DbHealth.DaysLeftWarn ? new SolidColorBrush(FullColor) : null),
        };
        if (report.Facts is { } f)
        {
            rows.Add(("Son tam yedek", known ? When(f.LastFull, "Hiç alınmamış") : "Okunamadı", null));
            rows.Add(("Son log yedeği", !known ? "Okunamadı" : f.Recovery == "SIMPLE" ? "Gerekmez (SIMPLE mod)" : When(f.LastLog, "Hiç alınmamış"), null));
            rows.Add(("Son DBCC CHECKDB", f.LastCheckDb == null ? "Bu SQL Server sürümünde okunamıyor" : When(f.LastCheckDb, "Hiç çalıştırılmamış"), null));
        }
        var table = new Grid { VerticalAlignment = VerticalAlignment.Center };
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        table.ColumnDefinitions.Add(new ColumnDefinition());
        for (var i = 0; i < rows.Count; i++)
        {
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = Muted(rows[i].Item1);
            label.Margin = new Thickness(0, 0, 0, 7);
            var value = new TextBlock { Text = rows[i].Item2, FontSize = 13, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold };
            if (rows[i].Item3 != null) value.Foreground = rows[i].Item3;
            Grid.SetRow(label, i);
            Grid.SetRow(value, i);
            Grid.SetColumn(value, 1);
            table.Children.Add(label);
            table.Children.Add(value);
        }
        Grid.SetColumn(table, 1);
        top.Children.Add(table);
        root.Children.Add(top);

        root.Children.Add(new TextBlock { Text = "Dosyalar: boyut, üst sınır ve büyüme", FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 18, 0, 8) });
        if (report.Files.Count == 0) root.Children.Add(Muted("Dosya bilgisi okunamadı."));
        else root.Children.Add(FileTable(report.Files));

        root.Children.Add(new TextBlock { Text = "Yapılması gerekenler", FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 18, 0, 8) });
        if (report.Findings.Count == 0) root.Children.Add(Key(GrowthColor, "Bu veritabanında yapılması gereken bir şey bulunmadı."));
        foreach (var finding in report.Findings) root.Children.Add(FindingRow(finding, null, null));
        if (report.Facts is { BackupHistoryKnown: true })
            root.Children.Add(Muted("Yedek tarihleri bağlanılan SQL Server'ın kaydından okunur; Always On'da yedek başka bir replikada alınıyorsa burada görünmeyebilir.", 12));
        return root;
    }

    public static string GrowthStep(DbFile f) => f.GrowthOff ? "Kapalı" : f.GrowthPercent > 0 ? $"%{f.GrowthPercent}" : Fmt.Size(f.GrowthBytes);

    private static FrameworkElement FileTable(IReadOnlyList<DbFile> files)
    {
        var grid = new Grid();
        var widths = new[] { new GridLength(1.2, GridUnitType.Star), new GridLength(56), new GridLength(92), new GridLength(100), new GridLength(104), new GridLength(100), new GridLength(2.2, GridUnitType.Star) };
        foreach (var w in widths) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
        void Row(int row, bool header, params (string Text, Brush? Brush)[] cells)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (var i = 0; i < cells.Length; i++)
            {
                var t = header ? Muted(cells[i].Text, 12) : new TextBlock { Text = cells[i].Text, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = cells[i].Text };
                t.Margin = new Thickness(0, 0, 10, 6);
                if (!header && cells[i].Brush != null) { t.Foreground = cells[i].Brush; t.FontWeight = FontWeights.SemiBold; }
                Grid.SetRow(t, row);
                Grid.SetColumn(t, i);
                grid.Children.Add(t);
            }
        }
        Row(0, true, ("Dosya", null), ("Tür", null), ("Boyut", null), ("Üst sınır", null), ("Büyüme adımı", null), ("Diskte boş", null), ("Yol", null));
        var danger = new SolidColorBrush(FullColor);
        for (var i = 0; i < files.Count; i++)
        {
            var f = files[i];
            var nearMax = f.Max > 0 && f.Size >= f.Max * DbHealth.NearMaxPercent / 100;
            Row(i + 1, false, (f.Name, null), (f.IsLog ? "Log" : "Veri", null), (Fmt.Size(f.Size), null),
                (f.Max < 0 ? "Sınırsız" : Fmt.Size(f.Max), nearMax ? danger : null), (GrowthStep(f), f.GrowthOff ? danger : null),
                (f.VolumeFree is { } free ? Fmt.Size(free) : "—", null), (f.Path, null));
        }
        return grid;
    }

    private static string Copy(string text)
    {
        try { Clipboard.SetDataObject(text, true); return "Kopyalandı"; }
        catch (System.Runtime.InteropServices.ExternalException) { return "Kopyalanamadı"; }
    }

    /// <summary>Bütün bulguların komutları tek betikte: türü seçilir, kopyalanır, SSMS'te bir kez çalıştırılır.</summary>
    private static FrameworkElement? CommandArea(IReadOnlyList<DbReport> reports)
    {
        var groups = DbHealth.CommandGroups(reports);
        if (groups.Count == 0) return null;
        var stack = new StackPanel();
        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition());
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.Children.Add(new TextBlock { Text = "Komutların tümü", FontSize = 14, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        var copy = new WUI.Button { Appearance = WUI.ControlAppearance.Primary, Icon = new WUI.SymbolIcon(WUI.SymbolRegular.Copy24), Padding = new Thickness(12, 5, 12, 5) };
        Grid.SetColumn(copy, 1);
        head.Children.Add(copy);
        stack.Children.Add(head);
        stack.Children.Add(Muted("Kopyalayın, SQL Server Management Studio'da yeni sorguya yapıştırın ve F5'e basın." +
            (reports.Any(r => r.Facts?.InAg == true) ? " Always On'da birincil replikaya bağlanın." : ""), 12.5));

        var script = new TextBox
        {
            IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, MaxHeight = 190, Margin = new Thickness(0, 8, 0, 0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12,
        };
        // Ağır denetim, yanında başka komut varsa baştan seçili gelmez.
        var choices = groups.Select(g => (Group: g, Box: new CheckBox
        {
            Content = $"{g.Name} ({g.Commands.Count})", ToolTip = g.Note, IsChecked = !g.Heavy || groups.Count == 1, Margin = new Thickness(0, 0, 18, 0),
        })).ToList();
        void Refresh()
        {
            var chosen = choices.Where(c => c.Box.IsChecked == true).Select(c => c.Group).ToList();
            script.Text = DbHealth.Script(chosen);
            copy.Content = $"Seçilenleri kopyala ({chosen.Sum(g => g.Commands.Count)})";
            copy.IsEnabled = chosen.Count > 0;
        }
        var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        foreach (var (_, box) in choices)
        {
            box.Checked += (_, _) => Refresh();
            box.Unchecked += (_, _) => Refresh();
            row.Children.Add(box);
        }
        Refresh();
        copy.Click += (_, _) => copy.Content = Copy(script.Text);
        stack.Children.Add(row);
        stack.Children.Add(script);
        var card = new Border { Padding = new Thickness(14, 10, 12, 12), Margin = new Thickness(0, 0, 0, 10), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Child = stack };
        card.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        return card;
    }

    private static FrameworkElement FindingRow(DbFinding finding, string? database, Action? open)
    {
        var color = PriorityColor(finding.Priority);
        var stack = new StackPanel();
        var title = new StackPanel { Orientation = Orientation.Horizontal };
        title.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 0, 8, 1), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(Color.FromArgb(48, color.R, color.G, color.B)),
            Child = new TextBlock { Text = DbHealth.PriorityName(finding.Priority), FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(color) },
        });
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
        if (database != null) text.Inlines.Add(new System.Windows.Documents.Run(database + ": ") { FontWeight = FontWeights.SemiBold });
        text.Inlines.Add(new System.Windows.Documents.Run(finding.Title));
        title.Children.Add(text);
        stack.Children.Add(title);
        var fix = Muted(finding.Fix, 12.5);
        fix.Margin = new Thickness(0, 3, 0, 0);
        stack.Children.Add(fix);
        if (finding.Command is { } command)
        {
            var line = new Grid { Margin = new Thickness(0, 5, 0, 0) };
            line.ColumnDefinitions.Add(new ColumnDefinition());
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.Children.Add(new TextBlock { Text = command, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
            var copy = new WUI.Button { Content = "Komutu kopyala", Icon = new WUI.SymbolIcon(WUI.SymbolRegular.Copy24), Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(10, 0, 0, 0) };
            copy.Click += (_, e) => { e.Handled = true; copy.Content = Copy(command); };
            Grid.SetColumn(copy, 1);
            line.Children.Add(copy);
            stack.Children.Add(line);
        }
        var row = new Border { Padding = new Thickness(12, 9, 12, 10), Margin = new Thickness(0, 0, 0, 6), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Child = stack };
        row.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
        row.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        if (open != null)
        {
            row.Cursor = Cursors.Hand;
            row.MouseLeftButtonUp += (_, e) => { if (e.OriginalSource is not System.Windows.Controls.Primitives.ButtonBase) open(); };
        }
        return row;
    }

    // ---- ortak parçalar

    /// <summary>"+120,5 MB" ya da "−3,2 GB": işaretli günlük büyüme.</summary>
    public static string Signed(long bytes) => (bytes < 0 ? "−" : "+") + Fmt.Size(Math.Abs((double)bytes));

    /// <summary>99,8 "100" diye yuvarlanmaz: dolmamış log dolu görünmemeli.</summary>
    public static string Percent(double p) => (p >= 99.95 ? 100 : Math.Floor(p * 10) / 10).ToString("0.#", Tr);

    private static string Ago(DateTime when, DateTime now)
    {
        var span = now - when;
        return span.TotalDays >= 2 ? $"{span.TotalDays:0} gün önce" : span.TotalHours >= 1 ? $"{span.TotalHours:0} saat önce" : "az önce";
    }

    private static FrameworkElement Pair(DbSize d, long max, double maxHeight, double width, int delay)
    {
        double Height(long bytes) => bytes <= 0 ? 0 : Math.Max(MinHeight, Math.Sqrt(bytes / (double)max) * maxHeight);
        var full = d.LogUsedPercent >= LogFullPercent;
        var pair = new Grid { Height = maxHeight + 2 * Radius + 4, Margin = new Thickness(0, 8, 0, 4) };
        pair.ColumnDefinitions.Add(new ColumnDefinition());
        pair.ColumnDefinitions.Add(new ColumnDefinition());
        var data = Cylinder(Height(d.DataBytes), DataColor, null, delay, maxHeight, width);
        var log = Cylinder(Height(d.LogBytes), full ? FullColor : LogColor, d.LogUsedPercent is { } used ? Math.Clamp(used / 100, 0, 1) : 1, delay, maxHeight, width);
        Grid.SetColumn(log, 1);
        pair.Children.Add(data);
        pair.Children.Add(log);
        return pair;
    }

    private static FrameworkElement Labels(DbSize d)
    {
        var full = d.LogUsedPercent >= LogFullPercent;
        var labels = new Grid();
        labels.ColumnDefinitions.Add(new ColumnDefinition());
        labels.ColumnDefinitions.Add(new ColumnDefinition());
        var dataText = Value("Veri", Fmt.Size(d.DataBytes), null);
        var logText = Value("Log", Fmt.Size(d.LogBytes) + (d.LogUsedPercent is { } p ? " · %" + Percent(p) : ""), full ? new SolidColorBrush(FullColor) : null);
        Grid.SetColumn(logText, 1);
        labels.Children.Add(dataText);
        labels.Children.Add(logText);
        return labels;
    }

    /// <summary>
    /// Günlük büyüme hızı: en hızlı büyüyen veritabanına göre ölçekli çubuk ve işaretli miktar. Çubuk açılışta
    /// soldan dolar; büyüyen veritabanında ok hafifçe yukarı aşağı oynar. Küçülme gri gösterilir.
    /// </summary>
    private static FrameworkElement Growth(long? daily, long max, int delay, double trackWidth)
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
        var track = new Grid { Width = trackWidth, Height = 6, HorizontalAlignment = HorizontalAlignment.Center };
        var rail = new Border { CornerRadius = new CornerRadius(3), Background = new SolidColorBrush(color), Opacity = 0.2 };
        var width = g == 0 ? 0 : Math.Max(4, Math.Sqrt(Math.Abs(g) / (double)max) * trackWidth);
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

    /// <summary>
    /// Tabana oturan silindir. fill null ise dolu gövde; değilse saydam gövdenin içinde fill oranında dolu kısım.
    /// delay &gt;= 0 ise açılışta tabandan yükselir.
    /// </summary>
    private static FrameworkElement Cylinder(double height, Color color, double? fill, int delay, double maxHeight, double width)
    {
        var total = maxHeight + 2 * Radius;
        var canvas = new Canvas { Width = width, Height = total, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom };
        if (height <= 0) return canvas;
        if (fill is { } part)
        {
            Solid(canvas, total, height, width, color, 0.26);
            if (part > 0) Solid(canvas, total, Math.Max(2, height * part), width, color, 1);
        }
        else Solid(canvas, total, height, width, color, 1);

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

    private static void Solid(Canvas canvas, double total, double height, double width, Color color, double opacity)
    {
        var side = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        side.GradientStops.Add(new GradientStop(Shade(color, -0.28), 0));
        side.GradientStops.Add(new GradientStop(Shade(color, 0.30), 0.32));
        side.GradientStops.Add(new GradientStop(color, 0.62));
        side.GradientStops.Add(new GradientStop(Shade(color, -0.38), 1));
        var bottom = total - Radius;   // gövdenin alt kenarı
        Add(canvas, new Ellipse { Width = width, Height = 2 * Radius, Fill = side, Opacity = opacity }, bottom - Radius);
        Add(canvas, new Rectangle { Width = width, Height = height, Fill = side, Opacity = opacity }, bottom - height);
        Add(canvas, new Ellipse { Width = width, Height = 2 * Radius, Fill = new SolidColorBrush(Shade(color, 0.42)), Opacity = opacity, Stroke = new SolidColorBrush(Shade(color, -0.2)), StrokeThickness = 0.6 }, bottom - height - Radius);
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

    private static TextBlock Muted(string text, double size = 13, VerticalAlignment align = VerticalAlignment.Top)
    {
        var t = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, VerticalAlignment = align };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        return t;
    }
}
