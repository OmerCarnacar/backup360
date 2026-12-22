using System.Diagnostics;
using System.Formats.Tar;
using System.Text;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace Backup360.Core;

public enum Engine { SevenZip, TarThen7z, TarZstd, Rar, Raw }

public sealed record FormatDef(string Key, string Label, Engine Engine, string SevenZipType, bool Password, bool Level)
{
    public string Extension => Key;
}

public static class Formats
{
    public static readonly IReadOnlyList<FormatDef> All = new FormatDef[]
    {
        new("7z",      "7z (en iyi oran, parola destekli)", Engine.SevenZip,  "7z",    true,  true),
        new("zip",     "zip (her yerde açılır, parola destekli)", Engine.SevenZip, "zip", true, true),
        new("rar",     "rar (WinRAR gerekir, parola destekli)", Engine.Rar,   "",      true,  true),
        new("tar",     "tar (sıkıştırmasız paket)",         Engine.SevenZip,  "tar",   false, false),
        new("tar.gz",  "tar.gz (gzip)",                     Engine.TarThen7z, "gzip",  false, true),
        new("tar.bz2", "tar.bz2 (bzip2)",                   Engine.TarThen7z, "bzip2", false, true),
        new("tar.xz",  "tar.xz (xz)",                       Engine.TarThen7z, "xz",    false, true),
        new("tar.zst", "tar.zst (zstandard, çok hızlı)",    Engine.TarZstd,   "",      false, true),
        new("wim",     "wim (Windows imajı)",               Engine.SevenZip,  "wim",   false, false),
    };

    /// <summary>
    /// Arşivlenmeden gönderilen SQL Server yedekleri: tam ve fark (.bak), log (.trn). Seçilebilir biçim değildir, işin
    /// "7z'ye koymadan gönder" seçeneğiyle kullanılır; geri yükleme ve denetim tanır.
    /// </summary>
    public static readonly IReadOnlyList<FormatDef> Raw = new FormatDef[]
    {
        new("bak", "bak (SQL Server yedeği)", Engine.Raw, "", false, false),
        new("trn", "trn (SQL Server log yedeği)", Engine.Raw, "", false, false),
    };

    public static bool IsRaw(string extension) => Raw.Any(f => f.Extension.Equals(extension, StringComparison.OrdinalIgnoreCase));

    /// <summary>İşin hedefinde bu uzantı bir yedek midir. Arşivlenmemiş yedek yalnızca SQL Server işinde olur.</summary>
    public static bool Known(string extension, Job job) =>
        All.Any(f => f.Extension == extension) || (job.Mode == "database" && job.DbEngine == "mssql" && IsRaw(extension));

    /// <summary>
    /// Saklama kuralının birlikte sayacağı uzantılar ("7z" ya da "7z|bak"). İş yedeği arşivlemeden gönderiyorsa ya da daha önce
    /// göndermişse iki tür aynı öğenin yedeğidir: seçenek değişince eski türün son yedeği hedefte sonsuza dek kalmasın.
    /// </summary>
    public static IReadOnlyList<string> RetentionKeys(Job job)
    {
        var keys = job.Formats.Select(f => Get(f).Extension).Distinct().ToList();
        if (job.Mode != "database" || job.DbEngine != "mssql" || !(job.RawSql || Db.HasRawBackups(job.Id))) return keys;
        return keys.Select(k => k + "|" + RawExtension(job)).ToList();
    }

    public static string RawExtension(Job job) => job.DbType == "log" ? "trn" : "bak";

    public static FormatDef Get(string key) =>
        All.Concat(Raw).FirstOrDefault(f => f.Key == key) ?? throw new ArgumentException($"Bilinmeyen format: {key}");

    public static bool IsAvailable(FormatDef f) => f.Engine != Engine.Rar || Tools.Rar() != null;
}

public sealed record ArchiveRequest(IReadOnlyList<string> Sources, IReadOnlyList<string> Excludes, string OutputBase, int Level, string? Password, bool LowImpact = false, bool Stored = false);

public sealed record ArchiveResult(string Path, bool HadWarnings);

public static class Archiver
{
    private static readonly string[] Common = { "-y", "-ssw", "-scsUTF-8", "-sccUTF-8" };

    private static string SevenZ => Tools.Require(Tools.SevenZip(), "7-Zip");

    /// <summary>Kök sürücü verilirse içeriği alınır; klasörlerde sondaki ayraç atılır ki klasör adı arşivde kalsın.</summary>
    private static string Normalize(string source)
    {
        var full = Path.GetFullPath(source);
        return Path.GetPathRoot(full) == full ? full + "*" : Path.TrimEndingDirectorySeparator(full);
    }

    private static string WriteList(ArchiveRequest req, Encoding encoding)
    {
        var path = req.OutputBase + ".list";
        File.WriteAllLines(path, req.Sources.Select(Normalize), encoding);
        return path;
    }

    public static async Task<ArchiveResult> CreateAsync(FormatDef f, ArchiveRequest req, Action<string>? log, CancellationToken ct, Action<int>? percent = null)
    {
        if (req.Password != null && !f.Password)
            throw new InvalidOperationException($"{f.Key} formatı parolayı desteklemiyor.");

        var output = $"{req.OutputBase}.{f.Extension}";
        var list = WriteList(req, new UTF8Encoding(false));
        try
        {
            var warned = await RetryOnLowMemoryAsync(RungCount(f), rung => f.Engine switch
            {
                Engine.SevenZip => SevenZipAsync(f, req, list, output, rung, log, ct, percent),
                Engine.TarThen7z => TarPipeAsync(req, list, s => CompressWith7zAsync(f, req, output, s, rung, ct), ct, percent),
                Engine.TarZstd => TarPipeAsync(req, list, s => CompressZstdAsync(req, output, s, ct), ct, percent),
                Engine.Rar => RarAsync(req, list, output, log, ct),
                _ => throw new NotSupportedException(),
            }, next =>
            {
                TryDelete(output);
                log?.Invoke("  bellek yetmedi, daha az bellekle yeniden deneniyor: " + string.Join(" ", MemoryArgs(f, next)));
            });
            return new ArchiveResult(output, warned);
        }
        catch
        {
            TryDelete(output);
            throw;
        }
        finally
        {
            TryDelete(list);
        }
    }

    public static int RungCount(FormatDef f) => f.Level && f.Engine is Engine.SevenZip or Engine.TarThen7z ? 4 : 1;

    /// <summary>Sıkıştırma seviyesi korunur; önce iş parçacığı azalır, son çare olarak sözlük küçülür.</summary>
    public static IReadOnlyList<string> MemoryArgs(FormatDef f, int rung) => rung switch
    {
        0 => Array.Empty<string>(),
        1 => new[] { "-mmt=4" },
        2 => new[] { "-mmt=2" },
        _ => f.SevenZipType is "7z" or "xz" ? new[] { "-mmt=1", "-md=16m" } : new[] { "-mmt=1" },
    };

    /// <summary>Düşük etki modunda sıkıştırmanın kullanacağı en çok iş parçacığı: çekirdeklerin yarısı.</summary>
    public static int LowImpactThreads => Math.Max(1, CpuLimit.MachineCores / 2);

    /// <summary>
    /// Düşük etki modunda arşiv doğrulamasının iş parçacığı sınırı: çekirdeklerin sekizde biri. Doğrulama sıradaki
    /// öğenin sıkıştırmasıyla aynı anda sürer (en çok iki doğrulama); sınırsız kalırsa sıkıştırmanın sınırı işe yaramaz.
    /// </summary>
    public static int LowImpactVerifyThreads => Math.Max(1, CpuLimit.MachineCores / 8);

    /// <summary>Düşük etki modunun ve "En fazla kullanılacak çekirdek" ayarının küçük olanı; 0 = sınır yok.</summary>
    private static int Cap(int lowImpact)
    {
        var cores = CpuLimit.Cores;
        return lowImpact == 0 ? cores : cores == 0 ? lowImpact : Math.Min(lowImpact, cores);
    }

    public static IReadOnlyList<string> VerifyArgs(bool lowImpact) =>
        Cap(lowImpact ? LowImpactVerifyThreads : 0) is > 0 and var cap ? new[] { "-mmt=" + cap } : Array.Empty<string>();

    /// <summary>
    /// Sıkıştırıcı hiçbir zaman normal öncelikle çalışmaz: makine boştayken tam hızla sürer, SQL Server ya da
    /// kullanıcı işlemci istediğinde geri çekilir. SQL Server'ın çalıştığı makinede yalnızca boşta kalan işlemciyi kullanır.
    /// </summary>
    public static ProcessPriorityClass Priority => CpuLimit.Priority;

    /// <summary>
    /// SQL Server'ın zaten sıkıştırdığı dosya yeniden sıkıştırılmaz (işlemciyi boşuna harcar, dosya küçülmez):
    /// 7z ve zip arşivine sıkıştırılmadan konur. Sıkıştırmasız kipi olmayan gzip, bzip2 ve xz en hızlı seviyeyi kullanır.
    /// </summary>
    public static int LevelOf(FormatDef f, ArchiveRequest req) =>
        !req.Stored ? req.Level : f.Key is "7z" or "zip" or "rar" ? 0 : 1;

    /// <summary>Bellek basamağının argümanları; iş parçacığı sayısı düşük etki moduna ve çekirdek sınırına göre kısılır.</summary>
    public static IReadOnlyList<string> CompressionArgs(FormatDef f, int rung, bool lowImpact)
    {
        var args = MemoryArgs(f, rung).ToList();
        var cap = Cap(lowImpact ? LowImpactThreads : 0);
        if (cap == 0 || !f.Level) return args;
        var index = args.FindIndex(a => a.StartsWith("-mmt=", StringComparison.Ordinal));
        if (index < 0) args.Insert(0, "-mmt=" + cap);
        else if (int.Parse(args[index][5..], System.Globalization.CultureInfo.InvariantCulture) > cap) args[index] = "-mmt=" + cap;
        return args;
    }

    public static bool IsMemoryError(string message) =>
        message.Contains("Can't allocate", StringComparison.OrdinalIgnoreCase) || message.Contains("(kod 8)", StringComparison.Ordinal);

    public static async Task<T> RetryOnLowMemoryAsync<T>(int rungs, Func<int, Task<T>> attempt, Action<int> retrying)
    {
        for (var rung = 0; ; rung++)
        {
            try { return await attempt(rung); }
            catch (IOException e) when (rung + 1 < rungs && IsMemoryError(e.Message)) { retrying(rung + 1); }
        }
    }

    /// <summary>Öldürülen araç dosyayı birkaç yüz milisaniye daha açık tutabilir; kilitliyse kısa aralıklarla yeniden denenir.</summary>
    private static void TryDelete(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { File.Delete(path); return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 10 || !File.Exists(path)) return;
                Thread.Sleep(200);
            }
        }
    }

    private static IEnumerable<string> ExcludeArgs(ArchiveRequest req) => req.Excludes.Select(x => "-xr!" + x);

    /// <summary>7-Zip çıkış kodları: 0 başarılı, 1 uyarı (kilitli/eksik dosya), 2+ hata.</summary>
    private static bool Check(int code, string tool, string output)
    {
        if (IsSessionEnding(code)) throw new SessionEndingException();
        // Windows'un süreci sonlandırdığı kodlar negatiftir; 0 ve 1 dışındaki her kod hatadır.
        if (code is not (0 or 1)) throw new IOException($"{tool} hata verdi (kod {code}): {LastLines(output)}");
        return code == 1;
    }

    /// <summary>
    /// Oturum kapatılırken ya da bilgisayar kapanırken Windows alt süreçleri bu kodlarla sonlandırır
    /// (0x40010004), yeni süreç başlatmayı da reddeder (0xC0000142). Bu bir yedekleme hatası değildir.
    /// </summary>
    public static bool IsSessionEnding(int code) => unchecked((uint)code) is 0x40010004 or 0xC0000142 or 0xC000013A;

    private static string LastLines(string text) =>
        string.Join(" | ", text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(4));

    private static async Task<bool> SevenZipAsync(FormatDef f, ArchiveRequest req, string list, string output, int rung, Action<string>? log, CancellationToken ct, Action<int>? percent)
    {
        var args = new List<string> { "a", "-t" + f.SevenZipType, "-bsp1" };
        args.AddRange(Common);
        if (f.Level) args.Add("-mx=" + LevelOf(f, req));
        args.AddRange(CompressionArgs(f, rung, req.LowImpact));
        if (req.Password != null)
        {
            args.Add("-p" + req.Password);
            if (f.Key == "7z") args.Add("-mhe=on");
            if (f.Key == "zip") args.Add("-mem=AES256");
        }
        args.AddRange(ExcludeArgs(req));
        args.Add(output);
        args.Add("@" + list);
        var (code, text) = await Proc.RunAsync(SevenZ, args, null, ct, percent, priority: Priority);
        var real = ReportWarnings(code, text, log);
        return Check(code, "7-Zip", text) && real;
    }

    /// <summary>
    /// 7-Zip'in okuyamadığı (kilitli, erişim izni olmayan, silinmiş) dosyalar. Çıktının sonundaki
    /// "WARNINGS for files" bölümlerinde "yol : neden" biçiminde sıralanır.
    /// </summary>
    public static List<string> UnreadFiles(string output)
    {
        var files = new List<string>();
        var inside = false;
        foreach (var line in output.Split('\n', StringSplitOptions.TrimEntries))
        {
            if (line.Contains("WARNINGS for files", StringComparison.OrdinalIgnoreCase)) { inside = true; continue; }
            if (!inside || line.Length == 0) continue;
            if (line.StartsWith("---", StringComparison.Ordinal) || line.StartsWith("Scan WARNINGS:", StringComparison.OrdinalIgnoreCase) || line.StartsWith("WARNINGS:", StringComparison.OrdinalIgnoreCase)) { inside = false; continue; }
            if (line.Contains(" : ", StringComparison.Ordinal) && !files.Contains(line)) files.Add(line);
        }
        return files;
    }

    /// <summary>
    /// Backup360'ın çalışırken kendi tuttuğu kilit ve canlı durum dosyaları. Yedeklenen klasör uygulamanın
    /// kendisini de içeriyorsa bunlar her zaman kilitlidir; yedeğin eksik olduğu anlamına gelmez.
    /// </summary>
    public static bool IsOwnTransient(string unreadLine)
    {
        var cut = unreadLine.LastIndexOf(" : ", StringComparison.Ordinal);
        var path = cut > 0 ? unreadLine[..cut] : unreadLine;
        var data = Path.TrimEndingDirectorySeparator(AppPaths.DataDir);
        return new[] { "locks", "live" }.Any(d => path.StartsWith(Path.Combine(data, d) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }

    private static string PathOf(string unreadLine)
    {
        var cut = unreadLine.LastIndexOf(" : ", StringComparison.Ordinal);
        return cut > 0 ? unreadLine[..cut] : unreadLine;
    }

    /// <summary>
    /// Tarama ile sıkıştırma arasında silinen dosya (derleme çıktısı, geçici dosya). Artık var olmayan dosya
    /// yedeğin eksiği değildir. Sürücünün kendisi erişilemezse dosya "silinmiş" sayılmaz.
    /// </summary>
    public static bool IsGone(string unreadLine)
    {
        try
        {
            var path = PathOf(unreadLine);
            if (!Path.IsPathFullyQualified(path)) return false;
            var parent = Path.GetDirectoryName(path);
            while (parent != null && !Directory.Exists(parent)) parent = Path.GetDirectoryName(parent);
            return parent != null && !File.Exists(path) && !Directory.Exists(path);
        }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException) { return false; }
    }

    /// <summary>
    /// Yuva (socket) gibi içeriği olmayan özel dosyalar: bağlantı noktası olarak işaretli, sıfır boyutlu
    /// dosyalardır ve hiçbir zaman okunamaz. Yedekte bulunmamaları eksik değildir.
    /// </summary>
    public static bool IsSpecialFile(string unreadLine)
    {
        try
        {
            var file = new FileInfo(PathOf(unreadLine));
            return file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint) && file.Length == 0;
        }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Okunamayan dosyaları günlüğe yazar. Gerçek bir eksik varsa true döner.</summary>
    private static bool ReportWarnings(int code, string text, Action<string>? log)
    {
        if (code != 1) return false;
        var all = UnreadFiles(text);
        var gone = all.Where(IsGone).ToList();
        var skipped = all.Where(f => !IsOwnTransient(f) && !gone.Contains(f) && !IsSpecialFile(f)).ToList();
        if (gone.Count > 0) log?.Invoke($"  not: {gone.Count} dosya sıkıştırma sırasında kaynaktan silindi, atlandı (ör. {PathOf(gone[0])})");
        if (all.Count > 0 && skipped.Count == 0) return false;
        if (log == null) return true;
        foreach (var file in skipped.Take(50)) log("  uyarı: yedeklenemedi: " + file);
        if (skipped.Count > 50) log($"  uyarı: {skipped.Count - 50} dosya daha yedeklenemedi; tam liste için kaynağı kontrol edin.");
        if (skipped.Count > 0) return true;
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                     .Where(l => l.Contains("WARNING", StringComparison.OrdinalIgnoreCase) || l.Contains("cannot", StringComparison.OrdinalIgnoreCase)).Take(20))
            log("  uyarı: " + line);        return true;
    }

    /// <summary>Tar akışını geçici dosya yazmadan doğrudan sıkıştırıcıya aktarır.</summary>
    private static async Task<bool> TarPipeAsync(ArchiveRequest req, string list, Func<Stream, Task> consume, CancellationToken ct, Action<int>? percent)
    {
        var args = new List<string> { "a", "-ttar", "-so", "-bsp2" };
        args.AddRange(Common);
        args.AddRange(ExcludeArgs(req));
        args.Add("dummy.tar");
        args.Add("@" + list);

        using var tar = Proc.Start(SevenZ, args, priority: Priority);
        using var reg = ct.Register(() => Proc.TryKill(tar));
        var messages = new StringBuilder();
        var stderr = Proc.PumpAsync(tar.StandardError, messages, null, percent);
        try
        {
            await consume(tar.StandardOutput.BaseStream);
        }
        catch
        {
            Proc.TryKill(tar);
            throw;
        }
        await tar.WaitForExitAsync(CancellationToken.None);
        await stderr;
        ct.ThrowIfCancellationRequested();
        return Check(tar.ExitCode, "7-Zip (tar)", messages.ToString());
    }

    private static async Task CompressWith7zAsync(FormatDef f, ArchiveRequest req, string output, Stream source, int rung, CancellationToken ct)
    {
        var args = new List<string> { "a", "-t" + f.SevenZipType, "-bd", "-si" + Path.GetFileNameWithoutExtension(output) };
        args.AddRange(Common);
        args.Add("-mx=" + LevelOf(f, req));
        args.AddRange(CompressionArgs(f, rung, req.LowImpact));
        args.Add(output);

        using var p = Proc.Start(SevenZ, args, pipeIn: true, priority: Priority);
        using var reg = ct.Register(() => Proc.TryKill(p));
        var stdout = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = p.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await source.CopyToAsync(p.StandardInput.BaseStream, 1 << 20, ct);
            p.StandardInput.Close();
        }
        catch (IOException)
        {
            // Sıkıştırıcı erken kapandıysa asıl neden aşağıdaki çıkış kodundadır.
        }
        catch
        {
            // İptal: sıkıştırıcı kapanmadan dönülürse yarım arşiv hâlâ açıktır ve silinemez, geçici klasörde kalırdı.
            Proc.TryKill(p);
            await p.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        await p.WaitForExitAsync(CancellationToken.None);
        ct.ThrowIfCancellationRequested();
        if (p.ExitCode != 0) throw new IOException($"7-Zip ({f.Key}) hata verdi (kod {p.ExitCode}): {LastLines(await stdout + await stderr)}");
    }

    public static int ZstdWorkers(ArchiveRequest req)
    {
        if (req.Level >= 9 && !req.Stored) return 1;
        var cap = Cap(req.LowImpact ? LowImpactThreads : 0);
        return Math.Min(4, cap > 0 ? cap : CpuLimit.MachineCores);
    }

    private static async Task CompressZstdAsync(ArchiveRequest req, string output, Stream source, CancellationToken ct)
    {
        await using var file = File.Create(output);
        // En yüksek seviyede zstd'nin "ultra" düzeyi (22) kullanılır.
        await using var zstd = new CompressionStream(file, req.Stored ? 1 : req.Level >= 9 ? 22 : req.Level * 2 + 1);
        zstd.SetParameter(ZSTD_cParameter.ZSTD_c_checksumFlag, 1);
        // En yüksek seviyenin penceresi çok büyüktür: ölçümde çok çekirdek onu hızlandırmadı, belleği artırdı. Daha düşük
        // seviyelerde 4 çekirdek aynı boyutta yaklaşık iki kat hızlıdır.
        if (ZstdWorkers(req) is > 1 and var workers) zstd.SetParameter(ZSTD_cParameter.ZSTD_c_nbWorkers, workers);
        await source.CopyToAsync(zstd, 1 << 20, ct);
    }

    private static async Task<bool> RarAsync(ArchiveRequest req, string list, string output, Action<string>? log, CancellationToken ct)
    {
        var args = new List<string> { "a", "-r", "-ep1", "-idq", "-y", "-dh", "-scfl", "-m" + (req.Stored ? 0 : Math.Clamp((req.Level + 1) / 2, 1, 5)) };
        if (CpuLimit.Cores is > 0 and var cores) args.Add("-mt" + cores);
        if (req.Password != null) args.Add("-hp" + req.Password);
        args.AddRange(req.Excludes.Select(x => "-x" + x));
        args.Add(output);
        args.Add("@" + list);
        var (code, text) = await Proc.RunAsync(Tools.Require(Tools.Rar(), "WinRAR"), args, null, ct, priority: Priority);
        if (code == 1) log?.Invoke("  uyarı: WinRAR bazı dosyaları alamadı: " + LastLines(text));
        if (code >= 2) throw new IOException($"WinRAR hata verdi (kod {code}): {LastLines(text)}");
        return code == 1;
    }

    /// <summary>Arşivi seçilen klasöre açar.</summary>
    public static async Task ExtractAsync(FormatDef f, string path, string destination, string? password, CancellationToken ct, Action<int>? percent = null)
    {
        Directory.CreateDirectory(destination);
        if (f.Engine == Engine.Raw)
        {
            await Task.Run(() => File.Move(path, Path.Combine(destination, Path.GetFileName(path))), ct);
            return;
        }
        if (f.Engine == Engine.TarZstd)
        {
            await Task.Run(() =>
            {
                using var heavy = CpuLimit.HeavyThread();
                using var file = File.OpenRead(path);
                using var zstd = new DecompressionStream(file);
                TarFile.ExtractToDirectory(zstd, destination, overwriteFiles: false);
            }, ct);
            return;
        }
        if (f.Engine == Engine.Rar)
        {
            var (rarCode, rarText) = await Proc.RunAsync(Tools.Require(Tools.Rar(), "WinRAR"), new[] { "x", "-idq", "-y", password != null ? "-p" + password : "-p-", path, destination + "\\" }, null, ct, priority: Priority);
            if (rarCode != 0) throw new IOException($"Arşiv açılamadı (kod {rarCode}): {LastLines(rarText)}");
            return;
        }

        async Task Open(string archive)
        {
            var args = new List<string> { "x", "-y", "-bsp1", "-sccUTF-8", "-o" + destination };
            if (password != null && archive == path) args.Add("-p" + password);
            args.AddRange(VerifyArgs(false));
            args.Add(archive);
            var (code, text) = await Proc.RunAsync(SevenZ, args, null, ct, percent, priority: Priority);
            if (code != 0) throw new IOException($"Arşiv açılamadı (kod {code}): {LastLines(text)}");
        }

        await Open(path);
        if (f.Engine != Engine.TarThen7z) return;
        foreach (var inner in Directory.GetFiles(destination, "*.tar"))
        {
            await Open(inner);
            File.Delete(inner);
        }
    }

    /// <summary>Arşivin baştan sona okunabildiğini doğrular; bozuk arşiv buluta gönderilmez.</summary>
    public static async Task VerifyAsync(FormatDef f, string path, string? password, CancellationToken ct, Action<int>? percent = null, bool lowImpact = false)
    {
        switch (f.Engine)
        {
            case Engine.Raw:
                VerifySqlHeader(path);
                return;
            case Engine.TarZstd:
                await Task.Run(() => VerifyZstd(path, ct), ct);
                return;
            case Engine.Rar:
            {
                var args = new List<string> { "t", "-idq" };
                if (CpuLimit.Cores is > 0 and var cores) args.Add("-mt" + cores);
                args.Add(password != null ? "-p" + password : "-p-");
                args.Add(path);
                var (code, text) = await Proc.RunAsync(Tools.Require(Tools.Rar(), "WinRAR"), args, null, ct, priority: Priority);
                if (IsSessionEnding(code)) throw new SessionEndingException();
                if (code != 0) throw new IOException($"Arşiv doğrulanamadı (kod {code}): {LastLines(text)}");
                return;
            }
            default:
            {
                var args = new List<string> { "t", "-bsp1", "-sccUTF-8" };
                args.AddRange(VerifyArgs(lowImpact));
                if (password != null) args.Add("-p" + password);
                args.Add(path);
                var (code, text) = await Proc.RunAsync(SevenZ, args, null, ct, percent, priority: Priority);
                // Bilgisayar kapanırken kesilen doğrulama, yedeğin bozuk olduğunu göstermez.
                if (IsSessionEnding(code)) throw new SessionEndingException();
                if (code != 0) throw new IOException($"Arşiv doğrulanamadı (kod {code}): {LastLines(text)}");
                return;
            }
        }
    }

    /// <summary>
    /// Arşivlenmemiş SQL Server yedeği. İçeriği SQL Server alırken CHECKSUM ve RESTORE VERIFYONLY ile doğrulamıştır, sonrasını
    /// parmak izi korur; burada dosyanın gerçekten bir SQL Server yedeği olduğuna bakılır.
    /// </summary>
    private static void VerifySqlHeader(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var head = new byte[8];
        var read = file.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        var text = Encoding.ASCII.GetString(head, 0, read);
        if (text != "MSSQLBAK" && !text.StartsWith("TAPE", StringComparison.Ordinal)) throw new IOException("Dosya bir SQL Server yedeği değil ya da başı bozulmuş.");
    }

    private static void VerifyZstd(string path, CancellationToken ct)
    {
        using var heavy = CpuLimit.HeavyThread();
        using var file = File.OpenRead(path);
        using var zstd = new DecompressionStream(file);
        using var tar = new TarReader(zstd);
        while (tar.GetNextEntry(copyData: false) is { } entry)
        {
            ct.ThrowIfCancellationRequested();
            entry.DataStream?.CopyTo(Stream.Null);
        }
        // Sağlama toplamı akışın en sonunda: okunmazsa bozulma fark edilmez.
        zstd.CopyTo(Stream.Null);
    }
}

/// <summary>Oturum kapanırken yarıda kalan çalışma. İptal gibi yayılır ama kullanıcı iptali değildir.</summary>
public sealed class SessionEndingException() : OperationCanceledException("Oturum kapanıyor.");
