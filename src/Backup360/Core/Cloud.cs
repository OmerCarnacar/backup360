using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace Backup360.Core;

public sealed record Target(string Name, string Type)
{
    public string TypeLabel => Type switch
    {
        "drive" => "Google Drive",
        "onedrive" => "OneDrive",
        "dropbox" => "Dropbox",
        "alias" or "local" => "Yerel / ağ klasörü",
        "s3" => "S3 uyumlu depolama",
        "sftp" => "SFTP",
        "ftp" => "FTP",
        "webdav" => "WebDAV",
        "smb" => "SMB ağ paylaşımı",
        _ => Type,
    };
}

/// <summary>Hedef tanımı. Auth: browser (tarayıcı), token (token/anahtar), password (şifre), none.</summary>
public sealed class TargetDefinition
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "drive";
    public string Auth { get; set; } = "browser";
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";
    public string Token { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; }
    public string Url { get; set; } = "";
    public string User { get; set; } = "";
    public string Password { get; set; } = "";
    public bool Tls { get; set; }
    public bool FullAccess { get; set; }
    public string AccessKey { get; set; } = "";
    public string SecretKey { get; set; } = "";
    public string Endpoint { get; set; } = "";
    public string Region { get; set; } = "";
    /// <summary>Klasör hedefinde klasör yolu, S3'te bucket, SMB'de paylaşım adı.</summary>
    public string Path { get; set; } = "";
    /// <summary>S3: 0'dan büyükse her yedek bu kadar gün değiştirilemez ve silinemez (Object Lock).</summary>
    public int LockDays { get; set; }
    /// <summary>GOVERNANCE: özel izni olan yönetici kilidi kaldırabilir · COMPLIANCE: süre dolana kadar hiç kimse silemez.</summary>
    public string LockMode { get; set; } = LockGovernance;
    /// <summary>
    /// SFTP sunucu anahtarının ya da FTPS sertifikasının SHA256 parmak izi. İlk bağlantıda kaydedilir; sonra farklı bir
    /// kimlik gelirse bağlantı reddedilir (araya giren biri parolayı alamaz). Boşsa bir sonraki bağlantıda kaydedilir.
    /// </summary>
    public string Pin { get; set; } = "";

    public const string LockGovernance = "GOVERNANCE", LockCompliance = "COMPLIANCE";
    public const int MaxLockDays = 3650;

    public void Validate()
    {
        void Need(string value, string label) { if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException($"{label} boş olamaz."); }
        Need(Name, "Hedef adı");
        switch (Type)
        {
            case "drive":
                // Bulut hesaplarına yalnızca kullanıcının kendi uygulama kimliğiyle bağlanılır; paylaşılan kimlik kullanılmaz.
                if (string.IsNullOrWhiteSpace(ClientId) && !GoogleClient.HasBuiltIn)
                    throw new ArgumentException("Google Drive için Client ID gerekli. Paylaşılan ortak kimlik kullanılmaz.");
                if (!string.IsNullOrWhiteSpace(ClientId) != !string.IsNullOrWhiteSpace(ClientSecret))
                    throw new ArgumentException("Client ID ve Client Secret birlikte girilmelidir.");
                break;
            case "onedrive": Need(ClientId, "Client ID"); break;
            case "dropbox": Need(ClientId, "App key"); break;
            case "s3":
                Need(AccessKey, "Access Key"); Need(SecretKey, "Secret Key"); Need(Path, "Bucket");
                if (LockDays is < 0 or > MaxLockDays) throw new ArgumentException($"Değiştirilemezlik süresi 0 ile {MaxLockDays} gün arasında olmalıdır.");
                if (LockMode is not (LockGovernance or LockCompliance)) throw new ArgumentException("Kilit türü GOVERNANCE ya da COMPLIANCE olmalıdır.");
                break;
            case "sftp" or "ftp": Need(Host, "Sunucu"); Need(User, "Kullanıcı"); Need(Password, "Şifre"); break;
            case "smb": Need(Host, "Sunucu"); Need(Path, "Paylaşım adı"); Need(User, "Kullanıcı"); Need(Password, "Şifre"); break;
            case "webdav":
                Need(Url, "Adres");
                if (Auth == "password") { Need(User, "Kullanıcı"); Need(Password, "Şifre"); }
                break;
            case "alias": Need(Path, "Klasör"); break;
        }
        if (Auth == "token" && Type is "drive" or "onedrive" or "dropbox" or "webdav") Need(Token, "Token");
    }
}

public sealed record TransferStats(long Bytes, long Total, double Speed, long Eta, int Files, int FilesTotal, string? Current, int? CurrentPercent, string[] Active);

/// <summary>
/// Bulut ve klasör hedeflerine erişim. Her hedefe doğrudan kendi API'si veya protokolüyle bağlanılır;
/// araya başka bir program girmez.
/// </summary>
public static class Cloud
{
    public const string LockNotEnabled = "Bucket'ta Object Lock (değiştirilemez yedek) açık değil. Sağlayıcının panelinde Object Lock açık yeni bir bucket oluşturun ya da hedefte değiştirilemezlik süresini 0 yapın.";

    /// <summary>Sağlayıcı hatalarını kullanıcının ne yapacağını söyleyen metne çevirir.</summary>
    public static string Explain(string text)
    {
        bool Has(string part) => text.Contains(part, StringComparison.OrdinalIgnoreCase);
        if (Has("accessNotConfigured") || Has("has not been used in project") || Has("SERVICE_DISABLED"))
            return "Google projenizde Drive API etkin değil. Hedef tanımlama ekranındaki \"Drive API'yi etkinleştir\" düğmesiyle açın, birkaç dakika sonra yeniden deneyin.";
        if (Has("rateLimitExceeded") || Has("RATE_LIMIT_EXCEEDED"))
            return "Google istek sınırına ulaşıldı. Birkaç dakika sonra yeniden deneyin.";
        if (Has("storageQuotaExceeded") || Has("insufficient_space") || Has("quotaLimitReached"))
            return "Hedefin depolama alanı dolu.";
        if (Has("invalid_grant") || Has("invalid_client") || Has("expired_access_token") || Has("InvalidAuthenticationToken"))
            return "Hesap oturumu geçersiz. Hedefi kaldırıp yeniden tanımlayın.";
        if (Has("ObjectLockConfigurationNotFound") || Has("missing Object Lock") || Has("Object Lock configuration"))
            return LockNotEnabled;
        if (Has("redirect_uri_mismatch"))
            return $"Yönlendirme adresi uygulama kaydınızdakiyle eşleşmiyor. Kayda {OAuth.FixedRedirect} adresini ekleyin.";
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(3);
        return Web.Trim(string.Join(" | ", lines), 500);
    }

    public static Task<List<Target>> ListTargetsAsync(CancellationToken ct = default) => Task.FromResult(TargetStore.List());

    public static string CleanTargetName(string name)
    {
        var map = name.Trim().Replace('ı', 'i').Replace('İ', 'I').Replace('ş', 's').Replace('Ş', 'S').Replace('ğ', 'g').Replace('Ğ', 'G')
            .Replace('ü', 'u').Replace('Ü', 'U').Replace('ö', 'o').Replace('Ö', 'O').Replace('ç', 'c').Replace('Ç', 'C');
        var cleaned = Regex.Replace(map, "[^A-Za-z0-9_-]", "_").Trim('_', '-');
        // Tek harfli ad sürücü harfiyle (C:) karışır.
        if (cleaned.Length < 2) throw new ArgumentException("Hedef adı en az iki harf veya rakam içermelidir.");
        return cleaned;
    }

    public static bool UsesAccount(string type) => type is "drive" or "onedrive" or "dropbox";

    /// <summary>Tarayıcıda hesap onayı alır ve token'ı JSON olarak döndürür.</summary>
    public static async Task<string> AuthorizeAsync(TargetDefinition d, Action<string> open, CancellationToken ct) =>
        (await OAuth.AuthorizeAsync(OAuth.AppFor(d), open, ct)).ToJson();

    /// <summary>
    /// Hedefi tanımlar. Tarayıcı ile girişte onay sayfasının adresi <paramref name="log"/> ile bildirilir.
    /// Google Drive'da varsayılan drive.file kapsamıdır: uygulama yalnızca kendi yüklediği dosyaları görür.
    /// </summary>
    public static async Task CreateTargetAsync(TargetDefinition d, CancellationToken ct, Action<string>? log = null)
    {
        d.Validate();
        d.Name = CleanTargetName(d.Name);
        if (TargetStore.Exists(d.Name)) throw new ArgumentException($"Bu adda bir hedef zaten var: {d.Name}");
        if (UsesAccount(d.Type))
        {
            if (d.Auth == "browser") d.Token = await AuthorizeAsync(d, url => log?.Invoke(url), ct);
            else d.Token = OAuthToken.Parse(d.Token).ToJson();
        }
        TargetStore.Save(d);
    }

    public static Task RemoveTargetAsync(string name, CancellationToken ct = default)
    {
        TargetStore.Delete(name);
        return Task.CompletedTask;
    }

    /// <summary>İşin hedef listesindeki tam yol (D:\Yedek, \\nas\paylasim), buluta göndermeden yapılan yerel yedeğin klasörüdür.</summary>
    public static bool IsLocalPath(string target) => target.Length > 2 && Path.IsPathFullyQualified(target);

    public static bool TargetExists(string target) => IsLocalPath(target) || TargetStore.Exists(target);

    public static string TargetLabel(string target) => IsLocalPath(target) ? "Yerel: " + target : target;

    public static Remote Open(string target)
    {
        if (IsLocalPath(target)) return new LocalRemote(target);
        var d = TargetStore.Load(target) ?? throw new IOException("hedef tanımlı değil.");
        return d.Type switch
        {
            "alias" or "local" => new LocalRemote(d.Path),
            "smb" => LocalRemote.Smb(d),
            "drive" => new DriveRemote(new ApiClient(new TokenSource(d)), d.Name),
            "onedrive" => new GraphRemote(new ApiClient(new TokenSource(d))),
            "dropbox" => new DropboxRemote(new ApiClient(new TokenSource(d))),
            "s3" => new S3Remote(d),
            "sftp" => new SftpRemote(d),
            "ftp" => new FtpRemote(d),
            "webdav" => new WebDavRemote(d),
            _ => throw new IOException($"desteklenmeyen hedef türü: {d.Type}"),
        };
    }

    private static bool Wrap(Exception e) => e is not (OperationCanceledException or RemoteException or ArgumentException);

    private static async Task<T> UseAsync<T>(string target, Func<Remote, Task<T>> work, CancellationToken ct)
    {
        Remote remote;
        try { remote = Open(target); }
        catch (Exception e) when (Wrap(e)) { throw new RemoteException($"{target}: {Explain(e.Message)}", e); }
        try { return await work(remote); }
        catch (Exception e) when (Wrap(e))
        {
            ct.ThrowIfCancellationRequested();
            throw new RemoteException($"{target}: {Explain(e.Message)}", e);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            // Kullanıcı durdurmadı: ağ katmanının zaman aşımıdır, "iptal edildi" diye kaydedilmemeli.
            throw new RemoteException($"{target}: Bağlantı yanıt vermedi (zaman aşımı).", e);
        }
        finally
        {
            try { await remote.DisposeAsync(); } catch (Exception e) when (e is not OutOfMemoryException) { }
        }
    }

    private static bool Permanent(Exception e) =>
        e is UnauthorizedAccessException or FileNotFoundException or ArgumentException ||
        (e is IOException && (e.HResult & 0xFFFF) is 0x70 or 0x27) ||   // disk dolu: beklemekle açılmaz
        new[] { "invalid_grant", "invalid_client", "storageQuotaExceeded", "accessNotConfigured", "HTTP 401", "kabul edilmedi" }.Any(k => e.Message.Contains(k, StringComparison.OrdinalIgnoreCase));

    /// <summary>Tek tek dosya aktarımında kısa beklenir: binlerce dosyada uzun beklemeler toplanır.</summary>
    private static readonly int[] FileWaits = { 2, 4 };

    /// <summary>Yedek arşivinde daha sabırlı beklenir: ağın ya da paylaşımın birkaç dakikalık kesintisi gecelik yedeği düşürmesin.</summary>
    private static readonly int[] ArchiveWaits = { 5, 30, 120 };

    private static async Task RetryAsync(Func<Task> work, CancellationToken ct, int[]? waits = null, Action<string>? note = null)
    {
        waits ??= FileWaits;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await work();
                return;
            }
            // İptal isteği yokken gelen iptal hatası gerçekte bir zaman aşımıdır.
            catch (Exception e) when (!ct.IsCancellationRequested && attempt < waits.Length && !Permanent(e))
            {
                note?.Invoke($"  not: gönderim yarıda kaldı, {waits[attempt]} saniye sonra yeniden denenecek ({attempt + 1}/{waits.Length}): {Explain(e.Message)}");
                await Task.Delay(BackupRunner.RetryPause(waits[attempt]), ct);
            }
        }
    }

    // ---- aktarım ölçümü

    /// <summary>Birden çok dosyanın ilerlemesini tek hız, kalan süre ve yüzde olarak toplar.</summary>
    private sealed class Meter(Action<TransferStats>? sink)
    {
        private readonly object _gate = new();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Dictionary<string, (long Done, long Size)> _active = new();
        private readonly Queue<(long Time, long Bytes)> _samples = new();
        private long _finished, _published = -1000;
        private int _files;
        public long Total { get; init; }
        public int FilesTotal { get; init; }
        public long Bytes { get { lock (_gate) return _finished; } }

        public Action<long> Track(string name, long size)
        {
            lock (_gate) _active[name] = (0, size);
            return done =>
            {
                lock (_gate) _active[name] = (done, size);
                Publish(false);
            };
        }

        public void Done(string name, long size)
        {
            lock (_gate)
            {
                _active.Remove(name);
                _finished += size;
                _files++;
            }
            Publish(true);
        }

        public void Drop(string name)
        {
            lock (_gate) _active.Remove(name);
        }

        public void Publish(bool force)
        {
            if (sink == null) return;
            TransferStats stats;
            lock (_gate)
            {
                var now = _clock.ElapsedMilliseconds;
                if (!force && now - _published < 400) return;
                _published = now;
                var bytes = Math.Min(Total, _finished + _active.Values.Sum(a => Math.Min(a.Done, a.Size)));
                _samples.Enqueue((now, bytes));
                while (_samples.Count > 2 && now - _samples.Peek().Time > 8000) _samples.Dequeue();
                var (firstTime, firstBytes) = _samples.Peek();
                var speed = now > firstTime ? (bytes - firstBytes) * 1000.0 / (now - firstTime) : 0;
                var eta = bytes >= Total ? 0 : speed > 0 ? (long)((Total - bytes) / speed) : -1;
                var active = _active.Select(a => $"{(a.Value.Size > 0 ? "%" + a.Value.Done * 100 / a.Value.Size : ""),5}  {a.Key}").ToArray();
                var current = _active.Count > 0 ? _active.First() : default;
                stats = new TransferStats(bytes, Total, Math.Max(0, speed), eta, _files, FilesTotal, current.Key,
                    current.Key != null && current.Value.Size > 0 ? (int)(current.Value.Done * 100 / current.Value.Size) : null, active);
            }
            sink(stats);
        }
    }

    // ---- kaynaklar

    private sealed record SourceFile(string Rel, long Size, DateTime Modified, string? Local);

    private interface ISource : IAsyncDisposable
    {
        bool Single { get; }
        Task<List<SourceFile>> FilesAsync(CancellationToken ct);
        Task<string> FetchAsync(SourceFile file, CancellationToken ct);
        void Release(string local);
    }

    private sealed class LocalSource(string path) : ISource
    {
        public bool Single { get; } = File.Exists(path);

        public Task<List<SourceFile>> FilesAsync(CancellationToken ct) => Task.Run(() =>
        {
            var list = new List<SourceFile>();
            if (Single)
            {
                var file = new FileInfo(path);
                list.Add(new SourceFile(file.Name, file.Length, file.LastWriteTimeUtc, file.FullName));
                return list;
            }
            var root = new DirectoryInfo(path);
            // Kaynak okunamıyorsa boş liste dönmek, hedefteki her şeyin "fazla" sayılıp kaldırılmasına yol açardı.
            if (!root.Exists) throw new DirectoryNotFoundException("Kaynak klasör bulunamadı: " + path);
            Walk(root, "", list, WorkFolder.WorkRoot, ct);
            return list;
        }, ct);

        private static void Walk(DirectoryInfo dir, string prefix, List<SourceFile> list, string? workRoot, CancellationToken ct)
        {
            // Uygulamanın kendi çalışma klasörü yedek değildir; içindeki yarım dosyalar gönderilmez.
            if (workRoot != null && string.Equals(Path.TrimEndingDirectorySeparator(dir.FullName), workRoot, StringComparison.OrdinalIgnoreCase)) return;
            ct.ThrowIfCancellationRequested();
            FileSystemInfo[] entries;
            try { entries = dir.GetFileSystemInfos(); }
            catch (Exception e) when (prefix.Length > 0 && e is UnauthorizedAccessException or IOException) { return; }
            foreach (var entry in entries)
            {
                // Bir yedek işinin o an yazdığı ya da karşılaştırdığı kopya henüz yedek değildir.
                if (entry is FileInfo half && half.Name.EndsWith(Web.Partial, StringComparison.OrdinalIgnoreCase)) continue;
                if (entry is FileInfo file) list.Add(new SourceFile(prefix + file.Name, file.Length, file.LastWriteTimeUtc, file.FullName));
                // Bağlantı noktaları (junction) izlenmez; sonsuz döngüye girebilir.
                else if (entry is DirectoryInfo sub && !sub.Attributes.HasFlag(FileAttributes.ReparsePoint)) Walk(sub, prefix + sub.Name + "/", list, workRoot, ct);
            }
        }

        public Task<string> FetchAsync(SourceFile file, CancellationToken ct) => Task.FromResult(file.Local!);
        public void Release(string local) { }
        public ValueTask DisposeAsync() => default;
    }

    /// <summary>Başka bir hedefteki klasör: dosyalar geçici klasöre indirilip oradan gönderilir.</summary>
    private sealed class RemoteSource(Remote remote, string path) : ISource
    {
        private readonly string _temp = WorkFolder.CreateWork();
        public bool Single => false;

        public async Task<List<SourceFile>> FilesAsync(CancellationToken ct) =>
            (await remote.ListTreeAsync(path, false, ct)).Where(i => !i.IsDir).Select(i => new SourceFile(i.Path, i.Size, i.Modified ?? DateTime.MinValue, null)).ToList();

        public async Task<string> FetchAsync(SourceFile file, CancellationToken ct)
        {
            var local = System.IO.Path.Combine(_temp, Guid.NewGuid().ToString("N"));
            await remote.DownloadAsync(Remote.Join(path, file.Rel), local, null, ct);
            if (file.Modified.Year > 1980) File.SetLastWriteTimeUtc(local, file.Modified);
            return local;
        }

        public void Release(string local)
        {
            try { File.Delete(local); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        public async ValueTask DisposeAsync()
        {
            Paths.TryDeleteTree(_temp);
            await remote.DisposeAsync();
        }
    }

    /// <summary>"hedef:klasör" biçimindeki kaynağı ayırır. Sürücü harfleri (C:) hedef sayılmaz.</summary>
    private static bool IsRemoteSource(string source, out string target, out string path)
    {
        var cut = source.IndexOf(':');
        (target, path) = cut >= 2 ? (source[..cut], source[(cut + 1)..]) : ("", "");
        return cut >= 2 && TargetStore.Exists(target);
    }

    private static ISource OpenSource(string source)
    {
        if (IsRemoteSource(source, out var target, out var path)) return new RemoteSource(Open(target), path);
        if (!File.Exists(source) && !Directory.Exists(source)) throw new DirectoryNotFoundException("Kaynak bulunamadı: " + source);
        return new LocalSource(source);
    }

    /// <summary>Desen dosya ya da klasör adına uyuyorsa o öğe aktarılmaz (7-Zip'in -xr! kuralıyla aynı).</summary>
    public static Func<string, bool> Excluder(IEnumerable<string> patterns)
    {
        var rules = patterns.Select(p => Remote.Clean(p)).Where(p => p.Length > 0)
            .Select(p => p.EndsWith("/**", StringComparison.Ordinal) ? p[..^3] : p.EndsWith("/*", StringComparison.Ordinal) ? p[..^2] : p)
            .Select(p => new Regex("^" + Regex.Escape(p).Replace("\\*\\*", ".*").Replace("\\*", "[^/]*").Replace("\\?", "[^/]") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            .ToList();
        if (rules.Count == 0) return _ => false;
        return rel =>
        {
            var parts = rel.Split('/');
            return rules.Any(r => r.IsMatch(rel) || parts.Any(r.IsMatch));
        };
    }

    /// <summary>
    /// Zamanı koruyan hedefte boyut ve zaman eşitse dosya aynıdır. Korumayan hedefte (S3, WebDAV)
    /// hedefteki zaman yükleme anıdır: kaynak ondan sonra değişmediyse aynıdır.
    /// </summary>
    private static bool Same(SourceFile source, RemoteItem remote, bool sizeOnly, bool keepsModTime)
    {
        if (source.Size != remote.Size) return false;
        if (sizeOnly || remote.Modified is not { } there || source.Modified.Year <= 1980) return true;
        return keepsModTime ? Math.Abs((source.Modified - there).TotalSeconds) <= 2 : source.Modified <= there.AddSeconds(2);
    }

    private static async Task<Dictionary<string, RemoteItem>> RemoteFilesAsync(Remote remote, string dest, ISource source, List<SourceFile> files, CancellationToken ct)
    {
        var map = new Dictionary<string, RemoteItem>(StringComparer.OrdinalIgnoreCase);
        if (source.Single)
        {
            if (await remote.StatAsync(dest, false, ct) is { IsDir: false } item) map[files[0].Rel] = item;
        }
        else foreach (var item in await remote.ListTreeAsync(dest, false, ct))
            if (!item.IsDir) map[item.Path] = item;
        return map;
    }

    /// <summary>
    /// Yalnızca yeni ve değişmiş dosyaları gönderir. <paramref name="backupDir"/> verilmişse üzerine
    /// yazılacak ve kaynaktan kalkmış dosyalar silinmez, oraya taşınır.
    /// </summary>
    /// <summary>
    /// Eşitlemede seçim ve sıranın tutulduğu ad: tarih damgası ("_20261221-010000") ve tarih klasörü ("2026-12-21/")
    /// çıkarılır. Günlük yedeğin adı her gün değişir; seçim ve sıra ertesi günün dosyası için de geçerli kalır.
    /// </summary>
    public static string OrderKey(string rel)
    {
        var key = Regex.Replace(rel.Replace('\\', '/'), @"_\d{8}-\d{6}(?=\.[^./]+$)", "", RegexOptions.CultureInvariant);
        return Regex.Replace(key, @"(^|/)\d{4}-\d{2}-\d{2}(?=/)", "$1", RegexOptions.CultureInvariant).Replace("//", "/").TrimStart('/');
    }

    private static readonly Regex SqlKey = new(@"^(?<stem>.+_(?:FULL|DIFF|LOG))\.(?<ext>[A-Za-z0-9.]+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Kayıtlı seçimde dosyanın adı. SQL yedeği arşivden (.7z) arşivsize (.bak) ya da tersine geçince adı değişir ama aynı
    /// yedektir: seçim ve sıra kaybolmasın diye öbür türdeki kaydı kullanılır. Kendi adı kayıtlıysa o geçerlidir.
    /// </summary>
    public static string KnownKey(string key, IEnumerable<string> known)
    {
        var names = known as IReadOnlyCollection<string> ?? known.ToList();
        if (names.Contains(key, StringComparer.OrdinalIgnoreCase) || SqlKey.Match(key) is not { Success: true } m) return key;
        return names.FirstOrDefault(n => SqlKey.Match(n) is { Success: true } o && o.Groups["stem"].Value.Equals(m.Groups["stem"].Value, StringComparison.OrdinalIgnoreCase)
            && Formats.IsRaw(o.Groups["ext"].Value) != Formats.IsRaw(m.Groups["ext"].Value)) ?? key;
    }

    private static async Task<long> CopyAsync(ISource source, Remote remote, string dest, bool delete, string? backupDir, IEnumerable<string> excludes,
        Action<string>? log, Action<TransferStats>? stats, CancellationToken ct, SyncChoice? choice = null)
    {
        var excluded = Excluder(excludes);
        var files = (await source.FilesAsync(ct)).Where(f => source.Single || !excluded(f.Rel)).ToList();
        var existing = await RemoteFilesAsync(remote, dest, source, files, ct);
        var plan = files.Where(f => !existing.TryGetValue(f.Rel, out var there) || !Same(f, there, false, remote.KeepsModTime)).ToList();
        if (choice != null && !source.Single)
        {
            // Seçilmeyen dosya gönderilmez; hedefteki eski kopyası da silinmez. Sıradaki dosya önce gönderilir.
            var off = choice.Off.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var known = choice.Order.Concat(choice.Off).ToList();
            string Key(SourceFile f) => KnownKey(choice.Prefix + OrderKey(f.Rel), known);
            foreach (var f in plan.Where(f => off.Contains(Key(f)))) log?.Invoke($"  seçilmedi, atlandı: {f.Rel}");
            plan = BackupRunner.InOrder(plan.Where(f => !off.Contains(Key(f))), Key, choice.Order);
        }
        var meter = new Meter(stats) { Total = plan.Sum(f => f.Size), FilesTotal = plan.Count };
        var errors = new ConcurrentQueue<string>();
        var queue = new ConcurrentQueue<SourceFile>(plan);

        async Task WorkAsync()
        {
            while (queue.TryDequeue(out var file))
            {
                ct.ThrowIfCancellationRequested();
                var path = source.Single ? dest : Remote.Join(dest, file.Rel);
                var replaced = existing.ContainsKey(file.Rel);
                try
                {
                    if (replaced && backupDir != null) await remote.MoveAsync(path, Remote.Join(backupDir, file.Rel), ct);
                    var local = await source.FetchAsync(file, ct);
                    try
                    {
                        var progress = meter.Track(file.Rel, file.Size);
                        await RetryAsync(() => remote.UploadAsync(local, path, progress, ct), ct);
                    }
                    finally { source.Release(local); }
                    meter.Done(file.Rel, file.Size);
                    log?.Invoke($"  {(replaced ? "Güncellendi" : "Yeni")}: {file.Rel}");
                }
                catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException && file.Local != null && !File.Exists(file.Local))
                {
                    // Listelendikten sonra kaynaktan silinen dosya (örneğin başka bir işin eski yedeği temizlemesi) hata değildir.
                    meter.Drop(file.Rel);
                    log?.Invoke($"  atlandı, kaynakta artık yok: {file.Rel}");
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    meter.Drop(file.Rel);
                    errors.Enqueue($"{file.Rel}: {Explain(e.Message)}");
                    log?.Invoke($"  HATA: {file.Rel}: {Explain(e.Message)}");
                }
            }
        }
        await Task.WhenAll(Enumerable.Range(0, Math.Clamp(plan.Count, 1, remote.Parallelism)).Select(_ => Task.Run(WorkAsync, ct)));

        if (delete && !source.Single)
        {
            var kept = files.Select(f => f.Rel).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var extra in existing.Values.Where(r => !kept.Contains(r.Path) && !excluded(r.Path)))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (backupDir != null) await remote.MoveAsync(Remote.Join(dest, extra.Path), Remote.Join(backupDir, extra.Path), ct);
                    else await remote.DeleteAsync(Remote.Join(dest, extra.Path), false, ct);
                    log?.Invoke($"  Silindi: {extra.Path}");
                }
                catch (Exception e) when (e is not OperationCanceledException) { errors.Enqueue($"{extra.Path}: {Explain(e.Message)}"); }
            }
        }

        meter.Publish(true);
        if (!errors.IsEmpty) throw new IOException(string.Join(" ; ", errors.Take(3)) + (errors.Count > 3 ? $" (+{errors.Count - 3} hata daha)" : ""));
        return meter.Bytes;
    }

    // ---- işlemler

    /// <summary>Hedefte klasör oluşturur; ara klasörler de oluşturulur.</summary>
    public static Task CreateFolderAsync(string target, string path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Klasör yolunu yazın.");
        return UseAsync(target, async r => { await r.MkdirAsync(Remote.Clean(path), ct); return 0; }, ct);
    }

    /// <summary>
    /// Dosyayı yükler; hedefteki kopyanın boyutunu ve (sağlayıcı veriyorsa) özet değerini karşılaştırır. Disk ve ağ
    /// paylaşımında kopya geri okunur: büyük dosyada uzun sürer, ilerlemesi <paramref name="checking"/> ile bildirilir.
    /// <paramref name="md5"/> yerel dosyanın bilinen parmak izidir; verilirse yerel dosya yeniden okunmaz.
    /// </summary>
    /// <returns>Dosyanın parmak izi (MD5): verildiyse o, verilmediyse gönderilen verininki.</returns>
    public static Task<string> UploadAsync(string localFile, string target, string folder, Action<string>? log, Action<TransferStats>? stats, CancellationToken ct,
        string? md5 = null, Action<int>? checking = null) => UseAsync(target, async r =>
    {
        var name = Path.GetFileName(localFile);
        var path = Remote.Join(folder, name);
        var size = new FileInfo(localFile).Length;
        var meter = new Meter(stats) { Total = size, FilesTotal = 1 };
        var progress = meter.Track(name, size);
        var disk = r as LocalRemote;
        // Diskteki kopya geri okunup karşılaştırılana kadar geçici adla durur. Önceden son adını kopyalama biter bitmez alıyordu:
        // aynı anda biten başka bir dosyanın saklama kuralı onu "en yeni yedek" sayıp eskisini karşılaştırma bitmeden siliyor,
        // bozuk çıkan kopya da hedefte en yeni yedek gibi kalıyordu.
        var landing = disk == null || disk.IsSame(localFile, path) ? path : path + Web.Partial;
        var key = LandingKey(target, path);
        Landing[key] = true;
        var broken = false;
        try
        {
            // Diske kopyalarken okunan verinin parmak izi aynı anda hesaplanır; önceden dosya bunun için bir kez daha okunuyordu.
            await RetryAsync(async () =>
            {
                if (disk == null) await r.UploadAsync(localFile, path, progress, ct);
                else if (await disk.CopyInAsync(localFile, landing, progress, md5 == null, true, ct) is { Length: > 0 } copied) md5 = copied;
            }, ct, ArchiveWaits, log);
            meter.Done(name, size);
            md5 ??= await Task.Run(() => BackupAudit.Md5Of(localFile, null, ct), ct);

            RemoteItem? info = null;
            await RetryAsync(async () => info = await r.StatAsync(landing, disk == null, ct), ct);
            broken = info != null && info.Size != size;
            if (info == null || broken) throw new IOException("yüklenen dosya doğrulanamadı: hedefteki boyut farklı.");
            var stored = info.Md5;
            if (disk != null)
            {
                checking?.Invoke(-1);
                stored = await disk.Md5Async(landing, checking, ct);
            }
            broken = stored.Length > 0 && !string.Equals(stored, md5, StringComparison.OrdinalIgnoreCase);
            if (broken) throw new IOException("yüklenen dosya doğrulanamadı: hedefteki parmak izi farklı.");
            if (landing != path) await RetryAsync(() => { disk!.Rename(landing, path); return Task.CompletedTask; }, ct);
            log?.Invoke($"  Yeni: {name}");
            return md5;
        }
        catch
        {
            // Doğrulanmamış kopya hedefte kalmaz: sonraki temizlik onu en yeni yedek sayardı.
            if (landing != path || (disk == null && broken))
                try { await r.DeleteAsync(landing, false, CancellationToken.None); }
                catch (Exception e) when (e is not OutOfMemoryException) { }
            throw;
        }
        finally { Landing.TryRemove(key, out _); }
    }, ct);

    /// <summary>Gönderilmekte olan, henüz karşılaştırılmamış yedekler: saklama kuralı bunları ne yeni yedek sayar ne siler.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Landing = new(StringComparer.OrdinalIgnoreCase);

    private static string LandingKey(string target, string path) => target + "|" + Remote.Clean(path);

    /// <summary>Diskteki ya da ağ klasöründeki yedeğin parmak izi; okunamazsa boş döner. Diğer hedeflerde boştur.</summary>
    public static Task<string> LocalMd5Async(string target, string path, CancellationToken ct) => UseAsync(target, async r =>
    {
        try { return r is LocalRemote disk ? await disk.Md5Async(path, null, ct) : ""; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }, ct);

    /// <summary>Sıkıştırmadan birebir gönderir. Silme açıksa hedeften kalkanlar önce _silinenler altına alınır.</summary>
    public static Task MirrorAsync(string source, string target, string folder, bool delete, string stamp, IEnumerable<string> excludes,
        Action<string>? log, Action<TransferStats>? stats, CancellationToken ct, string? asName = null) => UseAsync(target, async r =>
    {
        var name = asName ?? Path.GetFileName(Path.TrimEndingDirectorySeparator(source));
        if (name.Length == 0) name = source.Replace(":", "").Trim('\\', '/');
        if (!File.Exists(source) && !Directory.Exists(source)) throw new DirectoryNotFoundException("Kaynak bulunamadı: " + source);
        await using var src = new LocalSource(source);
        return await CopyAsync(src, r, Remote.Join(folder, name), delete, delete ? Remote.Join(folder, $"_silinenler/{stamp}") : null, excludes, log, stats, ct);
    }, ct);

    /// <summary>Tek eşleşmeyi eşitler; yalnızca farklı dosyalar aktarılır. Kaynak yerel klasör veya başka bir hedef olabilir.</summary>
    public static Task SyncAsync(SyncPair pair, bool delete, string backupRoot, string stamp, IEnumerable<string> excludes,
        Action<string>? log, Action<TransferStats>? stats, CancellationToken ct, SyncChoice? choice = null) => UseAsync(pair.Target, async r =>
    {
        await using var src = OpenSource(pair.Source);
        return await CopyAsync(src, r, pair.Folder, delete, delete ? Remote.Join(backupRoot, $"_silinenler/{stamp}") : null, excludes, log, stats, ct, choice);
    }, ct);

    /// <summary>Eşitlemede seçilmeyen dosyalar ve öncelik sırası (<see cref="OrderKey"/> adlarıyla). Prefix: birden çok kaynakta kaynağın adı.</summary>
    public sealed record SyncChoice(string Prefix, IReadOnlyList<string> Off, IReadOnlyList<string> Order);

    /// <summary>Eşitleme kaynaklarındaki dosyalar, klasör içindekiler penceresi için; aynı ada (tarihsiz) düşenler tek satırdır.</summary>
    public static List<BackupRunner.ItemChoice> SyncChoices(IReadOnlyList<string> sources)
    {
        var result = new List<BackupRunner.ItemChoice>();
        var folders = sources.Where(Directory.Exists).ToList();
        foreach (var source in folders)
        {
            var prefix = SyncPrefix(folders, source);
            try
            {
                var root = new DirectoryInfo(source);
                foreach (var f in root.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).OrderByDescending(f => f.LastWriteTime))
                {
                    var rel = Path.GetRelativePath(source, f.FullName).Replace('\\', '/');
                    var key = prefix + OrderKey(rel);
                    if (result.Any(c => string.Equals(c.Name, key, StringComparison.OrdinalIgnoreCase))) continue;
                    result.Add(new BackupRunner.ItemChoice(key, prefix + rel, f.LastWriteTime));
                    if (result.Count >= 5000) return result;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return result.OrderBy(c => c.Label, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Birden çok klasör kaynağı varsa seçim adının başına kaynağın adı gelir; tek klasörde boştur.</summary>
    public static string SyncPrefix(IReadOnlyList<string> folders, string source) =>
        folders.Count > 1 ? OrderKey(Path.GetFileName(Path.TrimEndingDirectorySeparator(source)) + "/") : "";

    /// <summary>Aktarmadan iki tarafı karşılaştırır.</summary>
    public static Task<List<DiffEntry>> CompareAsync(SyncPair pair, IEnumerable<string> excludes, bool sizeOnly, CancellationToken ct) => UseAsync(pair.Target, async r =>
    {
        await using var src = OpenSource(pair.Source);
        var excluded = Excluder(excludes);
        var files = (await src.FilesAsync(ct)).Where(f => src.Single || !excluded(f.Rel)).ToList();
        var existing = await RemoteFilesAsync(r, pair.Folder, src, files, ct);
        var result = files.Select(f => new DiffEntry(!existing.TryGetValue(f.Rel, out var there) ? SyncPlanner.New : Same(f, there, sizeOnly, r.KeepsModTime) ? SyncPlanner.Same : SyncPlanner.Changed, f.Rel)).ToList();
        var kept = files.Select(f => f.Rel).ToHashSet(StringComparer.OrdinalIgnoreCase);
        result.AddRange(existing.Values.Where(e => !kept.Contains(e.Path) && !excluded(e.Path)).Select(e => new DiffEntry(SyncPlanner.Extra, e.Path)));
        return result;
    }, ct);

    /// <summary>
    /// Klasördeki dosyaların boyut ve (sağlayıcı veriyorsa) MD5 değerlerini okur. Klasör yoksa boş döner.
    /// Disk ve ağ paylaşımında MD5 için her dosya baştan sona okunur; yalnızca liste gerekiyorsa
    /// <paramref name="readFiles"/> kapatılır, yoksa yüzlerce GB boşuna okunur.
    /// </summary>
    public static Task<Dictionary<string, (long Size, string Md5)>> ListHashesAsync(string target, string folder, CancellationToken ct, bool readFiles = true) => UseAsync(target, async r =>
    {
        var map = new Dictionary<string, (long Size, string Md5)>();
        // Bazı sağlayıcılar aynı adı iki kez barındırabilir; ilk gelen esas alınır.
        foreach (var item in await r.ListTreeAsync(folder, readFiles || r is not LocalRemote, ct))
            if (!item.IsDir) map.TryAdd(item.Path, (item.Size, item.Md5));
        return map;
    }, ct);

    public static Task DownloadFileAsync(string target, string folder, string path, string local, CancellationToken ct, Action<TransferStats>? stats = null) => UseAsync(target, async r =>
    {
        var full = Remote.Join(folder, path);
        var size = stats == null ? 0 : (await r.StatAsync(full, false, ct))?.Size ?? 0;
        var meter = new Meter(stats) { Total = size, FilesTotal = 1 };
        await r.DownloadAsync(full, local, meter.Track(Remote.Split(full).Name, size), ct);
        meter.Done(Remote.Split(full).Name, size);
        return 0;
    }, ct);

    public static Task DownloadFolderAsync(string target, string folder, string local, CancellationToken ct, Action<TransferStats>? stats = null) => UseAsync(target, async r =>
    {
        var files = (await r.ListTreeAsync(folder, false, ct)).Where(i => !i.IsDir).ToList();
        var meter = new Meter(stats) { Total = files.Sum(f => f.Size), FilesTotal = files.Count };
        Directory.CreateDirectory(local);
        // Ayraçla karşılaştırılır: önceden "C:\Geri" ile başlayan "C:\GeriYukle\..." da içeride sayılıyordu.
        var inside = Path.GetFullPath(local).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var destination = Path.Combine(local, file.Path.Replace('/', Path.DirectorySeparatorChar));
            if (!Path.GetFullPath(destination).StartsWith(inside, StringComparison.OrdinalIgnoreCase)) continue;
            await r.DownloadAsync(Remote.Join(folder, file.Path), destination, meter.Track(file.Path, file.Size), ct);
            meter.Done(file.Path, file.Size);
        }
        return 0;
    }, ct);

    /// <summary>İçi boşalan klasörü ve onunla birlikte boşalan üst klasörlerini kaldırır; kökün kendisine dokunmaz.</summary>
    private static async Task PruneEmptyAsync(Remote r, string root, IEnumerable<string> folders, CancellationToken ct)
    {
        foreach (var start in folders.Where(f => f.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(f => f.Length))
        {
            for (var dir = start; dir.Length > 0; dir = Remote.Split(dir).Parent)
            {
                try
                {
                    if ((await r.ListAsync(Remote.Join(root, dir), ct)).Count > 0) break;
                }
                catch (DirectoryNotFoundException) { continue; }
                await r.DeleteAsync(Remote.Join(root, dir), true, ct);
            }
        }
    }

    /// <summary>Bu kadar süredir yazılmayan yarım kopya artık sürmüyordur.</summary>
    private static readonly TimeSpan PartialAge = TimeSpan.FromDays(1);

    /// <summary>
    /// Her öğe ve format için son N yedeği bırakır. Yalnızca Backup360'ın ad kalıbına uyan dosyalar
    /// silinir; "yalnızca değişenler" açıkken değişmeyen klasörün tek yedeği de böylece korunur.
    /// </summary>
    public static Task<int> ApplyRetentionAsync(string target, string folder, string extension, int keep, int keepDays, Action<string>? log, CancellationToken ct, bool onePerDay = false, string? itemSuffix = null, DateTime? onlyDay = null)
    {
        if (keep <= 0 && keepDays <= 0 && !onePerDay) return Task.FromResult(0);
        return UseAsync(target, async r =>
        {
            var all = await r.ListTreeAsync(folder, false, ct);
            // Elektrik kesilince ya da süreç zorla kapanınca yarım kalan kopyalar hiçbir yedeğe ait değildir ve diski doldurur.
            foreach (var half in all.Where(i => !i.IsDir && i.Path.EndsWith(Web.Partial, StringComparison.OrdinalIgnoreCase) && i.Modified < DateTime.UtcNow - PartialAge
                         && !Landing.ContainsKey(LandingKey(target, Remote.Join(folder, i.Path[..^Web.Partial.Length])))))
            {
                try { await r.DeleteAsync(Remote.Join(folder, half.Path), false, ct); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                log?.Invoke($"  yarım kalmış kopya silindi: {target}:{Remote.Join(folder, half.Path)} ({half.Size / 1073741824.0:0.##} GB)");
            }
            var sizes = all.Where(i => !i.IsDir && !Landing.ContainsKey(LandingKey(target, Remote.Join(folder, i.Path)))).GroupBy(i => i.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Size, StringComparer.OrdinalIgnoreCase);
            var fulls = itemSuffix == LogSuffix ? NewestFulls(sizes.Keys) : null;
            var old = Expired(sizes.Keys, extension, keep, keepDays, DateTime.Now, onePerDay, itemSuffix, fulls, onlyDay);
            if (fulls != null && Expired(sizes.Keys, extension, keep, keepDays, DateTime.Now, onePerDay, itemSuffix).Count - old.Count is > 0 and var held)
                log?.Invoke($"  not: süresi geçen {held} log yedeği silinmedi: en yeni tam yedekten sonraki loglar geri dönüş için gerekli. Tam yedek alındıkça silinirler.");

            foreach (var path in old)
            {
                await r.DeleteAsync(Remote.Join(folder, path), false, ct);
                Db.ForgetBackup(target, folder, path);
                log?.Invoke($"  eski yedek silindi: {target}:{Remote.Join(folder, path)} ({sizes[path] / 1073741824.0:0.##} GB)");
            }
            await PruneEmptyAsync(r, folder, old.Select(p => Remote.Split(p).Parent), ct);
            return old.Count;
        }, ct);
    }

    /// <summary>Bir yedek dosyasının adı: öğe, tarih damgası (yyyyMMdd-HHmmss) ve varsa fark yedeğinin dayandığı tam yedek.</summary>
    public sealed record BackupName(string Path, string Item, string Stamp, string? Base)
    {
        public DateTime Time => DateTime.ParseExact(Stamp, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Saklama kuralının uygulandığı dosya: Backup360'ın ad kalıbına uyan, bu uzantıda ve (SQL Server işinde) işin
    /// kendi türünde ("_FULL", "_DIFF", "_LOG") yedek. Uymayan dosyalara kural dokunmaz; null döner.
    /// </summary>
    /// <param name="extension">Uzantı; birlikte sayılacaklar "|" ile ayrılır (<see cref="Formats.RetentionKeys"/>).</param>
    public static BackupName? ParseBackup(string path, string extension, string? itemSuffix)
    {
        var m = Regex.Match(path, $@"^(?:\d{{4}}-\d{{2}}-\d{{2}}/|\d{{2}}-\d{{2}}-\d{{4}}_\d{{2}}_\d{{2}}/)?(?<item>.+)_(?<stamp>\d{{8}}-\d{{6}})\.(?:{string.Join("|", extension.Split('|').Select(Regex.Escape))})$", RegexOptions.CultureInvariant);
        if (!m.Success) return null;
        var (item, baseStamp) = Differential.Split(m.Groups["item"].Value);
        // Aynı klasöre yazan başka türde SQL işlerinin (tam, fark, log) yedeklerine bu işin kuralı uygulanmaz.
        if (itemSuffix != null && !item.EndsWith(itemSuffix, StringComparison.OrdinalIgnoreCase)) return null;
        return new BackupName(path, item, m.Groups["stamp"].Value, baseStamp);
    }

    /// <summary>
    /// Saklama kuralının sileceği yedekler. Silme ve iş penceresindeki saklama açıklaması aynı kararı kullanır.
    /// Her öğenin en yeni kopyası hiçbir kuralla silinmez; kalan bir fark yedeğinin dayandığı tam yedek de silinmez.
    /// </summary>
    /// <param name="fulls">Log yedeklerinde: veritabanı başına en yeni tam yedeğin damgası (<see cref="NewestFulls"/>). Ondan sonraki
    /// loglar süresi geçse de silinmez; silinirse en yeni tam yedekten ileri gidilemez.</param>
    /// <param name="onlyDay">Doluysa "günde bir yedek" kuralı yalnızca bu güne uygulanır, başka günlere dokunulmaz.</param>
    public static List<string> Expired(IEnumerable<string> paths, string extension, int keep, int keepDays, DateTime now, bool onePerDay = false, string? itemSuffix = null,
        IReadOnlyDictionary<string, string>? fulls = null, DateTime? onlyDay = null)
    {
        var day = onlyDay?.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        if (keep <= 0 && keepDays <= 0 && !onePerDay) return new();
        var cutoff = keepDays > 0 ? now.AddDays(-keepDays) : DateTime.MinValue;
        return paths.Select(p => ParseBackup(p, extension, itemSuffix)).OfType<BackupName>()
            // Tam ve fark yedekleri aynı öğenin yedekleri sayılır.
            .GroupBy(x => x.Item, StringComparer.OrdinalIgnoreCase)
            .SelectMany(g =>
            {
                var list = g.OrderByDescending(x => x.Stamp, StringComparer.Ordinal).ToList();
                // Aynı gün: daha yeni bir yedekle aynı tarihi taşıyan (yyyyMMdd) eski yedek.
                var drop = new HashSet<int>(Enumerable.Range(1, Math.Max(0, list.Count - 1))
                    .Where(i => (keep > 0 && i >= keep) || list[i].Time < cutoff || (onePerDay && list[i].Stamp[..8] == list[i - 1].Stamp[..8] && (day == null || list[i].Stamp[..8] == day))));
                Differential.ProtectBases(list.Select(x => (x.Stamp, x.Base)).ToList(), drop);
                if (NeededFrom(g.Key, fulls) is { } from) drop.RemoveWhere(i => string.CompareOrdinal(list[i].Stamp, from) >= 0);
                return drop.Select(i => list[i].Path);
            })
            .ToList();
    }

    public const string LogSuffix = "_LOG";

    /// <summary>Log yedeği öğesi ("ERP_LOG") için korunması gereken ilk damga: aynı veritabanının en yeni tam yedeği.</summary>
    private static string? NeededFrom(string item, IReadOnlyDictionary<string, string>? fulls) =>
        fulls != null && item.EndsWith(LogSuffix, StringComparison.OrdinalIgnoreCase) && fulls.TryGetValue(item[..^LogSuffix.Length], out var stamp) ? stamp : null;

    private static readonly Regex FullName = new(@"(?:^|/)(?<db>[^/]+)_FULL_(?<stamp>\d{8}-\d{6})\.[A-Za-z0-9.]+$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>
    /// Veritabanı başına en yeni SQL Server tam yedeğinin damgası: verilen dosya adlarından ve kayıtlı yedeklerden
    /// (tam yedek başka hedefte ya da başka işin klasöründe olabilir). Log saklaması ve yer açma bundan sonraki logları
    /// silmez. Önceden tam yedek günlerce alınamazsa loglar süresi geçince siliniyor, kalan tam yedekten ileri gidilemiyordu.
    /// </summary>
    public static Dictionary<string, string> NewestFulls(IEnumerable<string> names)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Add(string path)
        {
            var m = FullName.Match(path);
            if (!m.Success) return;
            var (db, stamp) = (m.Groups["db"].Value, m.Groups["stamp"].Value);
            if (!map.TryGetValue(db, out var seen) || string.CompareOrdinal(stamp, seen) > 0) map[db] = stamp;
        }
        foreach (var name in names) Add(name);
        try { foreach (var path in Db.Query(@"SELECT path FROM backup_files WHERE status<>'missing' AND path LIKE '%\_FULL\_%' ESCAPE '\'", r => r.GetString(0))) Add(path); }
        catch (Microsoft.Data.Sqlite.SqliteException) { }
        return map;
    }

    /// <summary>Hedef bu bilgisayarın eriştiği bir klasörse (yerel disk, ağ sürücüsü) yolu; bulut ve sunucu hedeflerinde null.</summary>
    public static string? LocalRoot(string target) =>
        IsLocalPath(target) ? target : TargetStore.Load(target) is { Type: "alias" or "local" } d && d.Path.Length > 0 ? d.Path : null;

    /// <summary>Yer açılırken diskte fazladan bırakılan pay: dosya sistemi kayıtları ve aynı anda yazan başka işler için.</summary>
    public const long RoomMargin = 256L << 20;

    /// <summary>
    /// Yerel hedefte yeni yedeğe yer kalmadıysa işin en eski yedeklerini, yetecek kadar yer açılana dek sırayla siler.
    /// Her öğenin en yeni yedeği hiçbir zaman silinmez; fark yedekleri dayandıkları tam yedekten önce silinir.
    /// Yalnızca Backup360'ın ad kalıbına uyan dosyalara dokunur. Yer zaten yetiyorsa ya da hedef yerel değilse
    /// hiçbir şey yapmaz. Dönen değer: silinen dosya sayısı.
    /// </summary>
    /// <param name="dueDays">0'dan büyükse yalnızca saklama süresi bugün dolan (bu kadar gün önceki ya da daha eski) yedekler silinir.</param>
    /// <param name="itemSuffix">Doluysa yalnızca bu türdeki SQL yedekleri ("_FULL") silinir; aynı klasördeki başka işlere dokunulmaz.</param>
    public static Task<int> MakeRoomAsync(string target, string folder, long need, Action<string>? log, CancellationToken ct, Func<long?>? measure = null,
        int dueDays = 0, string? itemSuffix = null)
    {
        var lastDue = dueDays > 0 ? DateTime.Today.AddDays(-dueDays).ToString("yyyyMMdd", CultureInfo.InvariantCulture) : null;
        if (LocalRoot(target) is not { } root) return Task.FromResult(0);
        long? Free() => measure != null ? measure() : DiskSpace.Measure(root)?.Free;
        bool Enough() => Free() is not { } free || free >= need + RoomMargin;   // ölçülemiyorsa silinmez
        if (Enough()) return Task.FromResult(0);
        return UseAsync(target, async r =>
        {
            var files = (await r.ListTreeAsync(folder, false, ct)).Where(i => !i.IsDir).ToList();
            var ordered = RoomOrder(files.Select(i => (i.Path, i.Size)).ToList(), RecordedRaws(target, folder), lastDue, itemSuffix);

            var deleted = new List<string>();
            foreach (var x in ordered)
            {
                if (Enough()) break;
                ct.ThrowIfCancellationRequested();
                await r.DeleteAsync(Remote.Join(folder, x.Path), false, ct);
                Db.ForgetBackup(target, folder, x.Path);
                deleted.Add(x.Path);
                log?.Invoke($"  yer açmak için {(lastDue == null ? "en eski" : "süresi bugün dolan")} yedek silindi: {target}:{Remote.Join(folder, x.Path)} ({x.Size / 1073741824.0:0.##} GB)");
            }
            await PruneEmptyAsync(r, folder, deleted.Select(path => Remote.Split(path).Parent), ct);
            if (!Enough() && lastDue == null)
                log?.Invoke($"  uyarı: {target} hedefinde yer yetmiyor: {need / 1073741824.0:0.##} GB gerekiyor, {(Free() ?? 0) / 1073741824.0:0.##} GB boş. Silinebilecek eski yedek kalmadı; her öğenin en yeni yedeği korunur.");
            return deleted.Count;
        }, ct);
    }

    private static readonly Regex AnyBackup = new Regex(@"^(?:\d{4}-\d{2}-\d{2}/|\d{2}-\d{2}-\d{4}_\d{2}_\d{2}/)?(?<item>.+)_(?<stamp>\d{8}-\d{6})\.(?<ext>[A-Za-z0-9.]+)$", RegexOptions.CultureInvariant);

    /// <summary>
    /// Bu hedefe gönderildiği kayıtlı, arşivlenmemiş SQL yedekleri. Yalnızca bunlar bizimdir; aynı klasördeki başka .bak dosyalarına dokunulmaz.
    /// </summary>
    public static HashSet<string> RecordedRaws(string target, string folder) =>
        Db.Query("SELECT path FROM backup_files WHERE target=$t AND base=$b AND (path LIKE '%.bak' OR path LIKE '%.trn')", x => x.GetString(0), ("$t", target), ("$b", folder))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Yer açmak için silinebilecek yedekler, silinme sırasıyla. Gerçek silme ve simülasyon aynı sırayı kullanır.</summary>
    /// <param name="lastDue">Doluysa yalnızca damgası bu güne (yyyyMMdd) kadar olanlar.</param>
    public static List<(string Path, long Size)> RoomOrder(IReadOnlyList<(string Path, long Size)> files, IReadOnlySet<string> raws, string? lastDue, string? itemSuffix)
    {
        // Tam, fark ve log yedekleri aynı klasörde durur: en yeni tam yedekten sonraki loglar yer açmak için de silinmez.
        var fulls = NewestFulls(files.Select(i => i.Path));
        var candidates = files
            .Select(i => (i.Path, i.Size, Match: AnyBackup.Match(i.Path)))
            .Where(x => x.Match.Success && (!Formats.IsRaw(x.Match.Groups["ext"].Value) || raws.Contains(x.Path)))
            .Where(x => NeededFrom(x.Match.Groups["item"].Value, fulls) is not { } from || string.CompareOrdinal(x.Match.Groups["stamp"].Value, from) < 0)
            .Select(x =>
            {
                var (item, baseStamp) = Differential.Split(x.Match.Groups["item"].Value);
                var ext = x.Match.Groups["ext"].Value;
                return (x.Path, x.Size, Item: item + "." + ext, Stamp: x.Match.Groups["stamp"].Value, Base: baseStamp, Name: item, Raw: Formats.IsRaw(ext));
            })
            .ToList();
        // Öğenin yedeği artık öbür türde (arşivli ya da arşivsiz) alınıyorsa bu türün en yenisi de eski bir yedektir.
        bool Superseded(string name, bool raw, string stamp) => candidates.Any(x => x.Raw != raw && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase) && string.CompareOrdinal(x.Stamp, stamp) > 0);
        return candidates
            .Where(x => itemSuffix == null || Regex.IsMatch(x.Item, Regex.Escape(itemSuffix) + @"\.[A-Za-z0-9.]+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            .GroupBy(x => x.Item, StringComparer.OrdinalIgnoreCase)
            .SelectMany(g =>
            {
                var list = g.OrderByDescending(x => x.Stamp, StringComparer.Ordinal).ToList();
                var first = raws.Count > 0 && Superseded(list[0].Name, list[0].Raw, list[0].Stamp) ? 0 : 1;
                var drop = new HashSet<int>(Enumerable.Range(first, Math.Max(0, list.Count - first))
                    .Where(i => lastDue == null || string.CompareOrdinal(list[i].Stamp[..8], lastDue) <= 0));
                Differential.ProtectBases(list.Select(x => (x.Stamp, x.Base)).ToList(), drop);
                return drop.Select(i => list[i]);
            })
            // En eski zincir önce; zincirin içinde fark yedekleri tam yedekten önce silinir.
            .OrderBy(x => x.Base ?? x.Stamp, StringComparer.Ordinal).ThenBy(x => x.Base == null ? 1 : 0).ThenBy(x => x.Stamp, StringComparer.Ordinal)
            .Select(x => (x.Path, x.Size)).ToList();
    }

    /// <summary>İşin hedefteki klasörü. Alt klasörleri ayrı gönderen iş, kendi adını taşıyan klasöre doğrudan yazar.</summary>
    public static string JobFolder(Job j)
    {
        var root = j.RemoteFolder.Replace('\\', '/').Trim('/');
        var name = SafeName(j.FolderName.Trim().Length > 0 ? j.FolderName.Trim() : j.Name);
        var last = root[(root.LastIndexOf('/') + 1)..];
        return j.Mode == "dated" && !j.UseDateFolder && string.Equals(last, name, StringComparison.OrdinalIgnoreCase) ? root : $"{root}/{name}";
    }

    private static DateTime FolderDate(string name) =>
        WorkFolder.ParseRunFolder(name) ?? DateTime.ParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Sıkıştırılmamış tarih klasörlerine saklama kuralını uygular; yalnızca tarih/öğe yapısına dokunur.</summary>
    public static Task<int> ApplyFolderRetentionAsync(string target, string folder, int keep, int keepDays, Action<string>? log, CancellationToken ct, int depth = 2, bool onePerDay = false, DateTime? onlyDay = null)
    {
        if (keep <= 0 && keepDays <= 0 && !onePerDay) return Task.FromResult(0);
        return UseAsync(target, async r =>
        {
            var cutoff = keepDays > 0 ? DateTime.Today.AddDays(-keepDays) : DateTime.MinValue;
            var pattern = new Regex(@"^(?<date>\d{4}-\d{2}-\d{2}|\d{2}-\d{2}-\d{4}_\d{2}_\d{2})/(?<item>[^/]+" + string.Concat(Enumerable.Repeat("/[^/]+", depth - 2)) + ")$", RegexOptions.CultureInvariant);
            var old = (await r.ListTreeAsync(folder, false, ct, depth)).Where(i => i.IsDir)
                .Select(i => pattern.Match(i.Path))
                .Where(m => m.Success)
                .GroupBy(m => m.Groups["item"].Value, StringComparer.OrdinalIgnoreCase)
                .SelectMany(g =>
                {
                    var list = g.OrderByDescending(m => FolderDate(m.Groups["date"].Value)).ToList();
                    bool SameDay(int i) => onePerDay && FolderDate(list[i].Groups["date"].Value).Date == FolderDate(list[i - 1].Groups["date"].Value).Date
                        && (onlyDay == null || FolderDate(list[i].Groups["date"].Value).Date == onlyDay.Value.Date);
                    return list.Where((m, i) => i > 0 && ((keep > 0 && i >= keep) || FolderDate(m.Groups["date"].Value).Date < cutoff || SameDay(i)));
                })
                .Select(m => m.Value)
                .ToList();
            foreach (var path in old)
            {
                await r.DeleteAsync(Remote.Join(folder, path), true, ct);
                log?.Invoke($"  eski klasör silindi: {target}:{Remote.Join(folder, path)}");
            }
            await PruneEmptyAsync(r, folder, old.Select(p => Remote.Split(p).Parent), ct);
            return old.Count;
        }, ct);
    }

    /// <summary>Gerçek bir küçük dosya yükleyip silerek bağlantıyı ve yükleme hızını ölçer.</summary>
    /// <summary>Bağlantı testinin geçici klasörü. Tek seviye: test sonunda hedefte iz kalmaz; değiştirilemez kilit uygulanmaz.</summary>
    public const string TestFolder = ".backup360-baglanti-testi";

    /// <summary>
    /// Hedefin bu an yedek kabul edip edemeyeceğine hafifçe bakar: yerel ve ağ klasöründe yazmayı dener, bulutta
    /// oturumu ve ayarları denetler ama veri göndermez. Sorun varsa IOException.
    /// </summary>
    public static Task ProbeAsync(string target, CancellationToken ct) => UseAsync(target, async r =>
    {
        if (r is LocalRemote local) local.ProbeWrite();
        else
        {
            try { await r.ListAsync("", ct); }
            catch (DirectoryNotFoundException) { }   // hedef klasörünü ilk yedek oluşturur
            await r.CheckAsync(ct);
        }
        return 0;
    }, ct);

    public static async Task<ConnectionResult> TestAsync(string target, CancellationToken ct, Action<string>? step = null)
    {
        const string remoteFolder = TestFolder;
        const int size = 4 * 1024 * 1024;
        var dir = WorkFolder.CreateWork();
        long latency = 0;
        try
        {
            return await UseAsync(target, async r =>
            {
                step?.Invoke("Hedefe bağlanılıyor");
                var clock = Stopwatch.StartNew();
                await r.ListAsync("", ct);
                latency = clock.ElapsedMilliseconds;
                await r.CheckAsync(ct);

                step?.Invoke("Yükleme hızı ölçülüyor (4 MB)");
                var file = Path.Combine(dir, $"test-{Guid.NewGuid():N}.bin");
                await File.WriteAllBytesAsync(file, System.Security.Cryptography.RandomNumberGenerator.GetBytes(size), ct);
                clock.Restart();
                await r.UploadAsync(file, Remote.Join(remoteFolder, Path.GetFileName(file)), null, ct);
                var seconds = Math.Max(0.001, clock.Elapsed.TotalSeconds);
                step?.Invoke("Test dosyası siliniyor");
                await r.DeleteAsync(remoteFolder, true, ct);
                var speed = size / seconds;
                Estimator.StoreSpeed(target, speed);
                return new ConnectionResult(true, "Bağlantı başarılı", latency, speed);
            }, ct);
        }
        catch (IOException e)
        {
            return new ConnectionResult(false, e.Message, latency, 0);
        }
        finally
        {
            Paths.TryDeleteTree(dir);
        }
    }

    public static string SafeName(string name)
    {
        var cleaned = Regex.Replace(name.Trim(), @"[^\p{L}\p{Nd} _.-]", "_").Trim('.', ' ');
        return cleaned.Length == 0 ? "yedek" : cleaned;
    }

    public static string Stamp() => DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
}
