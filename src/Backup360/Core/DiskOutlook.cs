using System.Globalization;

namespace Backup360.Core;

/// <summary>Bir işin diske günlük etkisi: yazdığı gün ve miktar, saklama kuralı, diskte duran yedekleri (gün, bayt).</summary>
public sealed record DiskStream(string Job, long PerDay, Func<DayOfWeek, bool> Writes, int KeepDays, int KeepBatches, IReadOnlyList<(DateTime Day, long Bytes)> Stored,
    bool DeletesOldest = false)
{
    public bool Limited => KeepDays > 0 || KeepBatches > 0;
}

/// <summary>
/// Diskin gün gün geleceği: her gün yeni yedekler yazılır, saklama kuralı süresi geçenleri siler. Sıra gerçek
/// çalışmadaki gibidir; yeni yedek yazılırken en eskisi henüz silinmemiştir, en dolu an odur. Yer yetmezse süresi o gün
/// dolan yedek yenisinden önce silinir (iş yazarken yer açar), bu durumda disk dolmuş sayılmaz. Bugünkü yedek
/// boyutlarıyla hesaplanır; veritabanları büyüdükçe sonuç da değişir.
/// </summary>
public static class DiskOutlook
{
    public const int Horizon = 730;
    private const int HistoryRuns = 1000;

    /// <summary>İşin bir hedefteki akışı. Aynalama ve eşitleme eskiyi yenisiyle değiştirir, yedek biriktirmez: null.</summary>
    public static DiskStream? StreamOf(Job job, string target, long used)
    {
        if (job.Mode is "mirror" or "sync") return null;
        var history = Db.RunsOf("job", job.Id, HistoryRuns);
        var days = history.Where(r => r.Bytes > 0 && r.Started.Length >= 10)
            .GroupBy(r => r.Started[..10]).OrderByDescending(g => g.Key, StringComparer.Ordinal).ToList();
        if (days.Count == 0) return null;
        var recent = days.Take(7).ToList();
        // Günde bir çalışan işte elle ya da hatadan sonra yinelenen çalışma her gün tekrarlanmaz: o günün en büyüğü sayılır.
        // Önceden toplanıyordu, bir kez elle çalıştırmak gecelik tahmini bir hafta boyunca şişiriyordu.
        var schedule = Plans.ScheduleOf(job);
        var once = schedule.Type is "daily" or "weekly";
        var perDay = (long)recent.Average(g => once ? g.Max(r => r.Bytes) : g.Sum(r => r.Bytes));
        var runs = schedule.Type switch
        {
            "minutes" => 1440.0 / Math.Max(1, schedule.Interval),
            "hourly" => 24.0 / Math.Max(1, schedule.Interval),
            "daily" or "weekly" => 1,
            _ => recent.Average(g => g.Count()),
        };
        if (schedule.Type is "minutes" or "hourly")
        {
            // Sık çalışan iş (log yedeği): ilk çalışma birikmiş logu taşır ve bir daha yazılmaz; o günün toplamı da
            // yarım kalmış olabilir. Çalışma başına ortalama, günlük çalışma sayısıyla çarpılır.
            var since = DateTime.Today.AddDays(-7).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var usual = (history.Count < HistoryRuns ? history.SkipLast(1) : history)
                .Where(r => r.Status is "success" or "warning" && string.CompareOrdinal(r.Started, since) >= 0).ToList();
            if (usual.Count > 0) perDay = (long)(usual.Average(r => (double)r.Bytes) * runs);
        }
        else
        {
            // Boyut değiştiyse (büyüyen veritabanı, farklı sıkıştırma) yedi günlük ortalama geride kalır; son başarılı
            // çalışma daha büyükse o esas alınır. Yanılacaksa temkinli yana yanılır.
            perDay = Math.Max(perDay, history.FirstOrDefault(r => r.Status is "success")?.Bytes ?? 0);
        }
        if (job.OnePerDay) (perDay, runs) = ((long)recent.Average(g => g.Max(r => r.Bytes)), 1);
        // Fark yedeği durdukça dayandığı tam yedek silinmez: saklama o kadar uzar.
        var extra = job.Differential ? Math.Max(1, job.FullEveryDays) : 0;
        var keepDays = job.KeepDays > 0 ? job.KeepDays + extra : 0;
        var batches = job.Keep > 0 ? Math.Max(1, (int)Math.Ceiling(job.Keep / Math.Max(1, runs))) + extra : 0;

        DateTime Day(string text) => DateTime.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var stored = Db.Query("SELECT substr(created,1,10), SUM(size) FROM backup_files WHERE job_id=$j AND target=$t AND status<>'missing' GROUP BY 1 ORDER BY 1",
            r => (Day(r.GetString(0)), r.GetInt64(1)), ("$j", job.Id), ("$t", target));
        if (stored.Count == 0)
        {
            // Yedek kaydı tutulmayan işlerde (klasör olarak gönderim) çalışma geçmişi esas alınır.
            var kept = days.AsEnumerable();
            if (keepDays > 0) kept = kept.Where(g => Day(g.Key) > DateTime.Today.AddDays(-keepDays));
            if (batches > 0) kept = kept.Take(batches);
            stored = kept.Select(g => (Day(g.Key), g.Sum(r => r.Bytes))).Reverse().ToList();
        }
        // Diskte kullanılandan çoğu duruyor olamaz (yedekler elle silinmiş olabilir).
        while (stored.Count > 0 && stored.Sum(x => x.Item2) > used) stored.RemoveAt(0);

        var weekly = schedule.Type == "weekly"
            ? schedule.Days.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(d => Enum.TryParse<DayOfWeek>(d, true, out var x) ? (DayOfWeek?)x : null).OfType<DayOfWeek>().ToHashSet()
            : null;
        return new DiskStream(job.Name, perDay, d => weekly == null || weekly.Contains(d), keepDays, batches, stored, job.DeleteOldestWhenFull);
    }

    /// <summary>Kaç gün sonra dolacağı (dolmuyorsa null) ve o zamana kadarki en az boş alan.</summary>
    /// <param name="force">"Yer kalmazsa en eskileri sil" açık olan işlerde süresi dolmamış eski yedekler de silinir sayılır.</param>
    public static (int? FullAfter, long LowestFree) Simulate(IReadOnlyList<DiskStream> streams, long free, DateTime today, bool force = false)
    {
        var queues = streams.Select(s => new Queue<(DateTime Day, long Bytes)>(s.Stored)).ToList();
        long now = free, lowest = free;
        for (var t = 1; t <= Horizon; t++)
        {
            var day = today.Date.AddDays(t);
            var active = new List<int>();
            for (var i = 0; i < streams.Count; i++)
            {
                if (!streams[i].Writes(day.DayOfWeek)) continue;
                active.Add(i);
                // İş başında yalnızca süresi tam dolmuş yedekler silinir; tam sınırdaki yenisi yazıldıktan sonra gider.
                while (streams[i].KeepDays > 0 && queues[i].Count > 1 && (day - queues[i].Peek().Day).TotalDays > streams[i].KeepDays) now += queues[i].Dequeue().Bytes;
            }
            foreach (var i in active) { queues[i].Enqueue((day, streams[i].PerDay)); now -= streams[i].PerDay; }
            // Yer yetmezse iş yazarken en eski yedekleri siler (Cloud.MakeRoomAsync). Süresi o gün dolan yedek birkaç
            // dakika erken gider, saklama kuralı bozulmaz; disk dolmuş sayılmaz. Önceden bu silme hesaba katılmıyordu:
            // 81 GB boş ve 92 GB'lık en eski gece silinecekken 92 GB'lık yeni yedek "sığmıyor" deniyordu.
            for (var k = 0; now < 0 && k < active.Count; k++)
            {
                var i = active[k];
                while (now < 0 && streams[i].KeepDays > 0 && queues[i].Count > 1 && (day - queues[i].Peek().Day).TotalDays >= streams[i].KeepDays) now += queues[i].Dequeue().Bytes;
            }
            // Her öğenin bir önceki yedeği, yenisi yerine ulaşana kadar kalır: en az iki gün durur.
            for (var i = 0; force && now < 0 && i < streams.Count; i++)
                while (now < 0 && streams[i].DeletesOldest && queues[i].Count > 2) now += queues[i].Dequeue().Bytes;
            lowest = Math.Min(lowest, now);
            if (now < 0) return (t - 1, lowest);
            foreach (var i in active)
            {
                var s = streams[i];
                while (queues[i].Count > 1 && ((s.KeepDays > 0 && (day - queues[i].Peek().Day).TotalDays >= s.KeepDays) || (s.KeepBatches > 0 && queues[i].Count > s.KeepBatches)))
                    now += queues[i].Dequeue().Bytes;
            }
        }
        return (streams.Any(s => !s.Limited && s.PerDay > 0) ? Horizon : null, lowest);
    }
}
