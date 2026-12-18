using System.Globalization;

namespace Backup360.Core;

/// <summary>Veritabanı dosyası: boyutu, üst sınırı (-1 = sınırsız), büyüme adımı ve bulunduğu diskteki boş alan.</summary>
public sealed record DbFile(string Name, bool IsLog, long Size, long Max, long GrowthBytes, int GrowthPercent, string Path, long? VolumeFree)
{
    /// <summary>Otomatik büyüme kapalı: dosya dolunca büyüyemez.</summary>
    public bool GrowthOff => GrowthBytes == 0 && GrowthPercent == 0;

    /// <summary>Dosyanın daha ne kadar büyüyebileceği: üst sınır ve diskteki boş alandan küçük olanı. Bilinmiyorsa null.</summary>
    public long? Room
    {
        get
        {
            if (GrowthOff) return 0;
            long? byMax = Max < 0 ? null : Math.Max(0, Max - Size);
            return (byMax, VolumeFree) switch
            {
                ({ } m, { } v) => Math.Min(m, v),
                ({ } m, null) => m,
                (null, { } v) => v,
                _ => null,
            };
        }
    }
}

/// <summary>Veritabanının ayarları ve bakım geçmişi (sys.databases ve msdb yedek geçmişi).</summary>
public sealed record DbFacts(string Name, string State, string Recovery, bool AutoShrink, bool AutoClose, string PageVerify,
    bool AutoCreateStats, bool AutoUpdateStats, DateTime? LastFull, DateTime? LastLog, DateTime? LastCheckDb, DateTime Created, bool BackupHistoryKnown = true, bool InAg = false);

/// <summary>
/// Yapılması gereken bir iş. Priority: 1 yüksek, 2 orta, 3 düşük. Command doluysa çalıştırılacak SQL'dir.
/// NeedsLogBackup: çözümü düzenli log yedeğidir (log dosyasının büyümesini durduran tek yol).
/// </summary>
public sealed record DbFinding(int Priority, string Title, string Fix, string? Command = null, bool NeedsLogBackup = false);

/// <summary>Toplu çalıştırılabilecek aynı türden komutlar. Heavy: sunucuyu uzun süre yorar.</summary>
public sealed record DbCommandGroup(string Name, string Note, bool Heavy, IReadOnlyList<string> Commands);

/// <summary>Bir veritabanının tam görünümü: boyutlar, dosyalar, ayarlar ve yapılması gerekenler.</summary>
public sealed record DbReport(DbSize Size, IReadOnlyList<DbFile> Files, DbFacts? Facts, IReadOnlyList<DbFinding> Findings)
{
    /// <summary>Veri dosyaları bu büyüme hızıyla kaç gün sonra büyüyemez olur; büyümüyorsa ya da bilinmiyorsa null.</summary>
    public double? DataDaysLeft => DbHealth.DaysLeft(Files, Size.DailyGrowth);
}

/// <summary>
/// Veritabanı sağlık denetimi: sp_Blitz'in veritabanı düzeyindeki en önemli denetimlerinin yalın bir karşılığı.
/// Sunucuya hiçbir şey kurmaz, yalnızca sistem görünümlerini okur. Her bulgu ne yapılacağını da söyler.
/// </summary>
public static class DbHealth
{
    public const int High = 1, Medium = 2, Low = 3;
    public static readonly TimeSpan LogBackupAge = TimeSpan.FromHours(24), FullBackupAge = TimeSpan.FromDays(7), CheckDbAge = TimeSpan.FromDays(14);
    public const double LogWarnPercent = 90, NearMaxPercent = 90, DaysLeftWarn = 30;
    public const int LogBackupMinutes = 15;
    /// <summary>Bundan küçük log dosyası, veri dosyasından büyük olsa da sorun sayılmaz.</summary>
    public const long LogOversizeBytes = 2L << 30;

    /// <summary>
    /// Bulguların komutları türlerine göre: ayar düzeltmeleri, log küçültme, bozulma denetimi. Log yedeği komutları
    /// alınmaz: elle alınan log yedeği Backup360'ın zincirinin dışında kalır, çözümü log yedeği işidir.
    /// </summary>
    public static List<DbCommandGroup> CommandGroups(IReadOnlyList<DbReport> reports)
    {
        static int Kind(string c) => c.StartsWith("BACKUP LOG", StringComparison.Ordinal) ? -1
            : c.StartsWith("DBCC CHECKDB", StringComparison.Ordinal) ? 2 : c.StartsWith("USE ", StringComparison.Ordinal) ? 1 : 0;
        var names = new[]
        {
            ("Ayar düzeltmeleri", "Hemen çalışır; veritabanları kapanmaz."),
            ("Log dosyası küçültme", "Log yedeği alındıktan sonra bir kez çalıştırın; log doluysa dosya küçülmez."),
            ("Bozulma denetimi (CHECKDB)", "Diski yoğun kullanır ve uzun sürebilir; kullanıcı yokken çalıştırın."),
        };
        return reports.OrderBy(r => r.Size.Name, StringComparer.OrdinalIgnoreCase)
            .SelectMany(r => r.Findings).Where(f => f.Command != null && Kind(f.Command) >= 0)
            .GroupBy(f => Kind(f.Command!)).OrderBy(g => g.Key)
            .Select(g => new DbCommandGroup(names[g.Key].Item1, names[g.Key].Item2, g.Key == 2, g.Select(f => f.Command!).Distinct().ToList())).ToList();
    }

    /// <summary>
    /// SSMS'e yapıştırılıp tek seferde çalıştırılan betik. Her komut kendi grubundadır (GO): biri hata verirse diğerleri sürer.
    /// </summary>
    public static string Script(IEnumerable<DbCommandGroup> groups) => string.Join(Environment.NewLine, groups.SelectMany(g =>
        new[] { $"-- {g.Name}: {g.Commands.Count} komut. {g.Note}" }.Concat(g.Commands.SelectMany(c => new[] { c, "GO" })).Append(""))).TrimEnd() is { Length: > 0 } script
            ? script + Environment.NewLine : "";

    public static string PriorityName(int priority) => priority switch { High => "Yüksek", Medium => "Orta", _ => "Düşük" };

    /// <summary>Veri dosyalarının toplam büyüme alanı bu hızla kaç günde biter.</summary>
    public static double? DaysLeft(IReadOnlyList<DbFile> files, long? dailyGrowth)
    {
        if (dailyGrowth is not > 0) return null;
        var data = files.Where(f => !f.IsLog).ToList();
        if (data.Count == 0 || data.Any(f => f.Room == null)) return null;
        // Aynı diskteki dosyalar boş alanı paylaşır: disk başına en büyük pay bir kez sayılır.
        var room = data.GroupBy(f => System.IO.Path.GetPathRoot(f.Path) ?? "", StringComparer.OrdinalIgnoreCase)
            .Sum(g => Math.Min(g.Sum(f => f.Room!.Value), g.Max(f => f.VolumeFree ?? long.MaxValue)));
        return room / (double)dailyGrowth.Value;
    }

    private static string Ago(DateTime when, DateTime now)
    {
        var span = now - when;
        return span.TotalDays >= 2 ? $"{span.TotalDays:0} gün önce" : span.TotalHours >= 1 ? $"{span.TotalHours:0} saat önce" : "az önce";
    }

    /// <summary>Logun boşalmasını engelleyen nedene (log_reuse_wait_desc) göre ne yapılacağı.</summary>
    private static string WaitFix(string wait) => wait switch
    {
        "AVAILABILITY_REPLICA" => "Always On ikincil replikası geride ya da bağlı değil; log, replika yetişene kadar boşalamaz. Yedek Sağlığı sayfasındaki Always On durumuna bakın, replikayı yeniden eşitleyin.",
        "ACTIVE_TRANSACTION" => "Çok uzun süren açık bir işlem var; bitene kadar log boşalamaz. DBCC OPENTRAN ile bulun.",
        "ACTIVE_BACKUP_OR_RESTORE" => "Süren bir yedek ya da geri yükleme var; bitince log boşalır.",
        "REPLICATION" => "Replikasyon ya da CDC logu tutuyor; okuyucu işinin çalıştığını kontrol edin.",
        _ => $"Logun boşalmasını engelleyen neden: {wait}. Giderilene kadar log dosyası büyümeye devam eder.",
    };

    /// <summary>
    /// Log dosyalarının büyümesini durduran iş: log yedeği bekleyen veritabanları için sık aralıklı log yedeği.
    /// Microsoft'un önerisi 15-30 dakikadır; sık yedek logu sık boşaltır ve dosya küçük kalır.
    /// Ana işin sunucu, hedef ve sıkıştırma ayarlarını alır. Always On'da ana işin replika kuralı geçerlidir;
    /// log yedeği her replikada alınabilir. Gereken veritabanı yoksa null döner. Kaydetmez.
    /// </summary>
    public static Job? LogJobFor(Job parent, IReadOnlyList<DbReport> reports)
    {
        var names = reports.Where(r => r.Findings.Any(f => f.NeedsLogBackup)).Select(r => r.Size.Name).ToList();
        if (names.Count == 0) return null;
        var job = System.Text.Json.JsonSerializer.Deserialize<Job>(System.Text.Json.JsonSerializer.Serialize(parent))!;
        job.Id = 0;
        job.Name = parent.Name + " Log";
        job.DbType = "log";
        job.DbAll = false;
        job.DbNames = names;
        job.DbCopyOnly = false;      // COPY_ONLY log yedeği logu boşaltmaz
        job.DbRestoreTest = false;
        job.Schedule = new Schedule { Type = "minutes", Interval = LogBackupMinutes };
        job.Keep = 0;                // sayıyla saklama saatlik yedekte anlamsız; gün sayısı kullanılır
        job.KeepDays = parent.KeepDays > 0 ? parent.KeepDays : 7;
        job.OnePerDay = false;
        job.AlertHours = 0;
        return job;
    }

    private static string Gb(long bytes) => (bytes / 1073741824.0).ToString(bytes >= 10L << 30 ? "0" : "0.#", CultureInfo.GetCultureInfo("tr-TR")) + " GB";

    public static List<DbFinding> Evaluate(DbFacts? facts, DbSize size, MsSql.LogState? log, IReadOnlyList<DbFile> files, DateTime now)
    {
        var list = new List<DbFinding>();
        var db = size.Name;
        var logBackup = $"BACKUP LOG [{db}] TO DISK = N'{db}_LOG.trn' WITH COMPRESSION, CHECKSUM;";

        if (facts != null && !string.Equals(facts.State, "ONLINE", StringComparison.OrdinalIgnoreCase))
            list.Add(new(High, $"Veritabanı çevrimiçi değil ({facts.State})", "SQL Server hata günlüğünü kontrol edin; veritabanı çevrimiçi olmadan yedeği alınamaz."));

        if (log != null && log.PercentUsed >= MsSql.LogFullPercent && !log.CanGrow)
            list.Add(new(High, "Log dosyası dolu ve büyüyemiyor: veritabanına yazılamaz, yedek alınamaz",
                log.Wait == "LOG_BACKUP" ? "Hemen log yedeği alın; log boşalır. Sonra düzenli log yedeği planlayın."
                    : WaitFix(log.Wait) + " Log dosyasının diskinde yer açmak ya da üst sınırını yükseltmek geçici çözümdür.",
                log.Wait == "LOG_BACKUP" ? logBackup : null, log.Wait == "LOG_BACKUP"));
        else if (log != null && log.PercentUsed >= LogWarnPercent && log.Wait is not ("" or "NOTHING" or "CHECKPOINT" or "OLDEST_PAGE"))
            list.Add(new(High, $"Log dosyası %{log.PercentUsed:0} dolu ve boşaltılamıyor ({log.Wait})",
                log.Wait == "LOG_BACKUP" ? "Log yedeği alın; alınmadıkça log dosyası büyümeye devam eder." : WaitFix(log.Wait),
                log.Wait == "LOG_BACKUP" ? logBackup : null, log.Wait == "LOG_BACKUP"));

        if (facts != null)
        {
            var old = now - facts.Created > TimeSpan.FromDays(1);
            if (facts.BackupHistoryKnown)
            {
                // Always On'da yedek başka bir replikada alınıyor olabilir ve bu sunucunun kaydında görünmez; log
                // gerçekten log yedeği bekliyorsa (LOG_BACKUP) hiçbir replikada alınmıyor demektir.
                var missing = facts.Recovery == "FULL" && old && (facts.LastLog == null || now - facts.LastLog > LogBackupAge);
                if (missing && (!facts.InAg || log?.Wait == "LOG_BACKUP") && !list.Any(f => f.NeedsLogBackup))
                    list.Add(new(High, "Tam kurtarma modunda ama log yedeği alınmıyor (son: " + (facts.LastLog is { } l ? Ago(l, now) : "hiç") + ")",
                        "15-30 dakikada bir çalışan bir log yedeği işi kurun; log dosyasının büyümesini durduran budur. " + (facts.InAg
                            ? "Always On veritabanı SIMPLE moda alınamaz. Log yedeği herhangi bir replikada alınabilir; log tüm replikalarda boşalır."
                            : "Zaman noktasına geri dönüş gerekmiyorsa kurtarma modunu SIMPLE yapmak da log büyümesini durdurur."), logBackup, true));
                if (!facts.InAg && old && (facts.LastFull == null || now - facts.LastFull > FullBackupAge))
                    list.Add(new(High, "Son tam yedek: " + (facts.LastFull is { } f ? Ago(f, now) : "hiç alınmamış"),
                        "Bu veritabanının tam yedeğini alın ve günlük ya da haftalık bir işe ekleyin."));
            }
            if (facts.LastCheckDb is { } check && old)
            {
                if (check.Year <= 1900)
                    list.Add(new(Medium, "DBCC CHECKDB hiç çalıştırılmamış: bozulma olsa fark edilmez",
                        "İşin \"geri yükleme sınavı\" seçeneğini açın (her yedekte CHECKDB çalışır) ya da haftalık çalıştırın.", $"DBCC CHECKDB ([{db}]) WITH NO_INFOMSGS;"));
                else if (now - check > CheckDbAge)
                    list.Add(new(Medium, $"Son DBCC CHECKDB {Ago(check, now)}",
                        "İşin \"geri yükleme sınavı\" seçeneğini açın ya da haftalık çalıştırın.", $"DBCC CHECKDB ([{db}]) WITH NO_INFOMSGS;"));
            }
            if (facts.AutoShrink)
                list.Add(new(Medium, "AUTO_SHRINK açık: dosyalar sürekli küçültülüp büyütülür, performans düşer ve dizinler parçalanır", "Kapatın.", $"ALTER DATABASE [{db}] SET AUTO_SHRINK OFF;"));
            if (facts.AutoClose)
                list.Add(new(Medium, "AUTO_CLOSE açık: her bağlantıda veritabanı yeniden açılır, ilk sorgular yavaşlar", "Kapatın.", $"ALTER DATABASE [{db}] SET AUTO_CLOSE OFF;"));
            if (!string.Equals(facts.PageVerify, "CHECKSUM", StringComparison.OrdinalIgnoreCase))
                list.Add(new(Medium, $"Sayfa doğrulama {facts.PageVerify}: diskteki bozulma fark edilmeyebilir", "CHECKSUM yapın.", $"ALTER DATABASE [{db}] SET PAGE_VERIFY CHECKSUM;"));
            if (!facts.AutoCreateStats || !facts.AutoUpdateStats)
                list.Add(new(Low, "Otomatik istatistikler kapalı: sorgu planları kötüleşebilir", "Uygulamanın üreticisi özellikle istemediyse açın.",
                    $"ALTER DATABASE [{db}] SET AUTO_CREATE_STATISTICS ON; ALTER DATABASE [{db}] SET AUTO_UPDATE_STATISTICS ON;"));
        }

        foreach (var f in files)
        {
            var kind = f.IsLog ? "Log" : "Veri";
            if (f.GrowthOff)
                list.Add(new(Medium, $"{kind} dosyası \"{f.Name}\" büyüyemez: otomatik büyüme kapalı ({Gb(f.Size)})", "Dosya dolunca veritabanına yazılamaz. Sabit bir büyüme adımı tanımlayın.",
                    $"ALTER DATABASE [{db}] MODIFY FILE (NAME = N'{f.Name}', FILEGROWTH = 256MB);"));
            else if (f.Max > 0 && f.Size >= f.Max * NearMaxPercent / 100)
                list.Add(new(High, $"{kind} dosyası \"{f.Name}\" üst sınırına dayandı: {Gb(f.Size)} / {Gb(f.Max)}", "Üst sınırı yükseltin ya da kaldırın; sınıra ulaşınca veritabanına yazılamaz.",
                    $"ALTER DATABASE [{db}] MODIFY FILE (NAME = N'{f.Name}', MAXSIZE = UNLIMITED);"));
            if (f.IsLog && f.GrowthPercent > 0)
                list.Add(new(Low, $"Log dosyası yüzdeyle büyüyor (%{f.GrowthPercent}): dosya büyüdükçe her adım daha uzun sürer", "Sabit adım kullanın.",
                    $"ALTER DATABASE [{db}] MODIFY FILE (NAME = N'{f.Name}', FILEGROWTH = 256MB);"));
        }

        if (size.LogBytes > size.DataBytes && size.LogBytes > LogOversizeBytes)
        {
            // Log yedeği logu boşaltır ama dosyayı küçültmez; şişmiş dosya bir kez elle küçültülür.
            // Hedef, dosyanın şimdiki boyutundan küçük olmalı; yoksa komut hiçbir şey yapmaz.
            var logFile = files.Where(f => f.IsLog).MaxBy(f => f.Size);
            var target = logFile?.Size > 6L << 30 ? 4096 : 1024;
            list.Add(new(Medium, $"Log dosyası veri dosyalarından büyük (log {Gb(size.LogBytes)}, veri {Gb(size.DataBytes)})",
                "Genellikle log yedeği alınmadığını gösterir. Önce düzenli log yedeği başlasın; log boşaldıktan sonra dosyayı bir kez küçültün" +
                (facts?.InAg == true ? " (Always On'da birincil replikada çalıştırın; ikinciller kendiliğinden küçülür)." : "."),
                logFile == null ? null : $"USE [{db}]; DBCC SHRINKFILE (N'{logFile.Name}', {target});"));
        }

        if (DaysLeft(files, size.DailyGrowth) is { } days && days < DaysLeftWarn)
            list.Add(new(days < 7 ? High : Medium, $"Veri dosyalarının büyüme alanı bu hızla yaklaşık {Math.Floor(days):0} gün sonra biter",
                "Veri dosyasının diskinde yer açın, üst sınırını yükseltin ya da dosyayı daha boş bir diske taşıyın."));

        return list.OrderBy(f => f.Priority).ToList();
    }
}
