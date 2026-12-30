using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Backup360.Core;

/// <summary>Ön kontrolün bulduğu tek bir engel. Topic: aynı konu için tek Sorunlar kaydı açılsın diye kısa ad.</summary>
public sealed record PreflightIssue(long JobId, string JobName, string Topic, string Level, string Message);

/// <summary>Ön kontrolün sonucu: hangi işlere bakıldığı ve bulunanlar.</summary>
public sealed record PreflightResult(DateTime At, IReadOnlyList<string> Jobs, IReadOnlyList<PreflightIssue> Issues);

public sealed class PreflightSettings
{
    public bool Enabled { get; set; } = true;
    public string Time { get; set; } = "18:00";
}

/// <summary>
/// Akşam ön kontrolü: önümüzdeki 24 saatte çalışacak günlük ve haftalık işlerin yedek almasını engelleyecek şeyleri
/// önceden arar ki sorun sabah değil, müdahale edilebilecek saatte öğrenilsin. Yalnızca okur; tek yazdığı, yerel
/// hedefte hemen silinen boş bir deneme dosyası ve SQL Server başka bilgisayardaysa küçük bir deneme yedeğidir. Hiçbir yedeği durdurmaz ya da ertelemez. Disk alanı ve geciken
/// işler burada yeniden denetlenmez: koruma görevi onları zaten her çalıştığında izler.
/// </summary>
public static class Preflight
{
    public const string ItemPrefix = "Ön kontrol: ";
    private const string Setting = "preflight", DailyKey = "preflight_daily", CheckedKey = "preflight_checked", SummaryKey = "preflight_summary";

    /// <summary>Büyüyemeyen log bu doluluğu geçince uyarılır; gece dolmadan log yedeği alınabilsin.</summary>
    public const double FixedLogWarnPercent = 70;
    private static readonly TimeSpan PerJob = TimeSpan.FromMinutes(6), PerTarget = TimeSpan.FromSeconds(60);

    public static PreflightSettings Load()
    {
        try { return Db.GetSetting(Setting) is { } json ? JsonSerializer.Deserialize<PreflightSettings>(json) ?? new() : new(); }
        catch (JsonException) { return new(); }
    }

    public static void Save(PreflightSettings s)
    {
        if (!TimeSpan.TryParseExact(s.Time.Trim(), new[] { @"h\:mm", @"hh\:mm" }, CultureInfo.InvariantCulture, out var t)) throw new ArgumentException("Ön kontrol saatini 18:00 biçiminde yazın.");
        s.Time = t.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
        Db.SetSetting(Setting, JsonSerializer.Serialize(s));
        if (!s.Enabled) CloseAllExcept(new HashSet<(long, string)>(), null);
    }

    private static DateTime? Stamp(string key) =>
        DateTime.TryParse(Db.GetSetting(key), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d) ? d : null;

    /// <summary>Günlük kontrolün saati geldi mi? Bilgisayar o saatte kapalıysa açılınca yapılır.</summary>
    public static bool DailyDue(DateTime now)
    {
        var s = Load();
        if (!s.Enabled || TaskPlanner.LastDue(new Schedule { Type = "daily", Time = s.Time }, now) is not { } due) return false;
        return Stamp(DailyKey) is not { } last || last < due;
    }

    /// <summary>Açık bir bulgu varken saatte bir yeniden bakılır: giderilen sorunun kaydı kendiliğinden kapanır.</summary>
    public static bool RecheckDue(DateTime now) =>
        Load().Enabled && OpenRecords().Count > 0 && (Stamp(CheckedKey) is not { } last || now - last >= TimeSpan.FromHours(1));

    /// <summary>İşin verilen andan sonraki ilk çalışması 24 saat içindeyse zamanı, değilse null.</summary>
    public static DateTime? Upcoming(Job job, DateTime now) =>
        TaskPlanner.LastDue(Plans.ScheduleOf(job), now.AddDays(1)) is { } due && due > now ? due : null;

    private static List<Problem> OpenRecords() =>
        Problems.List(0, true).Where(p => p.Kind == "job" && p.Item.StartsWith(ItemPrefix, StringComparison.Ordinal)).ToList();

    /// <summary>Bulunmayan konuların kaydını kapatır. jobs verilirse yalnızca bakılan işlerinkine dokunur.</summary>
    private static void CloseAllExcept(HashSet<(long, string)> found, HashSet<long>? jobs)
    {
        foreach (var p in OpenRecords().Where(p => (jobs == null || jobs.Contains(p.RefId)) && !found.Contains((p.RefId, p.Item))))
            Problems.ResolveItem("job", p.RefId, p.Item);
    }

    /// <summary>
    /// Kontrolü yapar, bulguları Sorunlar'a yazar. Dönen "Mail": bildirilecek bulgular. Günlük kontrolde hepsi,
    /// saatlik yinelemede yalnızca yeni çıkanlar.
    /// </summary>
    public static async Task<(PreflightResult Result, List<PreflightIssue> Mail)> RunAsync(DateTime now, bool daily, CancellationToken ct,
        Func<Task<Dictionary<string, (DateTime? Next, DateTime? Last)>>>? tasks = null, IReadOnlyList<TimeSpan>? sqlWaits = null)
    {
        // Önce işaretlenir: kontrol yarıda kalsa bile on beş dakikada bir baştan başlamaz.
        var checkedAt = now.ToString("o", CultureInfo.InvariantCulture);
        if (daily) Db.SetSettings((CheckedKey, checkedAt), (DailyKey, checkedAt));
        else Db.SetSetting(CheckedKey, checkedAt);

        var all = Db.Jobs();
        var jobs = new List<Job>();
        foreach (var job in all.Where(j => Upcoming(j, now) != null))
        {
            // Çalışmakta olan iş zaten sonucunu kendisi bildirir.
            using var gate = RunGate.TryEnter($"job-{job.Id}");
            if (gate != null) jobs.Add(job);
        }
        var times = new Dictionary<string, (DateTime? Next, DateTime? Last)>();
        if (jobs.Count > 0)
            try { times = await (tasks ?? TaskPlanner.ReadTimesAsync)(); }
            catch (Exception e) when (e is not OutOfMemoryException and not OperationCanceledException) { }   // okunamadıysa görev denetimi atlanır

        var issues = new List<PreflightIssue>();
        foreach (var job in jobs) issues.AddRange(await CheckAsync(job, times, sqlWaits, ct));

        CloseAllExcept(issues.Select(i => (i.JobId, ItemPrefix + i.Topic)).ToHashSet(), Finished(all, jobs));
        var fresh = new List<PreflightIssue>();
        foreach (var i in issues)
        {
            var item = ItemPrefix + i.Topic;
            var old = OpenRecords().FirstOrDefault(p => p.RefId == i.JobId && p.Item == item);
            if (old == null) Problems.Open("job", i.JobId, i.JobName, item, i.Level, i.Message);
            else if (old.Message != i.Message || old.Level != i.Level)   // ör. log doluluğu değişti: kayıt çoğalmaz, yerinde güncellenir
                Db.Exec("UPDATE problems SET level=$l, message=$m WHERE id=$i", ("$l", i.Level), ("$m", i.Message), ("$i", old.Id));
            if (old == null || (old.Level != i.Level && i.Level == Problems.Error)) fresh.Add(i);
        }
        var result = new PreflightResult(now, jobs.Select(j => j.Name).ToList(), issues);
        Db.SetSetting(SummaryKey, Describe(result));
        return (result, daily ? issues : fresh);
    }

    private static HashSet<long> Finished(List<Job> all, List<Job> looked)
    {
        // Bakılan işler ile artık zamanlanmamış ya da silinmiş işlerin kayıtları kapanabilir; çalıştığı için atlananınki kalır.
        var skipped = all.Where(j => Plans.ScheduleOf(j).Type is "daily" or "weekly" && !looked.Contains(j)).Select(j => j.Id).ToHashSet();
        return OpenRecords().Select(p => p.RefId).Concat(looked.Select(j => j.Id)).Where(id => !skipped.Contains(id)).ToHashSet();
    }

    public static string? LastSummary => Db.GetSetting(SummaryKey);

    public static string Describe(PreflightResult r)
    {
        var when = r.At.ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture);
        if (r.Jobs.Count == 0) return $"Son kontrol {when}: önümüzdeki 24 saatte çalışacak günlük ya da haftalık iş yok.";
        if (r.Issues.Count == 0) return $"Son kontrol {when}: {r.Jobs.Count} iş denetlendi, yedeği engelleyecek bir şey bulunmadı.";
        return $"Son kontrol {when}: {r.Jobs.Count} iş denetlendi, {r.Issues.Count} sorun bulundu:" + string.Concat(r.Issues.Select(i => $"\n• {i.JobName}: {i.Message}"));
    }

    /// <summary>Tek işi hemen denetler, Sorunlar'a hiçbir şey yazmaz. SQL Server işinde bağlanılan sunucuları da döndürür (bağlanılamadıysa null).</summary>
    public static async Task<(List<PreflightIssue> Issues, SqlCluster? Cluster)> InspectAsync(Job job, DateTime now, CancellationToken ct)
    {
        var times = new Dictionary<string, (DateTime? Next, DateTime? Last)>();
        if (Upcoming(job, now) != null)
            try { times = await TaskPlanner.ReadTimesAsync(); }
            catch (Exception e) when (e is not OutOfMemoryException and not OperationCanceledException) { }
        SqlCluster? cluster = null;
        var issues = await CheckAsync(job, times, Array.Empty<TimeSpan>(), ct, c => cluster = c);
        return (issues, cluster);
    }

    private static async Task<List<PreflightIssue>> CheckAsync(Job job, Dictionary<string, (DateTime? Next, DateTime? Last)> times, IReadOnlyList<TimeSpan>? sqlWaits, CancellationToken ct,
        Action<SqlCluster>? opened = null)
    {
        var issues = new List<PreflightIssue>();
        void Add(string topic, string level, string message) => issues.Add(new PreflightIssue(job.Id, job.Name, topic, level, message));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(PerJob);

        if (times.Count > 0)
        {
            var plan = Plans.Starter(job);
            var fix = plan == null ? "İşi Düzenle ile açıp kaydedin, görev yeniden kurulur." : $"İşi \"{plan.Name}\" görev planı başlatıyor; planı Düzenle ile açıp kaydedin, görev yeniden kurulur.";
            if (!times.TryGetValue(plan == null ? TaskPlanner.JobTask(job.Id) : TaskPlanner.PlanTask(plan.Id), out var task))
                Add("Windows görevi", Problems.Error, "Windows Görev Zamanlayıcı'da bu işin görevi yok; iş saatinde başlamayacak. " + fix);
            else if (task.Next == null)
                Add("Windows görevi", Problems.Error, "Windows Görev Zamanlayıcı'daki görev devre dışı ya da sonraki çalışma saati yok; iş saatinde başlamayacak. " + fix);
        }

        if (job.Mode == "database")
            try
            {
                if (job.DbEngine == "mssql") await CheckSqlServerAsync(job, sqlWaits, Add, limit.Token, opened);
                else if (job.DbEngine == "mysql") await MySqlEngine.ListAsync(job, limit.Token);
                else if (job.DbEngine == "postgres") await PostgresEngine.ListAsync(job, limit.Token);
            }
            catch (Exception e) when (e is not OutOfMemoryException && !ct.IsCancellationRequested)
            {
                Add("Veritabanı sunucusu", Problems.Error, $"Veritabanı sunucusu denetlenemedi; gece de böyle kalırsa yedek alınamaz: {(limit.IsCancellationRequested ? "sunucu zamanında yanıt vermedi." : RunLog.Describe(e))}");
            }

        var sources = job.Mode == "database" ? new List<string>() : job.Sources.Where(p => Path.IsPathFullyQualified(p)).ToList();
        var gone = new List<string>();
        foreach (var source in sources)
            if (!await Exists(source, ct)) gone.Add(source);
        // Kaynakların bir kısmı duruyorsa yedek alınır, yalnızca eksik olanlar atlanır.
        foreach (var source in gone)
            Add("Kaynak " + source, gone.Count == sources.Count ? Problems.Error : Problems.Warning, $"Yedeklenecek klasöre ulaşılamıyor: {source}. Silinmiş, taşınmış ya da sürücüsü bağlı değil.");

        foreach (var target in job.Targets.Distinct(StringComparer.OrdinalIgnoreCase))
            if (await TargetIssueAsync(target, ct) is { } message) Add("Hedef " + target, Problems.Error, message);
        return issues;
    }

    /// <summary>Kopmuş ağ sürücüsünde varlık sorgusu dakikalarca dönmeyebilir; süre sınırı kontrolü takılmaktan korur.</summary>
    private static async Task<bool> Exists(string path, CancellationToken ct)
    {
        try { return await Task.Run(() => Directory.Exists(path) || File.Exists(path), ct).WaitAsync(PerTarget, ct); }
        catch (TimeoutException) { return false; }
    }

    private static async Task<string?> TargetIssueAsync(string target, CancellationToken ct)
    {
        if (!Cloud.TargetExists(target)) return $"İşin hedefi tanımlı değil: {target}. Hedefler sayfasında aynı adla tanımlayın ya da işte başka bir hedef seçin.";
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(PerTarget);
        try
        {
            await Task.Run(() => Cloud.ProbeAsync(target, limit.Token), limit.Token).WaitAsync(PerTarget, ct);
            return null;
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException && !ct.IsCancellationRequested) { return $"Hedef bir dakika içinde yanıt vermedi: {target}. Yedek gönderilemeyebilir."; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return $"Hedefe yazılamıyor, yedek gönderilemez: {e.Message}"; }
    }

    private static async Task CheckSqlServerAsync(Job job, IReadOnlyList<TimeSpan>? waits, Action<string, string, string> add, CancellationToken ct, Action<SqlCluster>? opened)
    {
        Task<T> Patient<T>(string what, Func<Task<T>> read) =>
            SqlPatience.TryAsync(read, what, waits ?? new[] { TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(60) }, _ => { }, ct);

        var cluster = await SqlCluster.OpenAsync(job, (what, read) => Patient(what, async () => { await read(); return true; }), ct);
        opened?.Invoke(cluster);
        if (cluster.Connected?.Place.MovedText(job, DateTime.Now) is { } moved) add("SQL Server sunucusu", Problems.Warning, moved);
        if (cluster.Warnings.Count > 0) add(cluster.Many ? "Always On sunucuları" : "Eksik veritabanları", Problems.Warning, string.Join(" ", cluster.Warnings));
        if (!job.DbAll)
            foreach (var missing in job.DbNames.Where(n => !cluster.Has(n)))
                add(missing, Problems.Error, $"{missing}: veritabanı sunucuda bulunamadı; silinmiş ya da adı değişmiş olabilir.");
        if (cluster.Blocked is { } blocked) { add("SQL yedek klasörü", Problems.Error, blocked); return; }
        foreach (var (db, reason) in cluster.Failed) add(db, Problems.Error, $"{db}: {reason}");
        foreach (var node in cluster.Nodes.Where(n => n.Unreadable == null && n.Chosen.Count > 0)) await CheckNodeAsync(job, cluster, node, add, ct);
    }

    private static async Task CheckNodeAsync(Job job, SqlCluster cluster, SqlNode node, Action<string, string, string> add, CancellationToken ct)
    {
        var run = new List<DbInfo>();
        foreach (var db in node.Chosen)
        {
            var decision = AlwaysOn.Decide(db, job.DbType, cluster.Many ? "current" : job.DbAgPolicy, job.DbCopyOnly);
            if (decision.Kind == DecisionKind.Run) run.Add(db);
            else if (decision.Kind != DecisionKind.Skip) add(db.Name, decision.Kind == DecisionKind.Fail ? Problems.Error : Problems.Warning, $"{db.Name}: {decision.Reason}");
        }
        if (run.Count == 0) return;

        if (!await Exists(node.Place.ReadDir, ct))
            add("SQL yedek klasörü" + (node.Connected ? "" : " " + node.Name), Problems.Error, $"SQL Server yedek klasörüne Backup360'tan ulaşılamıyor: {node.Place.ReadDir}. Klasör silinmiş, sürücüsü bağlı değil ya da bu Windows hesabının okuma izni yok.");

        try
        {
            var denied = (await MsSql.DeniedBackupAsync(node.Job, ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var db in run.Where(d => denied.Contains(d.Name) && d.Role != "SECONDARY"))
                add(db.Name, Problems.Error, $"{db.Name}: bağlanılan hesabın bu veritabanını yedekleme yetkisi yok. SQL Server'da hesaba db_backupoperator rolü verilmeli.");
        }
        catch (SqlException) { }   // yetki sorgulanamıyorsa tahminle alarm verilmez

        var logs = new Dictionary<string, MsSql.LogState>();
        try { logs = await MsSql.LogStatesAsync(node.Job, ct); }
        catch (SqlException) { }
        foreach (var db in run)
        {
            if (LogIssue(db.Name, logs.GetValueOrDefault(db.Name), job.DbType) is { } issue && (issue.Fail || !MsSql.IsAddedSystem(job, db.Name)))
                add(db.Name + " logu", issue.Fail ? Problems.Error : Problems.Warning, issue.Message);
        }
    }

    /// <summary>Sorunlar sayfasındaki öneri. Yedek henüz başarısız olmadığı için "yeniden çalıştırın" denmez. Ön kontrol kaydı değilse null.</summary>
    public static (string Text, string Go)? Advice(string item, string message)
    {
        if (!item.StartsWith(ItemPrefix, StringComparison.Ordinal) || message.StartsWith("The transaction log", StringComparison.Ordinal)) return null;
        const string after = " Giderince kayıt bir saat içinde kendiliğinden kapanır; hemen görmek için Ayarlar → Akşam ön kontrolü → \"Şimdi kontrol et\".";
        var topic = item[ItemPrefix.Length..];
        if (topic.StartsWith("Hedef ", StringComparison.Ordinal))
            return ("Yedek saati gelmeden hedefin bağlı ve yazılabilir olduğuna bakın; Hedefler sayfasından bağlantıyı deneyin." + after, Problems.GoTargets);
        if (topic == "Veritabanı sunucusu")
            return ("Yedek saati gelmeden sunucunun açık olduğuna ve işteki sunucu adı ile giriş bilgilerine bakın." + after, Problems.GoJob);
        return ("Yedek henüz başarısız olmadı; iletide yazanı yedek saati gelmeden giderin." + after, Problems.GoJob);
    }

    /// <summary>Gece başlarken yapılan log denetiminin aynısı; ek olarak büyüyemeyen log dolmaya yaklaşırken de uyarılır.</summary>
    public static (bool Fail, string Message)? LogIssue(string db, MsSql.LogState? state, string dbType)
    {
        if (MsSql.LogCheck(db, state, dbType) is { } known) return (known.Fail, known.Fail ? known.Message : $"{db}: {known.Message}");
        if (state == null || dbType == "log" || state.CanGrow || state.PercentUsed < FixedLogWarnPercent || state.Wait is "" or "NOTHING" or "CHECKPOINT" or "OLDEST_PAGE") return null;
        var percent = state.PercentUsed.ToString("0", CultureInfo.GetCultureInfo("tr-TR"));
        return (false, $"{db}: işlem günlüğü %{percent} dolu ve log dosyası daha fazla büyüyemiyor ({state.Wait}). Dolarsa veritabanına yazılamaz ve yedek alınamaz." +
            (state.Wait == "LOG_BACKUP" ? " Gece olmadan log yedeği alın ve log yedeği işinin çalıştığına bakın." : ""));
    }
}
