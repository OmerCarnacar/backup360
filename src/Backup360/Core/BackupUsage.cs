namespace Backup360.Core;

/// <summary>Bir öğenin (veritabanı ya da klasör) hedefteki yedekleri: kapladığı toplam yer ve günlük büyümesi.</summary>
public sealed record ItemUsage(string Item, IReadOnlyList<(DateTime At, long Size, bool Full)> Backups)
{
    public int Count => Backups.Count;
    public long Total => Backups.Sum(b => b.Size);

    /// <summary>
    /// Tam yedeğin günde ortalama ne kadar büyüdüğü: hedefte duran en eski ve en yeni tam yedeğin farkı, aradaki güne bölünür.
    /// Aralarında bir güne yakın süre yoksa null.
    /// </summary>
    public long? PerDay
    {
        get
        {
            var fulls = Backups.Where(b => b.Full).OrderBy(b => b.At).ToList();
            if (fulls.Count < 2) return null;
            var days = (fulls[^1].At - fulls[0].At).TotalDays;
            return days < 0.8 ? null : (long)((fulls[^1].Size - fulls[0].Size) / days);
        }
    }

    /// <summary>Verilen aralıkta (bir çalışmada) alınan yedeklerin boyutu; silindiyse 0.</summary>
    public long SizeIn(DateTime from, DateTime to) => Backups.Where(b => b.At >= from && b.At <= to).Sum(b => b.Size);
}

public static class BackupUsage
{
    /// <summary>Dosya listesinden öğe başına kullanım. Anahtar, adım listesindeki öğe adıdır ("ERP_FULL" → "ERP").</summary>
    public static Dictionary<string, ItemUsage> Of(Job job, IEnumerable<(string Path, long Size)> files)
    {
        var suffix = BackupRunner.RetentionSuffix(job);
        var extensions = string.Join("|", job.Formats.Select(f => Formats.Get(f).Extension).Append(Formats.RawExtension(job)).Distinct());
        // Log ve fark yedeğinin boyutu verinin büyümesini göstermez.
        var fulls = job.Mode != "database" || job.DbType == "full";
        return files.Select(f => (Name: Cloud.ParseBackup(f.Path, extensions, suffix), f.Size)).Where(x => x.Name != null)
            .GroupBy(x => RunSteps.ItemKey(x.Name!.Item), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => new ItemUsage(g.Key, g.Select(x => (x.Name!.Time, x.Size, fulls && x.Name.Base == null)).ToList()), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>İşin kayıtlı yedeklerinden; birden çok hedefte en dolu olanı. Diske ve buluta bakılmaz, ekranı bekletmez.</summary>
    public static Dictionary<string, ItemUsage> Read(Job job) =>
        Db.Query("SELECT target, path, size FROM backup_files WHERE job_id=$j", r => (Target: r.GetString(0), Path: r.GetString(1), Size: r.GetInt64(2)), ("$j", job.Id))
            .GroupBy(f => f.Target, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Sum(f => f.Size)).FirstOrDefault() is { } fullest
            ? Of(job, fullest.Select(f => (f.Path, f.Size))) : new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Bütün öğelerin günlük büyümesi; hiçbirininki bilinmiyorsa null.</summary>
    public static long? PerDay(IEnumerable<ItemUsage> items)
    {
        var known = items.Select(i => i.PerDay).OfType<long>().ToList();
        return known.Count == 0 ? null : known.Sum();
    }

    /// <summary>"günde +120,5 MB"; değişim yok denecek kadar azsa "büyüme yok". Bilinmiyorsa boş.</summary>
    public static string Growth(long? perDay) =>
        perDay is not { } p ? "" : Math.Abs(p) < 1 << 20 ? "büyüme yok" : $"günde {(p > 0 ? "+" : "")}{Simulation.Size(p)}";
}
