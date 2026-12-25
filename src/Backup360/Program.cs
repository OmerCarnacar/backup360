using System.Diagnostics;
using System.Reflection;
using System.Windows;
using Backup360.Core;
using Backup360.UI;

namespace Backup360;

public static class AppInfo
{
    public const string Author = "Ömer ÇARNAÇAR";
    public const string LinkedIn = "https://www.linkedin.com/in/omercarnacar/";
    public const string Twitter = "https://twitter.com/omer_carnacar";
    public const string GitHub = "https://github.com/OmerCarnacar";
    public const string Repository = "https://github.com/OmerCarnacar/backup360";
    public const string Releases = "https://github.com/OmerCarnacar/backup360/releases/latest";
    public const string Email = "omer.carnacar@outlook.com.tr";

    /// <summary>Derleme anı: yıl.ay.gün.saatdakika</summary>
    public static string Version =>
        typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0";

    /// <summary>Her derlemede üretilen benzersiz kod.</summary>
    public static string BuildCode =>
        typeof(AppInfo).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "BuildCode")?.Value ?? "";
}

public static class Launcher
{
    public static string EventName(string kind, long id) => $@"Local\Backup360-cancel-{kind}-{id}";

    /// <summary>İşler her zaman ayrı süreçte çalışır: pencere kapansa da iş sürer, pano canlı durumu izler.</summary>
    public static void Start(string kind, long id, bool full = false, bool replaceToday = false) =>
        Process.Start(ByUser(new ProcessStartInfo(AppPaths.ExePath, $"--run-{kind} {id}" + (full ? " " + FullArg : "") + (replaceToday ? " " + ReplaceArg : "")) { UseShellExecute = false, CreateNoWindow = true }));

    public const string FullArg = "--full", ReplaceArg = "--replace-today";

    public static void StartAudit(bool deep) =>
        Process.Start(ByUser(new ProcessStartInfo(AppPaths.ExePath, deep ? "--run-audit deep" : "--run-audit quick") { UseShellExecute = false, CreateNoWindow = true }));

    /// <summary>Çalışma günlüğü işi kimin başlattığını yazar.</summary>
    private static ProcessStartInfo ByUser(ProcessStartInfo psi, string who = "kullanici")
    {
        psi.Environment[RunLog.TriggerVariable] = who;
        return psi;
    }

    public static void StartGuard() =>
        Process.Start(new ProcessStartInfo(AppPaths.ExePath, "--run-guard") { UseShellExecute = false, CreateNoWindow = true });

    public static void StartGroup(string group)
    {
        var psi = ByUser(new ProcessStartInfo(AppPaths.ExePath) { UseShellExecute = false, CreateNoWindow = true });
        psi.ArgumentList.Add("--run-group");
        psi.ArgumentList.Add(group);
        Process.Start(psi);
    }

    /// <summary>
    /// Durdurma isteği dosyası. Olay nesnesi yalnızca aynı Windows oturumunda görünür; oturum kapalıyken çalışan
    /// görev ise başka oturumdadır. Dosya her oturumdan görülür.
    /// </summary>
    public static string StopFile(string kind, long id) => Path.Combine(LiveFiles.Dir, $"{kind}-{id}.stop");

    public static void Cancel(string kind, long id)
    {
        try { File.WriteAllText(StopFile(kind, id), DateTime.Now.ToString("O")); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (EventWaitHandle.TryOpenExisting(EventName(kind, id), out var ev))
            using (ev) ev.Set();
    }

    /// <summary>Durdurma dosyasını izler. Önceki çalışmadan kalmış istek silinir, bu çalışmayı durdurmaz.</summary>
    public static IDisposable WatchStop(string kind, long id, Action stop)
    {
        var file = StopFile(kind, id);
        try { File.Delete(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return new Timer(_ => { if (File.Exists(file)) stop(); }, null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    public static void Open(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
}

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length >= 3 && args[0] == "--alert")
        {
            // Oturum kapalıyken çalışan görevde ekran yoktur; görünmeyen pencere süreci sonsuza dek bekletirdi.
            // Uyarı zaten Sorunlar'a ve e-postaya gider.
            if (!Environment.UserInteractive) return 0;
            var what = args.Length == 4 && args[3] == "ransom" ? "Kaynak klasörlerde fidye yazılımı (şifreleme) belirtisi bulundu. Yedekleme durduruldu; sağlam yedeklere dokunulmadı. Bilgisayarı ağdan ayırıp kontrol edin."
                : args.Length == 4 ? "Hedefteki yedeklerde sorun bulundu." : $"{args[1]} işinin yedeği bozuk çıktı ve gönderilmedi.";
            MessageBox.Show($"{what}\n\n{args[2]}\n\nAyrıntı için Backup360 Yedek Sağlığı ve Geçmiş sayfalarına bakın.", "Backup360: YEDEK BOZUK",
                MessageBoxButton.OK, MessageBoxImage.Error, MessageBoxResult.OK, MessageBoxOptions.DefaultDesktopOnly);
            return 0;
        }

        Db.Init();
        // Penceresiz çalışmaların tamamı (yedek, taşıma, denetim, koruma) çekirdek sınırına uyar; arayüz süreci sınırlanmaz.
        if (args.Length > 0 && args[0].StartsWith("--run-", StringComparison.Ordinal)) CpuLimit.ApplyToThisProcess();
        if (args.Length >= 2 && long.TryParse(args[1], out var id))
        {
            if (args[0] == "--run-job") return Headless("job", id, args.Contains(Launcher.FullArg), args.Contains(Launcher.ReplaceArg));
            if (args[0] == "--run-rule") return Headless("rule", id);
            if (args[0] == "--run-plan") return Headless("plan", id);
        }
        if (args.Length == 2 && args[0] == "--run-group") return RunGroup(args[1]);
        if (args.Length == 2 && args[0] == "--run-audit") return RunAudit(args[1] == "deep");
        if (args.Length == 1 && args[0] == "--run-guard") return RunGuard();
        if (args.Length == 2 && args[0] == "--run-preflight") return RunPreflight(args[1] == "daily");
        if (args.Length == 1 && args[0] == "--run-expire") return RunExpire();

        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        ThemeService.Apply();
        app.DispatcherUnhandledException += (_, e) =>
        {
            new RunLog("Arayüz hatası", null).Write(e.Exception.ToString());
            MessageBox.Show(e.Exception.Message, "Backup360", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
        };

        if (args.Length == 1 && args[0] == "--reset-login")
        {
            if (MessageBox.Show("Tüm giriş hesapları silinecek; işler ve kurallar korunur. Devam edilsin mi?", "Backup360",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
                Auth.ResetLogins();
            return 0;
        }

        // Tek pencere: program açıkken yeniden başlatılırsa ikinci örnek açılmaz, açık olan öne gelir. Önceden her
        // başlatma yeni bir giriş penceresi ve ikinci bir arayüz açıyordu. Penceresiz çalışmalar (--run-*) etkilenmez.
        // "Local\" adı oturuma özeldir: sunucuda başka bir kullanıcının oturumundaki arayüz engellenmez.
        using var single = new Mutex(true, GuiMutex, out var first);
        // Program kendini yeniden başlatıyorsa (ayar yedeği geri yüklendi) eski pencerenin kapanması beklenir.
        if (!first && args.Length == 1 && args[0] == RestartArg)
        {
            try { first = single.WaitOne(TimeSpan.FromSeconds(30)); }
            catch (AbandonedMutexException) { first = true; }
        }
        if (!first)
        {
            AllowSetForegroundWindow(-1);
            if (EventWaitHandle.TryOpenExisting(GuiShowEvent, out var show)) using (show) show.Set();
            return 0;
        }
        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, GuiShowEvent);
        new Thread(() => { while (showEvent.WaitOne()) app.Dispatcher.BeginInvoke(BringToFront); }) { IsBackground = true, Name = "Tek pencere" }.Start();

        var login = new LoginWindow();
        if (login.ShowDialog() != true) return 0;
        MainWindow.ExitProcessOnClose = true;
        var main = new MainWindow(login.UserName);
        app.MainWindow = main;
        app.ShutdownMode = ShutdownMode.OnMainWindowClose;
        return app.Run(main);
    }

    public const string RestartArg = "--restart";
    private const string GuiMutex = @"Local\Backup360.Arayuz", GuiShowEvent = @"Local\Backup360.Arayuz.Goster";

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    /// <summary>Açık pencereyi (giriş, ana pencere ya da üstteki iletişim kutusu) öne getirir; simge durumundaysa açar.</summary>
    private static void BringToFront()
    {
        var windows = Application.Current.Windows.OfType<Window>().ToList();
        var window = windows.LastOrDefault(w => w.IsVisible) ?? Application.Current.MainWindow ?? windows.FirstOrDefault();
        if (window == null) return;
        if (!window.IsVisible) window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
        window.Topmost = true;
        window.Topmost = false;
        window.Focus();
    }

    /// <summary>Gruptaki işleri sırayla çalıştırır; biri hata verse de diğerleri devam eder.</summary>
    private static int RunGroup(string group)
    {
        var code = 0;
        foreach (var job in Db.Jobs().Where(j => string.Equals(j.Group, group, StringComparison.OrdinalIgnoreCase)))
            code = Math.Max(code, Headless("job", job.Id));
        return code;
    }

    /// <summary>Uyarı ayrı süreçte açılır: kullanıcı onaylayana kadar sonraki zamanlanmış yedekler engellenmez.</summary>
    private static int RunGuard()
    {
        // Bilgisayar kapalıyken saati geçen yedekler beklemeden alınır; çalışan iş kendi kilidiyle korunur.
        try
        {
            var now = DateTime.Now;
            var interrupted = TaskPlanner.Interrupted(now);
            var resumed = interrupted.Select(j => j.Id).ToHashSet();
            var failed = TaskPlanner.FailedToRetry(now);
            var retried = failed.Select(j => j.Id).ToHashSet();
            var ready = WorkHours.Ready(now);
            var postponed = ready.Select(j => j.Id).ToHashSet();
            foreach (var job in ready.Concat(interrupted).Concat(TaskPlanner.Overdue(now)).Concat(failed).DistinctBy(j => j.Id))
            {
                if (WorkHours.TryDefer(job, now)) continue;
                using (var log = new RunLog("Zamanlama", null))
                    log.Write(postponed.Contains(job.Id) ? $"Mesai bitti, ertelenen yedek başlatılıyor: {job.Name}"
                        : resumed.Contains(job.Id)
                        ? $"Yarıda kalan yedek kaldığı yerden sürdürülüyor: {job.Name}"
                        : retried.Contains(job.Id) ? $"Hiç yedek alamadan biten iş yeniden deneniyor: {job.Name}"
                        : $"Kaçırılan zamanlanmış yedek başlatılıyor: {job.Name}");
                var psi = new ProcessStartInfo(AppPaths.ExePath) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppPaths.BaseDir };
                psi.ArgumentList.Add("--run-job");
                psi.ArgumentList.Add(job.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
                psi.Environment[RunLog.TriggerVariable] = postponed.Contains(job.Id) ? "ertelenen" : retried.Contains(job.Id) ? "yeniden" : "telafi";
                Process.Start(psi)?.Dispose();
            }
            foreach (var plan in TaskPlanner.OverduePlans(now))
            {
                if (Plans.Blocks(plan, now) != null) continue;   // mesai bitince başlar
                using (var log = new RunLog("Zamanlama", null)) log.Write($"Kaçırılan görev planı başlatılıyor: {plan.Name}");
                var psi = new ProcessStartInfo(AppPaths.ExePath, $"--run-plan {plan.Id}") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppPaths.BaseDir };
                psi.Environment[RunLog.TriggerVariable] = "telafi";
                Process.Start(psi)?.Dispose();
            }
            if (WorkHours.EndOf(WorkHours.Load(), now) == null && TaskPlanner.AuditOverdue(DateTime.Now))
            {
                using (var log = new RunLog("Zamanlama", null)) log.Write("Kaçırılan yedek denetimi başlatılıyor");
                var psi = new ProcessStartInfo(AppPaths.ExePath) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppPaths.BaseDir };
                psi.ArgumentList.Add("--run-audit");
                psi.ArgumentList.Add(Db.GetSetting("audit_deep") == "1" ? "deep" : "quick");
                psi.Environment[RunLog.TriggerVariable] = "telafi";
                Process.Start(psi)?.Dispose();
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            using var log = new RunLog("Zamanlama", null);
            log.Write("HATA: Kaçırılan yedek başlatılamadı: " + RunLog.Describe(e));
        }

        WarnOverdue();
        WarnDisk();
        StartPreflight();
        try { ConfigBackup.RunIfDueAsync(DateTime.Now, CancellationToken.None).GetAwaiter().GetResult(); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            using var log = new RunLog("Zamanlama", null);
            log.Write("HATA: Ayar yedeği denetlenemedi: " + RunLog.Describe(e));
        }

        if (!RansomGuard.Enabled) return 0;
        GuardResult result;
        try { result = RansomGuard.MonitorAsync(CancellationToken.None).GetAwaiter().GetResult(); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            using var log = new RunLog("Zamanlama", null);
            log.Write("HATA: Fidye yazılımı denetimi yapılamadı: " + RunLog.Describe(e));
            return 1;
        }
        if (result.Alarm) Alert("Fidye yazılımı koruması", RansomGuard.Describe(result), "ransom");
        return result.Alarm ? 1 : 0;
    }

    /// <summary>Beklenen sürede başarılı yedek alamayan işleri bildirir (her iş için bir kez).</summary>
    private static void WarnOverdue()
    {
        try
        {
            foreach (var (job, message) in Freshness.Raise(DateTime.Now))
            {
                using (var log = new RunLog("Zamanlama", null)) log.Write($"Yedek gecikti: {job.Name}: {message}");
                Notifier.ReportOverdueAsync(job.Name, message, null).GetAwaiter().GetResult();
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            using var log = new RunLog("Zamanlama", null);
            log.Write("HATA: Yedek gecikme denetimi yapılamadı: " + RunLog.Describe(e));
        }
    }

    /// <summary>Yedeklerin yazıldığı disklerde yer azaldıysa bildirir (her disk için bir kez).</summary>
    private static void WarnDisk()
    {
        try
        {
            foreach (var issue in DiskSpace.Raise(Db.Jobs()).New)
            {
                using (var log = new RunLog("Zamanlama", null)) log.Write("Disk alanı: " + issue.Message);
                Notifier.ReportDiskAsync(issue, null).GetAwaiter().GetResult();
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            using var log = new RunLog("Zamanlama", null);
            log.Write("HATA: Disk alanı denetlenemedi: " + RunLog.Describe(e));
        }
    }

    /// <summary>Ön kontrol ayrı süreçtedir: yanıt vermeyen sunucu ya da kopuk ağ sürücüsü koruma görevini bekletmez.</summary>
    private static void StartPreflight()
    {
        try
        {
            var now = DateTime.Now;
            var daily = Preflight.DailyDue(now);
            if (!daily && !Preflight.RecheckDue(now)) return;
            Process.Start(new ProcessStartInfo(AppPaths.ExePath, "--run-preflight " + (daily ? "daily" : "again")) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppPaths.BaseDir })?.Dispose();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            using var log = new RunLog("Zamanlama", null);
            log.Write("HATA: Ön kontrol başlatılamadı: " + RunLog.Describe(e));
        }
    }

    /// <summary>Süresi geçen yedekleri siler (5 dakikada bir). Günlüğe yalnızca bir şey silindiğinde ya da silinemediğinde yazılır.</summary>
    private static int RunExpire()
    {
        using var gate = RunGate.TryEnter("expiry");
        if (gate == null) return 0;   // önceki tur sürüyor (yavaş ağ klasörü)
        var lines = new List<string>();
        try
        {
            Expiry.RunAsync(Db.Jobs(), Expiry.Running(), lines.Add, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            lines.Add("HATA: Süresi geçen yedekler silinemedi: " + RunLog.Describe(e));
        }
        if (lines.Count > 0)
            using (var log = new RunLog("Saklama", null))
                foreach (var line in lines) log.Write(line);
        return 0;
    }

    private static int RunPreflight(bool daily)
    {
        using var gate = RunGate.TryEnter("preflight");
        if (gate == null) return 0;
        try
        {
            var (result, mail) = Preflight.RunAsync(DateTime.Now, daily, CancellationToken.None).GetAwaiter().GetResult();
            if (daily || mail.Count > 0)
                using (var log = new RunLog("Zamanlama", null))
                    log.Write($"Ön kontrol: {result.Jobs.Count} iş denetlendi, {result.Issues.Count} sorun." + string.Concat(result.Issues.Select(i => $" [{i.JobName}] {i.Message}")));
            Notifier.ReportPreflightAsync(mail, null).GetAwaiter().GetResult();
            return result.Issues.Any(i => i.Level == Problems.Error) ? 1 : 0;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            using var log = new RunLog("Zamanlama", null);
            log.Write("HATA: Ön kontrol yapılamadı: " + RunLog.Describe(e));
            return 1;
        }
    }

    private static int RunAudit(bool deep)
    {
        // Zamanlanmış denetim mesaide başlamaz; çalışmadığı için mesai bitince koruma görevi onu kaçırılmış sayıp başlatır.
        if (!RunLog.ByUser && WorkHours.EndOf(WorkHours.Load(), DateTime.Now) is { } until)
        {
            using var log = new RunLog("Zamanlama", null);
            log.Write($"Yedek denetimi mesai koruması nedeniyle {until:HH\\:mm} sonrasına ertelendi.");
            return 0;
        }
        using var awake = KeepAwake.Begin();
        using var cts = new CancellationTokenSource();
        using var ev = new EventWaitHandle(false, EventResetMode.AutoReset, Launcher.EventName("audit", 0));
        // İş biterken gelen istek, kapatılmış iptal kaynağına denk gelebilir; süreç bu yüzden çökmemeli.
        void RequestStop() { try { cts.Cancel(); } catch (ObjectDisposedException) { } }
        ThreadPool.RegisterWaitForSingleObject(ev, (_, _) => RequestStop(), null, -1, true);
        using var poll = Launcher.WatchStop("audit", 0, RequestStop);   // zamanlanmış denetim başka oturumdadır, olay oraya ulaşmaz
        var outcome = BackupAudit.RunAsync(deep, null, cts.Token).GetAwaiter().GetResult();
        if (outcome.Status == "corrupt") Alert("Yedek denetimi", outcome.Detail, "stored");
        return outcome.Status is "success" or "skipped" ? 0 : 1;
    }

    private static void Alert(string name, string detail, string? kind = null)
    {
        var psi = new ProcessStartInfo(AppPaths.ExePath) { UseShellExecute = false };
        psi.ArgumentList.Add("--alert");
        psi.ArgumentList.Add(name);
        psi.ArgumentList.Add(detail.Length > 400 ? detail[..400] + "..." : detail);
        if (kind != null) psi.ArgumentList.Add(kind);
        Process.Start(psi);
    }

    private static int Headless(string kind, long id, bool full = false, bool replaceToday = false)
    {
        using var awake = KeepAwake.Begin();
        using var cts = new CancellationTokenSource();
        using var ev = new EventWaitHandle(false, EventResetMode.AutoReset, Launcher.EventName(kind, id));
        // İş biterken gelen istek, kapatılmış iptal kaynağına denk gelebilir; süreç bu yüzden çökmemeli.
        void RequestStop() { try { cts.Cancel(); } catch (ObjectDisposedException) { } }
        ThreadPool.RegisterWaitForSingleObject(ev, (_, _) => RequestStop(), null, -1, true);
        using var poll = Launcher.WatchStop(kind, id, RequestStop);
        using var forced = cts.Token.Register(() => ForceStopLater(kind, id));
        try
        {
            if (kind == "job")
            {
                var outcome = BackupRunner.RunAsync(id, null, cts.Token, full, replaceToday).GetAwaiter().GetResult();
                if (outcome.Status == "corrupt") Alert(Db.GetJob(id)?.Name ?? id.ToString(), outcome.Detail);
                if (outcome.Status == "ransomware") Alert(Db.GetJob(id)?.Name ?? id.ToString(), outcome.Detail, "ransom");
                return outcome.Status is "success" or "warning" or "skipped" or "deferred" ? 0 : 1;
            }
            if (kind == "plan") return PlanRunner.RunAsync(id, null, cts.Token).GetAwaiter().GetResult().Status is "success" or "warning" or "skipped" or "deferred" ? 0 : 1;
            return MoveEngine.RunAsync(id, null, cts.Token).GetAwaiter().GetResult().Failed == 0 ? 0 : 1;
        }
        catch (Exception e)
        {
            new RunLog("Beklenmeyen hata", null).Write(e.ToString());
            return 2;
        }
        finally { TryDelete(Launcher.StopFile(kind, id)); }
    }

    /// <summary>Durdurulan iş bu süre içinde bitmezse süreç zorla sonlandırılır.</summary>
    public static readonly TimeSpan ForceStopAfter = TimeSpan.FromSeconds(90);

    /// <summary>
    /// Ağ diskine yazma gibi bazı işlemler iptali dinlemez; disk yanıt vermezse iş "Durdur"a rağmen sürer. Süre
    /// dolunca çalışma kaydı durduruldu olarak kapatılır, araç süreçleri (7-Zip, WinRAR) ve bu süreç sonlandırılır.
    /// </summary>
    private static void ForceStopLater(string kind, long id) => new Thread(() =>
    {
        Thread.Sleep(ForceStopAfter);
        try
        {
            var note = $"Durdurma isteği {ForceStopAfter.TotalSeconds:0} saniyede tamamlanamadı; iş bir dosya ya da ağ işleminde takılı kaldığı için zorla sonlandırıldı.";
            Db.ForceCancelRuns(kind, id, note);
            new RunLog("Durdurma", null).Write($"{kind}-{id}: {note}");
            ResourceMonitor.KillChildren();
        }
        finally { Environment.Exit(3); }
    }) { IsBackground = true, Name = "Backup360 zorla durdurma" }.Start();

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
