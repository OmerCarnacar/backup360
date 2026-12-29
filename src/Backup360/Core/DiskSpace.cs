using System.Globalization;
using System.Runtime.InteropServices;

namespace Backup360.Core;

/// <summary>Bir diskin durumu: hangi işler hangi amaçla kullanıyor, boş alan ve sorunsa ne kadar gerektiği.</summary>
public sealed record DiskIssue(string Root, string Uses, long Free, long Total, long Need, string Level, string Message);

/// <summary>
/// Yerel hedef diskin doluluk tahmini, saklama kuralları hesaba katılarak. DailyBytes: diski kullanan bütün işlerin
/// günde yazdığı. DaysLeft: dolacağı gün; dolmuyorsa null. LowestFree: en dolu andaki boş alan. Reserve: aynı diskteki
/// ara dosyalar için gereken pay. Unlimited: saklama kuralı olmayan işler. MaxKeepDays: sığan en uzun saklama süresi.
/// Covered: disk doluyor ama "yer kalmazsa en eskileri sil" açık olduğundan yedek yine sığar. StoredDays, StoredBytes: bu işin
/// diskte duran yedekleri. OtherBackups: aynı diskteki diğer işlerin yedekleri.
/// </summary>
public sealed record DiskForecast(string Root, long Free, long Total, long DailyBytes, double? DaysLeft,
    long LowestFree = 0, long Reserve = 0, IReadOnlyList<string>? Unlimited = null, int? MaxKeepDays = null, bool DeletesOldest = false,
    bool Covered = false, int StoredDays = 0, long StoredBytes = 0, long OtherBackups = 0)
{
    public bool Tight => DaysLeft == null && DailyBytes > 0 && LowestFree < Reserve;
}

/// <summary>
/// Yedeklerin yazıldığı disklerde yeterli alan denetimi: geçici çalışma klasörü, SQL Server yedek klasörü ve
/// yerel hedefler. İşin son başarılı yedeklerine göre gereken alan tahmin edilir. Alan yetmezse ya da disk
/// dolmak üzereyse Sorunlar'a kayıt düşer ve e-posta bir kez gider; alan açılınca kayıt kendiliğinden kapanır.
/// Yedek bu yüzden durdurulmaz: tahmin yanılabilir, yedeğin alınması her zaman denenir.
/// </summary>
public static class DiskSpace
{
    public const string Kind = "disk", Name = "Disk alanı";
    public const long MinNeed = 1L << 30, LowFree = 5L << 30;
    public const double LowPercent = 10;
    /// <summary>Saklama kuralına rağmen bu kadar gün içinde dolacak disk önceden bildirilir.</summary>
    public const int WarnDays = 7;

    /// <summary>İşin yazdığı klasörler ve amaçları.</summary>
    public static List<(string Path, string Use)> Locations(Job job)
    {
        var list = new List<(string, string)>();
        if (job.Mode is not ("mirror" or "sync")) list.Add((WorkFolder.Chosen ?? Path.GetTempPath(), "geçici çalışma klasörü"));
        if (job.Mode == "database" && job.DbEngine == "mssql" && job.DbBackupDir.Trim().Length > 0) list.Add((job.DbBackupDir.Trim(), "SQL Server yedek klasörü"));
        foreach (var t in job.Targets)
        {
            if (Cloud.IsLocalPath(t)) list.Add((t, "yerel hedef"));
            else if (TargetStore.Load(t) is { Type: "alias" or "local" } d && d.Path.Length > 0) list.Add((d.Path, $"{t} hedefi"));
        }
        return list;
    }

    /// <summary>
    /// Geçici klasörde ve SQL Server yedek klasöründe aynı anda duran dosyalar: biri hazırlanırken öncekisi gönderilir,
    /// yani en büyük iki yedek dosyası (son başarılı çalışmanın) ve %10 pay. Dosya kaydı yoksa <see cref="Need"/>.
    /// Önceden bütün çalışmanın iki katı aranıyordu; 27 veritabanlık işte bu, hiç gerekmeyen 158 GB demekti.
    /// </summary>
    public static long WorkNeed(Job job)
    {
        var started = Db.Query("SELECT started FROM runs WHERE kind='job' AND ref_id=$j AND status IN ('success','warning') ORDER BY id DESC LIMIT 1",
            r => r.GetString(0), ("$j", job.Id)).FirstOrDefault();
        if (started == null) return Need(job);
        var sizes = Db.Query("SELECT MAX(size) FROM backup_files WHERE job_id=$j AND created>=$s GROUP BY path ORDER BY 1 DESC LIMIT 2",
            r => r.IsDBNull(0) ? 0L : r.GetInt64(0), ("$j", job.Id), ("$s", started));
        return sizes.Count == 0 ? Need(job) : Math.Max(MinNeed, sizes.Sum() * 11 / 10);
    }

    /// <summary>Bir çalışmanın en çok ne kadar yer kaplayabileceği: son başarılı yedeklerin en büyüğünün iki katı.</summary>
    public static long Need(Job job)
    {
        var last = Db.Query("SELECT bytes FROM runs WHERE kind='job' AND ref_id=$j AND status IN ('success','warning') ORDER BY id DESC LIMIT 5",
            r => r.IsDBNull(0) ? 0L : r.GetInt64(0), ("$j", job.Id));
        return Math.Max(MinNeed, (last.Count > 0 ? last.Max() : 0) * 2);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceExW(string directory, out long freeToCaller, out long total, out long totalFree);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumePathNameW(string path, char[] volume, int length);

    /// <summary>Klasörün bulunduğu birim ve boş alanı; ağ paylaşımında (UNC) da çalışır. Ulaşılamazsa null.</summary>
    public static (string Root, long Free, long Total)? Measure(string path)
    {
        try
        {
            var dir = Path.GetFullPath(path);
            // Yalnızca aynı birim içinde yukarı çıkılır: erişilemeyen ağ paylaşımı yerel diskin kökü sanılmamalı.
            var pathRoot = Path.GetPathRoot(dir) ?? "";
            while (!Directory.Exists(dir) && Path.GetDirectoryName(dir) is { } parent && parent.Length >= pathRoot.Length && parent.StartsWith(pathRoot, StringComparison.OrdinalIgnoreCase)) dir = parent;
            if (!Directory.Exists(dir) || !GetDiskFreeSpaceExW(dir, out var free, out var total, out _)) return null;
            var buffer = new char[1024];
            var root = GetVolumePathNameW(dir, buffer, buffer.Length) ? new string(buffer).TrimEnd('\0') : Path.GetPathRoot(dir) ?? dir;
            return (root, free, total);
        }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException) { return null; }
    }

    internal static string Size(long bytes) => bytes >= 1L << 30
        ? (bytes / (double)(1L << 30)).ToString("0.0", CultureInfo.GetCultureInfo("tr-TR")) + " GB"
        : (bytes / (double)(1L << 20)).ToString("0", CultureInfo.GetCultureInfo("tr-TR")) + " MB";

    /// <summary>
    /// İşin yerel hedef disklerinin dolup dolmayacağı. Aynı diske yazan diğer zamanlanmış işler de sayılır; saklama
    /// kurallarının sileceği yedekler düşülür (<see cref="DiskOutlook"/>). Günlük yazılan miktar, yedek gönderilen
    /// son 7 günün ortalamasıdır. Yedek geçmişi yoksa DailyBytes 0 ve DaysLeft null döner.
    /// </summary>
    public static List<DiskForecast> Forecast(Job job, Func<string, (string Root, long Free, long Total)?>? measure = null)
    {
        measure ??= Measure;
        var result = new List<DiskForecast>();
        var jobs = Db.Jobs().Where(j => j.Id != job.Id && Plans.ScheduleOf(j).Type != "none").Prepend(job).ToList();
        foreach (var target in job.Targets)
        {
            if (Cloud.LocalRoot(target) is not { } path || measure(path) is not { } m) continue;
            bool Here(string root) => string.Equals(root, m.Root, StringComparison.OrdinalIgnoreCase);
            if (result.Any(f => Here(f.Root))) continue;

            var streams = new List<(Job Job, DiskStream Stream)>();
            long reserve = 0;
            foreach (var other in jobs)
            {
                var mine = other.Targets.Where(t => Cloud.LocalRoot(t) is { } p && measure(p) is { } x && Here(x.Root))
                    .Select(t => DiskOutlook.StreamOf(other, t, m.Total - m.Free)).OfType<DiskStream>().ToList();
                streams.AddRange(mine.Select(x => (other, x)));
                // Geçici klasör ya da SQL yedek klasörü aynı diskteyse ara dosyalara da yer gerekir.
                if (mine.Count > 0 && Locations(other).Where(l => !l.Use.Contains("hedef")).Any(l => measure(l.Path) is { } x && Here(x.Root)))
                    reserve = Math.Max(reserve, mine.Max(x => x.PerDay));
            }
            var all = streams.Select(x => x.Stream).ToList();
            var week = Enum.GetValues<DayOfWeek>();
            var daily = all.Sum(x => x.PerDay * week.Count(x.Writes) / 7);
            var (full, lowest) = DiskOutlook.Simulate(all, m.Free, DateTime.Today);

            int? fits = null;
            if (full != null || lowest < reserve)
                for (var keep = Math.Min(60, job.KeepDays > 0 ? job.KeepDays - 1 : 60); keep >= 1 && fits == null; keep--)
                {
                    var extra = job.Differential ? Math.Max(1, job.FullEveryDays) : 0;
                    var (f, low) = DiskOutlook.Simulate(streams.Select(x => x.Job == job ? x.Stream with { KeepDays = keep + extra } : x.Stream).ToList(), m.Free, DateTime.Today);
                    if (f == null && low >= reserve) fits = keep;
                }
            var own = streams.Where(x => x.Job == job).SelectMany(x => x.Stream.Stored).ToList();
            var covered = full != null && all.Any(x => x.DeletesOldest) && DiskOutlook.Simulate(all, m.Free, DateTime.Today, force: true).FullAfter == null;
            result.Add(new DiskForecast(m.Root, m.Free, m.Total, daily, full, lowest, reserve,
                streams.Where(x => !x.Stream.Limited).Select(x => x.Job.Name).Distinct().ToList(), fits, job.DeleteOldestWhenFull,
                covered, own.Select(x => x.Day).Distinct().Count(), own.Sum(x => x.Bytes), streams.Where(x => x.Job != job).Sum(x => x.Stream.Stored.Sum(y => y.Bytes))));
        }
        return result;
    }

    public static string Describe(DiskForecast f)
    {
        var text = $"{f.Root} hedef diski: {Size(f.Free)} boş (toplam {Size(f.Total)})";
        if (f.DailyBytes <= 0) return text + ".";
        return text + $" · günde yaklaşık {Size(f.DailyBytes)} yazılıyor · " + Outlook(f);
    }

    /// <summary>Tahminin sonucu ve dolacaksa ne yapılacağı.</summary>
    public static string Outlook(DiskForecast f)
    {
        var advice = f.MaxKeepDays is { } keep ? $" Dolmaması için bu işte en çok {keep} günlük yedek saklayın." : " Saklama süresini kısaltmak yetmiyor; disk büyütülmeli ya da başka bir hedef seçilmeli.";
        if (f.DeletesOldest) advice += " Yer kalmazsa bu işin en eski yedekleri sırayla silinir.";
        if (f.Covered)
            return "saklama süresinin tamamı diske sığmıyor. Yedek yine alınır: yer açmak için en eski yedekler süresinden önce silinir."
                + (f.MaxKeepDays is { } days ? $" Diske {days} günlük yedek sığıyor." : "");
        if (f.DaysLeft is not { } left)
            return f.Tight
                ? $"eski yedekler silindiği için dolmaz, ama en dolu anda yalnızca yaklaşık {Size(Math.Max(0, f.LowestFree))} boş kalır; aynı diskteki ara dosyalara yetmeyebilir.{advice}"
                : $"eski yedekler silindiği için dolmaz; en dolu anda yaklaşık {Size(f.LowestFree)} boş kalır.";
        if (left < 1) return "bir sonraki yedeğe yer yetmiyor." + advice;
        var when = left >= DiskOutlook.Horizon ? "2 yıldan uzun sürede dolar." : $"yaklaşık {Math.Floor(left):0} gün sonra dolar.";
        var why = f.Unlimited is { Count: > 0 } names ? $"eski yedekler silinmediği için ({string.Join(", ", names)}) " : "saklama kuralına rağmen ";
        return why + when + (left >= DiskOutlook.Horizon ? "" : advice);
    }

    /// <summary>Diski neyin doldurduğu; uyarının nedeni rakamlardan görülür.</summary>
    public static string Usage(DiskForecast f)
    {
        var other = Math.Max(0, f.Total - f.Free - f.StoredBytes - f.OtherBackups);
        return $"Diskte bu işin {f.StoredDays} günlük yedeği {Size(f.StoredBytes)}, diğer işlerin yedekleri {Size(f.OtherBackups)}, başka dosyalar {Size(other)}; günde yaklaşık {Size(f.DailyBytes)} yazılıyor.";
    }

    /// <summary>
    /// Disk başına değerlendirme. Geçici ve SQL yedek klasörü için <see cref="WorkNeed"/> aranır. Yerel hedefte
    /// yalnızca boş alana bakılmaz: saklama kuralı eski yedekleri sileceği için tahmin (<see cref="Forecast"/>)
    /// esas alınır; tahmin yapılamıyorsa son yedeklere göre gereken alan aranır.
    /// </summary>
    public static List<DiskIssue> Check(IEnumerable<Job> jobs, Func<string, (string Root, long Free, long Total)?>? measure = null)
    {
        measure ??= Measure;
        jobs = jobs.ToList();
        var forecasts = jobs.SelectMany(j => Forecast(j, measure).Select(f => (Job: j, Forecast: f))).ToList();
        var disks = new Dictionary<string, (long Free, long Total, long Need, SortedSet<string> Uses)>(StringComparer.OrdinalIgnoreCase);
        foreach (var job in jobs)
        {
            var work = WorkNeed(job);
            var forecast = forecasts.Where(x => x.Job == job && x.Forecast.DailyBytes > 0).Select(x => x.Forecast.Root).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (path, use) in Locations(job))
            {
                if (measure(path) is not { } m) continue;
                var need = !use.Contains("hedef") ? work : forecast.Contains(m.Root) ? 0 : Need(job);
                var d = disks.TryGetValue(m.Root, out var known) ? known : (Free: m.Free, Total: m.Total, Need: 0L, Uses: new SortedSet<string>());
                d.Uses.Add($"{job.Name}: {use}");
                disks[m.Root] = (m.Free, m.Total, Math.Max(d.Need, need), d.Uses);
            }
        }
        var issues = new List<DiskIssue>();
        foreach (var (root, d) in disks)
        {
            var uses = string.Join(", ", d.Uses);
            var percent = d.Total > 0 ? 100.0 * d.Free / d.Total : 100;
            if (d.Free < d.Need)
                issues.Add(new DiskIssue(root, uses, d.Free, d.Total, d.Need, Problems.Error,
                    $"{root} diskinde yer yetersiz: boş {Size(d.Free)}, son yedeklere göre en az {Size(d.Need)} gerekebilir. Yedek yarıda kalabilir. Kullanan: {uses}."));
            else if (d.Free < LowFree || percent < LowPercent)
            {
                // Yedek hedefinde "dolmak üzere" tek başına bir şey söylemez: sıradaki yedek sığıyor mu, yeri ne dolduruyor?
                // Sığmıyorsa aşağıda hata yazılır. Aynı diskte birkaç iş varsa en çok yer kaplayan anlatılır.
                var (owner, f) = forecasts.Where(x => x.Forecast.DailyBytes > 0 && string.Equals(x.Forecast.Root, root, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(x => x.Forecast.StoredBytes).FirstOrDefault();
                var shown = (Math.Floor(percent * 10) / 10).ToString("0.#", CultureInfo.GetCultureInfo("tr-TR"));   // %9,8 "%10" görünmesin
                issues.Add(new DiskIssue(root, uses, d.Free, d.Total, d.Need, Problems.Warning, f == null
                    ? $"{root} diski dolmak üzere: boş {Size(d.Free)} (%{shown}). Kullanan: {uses}."
                    : $"{root} diski dolmak üzere ({owner.Name}): boş {Size(d.Free)} (%{shown}). Sıradaki yedek sığar: {Outlook(f)} {Usage(f)} Kullanan: {uses}."));
            }
        }
        // Saklama kuralına göre bir sonraki yedek sığmıyorsa hata; birkaç gün içinde dolacaksa önceden uyarı.
        // Aynı diske yazan işlerden saklama süresi kısalınca sorunu çözen iş, yoksa en çok yer kaplayan iş söylenir.
        var said = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (job, f) in forecasts
                     .OrderByDescending(x => x.Forecast.MaxKeepDays != null).ThenByDescending(x => x.Forecast.StoredBytes))
        {
            if (f.DailyBytes <= 0 || !disks.TryGetValue(f.Root, out var d) || issues.Any(i => i.Level == Problems.Error && string.Equals(i.Root, f.Root, StringComparison.OrdinalIgnoreCase))) continue;
            // Yer açmak için eski yedek silinecekse yedek alınır: hata değil uyarı. Önceden her gün "yer yetmiyor" hatası çıkıyordu.
            var now = f.DaysLeft < 1 && !f.Covered;
            if (!now && (Plans.ScheduleOf(job).Type == "none" || !(f.DaysLeft < WarnDays) || said.Contains(f.Root))) continue;
            said.Add(f.Root);
            issues.RemoveAll(i => string.Equals(i.Root, f.Root, StringComparison.OrdinalIgnoreCase));
            issues.Add(new DiskIssue(f.Root, string.Join(", ", d.Uses), f.Free, f.Total, d.Need, now ? Problems.Error : Problems.Warning,
                now ? $"{f.Root} diskinde yer yetersiz ({job.Name}): boş {Size(f.Free)}, eski yedekler silindikten sonra da bir sonraki yedeğe yer yetmiyor.{(f.MaxKeepDays is { } k ? $" Bu işte en çok {k} günlük yedek saklayın." : "")} {Usage(f)} Kullanan: {string.Join(", ", d.Uses)}."
                    : $"{f.Root} diski dolacak ({job.Name}): boş {Size(f.Free)}; {Outlook(f)} {Usage(f)}"));
        }
        return issues;
    }

    public static bool Running(Job job)
    {
        using var gate = RunGate.TryEnter($"job-{job.Id}");
        return gate == null;
    }

    /// <summary>Sorunlu diskler için kayıt açar, düzelenlerin kaydını kapatır; yalnızca yeni açılanlar döner (e-posta bir kez gider).</summary>
    /// <remarks>
    /// Yedek süren diskler o an değerlendirilmez: boş alanı çalışan yedeğin kendi ara dosyaları azaltır, ölçüm yanıltır.
    /// Kayıt ne açılır ne kapanır; iş bitince sonraki denetimde karar verilir. busy verilmezse çalışan işler kilitlerinden bulunur.
    /// </remarks>
    public static (List<DiskIssue> All, List<DiskIssue> New) Raise(IEnumerable<Job> jobs, Func<string, (string Root, long Free, long Total)?>? measure = null, Func<Job, bool>? busy = null)
    {
        var list = jobs.ToList();
        busy ??= Running;
        var busyRoots = list.Where(busy).SelectMany(Locations).Select(l => (measure ?? Measure)(l.Path)?.Root).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var issues = Check(list, measure).Where(i => !busyRoots.Contains(i.Root)).ToList();
        var checkedRoots = list.SelectMany(Locations).Select(l => (measure ?? Measure)(l.Path)?.Root).Where(r => r != null && !busyRoots.Contains(r)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var root in checkedRoots.Where(r => !issues.Any(i => string.Equals(i.Root, r, StringComparison.OrdinalIgnoreCase))))
            Problems.ResolveItem(Kind, root!);
        var raised = new List<DiskIssue>();
        foreach (var i in issues)
        {
            // Seviye değiştiyse (uyarıdan hataya) eski kayıt kapanır, yenisi açılır ve yeniden bildirilir.
            Problems.ResolveItem(Kind, i.Root, keepLevel: i.Level);
            if (Problems.Open(Kind, 0, Name, i.Root, i.Level, i.Message)) raised.Add(i);
            else Problems.Refresh(Kind, i.Root, i.Message);   // açık kayıttaki rakamlar ilk günkü değil, son denetimdeki olsun
        }
        return (issues, raised);
    }
}
