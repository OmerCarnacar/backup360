using System.Globalization;
using System.Text.RegularExpressions;

namespace Backup360.Core;

/// <summary>
/// Salt okunur dosyaları da silebilen silme. Directory.Delete ve File.Delete salt okunur dosyada (örneğin
/// .git/objects altındakiler) durur; bu yüzden geçici klasörler yarım kalır ve yerel hedefte eski yedek silinemezdi.
/// </summary>
public static class Paths
{
    private static readonly EnumerationOptions Everything = new() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };

    public static void DeleteFile(string file)
    {
        try { File.Delete(file); }
        catch (UnauthorizedAccessException) when (File.Exists(file) && File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly))
        {
            File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
            File.Delete(file);
        }
    }

    public static void DeleteTree(string dir)
    {
        if (!Directory.Exists(dir)) return;
        try { Directory.Delete(dir, true); return; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        // Bağlantı (junction/symlink) içine girilmez: bağlantının kendisi silinir, gösterdiği yere dokunulmaz.
        var info = new DirectoryInfo(dir);
        foreach (var entry in info.EnumerateFileSystemInfos("*", Everything).Append(info))
            if (entry.Attributes.HasFlag(FileAttributes.ReadOnly)) entry.Attributes &= ~FileAttributes.ReadOnly;
        Directory.Delete(dir, true);
    }

    /// <summary>Geçici klasör temizliği: silinemezse çalışmayı bozmaz.</summary>
    public static void TryDeleteTree(string dir)
    {
        try { DeleteTree(dir); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Var olan salt okunur dosyanın üzerine yazar.</summary>
    public static void CopyOver(string source, string target)
    {
        if (File.Exists(target) && File.GetAttributes(target).HasFlag(FileAttributes.ReadOnly))
            File.SetAttributes(target, File.GetAttributes(target) & ~FileAttributes.ReadOnly);
        File.Copy(source, target, true);
    }
}

/// <summary>Work: geçici dosyalar. Store: işin sıkıştırılmış yedeklerinin yerel kopyaları (kapalıysa null).</summary>
public sealed record WorkSpace(string Work, string? Store);

/// <summary>Sıkıştırmanın yapıldığı klasör ve orada saklanan yerel yedekler.</summary>
public static class WorkFolder
{
    private const string RunFormat = "dd-MM-yyyy_HH_mm";
    private static readonly Regex Stamped = new(@"^(?<item>.+)_(?<stamp>\d{8}-\d{6})\.(?<ext>[A-Za-z0-9.]+)$", RegexOptions.Compiled);

    public static string? Chosen => string.IsNullOrWhiteSpace(Db.GetSetting("work_dir")) ? null : Db.GetSetting("work_dir")!.Trim();
    public static int KeepDays => int.TryParse(Db.GetSetting("work_keep_days"), out var d) && d >= 0 ? d : 1;

    /// <summary>Seçilen geçici klasörün altındaki çalışma klasörü; kaynak taramalarında atlanır.</summary>
    public static string? WorkRoot
    {
        get
        {
            try { return Chosen is { } chosen ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(chosen, "_calisma"))) : null; }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException) { return null; }
        }
    }

    public static string RunFolder() => DateTime.Now.ToString(RunFormat, CultureInfo.InvariantCulture);

    public static DateTime? ParseRunFolder(string name) =>
        DateTime.TryParseExact(name, RunFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    private static string NewDirectory(string root)
    {
        SweepStale(root, TimeSpan.FromHours(6));
        return Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName;
    }

    /// <summary>Yarıda kesilen çalışmaların bıraktığı klasörleri siler. İçinde yakın zamanda yazılmış dosya olan klasöre dokunmaz.</summary>
    public static int SweepStale(string workRoot, TimeSpan age)
    {
        var removed = 0;
        DirectoryInfo[] dirs;
        try { dirs = Directory.Exists(workRoot) ? new DirectoryInfo(workRoot).GetDirectories() : Array.Empty<DirectoryInfo>(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
        // Her klasör ayrı denenir: silinemeyen biri ötekilerin temizlenmesini engellemez.
        foreach (var dir in dirs)
        {
            try
            {
                var newest = dir.EnumerateFileSystemInfos("*", SearchOption.AllDirectories).Select(e => e.LastWriteTimeUtc).Append(dir.LastWriteTimeUtc).Max();
                if (DateTime.UtcNow - newest < age) continue;
                Paths.DeleteTree(dir.FullName);
                removed++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return removed;
    }
    private static string SystemWork() => NewDirectory(Path.Combine(Path.GetTempPath(), "Backup360"));

    public static bool IsInside(string folder, string parent)
    {
        static string Norm(string p) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)) + Path.DirectorySeparatorChar;
        return Norm(folder).StartsWith(Norm(parent), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Geri yükleme ve denetim için geçici klasör; yedek saklamaz.</summary>
    public static string CreateWork()
    {
        if (Chosen is { } chosen)
            try { return NewDirectory(Path.Combine(chosen, "_calisma")); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        return SystemWork();
    }

    /// <summary>Seçilen klasör kullanılamıyorsa yedek yine alınır, sistem geçici klasörüne düşülür ve günlüğe yazılır.</summary>
    public static WorkSpace Create(Job job, Action<string> warn)
    {
        if (Chosen is not { } chosen) return new WorkSpace(SystemWork(), null);
        // Birebir gönderim ve eşitleme sıkıştırma yapmaz; geçici klasöre ihtiyaçları ve bu yüzden uyarıları yoktur.
        if (job.Mode is "mirror" or "sync") return new WorkSpace(SystemWork(), null);
        if (job.Sources.Any(s => IsInside(chosen, s)))
        {
            warn($"  uyarı: geçici klasör yedeklenen klasörün içinde olduğu için kullanılmadı: {chosen}");
            return new WorkSpace(SystemWork(), null);
        }
        try
        {
            var work = NewDirectory(Path.Combine(chosen, "_calisma"));
            // Yerel klasöre yedekleyen iş kopyasını zaten kendi kuralıyla saklar; ikinci bir yerel kopya tutulmaz.
            var keepsOwnCopy = job.Targets.Any(Cloud.IsLocalPath);
            return new WorkSpace(work, KeepDays > 0 && !keepsOwnCopy ? Directory.CreateDirectory(Path.Combine(chosen, Cloud.SafeName(job.Name))).FullName : null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            warn($"  uyarı: geçici klasör kullanılamadı, sistem klasörüne geçildi: {e.Message}");
            return new WorkSpace(SystemWork(), null);
        }
    }

    public static string? RunDirectory(string? store, string runFolder) =>
        store == null ? null : Directory.CreateDirectory(Path.Combine(store, runFolder)).FullName;

    public static void Save(string? path, int keepDays)
    {
        path = path?.Trim() ?? "";
        if (path.Length > 0)
        {
            if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Klasörün tam yolunu yazın.");
            if (Db.Jobs().SelectMany(j => j.Sources).FirstOrDefault(s => IsInside(path, s)) is { } source)
                throw new ArgumentException($"Geçici klasör yedeklenen klasörün içinde olamaz: {source}");
            Directory.CreateDirectory(path);
            var probe = Path.Combine(path, $".yazma-testi-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
        }
        Db.SetSetting("work_dir", path);
        Db.SetSetting("work_keep_days", Math.Max(0, keepDays).ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>Son N takvim gününden eski yerel yedekleri siler. Her öğenin en yeni kopyası hiçbir durumda silinmez.</summary>
    public static int Prune(string? store, int keepDays, DateTime today, Action<string>? log)
    {
        if (store == null || keepDays <= 0 || !Directory.Exists(store)) return 0;
        var cutoff = today.Date.AddDays(1 - keepDays);
        var runs = Directory.GetDirectories(store)
            .Select(d => (Dir: d, Date: ParseRunFolder(Path.GetFileName(d))))
            .Where(r => r.Date != null)
            .ToList();

        var old = runs.SelectMany(r => Directory.GetFiles(r.Dir).Select(f => (File: f, r.Date, Match: Stamped.Match(Path.GetFileName(f)))))
            .Where(x => x.Match.Success)
            .Select(x =>
            {
                var (item, baseStamp) = Differential.Split(x.Match.Groups["item"].Value);
                return (x.File, x.Date, Key: item + "|" + x.Match.Groups["ext"].Value, Stamp: x.Match.Groups["stamp"].Value, Base: baseStamp);
            })
            .GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .SelectMany(g =>
            {
                var list = g.OrderByDescending(x => x.Stamp, StringComparer.Ordinal).ToList();
                var drop = new HashSet<int>(Enumerable.Range(1, Math.Max(0, list.Count - 1)).Where(i => list[i].Date!.Value.Date < cutoff));
                // Fark yedeği durdukça dayandığı tam yedek silinmez.
                Differential.ProtectBases(list.Select(x => (x.Stamp, x.Base)).ToList(), drop);
                return drop.Select(i => list[i]);
            })
            .Select(x => x.File)
            .ToList();

        var removed = 0;
        foreach (var file in old)
        {
            try
            {
                File.Delete(file);
                removed++;
                log?.Invoke($"  eski yerel yedek silindi: {file}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log?.Invoke($"  uyarı: silinemedi: {file}"); }
        }
        foreach (var (dir, _) in runs)
        {
            try { if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return removed;
    }
}
