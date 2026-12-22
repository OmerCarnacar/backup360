using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Backup360.Core;

public sealed record BackupFile(string Target, string Base, string Path, long JobId, string JobName, long Size, string Md5, string Created, string? LastCheck, string Status, string Detail);

/// <summary>
/// Hedefe gönderilmiş yedekleri sonradan denetler. Hızlı kontrol dosyanın durduğunu ve
/// parmak izinin değişmediğini, tam kontrol son yedeklerin indirilip açılabildiğini doğrular.
/// </summary>
public static class BackupAudit
{
    public const string Ok = "ok", Missing = "missing", Changed = "changed", Unknown = "unknown";
    public const string NotFound = "Hedefte bulunamadı";

    private static readonly Regex Stamped = new(@"^(?<item>.+)_(?<stamp>\d{8}-\d{6})\.(?<ext>[A-Za-z0-9.]+)$", RegexOptions.Compiled);

    /// <summary>
    /// Dosyanın parmak izi. Büyük parçalarla sırayla okunur (ağ diskinde küçük parçalı okuma çok yavaştır);
    /// ilerlemeyi bildirir ve iptal edilince okumayı hemen bırakır.
    /// </summary>
    public static string Md5Of(string file, Action<int>? percent = null, CancellationToken ct = default)
    {
        using var heavy = CpuLimit.HeavyThread();
        using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        var buffer = new byte[4 << 20];
        var total = s.Length;
        long done = 0;
        var shown = -1;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var read = s.Read(buffer);
            if (read == 0) break;
            md5.AppendData(buffer, 0, read);
            done += read;
            var now = total > 0 ? (int)Math.Min(100, done * 100 / total) : 100;
            if (now == shown) continue;
            shown = now;
            percent?.Invoke(now);
        }
        return Convert.ToHexStringLower(md5.GetHashAndReset());
    }

    private static string BaseOf(Job j) => Cloud.JobFolder(j);

    private static bool HasArchives(Job j) => j.Mode is "archive" or "database" || (j.Mode == "dated" && j.DatedOutput == "archive");

    /// <summary>
    /// Hedefte olmayan yedek, işin saklama süresini aşmışsa ve aynı öğenin daha yeni, kullanılabilir bir
    /// yedeği hedefte duruyorsa artık beklenen bir yokluktur: kaydı kaldırılır, sorun sayılmaz.
    /// Bir fark yedeğinin dayandığı tam yedek hiçbir zaman bu kapsama girmez.
    /// </summary>
    public static bool IsRetired(BackupFile f, Job? job, IEnumerable<string> present, DateTime now)
    {
        if (job == null || job.KeepDays <= 0) return false;
        var name = Stamped.Match(f.Path[(f.Path.LastIndexOf('/') + 1)..]);
        if (!name.Success) return false;
        var stamp = name.Groups["stamp"].Value;
        if (!DateTime.TryParseExact(stamp, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var when) || when >= now.AddDays(-job.KeepDays)) return false;
        var (item, baseStamp) = Differential.Split(name.Groups["item"].Value);
        var ext = name.Groups["ext"].Value;

        var copies = present.Select(p => Stamped.Match(p[(p.LastIndexOf('/') + 1)..]))
            .Where(m => m.Success && (m.Groups["ext"].Value == ext || Formats.IsRaw(m.Groups["ext"].Value) != Formats.IsRaw(ext)))
            .Select(m => (Split: Differential.Split(m.Groups["item"].Value), Stamp: m.Groups["stamp"].Value))
            .Where(x => string.Equals(x.Split.Item, item, StringComparison.OrdinalIgnoreCase))
            .ToList();
        // Hedefte duran bir fark bu tam yedeğe dayanıyorsa yokluğu gerçek bir kayıptır.
        if (baseStamp == null && copies.Any(x => x.Split.Base == stamp)) return false;
        var fulls = copies.Where(x => x.Split.Base == null).Select(x => x.Stamp).ToHashSet();
        // Daha yeni bir tam yedek ya da tam yedeği yerinde duran daha yeni bir fark.
        return copies.Any(x => string.CompareOrdinal(x.Stamp, stamp) > 0 && (x.Split.Base == null || fulls.Contains(x.Split.Base)));
    }

    /// <summary>Bu özellikten önce gönderilmiş yedekleri mevcut durumlarıyla kayda alır.</summary>
    private static void Adopt(Job job, string target, string folder, Dictionary<string, (long Size, string Md5)> remote, HashSet<string> known)
    {
        foreach (var (path, info) in remote)
        {
            if (known.Contains(path)) continue;
            var name = path[(path.LastIndexOf('/') + 1)..];
            var match = Stamped.Match(name);
            if (!match.Success || !(Formats.IsRaw(match.Groups["ext"].Value) ? job.RawSql : Formats.Known(match.Groups["ext"].Value, job))) continue;
            Db.RecordBackup(target, folder, path, job.Id, job.Name, info.Size, info.Md5);
        }
    }

    /// <summary>
    /// Hızlı kontrolde baştan sona okunacak yedekler: her öğenin en yenisi, o bir fark yedeğiyse dayandığı tam yedek ve daha önce
    /// bozuk bulunanlar (boyutu tuttu diye sağlam sayılmasın).
    /// </summary>
    public static List<string> MustRead(IEnumerable<BackupFile> files, IEnumerable<string> present)
    {
        var there = present.ToHashSet(StringComparer.Ordinal);
        var known = files.Where(f => there.Contains(f.Path)).ToList();
        var must = known.Where(f => f.Status == Changed).Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        var parsed = known.Select(f => (f.Path, Match: Stamped.Match(f.Path[(f.Path.LastIndexOf('/') + 1)..]))).ToList();
        must.UnionWith(parsed.Where(x => !x.Match.Success).Select(x => x.Path));
        foreach (var g in parsed.Where(x => x.Match.Success)
                     .Select(x => (x.Path, Split: Differential.Split(x.Match.Groups["item"].Value), Stamp: x.Match.Groups["stamp"].Value, Ext: x.Match.Groups["ext"].Value))
                     .GroupBy(x => x.Split.Item + "." + x.Ext, StringComparer.OrdinalIgnoreCase))
        {
            var newest = g.MaxBy(x => x.Stamp, StringComparer.Ordinal);
            must.Add(newest.Path);
            if (newest.Split.Base is { } from) must.UnionWith(g.Where(x => x.Split.Base == null && x.Stamp == from).Select(x => x.Path));
        }
        return must.ToList();
    }

    public static async Task<BackupRunner.Outcome> RunAsync(bool deep, Action<string>? ui, CancellationToken ct)
    {
        using var gate = RunGate.TryEnter("audit");
        if (gate == null) return new BackupRunner.Outcome("skipped", "Denetim zaten çalışıyor", 0);

        var title = deep ? "Tam yedek denetimi" : "Hızlı yedek denetimi";
        using var log = new RunLog(title, ui, "audit", 0, title, "audit");
        log.Write(RunLog.StartedBy("denetimi", title, TaskPlanner.LastDue(TaskPlanner.AuditSchedule(), DateTime.Now)));
        var runId = Db.StartRun("audit", 0, title);
        log.AttachRun(runId);
        var started = DateTime.Now;
        string? work = null;
        var outcome = new BackupRunner.Outcome("failed", "", 0);
        try
        {
            work = WorkFolder.CreateWork();
            outcome = await ExecuteAsync(deep, work, log, ct);
            return outcome;
        }
        catch (OperationCanceledException)
        {
            log.Write("İptal edildi.");
            outcome = new BackupRunner.Outcome("canceled", "Kullanıcı iptal etti", 0);
            return outcome;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            log.Write("HATA: " + RunLog.Describe(e));
            outcome = new BackupRunner.Outcome("failed", RunLog.Describe(e), 0);
            return outcome;
        }
        finally
        {
            await BackupRunner.CloseRunAsync(() => Db.FinishRun(runId, outcome.Status, outcome.Detail, outcome.Bytes), log.Write);
            if (work != null) Paths.TryDeleteTree(work);
            await Notifier.ReportAsync("Yedek denetimi", title, outcome.Status, outcome.Detail, started, outcome.Bytes, log.Write);
            // Bu denetimde yeniden görülmeyen eski denetim sorunları kapanır.
            log.Write($"Bitti: {outcome.Status}");
            log.FinishResources();
            log.Write(RunLog.Summary(outcome.Status, outcome.Detail, outcome.Bytes, started));
        }
    }

    /// <summary>Tanımlı hedefler ve işlerin yerel yedek klasörleri.</summary>
    private sealed class TargetSet
    {
        public bool Contains(string target) => Cloud.TargetExists(target);
    }

    private static async Task<BackupRunner.Outcome> ExecuteAsync(bool deep, string work, RunLog log, CancellationToken ct)
    {
        var jobs = Db.Jobs();
        var targets = new TargetSet();
        var unreachable = new List<string>();
        int ok = 0, changed = 0, missing = 0, retired = 0;

        log.Update(l => { l.Stage = "scan"; l.Item = "Hedefler karşılaştırılıyor"; l.Percent = -1; });

        // Kayıtlı işlerin hedeflerindeki önceki yedekler de kapsama girsin.
        foreach (var job in jobs.Where(HasArchives))
            foreach (var target in job.Targets.Where(targets.Contains))
            {
                try
                {
                    var folder = BaseOf(job);
                    var known = Db.BackupFiles().Where(f => f.Target == target && f.Base == folder).Select(f => f.Path).ToHashSet();
                    // Önce yalnızca adlara bakılır: kaydı olmayan yedek yoksa dosyalar burada bir kez daha okunmaz.
                    var names = await Cloud.ListHashesAsync(target, folder, ct, readFiles: false);
                    if (names.Keys.Any(path => !known.Contains(path))) Adopt(job, target, folder, await Cloud.ListHashesAsync(target, folder, ct), known);
                }
                catch (IOException e) { log.Write($"  {target}: {e.Message}"); }
            }

        var groups = Db.BackupFiles().GroupBy(f => (f.Target, f.Base)).ToList();
        var position = 0;
        foreach (var group in groups)
        {
            ct.ThrowIfCancellationRequested();
            position++;
            var (current, count) = (position, groups.Count);
            log.Update(l => { l.Item = $"{group.Key.Target}:{group.Key.Base}"; l.Step = current; l.Steps = count; });
            if (!targets.Contains(group.Key.Target))
            {
                // Artık hiçbir işin kullanmadığı, silinmiş bir hedefin kayıtları: denetlenecek bir şey yok.
                if (!jobs.Any(j => j.Targets.Contains(group.Key.Target, StringComparer.OrdinalIgnoreCase)))
                {
                    foreach (var f in group) Db.ForgetBackup(f.Target, f.Base, f.Path);
                    log.Write($"  artık tanımlı olmayan {group.Key.Target} hedefinin {group.Count()} kaydı kaldırıldı");
                    continue;
                }
                unreachable.Add($"{group.Key.Target}: hedef tanımlı değil");
                continue;
            }

            Dictionary<string, (long Size, string Md5)> remote;
            var (read, sized) = (0, 0);
            try
            {
                // Diskte parmak izi için dosya baştan sona okunur. Hızlı kontrol yalnızca geri yüklemede ilk aranacak yedekleri okur,
                // eskilerin boyutuna bakar; önceden her hafta diskteki bütün yedekler (yüzlerce GB) okunuyordu. Tam kontrol hepsini okur.
                var partial = !deep && Cloud.LocalRoot(group.Key.Target) != null;
                remote = await Cloud.ListHashesAsync(group.Key.Target, group.Key.Base, ct, readFiles: !partial);
                if (partial)
                    foreach (var path in MustRead(group, remote.Keys))
                    {
                        ct.ThrowIfCancellationRequested();
                        log.Update(l => l.Item = path);
                        remote[path] = (remote[path].Size, await Cloud.LocalMd5Async(group.Key.Target, Remote.Join(group.Key.Base, path), ct));
                        read++;
                    }
                sized = partial ? remote.Count - read : 0;
            }
            catch (IOException e)
            {
                // Hedefe ulaşılamaması yedeğin kaybolduğu anlamına gelmez.
                // Hedef hataları çoğu zaman hedefin adıyla başlar; ad iki kez yazılmaz.
                var reason = e.Message.StartsWith(group.Key.Target + ":", StringComparison.OrdinalIgnoreCase) ? e.Message : $"{group.Key.Target}: {e.Message}";
                unreachable.Add(reason);
                log.Write($"  Ulaşılamadı: {reason}");
                continue;
            }

            if (sized > 0) log.Write($"  {group.Key.Target}:{group.Key.Base}: en yeni {read} yedek baştan sona okundu, {sized} eski yedeğin boyutuna bakıldı (tam kontrol hepsini okur)");

            foreach (var f in group)
            {
                string status, detail = "";
                if (!remote.ContainsKey(f.Path) && IsRetired(f, jobs.FirstOrDefault(j => j.Id == f.JobId), remote.Keys, DateTime.Now))
                {
                    Db.ForgetBackup(f.Target, f.Base, f.Path);
                    retired++;
                    log.Write($"  saklama süresi dolmuş, daha yeni yedeği var; kaydı kaldırıldı: {f.Target}:{f.Base}/{f.Path}");
                    continue;
                }
                if (!remote.TryGetValue(f.Path, out var info)) { status = Missing; detail = NotFound; missing++; }
                else if (info.Size != f.Size || (f.Md5.Length > 0 && info.Md5.Length > 0 && !string.Equals(info.Md5, f.Md5, StringComparison.OrdinalIgnoreCase)))
                {
                    status = Changed;
                    detail = "Parmak izi değişmiş: dosya bozulmuş veya değiştirilmiş";
                    changed++;
                }
                else { status = Ok; ok++; }
                Db.UpdateBackupCheck(f, status, detail);
                if (status != Ok) log.Write($"  SORUN {f.Target}:{f.Base}/{f.Path}: {detail}");
            }
        }

        if (deep)
        {
            var newest = Db.BackupFiles().Where(f => f.Status == Ok && targets.Contains(f.Target))
                .Select(f => (File: f, Match: Stamped.Match(f.Path[(f.Path.LastIndexOf('/') + 1)..])))
                .Where(x => x.Match.Success)
                .GroupBy(x => (x.File.Target, x.File.JobId, Item: x.Match.Groups["item"].Value, Ext: x.Match.Groups["ext"].Value))
                .Select(g => g.OrderByDescending(x => x.Match.Groups["stamp"].Value, StringComparer.Ordinal).First().File)
                .ToList();
            for (var i = 0; i < newest.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var f = newest[i];
                var (current, count) = (i + 1, newest.Count);
                log.Update(l => { l.Stage = "audit"; l.Item = f.Path; l.Step = current; l.Steps = count; l.Percent = -1; });
                log.Write($"İndirilip sınanıyor: {f.Target}:{f.Path}");
                var name = f.Path[(f.Path.LastIndexOf('/') + 1)..];
                var local = Path.Combine(work, name);
                try
                {
                    await Cloud.DownloadFileAsync(f.Target, f.Base, f.Path, local, ct);
                    var ext = Stamped.Match(name).Groups["ext"].Value;
                    var password = Secrets.Unprotect(jobs.FirstOrDefault(j => j.Id == f.JobId)?.PasswordEnc);
                    try
                    {
                        if (f.Md5.Length > 0 && !string.Equals(Md5Of(local), f.Md5, StringComparison.OrdinalIgnoreCase)) throw new IOException("İndirilen dosyanın parmak izi farklı");
                        await Archiver.VerifyAsync(Formats.Get(ext), local, password, ct);
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        changed++;
                        ok--;
                        Db.UpdateBackupCheck(f, Changed, "Tam kontrolde açılamadı: " + e.Message);
                        log.Write($"  SORUN {f.Target}:{f.Path}: {e.Message}");
                    }
                }
                catch (Exception e) when (e is IOException or InvalidOperationException)
                {
                    unreachable.Add($"{f.Path}: {e.Message}");
                }
                finally
                {
                    try { File.Delete(local); } catch (IOException) { }
                }
            }
        }

        var summary = $"{ok} sağlam, {changed} bozuk, {missing} eksik";
        if (unreachable.Count > 0) summary += $", {unreachable.Count} kontrol edilemedi";
        if (retired > 0) summary += $", {retired} eski kayıt kaldırıldı";
        log.Write("Sonuç: " + summary);
        // "Bozuk" yalnızca parmak izi değişmiş ya da açılamayan yedektir; eksik yedek ayrı bir uyarıdır.
        var status2 = changed > 0 ? "corrupt" : missing > 0 ? "warning" : unreachable.Count > 0 ? "failed" : "success";
        return new BackupRunner.Outcome(status2, unreachable.Count > 0 ? summary + ": " + string.Join(" ; ", unreachable.Take(3)) : summary, 0);
    }
}
