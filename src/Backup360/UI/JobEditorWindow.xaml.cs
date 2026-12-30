using System.Windows;
using System.Windows.Controls;
using Backup360.Core;
using Microsoft.Win32;

namespace Backup360.UI;

public partial class JobEditorWindow
{
    private static readonly (string Key, string Label)[] EngineList = { ("mssql", "SQL Server"), ("mysql", "MySQL / MariaDB"), ("postgres", "PostgreSQL"), ("firebird", "Firebird"), ("sqlite", "SQLite") };
    private static readonly string[] Engines = EngineList.Select(e => e.Key).ToArray();
    private static readonly string[] DbTypes = { "full", "diff", "log" };
    private readonly Job _job;
    private readonly ScheduleEditor _schedule;
    private readonly List<FormatDef> _available = Core.Formats.All.Where(Core.Formats.IsAvailable).ToList();
    private bool _ready;

    public JobEditorWindow(Job job, List<Target> targets, string section = "folder")
    {
        _job = job;
        InitializeComponent();
        Ui.FitToScreen(this);
        var title = job.Id == 0 ? "Yeni yedekleme işi" : "İşi düzenle";
        Title = Bar.Title = title;

        NameBox.Text = job.Name;
        foreach (var g in Db.Jobs().Select(x => x.Group).Append("Genel").Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x)) GroupBox.Items.Add(g);
        GroupBox.Text = job.Group;

        var eachFolder = job.Mode == "dated" && !job.UseDateFolder;
        (eachFolder ? FolderMode : job.Mode switch { "dated" => DatedMode, "database" => DbMode, _ => FolderMode }).IsChecked = true;
        EachFolder.IsChecked = eachFolder;
        EachOnlyChanged.IsChecked = job.OnlyChanged;
        Compress.IsChecked = job.Mode is "archive" or "database" || (job.Mode == "dated" && job.DatedOutput == "archive");
        MirrorDelete.IsChecked = job.MirrorDelete;
        DateBy.SelectedIndex = job.DateBy == "folder" ? 1 : 0;
        DaysFilter.Value = job.DaysFilter;
        OnlyChanged.IsChecked = job.OnlyChanged;

        foreach (var s in job.Sources) Sources.Items.Add(s);
        SkipRebuildableText.Text = $"Yeniden üretilebilen klasörleri atla ({string.Join(", ", ExcludePreset.Rebuildable)}). Bunlar kurulum ve derlemeyle geri gelir; yedeği büyütür ve çok yavaşlatır.";
        Excludes.Text = string.Join(";", job.Excludes);
        (_itemsOff, _itemOrder, _eachFile) = (job.ItemsOff.ToList(), job.ItemOrder.ToList(), job.EachFile);
        ShowPicked();

        foreach (var f in _available)
            Formats.Children.Add(new CheckBox { Content = f.Label, Tag = f.Key, IsChecked = job.Formats.Contains(f.Key), Margin = new Thickness(0, 2, 8, 2) });
        Level.Value = Math.Clamp(job.Level, 1, 9);
        UsePassword.IsChecked = job.PasswordEnc != null;
        Password.PlaceholderText = job.PasswordEnc != null ? "Değiştirmek için yazın" : "Parola";
        LowImpact.IsChecked = job.LowImpact;
        RawSql.IsChecked = job.RawSql;

        for (var i = 0; i < targets.Count; i++)
            Targets.Children.Add(new CheckBox { Content = new TextBlock { Text = $"{targets[i].Name}  ({targets[i].TypeLabel})" }, Tag = targets[i].Name, IsChecked = job.Id == 0 ? i == 0 : job.Targets.Contains(targets[i].Name), Margin = new Thickness(0, 2, 0, 2) });
        NoTargets.Visibility = targets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var local = job.Targets.FirstOrDefault(Cloud.IsLocalPath);
        LocalOn.IsChecked = local != null;
        LocalFolder.Text = local ?? "";
        CloudOn.IsChecked = job.Id == 0 ? targets.Count > 0 : job.Targets.Any(t => !Cloud.IsLocalPath(t));
        Folder.Text = job.RemoteFolder;
        Keep.Value = job.Keep;
        KeepDays.Value = job.KeepDays;
        OnePerDay.IsChecked = job.OnePerDay;
        DeleteOldestWhenFull.IsChecked = job.DeleteOldestWhenFull;
        DiffOn.IsChecked = job.Differential;
        FullEvery.Value = Math.Max(1, job.FullEveryDays);
        _schedule = new ScheduleEditor(job.Schedule);
        ScheduleHost.Content = _schedule;
        AlertOn.IsChecked = job.AlertHours >= 0;
        AlertHoursBox.Value = Math.Max(0, job.AlertHours);

        foreach (var (key, label) in EngineList)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new Image { Source = Brand.ForDb(key), Width = 18, Height = 18, Margin = new Thickness(0, 0, 8, 0) });
            row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
            DbEngine.Items.Add(row);
        }
        DbEngine.SelectedIndex = Math.Max(0, Array.IndexOf(Engines, job.DbEngine));
        DbServer.Text = job.DbServer;
        DbServer.PlaceholderText = @"SUNUCU\ORNEK";
        DbPort.Value = job.DbPort;
        DbAuth.SelectedIndex = job.DbAuth == "sql" ? 1 : 0;
        DbUser.Text = job.DbUser;
        DbPassword.PlaceholderText = job.DbPasswordEnc != null ? "Değiştirmek için yazın" : "Parola";
        DbAll.IsChecked = job.DbAll;
        foreach (var n in job.DbNames) AddDb(n, true);
        DbType.SelectedIndex = Math.Max(0, Array.IndexOf(DbTypes, job.DbType));
        DbCopyOnly.IsChecked = job.DbCopyOnly;
        DbSystem.IsChecked = job.DbSystem;
        DbAllServers.IsChecked = job.DbAllServers;
        DbRestoreTest.IsChecked = job.DbRestoreTest;
        DbDir.Text = job.DbBackupDir;
        DbAg.SelectedIndex = job.DbAgPolicy == "current" ? 1 : 0;
        DbSubnet.IsChecked = job.DbMultiSubnet;

        if (section == "sql")
        {
            DbMode.IsChecked = true;
            ModeArea.Visibility = Visibility.Collapsed;
            SourcesTab.Visibility = Visibility.Collapsed;
            Tabs.SelectedItem = DatabaseTab;
        }
        else
        {
            DbMode.Visibility = Visibility.Collapsed;
            DatabaseTab.Visibility = Visibility.Collapsed;
            MirrorDelete.Visibility = Visibility.Collapsed;   // Silmeli birebir kopya artık Eşitleme bölümünde
        }

        _ready = true;
        Sync();
    }

    private string Engine => Engines[Math.Max(0, DbEngine.SelectedIndex)];

    /// <summary>
    /// Veritabanı satırı: ad solda, Always On grubu ve rol/eşitleme durumu sağda renkli etiketlerle. Satır
    /// yüksekliği sabittir; onay kutuları üst üste binmez. Seçili satırın adı kalın yazılır.
    /// </summary>
    private void AddDb(string name, bool check, DbInfo? info = null)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = new TextBlock { Text = name, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = name };
        row.Children.Add(title);

        var tags = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 4, 0) };
        if (info is { InAg: true })
        {
            var group = new TextBlock { Text = info.AgName, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) };
            group.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            tags.Children.Add(group);
            tags.Children.Add(info.Role switch
            {
                "PRIMARY" => Pill("Birincil", Fmt.Success),
                "SECONDARY" => Pill("İkincil", Fmt.Indigo),
                _ => Pill(info.Role ?? "Bilinmiyor", Fmt.Neutral),
            });
            if (info.SyncState is "SYNCHRONIZING") tags.Children.Add(Pill("Eşitleniyor", Fmt.Warning));
            else if (info.SyncState is "NOT SYNCHRONIZING" or "REVERTING" or "INITIALIZING") tags.Children.Add(Pill("Eşitlenmiyor", Fmt.Danger));
        }
        Grid.SetColumn(tags, 1);
        row.Children.Add(tags);

        var box = new CheckBox
        {
            Content = row, Tag = name, IsChecked = check, Height = 32, Margin = new Thickness(0, 1, 0, 1), Padding = new Thickness(8, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center,
        };
        void Mark() { title.FontWeight = box.IsChecked == true ? FontWeights.SemiBold : FontWeights.Normal; CountDbs(); }
        box.Checked += (_, _) => Mark();
        box.Unchecked += (_, _) => Mark();
        DbList.Children.Add(box);
        Mark();
    }

    private static Border Pill(string text, System.Windows.Media.Brush brush)
    {
        var color = (brush as System.Windows.Media.SolidColorBrush)?.Color ?? System.Windows.Media.Colors.Gray;
        return new Border
        {
            CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 1, 8, 2), Margin = new Thickness(4, 0, 0, 0),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(46, color.R, color.G, color.B)),
            Child = new TextBlock { Text = text, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = brush },
        };
    }

    private void CountDbs()
    {
        var all = DbList.Children.OfType<CheckBox>().ToList();
        DbCount.Text = all.Count == 0 ? "" : $"{all.Count(c => c.IsChecked == true)} / {all.Count} seçili";
    }

    private void AnyChanged(object sender, RoutedEventArgs e) => Sync();

    private void Each_Click(object sender, RoutedEventArgs e)
    {
        Sync();
    }
    private void AnySelection(object sender, SelectionChangedEventArgs e) => Sync();

    /// <summary>Motor değişince standart portu önerir; elle yazılmış farklı porta dokunmaz.</summary>
    private void Engine_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_ready && DbPort.Value is 0 or 1433 or 3306 or 5432 or 3050 or null)
            DbPort.Value = Engine switch { "mssql" => 1433, "mysql" => 3306, "postgres" => 5432, "firebird" => 3050, _ => 0 };
        Sync();
    }

    private void Scan_Click(object sender, RoutedEventArgs e)
    {
        var scan = new ScanWindow { Owner = this };
        if (scan.ShowDialog() != true || scan.Selected is not { } found) return;
        DbServer.Text = found.Server;
        if (found.Port > 0) DbPort.Value = found.Port;
    }

    private void Level_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        var v = (int)e.NewValue;
        LevelText.Text = "Sıkıştırma seviyesi: " + (v == 9 ? "9 · En yüksek (Ultra)" : v >= 7 ? $"{v} · Yüksek" : v >= 4 ? $"{v} · Dengeli" : $"{v} · Hızlı");
    }

    private void Excludes_Changed(object sender, TextChangedEventArgs e) => SkipRebuildable.IsChecked = ExcludePreset.IsOn(Excludes.Text);

    private void SkipRebuildable_Click(object sender, RoutedEventArgs e) => Excludes.Text = ExcludePreset.Apply(Excludes.Text, SkipRebuildable.IsChecked == true);

    private void Sync()
    {
        if (!_ready) return;
        var db = DbMode.IsChecked == true;
        if (db) Compress.IsChecked = true;   // Veritabanı yedekleri her zaman arşivlenir.
        Compress.IsEnabled = !db;
        // Fark yedeği dosya arşivlerinde çalışır; veritabanı ve sıkıştırmasız gönderimde kapalıdır.
        DiffOn.IsEnabled = !db && Compress.IsChecked == true;
        FullEvery.IsEnabled = DiffOn.IsEnabled && DiffOn.IsChecked == true;
        AlertHoursBox.IsEnabled = AlertOn.IsChecked == true;
        MirrorDelete.IsEnabled = FolderMode.IsChecked == true && Compress.IsChecked != true && EachFolder.IsChecked != true;
        if (FolderMode.IsChecked != true) EachFolder.IsChecked = false;
        EachFolder.IsEnabled = FolderMode.IsChecked == true;
        EachOnlyChanged.IsEnabled = EachFolder.IsChecked == true;
        DatedOptions.IsEnabled = DatedMode.IsChecked == true;
        CompressPanel.IsEnabled = Compress.IsChecked == true;
        Password.IsEnabled = UsePassword.IsChecked == true;
        SourcesTab.IsEnabled = !db;
        DbPanel.IsEnabled = db;
        LocalRow.IsEnabled = LocalOn.IsChecked == true;
        Targets.IsEnabled = CloudOn.IsChecked == true;

        var sqlite = Engine == "sqlite";
        var mssql = Engine == "mssql";
        DbServer.IsEnabled = DbPort.IsEnabled = !sqlite;
        DbAuth.IsEnabled = ScanButton.IsEnabled = mssql;
        var fileBased = sqlite || Engine == "firebird";
        AddFileButton.IsEnabled = fileBased;
        var login = Engine is "mysql" or "postgres" or "firebird" || (mssql && DbAuth.SelectedIndex == 1);
        DbUser.IsEnabled = DbPassword.IsEnabled = login;
        DbAll.IsEnabled = !fileBased;
        DbList.IsEnabled = fileBased || DbAll.IsChecked != true;
        RawSql.Visibility = db && mssql ? Visibility.Visible : Visibility.Collapsed;
        RawSql.IsEnabled = db && mssql && UsePassword.IsChecked != true;
        SqlOptions.Visibility = mssql ? Visibility.Visible : Visibility.Collapsed;
        DbCopyOnly.IsEnabled = DbSystem.IsEnabled = DbRestoreTest.IsEnabled = DbType.SelectedIndex == 0;
    }

    private void PickLocal_Click(object sender, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog { Title = "Yedeklerin yazılacağı yerel klasör" };
        if (d.ShowDialog(this) == true) LocalFolder.Text = d.FolderName;
    }

    /// <summary>Yerel yedek ve buluta gönderim ayrı seçeneklerdir; en az biri seçilmelidir.</summary>
    private List<string> ReadTargets()
    {
        var list = new List<string>();
        if (LocalOn.IsChecked == true)
        {
            var path = LocalFolder.Text.Trim();
            if (!Cloud.IsLocalPath(path)) throw new ArgumentException(@"Yerel klasörün tam yolunu yazın veya Seç ile belirleyin (örn: E:\Yedekler).");
            list.Add(Path.TrimEndingDirectorySeparator(path));
        }
        if (CloudOn.IsChecked == true)
        {
            var chosen = Targets.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToList();
            if (chosen.Count == 0) throw new ArgumentException("\"Buluta veya uzak hedefe gönder\" işaretli ama hedef seçilmedi. Bir hedef seçin veya bu seçeneği kapatın.");
            list.AddRange(chosen);
        }
        if (list.Count == 0) throw new ArgumentException("Yerel klasöre yedeklemeyi, buluta göndermeyi veya ikisini birden seçin.");
        return list;
    }

    private void AddSource(string path)
    {
        if (!Sources.Items.Cast<string>().Contains(path, StringComparer.OrdinalIgnoreCase)) Sources.Items.Add(path);
    }

    private void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Multiselect = true, Title = "Yedeklenecek dosyalar" };
        if (d.ShowDialog(this) == true) foreach (var f in d.FileNames) AddSource(f);
    }

    private void AddFolders_Click(object sender, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog { Multiselect = true, Title = "Yedeklenecek klasörler" };
        if (d.ShowDialog(this) == true) foreach (var f in d.FolderNames) AddSource(f);
    }

    private void AddNetwork_Click(object sender, RoutedEventArgs e)
    {
        var p = Ui.Prompt(this, "Ağ yolu", @"Örn: \\SUNUCU\Paylasim\Klasor");
        if (!string.IsNullOrEmpty(p)) AddSource(p);
    }

    private void RemoveSource_Click(object sender, RoutedEventArgs e)
    {
        foreach (var s in Sources.SelectedItems.Cast<object>().ToList()) Sources.Items.Remove(s);
    }

    private void SourceUp_Click(object sender, RoutedEventArgs e) => MoveSource(-1);
    private void SourceDown_Click(object sender, RoutedEventArgs e) => MoveSource(1);

    /// <summary>Kaynaklar listedeki sırayla yedeklenir.</summary>
    private void MoveSource(int step)
    {
        var i = Sources.SelectedIndex;
        if (i < 0 || i + step < 0 || i + step >= Sources.Items.Count) return;
        var item = Sources.Items[i];
        Sources.Items.RemoveAt(i);
        Sources.Items.Insert(i + step, item);
        Sources.SelectedIndex = i + step;
    }

    private List<string> _itemsOff = new(), _itemOrder = new();
    private bool _eachFile;

    private void PickItems_Click(object sender, RoutedEventArgs e)
    {
        var window = new ItemPickerWindow(Sources.Items.Cast<string>().ToList(), _itemsOff, _itemOrder, _eachFile) { Owner = this };
        if (window.ShowDialog() != true) return;
        (_itemsOff, _itemOrder, _eachFile) = (window.ItemsOff, window.ItemOrder, window.EachFile);
        ShowPicked();
    }

    private void ShowPicked() => PickedText.Text = string.Join(" ", new[]
    {
        _itemsOff.Count > 0 ? $"{_itemsOff.Count} öğe yedeklenmeyecek." : "",
        _itemOrder.Count > 0 ? "Öğeler seçtiğiniz sırayla yedeklenir." : "",
        _eachFile ? "Klasörün kendi dosyaları tek tek yedeklenir." : "",
    }.Where(t => t.Length > 0));

    private void ApplyDb(Job j)
    {
        j.DbEngine = Engine;
        j.DbServer = DbServer.Text.Trim();
        j.DbPort = (int)(DbPort.Value ?? 0);
        j.DbAuth = DbAuth.SelectedIndex == 1 || Engine != "mssql" ? "sql" : "windows";
        j.DbUser = DbUser.Text.Trim();
        j.DbPasswordEnc = DbPassword.Password.Length > 0 ? Secrets.Protect(DbPassword.Password) : _job.DbPasswordEnc;
        j.DbMultiSubnet = DbSubnet.IsChecked == true;
    }

    private async void LoadDatabases_Click(object sender, RoutedEventArgs e)
    {
        var probe = new Job();
        ApplyDb(probe);
        DbMessage.Text = "Bağlanıyor...";
        try
        {
            var chosen = DbList.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (Engine == "mssql")
            {
                var all = await MsSql.ListAsync(probe, CancellationToken.None);
                DbList.Children.Clear();
                foreach (var d in all) AddDb(d.Name, chosen.Contains(d.Name), d);
                DbMessage.Text = $"{all.Count} veritabanı, {all.Count(d => d.InAg)} tanesi Always On'da.";
                var notes = await MsSql.SecurityNotesAsync(probe, CancellationToken.None);
                DbSecurity.Message = string.Join(" ", notes);
                DbSecurity.IsOpen = notes.Count > 0;
            }
            else if (Engine == "mysql")
            {
                var all = await MySqlEngine.ListAsync(probe, CancellationToken.None);
                DbList.Children.Clear();
                foreach (var n in all) AddDb(n, chosen.Contains(n));
                DbMessage.Text = $"{all.Count} veritabanı.";
            }
            else if (Engine == "postgres")
            {
                var all = await PostgresEngine.ListAsync(probe, CancellationToken.None);
                DbList.Children.Clear();
                foreach (var n in all) AddDb(n, chosen.Contains(n));
                DbMessage.Text = $"{all.Count} veritabanı.";
            }
            else DbMessage.Text = "Bu motor için veritabanı dosyasını ekleyin.";
        }
        catch (Exception x) when (x is Microsoft.Data.SqlClient.SqlException or IOException or InvalidOperationException)
        {
            DbMessage.Text = "";
            await Ui.Info(x.Message, "Bağlantı kurulamadı");
        }
    }

    private void AddSqlite_Click(object sender, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Multiselect = true, Title = "Veritabanı dosyaları", Filter = "Veritabanı|*.db;*.sqlite;*.sqlite3;*.db3;*.fdb;*.gdb|Tüm dosyalar|*.*" };
        if (d.ShowDialog(this) == true) foreach (var f in d.FileNames) AddDb(f, true);
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _job.Name = NameBox.Text.Trim();
            _job.Group = string.IsNullOrWhiteSpace(GroupBox.Text) ? "Genel" : GroupBox.Text.Trim();
            (_job.Mode, _job.DatedOutput) = JobModes.Map(DatedMode.IsChecked == true, DbMode.IsChecked == true, Compress.IsChecked == true);
            _job.MirrorDelete = MirrorDelete.IsChecked == true;
            _job.DateBy = DateBy.SelectedIndex == 1 ? "folder" : "run";
            _job.DaysFilter = (int)(DaysFilter.Value ?? 0);
            var each = FolderMode.IsChecked == true && EachFolder.IsChecked == true;
            if (each) (_job.Mode, _job.DatedOutput) = ("dated", Compress.IsChecked == true ? "archive" : "folder");
            _job.UseDateFolder = !each;
            _job.OnlyChanged = each ? EachOnlyChanged.IsChecked == true : OnlyChanged.IsChecked == true;
            _job.Sources = Sources.Items.Cast<string>().ToList();
            _job.Excludes = Excludes.Text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            (_job.ItemsOff, _job.ItemOrder, _job.EachFile) = (_itemsOff, _itemOrder, _eachFile);
            _job.Formats = Formats.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToList();
            _job.Level = (int)Level.Value;
            _job.LowImpact = LowImpact.IsChecked == true;
            _job.RawSql = RawSql.IsChecked == true && RawSql.IsEnabled;
            if (UsePassword.IsChecked != true) _job.PasswordEnc = null;
            else if (Password.Password.Length > 0) _job.PasswordEnc = Secrets.Protect(Password.Password);
            else if (_job.PasswordEnc == null) throw new ArgumentException("Parolayı yazın veya parola seçeneğini kapatın.");
            _job.Targets = ReadTargets();
            _job.RemoteFolder = Folder.Text.Trim();
            _job.Keep = (int)(Keep.Value ?? 0);
            _job.KeepDays = (int)(KeepDays.Value ?? 0);
            _job.OnePerDay = OnePerDay.IsChecked == true;
            _job.DeleteOldestWhenFull = DeleteOldestWhenFull.IsChecked == true;
            _job.Differential = DiffOn.IsChecked == true;
            _job.FullEveryDays = Math.Max(1, (int)(FullEvery.Value ?? 7));
            _job.Schedule = _schedule.Value;
            _job.AlertHours = AlertOn.IsChecked == true ? (int)(AlertHoursBox.Value ?? 0) : -1;
            ApplyDb(_job);
            _job.DbAll = DbAll.IsChecked == true && Engine is not ("sqlite" or "firebird");
            _job.DbNames = DbList.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToList();
            _job.DbType = DbTypes[Math.Max(0, DbType.SelectedIndex)];
            _job.DbCopyOnly = DbCopyOnly.IsChecked == true;
            _job.DbSystem = DbSystem.IsChecked == true;
            _job.DbAllServers = DbAllServers.IsChecked == true;
            _job.DbRestoreTest = DbRestoreTest.IsChecked == true;
            _job.DbBackupDir = DbDir.Text.Trim();
            _job.DbAgPolicy = DbAg.SelectedIndex == 1 ? "current" : "preferred";
            Core.Validation.Check(_job);
            if (Freshness.TooShort(_job) is { } warning &&
                await Ui.Choose("Gecikme uyarısı çok kısa", warning, "Zamanlamaya göre ayarla", "Olduğu gibi kaydet"))
                _job.AlertHours = 0;
            DialogResult = true;
        }
        catch (Exception x) when (x is ArgumentException or InvalidOperationException)
        {
            await Ui.Info(x.Message, "Eksik bilgi");
        }
    }
}
