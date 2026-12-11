using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Backup360.Core;
using Backup360.UI;
using Xunit;
using WUI = Wpf.Ui.Controls;

namespace Backup360.Tests;

public class ScreenTests
{
    private static readonly List<string> Errors = new();

    private static string ImgDir()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !Directory.Exists(Path.Combine(d.FullName, "assets"))) d = d.Parent;
        return Directory.CreateDirectory(Path.Combine(d!.FullName, "docs", "img")).FullName;
    }

    private static void Pump(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void Save(Window w, string file)
    {
        var element = (FrameworkElement)w.Content;
        var (width, height) = ((int)w.ActualWidth, (int)w.ActualHeight);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(32, 32, 32)), null, new Rect(0, 0, width, height));
            dc.DrawRectangle(new VisualBrush(element) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        }
        var bmp = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(visual);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bmp));
        using var f = File.Create(Path.Combine(ImgDir(), file));
        png.Save(f);
    }

    private static void Shot(Window w, string file, Action? before = null, int wait = 1800)
    {
        w.WindowStartupLocation = WindowStartupLocation.Manual;
        w.Left = -6000;
        w.Top = -6000;
        w.ShowInTaskbar = false;
        w.Show();
        Pump(500);
        before?.Invoke();
        Pump(wait);
        Save(w, file);
        w.Close();
    }

    private static IEnumerable<DependencyObject> Tree(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var x in Tree(child)) yield return x;
        }
    }

    [Fact]
    public void All_screens_render_without_errors()
    {
        using var s = new Sandbox();
        Exception? failure = null;
        var t = new Thread(() =>
        {
            try { Run(); }
            catch (Exception e) { failure = e; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (failure != null) throw new Xunit.Sdk.XunitException(failure.ToString());
        Assert.True(Errors.Count == 0, string.Join("\n---\n", Errors));
    }

    private static void Run()
    {
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        app.DispatcherUnhandledException += (_, e) => { Errors.Add(e.Exception.ToString()); e.Handled = true; };
        ThemeService.Apply();

        Auth.AddUser("admin", "GucluParola1");
        Shot(new LoginWindow(), "login.png");

        var job = new Job { Name = "Muhasebe Yedek", Mode = "dated", DatedOutput = "archive", Sources = new() { @"D:\Sirket\Muhasebe", @"\\NAS\Arsiv" }, Formats = new() { "7z", "zip" }, Targets = new() { "gdrive" }, Schedule = new Schedule { Type = "daily", Time = "02:00" } };
        Db.Save(job);
        var run = Db.StartRun("job", job.Id, job.Name);
        Db.FinishRun(run, "success", "3 öğe, 2 format, 1 hedef", 8_400_000_000);
        Db.Save(new Job { Name = "ERP Veritabanı", Group = "Veritabanları", Mode = "database", DbServer = "SQLAG-LISTENER", Formats = new() { "7z" }, Targets = new() { "gdrive" }, Schedule = new Schedule { Type = "hourly", Interval = 1 } });
        Db.Save(new Job { Name = "Satış Klasörleri", Group = "Dosyalar", Mode = "mirror", Sources = new() { @"D:\Satis" }, Targets = new() { "gdrive" }, Schedule = new Schedule { Type = "weekly", Days = "Monday,Friday", Time = "22:00" } });
        Db.Save(new MoveRule { Name = "Gelen Faturalar", Source = @"D:\Gelen", Target = @"D:\Arsiv" });
        Db.SetSetting("exe_path", AppPaths.ExePath);

        var live = new LiveState { Kind = "job", RefId = job.Id, Name = job.Name, Mode = "dated", Pid = Environment.ProcessId, Stage = "upload", Item = "Satis_20261109-020000.7z", Percent = 64, Speed = 18_300_000, Eta = 94, Done = 3_100_000_000, Total = 4_800_000_000, Files = 1, FilesTotal = 1, Step = 3, Steps = 6, Started = DateTime.Now.AddMinutes(-6).ToString("HH:mm:ss"), Transfers = new() { "  %64  Satis_20261109-020000.7z" }, Log = new() { "02:00:04  === Yedekleme: Muhasebe Yedek ===", "02:00:09  [Satis.7z] sıkıştırılıyor...", "02:05:58  [Satis.7z] doğrulanıyor (4,5 GB)...", "02:06:11  [Satis.7z] gönderiliyor: gdrive:Backup360" } };
        var liveFile = Path.Combine(LiveFiles.Dir, live.Key + ".json");
        File.WriteAllText(liveFile, JsonSerializer.Serialize(live));

        void Page(Type page, string file, Action<Window>? check = null)
        {
            var w = new MainWindow("admin");
            Shot(w, file, () => ((WUI.NavigationView)w.FindName("Nav")).Navigate(page), 2600);
        }

        // Panoda iki iş yan yana görünsün
        var second = new LiveState { Kind = "job", RefId = 99, Name = "Proje Zip", Mode = "dated", Pid = Environment.ProcessId, Stage = "archive", Item = "OSGB_AI.zip", Percent = 32, Step = 39, Steps = 54, Started = DateTime.Now.AddMinutes(-41).ToString("HH:mm:ss"), Log = new() { "14:27:18  [My_360.zip] doğrulanıyor (0,8 MB)...", "14:27:18    Yeni: My_360_20261110-112715.zip", "14:27:18  [My_360.zip] tamam.", "14:27:18  [OSGB_AI.zip] sıkıştırılıyor..." } };
        var secondFile = Path.Combine(LiveFiles.Dir, second.Key + ".json");
        File.WriteAllText(secondFile, JsonSerializer.Serialize(second));
        var dash = new MainWindow("admin");
        Shot(dash, "pano.png", () => { }, 3000);
        File.Delete(secondFile);

        Db.Save(new Job { Name = "NAS Arşiv", Group = "Şube", Mode = "sync", SyncKind = "folder", Sources = new() { @"D:\Arsiv" }, Targets = new() { "nas" }, RemoteFolder = "" });
        Db.Save(new Job { Name = "SQL NAS", Mode = "sync", SyncKind = "sql", SyncFromJob = 2, Targets = new() { "nas" }, RemoteFolder = "SQL" });
        Page(typeof(FolderBackupPage), "isler.png");
        {
            var detailRun = Db.StartRun("job", job.Id, job.Name);
            File.WriteAllLines(RunLog.RunFile(detailRun), new[]
            {
                $"{DateTime.Now:yyyy-MM-dd} 02:00:02  === Yedekleme: Muhasebe Yedek ===",
                $"{DateTime.Now:yyyy-MM-dd} 02:00:04  [Muhasebe] fark yedeği: 7 yeni/değişen, 0 silinen dosya",
                $"{DateTime.Now:yyyy-MM-dd} 02:00:05  [Muhasebe.7z] sıkıştırılıyor...",
                $"{DateTime.Now:yyyy-MM-dd} 02:04:41  [Muhasebe.7z] doğrulanıyor (812,4 MB)...",
                $"{DateTime.Now:yyyy-MM-dd} 02:05:12  [Muhasebe.7z] gönderiliyor: gdrive:Backup360",
                $"{DateTime.Now:yyyy-MM-dd} 02:09:55  [Muhasebe.7z] tamam.",
                $"{DateTime.Now:yyyy-MM-dd} 02:09:56    değişmedi, atlandı: Arsiv",
                $"{DateTime.Now:yyyy-MM-dd} 02:09:57  [Satis] tam yedek",
                $"{DateTime.Now:yyyy-MM-dd} 02:09:58  [Satis.7z] sıkıştırılıyor...",
            });
            Db.RecordBackup("gdrive", "Backup360", "Muhasebe_20261209-020002.7z", job.Id, job.Name, 851_000_000, "abc");
            Shot(new JobDetailWindow(job), "is-ayrinti.png", null, 1500);
            {
                // Veritabanı boyutları: veri ve log silindirleri, günlük büyüme.
                var gb = 1L << 30;
                var now = DateTime.Now;
                DbReport Report(DbSize size, double percent, string wait, bool canGrow, DbFacts facts, params DbFile[] files) =>
                    new(size, files, facts, DbHealth.Evaluate(facts, size, new MsSql.LogState(percent, wait, canGrow), files, now));
                DbFacts Facts(string name, string recovery, DateTime? full, DateTime? log, DateTime? check, bool shrink = false) =>
                    new(name, "ONLINE", recovery, shrink, false, "CHECKSUM", true, true, full, log, check, now.AddYears(-2));
                DbFile Data(string db, long size, long max = -1, long free = 400L << 30) => new(db, false, size, max, 256L << 20, 0, $"D:/Data/{db}.mdf", free);
                DbFile Log(string db, long size, long max = -1, long growth = 256L << 20, int percent = 0) => new(db + "_log", true, size, max, growth, percent, $"L:/Log/{db}_log.ldf", 120L << 30);
                var sample = new List<DbReport>
                {
                    Report(new("Muhasebe", 64 * gb, 18 * gb, 41, 850L << 20), 41, "NOTHING", true, Facts("Muhasebe", "FULL", now.AddHours(-7), now.AddMinutes(-40), now.AddDays(-3)), Data("Muhasebe", 64 * gb), Log("Muhasebe", 18 * gb)),
                    Report(new("ERP", 38 * gb, 30 * gb, 99.8, 420L << 20), 99.8, "LOG_BACKUP", false, Facts("ERP", "FULL", now.AddHours(-7), null, new DateTime(1900, 1, 1), true), Data("ERP", 38 * gb, 40 * gb), Log("ERP", 30 * gb, 30 * gb, 0, 0)),
                    Report(new("Satis", 12 * gb, 2 * gb, 12, 96L << 20), 12, "NOTHING", true, Facts("Satis", "SIMPLE", now.AddHours(-7), null, now.AddDays(-2)), Data("Satis", 12 * gb), Log("Satis", 2 * gb, -1, 0, 10)),
                    Report(new("Arsiv", 6 * gb, gb / 2, 3, -(20L << 20)), 3, "NOTHING", true, Facts("Arsiv", "SIMPLE", now.AddHours(-7), null, now.AddDays(-2)), Data("Arsiv", 6 * gb), Log("Arsiv", gb / 2)),
                    Report(new("Portal", gb, gb / 4, 55, null), 55, "NOTHING", true, Facts("Portal", "SIMPLE", now.AddHours(-7), null, now.AddDays(-2)), Data("Portal", gb), Log("Portal", gb / 4)),
                };
                DbReport? opened = null;
                var view = new WUI.FluentWindow { Width = 1040, Height = 760, Content = new ScrollViewer { Padding = new Thickness(24), Content = DbSizeView.Build(sample, animate: false, r => opened = r, () => { }) } };
                Shot(view, "veritabani-boyut.png", null, 900);
                var detail = new WUI.FluentWindow { Width = 1040, Height = 760, Content = new ScrollViewer { Padding = new Thickness(24), Content = DbSizeView.Detail(sample[1], animate: false, () => { }) } };
                Shot(detail, "veritabani-ayrinti.png", null, 900);
                Assert.Equal("+850 MB", DbSizeView.Signed(850L << 20));
                Assert.Equal("99,8", DbSizeView.Percent(99.8));
                Assert.StartsWith("−", DbSizeView.Signed(-5));
            }
            // Hata adımında kopyalama düğmesi bulunur; her adım sağ tıkla kopyalanır.
            File.AppendAllLines(RunLog.RunFile(detailRun), new[] { $"{DateTime.Now:yyyy-MM-dd} 02:10:03  [Satis.7z] HATA: Hedefe yazılamadı" });
            var failing = new JobDetailWindow(job) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = -6000, ShowInTaskbar = false };
            failing.Show();
            Pump(1500);
            var visuals = Tree(failing).ToList();
            Assert.Contains(visuals.OfType<WUI.Button>(), x => x.Content as string == "Hatayı kopyala");
            Assert.Contains(visuals.OfType<TextBlock>(), x => x.Text.Contains("Hedefe yazılamadı") && x.ContextMenu != null);
            Assert.Contains(visuals.OfType<TextBlock>(), x => x.Inlines.OfType<System.Windows.Documents.Run>().Any(r => r.Text == "Çözüm: "));
            failing.Close();
            Db.FinishRun(detailRun, "success", "2 öğe", 851_000_000);
        }
        {
            // Yan menüdeki gruba tıklamak işin sayfasını açar.
            var w = new MainWindow("admin") { WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = -6000, ShowInTaskbar = false };
            w.Show();
            Pump(1500);
            var folder = (WUI.NavigationViewItem)w.FindName("NavFolder");
            var group = folder.MenuItems.OfType<WUI.NavigationViewItem>().Single(i => (string)i.Tag == "Dosyalar");
            typeof(System.Windows.Controls.Primitives.ButtonBase).GetMethod("OnClick", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(group, null);
            Pump(1500);
            if (!Tree(w).OfType<FolderBackupPage>().Any()) Errors.Add("Gruba tıklayınca Klasör Yedekleme sayfası açılmadı");
            w.Close();
        }
        File.Delete(liveFile);
        Shot(new MainWindow("admin"), "pano-genel.png", () => { }, 3000);
        Page(typeof(ExplorerPage), "gezgin.png");
        foreach (var (name, type) in new[] { ("Sirket-Drive", "drive"), ("OneDrive", "onedrive"), ("Dropbox", "dropbox"), ("Kova", "s3") })
            TargetStore.Save(new TargetDefinition { Name = name, Type = type });
        Page(typeof(FolderSyncPage), "esitleme.png");
        Page(typeof(SqlBackupPage), "sql-yedek.png");
        Page(typeof(SqlSyncPage), "sql-esitleme.png");
        Page(typeof(LogPage), "gunluk.png");
        Page(typeof(HealthPage), "saglik.png");
        Problems.Capture("job", job.Id, job.Name, "[Satis.7z] HATA: gdrive: Hedefin depolama alanı dolu.");
        Problems.Capture("job", job.Id, job.Name, @"  uyarı: yedeklenemedi: D:\Sirket\Muhasebe\2026\acik-defter.xlsx : Dosya başka bir işlem tarafından kullanılıyor.");
        Problems.Capture("job", 2, "ERP Veritabanı", "HATA: Hedef bağlı değil: nas");
        Problems.Capture("job", 2, "ERP Veritabanı", "[Muhasebe_FULL] HATA: The transaction log for database 'Muhasebe' is full due to 'LOG_BACKUP' and the holdup lsn is (3977:89158:2).\nOne or more recovery units belonging to database 'Muhasebe' failed to generate a checkpoint. This is typically caused by lack of system resources such as disk or memory.");
        Page(typeof(ProblemsPage), "sorunlar.png");
        Problems.ResolveAll();
        Page(typeof(RestorePage), "geri-yukle.png");
        Page(typeof(RulesPage), "kurallar.png");
        Page(typeof(TargetsPage), "hedefler.png");
        Page(typeof(HistoryPage), "gecmis.png");
        Page(typeof(SettingsPage), "ayarlar.png");
        File.Delete(Path.Combine(ImgDir(), "ayarlar.png"));   // Yerel yol içerir, depoya konmaz.
        Page(typeof(AboutPage), "hakkinda.png");

        var targets = new List<Target> { new("gdrive", "drive"), new("nas", "alias") };
        void Tab(Job j, int index, string file)
        {
            var w = new JobEditorWindow(j, targets);
            Shot(w, file, () => ((TabControl)w.FindName("Tabs")).SelectedIndex = index, 900);
        }
        var fresh = new Job { Mode = "mirror", DatedOutput = "folder" };
        Tab(fresh, 0, "is-gonderim.png");
        Tab(job, 2, "is-sikistirma.png");
        var sqlEditor = new JobEditorWindow(new Job { Mode = "database", DbServer = "SQLAG-LISTENER", DbAll = false }, targets, "sql");
        var addDb = typeof(JobEditorWindow).GetMethod("AddDb", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        foreach (var (n, ag) in new[] { ("ERP", true), ("ERP_Arsiv", true), ("ERP_TicketDB", true), ("ERPKPI", true), ("Muhasebe", true), ("Personel", false), ("Raporlar", false), ("Stok", true), ("Uretim", true), ("Web", false) })
        {
            var role = n is "Uretim" ? "SECONDARY" : "PRIMARY";
            var sync = n is "ERPKPI" ? "SYNCHRONIZING" : "SYNCHRONIZED";
            var info = new DbInfo(n, "ONLINE", "FULL", ag, ag ? "AG_SQL" : null, ag ? role : null, ag ? sync : null, true);
            addDb.Invoke(sqlEditor, new object?[] { info.Name, n is "ERP" or "Stok", info });
        }
        Shot(sqlEditor, "is-veritabani.png", null, 900);
        Shot(new SyncEditorWindow(new Job { Mode = "sync", SyncKind = "sql", RemoteFolder = "SQL" }, targets), "esitleme-duzenle.png");
        Tab(job, 3, "is-hedef.png");
        Shot(new TargetEditorWindow(), "hedef.png");
        Shot(new ScanWindow(start: false), "tarama.png", null, 400);
        Shot(new RuleEditorWindow(new MoveRule()), "kural.png");
        Shot(new PromptWindow("Klasör oluştur", "Klasör yolu:", "Backup360"), "prompt.png", null, 400);
        File.Delete(Path.Combine(ImgDir(), "prompt.png"));
    }
}
