using System.Globalization;
using System.IO;

namespace Backup360.Core;

/// <summary>Bir işin 3-2-1-1-0 kuralına göre durumu.</summary>
public sealed record ComplianceRow(
    Job Job, int Copies, int Media, bool Offsite, bool Immutable, bool Verified, bool Encrypted, DateTime? LastGood, IReadOnlyList<string> Advice)
{
    public bool ThreeCopies => Copies >= 3;
    public bool TwoMedia => Media >= 2;
    /// <summary>Karşılanan kural sayısı (0-5).</summary>
    public int Score => new[] { ThreeCopies, TwoMedia, Offsite, Immutable, Verified }.Count(x => x);
}

/// <summary>
/// 3-2-1-1-0 kuralı: verinin en az 3 kopyası, en az 2 farklı ortamda, en az 1'i başka bir yerde, en az 1'i
/// değiştirilemez ya da çevrimdışı ve geri yüklemede 0 hata (yedekler düzenli olarak doğrulanmış).
/// Kaynak verinin kendisi de bir kopya sayılır.
/// </summary>
public static class Compliance
{
    public const string OnDisk = "local", OnNetwork = "network", InCloud = "cloud";

    /// <summary>Doğrulamanın geçerli sayıldığı süre: bundan eski denetim "doğrulanmış" sayılmaz.</summary>
    public static readonly TimeSpan VerifiedWithin = TimeSpan.FromDays(35);

    /// <summary>Hedefin depolama türü; tanımı bulunamazsa null.</summary>
    public static string? Kind(string target)
    {
        if (Cloud.IsLocalPath(target)) return PathKind(target);
        if (TargetStore.Load(target) is not { } d) return null;
        return d.Type switch
        {
            "alias" or "local" => PathKind(d.Path),
            "smb" => OnNetwork,
            _ => InCloud,
        };
    }

    private static string PathKind(string path) => path.StartsWith(@"\\", StringComparison.Ordinal) ? OnNetwork : OnDisk;

    private static bool Locked(string target) =>
        !Cloud.IsLocalPath(target) && TargetStore.Load(target) is { Type: "s3", LockDays: > 0 };

    public static List<ComplianceRow> Evaluate(DateTime now)
    {
        var files = Db.BackupFiles();
        var rows = new List<ComplianceRow>();
        foreach (var job in Db.Jobs().Where(j => j.Mode != "sync"))
        {
            var kinds = job.Targets.Select(Kind).Where(k => k != null).Select(k => k!).ToList();
            var sourceKinds = job.Mode == "database" ? new[] { OnDisk } : job.Sources.Select(PathKind).Distinct().DefaultIfEmpty(OnDisk);
            var copies = 1 + kinds.Count;
            var media = kinds.Concat(sourceKinds).Distinct().Count();
            var offsite = kinds.Contains(InCloud);
            var immutable = job.Targets.Any(Locked);
            var lastGood = Freshness.LastGood(job.Id);

            var mine = files.Where(f => f.JobId == job.Id).ToList();
            var bad = mine.Any(f => f.Status is BackupAudit.Missing or BackupAudit.Changed);
            var recentOk = mine.Any(f => f.Status == BackupAudit.Ok && DateTime.TryParse(f.LastCheck, CultureInfo.InvariantCulture, DateTimeStyles.None, out var c) && now - c <= VerifiedWithin);
            var restoreTested = job.Mode == "database" && job.DbRestoreTest && lastGood is { } g && now - g <= VerifiedWithin;
            var verified = !bad && (recentOk || restoreTested);
            var encrypted = job.PasswordEnc != null;

            var advice = new List<string>();
            if (copies < 3) advice.Add($"3 kopya: verinin {copies} kopyası var. İşe {3 - copies} hedef daha ekleyin.");
            if (media < 2) advice.Add("2 ortam: tüm kopyalar aynı tür depolamada. Ağ paylaşımı ya da bulut hedefi ekleyin.");
            if (!offsite) advice.Add("1 dışarıda: başka bir yerde kopya yok. Bulut ya da uzak sunucu (S3, SFTP, Google Drive...) hedefi ekleyin.");
            if (!immutable) advice.Add("1 değiştirilemez: fidye yazılımının silemeyeceği kopya yok. Object Lock süresi verilmiş bir S3 hedefi ekleyin.");
            if (!verified)
                advice.Add(bad ? "0 hata: bozuk ya da eksik yedek var. Yedek Sağlığı'ndaki sorunları giderip işi yeniden çalıştırın."
                    : mine.Count == 0 && job.Mode is "mirror" ? "0 hata: sıkıştırmasız kopyalar denetlenmez. Sıkıştırılmış yedek kullanın."
                    : "0 hata: son 35 günde doğrulanmış yedek yok. Yedek Sağlığı'nda tam kontrolü çalıştırın ya da otomatik denetimi açın.");
            if (!encrypted && offsite) advice.Add("Şifreleme: başka yere giden yedek şifresiz. İşte arşiv parolası belirleyin ve parolayı ayrıca güvenli bir yerde saklayın.");
            rows.Add(new ComplianceRow(job, copies, media, offsite, immutable, verified, encrypted, lastGood, advice));
        }
        return rows;
    }
}
