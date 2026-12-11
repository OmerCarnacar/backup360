using System.Globalization;
using System.Runtime.InteropServices;

namespace Backup360.Core;

/// <summary>Bir diskin durumu: hangi işler hangi amaçla kullanıyor, boş alan ve sorunsa ne kadar gerektiği.</summary>
public sealed record DiskIssue(string Root, string Uses, long Free, long Total, long Need, string Level, string Message);

/// <summary>Yerel hedef diskin doluluk tahmini: günde yazılan ortalama ve bu hızla kaç gün sonra dolacağı.</summary>
public sealed record DiskForecast(string Root, long Free, long Total, long DailyBytes, double? DaysLeft);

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

    private static string Size(long bytes) => bytes >= 1L << 30
        ? (bytes / (double)(1L << 30)).ToString("0.0", CultureInfo.GetCultureInfo("tr-TR")) + " GB"
        : (bytes / (double)(1L << 20)).ToString("0", CultureInfo.GetCultureInfo("tr-TR")) + " MB";

    /// <summary>
    /// İşin yerel hedef disklerinin ne zaman dolacağı tahmini. Günlük yazılan miktar, yedek gönderilen son 7 günün
    /// ortalamasıdır. Tahmin eski yedeklerin silinmediğini varsayar; saklama kuralı çalışıyorsa disk daha geç dolar
    /// ya da hiç dolmaz. Yedek geçmişi yoksa DaysLeft null döner.
    /// </summary>
    public static List<DiskForecast> Forecast(Job job, Func<string, (string Root, long Free, long Total)?>? measure = null)
    {
        measure ??= Measure;
        var days = Db.RunsOf("job", job.Id, 90).Where(r => r.Bytes > 0 && r.Started.Length >= 10)
            .GroupBy(r => r.Started[..10]).OrderByDescending(g => g.Key, StringComparer.Ordinal).Take(7)
            .Select(g => g.Sum(r => r.Bytes)).ToList();
        var daily = days.Count > 0 ? (long)days.Average() : 0;
        var result = new List<DiskForecast>();
        foreach (var target in job.Targets)
        {
            if (Cloud.LocalRoot(target) is not { } path || measure(path) is not { } m) continue;
            if (result.Any(f => string.Equals(f.Root, m.Root, StringComparison.OrdinalIgnoreCase))) continue;
            result.Add(new DiskForecast(m.Root, m.Free, m.Total, daily, daily > 0 ? m.Free / (double)daily : null));
        }
        return result;
    }

    public static string Describe(DiskForecast f)
    {
        var text = $"{f.Root} hedef diski: {Size(f.Free)} boş (toplam {Size(f.Total)})";
        if (f.DaysLeft is not { } left) return text + ".";
        text += $" · günde yaklaşık {Size(f.DailyBytes)} yazılıyor · ";
        return text + (left < 1 ? "bir sonraki yedeğe yer yetmiyor." : $"eski yedekler silinmezse yaklaşık {Math.Floor(left):0} gün sonra dolar.");
    }

    /// <summary>Disk başına değerlendirme. Aynı diski kullanan işlerin en büyük ihtiyacı esas alınır.</summary>
    public static List<DiskIssue> Check(IEnumerable<Job> jobs, Func<string, (string Root, long Free, long Total)?>? measure = null)
    {
        measure ??= Measure;
        var disks = new Dictionary<string, (long Free, long Total, long Need, SortedSet<string> Uses)>(StringComparer.OrdinalIgnoreCase);
        foreach (var job in jobs)
        {
            var need = Need(job);
            foreach (var (path, use) in Locations(job))
            {
                if (measure(path) is not { } m) continue;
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
                issues.Add(new DiskIssue(root, uses, d.Free, d.Total, d.Need, Problems.Warning,
                    $"{root} diski dolmak üzere: boş {Size(d.Free)} (%{percent:0}). Kullanan: {uses}."));
        }
        return issues;
    }

    /// <summary>Sorunlu diskler için kayıt açar, düzelenlerin kaydını kapatır; yalnızca yeni açılanlar döner (e-posta bir kez gider).</summary>
    public static (List<DiskIssue> All, List<DiskIssue> New) Raise(IEnumerable<Job> jobs, Func<string, (string Root, long Free, long Total)?>? measure = null)
    {
        var list = jobs.ToList();
        var issues = Check(list, measure);
        var checkedRoots = list.SelectMany(Locations).Select(l => (measure ?? Measure)(l.Path)?.Root).Where(r => r != null).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var root in checkedRoots.Where(r => !issues.Any(i => string.Equals(i.Root, r, StringComparison.OrdinalIgnoreCase))))
            Problems.ResolveItem(Kind, root!);
        var raised = new List<DiskIssue>();
        foreach (var i in issues)
        {
            // Seviye değiştiyse (uyarıdan hataya) eski kayıt kapanır, yenisi açılır ve yeniden bildirilir.
            Problems.ResolveItem(Kind, i.Root, keepLevel: i.Level);
            if (Problems.Open(Kind, 0, Name, i.Root, i.Level, i.Message)) raised.Add(i);
        }
        return (issues, raised);
    }
}
