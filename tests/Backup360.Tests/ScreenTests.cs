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

    /// <summary>Veritabanları sekmesi: Yenile sunucudan yeniden okur, açık ayrıntıyı kapatmaz.</summary>
    private static void RefreshKeepsTheView()
    {
        const string server = @"(localdb)\MSSQLLocalDB";
        string first = "b360_yenile_" + Guid.NewGuid().ToString("N")[..8], second = first + "_yeni";
        void Sql(string text)
        {
            using var c = new Microsoft.Data.SqlClient.SqlConnection($"Server={server};Integrated Security=true;TrustServerCertificate=true");
            c.Open();
            using var cmd = new Microsoft.Data.SqlClient.SqlCommand(text, c) { CommandTimeout = 60 };
            cmd.ExecuteNonQuery();
        }
        Sql($"CREATE DATABASE [{first}]");
        try
        {
            var w = new JobDetailWindow(new Job { Id = 9001, Name = "Yenile", Mode = "database", DbEngine = "mssql", DbServer = server, DbAll = true }, "Veritabanları")
                { WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = -6000, ShowInTaskbar = false };
            w.Show();
            RefreshBar Bar() => Tree(w).OfType<RefreshBar>().Single();
            List<string> Texts() => Tree(w).OfType<TextBlock>().Select(t => t.Text).ToList();
            void Wait(Func<bool> done) { for (var i = 0; i < 100 && !done(); i++) Pump(200); Assert.True(done(), "süre doldu"); }
            // Gerçek kullanımdaki gibi: düğmeye pencerenin kendi iş parçacığında basılır.
            void Click() => w.Dispatcher.Invoke(() => Tree(Bar()).OfType<WUI.Button>().Single().RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)));
            Wait(() => Tree(w).OfType<RefreshBar>().Any() && Bar().State.StartsWith("Son okuma"));
            Assert.Contains(first, Texts());
            Assert.DoesNotContain(second, Texts());

            Sql($"CREATE DATABASE [{second}]");
            Click();
            Assert.True(Bar().Busy);
            Assert.Contains(first, Texts());   // okuma sürerken bilgi ekranda kalır
            Wait(() => !Bar().Busy);
            Pump(200);
            Assert.StartsWith("Son okuma", Bar().State);
            Assert.Contains(second, Texts());
            Save(w, Path.Combine(Path.GetTempPath(), "b360-yenile.png"));

            // Ayrıntı açıkken yenilenirse ayrıntıda kalır.
            var card = Tree(w).OfType<Border>().First(b => b.Cursor == System.Windows.Input.Cursors.Hand && Tree(b).OfType<TextBlock>().Any(t => t.Text == first));
            card.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
            Pump(300);
            Assert.Contains("Dosyalar: boyut, üst sınır ve büyüme", Texts());
            Click();
            Wait(() => !Bar().Busy);
            Pump(200);
            Assert.Contains("Dosyalar: boyut, üst sınır ve büyüme", Texts());
            w.Close();
        }
        finally
        {
            Microsoft.Data.SqlClient.SqlConnection.ClearAllPools();
            foreach (var n in new[] { first, second }) Sql($"IF DB_ID('{n}') IS NOT NULL BEGIN ALTER DATABASE [{n}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{n}]; END");
        }
    }

    /// <summary>Görev planı tasarımcısı: kutular eklenir, oklar bağlanır, döngü reddedilir; süren planın durumu kutularda görünür.</summary>
    private static void Plans_()
    {
        var sync = Db.Jobs().FirstOrDefault(j => j.Mode == "sync") ?? new Job { Name = "Drive'a gönder", Mode = "sync", SyncKind = "folder", RemoteFolder = "Yedek" };
        if (sync.Id == 0) Db.Save(sync);
        var sql = Db.Jobs().First(j => j.Mode == "database");
        var plan = new Plan { Name = "Gece akışı", Schedule = new Schedule { Type = "daily", Time = "01:00" } };
        var w = new PlanWindow(plan);
        var a = w.Add(new PlanStep { Kind = "job", RefId = sql.Id });
        var b = w.Add(new PlanStep { Kind = "job", RefId = sync.Id });
        var c = w.Add(new PlanStep { Kind = "reorganize", RefId = sql.Id });
        var d = w.Add(new PlanStep { Kind = "mail" }, new System.Windows.Point(304, 156));
        Assert.Equal(2, w.Plan.Links.Count);   // arka arkaya eklenenler kendiliğinden bağlanır
        Assert.Null(w.Connect(a, d, "failure"));
        Assert.Contains("döngü", w.Connect(c, a));
        Assert.Equal(3, w.Plan.Links.Count);
        w.Apply();
        Db.Save(plan);
        w.Close();
        Core.Plans.SaveState(plan.Id, new()
        {
            [a.Key] = new("success", "27 öğe", "01:00:02", "01:34:10"), [b.Key] = new("running", "", "01:34:11", ""),
            [c.Key] = new("waiting", "", "", ""), [d.Key] = new("skipped", "Ok koşulu sağlanmadı", "", "01:34:10"),
        });
        // Farenin yaptığı: kutunun altındaki yeşil noktaya basılır, ok boşa bırakılırsa bağlanmaz, başka kutuya bırakılırsa bağlanır.
        var drag = new PlanWindow(plan) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = -6000, ShowInTaskbar = false };
        drag.Show();
        Pump(500);
        void Pull(PlanStep from, System.Windows.Point to)
        {
            var port = Tree(drag).OfType<System.Windows.Shapes.Ellipse>().Single(x => Canvas.GetLeft(x) == from.X + 117 && Canvas.GetTop(x) == from.Y + 64);
            port.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
            drag.Release(to);
        }
        Pull(b, new System.Windows.Point(900, 900));
        Assert.Equal(3, drag.Plan.Links.Count);
        Pull(b, new System.Windows.Point(d.X + 40, d.Y + 30));
        Assert.Contains(drag.Plan.Links, l => l.From == b.Key && l.To == d.Key && l.When == "success");
        Assert.Equal(3, plan.Links.Count);   // Kaydet'e basılmadan asıl plan değişmez
        drag.Close();
        Shot(new PlanWindow(plan), "gorev-plani.png");
        // İş penceresindeki "Başka işe bağla": ilk kutu işin kendisidir, tıklanan ikinci görev ona bağlanır.
        var linked = new Plan();
        var start = PlanWindow.StartingWith(linked, sql);
        var other = start.Add(new PlanStep { Kind = "job", RefId = sync.Id });
        Assert.Equal((sql.Id, other.Key), (start.Plan.Steps[0].RefId, start.Plan.Links.Single().To));
        start.Apply();
        Assert.Equal(sql.Name + " akışı", linked.Name);
        start.Close();
        Shot(PlanWindow.StartingWith(new Plan(), sql), "is-bagla.png");
        File.Move(Path.Combine(ImgDir(), "is-bagla.png"), Path.Combine(Path.GetTempPath(), "b360-is-bagla.png"), true);
        ThemeService.Set("light", ThemeService.AccentKey);
        Shot(new PlanWindow(plan), "gorev-plani-acik.png");
        File.Move(Path.Combine(ImgDir(), "gorev-plani-acik.png"), Path.Combine(Path.GetTempPath(), "b360-gorev-plani-acik.png"), true);
        ThemeService.Set("dark", ThemeService.AccentKey);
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
            for (var ago = 0; ago < 4; ago++) Db.RecordBackup("gdrive", "Backup360", $"{(job.Mode == "database" ? "Satis_FULL" : "Satis")}_{DateTime.Now.AddDays(-ago):yyyyMMdd}-020950.7z", job.Id, job.Name, 940_000_000 - ago * 12_000_000, "abc");
            Shot(new JobDetailWindow(job, "Pano"), "is-pano.png", null, 2500);
            Shot(new JobDetailWindow(job, "Adım adım"), "is-ayrinti.png", null, 1500);
            {
                var gb = 1L << 30;
                var rows = new List<SimRow>
                {
                    new("Kontrol", "Windows görevi", null, false, null, "Zamanında başlayacak.", "ok"),
                    new("Kontrol", "Veritabanı sunucusu", null, false, null, "Bağlanılıyor; yedekleme yetkisi ve yedek klasörü uygun.", "ok"),
                    new("Kontrol", @"Hedef Yerel: E:\YEDEK", null, false, null, "Yazılabiliyor.", "ok"),
                    new("Sil", "26.12.2026 yedekleri", 32 * gb, false, 152 * gb, "27 dosya, saklama süresi dolduğu için yeni yedekten önce silinir", "ok"),
                    new(Simulation.RoomStep, "ERP_FULL · 27.12.2026 01:00", 61 * gb, false, 213 * gb, "ERP_FULL SQL yedeği için yer yetmiyor (62 GB gerekli): en eski yedek silinir", "ok"),
                    new("Yedekle", "ERP_FULL", 62 * gb, false, 151 * gb, "SUNUCU1 sunucusundan · şu an 4 yedek, 246 GB · günde +210 MB", "ok"),
                    new("Yedekle", "Muhasebe_FULL", 23 * gb, false, 128 * gb, "SUNUCU1 sunucusundan", "ok"),
                    new("Yedekle", "Stok_FULL", 4 * gb, true, 124 * gb, "SUNUCU2 sunucusundan; daha önce yedeği yok, tahmin", "ok"),
                };
                Shot(new SimulationWindow(job, new SimResult(job.Name, DateTime.Today.AddDays(1).AddHours(1), "ok", "Yedek sığar. Engel bulunmadı.", rows,
                    new[] { new SimDisk(@"E:\", "hedef, geçici klasör, SQL Server yedek klasörü", 120 * gb, 41 * gb, "ERP_FULL arşivlenirken", 124 * gb) }, 3, 89 * gb, 4164, new[] { new SimUsage(@"E:\YEDEK", 81, 280 * gb, 84, 276 * gb, 300L << 20) })), "simulasyon.png", null, 1200);
            }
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
                // Elle başlatma sorusu: ilk seçim önceki davranış; sorulmayan seçenek görünmez.
                var daily = new Job { Name = "Projeler", Mode = "dated", Differential = true };
                var ran = new RunRecord(1, "job", 1, "Projeler", "2026-12-23 15:31:02", null, "success", "", 1203807918);
                var (ask, answer) = Ui.RunQuestion(daily, ran);
                Assert.Equal((false, false), answer());
                Shot(new WUI.FluentWindow { Width = 540, Height = 360, Content = new Border { Padding = new Thickness(24), Child = ask } }, "baslatma-sorusu.png", () =>
                {
                    Tree(ask).OfType<RadioButton>().Last().IsChecked = true;
                    Tree(ask).OfType<CheckBox>().Single().IsChecked = true;
                }, 600);
                Assert.Equal((true, true), answer());
                Assert.Empty(((StackPanel)Ui.RunQuestion(new Job { Name = "Arsiv" }, ran).Content).Children.OfType<RadioButton>());
                Assert.Empty(((StackPanel)Ui.RunQuestion(daily, null).Content).Children.OfType<CheckBox>());
                var view = new WUI.FluentWindow { Width = 1040, Height = 760, Content = new ScrollViewer { Padding = new Thickness(24), Content = DbSizeView.Build(sample, animate: false, r => opened = r, () => { }) } };
                Shot(view, "veritabani-boyut.png", null, 900);
                var commandScroll = new ScrollViewer { Padding = new Thickness(24), Content = DbSizeView.Build(sample, animate: false, r => opened = r, () => { }) };
                commandScroll.Loaded += (_, _) => commandScroll.ScrollToVerticalOffset(620);
                Shot(new WUI.FluentWindow { Width = 1040, Height = 760, Content = commandScroll }, "veritabani-komutlar.png", null, 900);
                RefreshKeepsTheView();
                var detail = new WUI.FluentWindow { Width = 1040, Height = 760, Content = new ScrollViewer { Padding = new Thickness(24), Content = DbSizeView.Detail(sample[1], animate: false, () => { }) } };
                Shot(detail, "veritabani-ayrinti.png", null, 900);
                // Yedekleme planı önerisi: tam + fark + log.
                var nightly = new Job { Id = 9, Name = "Gece SQL", Mode = "database", DbEngine = "mssql", DbServer = "srv", DbAll = true, DbType = "full", DbCopyOnly = true, DbRestoreTest = true, Keep = 7, KeepDays = 3, Targets = new() { "gdrive" }, Schedule = new Schedule { Type = "daily", Time = "01:00" } };
                var proposal = BackupPlanner.Build(nightly, sample);
                Assert.Equal((9L, "full", false, "weekly", "Sunday", "01:00", 2, 0), (proposal.Full.Id, proposal.Full.DbType, proposal.Full.DbCopyOnly, proposal.Full.Schedule.Type, proposal.Full.Schedule.Days, proposal.Full.Schedule.Time, proposal.Full.Keep, proposal.Full.KeepDays));
                Assert.Equal((0L, "Gece SQL Fark", "diff", false, false, BackupPlanner.DiffDays, 7), (proposal.Diff!.Id, proposal.Diff.Name, proposal.Diff.DbType, proposal.Diff.DbCopyOnly, proposal.Diff.DbRestoreTest, proposal.Diff.Schedule.Days, proposal.Diff.KeepDays));
                Assert.Equal((0L, "Gece SQL Log", "log", false, "minutes", 15), (proposal.Log!.Id, proposal.Log.Name, proposal.Log.DbType, proposal.Log.DbAll, proposal.Log.Schedule.Type, proposal.Log.Schedule.Interval));
                // Log yedeği yalnızca tam kurtarma modundaki veritabanları için önerilir.
                Assert.Equal(sample.Where(r => r.Facts?.Recovery == "FULL").Select(r => r.Size.Name).OrderBy(n => n), proposal.Log.DbNames.OrderBy(n => n));
                Assert.Contains(proposal.Advice, x => x.Database == "Satis" && !x.Log && x.Diff && x.Reason.Contains("SIMPLE"));
                Assert.Equal(("full", true, "daily", 7), (nightly.DbType, nightly.DbCopyOnly, nightly.Schedule.Type, nightly.Keep));   // mevcut iş değişmez
                Assert.Equal("preferred", proposal.Full.DbAgPolicy);
                // Always On: tam ve fark birincilde alınır.
                var agSample = sample.Select(r => r with { Facts = r.Facts! with { InAg = true } }).ToList();
                var agPlan = BackupPlanner.Build(nightly, agSample);
                Assert.Equal(("current", "current", "preferred"), (agPlan.Full.DbAgPolicy, agPlan.Diff!.DbAgPolicy, agPlan.Log!.DbAgPolicy));
                Assert.Contains(agPlan.Notes, n => n.Contains("birincil replikada"));
                // SIMPLE moddaki tek veritabanı: log işi önerilmez.
                Assert.Null(BackupPlanner.Build(nightly, sample.Where(r => r.Facts?.Recovery == "SIMPLE").ToList()).Log);
                var asked = new List<string>();
                var planView = new WUI.FluentWindow { Width = 1040, Height = 760, Content = new ScrollViewer { Padding = new Thickness(24), Content = BackupPlanView.Build(agPlan, () => { }, k => { asked.Add(k); return Task.FromResult(false); }) } };
                Shot(planView, "veritabani-plan.png", null, 900);
                // Pano kartları: Always On ve veritabanı anlık durumu.
                var commit = now.AddSeconds(-2);
                var snapshot = new AgSnapshot("SRV1",
                    new() { new("AG_ANA", "SRV1", "PARTIALLY_HEALTHY") },
                    new()
                    {
                        new("AG_ANA", "SRV1", "PRIMARY", "CONNECTED", "HEALTHY", "SYNCHRONOUS_COMMIT", "AUTOMATIC"),
                        new("AG_ANA", "SRV2", "SECONDARY", "CONNECTED", "HEALTHY", "SYNCHRONOUS_COMMIT", "AUTOMATIC"),
                        new("AG_ANA", "SRV3", "SECONDARY", "CONNECTED", "PARTIALLY_HEALTHY", "ASYNCHRONOUS_COMMIT", "MANUAL"),
                    },
                    new()
                    {
                        new("AG_ANA", "SRV1", "Muhasebe", "SYNCHRONIZED", "HEALTHY", 0, 0, commit, false, null),
                        new("AG_ANA", "SRV1", "ERP", "SYNCHRONIZED", "HEALTHY", 0, 0, commit, false, null),
                        new("AG_ANA", "SRV2", "Muhasebe", "SYNCHRONIZED", "HEALTHY", 0, 0, commit, false, null),
                        new("AG_ANA", "SRV2", "ERP", "SYNCHRONIZED", "HEALTHY", 0, 0, commit, false, null),
                        new("AG_ANA", "SRV3", "Muhasebe", "SYNCHRONIZING", "HEALTHY", 2048, 4096, commit.AddMinutes(-12), false, null),
                        new("AG_ANA", "SRV3", "ERP", "NOT SYNCHRONIZING", "NOT_HEALTHY", 0, 0, commit.AddMinutes(-40), true, "SUSPEND_FROM_USER"),
                    });
                var replicaRows = ServerStatusView.ReplicaRows(snapshot, AgHealth.Evaluate(snapshot));
                Assert.Equal(new[] { "SRV1", "SRV2", "SRV3" }, replicaRows.Select(r => r.Replica));
                Assert.Equal("Birincil · senkron · 2/2 veritabanı eşit", replicaRows[0].Detail);
                Assert.Equal("İkincil · senkron · 2/2 veritabanı eşit", replicaRows[1].Detail);
                Assert.Equal("İkincil · asenkron · 1/2 veritabanı eşit · 1 askıda · gecikme 40 dk · kuyruk 6,0 MB", replicaRows[2].Detail);
                Assert.Equal((Fmt.Success, Fmt.Danger), (replicaRows[0].Brush, replicaRows[2].Brush));
                var links = ServerStatusView.Links(snapshot, AgHealth.Evaluate(snapshot));
                Assert.Equal(new[] { ("SRV1", "SRV2", "senkron · eşit", true), ("SRV1", "SRV3", "asenkron · 1 veritabanında akış durdu · gecikme 40 dk", true) },
                    links.Select(l => (l.From, l.To, l.Label, l.Flowing)));
                Assert.Equal((Fmt.Success, Fmt.Danger), (links[0].Brush, links[1].Brush));
                var down = snapshot with { Replicas = snapshot.Replicas.Select(r => r.Replica == "SRV2" ? r with { Connected = "DISCONNECTED" } : r).ToList() };
                var cut = ServerStatusView.Links(down, AgHealth.Evaluate(down))[0];
                Assert.Equal(("senkron · BAĞLI DEĞİL", false), (cut.Label, cut.Flowing));
                Assert.Equal(new[] { ("ERP", "SRV2: eşit · SRV3: askıda, 40 dk geride"), ("Muhasebe", "SRV2: eşit · SRV3: eşitleniyor, 12 dk geride") },
                    ServerStatusView.DatabaseStates(snapshot, "AG_ANA").Select(d => (d.Database, d.State)));
                // İş çizelgesi: bugünün zaman çizgisi.
                var noon = DateTime.Today.AddHours(12);
                RunRecord Ran(long id, string status, DateTime start, DateTime? end, long bytes) => new(id, "job", 1, "x", start.ToString("yyyy-MM-dd HH:mm:ss"), end?.ToString("yyyy-MM-dd HH:mm:ss"), status, "", bytes);
                var night = new List<RunRecord> { Ran(1, "success", noon.AddHours(-13), noon.AddHours(-6), 50 * gb), Ran(2, "skipped", noon.AddHours(-2), noon.AddHours(-2), 0), Ran(3, "success", noon.AddDays(-2), noon.AddDays(-2).AddHours(1), gb) };
                var bars = JobTimelineView.Bars(night, noon);
                var bar = Assert.Single(bars);   // dünden süren çalışma 00:00'dan çizilir; atlanan ve eski çalışmalar çizilmez
                Assert.Equal((0d, 0.25, "success"), (bar.Start, bar.End, bar.Status));
                Assert.Equal(0.5, Assert.Single(JobTimelineView.Bars(new[] { Ran(4, "running", noon.AddHours(-1), null, 0) }, noon)).End);
                var timeline = JobTimelineView.Build(new List<TimelineRow>
                {
                    new("Gece SQL Yedeği", night, noon.AddHours(13)),
                    new("Log Yedeği", Enumerable.Range(0, 12).Select(h => Ran(10 + h, h == 7 ? "failed" : "success", noon.AddHours(-12 + h), noon.AddHours(-12 + h).AddMinutes(6), gb / 10)).ToList(), noon.AddMinutes(15)),
                    new("Proje Klasörleri", new[] { Ran(30, "running", noon.AddMinutes(-40), null, 0), Ran(31, "warning", noon.AddHours(-4), noon.AddHours(-3.5), 2 * gb) }, noon.AddHours(4)),
                    new("Arşiv (elle)", new List<RunRecord>(), null),
                }, noon);
                Shot(new WUI.FluentWindow { Width = 1200, Height = 300, Content = new ScrollViewer { Padding = new Thickness(24), Content = timeline } }, "pano-cizelge.png", null, 900);
                var clicks = 0;
                var cards = new StackPanel();
                cards.Children.Add(ServerStatusView.Build(new ServerStatus("SRV1", snapshot, sample, null, now), () => clicks++, () => clicks += 10, animate: false));
                cards.Children.Add(ServerStatusView.Build(new ServerStatus("SRV9", null, null, "Sunucuya bağlanılamadı.", now)));
                var board = new WUI.FluentWindow { Width = 1200, Height = 540, Content = new ScrollViewer { Padding = new Thickness(24), Content = cards } };
                Shot(board, "pano-sunucu.png", null, 900);
                Assert.Equal("+850 MB", DbSizeView.Signed(850L << 20));
                Assert.Equal("99,8", DbSizeView.Percent(99.8));
                Assert.StartsWith("−", DbSizeView.Signed(-5));
            }
            // Hata adımında kopyalama düğmesi bulunur; her adım sağ tıkla kopyalanır.
            File.AppendAllLines(RunLog.RunFile(detailRun), new[] { $"{DateTime.Now:yyyy-MM-dd} 02:10:03  [Satis.7z] HATA: Hedefe yazılamadı" });
            var failing = new JobDetailWindow(job, "Adım adım") { WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = -6000, ShowInTaskbar = false };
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
        // Antrasit tema: zemin ve metin renkleri tema sözlüğünün üzerine yazılır, başka temaya geçince geri gelir.
        ThemeService.Set("antrasit", ThemeService.AccentKey);
        if (Application.Current.TryFindResource("ApplicationBackgroundBrush") is not SolidColorBrush { Color: var bg } || bg != ThemeService.AntrasitBackground)
            Errors.Add("Antrasit temada zemin rengi uygulanmadı");
        if (Application.Current.TryFindResource("TextFillColorPrimaryBrush") is not SolidColorBrush { Color: var ink } || ink != ThemeService.AntrasitText)
            Errors.Add("Antrasit temada metin rengi uygulanmadı");
        Shot(new MainWindow("admin"), "pano-antrasit.png", () => { }, 3000);
        ThemeService.Set("dark", ThemeService.AccentKey);
        if (Application.Current.TryFindResource("ApplicationBackgroundBrush") is SolidColorBrush { Color: var back } && back == ThemeService.AntrasitBackground)
            Errors.Add("Koyu temaya dönünce antrasit zemin kaldı");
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
        Plans_();
        Page(typeof(PlansPage), "gorev-planlari.png");
        var projects = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "b360-icindekiler")).FullName;
        foreach (var n in new[] { "ERP", "Muhasebe", "Satis", "Stok", "Web" }) Directory.CreateDirectory(Path.Combine(projects, n));
        File.WriteAllText(Path.Combine(projects, "notlar.txt"), "x");
        Shot(new ItemPickerWindow(new[] { projects }, new[] { "Web" }, new[] { "notlar.txt", "Muhasebe", "ERP" }, eachFile: true), "is-icindekiler.png", null, 600);
        Directory.Delete(projects, true);
        var day = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "b360-esitleme", "2026-12-21")).FullName;
        foreach (var n in new[] { "ERP_FULL", "Muhasebe_FULL", "Satis_FULL", "Stok_FULL" }) File.WriteAllText(Path.Combine(day, n + "_20261221-010000.7z"), n);
        Shot(ItemPickerWindow.ForSync(new[] { day }, new[] { "Stok_FULL.7z" }, new[] { "Satis_FULL.7z" }), "esitleme-icindekiler.png", null, 600);
        Directory.Delete(Path.GetDirectoryName(day)!, true);
        Shot(new PromptWindow("Klasör oluştur", "Klasör yolu:", "Backup360"), "prompt.png", null, 400);
        File.Delete(Path.Combine(ImgDir(), "prompt.png"));
    }
}
