using System.Globalization;
using System.Text.RegularExpressions;

namespace Backup360.Core;

public sealed record RestorePoint(Job Job, string Target, string Folder, string Path, bool IsArchive, string Item, string Stamp, string Extension, long Size, string Md5, string? BaseStamp = null)
{
    /// <summary>Fark yedeği: dayandığı tam yedekle birlikte geri yüklenir.</summary>
    public bool IsDiff => BaseStamp != null;
    public string When => DateTime.TryParseExact(Stamp, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d.ToString("dd.MM.yyyy HH:mm") : Stamp;
    public bool IsDatabase => IsArchive && Job.Mode == "database" && Job.DbEngine != "sqlite";
}

/// <summary>Bir işin hedeflerdeki geri yükleme noktalarını listeler.</summary>
public static class RestoreCatalog
{
    private static readonly Regex Stamped = new(@"^(?<item>.+)_(?<stamp>\d{8}-\d{6})\.(?<ext>[A-Za-z0-9.]+)$", RegexOptions.Compiled);

    private static string BaseOf(Job j) => Cloud.JobFolder(j);

    public static async Task<List<RestorePoint>> ListAsync(Job job, CancellationToken ct)
    {
        var points = new List<RestorePoint>();
        var archive = job.Mode is "archive" or "database" || (job.Mode == "dated" && job.DatedOutput == "archive");
        if (job.Mode == "sync")
        {
            foreach (var pair in SyncPlanner.Pairs(job))
            {
                var name = pair.Folder[(pair.Folder.LastIndexOf('/') + 1)..];
                points.Add(new RestorePoint(job, pair.Target, pair.Folder, "", false, name, "", "", 0, ""));
            }
            return points;
        }

        var folder = BaseOf(job);
        foreach (var target in job.Targets)
        {
            if (archive)
            {
                foreach (var (path, info) in await Cloud.ListHashesAsync(target, folder, ct, readFiles: false))
                {
                    var match = Stamped.Match(path[(path.LastIndexOf('/') + 1)..]);
                    if (!match.Success || !Formats.Known(match.Groups["ext"].Value, job)) continue;
                    var (item, baseStamp) = Differential.Split(match.Groups["item"].Value);
                    points.Add(new RestorePoint(job, target, folder, path, true, item, match.Groups["stamp"].Value, match.Groups["ext"].Value, info.Size, info.Md5, baseStamp));
                }
            }
            else
            {
                var entries = await CloudExplorer.ListAsync(target, folder, ct);
                foreach (var e in entries.Where(x => x.IsDir && x.Name != "_silinenler"))
                    points.Add(new RestorePoint(job, target, folder, e.Name, false, e.Name, "", "", 0, ""));
            }
        }
        return points.OrderByDescending(p => p.Stamp, StringComparer.Ordinal).ThenBy(p => p.Item, StringComparer.CurrentCulture).ToList();
    }

    /// <summary>
    /// Fark ve log yedekleri çoğu zaman ayrı işlerdir ve dayandıkları tam yedek başka bir işin klasöründedir.
    /// Aynı SQL Server'ı yedekleyen diğer işlerin noktaları da listeye eklenir; ulaşılamayan hedef atlanır.
    /// </summary>
    public static async Task<List<RestorePoint>> WithSiblingsAsync(RestorePoint selected, IReadOnlyList<RestorePoint> all, CancellationToken ct)
    {
        var list = all.ToList();
        if (selected.Job.DbEngine != "mssql" || selected.Item.EndsWith("_FULL", StringComparison.OrdinalIgnoreCase)) return list;
        var folder = BaseOf(selected.Job);
        foreach (var job in Core.Db.Jobs().Where(j => j.Id != selected.Job.Id && j.Mode == "database" && j.DbEngine == "mssql" && j.DbPort == selected.Job.DbPort
                     && string.Equals(j.DbServer.Trim(), selected.Job.DbServer.Trim(), StringComparison.OrdinalIgnoreCase) && BaseOf(j) != folder))
        {
            try { list.AddRange(await ListAsync(job, ct)); }
            catch (Exception e) when (e is IOException or InvalidOperationException) { }
        }
        return list;
    }

    /// <summary>SQL Server fark ve günlük yedeği tek başına açılmaz: gereken yedek zincirini kurar.</summary>
    public static List<RestorePoint> Chain(RestorePoint selected, IReadOnlyList<RestorePoint> all)
    {
        if (selected.Job.DbEngine != "mssql") return new List<RestorePoint> { selected };
        string Db(RestorePoint p) => p.Item[..p.Item.LastIndexOf('_')];
        string Type(RestorePoint p) => p.Item[(p.Item.LastIndexOf('_') + 1)..];
        var type = Type(selected);
        if (type == "FULL") return new List<RestorePoint> { selected };

        // Aynı yedek birden çok hedefte ve biçimde olabilir: seçilenle aynı hedef ve biçim öne alınır, yoksa diğeri kullanılır.
        var same = all.Where(p => p.Item.Contains('_') && Db(p) == Db(selected) && string.CompareOrdinal(p.Stamp, selected.Stamp) <= 0)
            .GroupBy(p => (p.Item, p.Stamp))
            .Select(g => g.OrderByDescending(p => p.Target == selected.Target).ThenByDescending(p => p.Extension == selected.Extension).First()).ToList();
        // Fark yedeği yalnızca COPY_ONLY olmayan tam yedeğe dayanır.
        var full = same.Where(p => Type(p) == "FULL").OrderByDescending(p => type == "DIFF" && !p.Job.DbCopyOnly).ThenByDescending(p => p.Stamp, StringComparer.Ordinal).FirstOrDefault()
                   ?? throw new InvalidOperationException("Bu yedek için gereken tam yedek hedefte bulunamadı.");
        var chain = new List<RestorePoint> { full };
        var last = full;
        if (type == "DIFF") { chain.Add(selected); return chain; }

        var diff = full.Job.DbCopyOnly ? null : same.Where(p => Type(p) == "DIFF" && string.CompareOrdinal(p.Stamp, full.Stamp) > 0).OrderByDescending(p => p.Stamp, StringComparer.Ordinal).FirstOrDefault();
        if (diff != null) { chain.Add(diff); last = diff; }
        chain.AddRange(same.Where(p => Type(p) == "LOG" && string.CompareOrdinal(p.Stamp, last.Stamp) > 0).OrderBy(p => p.Stamp, StringComparer.Ordinal));
        return chain;
    }
}

/// <summary>Geri yükleme: önce doğrular, mevcut hiçbir dosya veya veritabanının üzerine yazmaz.</summary>
public static class RestoreEngine
{
    private static readonly Regex SafeDbName = new(@"^[\p{L}\p{N}_ -]{1,100}$", RegexOptions.Compiled);

    private static async Task<string> FetchAsync(RestorePoint p, string work, Action<string> log, Action<int>? percent, CancellationToken ct)
    {
        Directory.CreateDirectory(work);
        var name = p.Path[(p.Path.LastIndexOf('/') + 1)..];
        var local = Path.Combine(work, name);
        log($"İndiriliyor: {p.Target}:{p.Path}");
        await Cloud.DownloadFileAsync(p.Target, p.Folder, p.Path, local, ct, s => { if (s.Total > 0) percent?.Invoke((int)(s.Bytes * 100 / s.Total)); });
        // Önce gönderirken kaydettiğimiz parmak izi esas alınır. Önceden hedefin bildirdiği öne alınıyordu: hedefte
        // dosyayı değiştirebilen biri parmak izini de değiştirebildiği için denetim bir şey kanıtlamıyordu.
        var recorded = Db.BackupFiles().FirstOrDefault(f => f.Target == p.Target && f.Base == p.Folder && f.Path == p.Path)?.Md5 ?? "";
        var expected = recorded.Length > 0 ? recorded : p.Md5;
        if (expected.Length > 0 && !string.Equals(await Task.Run(() => BackupAudit.Md5Of(local, null, ct), ct), expected, StringComparison.OrdinalIgnoreCase))
            throw new BackupCorruptException(recorded.Length > 0
                ? "İndirilen yedek, gönderildiği andaki parmak iziyle aynı değil: dosya bozulmuş ya da hedefte değiştirilmiş."
                : "İndirilen yedeğin parmak izi farklı; dosya bozulmuş.");

        log("Yedek doğrulanıyor...");
        var password = Secrets.Unprotect(p.Job.PasswordEnc);
        try { await Archiver.VerifyAsync(Formats.Get(p.Extension), local, password, ct); }
        catch (Exception e) when (e is not OperationCanceledException) { throw new BackupCorruptException("Yedek bozuk, geri yüklenmedi: " + e.Message, e); }
        return local;
    }

    /// <summary>Dosyaları seçilen klasörün içinde yeni bir klasöre açar.</summary>
    public static async Task<string> RestoreFilesAsync(RestorePoint p, string destinationRoot, Action<string> log, Action<int>? percent, CancellationToken ct)
    {
        // Aynı saniyede ikinci geri yükleme de kendi klasörüne açılır; var olan klasöre dokunulmaz.
        var name = $"{Cloud.SafeName(p.Item)}_GeriYukleme_{Cloud.Stamp()}";
        var destination = Path.Combine(destinationRoot, name);
        for (var i = 2; Directory.Exists(destination) || File.Exists(destination); i++) destination = Path.Combine(destinationRoot, $"{name}-{i}");
        if (!p.IsArchive)
        {
            var folder = p.Path.Length == 0 ? p.Folder : $"{p.Folder}/{p.Path}";
            log($"Klasör indiriliyor: {p.Target}:{folder}");
            Directory.CreateDirectory(destination);
            await Cloud.DownloadFolderAsync(p.Target, folder, destination, ct, s => { if (s.Total > 0) percent?.Invoke((int)(s.Bytes * 100 / s.Total)); });
            return destination;
        }

        var work = WorkFolder.CreateWork();
        try
        {
            var format = Formats.Get(p.Extension);
            var password = Secrets.Unprotect(p.Job.PasswordEnc);
            if (p.IsDiff)
            {
                // Önce dayandığı tam yedek, sonra fark açılır; ikisinden biri bozuksa geri yükleme yapılmaz.
                var full = (await RestoreCatalog.ListAsync(p.Job, ct)).FirstOrDefault(x => x.Target == p.Target && x.Extension == p.Extension && !x.IsDiff
                               && x.Stamp == p.BaseStamp && string.Equals(x.Item, p.Item, StringComparison.OrdinalIgnoreCase))
                           ?? throw new InvalidOperationException($"Bu fark yedeğinin dayandığı {p.BaseStamp} tarihli tam yedek {p.Target} hedefinde bulunamadı.");
                var fullLocal = await FetchAsync(full, Path.Combine(work, "tam"), log, percent, ct);
                var diffLocal = await FetchAsync(p, Path.Combine(work, "fark"), log, percent, ct);
                log($"Tam yedek açılıyor ({full.When})...");
                await Archiver.ExtractAsync(format, fullLocal, destination, password, ct, percent);
                var diffDir = Path.Combine(work, "fark-acik");
                log($"Fark yedeği uygulanıyor ({p.When})...");
                await Archiver.ExtractAsync(format, diffLocal, diffDir, password, ct, percent);
                var (written, removed) = Differential.Apply(diffDir, destination);
                log($"Fark uygulandı: {written} dosya yazıldı, {removed} silinen dosya kaldırıldı.");
                return destination;
            }
            var local = await FetchAsync(p, work, log, percent, ct);
            log("Dosyalar açılıyor...");
            await Archiver.ExtractAsync(format, local, destination, password, ct, percent);
            return destination;
        }
        finally { Paths.TryDeleteTree(work); }
    }

    private static async Task<string> ExtractDumpAsync(RestorePoint p, string folder, Action<string> log, Action<int>? percent, CancellationToken ct)
    {
        var work = Path.Combine(folder, "arsiv-" + Guid.NewGuid().ToString("N")[..8]);
        var local = await FetchAsync(p, work, log, percent, ct);
        var output = Path.Combine(work, "acik");
        await Archiver.ExtractAsync(Formats.Get(p.Extension), local, output, Secrets.Unprotect(p.Job.PasswordEnc), ct, percent);
        File.Delete(local);
        return Directory.GetFiles(output, "*", SearchOption.AllDirectories).Single();
    }

    /// <summary>Veritabanını yeni adla geri yükler. Aynı adda veritabanı varsa durur.</summary>
    public static async Task RestoreDatabaseAsync(RestorePoint selected, IReadOnlyList<RestorePoint> all, string newName, Action<string> log, Action<int>? percent, CancellationToken ct)
    {
        var job = selected.Job;
        newName = newName.Trim();
        if (job.DbEngine != "firebird" && !SafeDbName.IsMatch(newName)) throw new ArgumentException("Veritabanı adı yalnızca harf, rakam, boşluk, _ ve - içerebilir.");
        if (job.DbEngine == "firebird" && (newName.Length == 0 || File.Exists(newName))) throw new ArgumentException("Yeni Firebird dosya yolunu yazın; var olan dosyanın üzerine yazılmaz.");

        if (job.DbEngine == "mssql")
        {
            if ((await MsSql.ListAsync(job, ct)).Any(d => string.Equals(d.Name, newName, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException($"{newName} adında veritabanı zaten var; üzerine yazılmaz.");
            var chain = RestoreCatalog.Chain(selected, await RestoreCatalog.WithSiblingsAsync(selected, all, ct));
            log($"{chain.Count} yedek dosyası kullanılacak.");
            // SQL Server başka bilgisayardaysa dosyalar onun klasörüne paylaşımdan yazılır, SQL Server kendi yolundan okur.
            var place = await SqlFolder.OpenAsync(job, await MsSql.BackupFolderAsync(job, ct), ct);
            var root = Path.Combine(place.ReadDir, "b360restore-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(root);
            try
            {
                var files = new List<string>();
                foreach (var point in chain) files.Add(Path.Combine(place.Dir, Path.GetRelativePath(place.ReadDir, await ExtractDumpAsync(point, root, log, percent, ct))));
                log("SQL Server geri yükleniyor...");
                log(await MsSql.RestoreAsNewAsync(job, files, newName, percent, ct)
                    ? "DBCC CHECKDB temiz."
                    : "Geri yüklendi. master'ın kopyasında DBCC CHECKDB çalıştırılmaz: yedek sağlam olsa da hata verir.");
            }
            finally { Paths.TryDeleteTree(root); }
            return;
        }

        var work = WorkFolder.CreateWork();
        Directory.CreateDirectory(work);
        try
        {
            var dump = await ExtractDumpAsync(selected, work, log, percent, ct);
            log("Veritabanı geri yükleniyor...");
            switch (job.DbEngine)
            {
                case "mysql": await MySqlEngine.RestoreAsNewAsync(job, dump, newName, work, ct); break;
                case "postgres": await PostgresEngine.RestoreAsNewAsync(job, dump, newName, ct); break;
                case "firebird": await FirebirdEngine.RestoreAsNewAsync(job, dump, newName, ct); break;
                default: throw new InvalidOperationException("Bu veritabanı türü dosya olarak geri yüklenir.");
            }
        }
        finally { Paths.TryDeleteTree(work); }
    }
}
