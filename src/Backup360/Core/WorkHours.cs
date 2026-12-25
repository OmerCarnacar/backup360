using System.Globalization;
using System.Text.Json;

namespace Backup360.Core;

public sealed class WorkHoursSettings
{
    public bool Enabled { get; set; }
    public string Start { get; set; } = "08:00";
    public string End { get; set; } = "19:00";
    /// <summary>Cumartesi ve pazar günleri de korunsun mu?</summary>
    public bool Weekend { get; set; }
}

/// <summary>
/// Mesai koruması: belirlenen saatlerde hiçbir yedek kendiliğinden başlamaz. Saati gelen, kaçırılan ya da yarıda
/// kalan iş atlanmaz; "ertelendi" olarak işaretlenir, ekranda gösterilir ve mesai bitince koruma görevi başlatır.
/// SQL log yedekleri ertelenmez: ertelenirse gün içi veri kaybı penceresi ve işlem günlüğü büyür.
/// </summary>
public static class WorkHours
{
    private const string Setting = "work_hours";

    /// <summary>Sorunlar sayfasındaki kaydın öğe adı.</summary>
    public const string Item = "Mesai koruması";

    public static WorkHoursSettings Load()
    {
        try { return Db.GetSetting(Setting) is { } json ? JsonSerializer.Deserialize<WorkHoursSettings>(json) ?? new() : new(); }
        catch (JsonException) { return new(); }
    }

    public static void Save(WorkHoursSettings s)
    {
        if (s.Enabled)
        {
            if (Parse(s.Start) is not { } start || Parse(s.End) is not { } end) throw new ArgumentException("Mesai saatlerini 08:00 biçiminde yazın.");
            if (start == end) throw new ArgumentException("Mesai başlangıcı ve bitişi aynı olamaz.");
        }
        Db.SetSetting(Setting, JsonSerializer.Serialize(s));
    }

    private static TimeSpan? Parse(string text) =>
        TimeSpan.TryParseExact(text.Trim(), new[] { @"h\:mm", @"hh\:mm" }, CultureInfo.InvariantCulture, out var t) ? t : null;

    /// <summary>Verilen an mesai içindeyse mesainin biteceği an, değilse null. Gece yarısını aşan aralık da olabilir.</summary>
    public static DateTime? EndOf(WorkHoursSettings s, DateTime now)
    {
        if (!s.Enabled || Parse(s.Start) is not { } start || Parse(s.End) is not { } end || start == end) return null;
        foreach (var day in new[] { now.Date, now.Date.AddDays(-1) })
        {
            if (!s.Weekend && day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            var (from, to) = (day + start, day + end);
            if (to <= from) to = to.AddDays(1);
            if (now >= from && now < to) return to;
        }
        return null;
    }

    /// <summary>İş mesai korumasına girer mi? Yalnızca SQL Server log yedeği dışarıda kalır.</summary>
    public static bool Covers(Job job) => job is not { Mode: "database", DbEngine: "mssql", DbType: "log" };

    /// <summary>İş şu an kendiliğinden başlatılamıyorsa başlayabileceği an.</summary>
    public static DateTime? Blocks(Job job, DateTime now) => Covers(job) ? EndOf(Load(), now) : null;

    public static string Key(long jobId) => $"deferred:{jobId}";

    /// <summary>İş şu an ertelenemezse false. Ertelenirse işaretler; günlüğe ve Sorunlar'a yalnızca ilk erteleme yazılır.</summary>
    public static bool TryDefer(Job job, DateTime now)
    {
        if (Blocks(job, now) is not { } until) return false;
        if (!IsDeferred(job.Id))
        {
            Db.SetSetting(Key(job.Id), now.ToString("o", CultureInfo.InvariantCulture));
            var message = Describe(until, now);
            Problems.Open("job", job.Id, job.Name, Item, Problems.Warning, message);
            using var log = new RunLog("Zamanlama", null);
            log.Write($"Yedek ertelendi: {job.Name}: {message}");
        }
        return true;
    }

    private static string Describe(DateTime until, DateTime now) =>
        $"Mesai saatinde kendiliğinden başlatılmadı; {(until.Date == now.Date ? "" : until.ToString("dd.MM.yyyy ", CultureInfo.InvariantCulture))}{until:HH\\:mm} sonrasına ertelendi.";

    public static bool IsDeferred(long jobId) => Db.GetSetting(Key(jobId)) is { Length: > 0 };

    /// <summary>Ekranda gösterilecek başlama anı: iş ertelendiyse mesainin bitişi (mesai bittiyse şu an), ertelenmediyse null.</summary>
    public static DateTime? DeferredUntil(Job job, DateTime now) => IsDeferred(job.Id) ? Blocks(job, now) ?? now : null;

    /// <summary>İş başladığında erteleme kapanır.</summary>
    public static void Clear(long jobId)
    {
        if (!IsDeferred(jobId)) return;
        Db.Atomic(() =>
        {
            Db.DeleteSetting(Key(jobId));
            Problems.ResolveItem("job", jobId, Item);
        });
    }

    /// <summary>Mesai bittiği için artık başlatılabilecek ertelenmiş işler.</summary>
    public static List<Job> Ready(DateTime now) =>
        Db.Jobs().Where(j => IsDeferred(j.Id) && Blocks(j, now) == null && Plans.ScheduleOf(j).Type != "none").ToList();

    /// <summary>Elle başlatma engellenmez, ama mesai içindeyse sorulacak soru.</summary>
    public static string? ManualWarning(IEnumerable<Job> jobs, DateTime now)
    {
        var s = Load();
        if (EndOf(s, now) is not { } until || !jobs.Any(Covers)) return null;
        return $"Mesai saatindesiniz ({s.Start} - {s.End}). Yedek şimdi başlarsa sunucu yavaşlayabilir; {until:HH\\:mm} sonrasını bekleyebilirsiniz.\n\nYine de şimdi başlatılsın mı?";
    }
}
