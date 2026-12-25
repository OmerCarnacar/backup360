using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace Backup360.Core;

/// <summary>Görev planı: işler ve SQL Server bakım görevleri kutu olarak dizilir, oklarla birbirine bağlanır.</summary>
public sealed class Plan
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public Schedule Schedule { get; set; } = new();
    public List<PlanStep> Steps { get; set; } = new();
    public List<PlanLink> Links { get; set; } = new();
}

public sealed class PlanStep
{
    public string Key { get; set; } = Guid.NewGuid().ToString("N")[..8];
    /// <summary>job | rule | audit | checkdb | reorganize | rebuild | stats | tsql | mail</summary>
    public string Kind { get; set; } = "job";
    /// <summary>job ve rule: çalıştırılacak iş. SQL görevleri: sunucu bağlantısı alınacak SQL Server işi.</summary>
    public long RefId { get; set; }
    /// <summary>SQL görevinin veritabanları; boşsa bütün kullanıcı veritabanları (tsql: master).</summary>
    public List<string> Databases { get; set; } = new();
    /// <summary>tsql: komut; mail: ileti.</summary>
    public string Text { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
}

/// <summary>Ok. When: success (başarılıysa) | failure (hata olursa) | always (her durumda).</summary>
public sealed class PlanLink
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public string When { get; set; } = "success";
}

public sealed record PlanStepState(string Status, string Detail, string Started, string Ended);

public static class Plans
{
    public static readonly (string Kind, string Label, string Hint)[] SqlTasks =
    {
        ("checkdb", "Bütünlük denetimi (CHECKDB)", "Veritabanında bozulma var mı bakar, hiçbir şeyi değiştirmez. Diski yoğun kullanır; gece çalıştırın."),
        ("reorganize", "Dizinleri düzenle", "%5 ve üzeri dağılmış büyük dizinleri düzenler (REORGANIZE). Tabloları kilitlemez."),
        ("rebuild", "Dizinleri yeniden oluştur", "%30 ve üzeri dağılmış büyük dizinleri baştan kurar (REBUILD). Enterprise dışındaki sürümlerde tabloyu kilitler; günlüğü ve sonraki log yedeğini büyütür."),
        ("stats", "İstatistikleri güncelle", "Değişen tabloların sorgu istatistiklerini yeniler (sp_updatestats)."),
        ("tsql", "T-SQL komutu çalıştır", "Yazdığınız komutu seçtiğiniz veritabanlarında çalıştırır. Komutu önce elle deneyin."),
    };

    public static bool IsSql(string kind) => SqlTasks.Any(t => t.Kind == kind);

    public static string Label(string kind) => kind switch
    {
        "job" => "Backup360 işi", "rule" => "Klasör taşıma", "audit" => "Yedek denetimi", "mail" => "E-posta gönder",
        _ => SqlTasks.FirstOrDefault(t => t.Kind == kind).Label ?? kind,
    };

    /// <summary>Kutunun başlığı ve alt satırı. İş silinmişse başlıkta görünür.</summary>
    public static (string Title, string Sub) Describe(PlanStep s)
    {
        switch (s.Kind)
        {
            case "job": return Db.GetJob(s.RefId) is { } j ? (j.Name, j.Mode switch { "database" => "SQL yedeği", "sync" => "Eşitleme", _ => "Klasör yedeği" }) : ("İş bulunamadı", "Silinmiş ya da seçilmemiş");
            case "rule": return Db.GetRule(s.RefId) is { } r ? (r.Name, "Klasör taşıma") : ("Kural bulunamadı", "Silinmiş ya da seçilmemiş");
            case "audit": return ("Yedek denetimi", "Hedefteki yedekler sağlam mı");
            case "mail": return ("E-posta gönder", s.Text.Length > 0 ? s.Text.ReplaceLineEndings(" ") : "Plan sonucunu bildirir");
        }
        var where = s.Databases.Count == 0 ? (s.Kind == "tsql" ? "master" : "Bütün veritabanları") : s.Databases.Count == 1 ? s.Databases[0] : $"{s.Databases.Count} veritabanı";
        return (Label(s.Kind), Db.GetJob(s.RefId) is { } server ? $"{server.DbServer} · {where}" : "Sunucu seçilmedi");
    }

    /// <summary>Bağlantı döngü oluşturur mu: hedeften kaynağa zaten bir yol var.</summary>
    public static bool MakesLoop(Plan p, string from, string to)
    {
        var (seen, stack) = (new HashSet<string>(), new Stack<string>(new[] { to }));
        while (stack.TryPop(out var at))
        {
            if (at == from) return true;
            if (!seen.Add(at)) continue;
            foreach (var l in p.Links.Where(l => l.From == at)) stack.Push(l.To);
        }
        return false;
    }

    public static void Check(Plan p)
    {
        if (string.IsNullOrWhiteSpace(p.Name)) throw new ArgumentException("Plan adı boş olamaz.");
        if (Db.Plans().Any(x => x.Id != p.Id && string.Equals(x.Name, p.Name, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("Bu adda bir plan zaten var.");
        if (p.Steps.Count == 0) throw new ArgumentException("Plana en az bir adım ekleyin: soldaki görevlerden birine tıklayın ya da sürükleyin.");
        foreach (var s in p.Steps)
        {
            if (s.Kind == "job" && Db.GetJob(s.RefId) == null) throw new ArgumentException("Bir adımın işi seçilmemiş ya da silinmiş. Kutuya tıklayıp işi seçin.");
            if (s.Kind == "rule" && Db.GetRule(s.RefId) == null) throw new ArgumentException("Bir adımın taşıma kuralı seçilmemiş ya da silinmiş.");
            if (IsSql(s.Kind) && Db.GetJob(s.RefId) is not { Mode: "database", DbEngine: "mssql" }) throw new ArgumentException($"\"{Label(s.Kind)}\" adımının sunucusunu seçin.");
            if (s.Kind == "tsql" && string.IsNullOrWhiteSpace(s.Text)) throw new ArgumentException("T-SQL adımının komutu boş.");
        }
        foreach (var l in p.Links)
            if (MakesLoop(p, l.From, l.To)) throw new ArgumentException("Oklar bir döngü oluşturuyor; plan hiç bitmezdi. Oklardan birini silin.");
    }

    private static string StateKey(long id) => "plan_state:" + id;

    /// <summary>Son (ya da süren) çalışmada adımların durumu; tasarım ekranı kutuları bununla renklendirir.</summary>
    public static Dictionary<string, PlanStepState> State(long id)
    {
        try { return Db.GetSetting(StateKey(id)) is { } json ? JsonSerializer.Deserialize<Dictionary<string, PlanStepState>>(json) ?? new() : new(); }
        catch (JsonException) { return new(); }
    }

    public static void SaveState(long id, Dictionary<string, PlanStepState> state)
    {
        // Yalnızca gösterim içindir; veritabanı o an meşgulse plan durmaz.
        try { Db.SetSetting(StateKey(id), JsonSerializer.Serialize(state)); }
        catch (Microsoft.Data.Sqlite.SqliteException) { }
    }

    public static void ForgetState(long id) => Db.DeleteSetting(StateKey(id));

    /// <summary>
    /// Hazır SQL Server bakım planı: bütünlük denetimi, dizin bakımı, istatistikler; Pazar 04:00. Tabloları kilitlemeyen
    /// REORGANIZE seçilir. Denetim hata verirse bakım yapılmaz: bozuk veritabanında dizinlere dokunulmaz.
    /// </summary>
    public static Plan Maintenance(Job server)
    {
        var plan = new Plan { Schedule = new Schedule { Type = "weekly", Days = "Sunday", Time = "04:00" } };
        var name = "SQL Server bakımı";
        for (var i = 2; Db.Plans().Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)); i++) name = $"SQL Server bakımı {i}";
        plan.Name = name;
        foreach (var kind in new[] { "checkdb", "reorganize", "stats" })
        {
            var step = new PlanStep { Kind = kind, RefId = server.Id, X = 24, Y = 24 + plan.Steps.Count * 122 };
            if (plan.Steps.LastOrDefault() is { } above) plan.Links.Add(new PlanLink { From = above.Key, To = step.Key });
            plan.Steps.Add(step);
        }
        return plan;
    }

    /// <summary>Kendi zamanlaması olmayan işi kendiliğinden başlatan plan; yoksa null.</summary>
    public static Plan? Starter(Job job) =>
        job.Schedule.Type != "none" ? null : Db.Plans().FirstOrDefault(p => p.Schedule.Type != "none" && p.Steps.Any(s => s.Kind == "job" && s.RefId == job.Id));

    /// <summary>İşi başlatan zamanlama: kendisininki, "Elle" ise onu çalıştıran planınki.</summary>
    public static Schedule ScheduleOf(Job job) => Starter(job)?.Schedule ?? job.Schedule;

    /// <summary>
    /// Günlük ya da haftalık plan mesai saatinde kendiliğinden başlayamıyorsa başlayabileceği an. Plan bütün olarak bekler:
    /// yalnızca ilk işi ertelenseydi ardındaki adımlar o gün hiç çalışmazdı. Sık çalışan planda adımlar tek tek ertelenir.
    /// </summary>
    public static DateTime? Blocks(Plan p, DateTime now) =>
        TaskPlanner.LastDue(p.Schedule, now) != null && p.Steps.Any(s => s.Kind is "audit" or "checkdb" or "reorganize" or "rebuild" or "stats"
            || (s.Kind == "job" && Db.GetJob(s.RefId) is { } j && WorkHours.Covers(j))) ? WorkHours.EndOf(WorkHours.Load(), now) : null;

    /// <summary>İşi ya da sunucu bağlantısını kullanan planların adları.</summary>
    public static List<string> Using(string kind, long id) =>
        Db.Plans().Where(p => p.Steps.Any(s => s.RefId == id && (s.Kind == kind || (kind == "job" && IsSql(s.Kind))))).Select(p => p.Name).ToList();
}

/// <summary>
/// Planı çalıştırır. Adımlar birer birer yürür: ok geldiği adım bitmeden sonraki başlamaz. Bir adıma gelen "başarılıysa" ve
/// "her durumda" oklarının hepsi, "hata olursa" oklarının ise en az biri sağlanmalıdır; sağlanmazsa adım atlanır.
/// </summary>
public static class PlanRunner
{
    /// <summary>İşi çalıştırıp sonucunu döndürür. Varsayılan: ayrı süreç (işin kendi kilidi, günlüğü ve durdurması geçerli kalır).</summary>
    public static Func<string, long, Action<string>, CancellationToken, Task<BackupRunner.Outcome>> RunChild { get; set; } = StartProcessAsync;

    private const string NotStarted = "İş başlatılamadı; ayrıntı günlükte.";
    private static bool Ok(string status) => status is "success" or "warning";
    private static bool Bad(string status) => status is "failed" or "corrupt" or "ransomware" or "canceled";

    /// <summary>Adım çalışacak mı. Kaynağı atlanan ya da ertelenen ok sağlanmış sayılmaz.</summary>
    public static bool ShouldRun(IEnumerable<(string When, string Status)> incoming)
    {
        var list = incoming.ToList();
        var failures = list.Where(l => l.When == "failure").ToList();
        return list.Where(l => l.When != "failure").All(l => l.When == "always" ? Ok(l.Status) || Bad(l.Status) : Ok(l.Status))
               && (failures.Count == 0 || failures.Any(l => Bad(l.Status)));
    }

    /// <summary>Sıradaki adım: bütün kaynakları bitmiş olanlardan ekranda en üstteki.</summary>
    public static PlanStep? Next(Plan p, IReadOnlyDictionary<string, string> done) =>
        p.Steps.Where(s => !done.ContainsKey(s.Key) && p.Links.Where(l => l.To == s.Key).All(l => done.ContainsKey(l.From)))
            .OrderBy(s => s.Y).ThenBy(s => s.X).FirstOrDefault();

    public static async Task<BackupRunner.Outcome> RunAsync(long planId, Action<string>? ui, CancellationToken ct)
    {
        var plan = Db.GetPlan(planId) ?? throw new InvalidOperationException($"Plan bulunamadı: {planId}");
        // Çalışma kaydı açılmaz: koruma görevi mesai bitince planı kaçırılmış sayıp başlatır.
        if (!RunLog.ByUser && Plans.Blocks(plan, DateTime.Now) is { } until)
        {
            using var note = new RunLog("Zamanlama", null);
            note.Write($"Görev planı mesai koruması nedeniyle {until:HH\\:mm} sonrasına ertelendi: {plan.Name}");
            return new("deferred", "Mesai saatinde kendiliğinden başlatılmadı", 0);
        }
        using var gate = RunGate.TryEnter($"plan-{planId}");
        if (gate == null) return new("skipped", "Zaten çalışıyor", 0);
        // Ucu silinmiş adıma giden ok planı kilitlemesin.
        plan.Links.RemoveAll(l => plan.Steps.All(s => s.Key != l.From) || plan.Steps.All(s => s.Key != l.To));

        using var log = new RunLog($"Görev planı: {plan.Name}", ui, "plan", plan.Id, plan.Name, "plan");
        log.Write(RunLog.StartedBy("görev planı", plan.Name, TaskPlanner.LastDue(plan.Schedule, DateTime.Now)));
        Db.CloseOrphanRuns("plan", plan.Id);
        var runId = Db.StartRun("plan", plan.Id, plan.Name);
        log.AttachRun(runId);
        var started = DateTime.Now;
        var outcome = new BackupRunner.Outcome("failed", "", 0);
        var states = plan.Steps.ToDictionary(s => s.Key, _ => new PlanStepState("waiting", "", "", ""));
        Plans.SaveState(plan.Id, states);
        try
        {
            outcome = await StepsAsync(plan, states, log, ct);
            return outcome;
        }
        catch (OperationCanceledException)
        {
            log.Write("İptal edildi.");
            outcome = new("canceled", "Kullanıcı iptal etti", 0);
            return outcome;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            log.Write("HATA: " + RunLog.Describe(e));
            log.Trace(e);
            outcome = new("failed", RunLog.Describe(e), 0);
            return outcome;
        }
        finally
        {
            foreach (var (key, s) in states.ToList())
                if (s.Status is "waiting" or "running") states[key] = s with { Status = s.Status == "running" ? "canceled" : "skipped", Ended = Clock() };
            Plans.SaveState(plan.Id, states);
            await BackupRunner.CloseRunAsync(() => Db.FinishRun(runId, outcome.Status, outcome.Detail, outcome.Bytes), log.Write);
            await Notifier.ReportAsync("Görev planı", plan.Name, outcome.Status, outcome.Detail, started, outcome.Bytes, log.Write);
            log.FinishResources();
            log.Write(RunLog.Summary(outcome.Status, outcome.Detail, outcome.Bytes, started));
        }
    }

    private static string Clock() => DateTime.Now.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<BackupRunner.Outcome> StepsAsync(Plan plan, Dictionary<string, PlanStepState> states, RunLog log, CancellationToken ct)
    {
        var done = new Dictionary<string, string>();
        var report = new List<string>();
        long bytes = 0;
        while (Next(plan, done) is { } step)
        {
            ct.ThrowIfCancellationRequested();
            var title = Plans.Describe(step).Title;
            // Günlükteki "[ad] HATA" kaydı sorunlara düşer; aynı ad "tamam" olunca kapanır.
            var item = $"{plan.Steps.IndexOf(step) + 1}. {title.Replace(']', ')')}";
            var incoming = plan.Links.Where(l => l.To == step.Key).Select(l => (l.When, done[l.From])).ToList();
            if (!ShouldRun(incoming))
            {
                log.Write($"[{item}] atlandı: ok koşulu sağlanmadı.");
                (done[step.Key], states[step.Key]) = ("skipped", new("skipped", "Ok koşulu sağlanmadı", "", Clock()));
                Plans.SaveState(plan.Id, states);
                report.Add($"{item}: atlandı");
                continue;
            }

            log.Update(l => { l.Stage = "plan"; l.Item = title; l.Step = done.Count + 1; l.Steps = plan.Steps.Count; l.Percent = -1; });
            log.Write($"[{item}] başladı...");
            var begin = Clock();
            states[step.Key] = new("running", "", begin, "");
            Plans.SaveState(plan.Id, states);
            BackupRunner.Outcome result;
            var reported = false;   // işin hatası kendi günlüğünde ve Sorunlar'da zaten var; plan aynı hatayı ikinci kez açmaz
            try { result = await RunStepAsync(step, plan, item, report, log, ct); reported = step.Kind is "job" or "rule" or "audit" && result.Detail != NotStarted; }
            catch (Exception e) when (ct.IsCancellationRequested && e is OperationCanceledException or SqlException) { throw new OperationCanceledException(ct); }
            catch (Exception e) when (e is not OutOfMemoryException)   // iptal istenmeden gelen zaman aşımı adımın hatasıdır, planı "iptal edildi" yapmaz
           
            {
                log.Trace(e);
                result = new("failed", RunLog.Describe(e), 0);
            }
            ct.ThrowIfCancellationRequested();

            if (Bad(result.Status) && reported) log.Write($"  not: {item} hatayla bitti: {result.Detail}");
            else if (Bad(result.Status)) log.Write($"[{item}] HATA: {(result.Detail.Length > 0 ? result.Detail : "adım başarısız oldu")}");
            else if (Ok(result.Status)) log.Write($"[{item}] tamam.");
            else log.Write($"  not: {item}: {result.Detail}");
            if (result.Status == "warning") log.Write($"  not: {item} uyarıyla bitti: {result.Detail}");
            bytes += result.Bytes;
            done[step.Key] = result.Status;
            states[step.Key] = new(result.Status, result.Detail, begin, Clock());
            Plans.SaveState(plan.Id, states);
            report.Add($"{item}: {(Ok(result.Status) ? "tamam" : Bad(result.Status) ? "HATA" : "çalışmadı")}{(result.Detail.Length > 0 ? " - " + result.Detail : "")}");
        }

        var failed = done.Values.Count(Bad);
        var ran = done.Values.Count(Ok);
        var text = $"{plan.Steps.Count} adım: {ran} tamam" + (failed > 0 ? $", {failed} hatalı" : "") + (done.Count - ran - failed is > 0 and var other ? $", {other} atlandı" : "");
        return new(failed > 0 ? "failed" : done.Values.Any(v => v is "warning" or "deferred") ? "warning" : "success", text, bytes);
    }

    private static async Task<BackupRunner.Outcome> RunStepAsync(PlanStep s, Plan plan, string item, List<string> report, RunLog log, CancellationToken ct)
    {
        switch (s.Kind)
        {
            case "job" when Db.GetJob(s.RefId) == null: throw new InvalidOperationException("Adımın işi silinmiş. Planı düzenleyip başka bir iş seçin.");
            case "rule" when Db.GetRule(s.RefId) == null: throw new InvalidOperationException("Adımın taşıma kuralı silinmiş. Planı düzenleyin.");
            case "job" or "rule": return await RunChild(s.Kind, s.RefId, log.Write, ct);
            case "audit": return await RunChild("audit", 0, log.Write, ct);
            case "mail":
                var body = $"Plan      : {plan.Name}\nBilgisayar: {Environment.MachineName}\nZaman     : {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n\n" +
                           (s.Text.Trim().Length > 0 ? s.Text.Trim() + "\n\n" : "") + "Biten adımlar:\n" + (report.Count > 0 ? string.Join("\n", report) : "yok");
                await Notifier.SendAsync(Notifier.Load(), $"[Backup360] {plan.Name}", body, ct);
                return new("success", "", 0);
            case var kind when Plans.IsSql(kind): return await PlanSql.RunAsync(s, item, log, ct);
            default: throw new InvalidOperationException($"Bu sürümün tanımadığı adım türü: {s.Kind}");
        }
    }

    private static bool IsRunning(string kind, long id) => LiveFiles.ReadAll().Any(l => l.Kind == kind && l.RefId == id);

    private static async Task<BackupRunner.Outcome> StartProcessAsync(string kind, long id, Action<string> log, CancellationToken ct)
    {
        BackupRunner.Outcome Last() => Db.LastRun(kind, id) is { } r ? new(r.Status, r.Detail, r.Bytes) : new("failed", "Çalışma kaydı bulunamadı", 0);
        if (IsRunning(kind, id))
        {
            log("  not: bu iş zaten çalışıyor; ikinci kez başlatılmadı, bitmesi bekleniyor.");
            while (IsRunning(kind, id)) await Task.Delay(TimeSpan.FromSeconds(3), ct);
            return Last();
        }
        var before = Db.LastRun(kind, id)?.Id ?? 0;
        var psi = new ProcessStartInfo(AppPaths.ExePath, kind == "audit" ? "--run-audit quick" : $"--run-{kind} {id}") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppPaths.BaseDir };
        // Planı kullanıcı başlattıysa işler de onun başlattığı gibi yürür (mesai koruması ertelemez).
        if (!RunLog.ByUser) psi.Environment[RunLog.TriggerVariable] = "plan";
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("İş başlatılamadı.");
        try { await process.WaitForExitAsync(ct); }
        catch (OperationCanceledException)
        {
            // İş kendi durdurma yoluyla biter: yarım dosya bırakmaz. Yeni başlayan süreç ilk isteği silebilir, bu yüzden yinelenir.
            for (var i = 0; i < 24 && !process.HasExited; i++)
            {
                Launcher.Cancel(kind, id);
                process.WaitForExit(5000);
            }
            throw;
        }
        if ((Db.LastRun(kind, id)?.Id ?? 0) > before) return Last();
        // Tam o anda zamanlayıcı başlattıysa bizimki "zaten çalışıyor" deyip çıkmıştır: süreni bekle.
        if (IsRunning(kind, id)) return await StartProcessAsync(kind, id, log, ct);
        if (process.ExitCode != 0) return new("failed", NotStarted, 0);
        if (kind == "audit") return new("deferred", "Mesai saatinde olduğu için yedek denetimi başlatılmadı", 0);
        return kind == "rule" ? new("success", "Taşınacak yeni dosya yoktu", 0) : new("deferred", "İş mesai saatinde olduğu için ertelendi; mesai bitince kendiliğinden başlar.", 0);
    }
}

/// <summary>Planın SQL Server görevleri. Bir veritabanındaki hata diğerlerini durdurmaz; adım sonunda hatalı sayılır.</summary>
public static class PlanSql
{
    /// <summary>Bundan küçük dizinlerde (sayfa) dağılma hızı etkilemez; SQL Server'ın genel önerisi 1000'dir.</summary>
    public static int MinPages { get; set; } = 1000;

    private static readonly Regex Go = new(@"^[ \t]*GO[ \t]*;?[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static List<string> Batches(string sql) => Go.Split(sql).Select(b => b.Trim()).Where(b => b.Length > 0).ToList();

    private static string Q(string name) => "[" + name.Replace("]", "]]") + "]";

    public static async Task<BackupRunner.Outcome> RunAsync(PlanStep s, string item, RunLog log, CancellationToken ct)
    {
        var server = Db.GetJob(s.RefId) ?? throw new InvalidOperationException("Adımın sunucusu bulunamadı: bağlantısı kullanılan iş silinmiş. Planı düzenleyin.");
        var names = new List<string>();
        var notes = 0;
        if (s.Kind == "tsql" && s.Databases.Count == 0) names.Add("master");
        else
        {
            (server.DbAll, server.DbNames) = (s.Databases.Count == 0, s.Databases);
            var all = MsSql.Select(server, await MsSql.ListAsync(server, ct)).ToList();
            if (s.Databases.FirstOrDefault(n => all.All(d => !string.Equals(d.Name, n, StringComparison.OrdinalIgnoreCase))) is { } missing)
                throw new InvalidOperationException($"Sunucuda bu veritabanı yok: {missing}");
            var locked = s.Kind is "checkdb" or "tsql" ? new() : await ReadOnlyAsync(server, ct);
            foreach (var d in all)
            {
                // Always On ikincilinde veritabanı yazılamaz; bakım birincilde yapılır ve buraya kendiliğinden yansır.
                var why = string.Equals(d.Role, "SECONDARY", StringComparison.OrdinalIgnoreCase) ? "Always On ikincil replikası, bakım birincilde yapılır"
                    : !string.Equals(d.State, "ONLINE", StringComparison.OrdinalIgnoreCase) ? $"çevrimiçi değil ({d.State})"
                    : locked.Contains(d.Name) ? "salt okunur" : null;
                if (why == null) names.Add(d.Name);
                else { notes++; log.Write($"  {d.Name} atlandı: {why}."); }
            }
        }

        var errors = new List<string>();
        var done = 0;
        foreach (var name in names)
        {
            ct.ThrowIfCancellationRequested();
            log.Update(l => { l.Item = $"{Plans.Label(s.Kind)}: {name}"; });
            try
            {
                await using var c = await MsSql.OpenAsync(server, ct);
                c.ChangeDatabase(name);
                c.InfoMessage += (_, e) => { if (s.Kind == "tsql") log.Write("    SQL: " + Short(e.Message)); };
                switch (s.Kind)
                {
                    case "checkdb": await Exec(c, $"DBCC CHECKDB ({Q(name)}) WITH NO_INFOMSGS, ALL_ERRORMSGS", ct); break;
                    case "stats": await Exec(c, "EXEC sp_updatestats", ct); break;
                    case "tsql": foreach (var batch in Batches(s.Text)) await Exec(c, batch, ct); break;
                    default: log.Write($"  {name}: {await IndexesAsync(c, s.Kind == "rebuild", log, ct)}"); break;
                }
                done++;
                log.Write($"[{item} · {name}] tamam.");
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is SqlException or InvalidOperationException)
            {
                errors.Add(name);
                log.Write($"[{item} · {name}] HATA: {Short(e.Message)}");
            }
        }
        if (errors.Count > 0) return new("failed", $"{errors.Count} veritabanında hata: {string.Join(", ", errors.Take(5))}", 0);
        return new("success", $"{done} veritabanı" + (notes > 0 ? $", {notes} atlandı" : ""), 0);
    }

    private static string Short(string text)
    {
        var line = string.Join(" ", text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(3));
        return line.Length > 400 ? line[..400] + "…" : line;
    }

    private static async Task Exec(SqlConnection c, string sql, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 0 };   // büyük veritabanında saatler sürebilir; "Durdur" keser
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<HashSet<string>> ReadOnlyAsync(Job server, CancellationToken ct)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var c = await MsSql.OpenAsync(server, ct);
        await using var cmd = new SqlCommand("SELECT name FROM sys.databases WHERE is_read_only = 1", c);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) set.Add(r.GetString(0));
        return set;
    }

    private const string FragmentQuery = """
        SELECT s.name, o.name, i.name, ps.partition_number,
               (SELECT COUNT(*) FROM sys.partitions p WHERE p.object_id = i.object_id AND p.index_id = i.index_id)
        FROM sys.dm_db_index_physical_stats(DB_ID(), NULL, NULL, NULL, 'LIMITED') ps
        JOIN sys.indexes i ON i.object_id = ps.object_id AND i.index_id = ps.index_id
        JOIN sys.objects o ON o.object_id = i.object_id
        JOIN sys.schemas s ON s.schema_id = o.schema_id
        WHERE ps.index_id > 0 AND ps.alloc_unit_type_desc = 'IN_ROW_DATA' AND ps.page_count >= @pages AND ps.avg_fragmentation_in_percent >= @frag
          AND i.type IN (1, 2) AND i.is_disabled = 0 AND i.is_hypothetical = 0 AND o.is_ms_shipped = 0 AND (@rebuild = 1 OR i.allow_page_locks = 1)
        ORDER BY ps.page_count DESC
        """;

    /// <summary>Çevrimiçi yeniden oluşturma yalnızca Enterprise/Developer ve Azure sürümlerinde vardır.</summary>
    private static async Task<string> IndexesAsync(SqlConnection c, bool rebuild, RunLog log, CancellationToken ct)
    {
        var list = new List<(string Table, string Index, string Partition)>();
        await using (var cmd = new SqlCommand(FragmentQuery, c) { CommandTimeout = 0 })
        {
            cmd.Parameters.AddWithValue("@pages", MinPages);
            cmd.Parameters.AddWithValue("@frag", rebuild ? 30.0 : 5.0);
            cmd.Parameters.AddWithValue("@rebuild", rebuild ? 1 : 0);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                list.Add(($"{Q(r.GetString(0))}.{Q(r.GetString(1))}", Q(r.GetString(2)), r.GetInt32(4) > 1 ? $" PARTITION = {r.GetInt32(3)}" : ""));
        }
        if (list.Count == 0) return "bakım gerektiren dizin yok";
        var online = false;
        if (rebuild)
        {
            await using var edition = new SqlCommand("SELECT CAST(SERVERPROPERTY('EngineEdition') AS int)", c);
            online = Convert.ToInt32(await edition.ExecuteScalarAsync(ct)) is 3 or 5 or 8;
        }
        int done = 0, failed = 0;
        foreach (var (table, index, partition) in list)
        {
            ct.ThrowIfCancellationRequested();
            var alter = $"ALTER INDEX {index} ON {table} ";
            try
            {
                if (!rebuild) await Exec(c, alter + "REORGANIZE" + partition, ct);
                else
                    try { await Exec(c, alter + "REBUILD" + partition + (online ? " WITH (ONLINE = ON)" : ""), ct); }
                    catch (SqlException e) when (online && e.Number == 2725)
                    {
                        // Bu dizin çevrimiçi kurulamıyor (ör. eski metin sütunu): tabloyu kilitlemek yerine düzenlenir.
                        await Exec(c, alter + "REORGANIZE" + partition, ct);
                    }
                done++;
            }
            catch (SqlException e) when (!ct.IsCancellationRequested && c.State == System.Data.ConnectionState.Open)
            {
                failed++;
                log.Write($"  not: {table}.{index}: {Short(e.Message)}");
            }
        }
        if (failed > 0) throw new InvalidOperationException($"{failed} dizinin bakımı yapılamadı, {done} dizin tamam. Ayrıntı günlükte.");
        return $"{done} dizinin bakımı yapıldı";
    }
}
