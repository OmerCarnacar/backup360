using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Backup360.Core;
using Xunit;

namespace Backup360.Tests;

/// <summary>Değiştirilemez yedek (S3 Object Lock) ve yedek gecikti alarmı.</summary>
public class ProtectionTests
{
    /// <summary>Gelen istekleri kaydeden en küçük S3 sunucusu. Object Lock yapılandırması istenince <paramref name="lockEnabled"/> döner.</summary>
    private sealed class FakeS3 : IDisposable
    {
        private readonly HttpListener _listener = new();
        public readonly ConcurrentQueue<(string Method, string Path, Dictionary<string, string> Headers)> Requests = new();
        public string Endpoint { get; }

        public FakeS3(bool lockEnabled)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Endpoint = $"http://localhost:{port}";
            _listener.Prefixes.Add(Endpoint + "/");
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext c;
                    try { c = await _listener.GetContextAsync(); } catch { return; }
                    var headers = c.Request.Headers.AllKeys.Where(k => k != null).ToDictionary(k => k!.ToLowerInvariant(), k => c.Request.Headers[k]!);
                    await c.Request.InputStream.CopyToAsync(Stream.Null);
                    Requests.Enqueue((c.Request.HttpMethod, c.Request.Url!.PathAndQuery, headers));
                    var body = "";
                    if (c.Request.HttpMethod == "GET" && c.Request.Url.Query.Contains("object-lock"))
                    {
                        if (lockEnabled) body = "<ObjectLockConfiguration xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\"><ObjectLockEnabled>Enabled</ObjectLockEnabled></ObjectLockConfiguration>";
                        else
                        {
                            c.Response.StatusCode = 404;
                            body = "<Error><Code>ObjectLockConfigurationNotFoundError</Code><Message>Object Lock configuration does not exist for this bucket</Message></Error>";
                        }
                    }
                    else c.Response.Headers["ETag"] = "\"0123456789abcdef0123456789abcdef\"";
                    var bytes = Encoding.UTF8.GetBytes(body);
                    c.Response.ContentType = "application/xml";
                    c.Response.ContentLength64 = bytes.Length;
                    await c.Response.OutputStream.WriteAsync(bytes);
                    c.Response.Close();
                }
            });
        }

        public void Dispose() { _listener.Stop(); _listener.Close(); }
    }

    private static S3Remote Remote(FakeS3 server, int lockDays, string mode = TargetDefinition.LockGovernance) =>
        new(new TargetDefinition { Name = "kova", Type = "s3", AccessKey = "AK", SecretKey = "SK", Endpoint = server.Endpoint, Path = "kova", LockDays = lockDays, LockMode = mode });

    private static Dictionary<string, string> LastPut(FakeS3 server) => server.Requests.Last(r => r.Method == "PUT").Headers;

    [Fact]
    public async Task Locked_s3_target_uploads_backups_as_immutable_until_the_retention_date()
    {
        using var s = new Sandbox();
        var file = Path.Combine(s.Root, "yedek.7z");
        File.WriteAllBytes(file, new byte[2048]);
        using var server = new FakeS3(lockEnabled: true);

        var before = DateTime.UtcNow;
        await Remote(server, 30, TargetDefinition.LockCompliance).UploadAsync(file, "Proje/yedek.7z", null, default);
        var put = LastPut(server);
        Assert.Equal("COMPLIANCE", put["x-amz-object-lock-mode"]);
        var until = DateTime.Parse(put["x-amz-object-lock-retain-until-date"], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
        Assert.InRange(until, before.AddDays(30).AddMinutes(-1), DateTime.UtcNow.AddDays(30).AddMinutes(1));
        // Kilitli yüklemede S3 sağlama toplamı ister.
        Assert.Contains(put, h => h.Key.StartsWith("x-amz-checksum-crc32", StringComparison.Ordinal) || (h.Key is "x-amz-trailer" or "x-amz-sdk-checksum-algorithm" && h.Value.Contains("crc32", StringComparison.OrdinalIgnoreCase)));

        await Remote(server, 7).UploadAsync(file, "Proje/yedek2.7z", null, default);
        Assert.Equal("GOVERNANCE", LastPut(server)["x-amz-object-lock-mode"]);

        // Bağlantı testinin geçici dosyası kilitlenmez; kilit kapalı hedefte de başlık gönderilmez.
        await Remote(server, 30).UploadAsync(file, Cloud.TestFolder + "/test.bin", null, default);
        Assert.DoesNotContain("x-amz-object-lock-mode", LastPut(server).Keys);
        await Remote(server, 0).UploadAsync(file, "Proje/yedek3.7z", null, default);
        Assert.DoesNotContain("x-amz-object-lock-mode", LastPut(server).Keys);
    }

    [Fact]
    public async Task Lock_on_a_bucket_without_object_lock_is_reported_clearly()
    {
        using (var on = new FakeS3(lockEnabled: true)) await Remote(on, 30).CheckAsync(default);
        using var off = new FakeS3(lockEnabled: false);
        var e = await Assert.ThrowsAsync<IOException>(() => Remote(off, 30).CheckAsync(default));
        Assert.Equal(Cloud.LockNotEnabled, e.Message);
        // Kilit istenmeyen hedefte bucket ayarı sorulmaz.
        var before = off.Requests.Count;
        await Remote(off, 0).CheckAsync(default);
        Assert.Equal(before, off.Requests.Count);
        Assert.Equal(Cloud.LockNotEnabled, Cloud.Explain("InvalidRequest: Bucket is missing Object Lock Configuration"));
    }

    [Fact]
    public void Lock_settings_are_validated()
    {
        var d = new TargetDefinition { Name = "kova", Type = "s3", AccessKey = "AK", SecretKey = "SK", Path = "kova", LockDays = 30 };
        d.Validate();
        d.LockDays = -1;
        Assert.Throws<ArgumentException>(d.Validate);
        d.LockDays = TargetDefinition.MaxLockDays + 1;
        Assert.Throws<ArgumentException>(d.Validate);
        d.LockDays = 30;
        d.LockMode = "baska";
        Assert.Throws<ArgumentException>(d.Validate);
    }

    [Fact]
    public void Alarm_limit_follows_the_schedule_unless_set()
    {
        Job J(string type, int interval = 1, string days = "", int alert = 0) =>
            new() { Name = "J", AlertHours = alert, Schedule = new Schedule { Type = type, Interval = interval, Time = "16:00", Days = days } };
        Assert.Equal(TimeSpan.FromHours(30), Freshness.Limit(J("daily")));
        Assert.Equal(TimeSpan.FromHours(3), Freshness.Limit(J("hourly")));
        Assert.Equal(TimeSpan.FromMinutes(135), Freshness.Limit(J("minutes", 15)));
        // Hafta içi her gün: en uzun ara Cuma'dan Pazartesi'ye üç gün.
        Assert.Equal(TimeSpan.FromHours(90), Freshness.Limit(J("weekly", days: "Monday,Tuesday,Wednesday,Thursday,Friday")));
        Assert.Equal(TimeSpan.FromDays(7) + TimeSpan.FromHours(42), Freshness.Limit(J("weekly", days: "Sunday")));
        Assert.Null(Freshness.Limit(J("manual")));
        Assert.Equal(TimeSpan.FromHours(5), Freshness.Limit(J("manual", alert: 5)));
        Assert.Null(Freshness.Limit(J("daily", alert: -1)));

        // Çalışma aralığından kısa süre her gün yanlış alarm verir: kaydederken uyarılır.
        Assert.Contains("24 saatte bir", Freshness.TooShort(J("daily", alert: 2)));
        Assert.Contains("30 saat", Freshness.TooShort(J("daily", alert: 2)));
        Assert.NotNull(Freshness.TooShort(J("weekly", alert: 30, days: "Sunday")));
        Assert.Null(Freshness.TooShort(J("daily", alert: 24)));
        Assert.Null(Freshness.TooShort(J("minutes", 15, alert: 1)));
        Assert.Null(Freshness.TooShort(J("daily")));
        Assert.Null(Freshness.TooShort(J("daily", alert: -1)));
        Assert.Null(Freshness.TooShort(J("manual", alert: 2)));
    }

    [Fact]
    public void Overdue_backup_raises_one_alarm_that_only_a_good_run_closes()
    {
        using var s = new Sandbox();
        var job = new Job { Name = "Gunluk", Mode = "archive", Sources = new() { s.Tree("V") }, Formats = new() { "zip" }, Targets = new() { "gdrive" }, Schedule = new Schedule { Type = "daily", Time = "16:00" } };
        Db.Save(job);
        var now = new DateTime(2026, 12, 7, 9, 0, 0);
        long Run(DateTime started, string status)
        {
            var id = Db.StartRun("job", job.Id, job.Name);
            Db.FinishRun(id, status, "", 0);
            Db.Exec("UPDATE runs SET started=$s WHERE id=$i", ("$s", started.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)), ("$i", id));
            return id;
        }
        List<Problem> Alarms() => Problems.List(0, true).Where(p => p.Item == Freshness.Item).ToList();

        // Dün 16:00 yedeği alındı: 17 saat, sınır 30 saat.
        Run(now.AddHours(-17), "success");
        Assert.Empty(Freshness.Raise(now));

        // Son başarılı yedek 41 saat önce: alarm bir kez açılır, sonraki denetimler yinelemez.
        Db.Exec("DELETE FROM runs");
        Run(now.AddHours(-41), "success");
        Run(now.AddHours(-17), "failed");
        var raised = Assert.Single(Freshness.Raise(now));
        Assert.Contains("41 saat önce", raised.Message);
        Assert.Empty(Freshness.Raise(now.AddMinutes(15)));
        Assert.Single(Alarms());
        Assert.Equal(Problems.GoRetry, Problems.Advice(Alarms()[0].Message).Go);

        // Yeniden hatalı biten çalışma alarmı kapatmaz; başarılı biten kapatır.
        var later = DateTime.Now.AddMinutes(1);
        Problems.Capture("job", job.Id, job.Name, "Bitti: failed", later);
        Assert.Single(Alarms());
        Problems.Capture("job", job.Id, job.Name, "Bitti: warning", later);
        Assert.Empty(Alarms());

        // Hiç başarılı yedeği olmayan iş, zamanlamasının kaydedildiği andan sayılır.
        Db.Exec("DELETE FROM runs");
        Db.SetSetting(TaskPlanner.SinceKey(TaskPlanner.JobTask(job.Id)), now.AddDays(-3).ToString("o", CultureInfo.InvariantCulture));
        Assert.Contains("Hiç başarılı yedek alınmadı", Assert.Single(Freshness.Raise(now)).Message);

        // Alarmı kapatılan iş bildirilmez.
        Db.Exec("UPDATE problems SET resolved='x'");
        job.AlertHours = -1;
        Db.Save(job);
        Assert.Empty(Freshness.Raise(now));
    }

    [Fact]
    public void Compliance_board_scores_each_job_against_3_2_1_1_0()
    {
        using var s = new Sandbox();
        var source = s.Tree("Kaynak");
        var local = Path.Combine(s.Root, "yerel");
        var job = new Job { Name = "Tek", Mode = "archive", Sources = new() { source }, Formats = new() { "7z" }, Targets = new() { local } };
        Db.Save(job);

        // Yalnızca aynı diskte bir kopya: 2 kopya, tek ortam, dışarıda ve değiştirilemez kopya yok, doğrulanmamış.
        var row = Assert.Single(Compliance.Evaluate(DateTime.Now));
        Assert.Equal((2, 1, false, false, false, false, 0), (row.Copies, row.Media, row.Offsite, row.Immutable, row.Verified, row.Encrypted, row.Score));
        Assert.Equal(5, row.Advice.Count);

        // NAS + kilitli S3 + son denetimde sağlam yedek: tüm kurallar karşılanır.
        TargetStore.Save(new TargetDefinition { Name = "kilitli", Type = "s3", Auth = "token", AccessKey = "AK", SecretKey = "SK", Path = "kova", LockDays = 30 });
        job.Targets = new() { local, @"\\nas\yedek", "kilitli" };
        job.PasswordEnc = Secrets.Protect("arsiv-parolasi");
        Db.Save(job);
        Db.RecordBackup("kilitli", "Yedek", "Kaynak_20261207-090000.7z", job.Id, job.Name, 10, "");
        Db.UpdateBackupCheck(Db.BackupFiles().Single(), BackupAudit.Ok, "");
        row = Assert.Single(Compliance.Evaluate(DateTime.Now));
        Assert.Equal((4, 3, true, true, true, true, 5), (row.Copies, row.Media, row.Offsite, row.Immutable, row.Verified, row.Encrypted, row.Score));
        Assert.Empty(row.Advice);

        // 35 günden eski doğrulama ya da eksik yedek "0 hata" kuralını bozar.
        Assert.False(Assert.Single(Compliance.Evaluate(DateTime.Now.AddDays(40))).Verified);
        Db.UpdateBackupCheck(Db.BackupFiles().Single(), BackupAudit.Missing, "");
        Assert.False(Assert.Single(Compliance.Evaluate(DateTime.Now)).Verified);

        // Kilitsiz S3 dışarıdadır ama değiştirilemez değildir; eşitleme işleri panoda yer almaz.
        TargetStore.Save(new TargetDefinition { Name = "kilitli", Type = "s3", Auth = "token", AccessKey = "AK", SecretKey = "SK", Path = "kova" });
        row = Assert.Single(Compliance.Evaluate(DateTime.Now));
        Assert.True(row.Offsite);
        Assert.False(row.Immutable);
        Db.Save(new Job { Name = "Esitleme", Mode = "sync", Sources = new() { source }, Targets = new() { local } });
        Assert.Single(Compliance.Evaluate(DateTime.Now));
    }

    [Fact]
    public void Settings_backup_carries_jobs_targets_and_passwords_under_the_recovery_password()
    {
        using var s = new Sandbox();
        var job = new Job { Name = "Muhasebe", Mode = "archive", Sources = new() { s.Tree("V") }, Formats = new() { "7z" }, Targets = new() { "gdrive" },
            PasswordEnc = Secrets.Protect("arsiv-parolasi-123"), DbPasswordEnc = Secrets.Protect("sql-parolasi") };
        Db.Save(job);
        TargetStore.Save(new TargetDefinition { Name = "kova", Type = "s3", Auth = "token", AccessKey = "AK", SecretKey = "gizli-anahtar-456", Path = "kova", LockDays = 30 });
        Notifier.Save(new SmtpSettings { Host = "smtp.ornek", PasswordEnc = Secrets.Protect("posta-parolasi") });
        Db.SetSetting(TaskPlanner.SinceKey(TaskPlanner.JobTask(job.Id)), "2026-01-01T00:00:00.0000000");

        var outDir = Directory.CreateDirectory(Path.Combine(s.Root, "ayar")).FullName;
        Assert.Throws<ArgumentException>(() => ConfigBackup.Export("kisa", outDir, DateTime.Now));
        var file = ConfigBackup.Export("kurtarma-parolasi", outDir, new DateTime(2026, 12, 7, 9, 30, 0));
        Assert.EndsWith("Backup360-ayarlar_20261207-093000.b360ayar", file);
        // Dosyada hiçbir parola ya da ayar açık metin olarak durmaz.
        var raw = Encoding.Latin1.GetString(File.ReadAllBytes(file));
        foreach (var secret in new[] { "arsiv-parolasi", "gizli-anahtar", "posta-parolasi", "Muhasebe", "SQLite" }) Assert.DoesNotContain(secret, raw);

        // Ayarlar kaybolur: iş ve hedef silinir.
        Db.Exec("DELETE FROM jobs");
        Db.Exec("DELETE FROM targets WHERE name='kova'");

        Assert.Throws<InvalidOperationException>(() => ConfigBackup.Restore(file, "yanlis-parola"));
        Assert.Empty(Db.Jobs());

        var previous = ConfigBackup.Restore(file, "kurtarma-parolasi");
        Assert.True(File.Exists(previous));
        var back = Assert.Single(Db.Jobs());
        Assert.Equal("arsiv-parolasi-123", Secrets.Unprotect(back.PasswordEnc));
        Assert.Equal("sql-parolasi", Secrets.Unprotect(back.DbPasswordEnc));
        var target = TargetStore.Load("kova")!;
        Assert.Equal(("gizli-anahtar-456", 30), (target.SecretKey, target.LockDays));
        Assert.Equal("posta-parolasi", Secrets.Unprotect(Notifier.Load().PasswordEnc));
        // Yeni bilgisayarda görevler yeniden kurulur, geçmiş saatler için iş başlatılmaz.
        Assert.Null(Db.GetSetting(TaskPlanner.SinceKey(TaskPlanner.JobTask(job.Id))));

        // Bozuk dosya açılmaz.
        var bytes = File.ReadAllBytes(file);
        bytes[^1] ^= 0xFF;
        File.WriteAllBytes(file, bytes);
        Assert.Throws<InvalidOperationException>(() => ConfigBackup.Restore(file, "kurtarma-parolasi"));
    }

    [Fact]
    public async Task Daily_settings_backup_is_sent_once_a_day_and_failure_is_reported()
    {
        using var s = new Sandbox();
        var folder = Path.Combine(s.Root, "ayarlar");
        ConfigBackup.Save(new ConfigBackupSettings { Enabled = true, Targets = new() { folder, "gdrive" }, Keep = 5, PasswordEnc = Secrets.Protect("kurtarma-parolasi") });
        var now = DateTime.Now;
        await ConfigBackup.RunIfDueAsync(now, default);
        Assert.Single(Directory.GetFiles(Path.Combine(folder, ConfigBackup.Folder), "*." + ConfigBackup.Extension));
        Assert.Single(Directory.GetFiles(Path.Combine(s.Cloud1, ConfigBackup.Folder), "*." + ConfigBackup.Extension));
        Assert.NotNull(ConfigBackup.Load().LastAt);

        // 24 saat dolmadan yeniden alınmaz.
        await Task.Delay(1100);
        await ConfigBackup.RunIfDueAsync(now.AddHours(23), default);
        Assert.Single(Directory.GetFiles(Path.Combine(folder, ConfigBackup.Folder)));

        // Gönderilemezse Sorunlar'a bir kez düşer; başarılı yedek kaydı kapatır.
        var c = ConfigBackup.Load();
        c.Targets = new() { "tanimsiz-hedef" };
        ConfigBackup.Save(c);
        await ConfigBackup.RunIfDueAsync(now.AddHours(25), default);
        await ConfigBackup.RunIfDueAsync(now.AddHours(26), default);
        var problem = Assert.Single(Problems.List(0, true), p => p.Kind == "config");
        Assert.Equal(Problems.GoSettings, Problems.Advice(problem.Message).Go);
        c.Targets = new() { folder };
        ConfigBackup.Save(c);
        await ConfigBackup.RunIfDueAsync(now.AddHours(27), default);
        Assert.DoesNotContain(Problems.List(0, true), p => p.Kind == "config");
        Assert.Equal(2, Directory.GetFiles(Path.Combine(folder, ConfigBackup.Folder)).Length);
    }

    private static AgSnapshot Ag(string groupHealth, List<AgReplicaState> replicas, List<AgDatabaseState> databases) =>
        new("SQLAG", new() { new("AG1", "SQL1", groupHealth) }, replicas, databases);

    private static AgReplicaState Replica(string name, string role, string connected = "CONNECTED", string health = "HEALTHY", string mode = "SYNCHRONOUS_COMMIT", string failover = "AUTOMATIC") =>
        new("AG1", name, role, connected, health, mode, failover);

    private static AgDatabaseState Database(string replica, string db, string state, DateTime commit, long send = 0, long redo = 0, bool suspended = false) =>
        new("AG1", replica, db, state, "HEALTHY", send, redo, commit, suspended, suspended ? "SUSPEND_FROM_USER" : null);

    [Fact]
    public void Healthy_always_on_group_has_no_issues()
    {
        var t = new DateTime(2026, 12, 7, 10, 0, 0);
        var ag = Ag("HEALTHY", new() { Replica("SQL1", "PRIMARY"), Replica("SQL2", "SECONDARY") },
            new() { Database("SQL1", "ERP", "SYNCHRONIZED", t), Database("SQL2", "ERP", "SYNCHRONIZED", t.AddSeconds(-2)) });
        Assert.Empty(AgHealth.Evaluate(ag));
        // Bekleyen günlük yoksa replika birincille aynı veriyi taşır.
        Assert.Equal(TimeSpan.Zero, AgHealth.Lag(ag, ag.Databases[1]));
        Assert.Null(AgHealth.Lag(ag, ag.Databases[0]));
        ag = ag with { Databases = new() { ag.Databases[0], ag.Databases[1] with { RedoQueueKb = 10 } } };
        Assert.Equal(TimeSpan.FromSeconds(2), AgHealth.Lag(ag, ag.Databases[1]));
    }

    [Fact]
    public async Task Lag_is_reported_only_when_it_lasts()
    {
        var t = new DateTime(2026, 12, 22, 1, 0, 0);
        AgSnapshot Read(long idleRedo, long stockRedo, bool suspended = false) => Ag("HEALTHY",
            new() { Replica("SQL1", "PRIMARY"), Replica("SQL2", "SECONDARY", mode: "ASYNCHRONOUS_COMMIT", failover: "MANUAL") },
            new()
            {
                Database("SQL1", "Arsiv", "SYNCHRONIZED", t), Database("SQL2", "Arsiv", "SYNCHRONIZING", t.AddMinutes(-15), redo: idleRedo),
                Database("SQL1", "Stok", "SYNCHRONIZED", t), Database("SQL2", "Stok", suspended ? "NOT SYNCHRONIZING" : "SYNCHRONIZING", t.AddMinutes(-15), redo: stockRedo, suspended: suspended),
            });
        async Task<(List<AgIssue> Issues, int Reads)> Run(params AgSnapshot[] reads)
        {
            var n = 0;
            var ag = await AgHealth.ConfirmAsync(() => Task.FromResult<AgSnapshot?>(reads[Math.Min(n++, reads.Length - 1)]), TimeSpan.Zero, default);
            return (AgHealth.Evaluate(ag!), n);
        }

        // O an yolda olan birkaç KB günlük: ikinci ölçümde bitmiştir, uyarı çıkmaz.
        Assert.Equal((0, 2), (await Run(Read(4, 0), Read(0, 0))) is var a ? (a.Issues.Count, a.Reads) : default);
        // İlk ölçümde biri, ikincide öbürü: ikisi de geride değildir.
        Assert.Empty((await Run(Read(4, 0), Read(0, 4), Read(4, 0))).Issues);
        // Sürekli geride kalan bildirilir, yanındaki bildirilmez.
        var issue = Assert.Single((await Run(Read(4, 512), Read(0, 512))).Issues);
        Assert.Equal("Stok @ SQL2", issue.Subject);
        Assert.Contains("15 dakika gerisinde", issue.Message);
        // Veri akışı durmuş replika beklenmeden bildirilir.
        var stopped = await Run(Read(0, 0, suspended: true));
        Assert.Equal(1, stopped.Reads);
        Assert.Contains(stopped.Issues, i => i.Level == Problems.Error && i.Message.Contains("askıya alınmış"));
    }

    [Fact]
    public void Idle_database_on_async_replica_is_not_reported_as_behind()
    {
        // Az kullanılan veritabanı: birincildeki son işlem zamanı log yedeğiyle ilerler, replikada eksik günlük yoktur.
        var t = new DateTime(2026, 12, 21, 1, 0, 0);
        var ag = Ag("HEALTHY", new() { Replica("SQL1", "PRIMARY"), Replica("SQL2", "SECONDARY", mode: "ASYNCHRONOUS_COMMIT", failover: "MANUAL") },
            new() { Database("SQL1", "Arsiv", "SYNCHRONIZED", t), Database("SQL2", "Arsiv", "SYNCHRONIZING", t.AddMinutes(-15)) });
        Assert.Empty(AgHealth.Evaluate(ag));

        // Gerçekten geride kalan replikada uygulanmayı bekleyen günlük vardır; uyarı sürer.
        ag = ag with { Databases = new() { ag.Databases[0], ag.Databases[1] with { RedoQueueKb = 512 } } };
        Assert.Contains(AgHealth.Evaluate(ag), i => i.Message.Contains("15 dakika gerisinde", StringComparison.Ordinal));

        // Veri akışı durdurulmuş replikada kuyruk ölçülmez, sıfır görünür; gecikme yine gösterilir.
        ag = ag with { Databases = new() { ag.Databases[0], ag.Databases[1] with { RedoQueueKb = 0, SyncState = "NOT SYNCHRONIZING", Suspended = true } } };
        Assert.Equal(TimeSpan.FromMinutes(15), AgHealth.Lag(ag, ag.Databases[1]));
    }

    [Fact]
    public void Always_on_problems_that_put_backups_and_failover_at_risk_are_reported()
    {
        var t = new DateTime(2026, 12, 7, 10, 0, 0);
        var ag = Ag("PARTIALLY_HEALTHY",
            new() { Replica("SQL1", "PRIMARY"), Replica("SQL2", "SECONDARY", health: "PARTIALLY_HEALTHY"), Replica("DR", "SECONDARY", connected: "DISCONNECTED", health: "NOT_HEALTHY", mode: "ASYNCHRONOUS_COMMIT", failover: "MANUAL") },
            new()
            {
                Database("SQL1", "ERP", "SYNCHRONIZED", t), Database("SQL1", "Stok", "SYNCHRONIZED", t),
                Database("SQL2", "ERP", "NOT SYNCHRONIZING", t, suspended: true),
                Database("SQL2", "Stok", "SYNCHRONIZING", t.AddSeconds(-5), send: 200 * 1024),
                Database("DR", "Stok", "NOT SYNCHRONIZING", t.AddMinutes(-12), redo: 2 * 1024 * 1024),
            });
        var issues = AgHealth.Evaluate(ag);
        void Has(string level, string subject, string text) =>
            Assert.Contains(issues, i => i.Level == level && i.Subject == subject && i.Message.Contains(text, StringComparison.Ordinal));
        Has(Problems.Warning, "AG1", "kısmen sağlıklı");
        Has(Problems.Error, "DR", "bağlı değil");
        Has(Problems.Error, "DR", "sağlıksız");
        Has(Problems.Warning, "SQL2", "kısmen sağlıklı");
        Has(Problems.Error, "ERP @ SQL2", "askıya alınmış (SUSPEND_FROM_USER)");
        Has(Problems.Warning, "Stok @ SQL2", "otomatik yük devretmeye hazır değil");
        Has(Problems.Warning, "Stok @ SQL2", "200,0 MB");
        Has(Problems.Error, "Stok @ DR", "eşitlenmiyor");
        Has(Problems.Warning, "Stok @ DR", "2048,0 MB");
        Has(Problems.Warning, "Stok @ DR", "12 dakika gerisinde");
        // Birincil replikadaki veritabanları sorun sayılmaz.
        Assert.DoesNotContain(issues, i => i.Subject.EndsWith("@ SQL1", StringComparison.Ordinal));
    }
}
