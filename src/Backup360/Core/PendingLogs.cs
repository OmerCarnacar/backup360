namespace Backup360.Core;

/// <summary>
/// Alınmış ama hedefe gönderilememiş SQL log yedekleri. SQL Server bir log parçasını yalnızca bir kez verir; dosya
/// silinirse sonraki tam yedeğe kadar zincir kopar. Bu yüzden dosya burada bekler ve işin sonraki çalışmasında gönderilir.
/// </summary>
public static class PendingLogs
{
    public static string Folder(long jobId) => Path.Combine(WorkFolder.Chosen ?? AppPaths.DataDir, "_bekleyen", $"is-{jobId}");

    /// <summary>Bekleyen dosyalar, eskiden yeniye; Relative hedefteki yoludur (tarih klasörü/ad).</summary>
    public static List<(string File, string Relative)> List(Job job)
    {
        var root = Folder(job.Id);
        try
        {
            if (!Directory.Exists(root)) return new();
            return Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Where(f => !f.EndsWith(AtomicFile.Temporary, StringComparison.OrdinalIgnoreCase))   // yarım kalmış kopya gönderilmez
                .Select(f => (File: f, Relative: Path.GetRelativePath(root, f).Replace('\\', '/')))
                .OrderBy(x => File.GetLastWriteTimeUtc(x.File)).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(); }
    }

    /// <summary>Doğrulanmış ama gönderilemeyen arşivi saklar. Saklanabildiyse true.</summary>
    public static bool Keep(Job job, string? dateFolder, string file, Action<string> log)
    {
        try
        {
            var target = Path.Combine(Folder(job.Id), dateFolder ?? "", Path.GetFileName(file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            AtomicFile.Copy(file, target);
            log($"  not: gönderilemeyen log yedeği saklandı, sonraki çalışmada gönderilecek: {target}");
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log($"  uyarı: gönderilemeyen log yedeği saklanamadı, log zincirinde boşluk oluştu; tam yedek alın: {Path.GetFileName(file)}: {e.Message}");
            return false;
        }
    }

    /// <summary>
    /// Alınmış ama arşivlenip gönderilememiş ham log yedekleri (Ad_LOG_yyyyMMdd-HHmmss.trn). Gönderilmeye hazır
    /// arşivlerden ayrı tutulur: ham dosya parolasız ve sıkıştırılmamıştır, olduğu gibi gönderilmez; sonraki çalışmada
    /// kendi zaman damgasıyla arşivlenir, doğrulanır ve gönderilir.
    /// </summary>
    public static string RawFolder(long jobId) => Path.Combine(WorkFolder.Chosen ?? AppPaths.DataDir, "_bekleyen", $"is-{jobId}-ham");

    /// <summary>Bekleyen ham log yedekleri, alınış sırasıyla (adlarındaki damga).</summary>
    public static List<string> Raw(Job job)
    {
        try
        {
            var root = RawFolder(job.Id);
            return Directory.Exists(root) ? Directory.EnumerateFiles(root, "*.trn").OrderBy(f => Stamp(f), StringComparer.Ordinal).ToList() : new();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(); }
    }

    private static string Stamp(string file) => System.Text.RegularExpressions.Regex.Match(Path.GetFileName(file), @"_(\d{8}-\d{6})\.trn$", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Groups[1].Value;

    /// <summary>
    /// Ham log yedeğini silinmekten korur: bekleme klasörüne taşınır, sonraki çalışmada arşivlenip gönderilir.
    /// Önceden doğrulama, sıkıştırma ya da gönderim hatasında, iş durdurulunca ya da yarım kalınca dosya siliniyor,
    /// SQL Server o log parçasını bir daha vermediği için zincir kopuyordu. Taşınamazsa dosya yerinde bırakılır.
    /// </summary>
    public static void Rescue(Job job, string file, Action<string> log)
    {
        try
        {
            if (!File.Exists(file)) return;
            var root = RawFolder(job.Id);
            if (string.Equals(Path.GetFullPath(Path.GetDirectoryName(file)!).TrimEnd('\\'), Path.GetFullPath(root).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                log($"  not: log yedeği yine gönderilemedi, bekliyor; sonraki çalışmada yeniden denenecek: {Path.GetFileName(file)}");
                return;
            }
            Directory.CreateDirectory(root);
            AtomicFile.Move(file, Path.Combine(root, Path.GetFileName(file)));
            log($"  not: alınmış log yedeği korundu, sonraki çalışmada arşivlenip gönderilecek: {Path.GetFileName(file)}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log($"  uyarı: log yedeği bekleme klasörüne taşınamadı, yerinde bırakıldı: {file}: {e.Message}");
        }
    }
}
