using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Backup360.Core;
using WUI = Wpf.Ui.Controls;

namespace Backup360.UI;

/// <summary>
/// İşin ayrıntısı: seçilen çalışmanın öğe öğe, adım adım akışı (her adımın saati ve ne kadar sürdüğü), çalışma
/// günlüğünün tamamı, hedefteki yedekler ve işin ayarları. Çalışan iş birkaç saniyede bir yenilenir.
/// </summary>
public sealed class JobDetailWindow : WUI.FluentWindow
{
    private sealed record BackupRow(string Date, string Target, string File, string Size, string Check);
    private sealed record RunChoice(RunRecord Run, string Text) { public override string ToString() => Text; }

    private static readonly CultureInfo Turkish = new("tr-TR");
    private readonly Job _job;
    private readonly ComboBox _runs = new() { Width = 300, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _status = Value(), _started = Value(), _duration = Value(), _size = Value();
    private readonly StackPanel _steps = new();
    private readonly TextBlock _stepsEmpty = new() { Text = "Bu çalışmanın günlüğü bulunamadı.", Opacity = 0.7, Margin = new Thickness(0, 20, 0, 0), Visibility = Visibility.Collapsed };
    private readonly TextBox _log = new()
    {
        IsReadOnly = true, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, TextWrapping = TextWrapping.NoWrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, AcceptsReturn = true,
    };
    private readonly DataGrid _backups = new() { AutoGenerateColumns = false, IsReadOnly = true, HeadersVisibility = DataGridHeadersVisibility.Column, GridLinesVisibility = DataGridGridLinesVisibility.All, BorderThickness = new Thickness(1), CanUserAddRows = false };
    private readonly HashSet<string> _open = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Windows.Threading.DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private string _shownLog = "";
    // Adım listesi her yenilemede baştan çizilmez: öğenin görünümü yalnızca içeriği değişince yenilenir,
    // süren öğede yalnızca süre yazıları güncellenir. Böylece liste titremez, kaydırma ve açık öğeler yerinde kalır.
    private readonly Dictionary<string, (string Key, FrameworkElement View, Action? Tick)> _views = new(StringComparer.OrdinalIgnoreCase);
    private long _shownRun = -1;
    private readonly WUI.Button _run = new() { Margin = new Thickness(0, 0, 8, 0), MinWidth = 140 };
    private DateTime _runAsked = DateTime.MinValue;   // başlatılan süreç görünene kadar düğme bekler
    private bool _runActive;

    public JobDetailWindow(Job job, string? tab = null)
    {
        _job = job;
        Title = job.Name;
        Width = 1040;
        Height = 760;
        MinWidth = 760;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ExtendsContentIntoTitleBar = true;
        WindowBackdropType = WUI.WindowBackdropType.Mica;
        Ui.FitToScreen(this);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        root.Children.Add(new WUI.TitleBar { Title = "İş ayrıntısı", ShowMinimize = false });

        var head = new Grid { Margin = new Thickness(24, 4, 24, 10) };
        head.ColumnDefinitions.Add(new ColumnDefinition());
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titles = new StackPanel();
        titles.Children.Add(new TextBlock { Text = job.Name, FontSize = 22, FontWeight = FontWeights.SemiBold });
        var sub = new TextBlock { Text = Kind(job) + "  ·  " + job.Schedule.Describe(), FontSize = 13, Margin = new Thickness(0, 2, 0, 0) };
        sub.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        titles.Children.Add(sub);
        var commands = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        _run.Click += (_, _) => Ui.Guard(RunOrStopAsync);
        var edit = new WUI.Button { Content = "Düzenle", Icon = Ui.Symbol(WUI.SymbolRegular.Edit24), Margin = new Thickness(0, 0, 8, 0) };
        var link = new WUI.Button { Content = "Başka işe bağla", Icon = Ui.Symbol(WUI.SymbolRegular.Flow20), ToolTip = "Bu iş bitince başka bir iş ya da SQL bakımı başlasın", Margin = new Thickness(0, 0, 8, 0) };
        var simulate = new WUI.Button { Content = "Simülasyon", Icon = Ui.Symbol(WUI.SymbolRegular.Beaker24), ToolTip = "Yedek almadan dener: kontroller, silinecek eski yedekler, yazılacaklar ve diskte kalan yer" };
        simulate.Click += (_, _) => new SimulationWindow(job) { Owner = this }.Show();
        link.Click += (_, _) => Ui.Guard(() => PlansPage.LinkAsync(job, this));
        foreach (var b in new[] { _run, edit, link, simulate }) commands.Children.Add(b);
        titles.Children.Add(commands);
        ShowRunButton();
        head.Children.Add(titles);
        var pick = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        pick.Children.Add(new TextBlock { Text = "Çalışma", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), Opacity = 0.75 });
        pick.Children.Add(_runs);
        Grid.SetColumn(pick, 1);
        head.Children.Add(pick);
        Grid.SetRow(head, 1);
        root.Children.Add(head);

        var facts = new UniformGrid4(Fact("Durum", _status), Fact("Başlangıç", _started), Fact("Süre", _duration), Fact("Gönderilen", _size)) { Margin = new Thickness(24, 0, 18, 12) };
        Grid.SetRow(facts, 2);
        root.Children.Add(facts);

        // Yerel hedef diskin doluluk tahmini; bulut hedeflerinde satır görünmez.
        var forecast = new StackPanel { Margin = new Thickness(26, 0, 24, 10) };
        foreach (var f in DiskSpace.Forecast(job))
        {
            var line = new TextBlock { Text = DiskSpace.Describe(f), FontSize = 13, TextWrapping = TextWrapping.Wrap };
            if (f.DaysLeft < DiskSpace.WarnDays || f.Tight) { line.Foreground = Fmt.Danger; line.FontWeight = FontWeights.SemiBold; }
            else line.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            forecast.Children.Add(line);
        }
        // Yerel hedefte gerçekte ne durduğu: eski yedekler silindi mi, diskte başka ne yer kaplıyor. Dosya adları
        // arka planda okunur; pencere açılışını bekletmez.
        var dispatcher = Dispatcher;
        _ = Task.Run(() => RetentionView.Read(job)).ContinueWith(t =>
        {
            if (t.IsFaulted) return;
            dispatcher.BeginInvoke(() => ShowRetention(t.Result));
        }, TaskScheduler.Default);
        void ShowRetention(List<RetentionReport> reports)
        {
            foreach (var report in reports)
                foreach (var (text, danger) in RetentionView.Describe(job, report))
                {
                    var line = new TextBlock { Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
                    if (danger) { line.Foreground = Fmt.Danger; line.FontWeight = FontWeights.SemiBold; }
                    else line.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
                    forecast.Children.Add(line);
                }
        }
        Grid.SetRow(forecast, 3);
        root.Children.Add(forecast);

        var tabs = new TabControl { Margin = new Thickness(24, 0, 24, 18) };
        // Pano: son durum, özet ve grafikler. Çalışma sürerken pencere "Adım adım" ile açılır.
        var boardHost = new ScrollViewer { Padding = new Thickness(0, 8, 8, 0), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var boardKey = "";
        void DrawBoard()
        {
            var runs = Db.RunsOf("job", job.Id, 200);
            var key = runs.Count == 0 ? "-" : $"{runs[0].Id}:{runs[0].Status}:{runs.Count}";
            if (key == boardKey) return;
            boardKey = key;
            boardHost.Content = JobBoardView.Build(job, runs, DateTime.Now);
        }
        var boardTab = new TabItem { Header = "Pano", Content = boardHost };
        tabs.Items.Add(boardTab);
        var stepsTab = new TabItem { Header = "Adım adım", Content = new ScrollViewer { Content = new StackPanel { Children = { _stepsEmpty, _steps } }, Padding = new Thickness(0, 8, 8, 0) } };
        tabs.Items.Add(stepsTab);
        var copyLog = new WUI.Button { Content = "Günlüğü kopyala", Icon = new WUI.SymbolIcon(WUI.SymbolRegular.Copy24), Margin = new Thickness(0, 8, 0, 8), HorizontalAlignment = HorizontalAlignment.Right };
        copyLog.Click += (_, _) => copyLog.Content = _shownLog.Length == 0 ? "Günlük boş" : Copy(_shownLog) ? "Kopyalandı" : "Kopyalanamadı";
        copyLog.MouseLeave += (_, _) => copyLog.Content = "Günlüğü kopyala";
        var logTab = new DockPanel();
        DockPanel.SetDock(copyLog, Dock.Top);
        logTab.Children.Add(copyLog);
        logTab.Children.Add(_log);
        tabs.Items.Add(new TabItem { Header = "Günlük", Content = logTab });
        tabs.Items.Add(new TabItem { Header = "Yedekler", Content = BuildBackups() });
        var settings = new ScrollViewer { Content = BuildSettings(job), Padding = new Thickness(0, 8, 8, 0) };
        tabs.Items.Add(new TabItem { Header = "Ayarlar", Content = settings });
        edit.Click += (_, _) => Ui.Guard(async () =>
        {
            if (!await JobsPageBase.EditJobAsync(job, this)) return;
            (Title, ((TextBlock)titles.Children[0]).Text, sub.Text) = (job.Name, job.Name, Kind(job) + "  ·  " + job.Schedule.Describe());
            settings.Content = BuildSettings(job);
        });
        if (job.Mode == "database" && job.DbEngine == "mssql")
        {
            // Boyutlar sekme ilk açıldığında sunucudan okunur; pencere açılışını bekletmez.
            var sizes = new ScrollViewer { Padding = new Thickness(0, 2, 8, 0), Content = new TextBlock { Text = "Veritabanı boyutları okunuyor…", Opacity = 0.75 } };
            IReadOnlyList<DbReport> reports = Array.Empty<DbReport>();
            var hasLogJob = false;
            Action<bool>? redraw = null;   // ekrandaki görünümü yeni bilgiyle yeniden çizer
            async void CreateLogJob()
            {
                if (DbHealth.LogJobFor(job, reports) is not { } logJob) return;
                var editor = new JobEditorWindow(logJob, await Cloud.ListTargetsAsync(), JobsPageBase.SectionOf(logJob)) { Owner = this };
                if (editor.ShowDialog() != true) return;   // kullanıcı ayarları görür, Kaydet derse iş kurulur
                Db.Save(logJob);
                await TaskPlanner.ApplyAsync(logJob);
                hasLogJob = true;
                Overview();
                await Ui.Info($"\"{logJob.Name}\" işi kuruldu; {logJob.Schedule.Describe()} çalışacak. İlk log yedeği büyük olabilir; sonrakiler küçülür. Log dosyaları boşaldıktan sonra şişmiş olanları veritabanı ayrıntısındaki komutla bir kez küçültebilirsiniz.", "Log yedeği işi");
            }
            // Yedekleme planı: tam işin düzenlenmiş hali ile yeni fark ve log işleri. Her biri düzenleme
            // penceresinde açılır; kullanıcı Kaydet demeden hiçbir iş değişmez ya da kurulmaz.
            void ShowPlan()
            {
                var plan = BackupPlanner.Build(Db.Jobs().FirstOrDefault(x => x.Id == job.Id) ?? job, reports);
                async Task<bool> Apply(string kind)
                {
                    var target = kind switch { "full" => plan.Full, "diff" => plan.Diff, _ => plan.Log };
                    if (target == null) return false;
                    var editor = new JobEditorWindow(target, await Cloud.ListTargetsAsync(), JobsPageBase.SectionOf(target)) { Owner = this };
                    if (editor.ShowDialog() != true) return false;
                    Db.Save(target);
                    await TaskPlanner.ApplyAsync(target);
                    if (kind == "log") hasLogJob = true;
                    return true;
                }
                sizes.Content = BackupPlanView.Build(plan, Overview, Apply);
                redraw = _ => { };   // plan ekranında kurulan işlerin durumu görünür; yenileme onu silmez
                sizes.ScrollToTop();
            }
            void Overview() => ShowOverview(true);
            void ShowOverview(bool animate)
            {
                sizes.Content = DbSizeView.Build(reports, animate, Open, hasLogJob ? null : CreateLogJob, ShowPlan);
                if (animate) sizes.ScrollToTop();
                redraw = ShowOverview;
            }
            // Karta tıklanınca o veritabanının ayrıntısı açılır; geri dönünce genel görünüm yeniden çizilir.
            void Open(DbReport report) => ShowDetail(report.Size.Name, true);
            void ShowDetail(string name, bool animate)
            {
                if (reports.FirstOrDefault(r => r.Size.Name == name) is not { } report) { Overview(); return; }
                sizes.Content = DbSizeView.Detail(report, animate, Overview);
                if (animate) sizes.ScrollToTop();
                redraw = a => ShowDetail(name, a);
            }
            async Task<string?> Load()
            {
                try { reports = await MsSql.ReportAsync(Db.Jobs().FirstOrDefault(x => x.Id == job.Id) ?? job, CancellationToken.None); }
                catch (Exception ex) when (ex is Microsoft.Data.SqlClient.SqlException or InvalidOperationException or System.IO.IOException)
                {
                    if (reports.Count == 0) sizes.Content = new TextBlock { Text = "Veritabanı boyutları okunamadı: " + ex.Message, TextWrapping = TextWrapping.Wrap, Foreground = Fmt.Danger };
                    return ex.Message;
                }
                // Aynı sunucuda zamanlanmış bir log yedeği işi varsa yenisi önerilmez.
                hasLogJob = Db.Jobs().Any(x => x.Mode == "database" && x.DbEngine == "mssql" && x.DbType == "log" && x.Schedule.Type != "none"
                    && string.Equals(x.DbServer.Trim(), job.DbServer.Trim(), StringComparison.OrdinalIgnoreCase));
                if (redraw == null) { Overview(); return null; }
                // Yenilemede açık görünüm ve kaydırma konumu korunur, canlandırma tekrarlanmaz.
                var offset = sizes.VerticalOffset;
                redraw(false);
                sizes.UpdateLayout();
                sizes.ScrollToVerticalOffset(offset);
                return null;
            }
            var bar = new RefreshBar(Load);
            DockPanel.SetDock(bar, Dock.Top);
            var sizeTab = new TabItem { Header = "Veritabanları", Content = new DockPanel { Children = { bar, sizes } } };
            tabs.SelectionChanged += async (_, e) =>
            {
                if (reports.Count > 0 || !ReferenceEquals(e.OriginalSource, tabs) || !ReferenceEquals(tabs.SelectedItem, sizeTab)) return;
                await bar.RunAsync();   // okunamadıysa sekmeye yeniden gelince tekrar denenir
            };
            tabs.Items.Add(sizeTab);
        }
        // Panodan gelindiğinde istenen sekme doğrudan açılır.
        Loaded += (_, _) =>
        {
            DrawBoard();
            var wanted = tab ?? (Db.LastRun("job", job.Id)?.Status == "running" ? "Adım adım" : null);
            if (wanted != null) tabs.SelectedItem = tabs.Items.OfType<TabItem>().FirstOrDefault(t => (string)t.Header == wanted) ?? tabs.SelectedItem;
        };
        _timer.Tick += (_, _) => DrawBoard();
        Grid.SetRow(tabs, 4);
        root.Children.Add(tabs);
        Content = root;

        _runs.SelectionChanged += (_, _) =>
        {
            if (_runs.SelectedItem is not RunChoice choice) return;
            if (choice.Run.Id != _shownRun) { _open.Clear(); _shownLog = ""; }
            ShowRun();
        };
        _timer.Tick += (_, _) => { ShowRunButton(); Refresh(); };
        Loaded += (_, _) => { LoadRuns(); _timer.Start(); };
        Closed += (_, _) => _timer.Stop();
    }

    /// <summary>İş çalışmıyorsa "Şimdi çalıştır", çalışıyorsa "Durdur".</summary>
    private void ShowRunButton()
    {
        _runActive = LiveFiles.ReadAll().Any(s => s.Kind == "job" && s.RefId == _job.Id);
        var waiting = !_runActive && DateTime.Now - _runAsked < TimeSpan.FromSeconds(12);
        if (_runActive) _runAsked = DateTime.MinValue;
        _run.IsEnabled = !waiting;
        _run.Content = _runActive ? "Durdur" : waiting ? "Başlatılıyor…" : "Şimdi çalıştır";
        _run.Icon = Ui.Symbol(_runActive ? WUI.SymbolRegular.Stop24 : WUI.SymbolRegular.Play24);
        _run.Appearance = _runActive ? WUI.ControlAppearance.Danger : WUI.ControlAppearance.Primary;
    }

    private async Task RunOrStopAsync()
    {
        if (_runActive)
        {
            if (await Ui.Confirm($"\"{_job.Name}\" çalışıyor. Durdurulsun mu?")) Launcher.Cancel("job", _job.Id);
            return;
        }
        if (!await Ui.ConfirmWorkHours(_job)) return;
        if (await Ui.AskRun(_job) is not var (full, replace)) return;
        Launcher.Start("job", _job.Id, full, replace);
        _runAsked = DateTime.Now;
        ShowRunButton();
    }

    private static TextBlock Value() => new() { FontSize = 15, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };

    private static FrameworkElement Fact(string label, TextBlock value)
    {
        var card = new WUI.Card { Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 0, 6, 0) };
        var stack = new StackPanel();
        var caption = new TextBlock { Text = label, FontSize = 12 };
        caption.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        stack.Children.Add(caption);
        stack.Children.Add(value);
        card.Content = stack;
        return card;
    }

    /// <summary>Dört eşit sütun.</summary>
    private sealed class UniformGrid4 : System.Windows.Controls.Primitives.UniformGrid
    {
        public UniformGrid4(params UIElement[] children)
        {
            Columns = children.Length;
            foreach (var c in children) Children.Add(c);
        }
    }

    private static string Kind(Job j) => j.Mode switch
    {
        "database" => j.DbEngine switch { "mssql" => "SQL Server", "mysql" => "MySQL", "postgres" => "PostgreSQL", "firebird" => "Firebird", _ => "SQLite" } + " yedeği",
        "sync" => j.SyncKind == "sql" ? "SQL eşitleme" : "Klasör eşitleme",
        "mirror" => "Klasör yedeği (sıkıştırmasız)",
        "dated" => "Tarih bazlı yedek",
        _ => "Sıkıştırılmış yedek",
    };

    private void LoadRuns()
    {
        var runs = Db.RunsOf("job", _job.Id);
        var keep = (_runs.SelectedItem as RunChoice)?.Run.Id;
        _runs.ItemsSource = runs.Select(r =>
        {
            var (status, _) = Fmt.Status(r.Status);
            return new RunChoice(r, $"{Stamp(r.Started)}  ·  {status}");
        }).ToList();
        var items = (List<RunChoice>)_runs.ItemsSource;
        _runs.SelectedItem = items.FirstOrDefault(c => c.Run.Id == keep) ?? items.FirstOrDefault();
        if (items.Count == 0) { _stepsEmpty.Text = "Bu iş henüz hiç çalışmadı."; _stepsEmpty.Visibility = Visibility.Visible; }
    }

    private static string Stamp(string time) =>
        DateTime.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d.ToString("dd.MM.yyyy ddd HH:mm", Turkish) : time;

    private void Refresh()
    {
        // Seçili çalışma sürüyorsa ya da yeni bir çalışma başladıysa görünüm güncellenir.
        var latest = Db.LastRun("job", _job.Id);
        var selected = (_runs.SelectedItem as RunChoice)?.Run;
        if (latest == null) return;
        var newest = ((List<RunChoice>?)_runs.ItemsSource)?.FirstOrDefault()?.Run;
        // Liste yalnızca yeni bir çalışma başlayınca ya da seçili çalışma bitince yeniden kurulur;
        // süren çalışmada yalnızca değişen yazılar güncellenir (pencere titremez).
        if (selected != null && newest != null && latest.Id == newest.Id && selected.Id == latest.Id && latest.Status == selected.Status)
        {
            if (selected.Status == "running") ShowRun(latest);
            return;
        }
        if (selected == null || latest.Id != newest?.Id || selected.Status == "running")
        {
            var wasNewest = selected == null || selected.Id == newest?.Id;
            LoadRuns();
            if (wasNewest && _runs.Items.Count > 0) _runs.SelectedIndex = 0;
            ShowRun();
        }
    }

    private void ShowRun(RunRecord? fresh = null)
    {
        if (_runs.SelectedItem is not RunChoice { Run: var selected }) return;
        var run = fresh != null && fresh.Id == selected.Id ? fresh : selected;
        var running = run.Status == "running";
        var (status, brush) = Fmt.Status(run.Status);
        _status.Text = status;
        _status.Foreground = brush;
        _started.Text = Stamp(run.Started);
        var end = run.Ended != null && DateTime.TryParse(run.Ended, CultureInfo.InvariantCulture, DateTimeStyles.None, out var e) ? e : DateTime.Now;
        _duration.Text = DateTime.TryParse(run.Started, CultureInfo.InvariantCulture, DateTimeStyles.None, out var s) ? Fmt.Duration((long)(end - s).TotalSeconds) + (running ? " (sürüyor)" : "") : "—";
        _size.Text = run.Bytes > 0 ? Fmt.Size(run.Bytes) : "—";

        var items = RunSteps.ReadRun(run.Id, running);
        _stepsEmpty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (items.Count == 0) _stepsEmpty.Text = "Bu çalışmanın günlüğü bulunamadı.";
        if (_shownRun != run.Id)
        {
            _steps.Children.Clear();
            _views.Clear();
            _shownRun = run.Id;
        }
        var usage = BackupUsage.Read(_job);
        var ordered = items.OrderBy(i => i.Name == RunSteps.General ? 0 : 1).ThenBy(i => i.Start).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            var item = ordered[i];
            var space = SpaceText(item.Name, run.Bytes, usage, s, end);
            var key = ViewKey(item, running) + "|" + space;
            FrameworkElement view;
            if (_views.TryGetValue(item.Name, out var known) && known.Key == key)
            {
                known.Tick?.Invoke();
                view = known.View;
            }
            else
            {
                if (known.View != null) _steps.Children.Remove(known.View);
                view = ItemView(item, running, space, out var tick);
                _views[item.Name] = (key, view, tick);
            }
            if (i < _steps.Children.Count && ReferenceEquals(_steps.Children[i], view)) continue;
            _steps.Children.Remove(view);
            _steps.Children.Insert(Math.Min(i, _steps.Children.Count), view);
        }
        while (_steps.Children.Count > ordered.Count) _steps.Children.RemoveAt(_steps.Children.Count - 1);
        foreach (var gone in _views.Keys.Where(k => ordered.All(o => !string.Equals(o.Name, k, StringComparison.OrdinalIgnoreCase))).ToList()) _views.Remove(gone);

        var text = RunSteps.ReadText(run.Id);
        if (text != _shownLog)
        {
            var atEnd = _log.VerticalOffset + _log.ViewportHeight >= _log.ExtentHeight - 4 || _shownLog.Length == 0;
            // Süren işte yalnızca yeni satırlar eklenir: önceden yazı baştan konuyor, kopyalamak için seçilen satırlar üç saniyede bir siliniyordu.
            if (_shownLog.Length > 0 && text.StartsWith(_shownLog, StringComparison.Ordinal)) _log.AppendText(text[_shownLog.Length..]);
            else _log.Text = text.Length > 0 ? text : "Bu çalışmanın günlüğü bulunamadı.";
            _shownLog = text;
            if (atEnd && _log.SelectionLength == 0) _log.ScrollToEnd();
        }
    }

    /// <summary>Öğenin görünümünü belirleyen içerik: durum ve adımlar. Aynı kaldıkça görünüm yeniden kurulmaz.</summary>
    public static string ViewKey(RunItem item, bool running) =>
        $"{item.Status}|{running}|{item.Start:O}|{item.Steps.Count}|{string.Join("\n", item.Steps.Select(x => x.Time.Ticks + (x.Error ? "!" : ":") + x.Text))}";

    /// <summary>
    /// Öğenin adının yanındaki alan bilgisi: bu çalışmadaki yedeğinin boyutu, hedefteki bütün yedeklerinin toplamı ve günlük
    /// büyümesi. "İş" satırında işin tamamı. Bilinmeyen parça yazılmaz (ör. o çalışmanın yedeği artık silinmişse boyutu).
    /// </summary>
    public static string SpaceText(string item, long runBytes, IReadOnlyDictionary<string, ItemUsage> usage, DateTime start, DateTime end)
    {
        var general = item == RunSteps.General;
        var mine = general ? usage.Values.ToList() : usage.TryGetValue(item, out var one) ? new List<ItemUsage> { one } : new();
        if (mine.Count == 0) return "";
        var size = general ? runBytes : mine[0].SizeIn(start.AddMinutes(-1), end);
        var parts = new List<string>();
        if (size > 0) parts.Add(Simulation.Size(size));
        parts.Add("toplam " + Simulation.Size(mine.Sum(u => u.Total)));
        if (BackupUsage.Growth(BackupUsage.PerDay(mine)) is { Length: > 0 } growth) parts.Add(growth);
        return string.Join(" · ", parts);
    }

    private FrameworkElement ItemView(RunItem item, bool running, string space, out Action? tick)
    {
        TextBlock? lastSpent = null;
        DateTime lastStepTime = default;
        var color = item.Status switch
        {
            RunItem.Done => Fmt.Success,
            RunItem.Failed => Fmt.Danger,
            RunItem.Running => Fmt.Indigo,
            RunItem.Stopped => Fmt.Warning,
            _ => Fmt.Neutral,
        };
        var header = new Grid();
        foreach (var w in new[] { new GridLength(1, GridUnitType.Star), GridLength.Auto, new GridLength(110), new GridLength(96) })
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
        var name = new StackPanel { Orientation = Orientation.Horizontal };
        name.Children.Add(new System.Windows.Shapes.Ellipse { Width = 9, Height = 9, Fill = color, Margin = new Thickness(0, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center });
        name.Children.Add(new TextBlock { Text = item.Name, FontWeight = FontWeights.SemiBold, FontSize = 14 });
        name.Children.Add(Muted($"   {item.Steps.Count} adım" + (space.Length > 0 ? " · " + space : "")));
        name.ClipToBounds = true;
        if (space.Length > 0) name.ToolTip = "Bu çalışmadaki yedeğin boyutu, hedefteki bütün yedeklerinin kapladığı yer ve tam yedeğin günde ortalama büyümesi";
        header.Children.Add(name);
        var range = Muted($"{item.Start:HH:mm:ss} → {(item.Status == RunItem.Running ? "sürüyor" : item.End.ToString("HH:mm:ss"))}");
        Grid.SetColumn(range, 1);
        header.Children.Add(range);
        var took = item.Status == RunItem.Running ? DateTime.Now - item.Start : item.Duration;
        var duration = new TextBlock { Text = Fmt.Duration((long)took.TotalSeconds), FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 12, 0) };
        Grid.SetColumn(duration, 2);
        header.Children.Add(duration);
        var pill = new Border
        {
            CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 1, 8, 2), HorizontalAlignment = HorizontalAlignment.Left,
            Background = new SolidColorBrush(Color.FromArgb(46, ((SolidColorBrush)color).Color.R, ((SolidColorBrush)color).Color.G, ((SolidColorBrush)color).Color.B)),
            Child = new TextBlock { Text = item.Status, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = color },
        };
        Grid.SetColumn(pill, 3);
        header.Children.Add(pill);

        var list = new Grid { Margin = new Thickness(18, 4, 0, 6) };
        list.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(74) });
        list.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
        list.ColumnDefinitions.Add(new ColumnDefinition());
        for (var i = 0; i < item.Steps.Count; i++)
        {
            var step = item.Steps[i];
            var next = i + 1 < item.Steps.Count ? item.Steps[i + 1].Time : item.Status == RunItem.Running ? DateTime.Now : (DateTime?)null;
            list.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var time = Muted(step.Time.ToString("HH:mm:ss"));
            var spent = Muted(next is { } n && n > step.Time ? Fmt.Duration((long)(n - step.Time).TotalSeconds) : "");
            if (i == item.Steps.Count - 1) { lastSpent = spent; lastStepTime = step.Time; }
            var text = new TextBlock { Text = step.Text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) };
            if (step.Error) text.Foreground = Fmt.Danger;
            // Her adım sağ tıkla kopyalanır; hata adımında görünür bir düğme de vardır (destek için yapıştırılır).
            // Hata adımında çözüm de yazar ve kopyalanan metne eklenir.
            var advice = step.Error ? Problems.Advice(step.Text).Text : "";
            var copied = $"{_job.Name} · {item.Name} · {step.Time:dd.MM.yyyy HH:mm:ss}{Environment.NewLine}{step.Text}" +
                (advice.Length > 0 ? $"{Environment.NewLine}{Environment.NewLine}Çözüm: {advice}" : "");
            var copy = new MenuItem { Header = "Kopyala" };
            copy.Click += (_, _) => Copy(copied);
            text.ContextMenu = new ContextMenu { Items = { copy } };
            UIElement body = text;
            if (step.Error)
            {
                var button = new WUI.Button { Content = "Hatayı kopyala", Icon = new WUI.SymbolIcon(WUI.SymbolRegular.Copy24), Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 2, 0, 8), HorizontalAlignment = HorizontalAlignment.Left };
                button.Click += (_, _) => button.Content = Copy(copied) ? "Kopyalandı" : "Kopyalanamadı";
                var solution = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 6) };
                solution.Inlines.Add(new System.Windows.Documents.Run("Çözüm: ") { FontWeight = FontWeights.SemiBold });
                solution.Inlines.Add(new System.Windows.Documents.Run(advice));
                solution.ContextMenu = text.ContextMenu;
                body = new StackPanel { Children = { text, solution, button } };
            }
            foreach (var (cell, col) in new (UIElement, int)[] { (time, 0), (spent, 1), (body, 2) })
            {
                Grid.SetRow(cell, i);
                Grid.SetColumn(cell, col);
                list.Children.Add(cell);
            }
        }

        var expander = new Expander
        {
            Header = header, Content = list, Margin = new Thickness(0, 0, 0, 6), HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsExpanded = _open.Contains(item.Name) || item.Status is RunItem.Failed || (item.Status == RunItem.Running && running),
        };
        expander.Expanded += (_, _) => _open.Add(item.Name);
        expander.Collapsed += (_, _) => _open.Remove(item.Name);
        if (expander.IsExpanded) _open.Add(item.Name);
        // Süren öğede yalnızca geçen süre değişir; yazılar yerinde güncellenir.
        tick = item.Status != RunItem.Running ? null : () =>
        {
            duration.Text = Fmt.Duration((long)(DateTime.Now - item.Start).TotalSeconds);
            if (lastSpent != null && DateTime.Now > lastStepTime) lastSpent.Text = Fmt.Duration((long)(DateTime.Now - lastStepTime).TotalSeconds);
        };
        return expander;
    }

    /// <summary>Pano başka bir program tarafından tutuluyorsa hata verir; pencere bu yüzden kapanmamalı.</summary>
    private static bool Copy(string text)
    {
        try { Clipboard.SetDataObject(text, true); return true; }
        catch (System.Runtime.InteropServices.ExternalException) { return false; }
    }

    private static TextBlock Muted(string text)
    {
        var t = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Top };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        return t;
    }

    private FrameworkElement BuildBackups()
    {
        foreach (var property in new[] { DataGrid.HorizontalGridLinesBrushProperty, DataGrid.VerticalGridLinesBrushProperty, BorderBrushProperty })
            _backups.SetResourceReference(property, "ControlStrongStrokeColorDefaultBrush");
        _backups.Columns.Add(new DataGridTextColumn { Header = "Tarih", Binding = new Binding(nameof(BackupRow.Date)), Width = 140 });
        _backups.Columns.Add(new DataGridTextColumn { Header = "Hedef", Binding = new Binding(nameof(BackupRow.Target)), Width = 170 });
        _backups.Columns.Add(new DataGridTextColumn { Header = "Dosya", Binding = new Binding(nameof(BackupRow.File)), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        _backups.Columns.Add(new DataGridTextColumn { Header = "Boyut", Binding = new Binding(nameof(BackupRow.Size)), Width = 100 });
        _backups.Columns.Add(new DataGridTextColumn { Header = "Denetim", Binding = new Binding(nameof(BackupRow.Check)), Width = 110 });
        var rows = Db.BackupsOf(_job.Id).Select(b => new BackupRow(
            DateTime.TryParse(b.Created, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d.ToString("dd.MM.yyyy HH:mm", Turkish) : b.Created,
            Cloud.TargetLabel(b.Target), b.Path, Fmt.Size(b.Size),
            b.Status switch { "ok" => "Sağlam", "missing" => "Hedefte yok", "changed" => "Değişmiş/bozuk", _ => "Denetlenmedi" })).ToList();
        _backups.ItemsSource = rows;
        if (rows.Count > 0) return _backups;
        return new TextBlock { Text = "Bu işin hedefe gönderilmiş yedeği kayıtlı değil.", Opacity = 0.7, Margin = new Thickness(0, 20, 0, 0) };
    }

    private static FrameworkElement BuildSettings(Job j)
    {
        var rows = new List<(string, string)> { ("Ad", j.Name), ("Grup", j.Group), ("Tür", Kind(j)) };
        if (j.Mode == "database")
        {
            rows.Add(("Sunucu", j.DbServer + (j.DbPort > 0 ? $", {j.DbPort}" : "")));
            rows.Add(("Veritabanları", (j.DbAll ? "Tüm kullanıcı veritabanları" : string.Join(", ", j.DbNames)) +
                (j.DbEngine == "mssql" && j.DbType == "full" && j.DbSystem ? " + sistem (master, model, msdb)" : "")));
            rows.Add(("Yedek türü", j.DbType switch { "diff" => "Fark (Differential)", "log" => "Günlük (Log)", _ => "Tam (Full)" } + (j.DbCopyOnly ? ", COPY_ONLY" : "")));
            rows.Add(("Geri yükleme sınavı", j.DbRestoreTest ? "Açık (geri yükleyip DBCC CHECKDB)" : "Kapalı (CHECKSUM ve RESTORE VERIFYONLY yapılır)"));
            if (j.DbBackupDir.Length > 0) rows.Add(("SQL yedek klasörü", j.DbBackupDir));
        }
        else rows.Add(("Kaynaklar", string.Join(Environment.NewLine, j.Sources)));
        if (j.Mode != "mirror" && j.Mode != "sync") rows.Add(("Biçim", string.Join(", ", j.Formats) + $" · seviye {j.Level}" + (j.PasswordEnc != null ? " · parolalı" : j.RawSql ? " · SQL Server sıkıştırdıysa arşivsiz (.bak)" : "")));
        rows.Add(("Hedefler", string.Join(Environment.NewLine, j.Targets.Select(Cloud.TargetLabel))));
        if (j.Mode != "sync") rows.Add(("Hedef klasör", j.RemoteFolder));
        rows.Add(("Zamanlama", j.Schedule.Describe()));
        var keep = new List<string>();
        if (j.Keep > 0) keep.Add($"son {j.Keep} yedek");
        if (j.KeepDays > 0) keep.Add($"{j.KeepDays} günden eskiler silinir");
        if (j.OnePerDay) keep.Add("günde bir");
        if (j.DeleteOldestWhenFull) keep.Add("yer kalmazsa en eskiler silinir");
        rows.Add(("Saklama", keep.Count > 0 ? string.Join(", ", keep) : "sınırsız"));
        rows.Add(("Düşük etki modu", j.LowImpact ? "Açık" : "Kapalı"));
        rows.Add(("Gecikme alarmı", j.AlertHours < 0 ? "Kapalı" : j.AlertHours > 0 ? $"{j.AlertHours} saat" : "Zamanlamaya göre"));
        if (j.Excludes.Count > 0) rows.Add(("Hariç tutulanlar", string.Join(Environment.NewLine, j.Excludes)));

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (var i = 0; i < rows.Count; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = Muted(rows[i].Item1);
            label.Margin = new Thickness(0, 0, 0, 10);
            var value = new TextBox { Text = rows[i].Item2.Length > 0 ? rows[i].Item2 : "—", IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10), Padding = new Thickness(0) };
            Grid.SetRow(label, i);
            Grid.SetRow(value, i);
            Grid.SetColumn(value, 1);
            grid.Children.Add(label);
            grid.Children.Add(value);
        }
        return grid;
    }
}
