using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;

namespace Backup360.Core;

/// <summary>Simülasyonun tek işlemi. FreeAfter: işlemden sonra hedefte kalan yer, geçici dosyalar sayılmadan. Step: "Kontrol", "Sil", "Yer aç", "Yedekle", "Öneri" ya da "Not". Level: ok | warning | error.</summary>
public sealed record SimRow(string Step, string What, long? Bytes, bool Estimated, long? FreeAfter, string Detail, string Level);

/// <summary>Bir diskin çalışma boyunca durumu. LowestAt: en az boş yerin kaldığı işlem.</summary>
public sealed record SimDisk(string Root, string Use, long FreeNow, long Lowest, string LowestAt, long FreeAfter);

/// <summary>İşin bir hedefteki yedeklerinin kapladığı yer, çalışmadan önce ve sonra. PerDay: tam yedeklerin günlük büyümesi.</summary>
public sealed record SimUsage(string Target, int Files, long Bytes, int FilesAfter, long BytesAfter, long? PerDay);

public sealed record SimResult(string Job, DateTime At, string Level, string Verdict, IReadOnlyList<SimRow> Rows, IReadOnlyList<SimDisk> Disks, int Items, long Bytes, double Seconds, IReadOnlyList<SimUsage> Usage)
{
    /// <summary>Panoya kopyalanan düz metin.</summary>
    public string ToText()
    {
        var text = new StringBuilder();
        text.AppendLine($"Simülasyon: {Job} · {At.ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture)} çalışması · yedek alınmadı, hiçbir dosya silinmedi");
        text.AppendLine(Verdict);
        foreach (var d in Disks) text.AppendLine(Simulation.Describe(d));
        foreach (var u in Usage) text.AppendLine(Simulation.Describe(u));
        text.AppendLine();
        foreach (var r in Rows)
            text.AppendLine($"{r.Step,-8} {(r.Level == "error" ? "HATA " : r.Level == "warning" ? "uyarı " : "")}{r.What}" + (r.Bytes is { } b ? $" · {(r.Estimated ? "~" : "")}{Simulation.Size(b)}" : "") +
                (r.FreeAfter is { } f ? $" · sonra {Simulation.Size(f)} boş" : "") + (r.Detail.Length > 0 ? " · " + r.Detail : ""));
        return text.ToString();
    }
}

/// <summary>
/// İşin sıradaki çalışmasını yedek almadan ve hiçbir yedeği silmeden işlem işlem hesaplar: kontroller, silinecek eski
/// yedekler, yazılacak dosyalar ve her adımdan sonra diskte kalan yer. Silme kararları gerçek çalışmanın kullandığı
/// kurallardan (<see cref="Cloud.Expired"/>, <see cref="Cloud.RoomOrder"/>) alınır; boyutlar öğelerin son yedeklerinden.
/// Yazdığı tek şey ön kontrolünkidir: yerel hedefte hemen silinen boş bir deneme dosyası.
/// </summary>
public static class Simulation
{
    /// <summary>Hiç yedeği olmayan klasörlerin boyutunu ölçmeye ayrılan toplam süre.</summary>
    private static readonly TimeSpan ScanLimit = TimeSpan.FromSeconds(8);

    /// <summary>İş düzenleme ekranındaki kutunun adı.</summary>
    public const string Option = "Hedef diskte yer kalmazsa en eski yedekleri sırayla sil";
    /// <summary>Yer yetmediği için yapılan silme.</summary>
    public const string RoomStep = "Yer aç";

    private static Job With(Job job)
    {
        var copy = System.Text.Json.JsonSerializer.Deserialize<Job>(System.Text.Json.JsonSerializer.Serialize(job))!;
        copy.DeleteOldestWhenFull = true;
        return copy;
    }

    private sealed record Unit(string Name, long Size, bool Estimated, bool Unknown, long Raw, string? RawDir, long Room, string Detail);

    public static string Size(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        var (value, i) = (Math.Abs((double)bytes), 0);
        while (value >= 1024 && i < units.Length - 1) { value /= 1024; i++; }
        return (bytes < 0 ? "−" : "") + value.ToString("0.#", CultureInfo.GetCultureInfo("tr-TR")) + " " + units[i];
    }

    public static string Describe(SimDisk d) =>
        $"{d.Root} ({d.Use}): şimdi {Size(d.FreeNow)} boş, en az {(d.Lowest < 0 ? $"{Size(-d.Lowest)} eksik" : Size(d.Lowest))}{(d.LowestAt.Length > 0 ? $" ({d.LowestAt})" : "")}, bitince {Size(d.FreeAfter)}";

    public static string Describe(SimUsage u) =>
        $"{u.Target} hedefinde bu işin yedekleri: şimdi {Size(u.Bytes)} ({u.Files} dosya), bitince {Size(u.BytesAfter)} ({u.FilesAfter} dosya)" + (BackupUsage.Growth(u.PerDay) is { Length: > 0 } g ? $" · yedekler {g}" : "");

    /// <param name="measure">Testler içindir: klasörün diski ve boş alanı.</param>
    public static async Task<SimResult> RunAsync(Job job, DateTime now, CancellationToken ct, Action<string>? stage = null, Func<string, (string Root, long Free)?>? measure = null)
    {
        measure ??= path => DiskSpace.Measure(path) is { } m ? (m.Root, m.Free) : null;
        var at = Preflight.Upcoming(job, now) ?? now;
        var rows = new List<SimRow>();

        stage?.Invoke("Bağlantılar ve yetkiler denetleniyor");
        var (issues, cluster) = await Preflight.InspectAsync(job, now, ct);
        rows.AddRange(Checks(job, issues));
        if (DiskSpace.Running(job)) rows.Add(new("Not", "İş şu an çalışıyor", null, false, null, "Boş alan, süren yedeğin ara dosyaları yüzünden olduğundan az görünebilir.", "warning"));

        stage?.Invoke("Hedefteki yedekler okunuyor");
        var folder = Cloud.JobFolder(job);
        var stock = new List<(string Name, string Root, List<(string Path, long Size)> Files)>();
        foreach (var name in job.Targets)
        {
            if (Cloud.LocalRoot(name) is not { } root)
            {
                rows.Add(new("Not", Cloud.TargetLabel(name), null, false, null, "Bulut hedefi: boş alan ve silinecek eski yedekler hesaba katılmaz.", "ok"));
                continue;
            }
            var files = new List<(string Path, long Size)>();
            stock.Add((name, root, files));
            // Klasör henüz yoksa ilk yedektir; okunamıyorsa nedeni kontrollerde yazılıdır.
            try { files.AddRange((await Cloud.ListHashesAsync(name, folder, ct, readFiles: false)).Select(f => (f.Key, f.Value.Size))); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        var archives = job.Mode is "archive" or "database" || (job.Mode == "dated" && job.DatedOutput != "folder");
        stage?.Invoke("Yedeklenecekler hesaplanıyor");
        var units = job.Mode switch
        {
            "mirror" or "sync" => new List<Unit>(),
            "database" => await DatabaseUnits(job, cluster, rows, ct),
            _ => await Task.Run(() => FileUnits(job, ct), ct),
        };
        if (job.Mode is "mirror" or "sync")
            rows.Add(new("Not", "Yazılacak dosyalar", null, false, null, "Bu iş yalnızca değişen dosyaları gönderir; ne kadar yazılacağı önceden hesaplanmaz.", "warning"));
        else if (job.Mode == "dated" && job.OnlyChanged || job.DaysFilter > 0 || Differential.Applies(job))
            rows.Add(new("Not", "En kötü durum hesaplanıyor", null, false, null, "İş değişmeyen öğeleri atlayabilir ya da fark yedeği alabilir; burada hepsinin tam yedeği alınacak sayılır.", "ok"));
        if (!archives && job.Mode == "dated" && (job.Keep > 0 || job.KeepDays > 0 || job.OnePerDay))
            rows.Add(new("Not", "Eski klasörler", null, false, null, "Klasör olarak gönderimde silinecek eski yedekler hesaplanmaz; gerçekte daha çok yer kalır.", "ok"));

        // Aynı başlangıçtan yeniden hesaplanabilir: diskler bir kez ölçülür, hedefteki dosyaların kopyasıyla çalışılır.
        var measured = new Dictionary<string, (string Root, long Free)?>(StringComparer.OrdinalIgnoreCase);
        (List<SimDisk> Disks, List<SimRow> Rows, List<SimUsage> Usage) Try(Job as_)
        {
            var disks = new Disks(p => measured.TryGetValue(p, out var known) ? known : measured[p] = measure(p));
            var targets = stock.Select(t => new Target(t.Name, folder, disks.Add(t.Root, "hedef"), t.Files)).ToList();
            var steps = new List<SimRow>();
            if (archives) DeleteExpired(as_, targets, at, steps);
            Play(as_, units, targets, disks, at, archives, steps);
            return (disks.All.Select(d => new SimDisk(d.Root, string.Join(", ", d.Uses), d.Start, d.Lowest, d.LowestAt, d.Free)).ToList(), steps,
                archives ? stock.Zip(targets, (s, t) => new SimUsage(s.Name, s.Files.Count, s.Files.Sum(f => f.Size), t.Files.Count, t.Files.Sum(f => f.Size),
                    BackupUsage.PerDay(BackupUsage.Of(job, s.Files).Values))).ToList() : new());
        }

        // Öğenin şu an hedefte kapladığı yer ve büyümesi.
        if (archives && stock.Count > 0)
        {
            var now_ = BackupUsage.Of(job, stock[0].Files);
            units = units.Select(u => now_.TryGetValue(RunSteps.ItemKey(u.Name), out var use) ? u with
            {
                Detail = string.Join(" · ", new[] { u.Detail, $"şu an {use.Count} yedek, {Size(use.Total)}", BackupUsage.Growth(use.PerDay) }.Where(x => x.Length > 0)),
            } : u).ToList();
        }
        var (list, played, usage) = Try(job);
        var (level, verdict) = Judge(job, rows, list, units);
        if (archives && !job.DeleteOldestWhenFull && list.Any(d => d.Lowest < 0) && stock.Count > 0)
        {
            // Yer yetmiyor ve seçenek kapalı: açılsaydı hangi yedeklerin silineceği ve bunun yetip yetmeyeceği.
            var (other, steps, _) = Try(With(job));
            var extra = steps.Where(r => r.Step == RoomStep).ToList();
            var fits = other.All(d => d.Lowest >= 0);
            var what = extra.Count == 0 ? "silinebilecek eski yedek yok; her öğenin en yeni yedeği korunur" : $"{extra.Count} eski yedek silinir ({Size(extra.Sum(r => r.Bytes ?? 0))})";
            rows.Add(new("Öneri", $"\"{Option}\" açılırsa", null, false, null, fits ? $"Yedek sığar: {what}. İşi Düzenle ile açıp seçebilirsiniz." : $"Yine sığmaz: {what}.", fits ? "ok" : "warning"));
            if (fits) verdict += $" \"{Option}\" seçeneği açılırsa sığar.";
        }
        rows.AddRange(played);
        var bytes = units.Sum(u => u.Size);
        return new SimResult(job.Name, at, level, verdict, rows, list, units.Count, bytes, Db.TypicalRunSeconds("job", job.Id), usage);
    }

    // ---------------------------------------------------------------- kontroller

    private static IEnumerable<SimRow> Checks(Job job, IReadOnlyList<PreflightIssue> issues)
    {
        static bool Is(PreflightIssue i, string prefix) => i.Topic.StartsWith(prefix, StringComparison.Ordinal);
        IEnumerable<SimRow> Group(string title, string fine, Func<PreflightIssue, bool> mine)
        {
            var found = issues.Where(mine).ToList();
            return found.Count == 0 ? new[] { new SimRow("Kontrol", title, null, false, null, fine, "ok") }
                : found.Select(i => new SimRow("Kontrol", i.Topic, null, false, null, i.Message, i.Level == Problems.Error ? "error" : "warning"));
        }
        if (job.Schedule.Type is "daily" or "weekly" || issues.Any(i => Is(i, "Windows görevi")))
            foreach (var r in Group("Windows görevi", "Zamanında başlayacak.", i => Is(i, "Windows görevi"))) yield return r;
        if (job.Mode == "database")
            foreach (var r in Group("Veritabanı sunucusu", "Bağlanılıyor; yedekleme yetkisi ve yedek klasörü uygun.", i => !Is(i, "Windows görevi") && !Is(i, "Hedef ") && !Is(i, "Kaynak "))) yield return r;
        else
            foreach (var r in Group("Kaynak klasörler", $"{job.Sources.Count} kaynağa ulaşılıyor.", i => Is(i, "Kaynak "))) yield return r;
        foreach (var target in job.Targets.Distinct(StringComparer.OrdinalIgnoreCase))
            foreach (var r in Group("Hedef " + Cloud.TargetLabel(target), "Yazılabiliyor.", i => i.Topic == "Hedef " + target)) yield return r;
    }

    private static (string Level, string Verdict) Judge(Job job, List<SimRow> rows, List<SimDisk> disks, List<Unit> units)
    {
        if (disks.Where(d => d.Lowest < 0).OrderBy(d => d.Lowest).FirstOrDefault() is { } full)
            return ("error", $"Yedek sığmaz: {full.Root} diskinde {full.LowestAt} sırasında yaklaşık {Size(-full.Lowest)} yer eksik kalır.");
        if (rows.Count(r => r.Step == "Kontrol" && r.Level == "error") is > 0 and var errors)
            return ("error", $"Yedek bu haliyle eksik kalır ya da alınamaz: {errors} kontrol başarısız.");
        if (job.Mode is "mirror" or "sync") return ("warning", "Kontroller tamam. Yazılacak boyut bu iş türünde önceden hesaplanmaz.");
        if (units.Count == 0) return ("warning", "Yedeklenecek öğe bulunamadı.");
        var unknown = units.Count(u => u.Unknown);
        if (unknown > 0) return ("warning", $"Hesap eksik: {unknown} öğenin daha önce yedeği alınmamış, boyutu bilinmiyor.");
        if (disks.Where(d => d.Lowest < DiskSpace.LowFree).OrderBy(d => d.Lowest).FirstOrDefault() is { } low)
            return ("warning", $"Yedek sığar ama yer çok az: {low.Root} diskinde en az {Size(low.Lowest)} kalır.");
        var fits = disks.Count > 0 ? "Yedek sığar." : "Kontroller tamam.";
        return rows.Any(r => r.Step == "Kontrol" && r.Level == "warning") ? ("warning", fits + " Kontrollerde uyarı var.") : ("ok", fits + " Engel bulunmadı.");
    }

    // ---------------------------------------------------------------- diskler

    private sealed class Disk(string root, long free)
    {
        public string Root { get; } = root;
        public List<string> Uses { get; } = new();
        public long Start { get; } = free;
        public long Free { get; private set; } = free;
        public long Lowest { get; private set; } = free;
        public string LowestAt { get; private set; } = "";

        /// <summary>O an duran ara dosyalar çıkarıldığında kalan yer: iş ilerledikçe hedefte kalıcı olarak ne azaldığı.</summary>
        public long Settled => Free + _temporary;
        private long _temporary;

        public void Write(long bytes, string during, bool temporary = false)
        {
            Free -= bytes;
            if (temporary) _temporary += bytes;
            if (Free < Lowest) (Lowest, LowestAt) = (Free, during);
        }

        public void Release(long bytes, bool temporary = false)
        {
            Free += bytes;
            if (temporary) _temporary -= bytes;
        }
    }

    /// <summary>Aynı birimdeki klasörler tek disktir. Ölçülemeyen klasör için null döner, hesaba katılmaz.</summary>
    private sealed class Disks(Func<string, (string Root, long Free)?> measure)
    {
        public List<Disk> All { get; } = new();

        public Disk? Add(string path, string use)
        {
            if (measure(path) is not { } m) return null;
            var disk = All.FirstOrDefault(d => string.Equals(d.Root, m.Root, StringComparison.OrdinalIgnoreCase));
            if (disk == null) All.Add(disk = new Disk(m.Root, m.Free));
            if (!disk.Uses.Contains(use)) disk.Uses.Add(use);
            return disk;
        }
    }

    private sealed class Target(string name, string folder, Disk? disk, IEnumerable<(string Path, long Size)> files)
    {
        public string Name { get; } = name;
        public Disk? Disk { get; } = disk;
        public List<(string Path, long Size)> Files { get; } = files.ToList();
        public HashSet<string> Raws { get; } = Cloud.RecordedRaws(name, folder);

        public (int Count, long Bytes) Delete(IReadOnlyCollection<string> paths)
        {
            var gone = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var bytes = Files.Where(f => gone.Contains(f.Path)).Sum(f => f.Size);
            var count = Files.RemoveAll(f => gone.Contains(f.Path));
            Disk?.Release(bytes);
            return (count, bytes);
        }

        public List<string> Expired(Job job, DateTime at, string key)
        {
            var suffix = BackupRunner.RetentionSuffix(job);
            var fulls = suffix == Cloud.LogSuffix ? Cloud.NewestFulls(Files.Select(f => f.Path)) : null;
            return Cloud.Expired(Files.Select(f => f.Path), key, job.Keep, job.KeepDays, at, job.OnePerDay, suffix, fulls);
        }

        /// <summary>Yer yetmiyorsa gerçek çalışmanın sileceği yedekleri aynı sırayla, tek tek siler.</summary>
        public void MakeRoom(Job job, long need, DateTime at, Action<string, long> deleted)
        {
            if (Disk == null || !(job.DeleteOldestWhenFull || job.KeepDays > 0) || Disk.Free >= need + Cloud.RoomMargin) return;
            var due = job.DeleteOldestWhenFull ? null : at.Date.AddDays(-job.KeepDays).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            foreach (var path in Cloud.RoomOrder(Files, Raws, due, job.DeleteOldestWhenFull ? null : BackupRunner.RetentionSuffix(job)).Select(x => x.Path).ToList())
            {
                if (Disk.Free >= need + Cloud.RoomMargin) break;
                deleted(path, Delete(new[] { path }).Bytes);
            }
        }
    }

    // ---------------------------------------------------------------- akış

    private static void DeleteExpired(Job job, List<Target> targets, DateTime at, List<SimRow> rows)
    {
        foreach (var target in targets)
        {
            var old = Formats.RetentionKeys(job).SelectMany(key => target.Expired(job, at, key)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var day in old.GroupBy(Day).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                var (count, bytes) = target.Delete(day.ToList());
                var date = DateTime.ParseExact(day.Key, "yyyyMMdd", CultureInfo.InvariantCulture).ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
                rows.Add(new("Sil", $"{date} yedekleri", bytes, false, target.Disk?.Free, $"{count} dosya, saklama süresi dolduğu için yeni yedekten önce silinir" + On(targets, target), "ok"));
            }
        }
    }

    private static string Day(string path) => System.Text.RegularExpressions.Regex.Match(path, @"_(\d{8})-\d{6}\.[A-Za-z0-9.]+$").Groups[1].Value;
    private static string On(List<Target> targets, Target target) => targets.Count > 1 ? $" ({target.Name})" : "";

    /// <summary>
    /// Gerçek akışın sırası: bir öğe arşivlenirken sıradakinin SQL yedeği alınır, önceki öğe gönderilir. Bu yüzden ara
    /// dosyaların bir kısmı aynı anda diskte durur; en dolu an buna göre bulunur.
    /// </summary>
    private static void Play(Job job, List<Unit> units, List<Target> targets, Disks disks, DateTime at, bool archives, List<SimRow> rows)
    {
        if (units.Count == 0) return;
        var work = archives && units.Any(u => u.Size > 0) ? disks.Add(WorkFolder.Chosen ?? Path.GetTempPath(), "geçici klasör") : null;
        var sent = Parallel(job, targets);
        var keeps = WorkFolder.Chosen != null && WorkFolder.KeepDays > 0 && !job.Targets.Any(Cloud.IsLocalPath);
        var raw = units.Select(u => u.RawDir != null ? disks.Add(u.RawDir, "SQL Server yedek klasörü") : work).ToArray();
        var stamp = at.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var dir = job.Mode != "archive" ? (job.Mode == "database" || job.UseDateFolder ? at.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : at.ToString("dd-MM-yyyy_HH_mm", CultureInfo.InvariantCulture)) + "/" : "";
        var formats = archives ? job.Formats : new List<string> { "" };
        bool Direct(Unit u) => job.RawSql && u.Raw > 0 && string.IsNullOrEmpty(job.PasswordEnc) && u.Size == u.Raw * formats.Count;

        void Room(Target target, string item, long need, string when) => target.MakeRoom(job, need, at, (path, size) =>
            rows.Add(new(RoomStep, Title(path), size, false, target.Disk!.Settled, $"{item} {when} yer yetmiyor ({Size(need)} gerekli): {(job.DeleteOldestWhenFull ? "en eski" : "süresi bugün dolan")} yedek silinir" + On(targets, target), "ok")));

        void Sql(int i)
        {
            if (i >= units.Count || units[i].Raw == 0) return;
            if (units[i].Room > 0)
                foreach (var t in targets.Where(t => t.Disk != null && t.Disk == raw[i])) Room(t, units[i].Name, units[i].Room, "SQL yedeği için");
            raw[i]?.Write(units[i].Raw, units[i].Name + " SQL yedeği", temporary: true);
        }

        void Send(int i)
        {
            var u = units[i];
            var direct = Direct(u);
            var free = (long?)null;
            var replaced = new List<SimRow>();
            foreach (var target in targets)
                foreach (var format in direct ? new List<string> { "" } : formats)
                {
                    var size = direct ? u.Raw : u.Size / formats.Count;
                    Room(target, u.Name, size, "hedefe yazılırken");
                    target.Disk?.Write(size, u.Name + " hedefe yazılırken");
                    if (target == targets[0]) free = target.Disk?.Settled;
                    if (!archives) continue;
                    var extension = direct ? Formats.RawExtension(job) : Formats.Get(format).Extension;
                    target.Files.Add(($"{dir}{u.Name}_{stamp}.{extension}", size));
                    if (direct) target.Raws.Add($"{dir}{u.Name}_{stamp}.{extension}");
                    foreach (var key in Formats.RetentionKeys(job).Where(k => k.Split('|').Contains(extension)))
                        foreach (var path in target.Expired(job, at, key))
                        {
                            var (_, size2) = target.Delete(new[] { path });
                            replaced.Add(new("Sil", Title(path), size2, false, target.Disk?.Settled, $"{u.Name} yedeği yenilendi; saklama kuralı gereği önceki silinir" + On(targets, target), "ok"));
                        }
                }
            if (direct) raw[i]?.Release(u.Raw, temporary: true);
            else if (archives && !keeps) work?.Release(u.Size, temporary: true);
            rows.Add(new("Yedekle", u.Name, u.Unknown ? null : u.Size, u.Estimated, free, u.Detail, u.Unknown || free < 0 ? "warning" : "ok"));
            rows.AddRange(replaced);
        }

        Sql(0);
        var next = 0;
        for (var i = 0; i < units.Count; i++)
        {
            Sql(i + 1);
            if (archives && !Direct(units[i]))
            {
                work?.Write(units[i].Size, units[i].Name + " arşivlenirken", temporary: !keeps);
                raw[i]?.Release(units[i].Raw, temporary: true);
            }
            while (i - next >= sent) Send(next++);
        }
        while (next < units.Count) Send(next++);
    }

    /// <summary>Gönderim sıkıştırmanın kaç öğe gerisinden gelir: yerel diskte bir, yavaş bulut bağlantısında sıra dolana dek.</summary>
    private static int Parallel(Job job, List<Target> targets)
    {
        var (workers, queue) = BackupRunner.Parallelism(job);
        return targets.Count == job.Targets.Count ? 1 : workers + queue;
    }

    /// <summary>"2026-12-26/ERP_FULL_20261226-010003.7z" → "ERP_FULL · 26.12.2026 01:00".</summary>
    private static string Title(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        var m = System.Text.RegularExpressions.Regex.Match(name, @"^(?<item>.+)_(?<stamp>\d{8}-\d{6})\.[A-Za-z0-9.]+$");
        return m.Success && DateTime.TryParseExact(m.Groups["stamp"].Value, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
            ? $"{m.Groups["item"].Value} · {at.ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture)}" : name;
    }

    // ---------------------------------------------------------------- öğeler

    /// <summary>Öğe ve uzantı başına son tam yedeğin boyutu (hedeflerden biri yeter).</summary>
    private static Dictionary<string, long> LastSizes(Job job)
    {
        var suffix = BackupRunner.RetentionSuffix(job);
        var extensions = job.Formats.Select(f => Formats.Get(f).Extension).Append(Formats.RawExtension(job)).Distinct().ToList();
        return Db.Query("SELECT path, size FROM backup_files WHERE job_id=$j", r => (Path: r.GetString(0), Size: r.GetInt64(1)), ("$j", job.Id))
            .SelectMany(f => extensions.Select(e => (Extension: e, Name: Cloud.ParseBackup(f.Path, e, suffix), f.Size)))
            .Where(x => x.Name is { Base: null })
            .GroupBy(x => x.Name!.Item + "|" + x.Extension, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.Name!.Stamp, StringComparer.Ordinal).First().Size, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Seçili biçimlerin son boyutları toplamı; birinin bile kaydı yoksa null.</summary>
    private static long? Known(Job job, Dictionary<string, long> last, string item)
    {
        long total = 0;
        foreach (var format in job.Formats)
            if (last.TryGetValue(item + "|" + Formats.Get(format).Extension, out var size)) total += size;
            else return null;
        return total;
    }

    private static List<Unit> FileUnits(Job job, CancellationToken ct)
    {
        var last = LastSizes(job);
        var watch = Stopwatch.StartNew();
        var excluded = Cloud.Excluder(job.Excludes);
        var folderOutput = job.Mode == "dated" && job.DatedOutput == "folder";
        var copies = folderOutput ? 1 : job.Formats.Count;

        Unit Make(string name, Func<IEnumerable<string>> paths)
        {
            if (!folderOutput && Known(job, last, name) is { } known) return new(name, known, false, false, 0, null, 0, "");
            var size = Measure(paths(), excluded, watch, ct);
            return size is { } s ? new(name, s * copies, true, false, 0, null, 0, folderOutput ? "" : "ilk yedek, sıkıştırılmamış boyut")
                : new(name, 0, true, true, 0, null, 0, "daha önce yedeği yok, boyutu ölçülemedi");
        }

        if (job.Mode != "dated")
            return job.Sources.Any(s => File.Exists(s) || Directory.Exists(s)) ? new() { Make(Cloud.SafeName(job.Name), () => job.Sources) } : new();

        var off = job.ItemsOff.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var choices = BackupRunner.InOrder(BackupRunner.ItemChoices(job.Sources, job.EachFile).Where(c => !off.Contains(c.Name)), c => c.Name, job.ItemOrder);
        var units = choices.Select(c => Make(c.Name, () => Paths(job, c.Name))).ToList();
        // Boş klasörün yedeği alınmaz.
        return units.Where(u => u.Size > 0 || u.Unknown).ToList();
    }

    /// <summary>Öğenin diskteki yolu; adlar yedekteki kurallarla karşılaştırılır.</summary>
    private static IEnumerable<string> Paths(Job job, string item)
    {
        foreach (var source in job.Sources.Where(Directory.Exists))
        {
            var prefix = job.Sources.Count > 1 ? Cloud.SafeName(Path.GetFileName(Path.TrimEndingDirectorySeparator(source))) + "__" : "";
            if (!item.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var name = item[prefix.Length..];
            if (name == "_KokDosyalar") return Directory.EnumerateFiles(source);
            if (Directory.EnumerateDirectories(source).FirstOrDefault(d => string.Equals(Cloud.SafeName(Path.GetFileName(d)), name, StringComparison.OrdinalIgnoreCase)) is { } dir) return new[] { dir };
            if (Directory.EnumerateFiles(source).FirstOrDefault(f => Cloud.SafeName(Path.GetFileName(f)) is var n && (string.Equals(n, name, StringComparison.OrdinalIgnoreCase) || string.Equals(n + "_dosya", name, StringComparison.OrdinalIgnoreCase))) is { } file) return new[] { file };
        }
        return Array.Empty<string>();
    }

    /// <summary>Dosyaların toplam boyutu; süre dolarsa null. Hariç tutulanlar ve sistem dosyaları sayılmaz.</summary>
    private static long? Measure(IEnumerable<string> paths, Func<string, bool> excluded, Stopwatch watch, CancellationToken ct)
    {
        long total = 0;
        var pending = new Stack<DirectoryInfo>();
        try
        {
            foreach (var path in paths)
                if (Directory.Exists(path)) pending.Push(new DirectoryInfo(path));
                else if (File.Exists(path)) total += new FileInfo(path).Length;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            if (watch.Elapsed > ScanLimit) return null;
            FileSystemInfo[] entries;
            try { entries = pending.Pop().GetFileSystemInfos(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var entry in entries)
                if (entry.Attributes.HasFlag(FileAttributes.System) || excluded(entry.Name)) continue;
                else if (entry is DirectoryInfo sub) { if (!sub.Attributes.HasFlag(FileAttributes.ReparsePoint)) pending.Push(sub); }
                else if (entry is FileInfo file) total += file.Length;
        }
        return total;
    }

    private static async Task<List<Unit>> DatabaseUnits(Job job, SqlCluster? cluster, List<SimRow> rows, CancellationToken ct)
    {
        var last = LastSizes(job);
        var units = new List<Unit>();
        if (job.DbEngine != "mssql")
        {
            var names = job.DbNames.AsEnumerable();
            if (job.DbEngine is "mysql" or "postgres" && job.DbAll)
                try { names = job.DbEngine == "mysql" ? await MySqlEngine.ListAsync(job, ct) : await PostgresEngine.ListAsync(job, ct); }
                catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException)) { }   // nedeni kontrollerde yazılı
            var files = job.DbEngine is not ("mysql" or "postgres");
            foreach (var name in names)
            {
                var item = Cloud.SafeName(files ? Path.GetFileNameWithoutExtension(name) : name);
                var length = files && File.Exists(name) ? new FileInfo(name).Length : 0;
                var known = Known(job, last, item);
                var size = known ?? length * job.Formats.Count;
                units.Add(new(item, size, known == null, size == 0, length, null, 0, known != null ? "" : length > 0 ? "ilk yedek, sıkıştırılmamış boyut" : "daha önce yedeği yok, boyutu bilinmiyor"));
            }
            return units;
        }
        if (cluster == null || cluster.Blocked != null) return units;   // bağlanılamadı; nedeni kontrollerde yazılı
        foreach (var node in cluster.Nodes.Where(n => n.Unreadable == null))
        {
            var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var compress = false;
            try
            {
                sizes = await MsSql.DataSizesAsync(node.Job, ct);
                compress = (job.LowImpact || job.RawSql || CpuLimit.SqlServerHere) && await MsSql.SupportsCompressionAsync(node.Job, ct);
            }
            catch (SqlException) { }
            foreach (var db in MsSql.LargestFirst(node.Chosen, sizes))
            {
                var label = cluster.Label(node, db.Name);
                var decision = AlwaysOn.Decide(db, job.DbType, cluster.Many ? "current" : job.DbAgPolicy, job.DbCopyOnly);
                if (decision.Kind != DecisionKind.Run)
                {
                    rows.Add(new("Not", label + " yedeklenmez", null, false, null, decision.Reason, decision.Kind == DecisionKind.Skip ? "ok" : "warning"));
                    continue;
                }
                var name = $"{Cloud.SafeName(label)}_{job.DbType.ToUpperInvariant()}";
                var data = sizes.GetValueOrDefault(db.Name);
                var raw = last.TryGetValue(name + "|" + Formats.RawExtension(job), out var kept) && job.RawSql ? kept : (long?)null;
                var known = raw * job.Formats.Count ?? Known(job, last, name);
                // Hiç yedeği yoksa: sıkıştırılmış tam yedek veri boyutunun yaklaşık yarısından küçüktür. Fark ve logda tahmin yapılmaz.
                var guess = job.DbType == "full" ? compress ? data / 2 : data : 0;
                var size = known ?? guess * job.Formats.Count;
                var file = compress ? size / job.Formats.Count : job.DbType == "full" ? Math.Max(data, size / job.Formats.Count) : size / job.Formats.Count;
                units.Add(new(name, size, known == null, size == 0, file, node.Place.ReadDir, job.DbType == "full" ? guess : 0,
                    (cluster.Many ? node.Name + " sunucusundan" : "") + (known == null ? (cluster.Many ? "; " : "") + "daha önce yedeği yok, tahmin" : "")));
            }
        }
        return units;
    }
}
