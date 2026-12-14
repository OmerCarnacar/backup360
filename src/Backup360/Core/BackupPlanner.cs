using System.Text.Json;

namespace Backup360.Core;

/// <summary>Bir veritabanı için önerilen yedekleme düzeni ve nedeni.</summary>
public sealed record DbAdvice(string Database, string Strategy, string Reason, bool Diff, bool Log);

/// <summary>
/// Tam + fark + log yedekleme planı. Full: mevcut işin düzenlenmiş hali (aynı Id). Diff ve Log: yeni işler (Id 0).
/// Hiçbiri kaydedilmez; kullanıcı her birini düzenleme penceresinde görüp kendisi kaydeder.
/// </summary>
public sealed record BackupPlan(List<DbAdvice> Advice, Job Full, Job? Diff, Job? Log, List<string> Notes);

/// <summary>
/// Sunucudaki veritabanlarını (kurtarma modu, boyut, Always On üyeliği) inceleyip yedekleme planı önerir:
/// haftalık tam, diğer günler fark, tam kurtarma modundakiler için sık log yedeği.
/// </summary>
public static class BackupPlanner
{
    public const string FullDay = "Sunday";
    public const string DiffDays = "Monday,Tuesday,Wednesday,Thursday,Friday,Saturday";
    public const int FullKeep = 2, DiffKeepDays = 7, LogKeepDays = 7;

    public static BackupPlan Build(Job parent, IReadOnlyList<DbReport> reports)
    {
        var advice = new List<DbAdvice>();
        foreach (var r in reports.OrderByDescending(r => r.Size.DataBytes))
        {
            var name = r.Size.Name;
            var recovery = r.Facts?.Recovery ?? "";
            var canDiff = !string.Equals(name, "master", StringComparison.OrdinalIgnoreCase);
            var canLog = recovery is "FULL" or "BULK_LOGGED";
            var strategy = "Haftalık tam" + (canDiff ? " + günlük fark" : "") + (canLog ? $" + {DbHealth.LogBackupMinutes} dakikada bir log" : "");
            var reason = !canDiff ? "master veritabanının fark yedeği alınamaz; küçük olduğu için haftalık tam yeterlidir."
                : canLog ? $"Tam kurtarma modunda: log yedeği alınmazsa log dosyası büyür. Bu düzenle en çok {DbHealth.LogBackupMinutes} dakikalık veri kaybedilir ve istenen ana dönülebilir."
                : recovery == "SIMPLE" ? "SIMPLE modda log yedeği alınamaz: en çok 1 günlük veri kaybedilebilir. Daha azı gerekiyorsa kurtarma modunu FULL yapın."
                : "Kurtarma modu okunamadı; log yedeği önerilmedi.";
            if (r.Facts?.InAg == true) reason += " Always On üyesi.";
            advice.Add(new(name, strategy, reason, canDiff, canLog));
        }

        var time = parent.Schedule.Type is "daily" or "weekly" ? parent.Schedule.Time : "01:00";
        var inAg = reports.Any(r => r.Facts?.InAg == true);
        Job Clone() => JsonSerializer.Deserialize<Job>(JsonSerializer.Serialize(parent))!;

        // Fark yedeği son COPY_ONLY olmayan tam yedeğe dayanır; tam yedek COPY_ONLY kalırsa farklar büyür ya da alınamaz.
        var full = Clone();
        full.DbType = "full";
        full.DbCopyOnly = false;
        full.Schedule = new Schedule { Type = "weekly", Days = FullDay, Time = time };
        full.Keep = FullKeep;
        full.KeepDays = 0;
        full.OnePerDay = false;
        full.AlertHours = 0;

        // Üç iş aynı hedef klasöre yazar: geri yükleme zinciri (tam + fark + log) aynı klasörde aranır.
        var folder = parent.FolderName.Trim().Length > 0 ? parent.FolderName.Trim() : parent.Name;
        full.FolderName = folder;

        var diff = Clone();
        diff.Id = 0;
        diff.FolderName = folder;
        diff.Name = parent.Name + " Fark";
        diff.DbType = "diff";
        diff.DbCopyOnly = false;
        diff.DbRestoreTest = false;
        diff.Schedule = new Schedule { Type = "weekly", Days = DiffDays, Time = time };
        diff.Keep = 0;
        diff.KeepDays = DiffKeepDays;
        diff.OnePerDay = false;
        diff.AlertHours = 0;

        Job? log = null;
        var logNames = advice.Where(a => a.Log).Select(a => a.Database).ToList();
        if (logNames.Count > 0)
        {
            log = Clone();
            log.Id = 0;
            log.FolderName = folder;
            log.Name = parent.Name + " Log";
            log.DbType = "log";
            log.DbAll = false;
            log.DbNames = logNames;
            log.DbCopyOnly = false;   // COPY_ONLY log yedeği logu boşaltmaz
            log.DbRestoreTest = false;
            log.Schedule = new Schedule { Type = "minutes", Interval = DbHealth.LogBackupMinutes };
            log.Keep = 0;
            log.KeepDays = LogKeepDays;
            log.OnePerDay = false;
            log.AlertHours = 0;
        }

        var notes = new List<string>
        {
            $"Tam yedek haftada bir (Pazar {time}), fark yedeği diğer günler {time} alınır. Fark yedeği yalnızca son tam yedekten beri değişen kısmı içerir; gecelik süre ve disk kullanımı belirgin biçimde düşer.",
            "Tam yedekte COPY_ONLY kapatılır: fark yedeği COPY_ONLY olmayan son tam yedeğe dayanır.",
            $"Saklama: son {FullKeep} tam yedek, {DiffKeepDays} günlük fark" + (log != null ? $", {LogKeepDays} günlük log" : "") + $". Her işin saklama kuralı yalnızca kendi türündeki yedeklere uygulanır. Üç iş de aynı hedef klasöre (\"{folder}\") yazar; geri yüklemede tam + fark + log zinciri kendiliğinden birleştirilir.",
        };
        if (inAg)
        {
            // İkincilde tam yedek yalnızca COPY_ONLY olabilir, fark yedeği hiç alınamaz.
            full.DbAgPolicy = "current";
            diff.DbAgPolicy = "current";
            notes.Add("Always On: tam ve fark yedeği birincil replikada alınmalıdır (ikincilde tam yedek yalnızca COPY_ONLY olur, fark yedeği alınamaz). Bu iki iş \"bağlanılan replikada al\" olarak ayarlanır; sunucu adresi olarak dinleyici (listener) kullanın. Log yedeği her replikada alınabilir.");
        }
        if (log != null)
            notes.Add("Log yedeği 15 dakikada bir küçük dosyalar üretir. İlk log yedeği büyük olabilir; log boşaldıktan sonra şişmiş log dosyaları veritabanı ayrıntısındaki komutla bir kez küçültülebilir.");
        else
            notes.Add("Tam kurtarma modunda veritabanı yok; log yedeği işi gerekmiyor.");
        notes.Add("Sıra önemlidir: önce tam yedek işini kaydedip bir kez çalıştırın. İlk tam yedek alınmadan fark ve log yedekleri alınamaz.");
        return new(advice, full, diff, log, notes);
    }
}
