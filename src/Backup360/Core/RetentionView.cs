using System.Globalization;
using System.Text.RegularExpressions;

namespace Backup360.Core;

/// <summary>
/// Bir işin yerel hedefinde gerçekte ne durduğu. Files/Bytes: işin saklama kuralına giren yedekleri. Overdue: kurala
/// göre silinmesi gerektiği halde duranlar. Foreign: iş klasöründe hiçbir işin kuralına girmeyen dosyalar. Others:
/// aynı diske yazan diğer işlerin yedekleri. Rest: diskte bunların dışında kalan her şey. LastDeleted: son
/// çalışmada silinen yedekler (boyut, sürüm 2026.12.21'den önceki çalışmalarda yazılmadığı için null olabilir).
/// </summary>
public sealed record RetentionReport(string Folder, bool Rule, int Files, long Bytes, DateTime? Oldest, DateTime? Newest, int Days,
    int Overdue, long OverdueBytes, int Foreign, long ForeignBytes, IReadOnlyList<(string Job, long Bytes)> Others, long? Rest,
    int? LastDeleted, long? LastDeletedBytes);

/// <summary>
/// İş penceresindeki saklama açıklaması: eski yedeklerin silinip silinmediği, diskte neyin yer kapladığı. Yalnızca
/// dosya adları ve boyutları okunur; hiçbir şey silinmez. Kararı silmeyle aynı işlev verir (<see cref="Cloud.Expired"/>).
/// </summary>
public static class RetentionView
{
    private sealed record Rules(Job Job, string Dir, string[] Extensions, string? Suffix)
    {
        public bool Archives => Job.Mode is "archive" or "database" || (Job.Mode == "dated" && Job.DatedOutput == "archive");
        public bool Owns(string relative) => Archives && Extensions.Any(e => Cloud.ParseBackup(relative, e, Suffix) != null);
    }

    private static Rules? RulesOf(Job job, string target)
    {
        if (Cloud.LocalRoot(target) is not { } root) return null;
        var dir = Path.GetFullPath(Path.Combine(root, Cloud.JobFolder(job).Replace('/', Path.DirectorySeparatorChar)));
        return new Rules(job, dir, job.Formats.Select(f => Formats.Get(f).Extension).Distinct().ToArray(), BackupRunner.RetentionSuffix(job));
    }

    public static List<RetentionReport> Read(Job job, IEnumerable<Job>? jobs = null, DateTime? now = null,
        Func<string, (string Root, long Free, long Total)?>? measure = null)
    {
        measure ??= DiskSpace.Measure;
        var at = now ?? DateTime.Now;
        var everyone = (jobs ?? Db.Jobs()).Where(j => j.Id != job.Id).ToList();
        var listings = new Dictionary<string, List<FileInfo>>(StringComparer.OrdinalIgnoreCase);
        List<FileInfo> List(string dir)
        {
            if (listings.TryGetValue(dir, out var found)) return found;
            var files = new List<FileInfo>();
            try
            {
                if (Directory.Exists(dir))
                    files = new DirectoryInfo(dir).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 }).ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return listings[dir] = files;
        }
        static string Relative(string dir, FileInfo f) => Path.GetRelativePath(dir, f.FullName).Replace('\\', '/');

        var (lastDeleted, lastBytes) = LastDeletions(job);
        var result = new List<RetentionReport>();
        foreach (var target in job.Targets)
        {
            if (RulesOf(job, target) is not { } mine) continue;
            var disk = measure(mine.Dir);
            var files = List(mine.Dir);
            var owned = files.Where(f => mine.Owns(Relative(mine.Dir, f))).ToList();
            var names = owned.Select(f => Relative(mine.Dir, f)).ToList();
            var overdue = mine.Archives
                ? mine.Extensions.SelectMany(e => Cloud.Expired(names, e, job.Keep, job.KeepDays, at, job.OnePerDay, mine.Suffix,
                    mine.Suffix == Cloud.LogSuffix ? Cloud.NewestFulls(names) : null)).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>();
            var stamps = owned.Select(f => mine.Extensions.Select(e => Cloud.ParseBackup(Relative(mine.Dir, f), e, mine.Suffix)).OfType<Cloud.BackupName>().First().Time).ToList();

            // Aynı diske (ya da aynı klasöre) yazan diğer işlerin yedekleri.
            var claimed = new HashSet<string>(owned.Select(f => f.FullName), StringComparer.OrdinalIgnoreCase);
            var others = new List<(string Job, long Bytes)>();
            foreach (var other in everyone)
            {
                long bytes = 0;
                foreach (var t in other.Targets)
                {
                    if (RulesOf(other, t) is not { } theirs || disk == null || measure(theirs.Dir) is not { } d
                        || !string.Equals(d.Root, disk.Value.Root, StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (var f in List(theirs.Dir))
                        if ((!theirs.Archives || theirs.Owns(Relative(theirs.Dir, f))) && claimed.Add(f.FullName)) bytes += f.Length;
                }
                if (bytes > 0) others.Add((other.Name, bytes));
            }
            var foreign = files.Where(f => !claimed.Contains(f.FullName)).ToList();
            var bytesMine = mine.Archives ? owned.Sum(f => f.Length) : files.Sum(f => f.Length);
            long? rest = disk is { } m ? Math.Max(0, m.Total - m.Free - bytesMine - others.Sum(o => o.Bytes) - (mine.Archives ? foreign.Sum(f => f.Length) : 0)) : null;

            result.Add(new RetentionReport(mine.Dir, mine.Archives, mine.Archives ? owned.Count : files.Count, bytesMine,
                stamps.Count > 0 ? stamps.Min() : null, stamps.Count > 0 ? stamps.Max() : null, stamps.Select(s => s.Date).Distinct().Count(),
                overdue.Count, owned.Where(f => overdue.Contains(Relative(mine.Dir, f))).Sum(f => f.Length),
                mine.Archives ? foreign.Count : 0, mine.Archives ? foreign.Sum(f => f.Length) : 0,
                others.OrderByDescending(o => o.Bytes).ToList(), rest, lastDeleted, lastBytes));
        }
        return result;
    }

    private static readonly Regex Deleted = new(@"eski yedek silindi: .*?(?:\((?<gb>[\d.,]+) GB\))?$", RegexOptions.CultureInvariant);

    /// <summary>Son biten çalışmanın günlüğünde silinen eski yedekler; çalışma ya da günlük yoksa null.</summary>
    private static (int?, long?) LastDeletions(Job job)
    {
        if (Db.RunsOf("job", job.Id, 5).FirstOrDefault(r => r.Ended != null && r.Status != "running") is not { } run) return (null, null);
        var text = RunSteps.ReadText(run.Id);
        if (text.Length == 0) return (null, null);
        int count = 0; double gb = 0; var sized = true;
        foreach (var line in text.Split('\n'))
        {
            var m = Deleted.Match(line.TrimEnd('\r'));
            if (!m.Success) continue;
            count++;
            if (m.Groups["gb"].Success && double.TryParse(m.Groups["gb"].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var x)) gb += x;
            else sized = false;
        }
        return (count, sized ? (long)(gb * (1L << 30)) : null);
    }

    /// <summary>Raporun ekrandaki satırları; ilki her zaman vardır. Danger: kurala rağmen silinmemiş yedek var.</summary>
    public static List<(string Text, bool Danger)> Describe(Job job, RetentionReport r)
    {
        var lines = new List<(string, bool)>();
        string Size(long b) => DiskSpace.Size(b);
        string Day(DateTime d) => d.ToString("dd.MM", CultureInfo.InvariantCulture);
        var rule = job.KeepDays > 0 ? $"{job.KeepDays} günden eskiler silinir" : job.Keep > 0 ? $"her öğenin son {job.Keep} yedeği kalır" : job.OnePerDay ? "günde bir yedek kalır" : "eski yedekler silinmez";
        if (!r.Rule)
            lines.Add(($"{r.Folder}: bu işin dosyaları {Size(r.Bytes)} yer kaplıyor ({r.Files} dosya).", false));
        else if (r.Files == 0)
            lines.Add(($"{r.Folder}: bu işin hedefte yedeği yok. Saklama kuralı: {rule}.", false));
        else
            lines.Add(($"{r.Folder}: bu işin {r.Days} günlük yedeği duruyor ({Day(r.Oldest!.Value)}–{Day(r.Newest!.Value)} · {r.Files} dosya · {Size(r.Bytes)}). Saklama kuralı: {rule}." +
                (r.LastDeleted is { } n ? n > 0 ? $" Son çalışmada {n} eski yedek silindi{(r.LastDeletedBytes is { } b ? $" ({Size(b)})" : "")}." : " Son çalışmada silinecek eski yedek yoktu." : ""), false));
        if (r.Overdue > 0)
            lines.Add(($"Saklama süresi geçtiği halde silinmemiş {r.Overdue} yedek var ({Size(r.OverdueBytes)}). Bir sonraki çalışmada silinir; silinemezse nedeni çalışmanın günlüğünde \"eski yedekler silinemedi\" satırındadır.", true));
        if (r.Foreign > 0)
            lines.Add(($"İş klasöründe saklama kuralının dokunmadığı {r.Foreign} dosya var ({Size(r.ForeignBytes)}): adı Backup360 yedeği kalıbına uymuyor ya da başka türde yedek. Gerekmiyorsa elle silin.", r.ForeignBytes >= 1L << 30));
        var parts = r.Others.Select(o => $"{o.Job} {Size(o.Bytes)}").ToList();
        if (r.Rest is { } rest && rest >= 1L << 30) parts.Add($"başka dosyalar {Size(rest)}");
        if (parts.Count > 0) lines.Add(($"Aynı diskte bu işten başka: {string.Join(" · ", parts)}.", false));
        return lines;
    }
}
