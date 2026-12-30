using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace Backup360.Core;

public static class BackupRunner
{
    public sealed record Outcome(string Status, string Detail, long Bytes);

    /// <summary>RemotePath: klasör olarak gönderimde gün klasörünün altındaki yol.</summary>
    /// <param name="Stamp">Arşiv adındaki zaman; boşsa çalışmanınki. Bekleyen log yedeği kendi alındığı zamanla arşivlenir.</param>
    /// <param name="Settled">Öğe tüm biçim ve hedeflerde bitince (başarılı mı) çalışır.</param>
    private sealed record Item(string Name, List<string> Paths, string? DateFolder, string? Fingerprint, string? RemotePath = null, bool Compressed = false,
        string? Stamp = null, Action<bool>? Settled = null);

    /// <summary>Sıkıştırılmış, gönderim sırasında bekleyen arşiv.</summary>
    private sealed record Packed(Item Item, FormatDef Format, string Label, string File, ItemTracker Tracker);

    /// <summary>
    /// Aynı anda gönderilen dosya ve sırada bekleyen sıkıştırılmış arşiv sayısı. Bulut ya da sunucu hedefi olan işte
    /// 4 dosya birlikte gönderilir, sırada en çok 1 arşiv bekler; yalnızca yerel/ağ hedefli işte eskisi gibi 2 ve 3.
    /// Önceden her işte 2 dosya gönderiliyordu: yavaş bağlantıda tek dosyanın akışı hattı dolduramıyordu. Diskteki
    /// geçici dosya sayısı değişmez: gönderilen + bekleyen + sıkıştırılan en çok 6.
    /// </summary>
    public static (int Workers, int Queue) Parallelism(Job job) =>
        job.Targets.Any(t => Cloud.LocalRoot(t) == null) ? (4, 1) : (2, 3);

    /// <summary>Elle başlatırken "tam yedek" seçimi bu işte anlamlı mı: iş değişmeyeni atlıyor ya da fark yedeği alıyorsa.</summary>
    public static bool CanForceFull(Job job) => Differential.Applies(job) || (job.Mode == "dated" && job.OnlyChanged);

    /// <summary>
    /// İş bugün zaten yedek aldıysa o çalışma: elle yeniden başlatılırken bugünkü eski yedeklerin silinip silinmeyeceği sorulur.
    /// Eşitleme ve kopyalamada eski yedek yoktur; SQL fark ve log yedekleri geri yükleme zinciridir; "günde bir yedek" açıksa
    /// zaten kendiliğinden silinir. Bu işlerde null döner.
    /// </summary>
    public static RunRecord? TodaysBackup(Job job, DateTime now)
    {
        if (job.OnePerDay || !(job.Mode is "archive" or "dated" || (job.Mode == "database" && job.DbType == "full"))) return null;
        var today = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return Db.RunsOf("job", job.Id).FirstOrDefault(r => r.Bytes > 0 && r.Status is "success" or "warning" && r.Started.StartsWith(today, StringComparison.Ordinal));
    }

    /// <summary>Verilen günün, daha yenisi alınmış yedeklerini siler. Öğenin en yeni yedeği ve fark yedeğinin dayandığı tam yedek kalır.</summary>
    private static async Task ReplaceDayAsync(Job job, DateTime day, RunLog log, CancellationToken ct)
    {
        var folder = Cloud.JobFolder(job);
        var deleted = 0;
        foreach (var target in job.Targets)
            try
            {
                if (job.Mode == "dated" && job.DatedOutput == "folder")
                    deleted += await Cloud.ApplyFolderRetentionAsync(target, folder, 0, 0, log.Write, ct, job.Sources.Count > 1 ? 3 : 2, true, day);
                else
                    foreach (var extension in Formats.RetentionKeys(job))
                        deleted += await Cloud.ApplyRetentionAsync(target, folder, extension, 0, 0, log.Write, ct, true, RetentionSuffix(job), day);
            }
            // Yeni yedek alınmıştır; eskilerin silinememesi onu başarısız göstermez.
            catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
            {
                log.Write($"  not: {target} hedefinde bugünkü eski yedekler silinemedi: {e.Message}");
            }
        log.Write(deleted > 0 ? $"İsteğiniz üzerine bugünkü {deleted} eski yedek silindi." : "Bugünkü eski yedeklerin silinmesi istendi; hedefte silinecek eski yedek yoktu.");
    }

    /// <param name="full">Fark ve "yalnızca değişenler" ayarına bakmadan her öğenin tam yedeğini alır; işin ayarı değişmez.</param>
    /// <param name="replaceToday">Yeni yedek alındıktan sonra bugünkü eski yedekleri siler.</param>
    public static async Task<Outcome> RunAsync(long jobId, Action<string>? ui, CancellationToken ct, bool full = false, bool replaceToday = false)
    {
        var job = Db.GetJob(jobId) ?? throw new InvalidOperationException($"İş bulunamadı: {jobId}");
        if (full && CanForceFull(job)) (job.FullNow, job.OnlyChanged) = (true, false);
        using var gate = RunGate.TryEnter($"job-{jobId}");
        if (gate == null)
        {
            ui?.Invoke("Bu iş zaten çalışıyor, ikinci kopya başlatılmadı.");
            return new Outcome("skipped", "Zaten çalışıyor", 0);
        }

        // Mesai koruması: elle başlatılmayan iş mesaide başlamaz, atlanmaz da; mesai bitince koruma görevi başlatır.
        if (!RunLog.ByUser && WorkHours.TryDefer(job, DateTime.Now))
        {
            ui?.Invoke("Mesai saatinde yedek başlatılmadı, ertelendi.");
            return new Outcome("deferred", "Mesai koruması: ertelendi", 0);
        }
        WorkHours.Clear(job.Id);

        using var log = new RunLog($"Yedekleme: {job.Name}", ui, "job", job.Id, job.Name, job.Mode);
        log.Write(RunLog.StartedBy("yedekleme işi", job.Name, TaskPlanner.LastDue(job.Schedule, DateTime.Now)));
        // Kilit bizdeyse bu işin "çalışıyor" görünen eski kaydı yarıda kesilmiş bir çalışmadır.
        Db.CloseOrphanRuns("job", job.Id);
        if (CpuLimit.Cores is > 0 and var cores)
            log.Write($"  Çekirdek sınırı: bütün yedek işleri birlikte en çok {cores} / {CpuLimit.MachineCores} çekirdek kullanır{(CpuLimit.SqlServerHere ? ", en düşük öncelikle" : "")}.");
        if (job.FullNow) log.Write("  Tam yedek istendi: değişmeyen öğeler atlanmaz, fark yedeği alınmaz.");
        var runId = Db.StartRun("job", job.Id, job.Name);
        log.AttachRun(runId);
        string? work = null;
        var outcome = new Outcome("failed", "", 0);
        var started = DateTime.Now;
        try
        {
            // Hazırlık da bu bloktadır: çalışma klasörü açılamazsa kayıt "çalışıyor" kalmaz, hata bildirilir.
            var space = WorkFolder.Create(job, log.Write);
            work = space.Work;
            await CheckDiskAsync(job, log);
            if (job.Mode != "database" && RansomGuard.Enabled && job.Sources.Count > 0)
            {
                Stage(log, "scan", "Fidye yazılımı kontrolü");
                var guard = await Task.Run(() => RansomGuard.Scan(job.Sources, DateTime.Now.AddDays(-30), ct), ct);
                if (guard.Alarm) throw new RansomwareException(RansomGuard.Describe(guard));
            }
            outcome = job.Mode switch
            {
                "mirror" => await MirrorAsync(job, log, ct),
                "database" => await DatabaseAsync(job, space, log, ct),
                "sync" => await SyncAsync(job, log, ct),
                _ => await ArchiveAsync(job, space, log, ct),
            };
            if (replaceToday && (outcome.Status is "success" or "warning")) await ReplaceDayAsync(job, started, log, ct);
            return outcome;
        }
        catch (SessionEndingException)
        {
            // Kalan öğeler tek tek "hata" yazılmaz; iş sonraki açılışta kaldığı yerden sürer.
            log.Write("Oturum kapanıyor; çalışma yarıda kesildi, tamamlanan yedekler korundu.");
            outcome = new Outcome("failed", Db.Interrupted, 0);
            return outcome;
        }
        catch (OperationCanceledException)
        {
            log.Write("İptal edildi.");
            outcome = new Outcome("canceled", "Kullanıcı iptal etti", 0);
            return outcome;
        }
        catch (RansomwareException e)
        {
            log.Write("DURDURULDU, fidye yazılımı şüphesi: " + e.Message);
            outcome = new Outcome("ransomware", "Yedekleme durduruldu, hedefteki yedeklere dokunulmadı. " + e.Message, 0);
            return outcome;
        }
        catch (Exception e)
        {
            log.Write("HATA: " + RunLog.Describe(e));
            log.Trace(e);
            outcome = new Outcome("failed", RunLog.Describe(e), 0);
            return outcome;
        }
        finally
        {
            await CloseRunAsync(() => Db.FinishRun(runId, outcome.Status, outcome.Detail, outcome.Bytes), log.Write);
            if (work != null) Paths.TryDeleteTree(work);
            await Notifier.ReportAsync("Yedekleme", job.Name, outcome.Status, outcome.Detail, started, outcome.Bytes, log.Write);
            log.FinishResources();
            log.Write(RunLog.Summary(outcome.Status, outcome.Detail, outcome.Bytes, started));
        }
    }

    /// <summary>Çalışma sonucunu kaydeder. Veritabanı o an yazılamıyorsa birkaç kez denenir; yine olmazsa e-posta bildirimi engellenmez.</summary>
    internal static async Task CloseRunAsync(Action save, Action<string> log)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { save(); return; }
            catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException)
            {
                if (attempt < 4) { await Task.Delay(RetryPause(5)); continue; }
                log("  not: çalışma sonucu kaydedilemedi: " + e.Message);
                return;
            }
        }
    }

    /// <summary>Yeniden deneme beklemelerinin çarpanı; testler beklemeden çalışabilsin diye değiştirilebilir.</summary>
    public static double PauseScale { get; set; } = 1;

    internal static TimeSpan RetryPause(double seconds) => TimeSpan.FromSeconds(seconds * PauseScale);

    private static async Task CheckTargetsAsync(Job job, CancellationToken ct)
    {
        await Task.CompletedTask;
        var missing = job.Targets.Where(t => !Cloud.TargetExists(t)).ToList();
        // Hedeflerden biri silinmişse ötekilere yedek yine gider; eksik hedef her öğede kendi hatasını yazar.
        if (missing.Count > 0 && missing.Count == job.Targets.Count) throw new InvalidOperationException("Hedef bağlı değil: " + string.Join(", ", missing));
    }

    private static void ApplyStats(RunLog log, TransferStats s) => log.Update(l =>
    {
        l.Done = s.Bytes; l.Total = s.Total; l.Speed = s.Speed; l.Eta = s.Eta;
        l.Transfers = s.Active.ToList();
        l.Files = s.Files; l.FilesTotal = s.FilesTotal;
        if (s.Current != null) l.Item = s.Current;
        l.Percent = s.Total > 0 ? (int)(s.Bytes * 100 / s.Total) : -1;
    });

    private static void Stage(RunLog log, string stage, string item) => log.Update(l =>
    {
        l.Stage = stage; l.Item = item; l.Percent = -1; l.Speed = 0; l.Eta = -1; l.Done = 0; l.Total = 0;
    });

    private static async Task<Outcome> SyncAsync(Job job, RunLog log, CancellationToken ct)
    {
        Validation.Check(job);
        await CheckTargetsAsync(job, ct);
        var pairs = SyncPlanner.Pairs(job);
        var stamp = Cloud.Stamp();
        var errors = new List<string>();
        var count = pairs.Count;
        if (RansomGuard.Enabled)
        {
            Stage(log, "scan", "Toplu değişim kontrolü");
            foreach (var pair in pairs.Where(p => Directory.Exists(p.Source)).ToList())
            {
                DiffResult diff;
                try { diff = await SyncPlanner.DiffAsync(pair, job.Excludes, ct, sizeOnly: true); }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // Karşılaştırılamayan eşleşme güvenlik gereği aktarılmaz; diğer eşleşmeler sürer.
                    log.Write($"HATA: {pair.Source}: {e.Message}");
                    errors.Add($"{pair.Source}: {e.Message}");
                    pairs.Remove(pair);
                    continue;
                }
                if (RansomGuard.IsMassChange(diff))
                    throw new RansomwareException($"{pair.Source}: dosyaların yarısından fazlası bir anda değişmiş veya kaybolmuş ({diff.Count(SyncPlanner.Changed)} değişen, {diff.Count(SyncPlanner.Extra)} kayıp, {diff.Count(SyncPlanner.Same)} aynı).");
            }
        }
        long total = 0;
        for (var i = 0; i < pairs.Count; i++)
        {
            var pair = pairs[i];
            var current = i + 1;
            Stage(log, "scan", pair.Source);
            log.Update(l => { l.Step = current; l.Steps = count; });
            log.Write($"Eşitleniyor: {pair.Source} -> {pair.Target}:{pair.Folder}");
            long sent = 0;
            try
            {
                Stage(log, "upload", pair.Source);
                var choice = job.ItemsOff.Count + job.ItemOrder.Count == 0 ? null
                    : new Cloud.SyncChoice(Cloud.SyncPrefix(job.Sources.Where(Directory.Exists).ToList(), pair.Source), job.ItemsOff, job.ItemOrder);
                await Cloud.SyncAsync(pair, job.MirrorDelete, job.RemoteFolder, stamp, job.Excludes, log.Write, s => { sent = s.Bytes; ApplyStats(log, s); }, ct, choice);
                total += sent;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e)
            {
                log.Write("HATA: " + e.Message);
                errors.Add(e.Message);
            }
        }
        var status = errors.Count > 0 ? "failed" : "success";
        log.Write($"Bitti: {status}");
        return new Outcome(status, errors.Count > 0 ? string.Join(" ; ", errors.Take(5)) : $"{pairs.Count} eşitleme, {total / 1048576.0:0.0} MB fark aktarıldı", total);
    }

    private static async Task<Outcome> MirrorAsync(Job job, RunLog log, CancellationToken ct)
    {
        Validation.Check(job);
        await CheckTargetsAsync(job, ct);
        var folder = Cloud.JobFolder(job);
        var stamp = Cloud.Stamp();
        var errors = new List<string>();
        var warnings = false;
        long total = 0;
        var step = 0;
        var steps = job.Sources.Count * job.Targets.Count;
        foreach (var source in job.Sources)
        {
            if (!File.Exists(source) && !Directory.Exists(source))
            {
                log.Write("  uyarı: kaynak bulunamadı: " + source);
                warnings = true;
                continue;
            }
            foreach (var target in job.Targets)
            {
                step++;
                var current = step;
                Stage(log, "upload", source);
                log.Update(l => { l.Step = current; l.Steps = steps; });
                log.Write($"Birebir gönderiliyor: {source} -> {target}");
                long sent = 0;
                try
                {
                    await Cloud.MirrorAsync(source, target, folder, job.MirrorDelete, stamp, job.Excludes, log.Write, s => { sent = s.Bytes; ApplyStats(log, s); }, ct);
                    total += sent;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e)
                {
                    log.Write("HATA: " + e.Message);
                    errors.Add(e.Message);
                }
            }
        }
        var status = errors.Count > 0 ? "failed" : warnings ? "warning" : "success";
        log.Write($"Bitti: {status}");
        return new Outcome(status, errors.Count > 0 ? string.Join(" ; ", errors) : "Birebir gönderim tamamlandı", total);
    }

    /// <summary>
    /// Klasörün parmak izi: dosya sayısı, toplam boyut ve en son değişiklik. İşte hariç tutulanlar
    /// sayılmaz; böylece node_modules gibi atlanan bir klasördeki değişiklik projeyi "değişmiş" göstermez.
    /// </summary>
    /// <summary>
    /// Klasörün parmak izi; dosyalar açılmaz, yalnızca dizin bilgisi okunur. Her dosyanın göreli yolu, boyutu ve
    /// değiştirilme zamanı özetlenir: ad değiştirme, taşıma ya da eski tarihli dosyayla yer değiştirme de fark edilir.
    /// Önceden yalnızca dosya sayısı, toplam boyut ve en yeni tarih karşılaştırılıyordu; bu üçünü değiştirmeyen
    /// değişiklik (ör. dosya adını değiştirmek) "değişmedi" sayılıp yedeklenmiyordu.
    /// </summary>
    public static string Fingerprint(IEnumerable<(string Path, long Size, DateTime Written)> files)
    {
        var list = files.Select(f => $"{f.Path.Replace('\\', '/')}|{f.Size}|{f.Written.ToUniversalTime().Ticks}").ToList();
        list.Sort(StringComparer.Ordinal);
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", list))))[..32];
        return $"v2|{list.Count}|{digest}";
    }

    private static (int Count, long Size, DateTime Last, string Print) Scan(string dir, Func<string, bool> excluded)
    {
        int count = 0; long size = 0; var last = DateTime.MinValue;
        var files = new List<(string, long, DateTime)>();
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(dir));
        while (pending.Count > 0)
        {
            FileSystemInfo[] entries;
            try { entries = pending.Pop().GetFileSystemInfos(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var entry in entries)
            {
                if (entry.Attributes.HasFlag(FileAttributes.System) || excluded(entry.Name)) continue;
                if (entry is DirectoryInfo sub) pending.Push(sub);
                else if (entry is FileInfo file)
                {
                    count++;
                    size += file.Length;
                    if (file.LastWriteTime > last) last = file.LastWriteTime;
                    files.Add((Path.GetRelativePath(dir, file.FullName), file.Length, file.LastWriteTimeUtc));
                }
            }
        }
        return (count, size, last, Fingerprint(files));
    }

    private static readonly Regex StampedName = new(@"^(?<item>.+)_\d{8}-\d{6}\.[A-Za-z0-9.]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>İşin her yerel klasör hedefinde, yedeği o an diskte duran öğelerin adları. Bulut hedefleri sorgulanmaz.</summary>
    private static List<HashSet<string>> KeptLocally(Job job)
    {
        var result = new List<HashSet<string>>();
        foreach (var target in job.Targets.Where(Cloud.IsLocalPath))
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            result.Add(names);
            try
            {
                var root = new DirectoryInfo(Path.Combine(target, Cloud.JobFolder(job).Replace('/', Path.DirectorySeparatorChar)));
                if (!root.Exists) continue;
                // Yedekler ya doğrudan ya da tarih klasörünün (çok kaynakta bir alt düzey daha) içindedir.
                foreach (var entry in root.EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true }))
                {
                    if (entry is DirectoryInfo) names.Add(entry.Name);
                    // Fark yedeği tek başına geri yüklenemez: yalnızca tam yedek "yedeği var" sayılır.
                    else if (StampedName.Match(entry.Name) is { Success: true } m && Differential.Split(m.Groups["item"].Value).Base == null) names.Add(m.Groups["item"].Value);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { names.Clear(); }
        }
        return result;
    }

    /// <summary>Her alt klasör ayrı öğedir. Klasör köküne doğrudan konmuş dosyalar da atlanmaz, tek öğede toplanır.</summary>
    /// <summary>Klasör içindekiler penceresindeki bir öğe: Name işteki adı (parmak izi ve seçim bununla tutulur), Label ekrandaki adı.</summary>
    public sealed record ItemChoice(string Name, string Label, DateTime Changed);

    /// <summary>Tarih bazlı işin kaynaklarındaki öğeler, yedekte kullanılan adlarıyla; okunamayan kaynak atlanır.</summary>
    /// <summary>Tek tek yedeklenen dosyanın öğe adı; aynı adda alt klasör varsa karışmasın diye "_dosya" eklenir.</summary>
    private static string FileItem(FileInfo f, IEnumerable<DirectoryInfo> folders) =>
        Cloud.SafeName(f.Name) + (folders.Any(d => string.Equals(Cloud.SafeName(d.Name), Cloud.SafeName(f.Name), StringComparison.OrdinalIgnoreCase)) ? "_dosya" : "");

    public static List<ItemChoice> ItemChoices(IReadOnlyList<string> sources, bool eachFile = false)
    {
        var result = new List<ItemChoice>();
        foreach (var source in sources)
        {
            try
            {
                var root = new DirectoryInfo(source);
                if (!root.Exists) continue;
                var sourceName = Cloud.SafeName(Path.GetFileName(Path.TrimEndingDirectorySeparator(source)));
                var (prefix, label) = sources.Count > 1 ? (sourceName + "__", sourceName + " / ") : ("", "");
                var folders = root.EnumerateDirectories().Where(d => !d.Attributes.HasFlag(FileAttributes.System)).OrderBy(d => d.Name).ToList();
                foreach (var dir in folders)
                    result.Add(new ItemChoice(prefix + Cloud.SafeName(dir.Name), label + dir.Name, dir.LastWriteTime));
                var loose = root.EnumerateFiles().Where(f => !f.Attributes.HasFlag(FileAttributes.System)).OrderBy(f => f.Name).ToList();
                if (eachFile)
                    foreach (var f in loose) result.Add(new ItemChoice(prefix + FileItem(f, folders), label + f.Name, f.LastWriteTime));
                else if (loose.Count > 0) result.Add(new ItemChoice(prefix + "_KokDosyalar", label + "Klasörün kendi dosyaları", loose.Max(f => f.LastWriteTime)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return result;
    }

    /// <summary>Öğeleri işin öncelik sırasına dizer: sıradakiler önce, kalanlar kendi sıralarında sonra.</summary>
    public static List<T> InOrder<T>(IEnumerable<T> items, Func<T, string> name, IReadOnlyList<string> order)
    {
        var rank = order.Select((n, i) => (n, i)).GroupBy(x => x.n, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().i, StringComparer.OrdinalIgnoreCase);
        return items.Select((x, i) => (x, i)).OrderBy(p => rank.TryGetValue(name(p.x), out var r) ? r : int.MaxValue).ThenBy(p => p.i).Select(p => p.x).ToList();
    }

    private static List<Item> BuildDatedItems(Job job, string runFolder, RunLog log, Action unreadable)
    {
        var off = job.ItemsOff.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var today = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var excluded = Cloud.Excluder(job.Excludes);
        var items = new List<Item>();
        List<HashSet<string>>? kept = null;
        foreach (var source in job.Sources)
        {
            if (!Directory.Exists(source))
            {
                log.Write("  uyarı: klasör bulunamadı: " + source);
                continue;
            }
            var sourceName = Cloud.SafeName(Path.GetFileName(Path.TrimEndingDirectorySeparator(source)));
            var prefix = job.Sources.Count > 1 ? sourceName + "__" : "";
            var parent = job.Sources.Count > 1 ? sourceName + "/" : "";
            List<DirectoryInfo> folders;
            List<FileInfo> loose;
            try
            {
                var root = new DirectoryInfo(source);
                folders = root.EnumerateDirectories().Where(d => !d.Attributes.HasFlag(FileAttributes.System)).OrderBy(d => d.Name).ToList();
                loose = root.EnumerateFiles().Where(f => !f.Attributes.HasFlag(FileAttributes.System)).ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Okunamayan bir kaynak diğer kaynakların yedeğini durdurmaz.
                log.Write($"  uyarı: klasör okunamadı: {source}: {e.Message}");
                unreadable();
                continue;
            }
            foreach (var dir in folders)
            {
                var (count, size, last, print) = Scan(dir.FullName, excluded);
                if (count == 0) { log.Write($"  boş klasör atlandı: {dir.Name}"); continue; }
                Add(prefix + Cloud.SafeName(dir.Name), parent + Cloud.SafeName(dir.Name), new List<string> { dir.FullName }, last, print, $"{count}|{size}|{last.Ticks}");
            }
            if (job.EachFile)
                // Her dosya ayrı öğe: seçilip sıralanabilir, değişmeyen dosya atlanır.
                foreach (var f in loose.OrderBy(f => f.Name))
                    Add(prefix + FileItem(f, folders), parent + FileItem(f, folders), new List<string> { f.FullName }, f.LastWriteTime,
                        Fingerprint(new[] { (f.Name, f.Length, f.LastWriteTimeUtc) }), "");
            else if (loose.Count > 0)
                Add(prefix + "_KokDosyalar", parent + "_KokDosyalar", loose.Select(f => f.FullName).ToList(), loose.Max(f => f.LastWriteTime), Fingerprint(loose.Select(f => (f.Name, f.Length, f.LastWriteTimeUtc))),
                    $"{loose.Count}|{loose.Sum(f => f.Length)}|{loose.Max(f => f.LastWriteTime).Ticks}");
        }
        // Öncelik sırası: yukarı taşınan öğe önce sıkıştırılır ve gönderilir.
        return InOrder(items, i => i.Name, job.ItemOrder);

        void Add(string name, string remotePath, List<string> paths, DateTime last, string fingerprint, string legacy)
        {
            if (off.Contains(name))
            {
                log.Write($"  seçilmedi, atlandı: {name}");
                return;
            }
            if (job.DaysFilter > 0 && last < DateTime.Now.AddDays(-job.DaysFilter))
            {
                log.Write($"  son {job.DaysFilter} günde değişmedi, atlandı: {name}");
                return;
            }
            var stored = job.OnlyChanged ? Db.GetFingerprint(job.Id, name) : null;
            // Önceki sürümün kaydı (sayı|boyut|tarih) tutuyorsa güncelleme yüzünden her şey baştan yedeklenmez:
            // bir kez değişmedi sayılır ve kayıt yeni biçime çevrilir.
            if (stored != null && stored == legacy)
            {
                Db.SetFingerprint(job.Id, name, fingerprint);
                stored = fingerprint;
            }
            if (job.OnlyChanged && stored == fingerprint)
            {
                // Değişmeyen klasör ancak yedeği hâlâ yerindeyse atlanır; yedek silinmişse yeniden alınır.
                kept ??= KeptLocally(job);
                if (kept.All(set => set.Contains(name)))
                {
                    log.Write($"  değişmedi, atlandı: {name}");
                    return;
                }
                log.Write($"  değişmedi ama yerel yedeği bulunamadı, yeniden alınıyor: {name}");
            }
            var date = !job.UseDateFolder ? runFolder : job.DateBy == "folder" ? last.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : today;
            items.Add(new Item(name, paths, date, fingerprint, remotePath));
        }
    }

    /// <summary>Eski yerel kopyaların temizliği; yapılamaması alınmış yedeği başarısız göstermez.</summary>
    private static void PruneStore(WorkSpace space, RunLog log)
    {
        try { WorkFolder.Prune(space.Store, WorkFolder.KeepDays, DateTime.Today, log.Write); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.Write("  not: eski yerel kopyalar temizlenemedi: " + e.Message); }
    }

    private static async Task<Outcome> ArchiveAsync(Job job, WorkSpace space, RunLog log, CancellationToken ct)
    {
        var (work, runFolder) = (space.Work, WorkFolder.RunFolder());
        Validation.Check(job);
        await CheckTargetsAsync(job, ct);
        var password = Secrets.Unprotect(job.PasswordEnc);
        var baseFolder = Cloud.JobFolder(job);
        var stamp = Cloud.Stamp();
        var warnings = false;

        List<Item> items;
        if (job.Mode == "dated")
        {
            if (!job.Sources.Any(Directory.Exists)) throw new IOException("Kaynak klasörlerin hiçbiri bulunamadı.");
            warnings = !job.Sources.All(Directory.Exists);
            Stage(log, "scan", "Klasörler taranıyor");
            items = BuildDatedItems(job, runFolder, log, () => warnings = true);
        }
        else
        {
            var present = job.Sources.Where(s => File.Exists(s) || Directory.Exists(s)).ToList();
            foreach (var missing in job.Sources.Except(present)) log.Write("  uyarı: kaynak bulunamadı: " + missing);
            if (present.Count == 0) throw new IOException("Kaynakların hiçbiri bulunamadı.");
            warnings = present.Count != job.Sources.Count;
            items = new List<Item> { new(Cloud.SafeName(job.Name), present, null, null) };
        }

        if (items.Count == 0)
        {
            log.Write("Gönderilecek yeni veya değişmiş klasör yok.");
            return new Outcome(warnings ? "warning" : "success", "Değişiklik yok", 0);
        }

        if (job.Mode == "dated" && job.DatedOutput == "folder")
            return await SendFoldersAsync(job, items, baseFolder, stamp, warnings, work, log, ct);

        var run = new ItemRun(job, work, baseFolder, stamp, password, log, items.Count * job.Formats.Count) { Warnings = warnings, LocalFolder = WorkFolder.RunDirectory(space.Store, runFolder) };
        await RunPipelineAsync(run, async () => { foreach (var item in items) await CompressItemAsync(run, item, ct); }, ct);
        PruneStore(space, log);
        return Finish(run, $"{items.Count} öğe, {job.Formats.Count} format, {job.Targets.Count} hedef");
    }

    /// <summary>Alt klasörleri sıkıştırmadan tarih klasörlerine gönderir.</summary>
    private static async Task<Outcome> SendFoldersAsync(Job job, List<Item> items, string baseFolder, string stamp, bool warnings, string work, RunLog log, CancellationToken ct)
    {
        var run = new ItemRun(job, work, baseFolder, stamp, null, log, items.Count * job.Targets.Count) { Warnings = warnings };
        foreach (var item in items)
        {
            var dateFolder = item.DateFolder == null ? baseFolder : $"{baseFolder}/{item.DateFolder}";
            var itemOk = true;
            foreach (var target in job.Targets)
            {
                run.Step++;
                var current = run.Step;
                Stage(log, "upload", item.Name);
                log.Update(l => { l.Step = current; l.Steps = run.Steps; });
                log.Write($"[{item.Name}] klasör olarak gönderiliyor: {target}:{dateFolder}");
                long sent = 0;
                try
                {
                    foreach (var path in item.Paths)
                    {
                        // Klasör öğe adıyla yazılır; kök dosyaları öğe klasörünün içine konur.
                        if (Directory.Exists(path)) await Cloud.MirrorAsync(path, target, dateFolder, false, stamp, job.Excludes, log.Write, s => { sent = s.Bytes; ApplyStats(log, s); }, ct, item.RemotePath ?? item.Name);
                        else await Cloud.MirrorAsync(path, target, $"{dateFolder}/{item.RemotePath ?? item.Name}", false, stamp, job.Excludes, log.Write, s => { sent = s.Bytes; ApplyStats(log, s); }, ct);
                    }
                    run.Total += sent;
                    Stage(log, "retention", item.Name);
                    await AfterSendAsync(run, $"{target} hedefinde eski yedekler silinemedi", () =>
                        Cloud.ApplyFolderRetentionAsync(target, baseFolder, job.Keep, job.KeepDays, log.Write, ct, job.Sources.Count > 1 ? 3 : 2, job.OnePerDay));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e)
                {
                    log.Write($"[{item.Name}] HATA: {e.Message}");
                    run.Errors.Add($"{item.Name}: {e.Message}");
                    itemOk = false;
                }
            }
            if (itemOk && item.Fingerprint is { } print)
                await AfterSendAsync(run, $"{item.Name} kaydı yazılamadı", () => { Db.SetFingerprint(job.Id, item.Name, print); return Task.CompletedTask; });
        }
        return Finish(run, $"{items.Count} klasör, {job.Targets.Count} hedef");
    }

    /// <summary>Gönderim bittikten sonraki işler (kayıt, saklama kuralı). Yedek hedeftedir: buradaki hata yedeği başarısız yapmaz, uyarı olur.</summary>
    private static async Task AfterSendAsync(ItemRun run, string what, Func<Task> work)
    {
        try { await work(); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            run.Log.Write($"  uyarı: {what} (yedek gönderildi): {e.Message}");
            run.Warnings = true;
            run.Notice ??= $"{char.ToUpper(what[0], CultureInfo.GetCultureInfo("tr-TR"))}{what[1..]}; yedek gönderildi.";
        }
    }

    private sealed class ItemRun(Job job, string work, string baseFolder, string stamp, string? password, RunLog log, int steps)
    {
        private readonly object _gate = new();
        public Job Job { get; } = job;
        public string Work { get; } = work;
        public string BaseFolder { get; } = baseFolder;
        public string Stamp { get; } = stamp;
        public string? Password { get; } = password;
        public RunLog Log { get; } = log;
        public int Steps { get; } = steps;
        public int Step { get; set; }
        public long Total { get; set; }
        public bool Warnings { get; set; }
        /// <summary>Yedek gönderildikten sonra doğan uyarının özeti (ör. eskiler silinemedi).</summary>
        public string? Notice { get; set; }
        /// <summary>Çalışma başındaki uyarının açıklaması (Always On); gönderim sırasında doğan uyarı (Notice) önce gelir.</summary>
        public string? Hint { get; init; }
        public bool Corrupt { get; private set; }
        public List<string> Errors { get; } = new();
        /// <summary>Doluysa arşivler gönderimden sonra da burada kalır.</summary>
        public string? LocalFolder { get; init; }
        public Channel<Packed> Queue { get; } = Channel.CreateBounded<Packed>(new BoundedChannelOptions(Parallelism(job).Queue) { SingleWriter = true });
        public SemaphoreSlim Retention { get; } = new(1, 1);
        public SendBoard Board { get; } = new(log);

        public void AddBytes(long bytes) { lock (_gate) Total += bytes; }

        private int _retries = 3;

        /// <summary>Sıkıştırma hatasında yeniden deneme hakkı; çalışma başına sınırlıdır ki dolu diskte her öğe için beklenmesin.</summary>
        public bool TakeRetry() { lock (_gate) return _retries-- > 0; }

        private readonly Dictionary<string, long> _reserved = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Hedefe şu an gönderilmekte olan dosyaların toplam boyutu.</summary>
        public long Reserved(string target) { lock (_gate) return _reserved.GetValueOrDefault(target); }

        public void Reserve(string target, long bytes) { lock (_gate) _reserved[target] = Math.Max(0, _reserved.GetValueOrDefault(target) + bytes); }

        public void Fail(string label, string message, bool corrupt)
        {
            lock (_gate)
            {
                Errors.Add($"{label}: {message}");
                Corrupt |= corrupt;
            }
        }
    }

    /// <summary>Bir öğenin tüm format ve hedeflere ulaştığını izler; kalanlar sonraki turda yeniden denenir.</summary>
    private sealed class ItemTracker(Job job, Item item, int parts)
    {
        private readonly object _gate = new();
        private int _left = parts;
        private bool _ok = true;

        public void Done(bool ok)
        {
            bool complete, last;
            lock (_gate)
            {
                _ok &= ok;
                last = --_left == 0;
                complete = last && _ok;
            }
            if (last) item.Settled?.Invoke(complete);
            if (!complete) return;
            // Parmak izi yazılamazsa öğe sonraki çalışmada yeniden yedeklenir; gönderim sırası bu yüzden durmamalı.
            try { if (item.Fingerprint != null) Db.SetFingerprint(job.Id, item.Name, item.Fingerprint); }
            catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException) { }
            Completed?.Invoke();
        }

        /// <summary>Öğe tüm biçim ve hedeflere ulaşınca çalışır.</summary>
        public Action? Completed { get; set; }
    }

    /// <summary>Arka plandaki gönderimleri canlı duruma yazar. Sıkıştırma bitince ilk gönderim ana göstergeye geçer.</summary>
    private sealed class SendBoard(RunLog log)
    {
        private readonly object _gate = new();
        private readonly List<SendLine> _lines = new();
        private bool _alone;

        public void CompressionFinished()
        {
            lock (_gate) _alone = true;
            Stage(log, "upload", "Gönderimler tamamlanıyor");
            Publish(null, null);
        }

        public void Show(string label, string stage, int percent = -1) => Set(new SendLine(label, stage, percent, 0, -1), null);

        public void Report(string label, TransferStats s) =>
            Set(new SendLine(label, "upload", s.Total > 0 ? (int)(s.Bytes * 100 / s.Total) : -1, s.Speed, s.Eta), s);

        public void Remove(string label)
        {
            lock (_gate) _lines.RemoveAll(l => l.Label == label);
            Publish(null, null);
        }

        private void Set(SendLine line, TransferStats? stats)
        {
            lock (_gate)
            {
                var index = _lines.FindIndex(l => l.Label == line.Label);
                if (index >= 0) _lines[index] = line;
                else _lines.Add(line);
            }
            Publish(line, stats);
        }

        private void Publish(SendLine? changed, TransferStats? stats)
        {
            List<SendLine> visible;
            bool lead;
            lock (_gate)
            {
                lead = _alone && changed != null && _lines.FirstOrDefault()?.Label == changed.Label;
                visible = (_alone ? _lines.Skip(1) : _lines).ToList();
            }
            log.Update(l =>
            {
                l.Sending = visible;
                if (!lead) return;
                l.Stage = changed!.Stage;
                l.Item = changed.Label;
                l.Percent = changed.Percent;
                if (stats != null) return;
                l.Speed = 0; l.Eta = -1; l.Done = 0; l.Total = 0;
            });
            if (lead && stats != null) ApplyStats(log, stats);
        }
    }

    /// <summary>
    /// Veritabanı yedeği adımlarının canlı göstergesi. Yedek tek başına sürerken ana göstergeye yazar; aynı anda bir
    /// arşiv sıkıştırılıyorsa ana gösterge sıkıştırmanındır, yedek alt satırda görünür. Böylece ikisinin adı ve
    /// yüzdesi birbirine karışmaz.
    /// </summary>
    private sealed class ProduceProgress(RunLog log)
    {
        private readonly object _gate = new();
        private string? _stage, _item;
        private int _percent = -1;
        private bool _front = true;
        public SendBoard? Board { get; set; }

        public void Stage(string stage, string item)
        {
            lock (_gate) { _stage = stage; _item = item; _percent = -1; Publish(true); }
        }

        public void Percent(int percent)
        {
            lock (_gate) { if (_stage == null || _percent == percent) return; _percent = percent; Publish(false); }
        }

        public void Front(bool front)
        {
            lock (_gate)
            {
                if (_front == front) return;
                _front = front;
                if (_item == null) return;
                if (front) Board?.Remove(_item);
                Publish(true);
            }
        }

        /// <summary>Yedek bitti (ya da hata verdi): alt satırdaki kaydı kalkar.</summary>
        public void Finished()
        {
            lock (_gate)
            {
                if (_item != null && !_front) Board?.Remove(_item);
                _stage = _item = null; _percent = -1;
            }
        }

        private void Publish(bool stageChanged)
        {
            var (stage, item, percent) = (_stage!, _item!, _percent);
            if (!_front && Board != null) { Board.Show(item, stage, percent); return; }
            if (stageChanged) BackupRunner.Stage(log, stage, item);
            if (percent >= 0 || !stageChanged) log.Update(l => l.Percent = percent);
        }
    }

    private static Outcome Finish(ItemRun run, string summary)
    {
        var status = run.Corrupt ? "corrupt" : run.Errors.Count > 0 ? "failed" : run.Warnings ? "warning" : "success";
        var detail = run.Errors.Count > 0 ? (run.Corrupt ? "YEDEK BOZUK: " : "") + string.Join(" ; ", run.Errors.Take(5))
            // Veritabanı işinde uyarı dosyadan değil sunucudan gelir (Always On, geri yükleme sınavı): önceden burada da
            // "Bazı dosyalar yedeklenemedi" yazıyordu.
            : run.Warnings ? run.Notice ?? run.Hint ?? (run.Job.Mode == "database"
                ? "Uyarılarla bitti; nedeni Sorunlar sayfasında ve çalışmanın günlüğünde."
                : "Bazı dosyalar yedeklenemedi; hangileri olduğu Sorunlar sayfasında.")
            : summary;
        run.Log.Write($"Bitti: {status}");
        return new Outcome(status, detail, run.Total);
    }

    /// <summary>Sıkıştırma tek tek yürür; bellek yetmezliğini önler. Gönderim arka planda sürer, ikisi birbirini beklemez.</summary>
    private static async Task RunPipelineAsync(ItemRun run, Func<Task> compress, CancellationToken ct)
    {
        if (run.LocalFolder != null) run.Log.Write($"Yerel yedek klasörü: {run.LocalFolder}");
        await ExpireBeforeRunAsync(run, ct);
        var workers = Enumerable.Range(0, Parallelism(run.Job).Workers).Select(_ => Task.Run(async () =>
        {
            try { await SendWorkerAsync(run, ct); }
            catch (Exception e)
            {
                // Gönderici beklenmedik biçimde durursa sıkıştırma, boşalmayacak sırada sonsuza dek beklemesin.
                run.Queue.Writer.TryComplete(e);
                throw;
            }
        }, CancellationToken.None)).ToArray();
        ExceptionDispatchInfo? failure = null;
        try { await compress(); }
        catch (Exception e) { failure = ExceptionDispatchInfo.Capture(e); }

        run.Queue.Writer.TryComplete();
        run.Board.CompressionFinished();
        try { await Task.WhenAll(workers); }
        catch (OperationCanceledException) when (failure != null) { }
        finally
        {
            // Durdurulan işte sırada kalan arşivlenmemiş yedek SQL Server'ın yedek klasöründedir, çalışma klasörüyle silinmez.
            while (run.Queue.Reader.TryRead(out var left))
                if (left.Format.Engine != Engine.Raw) continue;
                else if (IsSqlLog(run.Job)) PendingLogs.Rescue(run.Job, left.File, run.Log.Write);
                else TryDelete(left.File);
        }
        failure?.Throw();
    }

    /// <summary>
    /// Süresi geçen yedekleri yeni yedek alınmadan önce siler. Saklama kuralı eskiden yalnızca başarılı bir
    /// gönderimden sonra çalışıyordu: hedef dolunca gönderim başarısız oluyor, eskiler de hiç silinmiyordu.
    /// Kural aynıdır; her öğenin en yeni yedeği burada da silinmez. Hata işi durdurmaz.
    /// </summary>
    private static async Task ExpireBeforeRunAsync(ItemRun run, CancellationToken ct)
    {
        var job = run.Job;
        if (job.Keep <= 0 && job.KeepDays <= 0 && !job.OnePerDay) return;
        var deleted = 0;
        foreach (var target in job.Targets)
            foreach (var extension in Formats.RetentionKeys(job))
            {
                try { deleted += await Cloud.ApplyRetentionAsync(target, run.BaseFolder, extension, job.Keep, job.KeepDays, run.Log.Write, ct, job.OnePerDay, RetentionSuffix(job)); }
                catch (OperationCanceledException) { throw; }
                // Her hata yalnızca not olur, yedek yine alınır. Önceden ayar veritabanı o an meşgulse ("database is locked")
                // bu hata yakalanmıyor, gece işi hiçbir şey yedeklemeden düşüyordu.
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    run.Log.Write($"  not: {target} hedefinde eski yedekler iş başında silinemedi: {e.Message}");
                }
            }
        if (deleted > 0) run.Log.Write($"Saklama kuralı: süresi geçen {deleted} eski yedek, yeni yedekten önce silindi.");
    }

    /// <summary>
    /// Yeni yedekten önce hedefte yer açar. "Yer kalmazsa en eskileri sil" açıksa yetecek kadar eski yedek silinir;
    /// kapalıysa yalnızca saklama süresi bugün zaten dolan yedekler birkaç dakika erken silinir.
    /// </summary>
    private static Task<int> RoomAsync(Job job, string target, string folder, long need, RunLog log, CancellationToken ct) => job.DeleteOldestWhenFull
        ? Cloud.MakeRoomAsync(target, folder, need, log.Write, ct)
        : Cloud.MakeRoomAsync(target, folder, need, log.Write, ct, null, job.KeepDays, RetentionSuffix(job));

    /// <summary>SQL Server işinde saklama kuralı yalnızca işin kendi türündeki yedeklere ("_FULL", "_DIFF", "_LOG") uygulanır.</summary>
    public static string? RetentionSuffix(Job job) => job.Mode == "database" && job.DbEngine == "mssql" ? "_" + job.DbType.ToUpperInvariant() : null;

    /// <summary>Önceki çalışmalardan kalan ara SQL yedek dosyalarının güvenle silinebileceği en küçük yaş.</summary>
    public static readonly TimeSpan OrphanAge = TimeSpan.FromHours(12);

    /// <summary>
    /// Zorla durdurulan ya da çöken eski çalışmalardan kalan ara SQL yedekleri ("Ad_FULL_yyyyMMdd-HHmmss.bak").
    /// Yalnızca bu işin veritabanı adlarıyla ve türüyle eşleşen, damgası <see cref="OrphanAge"/>'den eski dosyalar
    /// döner; o sırada çalışan başka bir işin dosyasına dokunulmaz.
    /// </summary>
    public static List<string> OrphanWorkFiles(string dir, IEnumerable<string> names, DateTime now)
    {
        var wanted = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = new List<string>();
        if (!Directory.Exists(dir)) return found;
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            var m = Regex.Match(Path.GetFileName(file), @"^(?<name>.+)_(?<stamp>\d{8}-\d{6})\.(bak|trn)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!m.Success || !wanted.Contains(m.Groups["name"].Value)) continue;
            if (!DateTime.TryParseExact(m.Groups["stamp"].Value, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var stamp)) continue;
            if (now - stamp >= OrphanAge) found.Add(file);
        }
        return found;
    }

    /// <summary>Bir öğeyi her formatta arşivler ve gönderim sırasına koyar.</summary>
    private static async Task CompressItemAsync(ItemRun run, Item item, CancellationToken ct)
    {
        var (job, log) = (run.Job, run.Log);
        var request = new ArchiveRequest(item.Paths, job.Excludes, Path.Combine(run.Work, $"{item.Name}_{item.Stamp ?? run.Stamp}"), job.Level, run.Password, job.LowImpact, item.Compressed);
        var tracker = new ItemTracker(job, item, SendsRaw(run, item) ? 1 : job.Formats.Count);
        string? stage = null;
        try
        {
            if (Differential.Applies(job))
            {
                Stage(log, "scan", item.Name + " dosyaları karşılaştırılıyor");
                var where = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var excluded = Cloud.Excluder(job.Excludes);
                var current = await Task.Run(() => Differential.Collect(item.Paths, excluded, where), ct);
                var snapshot = Differential.Load(job.Id, item.Name);
                var why = snapshot == null ? "ilk tam yedek" : Differential.WhyNotUsable(job, run.BaseFolder, item.Name, snapshot, DateTime.Today);
                if (why == null)
                {
                    var plan = await Task.Run(() => Differential.Stage(run.Work, snapshot!, current, where, line => { log.Write(line); run.Warnings = true; }), ct);
                    stage = plan.Stage;
                    if (plan.Empty)
                    {
                        // Klasörün zaman damgası değişmiş ama dosyalar aynı: tam yedek hâlâ günceldir.
                        log.Write($"[{item.Name}] tam yedekten ({snapshot!.Created:dd.MM.yyyy HH:mm}) beri dosya değişmemiş, fark yedeği gerekmedi.");
                        run.Step += job.Formats.Count;
                        foreach (var _ in job.Formats) tracker.Done(true);
                        return;
                    }
                    request = new ArchiveRequest(Directory.GetFileSystemEntries(stage), Array.Empty<string>(),
                        Path.Combine(run.Work, $"{Differential.DiffName(item.Name, snapshot!.BaseStamp)}_{run.Stamp}"), job.Level, run.Password, job.LowImpact);
                    log.Write($"[{item.Name}] fark yedeği ({snapshot.Created:dd.MM.yyyy HH:mm} tam yedeğine göre): {plan.Changed} yeni/değişen, {plan.Deleted} silinen dosya");
                }
                else
                {
                    log.Write($"[{item.Name}] tam yedek alınıyor ({why})");
                    var stamp = run.Stamp;
                    tracker.Completed = () =>
                    {
                        try { Differential.Save(job.Id, item.Name, new Differential.Snapshot(stamp, DateTime.Now, job.Formats.ToList(), current)); }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.Write($"  uyarı: fark yedeği listesi kaydedilemedi, sonraki yedek tam alınır: {e.Message}"); }
                    };
                }
            }
            await CompressFormatsAsync(run, item, request, tracker, ct);
        }
        finally
        {
            if (stage != null) Paths.TryDeleteTree(stage);
        }
    }

    private static async Task CompressFormatsAsync(ItemRun run, Item item, ArchiveRequest request, ItemTracker tracker, CancellationToken ct)
    {
        var (job, log) = (run.Job, run.Log);
        if (SendsRaw(run, item))
        {
            // Tek dosya bütün biçimlerin yerine gider.
            run.Step += job.Formats.Count;
            var step = run.Step;
            log.Update(l => { l.Step = step; l.Steps = run.Steps; });
            var raw = Formats.Get(Formats.RawExtension(job));
            var name = $"{item.Name}.{raw.Key}";
            log.Write($"[{name}] SQL Server zaten sıkıştırdı, arşive konmadan gönderiliyor");
            var ready = new Packed(item, raw, name, item.Paths[0], tracker);
            if (!run.Queue.Writer.TryWrite(ready))
            {
                Stage(log, "upload", "Gönderim sırası bekleniyor");
                await run.Queue.Writer.WriteAsync(ready, ct);
            }
            return;
        }
        foreach (var key in job.Formats)
        {
            run.Step++;
            var current = run.Step;
            log.Update(l => { l.Step = current; l.Steps = run.Steps; });
            var format = Formats.Get(key);
            var label = $"{item.Name}.{key}";
            try
            {
                Stage(log, "archive", label);
                log.Write(request.Stored && format.Level
                    ? $"[{label}] arşivleniyor ({(Archiver.LevelOf(format, request) == 0 ? "SQL Server zaten sıkıştırdı, yeniden sıkıştırılmıyor" : "SQL Server zaten sıkıştırdı, en hızlı seviye kullanılıyor")})..."
                    : $"[{label}] sıkıştırılıyor...");
                ArchiveResult result;
                while (true)
                {
                    try { result = await Archiver.CreateAsync(format, request, log.Write, ct, p => log.Update(l => l.Percent = p)); break; }
                    catch (IOException e) when (run.TakeRetry())
                    {
                        // Süren gönderimler bitince disk ve bellek açılır; geçici bir hata öğeyi yedeksiz bırakmasın.
                        log.Write($"  not: {label} sıkıştırılamadı, yeniden denenecek: {e.Message}");
                        await Task.Delay(RetryPause(30), ct);
                    }
                }
                run.Warnings |= result.HadWarnings;
                var packed = new Packed(item, format, label, result.Path, tracker);
                if (!run.Queue.Writer.TryWrite(packed))
                {
                    Stage(log, "upload", "Gönderim sırası bekleniyor");
                    await run.Queue.Writer.WriteAsync(packed, ct);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e)
            {
                var message = e.Message + (IsSqlLog(job) ? BrokenChain : "");
                log.Write($"[{label}] HATA: {message}");
                run.Fail(label, message, e is BackupCorruptException);
                tracker.Done(false);
            }
        }
    }

    /// <summary>
    /// SQL Server'ın sıkıştırdığı yedek 7z'ye konmadan mı gönderilecek. 7z onu küçültmez, yalnızca bir kez daha kopyalayıp okur.
    /// Parolalı işte konur: parolayı arşiv taşır, dosya şifresiz gitmemeli.
    /// </summary>
    private static bool SendsRaw(ItemRun run, Item item) =>
        run.Job.RawSql && item.Compressed && run.Password == null && run.Job.Mode == "database" && run.Job.DbEngine == "mssql" && item.Paths.Count == 1;

    private static bool IsSqlLog(Job job) => job.Mode == "database" && job.DbEngine == "mssql" && job.DbType == "log";

    /// <summary>Alınmış ama kaybolmuş log yedeği zincirde boşluk bırakır; sonraki log yedekleri tek başına işe yaramaz.</summary>
    private const string BrokenChain = " Bu log yedeği kayboldu ve zincirde boşluk var: bu veritabanı için en kısa sürede tam yedek alın.";

    /// <summary>Önceki çalışmalarda gönderilemeyen log yedeklerini gönderir. Yine gönderilemezse dosya durur, iş sürer.</summary>
    private static async Task SendPendingLogsAsync(ItemRun run, CancellationToken ct)
    {
        var (job, log) = (run.Job, run.Log);
        foreach (var (file, relative) in PendingLogs.List(job))
        {
            try
            {
                var size = new FileInfo(file).Length;
                var fingerprint = await Task.Run(() => BackupAudit.Md5Of(file, null, ct), ct);
                var folder = Remote.Join(run.BaseFolder, Remote.Split(relative).Parent);
                foreach (var target in job.Targets)
                {
                    await Cloud.UploadAsync(file, target, folder, log.Write, null, ct, fingerprint);
                    Db.RecordBackup(target, run.BaseFolder, relative, job.Id, job.Name, size, fingerprint);
                }
                File.Delete(file);
                run.AddBytes(size);
                log.Write($"  önceki çalışmada gönderilemeyen log yedeği gönderildi: {relative}");
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.Write($"  uyarı: bekleyen log yedeği gönderilemedi, sonraki çalışmada yeniden denenecek: {relative}: {e.Message}");
                run.Warnings = true;
                return;   // hedef kapalıysa diğerleri de beklesin
            }
        }
    }

    /// <summary>Sıradaki arşivi doğrular ve tüm hedeflere gönderir.</summary>
    private static async Task SendWorkerAsync(ItemRun run, CancellationToken ct)
    {
        var (job, log) = (run.Job, run.Log);
        await foreach (var p in run.Queue.Reader.ReadAllAsync(ct))
        {
            var folder = p.Item.DateFolder == null ? run.BaseFolder : $"{run.BaseFolder}/{p.Item.DateFolder}";
            var file = p.File;
            var keepLocal = false;
            var ok = false;
            var verified = false;
            var keptPending = false;
            try
            {
                var size = new FileInfo(file).Length;
                run.Board.Show(p.Label, "verify");
                log.Write($"[{p.Label}] doğrulanıyor ({size / 1048576.0:0.0} MB)...");
                for (var attempt = 1; ; attempt++)
                {
                    try { await Archiver.VerifyAsync(p.Format, file, run.Password, ct, percent => run.Board.Show(p.Label, "verify", percent), run.Job.LowImpact); break; }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        // Bellek ya da okuma sorunu da doğrulamayı düşürür; "bozuk" demeden önce bir kez daha okunur.
                        if (attempt > 1) throw new BackupCorruptException($"Arşiv bozuk, gönderilmedi: {e.Message}", e);
                        log.Write($"  not: {p.Label} doğrulanamadı, bir kez daha okunacak: {e.Message}");
                        await Task.Delay(RetryPause(10), ct);
                    }
                }
                verified = true;
                if (run.LocalFolder != null)
                {
                    // Yarım veya bozuk arşiv saklama klasörüne hiç girmez.
                    var kept = Path.Combine(run.LocalFolder, Path.GetFileName(file));
                    File.Move(file, kept, true);
                    (file, keepLocal) = (kept, true);
                }

                string? fingerprint = null;   // ilk gönderimde kopyalanırken hesaplanır, sonraki hedeflerde aynısı aranır
                var name = Path.GetFileName(file);
                var relative = p.Item.DateFolder == null ? name : $"{p.Item.DateFolder}/{name}";
                var reached = 0;
                foreach (var target in job.Targets)
                {
                    run.Board.Show(p.Label, "upload");
                    log.Write($"[{p.Label}] gönderiliyor: {target}:{folder}");
                    var reserved = false;
                    try
                    {
                        // Kutu kapalıyken de yer yetmezse süresi bugün dolan yedek yenisinden önce silinir: disk tahmini
                        // (DiskOutlook) bunu varsayıyordu ama iş yapmıyordu, yeni yedek sığmayabiliyordu.
                        if (job.DeleteOldestWhenFull || job.KeepDays > 0)
                        {
                            // Aynı anda süren diğer gönderimlerin yeri de hesaba katılır; silme ve saklama kuralı sırayla çalışır.
                            await run.Retention.WaitAsync(ct);
                            try
                            {
                                try { await RoomAsync(job, target, run.BaseFolder, size + run.Reserved(target), log, ct); }
                                catch (Exception e) when (!job.DeleteOldestWhenFull && e is not OperationCanceledException and not OutOfMemoryException)
                                {
                                    log.Write($"  not: {target} hedefinde süresi dolan yedekler önceden silinemedi: {e.Message}");
                                }
                                run.Reserve(target, size);
                                reserved = true;
                            }
                            finally { run.Retention.Release(); }
                        }
                        fingerprint = await Cloud.UploadAsync(file, target, folder, log.Write, s => run.Board.Report(p.Label, s), ct, fingerprint, percent =>
                        {
                            // Kopya bitti; hedefteki dosya geri okunuyor. Adım listesinde ayrı görünür, "gönderiliyor"da takılmış sanılmaz.
                            if (percent < 0) log.Write($"[{p.Label}] gönderildi, hedefteki kopya okunup karşılaştırılıyor...");
                            run.Board.Show(p.Label, "check", percent);
                        });
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        // Bir hedefin hatası, yedeğin diğer hedeflere gitmesini engellemez.
                        log.Write($"[{p.Label}] HATA: {e.Message}");
                        run.Fail(p.Label, e.Message, e is BackupCorruptException);
                        continue;
                    }
                    finally
                    {
                        if (reserved) run.Reserve(target, -size);
                    }
                    reached++;
                    await AfterSendAsync(run, $"{target} hedefindeki yedek sağlık listesine yazılamadı", () =>
                    {
                        Db.RecordBackup(target, run.BaseFolder, relative, job.Id, job.Name, size, fingerprint ?? "");
                        return Task.CompletedTask;
                    });
                    run.Board.Show(p.Label, "retention");
                    await run.Retention.WaitAsync(ct);
                    try
                    {
                        // Arşivlenmeden gönderilen yedek her biçimin yerine geçer; arşiv yalnızca kendi biçiminin kuralını çalıştırır.
                        foreach (var extension in Formats.RetentionKeys(job).Where(k => k.Split('|').Contains(p.Format.Extension)))
                            await AfterSendAsync(run, $"{target} hedefinde eski yedekler silinemedi", () =>
                                Cloud.ApplyRetentionAsync(target, run.BaseFolder, extension, job.Keep, job.KeepDays, log.Write, ct, job.OnePerDay, RetentionSuffix(job)));
                    }
                    finally { run.Retention.Release(); }
                }
                if (reached > 0) run.AddBytes(size);
                ok = reached == job.Targets.Count;
                if (ok) log.Write($"[{p.Label}] tamam.");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e)
            {
                log.Write($"[{p.Label}] HATA: {e.Message}");
                run.Fail(p.Label, e.Message, e is BackupCorruptException);
            }
            finally
            {
                run.Board.Remove(p.Label);
                // SQL Server, log yedeğinin içeriğini bir daha vermez: gönderilemeyen dosya saklanır, sonraki çalışmada gönderilir.
                if (!ok && verified && IsSqlLog(job)) keptPending = PendingLogs.Keep(job, p.Item.DateFolder, file, log.Write);
                // Arşivlenmemiş log yedeğinin başka kopyası yoktur: gönderilemedi ve saklanamadıysa silinmez, ham dosya olarak bekletilir.
                if (!ok && !keptPending && p.Format.Engine == Engine.Raw && IsSqlLog(job)) PendingLogs.Rescue(job, file, log.Write);
                else if (!keepLocal) TryDelete(file);
            }
            // Doğrulanmış arşiv saklandıysa log parçası kaybolmadı: ham dosyanın ayrıca korunmasına gerek yok.
            p.Tracker.Done(ok || keptPending);
        }
    }

    /// <summary>Always On sağlığını yedeğin başında günlüğe yazar; sorun varsa yedek uyarılı biter ama sürer.</summary>
    private static async Task<bool> CheckAlwaysOnAsync(Job job, RunLog log, CancellationToken ct)
    {
        try
        {
            if (await AgHealth.ReadAsync(job, ct) is not { } ag) return false;
            var issues = AgHealth.Evaluate(ag);
            if (issues.Count == 0) log.Write("  Always On sağlıklı: tüm replikalar bağlı ve eşitleniyor.");
            foreach (var i in issues) log.Write($"  uyarı: Always On {i.Group} · {i.Subject}: {i.Message}");
            return issues.Count > 0;
        }
        catch (Exception e) when (e is Microsoft.Data.SqlClient.SqlException or InvalidOperationException)
        {
            log.Write("  uyarı: Always On sağlığı okunamadı: " + e.Message);
            return true;
        }
    }

    /// <summary>
    /// Yedeğin yazılacağı disklerde yeterli alan var mı: sorun günlüğe yazılır, Sorunlar'a düşer ve e-posta bir kez gider.
    /// Yedek durdurulmaz; tahmin yanılabilir ve yedeğin alınması her zaman denenir.
    /// </summary>
    private static async Task CheckDiskAsync(Job job, RunLog log)
    {
        try
        {
            var (all, raised) = DiskSpace.Raise(Db.Jobs(), busy: j => j.Id != job.Id && DiskSpace.Running(j));
            foreach (var i in all.Where(i => i.Uses.Contains(job.Name + ":", StringComparison.Ordinal)))
                log.Write($"  {(i.Level == Problems.Error ? "Disk alanı yetersiz" : "Disk alanı azalıyor")}: {i.Message}");
            foreach (var i in raised) await Notifier.ReportDiskAsync(i, log.Write);
        }
        catch (Exception e) when (e is not OutOfMemoryException and not OperationCanceledException)
        {
            log.Write("  not: disk alanı denetlenemedi: " + RunLog.Describe(e));
        }
    }

    /// <summary>
    /// İkincil replikada yedek, günlüğün uygulanmasını (redo) yavaşlatabilir. Yedekten hemen sonra kuyruk
    /// günlüğe yazılır; eşiği aşarsa uyarıdır: yük devretme gecikir, bir sonraki yedek daha eski veri içerir.
    /// </summary>
    private static async Task<bool> ReportRedoAsync(Job job, string database, RunLog log, CancellationToken ct)
    {
        try
        {
            if (await AgHealth.LocalRedoQueueKbAsync(job, database, ct) is not { } kb) return false;
            if (kb < AgHealth.RedoQueueWarnKb)
            {
                log.Write($"  {database}: yedek sonrası uygulanmayı bekleyen günlük {AgHealth.Mb(kb)}, replika yetişiyor.");
                return false;
            }
            log.Write($"  uyarı: {database}: yedek sonrası uygulanmayı bekleyen günlük {AgHealth.Mb(kb)}. Yedek bu replikayı yavaşlatıyor; tam yedeği daha sakin bir saate alın.");
            return true;
        }
        catch (Exception e) when (e is Microsoft.Data.SqlClient.SqlException or InvalidOperationException)
        {
            log.Write($"  not: {database}: yineleme kuyruğu okunamadı: {e.Message}");
            return false;
        }
    }

    private static async Task<Outcome> DatabaseAsync(Job job, WorkSpace space, RunLog log, CancellationToken ct)
    {
        var (work, runFolder) = (space.Work, WorkFolder.RunFolder());
        Validation.Check(job);
        await CheckTargetsAsync(job, ct);
        var baseFolder = Cloud.JobFolder(job);
        var today = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var stamp = Cloud.Stamp();
        var password = Secrets.Unprotect(job.PasswordEnc);

        Stage(log, "scan", "Veritabanları listeleniyor");
        var plan = new List<(string Name, Func<Task<(string File, bool Compressed)>> Produce)>();
        var warnings = false;
        string? notice = null;
        var restoreSkipped = false;   // çalışma sırasında doğan uyarı: geri yükleme sınavı yapılamadı ya da replika geride kaldı
        var preErrors = new List<string>();
        var leftovers = new List<string>();   // başka sunucudaki yarım kalmış yedekler; ancak yenileri gönderilince silinir
        var progress = new ProduceProgress(log);

        void Note(DecisionKind kind, string db, string reason)
        {
            log.Write($"  {db}: {reason}");
            if (kind == DecisionKind.Warn) warnings = true;
            if (kind == DecisionKind.Fail) preErrors.Add($"{db}: {reason}");
        }

        switch (job.DbEngine)
        {
            case "mssql":
            {
                // Sunucu iş başladığında meşgulse gecelik yedek bırakılmaz: neden yazılır, beklenip yeniden denenir.
                Task<T> Patient<T>(string what, Func<Task<T>> read) =>
                    SqlPatience.TryAsync(read, what, SqlPatience.Waits(job), log.Write, ct, () => SqlPatience.LogActivityAsync(job, log.Write, ct));
                // Dinleyici adresi yük devrinden sonra başka sunucuya bağlar; veritabanları hangi sunucudaysa oradan alınır.
                var cluster = await SqlCluster.OpenAsync(job, (what, read) => Patient(what, async () => { await read(); return true; }), ct);
                if (cluster.Connected is { } linked)
                {
                    if (linked.Place.MovedText(job, DateTime.Now) is { } moved)
                    {
                        log.Write("  uyarı: " + moved);
                        warnings = true;
                        notice ??= $"SQL Server artık {linked.Place.Host} sunucusunda çalışıyor; nedeni Sorunlar sayfasında.";
                    }
                    linked.Place.Seen(job, DateTime.Now);
                }
                foreach (var note in cluster.Notes) log.Write("  " + note);
                foreach (var warning in cluster.Warnings)
                {
                    log.Write("  uyarı: " + warning);
                    warnings = true;
                    notice ??= "Bazı veritabanları yedeklenmedi ya da sunuculardan birine ulaşılamadı; ayrıntı Sorunlar sayfasında.";
                }
                if (cluster.Blocked is { } blocked) throw new BackupUnreachableException(blocked + " Yedek bu yüzden başlatılmadı.");
                foreach (var (db, reason) in cluster.Failed) Note(DecisionKind.Fail, db, reason);
                if (!job.DbAll)
                    foreach (var missing in job.DbNames.Where(n => !cluster.Has(n)))
                        preErrors.Add($"{missing}: veritabanı sunucuda bulunamadı");
                var agChecked = false;
                foreach (var node in cluster.Nodes.Where(n => n.Unreadable == null))
                {
                    var (chosen, place, dir) = (node.Chosen, node.Place, node.Place.Dir);
                    var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                    try
                    {
                        sizes = await MsSql.DataSizesAsync(node.Job, ct);
                        chosen = MsSql.LargestFirst(chosen, sizes);
                        if (chosen.Count > 1) log.Write($"  Sıra büyükten küçüğe: {string.Join(", ", chosen.Take(3).Select(d => $"{d.Name} ({sizes.GetValueOrDefault(d.Name) / 1073741824.0:0.#} GB)"))}{(chosen.Count > 3 ? " ..." : "")}");
                    }
                    catch (Microsoft.Data.SqlClient.SqlException e) { log.Write("  not: veritabanı boyutları okunamadı, ad sırasıyla yedekleniyor: " + e.Message); }
                    if (chosen.Where(d => MsSql.IsAddedSystem(job, d.Name)).Select(d => d.Name).ToList() is { Count: > 0 } system)
                    {
                        log.Write($"  Sistem veritabanları da yedekleniyor: {string.Join(", ", system)} (sunucu: {node.Name}).");
                    }
                    if (place.Share != null) log.Write($"  {node.Name} başka bilgisayarda ({place.Host}), Backup360 {Environment.MachineName} üzerinde: yedekler {place.Share} yolundan okunacak.");
                    // Önceki çalışmalardan kalan ara yedekler diski doldurur; yenisi alınmadan önce silinir.
                    try
                    {
                        var suffix = "_" + job.DbType.ToUpperInvariant();
                        long freed = 0;
                        var orphans = new[] { dir, place.ReadDir }.Distinct(StringComparer.OrdinalIgnoreCase)
                            .SelectMany(d => OrphanWorkFiles(d, chosen.Select(x => cluster.Label(node, x.Name)).Concat(cluster.AgNames).Distinct(StringComparer.OrdinalIgnoreCase).Select(x => Cloud.SafeName(x) + suffix), DateTime.Now)).ToList();
                        foreach (var file in orphans)
                        {
                            // Öteki sunucuda kalan dosya hiç gönderilememiş olabilir: o gecenin tek yedeği yenisi gelmeden silinmez.
                            if (place.Share != null && !IsSqlLog(job) && file.StartsWith(place.Share, StringComparison.OrdinalIgnoreCase)) { leftovers.Add(file); continue; }
                            // Yarım kalan çalışmanın log yedeği silinmez: SQL Server o parçayı bir daha vermez. Bekletilir, bu çalışmada gönderilir.
                            if (IsSqlLog(job)) { PendingLogs.Rescue(job, file, log.Write); continue; }
                            try { var length = new FileInfo(file).Length; File.Delete(file); freed += length; log.Write($"  önceki çalışmadan kalan ara yedek silindi: {file}"); }
                            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.Write($"  not: kalan ara yedek silinemedi: {file} ({e.Message})"); }
                        }
                        if (freed > 0) log.Write($"Çalışma klasöründe {freed / 1073741824.0:0.0} GB yer açıldı (yarım kalmış eski çalışmaların dosyaları).");
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.Write("  not: çalışma klasörü taranamadı: " + e.Message); }
                    // SQL yedeği hedefle aynı diske yazılıyorsa, yazılmadan önce o hedefte yer açılır.
                    var sameDisk = job.DeleteOldestWhenFull || job.KeepDays > 0
                        ? job.Targets.Where(t => Cloud.LocalRoot(t) is { } root && string.Equals(Path.GetPathRoot(Path.GetFullPath(root)), Path.GetPathRoot(Path.GetFullPath(place.ReadDir)), StringComparison.OrdinalIgnoreCase)).ToList()
                        : new List<string>();
                    if (chosen.Count == 0) continue;
                    if (!agChecked && chosen.Any(d => d.InAg) && (agChecked = true) && await CheckAlwaysOnAsync(node.Job, log, ct))
                    {
                        warnings = true;
                        notice ??= "Always On uyarısı var; ayrıntı Sorunlar sayfasında. Yedekler alındı.";
                    }
                    var compress = false;
                    // SQL Server kendi sıkıştırmasını 7-Zip'ten çok daha az işlemciyle yapar; SQL Server makinesinde her zaman kullanılır.
                    if (job.LowImpact || job.RawSql || CpuLimit.SqlServerHere)
                    {
                        compress = await Patient("sunucu sürümü", () => MsSql.SupportsCompressionAsync(node.Job, ct));
                        log.Write((job.LowImpact ? "  Düşük etki modu açık" : CpuLimit.SqlServerHere ? "  SQL Server bu makinede çalışıyor" : "  Yedek 7z'ye konmadan gönderilecek") +
                            (compress ? "; SQL Server yedeği sunucuda sıkıştırılıyor." : "; bu SQL Server sürümü (Express) yedek sıkıştırmayı desteklemiyor, sunucuda sıkıştırılmadan alınıyor."));
                    }
                    var logs = new Dictionary<string, MsSql.LogState>();
                    try { logs = await MsSql.LogStatesAsync(node.Job, ct); }
                    catch (Microsoft.Data.SqlClient.SqlException e) { log.Write("  not: işlem günlüğü doluluğu okunamadı: " + e.Message); }
                    foreach (var db in chosen)
                    {
                        var decision = AlwaysOn.Decide(db, job.DbType, cluster.Many ? "current" : job.DbAgPolicy, job.DbCopyOnly);
                        if (decision.Kind != DecisionKind.Run) { Note(decision.Kind, db.Name, decision.Reason); continue; }
                        var label = cluster.Label(node, db.Name);
                        var name = $"{Cloud.SafeName(label)}_{job.DbType.ToUpperInvariant()}";
                        if (MsSql.LogCheck(db.Name, logs.GetValueOrDefault(db.Name), job.DbType) is { } logIssue)
                        {
                            if (logIssue.Fail)
                            {
                                log.Write($"[{name}] HATA: {logIssue.Message}");
                                preErrors.Add($"{db.Name}: {logIssue.Message}");
                                continue;
                            }
                            // Sistem veritabanının logu küçüktür ve log yedeği önerilmez; her gece uyarı verilmez.
                            var minor = MsSql.IsAddedSystem(job, db.Name);
                            log.Write($"  {(minor ? "not" : "uyarı")}: {db.Name} {logIssue.Message}");
                            if (!minor) warnings = true;
                        }
                        if (db.InAg) log.Write($"  {db.Name}: Always On {db.AgName}, {node.Name}, rol {db.Role}" + (decision.CopyOnly ? ", COPY_ONLY" : ""));
                        plan.Add((name, async () =>
                        {
                            var path = Path.Combine(dir, $"{name}_{stamp}.{(job.DbType == "log" ? "trn" : "bak")}");
                            progress.Stage("sqlbackup", label);
                            log.Write($"[{label}] SQL Server yedeği alınıyor ({job.DbType})...");
                            var taken = false;
                            var file = path;   // aynı dosyanın bu bilgisayardan okunduğu yol
                            try
                            {
                                // Tahmin: sıkıştırılmış SQL yedeği veri boyutunun yaklaşık yarısından küçüktür.
                                if (job.DbType == "full" && sizes.GetValueOrDefault(db.Name) is > 0 and var dataBytes)
                                    foreach (var target in sameDisk)
                                    {
                                        try { await RoomAsync(job, target, baseFolder, compress ? dataBytes / 2 : dataBytes, log, ct); }
                                        catch (Exception e) when (!job.DeleteOldestWhenFull && e is not OperationCanceledException and not OutOfMemoryException)
                                        {
                                            log.Write($"  not: {target} hedefinde süresi dolan yedekler önceden silinemedi: {e.Message}");
                                        }
                                    }
                                await MsSql.BackupAsync(node.Job, db, job.DbType, decision.CopyOnly || MsSql.IsAddedSystem(job, db.Name), path, progress.Percent, ct, compress);
                                taken = true;
                                file = await place.FindAsync(node.Job, path, ct) ?? throw new BackupUnreachableException($"Yedek alındı ama bu bilgisayardan okunamıyor: {path}. {place.Unreadable}" +
                                    (IsSqlLog(job) ? " Log yedeği yalnızca o dosyadadır, silmeyin." : ""));
                                if (job.LowImpact && db.Role == "SECONDARY" && await ReportRedoAsync(node.Job, db.Name, log, ct)) restoreSkipped = true;
                                progress.Stage("sqlverify", label);
                                log.Write($"[{label}] RESTORE VERIFYONLY...");
                                // Doğrulama yalnızca okur: bağlantı koparsa yedek baştan alınmaz, doğrulama yinelenir.
                                try
                                {
                                    await SqlPatience.TryAsync(async () => { await MsSql.VerifyAsync(node.Job, path, progress.Percent, ct); return true; },
                                        db.Name + " doğrulaması", SqlPatience.Waits(job).Take(3).ToList(), log.Write, ct);
                                }
                                catch (InvalidOperationException e) when (IsSqlLog(job))
                                {
                                    // Log yedeği bir daha alınamaz: doğrulanamadı diye silinmez, uyarıyla gönderilir.
                                    restoreSkipped = true;
                                    log.Write($"  uyarı: {db.Name} log yedeği doğrulanamadı, yine de gönderiliyor: {e.Message}");
                                }
                                if (job.DbRestoreTest && job.DbType == "full")
                                {
                                    progress.Stage("sqlrestore", label);
                                    log.Write($"[{label}] geri yükleme sınavı ve DBCC CHECKDB...");
                                    try
                                    {
                                        log.Write(await MsSql.RestoreTestAsync(node.Job, path, progress.Percent, ct)
                                            ? $"[{label}] geri yükleme ve CHECKDB temiz."
                                            : $"[{label}] geri yükleme temiz (master'ın kopyasında CHECKDB çalıştırılmaz: yedek sağlam olsa da hata verir).");
                                    }
                                    catch (Microsoft.Data.SqlClient.SqlException e) when (!BackupHealth.IsCorruption(e))
                                    {
                                        // Disk veya yetki yetersizliği yedeğin bozuk olduğunu göstermez; yine de kullanıcı bilmeli.
                                        restoreSkipped = true;
                                        log.Write($"  uyarı: {db.Name} geri yükleme sınavı yapılamadı: {e.Message}");
                                    }
                                }
                            }
                            catch (Microsoft.Data.SqlClient.SqlException e) when (BackupHealth.IsCorruption(e))
                            {
                                TryDelete(file);
                                throw new BackupCorruptException($"SQL Server yedeği bozuk, gönderilmedi: {e.Message}" + (IsSqlLog(job) ? BrokenChain : ""), e);
                            }
                            catch
                            {
                                // Alınmış log yedeği silinmez (iptal, doğrulama ya da bağlantı hatası): bekletilir, sonraki çalışmada gönderilir.
                                if (taken && IsSqlLog(job)) PendingLogs.Rescue(job, file, log.Write);
                                else TryDelete(file);
                                throw;
                            }
                            var packed = compress;
                            try { packed = compress || await MsSql.IsCompressedAsync(node.Job, path, ct); }
                            catch (Microsoft.Data.SqlClient.SqlException e) when (!ct.IsCancellationRequested) { log.Write($"  not: {db.Name} yedeğinin başlığı okunamadı: {e.Message}"); }
                            return (file, packed);
                        }));
                    }
                }
                break;
            }
            case "mysql":
            {
                var names = job.DbAll ? await MySqlEngine.ListAsync(job, ct) : job.DbNames;
                foreach (var db in names)
                {
                    var name = Cloud.SafeName(db);
                    plan.Add((name, async () =>
                    {
                        var path = Path.Combine(work, $"{name}.sql");
                        progress.Stage("sqlbackup", db);
                        log.Write($"[{db}] mysqldump alınıyor...");
                        await MySqlEngine.DumpAsync(job, db, path, work, ct);
                        return (path, false);
                    }));
                }
                break;
            }
            case "postgres":
            {
                var names = job.DbAll ? await PostgresEngine.ListAsync(job, ct) : job.DbNames;
                foreach (var db in names)
                {
                    var name = Cloud.SafeName(db);
                    plan.Add((name, async () =>
                    {
                        var path = Path.Combine(work, $"{name}.dump");
                        progress.Stage("sqlbackup", db);
                        log.Write($"[{db}] pg_dump alınıyor...");
                        await PostgresEngine.DumpAsync(job, db, path, ct);
                        progress.Stage("sqlverify", db);
                        await PostgresEngine.VerifyAsync(job, path, ct);
                        if (job.DbRestoreTest)
                        {
                            progress.Stage("sqlrestore", db);
                            log.Write($"[{db}] geri yükleme sınavı...");
                            try
                            {
                                await PostgresEngine.RestoreTestAsync(job, path, ct);
                                log.Write($"[{db}] geri yükleme sınavı temiz.");
                            }
                            catch (IOException e) when (e is not BackupCorruptException)
                            {
                                restoreSkipped = true;
                                log.Write($"  uyarı: {db} geri yükleme sınavı yapılamadı: {e.Message}");
                            }
                        }
                        return (path, false);
                    }));
                }
                break;
            }
            case "firebird":
                foreach (var source in job.DbNames)
                {
                    var name = Cloud.SafeName(Path.GetFileNameWithoutExtension(source));
                    plan.Add((name, async () =>
                    {
                        var path = Path.Combine(work, $"{name}.fbk");
                        progress.Stage("sqlbackup", source);
                        log.Write($"[{name}] gbak alınıyor...");
                        await FirebirdEngine.BackupAsync(job, source, path, ct);
                        if (job.DbRestoreTest && FirebirdEngine.IsLocal(job))
                        {
                            progress.Stage("sqlrestore", source);
                            log.Write($"[{name}] geri yükleme sınavı...");
                            try
                            {
                                await FirebirdEngine.RestoreTestAsync(job, path, work, ct);
                                log.Write($"[{name}] geri yükleme sınavı temiz.");
                            }
                            catch (IOException e) when (e is not BackupCorruptException)
                            {
                                restoreSkipped = true;
                                log.Write($"  uyarı: {name} geri yükleme sınavı yapılamadı: {e.Message}");
                            }
                        }
                        return (path, false);
                    }));
                }
                break;
            default:
                foreach (var source in job.DbNames)
                {
                    var name = Cloud.SafeName(Path.GetFileNameWithoutExtension(source));
                    plan.Add((name, async () =>
                    {
                        var path = Path.Combine(work, Path.GetFileName(source));
                        progress.Stage("sqlbackup", source);
                        log.Write($"[{name}] SQLite yedeği alınıyor...");
                        await Task.Run(() => SqliteEngine.Backup(source, path), ct);
                        return (path, false);
                    }));
                }
                break;
        }

        var rescued = IsSqlLog(job) ? PendingLogs.Raw(job) : new List<string>();
        var run = new ItemRun(job, work, baseFolder, stamp, password, log, (plan.Count + rescued.Count) * job.Formats.Count) { Warnings = warnings, Hint = notice, LocalFolder = WorkFolder.RunDirectory(space.Store, runFolder) };
        run.Errors.AddRange(preErrors);
        progress.Board = run.Board;
        if (IsSqlLog(job)) await SendPendingLogsAsync(run, ct);
        await RunPipelineAsync(run, async () =>
        {
            await CompressRescuedLogsAsync(run, rescued, ct);
            await ProduceAndCompressAsync(run, plan, today, () => restoreSkipped, progress, ct);
        }, ct);
        PruneStore(space, log);
        if (run.Errors.Count == 0)
            foreach (var file in leftovers)
            {
                TryDelete(file);
                log.Write(File.Exists(file) ? $"  not: önceki çalışmadan kalan ara yedek silinemedi: {file}" : $"  önceki çalışmadan kalan ara yedek silindi: {file}");
            }
        else if (leftovers.Count > 0) log.Write($"  not: SQL Server'da önceki çalışmadan kalan {leftovers.Count} yedek dosyası duruyor; bütün yedekler gönderilince silinir.");

        if (plan.Count == 0 && run.Errors.Count == 0)
        {
            log.Write("Bu replikada veya seçimde yedeklenecek veritabanı yok.");
            return new Outcome(run.Warnings ? "warning" : "success", "Yedeklenecek veritabanı yok", 0);
        }
        return Finish(run, $"{plan.Count} veritabanı, {job.Formats.Count} format, {job.Targets.Count} hedef");
    }

    /// <summary>
    /// Veritabanı yedeklerini alıp sıkıştırır. Bir yedek sıkıştırılırken sıradaki veritabanının SQL yedeği alınır:
    /// SQL Server diske yazarken 7-Zip işlemciyi kullanır, ikisi birbirini beklemez. Aynı anda en çok bir SQL
    /// yedeği ve bir sıkıştırma çalışır; bir veritabanının hatası diğerlerini durdurmaz. Geçici olabilecek bir
    /// hatayla alınamayanlar, diğerleri bitince bir kez daha denenir.
    /// </summary>
    private static async Task ProduceAndCompressAsync(ItemRun run, IReadOnlyList<(string Name, Func<Task<(string File, bool Compressed)>> Produce)> plan,
        string today, Func<bool> restoreSkipped, ProduceProgress progress, CancellationToken ct)
    {
        var again = new List<(string Name, Func<Task<(string File, bool Compressed)>> Produce)>();
        await ProducePassAsync(run, plan, today, restoreSkipped, progress, again, ct);
        if (again.Count == 0) return;
        run.Log.Write($"Alınamayan {again.Count} veritabanı yeniden denenecek: {string.Join(", ", again.Select(p => p.Name))}");
        await Task.Delay(RetryPause(run.Job.Schedule.Type is "daily" or "weekly" ? 120 : 20), ct);
        await ProducePassAsync(run, again, today, restoreSkipped, progress, null, ct);
    }

    /// <summary>Yetki, parola, bulunamayan veritabanı ya da bozuk yedek gibi yinelemekle düzelmeyen hatalar yeniden denenmez.</summary>
    public static bool WorthRetry(Exception e) => e switch
    {
        BackupCorruptException or BackupUnreachableException or FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException => false,
        Microsoft.Data.SqlClient.SqlException sql => !sql.Errors.Cast<Microsoft.Data.SqlClient.SqlError>().Any(x => x.Number is 229 or 262 or 911 or 916 or 4060 or 15404 or 18456),
        _ => true,
    };

    /// <param name="again">Doluysa yeniden denenmeye değer hatalar buraya eklenir; null ise (son deneme) hata olarak yazılır.</param>
    private static async Task ProducePassAsync(ItemRun run, IReadOnlyList<(string Name, Func<Task<(string File, bool Compressed)>> Produce)> plan,
        string today, Func<bool> restoreSkipped, ProduceProgress progress, List<(string Name, Func<Task<(string File, bool Compressed)>> Produce)>? again, CancellationToken ct)
    {
        Task<(string File, bool Compressed)>? Start(int i) => i < plan.Count ? Task.Run(async () =>
        {
            try { return await plan[i].Produce(); }
            finally { progress.Finished(); }
        }, ct) : null;
        var next = Start(0);
        try
        {
            for (var i = 0; i < plan.Count; i++)
            {
                var name = plan[i].Name;
                string? file = null;
                var compressed = false;
                var handed = false;
                try
                {
                    // Sıkıştırma yokken beklenen yedek ana göstergede; sıkıştırma başlayınca sıradaki yedek alt satırda görünür.
                    progress.Front(true);
                    try { (file, compressed) = await next!; }
                    finally
                    {
                        progress.Front(false);
                        next = Start(i + 1);   // hata da olsa sıradaki yedek başlar
                    }
                    run.Warnings |= restoreSkipped();
                    var raw = file;
                    // Log yedeğinin ham dosyası, arşivi doğrulanıp gönderilene ya da saklanana dek tutulur.
                    Action<bool>? settled = IsSqlLog(run.Job) ? ok => SettleRawLog(run, raw, ok) : null;
                    var item = new Item(name, new List<string> { file }, today, null, Compressed: compressed, Settled: settled);
                    await CompressItemAsync(run, item, ct);
                    handed = settled != null || SendsRaw(run, item);   // arşivlenmeyen dosyayı gönderen siler
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    // SqlClient iptali SqlException olarak bildirir; durdurulan iş "hata" yazılmaz.
                    ct.ThrowIfCancellationRequested();
                    if (again != null && file == null && WorthRetry(e))
                    {
                        run.Log.Write($"  not: {name} alınamadı, diğerleri bitince yeniden denenecek: {e.Message}");
                        again.Add(plan[i]);
                        continue;
                    }
                    run.Log.Write($"[{name}] HATA: {e.Message}");
                    run.Fail(name, e.Message, e is BackupCorruptException);
                }
                finally
                {
                    if (file != null && !handed)
                    {
                        if (IsSqlLog(run.Job)) PendingLogs.Rescue(run.Job, file, run.Log.Write);
                        else TryDelete(file);
                    }
                }
            }
        }
        finally
        {
            // İptal ya da beklenmeyen hatada yarım kalan sıradaki yedek beklenir ve dosyası silinir; log yedeği bekletilir.
            if (next != null)
                try
                {
                    var (left, _) = await next;
                    if (IsSqlLog(run.Job)) PendingLogs.Rescue(run.Job, left, run.Log.Write);
                    else TryDelete(left);
                }
                catch (Exception e) when (e is not OutOfMemoryException) { }
        }
    }

    /// <summary>Log yedeğinin ham dosyası: arşivi her yere ulaştıysa silinir, ulaşmadıysa bekletilir.</summary>
    private static void SettleRawLog(ItemRun run, string raw, bool ok)
    {
        if (ok) TryDelete(raw);
        else PendingLogs.Rescue(run.Job, raw, run.Log.Write);
    }

    private static readonly Regex RawLogName = new(@"^(?<name>.+)_(?<stamp>\d{8}-\d{6})\.trn$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Önceki çalışmalarda alınmış ama arşivlenip gönderilememiş log yedekleri: kendi alındıkları zamanla arşivlenir,
    /// doğrulanır ve gönderilir; geri yüklemede zincirdeki yerleri bu zamandır. Yine olmazsa beklemeye devam eder.
    /// </summary>
    private static async Task CompressRescuedLogsAsync(ItemRun run, IReadOnlyList<string> files, CancellationToken ct)
    {
        foreach (var file in files)
        {
            var m = RawLogName.Match(Path.GetFileName(file));
            if (!m.Success || !DateTime.TryParseExact(m.Groups["stamp"].Value, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) continue;
            run.Log.Write($"[{m.Groups["name"].Value}] önceki çalışmada alınmış log yedeği ({at:dd.MM.yyyy HH:mm:ss}) arşivlenip gönderiliyor");
            var raw = file;
            await CompressItemAsync(run, new Item(m.Groups["name"].Value, new List<string> { file }, at.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), null,
                Stamp: m.Groups["stamp"].Value, Settled: ok => SettleRawLog(run, raw, ok)), ct);
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
