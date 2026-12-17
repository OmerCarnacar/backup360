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
                .Select(f => (File: f, Relative: Path.GetRelativePath(root, f).Replace('\\', '/')))
                .OrderBy(x => File.GetLastWriteTimeUtc(x.File)).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(); }
    }

    public static void Keep(Job job, string? dateFolder, string file, Action<string> log)
    {
        try
        {
            var target = Path.Combine(Folder(job.Id), dateFolder ?? "", Path.GetFileName(file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
            log($"  not: gönderilemeyen log yedeği saklandı, sonraki çalışmada gönderilecek: {target}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log($"  uyarı: gönderilemeyen log yedeği saklanamadı, log zincirinde boşluk oluştu; tam yedek alın: {Path.GetFileName(file)}: {e.Message}");
        }
    }
}
