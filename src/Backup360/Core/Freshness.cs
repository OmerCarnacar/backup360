using System.Globalization;

namespace Backup360.Core;

/// <summary>
/// Yedek gecikti alarmı (RPO). Hata veren iş zaten bildirilir; bu alarm hiç çalışmayan ya da sürekli
/// yarıda kalan işi yakalar: son başarılı yedek beklenen süreden eskiyse Sorunlar'a hata düşer ve e-posta gider.
/// Alarm bir kez açılır; iş yeniden başarılı (ya da uyarılı) bitince kendiliğinden kapanır.
/// </summary>
public static class Freshness
{
    public const string Item = "Yedek gecikti";

    /// <summary>
    /// Son başarılı yedeğin en çok ne kadar eski olabileceği; alarm kapalıysa null.
    /// AlertHours 0 ise zamanlamadan hesaplanır: iki çalışma arası + payı (en az 2 saat, aralığın dörtte biri).
    /// Elle girilen süre işin çalışma aralığından kısaysa da zamanlamadan hesaplanır: günde bir çalışan işte 2 saat,
    /// yedek her gece başarıyla alınsa bile her gece alarm demektir. Elle çalıştırılan işte otomatik alarm yoktur.
    /// </summary>
    public static TimeSpan? Limit(Job job)
    {
        if (job.AlertHours < 0) return null;
        if (job.AlertHours > 0 && (Every(job.Schedule) is not { } every || TimeSpan.FromHours(job.AlertHours) >= every)) return TimeSpan.FromHours(job.AlertHours);
        return Automatic(job.Schedule);
    }

    private static TimeSpan? Automatic(Schedule schedule) =>
        Every(schedule) is { } e ? e + TimeSpan.FromTicks(Math.Max(TimeSpan.FromHours(2).Ticks, e.Ticks / 4)) : null;

    /// <summary>Zamanlamadaki iki çalışma arasındaki en uzun süre; elle çalıştırılan işte null.</summary>
    private static TimeSpan? Every(Schedule schedule) => schedule.Type switch
    {
        "minutes" => TimeSpan.FromMinutes(Math.Max(1, schedule.Interval)),
        "hourly" => TimeSpan.FromHours(Math.Max(1, schedule.Interval)),
        "daily" => TimeSpan.FromDays(1),
        "weekly" => LongestWeeklyGap(schedule.Days),
        _ => null,
    };

    /// <summary>
    /// Elle girilen süre işin çalışma aralığından kısaysa açıklaması, değilse null. Böyle bir sürede
    /// alarm, iş sorunsuz çalışsa da her aralıkta açılır.
    /// </summary>
    public static string? TooShort(Job job)
    {
        if (job.AlertHours <= 0 || Every(job.Schedule) is not { } every || TimeSpan.FromHours(job.AlertHours) >= every) return null;
        return $"Gecikme uyarısı {job.AlertHours} saate ayarlı, ama bu iş {Hours(every)} saatte bir çalışıyor. Yedek sorunsuz alınsa bile \"{Item}\" uyarısı çıkar.\n\n" +
            $"Süre zamanlamaya göre ayarlansın mı? (bu iş için {Hours(Automatic(job.Schedule)!.Value)} saat)";
    }

    /// <summary>Haftalık zamanlamada ardışık iki çalışma günü arasındaki en uzun ara (Cuma → Pazartesi: 3 gün).</summary>
    private static TimeSpan LongestWeeklyGap(string days)
    {
        var list = days.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(d => Enum.TryParse<DayOfWeek>(d, true, out var day) ? (int?)day : null)
            .Where(d => d != null).Select(d => d!.Value).Distinct().Order().ToList();
        if (list.Count <= 1) return TimeSpan.FromDays(7);
        var gap = list.Zip(list.Skip(1), (a, b) => b - a).Append(list[0] + 7 - list[^1]).Max();
        return TimeSpan.FromDays(gap);
    }

    /// <summary>İşin son başarılı ya da uyarılı biten çalışmasının başlangıcı.</summary>
    public static DateTime? LastGood(long jobId) =>
        Db.Query("SELECT MAX(started) FROM runs WHERE kind='job' AND ref_id=$j AND status IN ('success','warning')",
            r => r.IsDBNull(0) ? null : (DateTime?)DateTime.Parse(r.GetString(0), CultureInfo.InvariantCulture), ("$j", jobId)).FirstOrDefault();

    /// <summary>Gecikmiş işler ve açıklaması. Çalışmakta olan iş sayılmaz: gecikmeyi zaten kapatmak üzeredir.</summary>
    public static List<(Job Job, string Message)> Overdue(DateTime now)
    {
        var result = new List<(Job, string)>();
        foreach (var job in Db.Jobs())
        {
            if (Limit(job) is not { } limit) continue;
            var last = LastGood(job.Id);
            DateTime? since = null;
            if (last == null && DateTime.TryParse(Db.GetSetting(TaskPlanner.SinceKey(TaskPlanner.JobTask(job.Id))), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var s))
                since = s;
            var from = last ?? since;
            if (from is not { } f || now - f <= limit) continue;
            using (var gate = RunGate.TryEnter($"job-{job.Id}"))
                if (gate == null) continue;
            var hours = Hours(now - f);
            var message = last != null
                ? $"Son başarılı yedek {f:dd.MM.yyyy HH:mm} ({hours} saat önce). En geç {Hours(limit)} saatte bir başarılı yedek bekleniyor."
                : $"Hiç başarılı yedek alınmadı; iş {f:dd.MM.yyyy HH:mm} tarihinden ({hours} saat) beri bekliyor. En geç {Hours(limit)} saatte bir başarılı yedek bekleniyor.";
            result.Add((job, message));
        }
        return result;
    }

    private static string Hours(TimeSpan t) => Math.Round(t.TotalHours, t.TotalHours < 10 ? 1 : 0).ToString(CultureInfo.GetCultureInfo("tr-TR"));

    /// <summary>Gecikmiş işler için alarm açar; yalnızca yeni açılan alarmlar döner (bildirim bir kez gider).</summary>
    public static List<(Job Job, string Message)> Raise(DateTime now)
    {
        var raised = new List<(Job, string)>();
        foreach (var (job, message) in Overdue(now))
            if (Problems.Open("job", job.Id, job.Name, Item, Problems.Error, message)) raised.Add((job, message));
        return raised;
    }
}
