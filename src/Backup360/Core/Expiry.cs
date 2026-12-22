namespace Backup360.Core;

/// <summary>
/// Süresi geçen yedekleri işin bir sonraki çalışmasını beklemeden siler: ayrı bir zamanlanmış görev 5 dakikada bir
/// çalıştırır. Önceden eski yedekler yalnızca iş çalışırken (başta ve her gönderimden sonra) siliniyordu; iş
/// çalışmazsa ya da yarıda kalırsa disk dolu kalıyordu.
/// Kural, iş çalışırken uygulananın aynısıdır (<see cref="Cloud.ApplyRetentionAsync"/>): her öğenin en yeni yedeği ve
/// kalan fark yedeğinin dayandığı tam yedek silinmez. Yalnızca bu bilgisayardan erişilen hedeflere (yerel disk, ağ
/// klasörü) ve arşiv üreten işlere uygulanır; bulut hedefleri iş çalışırken temizlenir. Çalışmakta olan işe dokunulmaz.
/// İşin çalışma kilidi alınmaz: alınsaydı tam o anda başlayan zamanlanmış yedek "zaten çalışıyor" deyip atlanırdı.
/// </summary>
public static class Expiry
{
    public const string Task = "Backup360-Saklama";
    public const int Minutes = 5;

    /// <summary>Saklama kuralı olan ve adı kalıba uyan arşivler üreten iş. Aynalama ve klasör olarak gönderimde ad kalıbı yoktur.</summary>
    public static bool Applies(Job j) =>
        (j.Keep > 0 || j.KeepDays > 0 || j.OnePerDay) && (j.Mode is "archive" or "database" || (j.Mode == "dated" && j.DatedOutput == "archive"));

    /// <summary>Silinen yedek sayısı. Bir hedefin hatası diğerlerini durdurmaz; satırlar log'a gider.</summary>
    public static async Task<int> RunAsync(IEnumerable<Job> jobs, ISet<long> running, Action<string> log, CancellationToken ct)
    {
        var deleted = 0;
        foreach (var job in jobs.Where(Applies))
        {
            if (running.Contains(job.Id)) continue;
            var folder = Cloud.JobFolder(job);
            foreach (var target in job.Targets.Where(t => Cloud.LocalRoot(t) != null))
                foreach (var extension in job.Formats.Select(f => Formats.Get(f).Extension).Distinct())
                {
                    try
                    {
                        var n = await Cloud.ApplyRetentionAsync(target, folder, extension, job.Keep, job.KeepDays, log, ct, job.OnePerDay, BackupRunner.RetentionSuffix(job));
                        if (n > 0) log($"{job.Name}: süresi geçen {n} yedek silindi ({target}).");
                        deleted += n;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or Microsoft.Data.Sqlite.SqliteException or System.Net.Http.HttpRequestException or TimeoutException)
                    {
                        log($"  not: {job.Name}: {target} hedefinde eski yedekler silinemedi: {e.Message}");
                    }
                }
        }
        return deleted;
    }

    /// <summary>Şu an çalışan işler; kilit alınmadan, çalışan süreçlerin durum dosyalarından okunur.</summary>
    public static HashSet<long> Running() =>
        LiveFiles.ReadAll().Where(s => s.Kind == "job").Select(s => s.RefId).ToHashSet();
}
