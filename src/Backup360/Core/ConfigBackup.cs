using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Backup360.Core;

public sealed class ConfigBackupSettings
{
    public bool Enabled { get; set; }
    /// <summary>Yerel/ağ klasörü yolları ve hedef adları; iş hedefleriyle aynı biçim.</summary>
    public List<string> Targets { get; set; } = new();
    public int Keep { get; set; } = 30;
    /// <summary>Kurtarma parolası; otomatik yedek için bu Windows hesabına bağlı olarak saklanır.</summary>
    public string? PasswordEnc { get; set; }
    public string? LastAt { get; set; }
}

/// <summary>
/// Programın kendi ayarlarının (işler, hedefler, zamanlamalar, geçmiş, yedek kayıtları) şifreli yedeği.
/// Parolalar normalde bu Windows hesabına bağlı şifrelenir ve başka bilgisayarda çözülemez; yedekte ise
/// kurtarma parolasıyla (AES-256-GCM) şifrelenmiş olarak taşınır. Böylece sunucu çökünce program yeni
/// bir bilgisayarda tüm işleri, hedefleri ve arşiv parolalarıyla birlikte ayağa kalkar.
/// </summary>
public static class ConfigBackup
{
    public const string Extension = "b360ayar";
    public const string Folder = "Backup360-ayarlar";
    public const string Item = "Ayar yedeği";
    public const int MinPassword = 8;
    private const string Portable = "b360-tasinabilir:";
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("B360CFG1");
    private const int Iterations = 600_000;
    private static readonly TimeSpan Every = TimeSpan.FromHours(24);

    public static ConfigBackupSettings Load() =>
        Db.GetSetting("config_backup") is { } json ? JsonSerializer.Deserialize<ConfigBackupSettings>(json) ?? new() : new();

    public static void Save(ConfigBackupSettings s) => Db.SetSetting("config_backup", JsonSerializer.Serialize(s));

    // ---- dışa aktarma

    /// <summary>Ayarların şifreli yedek dosyasını <paramref name="directory"/> içine yazar ve yolunu döndürür.</summary>
    public static string Export(string password, string directory, DateTime now)
    {
        if (password.Length < MinPassword) throw new ArgumentException($"Kurtarma parolası en az {MinPassword} karakter olmalıdır.");
        var work = WorkFolder.CreateWork();
        try
        {
            var snapshot = Path.Combine(work, "ayarlar.db");
            using (var source = Db.Open())
            using (var copy = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = snapshot, Pooling = false }.ToString()))
            {
                copy.Open();
                source.BackupDatabase(copy);
                // Windows oturum parolası ayar yedeğine girmez: yalnızca bu bilgisayarda ve bu hesapta geçerlidir.
                Exec(copy, "DELETE FROM settings WHERE key='" + TaskPlanner.LogonSetting + "'");
                ConvertSecrets(copy, Reveal);
            }
            var file = Path.Combine(directory, $"Backup360-ayarlar_{now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.{Extension}");
            AtomicFile.Write(file, Encrypt(Compress(File.ReadAllBytes(snapshot)), password));
            return file;
        }
        finally { Paths.TryDeleteTree(work); }
    }

    /// <summary>Ayar yedeğini alıp seçili yerlere gönderir, eskilerini siler.</summary>
    public static async Task<string> RunAsync(ConfigBackupSettings s, Action<string>? log, CancellationToken ct)
    {
        if (s.Targets.Count == 0) throw new ArgumentException("Ayar yedeğinin gönderileceği klasör ya da hedef seçilmedi.");
        var password = Secrets.Unprotect(s.PasswordEnc) ?? throw new ArgumentException("Kurtarma parolası belirlenmedi.");
        var work = WorkFolder.CreateWork();
        try
        {
            var file = Export(password, work, DateTime.Now);
            var errors = new List<string>();
            foreach (var target in s.Targets)
            {
                try
                {
                    await Cloud.UploadAsync(file, target, Folder, log, null, ct);
                    await Cloud.ApplyRetentionAsync(target, Folder, Extension, Math.Max(1, s.Keep), 0, log, ct);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    errors.Add($"{target}: {e.Message}");
                }
            }
            if (errors.Count > 0) throw new IOException(string.Join(" | ", errors));
            return Path.GetFileName(file);
        }
        finally { Paths.TryDeleteTree(work); }
    }

    /// <summary>Açıksa ve son yedek 24 saatten eskiyse ayar yedeği alır; hata Sorunlar'a düşer, başarı kaydı kapatır.</summary>
    public static async Task RunIfDueAsync(DateTime now, CancellationToken ct)
    {
        var s = Load();
        if (!s.Enabled) return;
        if (DateTime.TryParse(s.LastAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var last) && now - last < Every) return;
        using var log = new RunLog(Item, null);
        try
        {
            var name = await RunAsync(s, log.Write, ct);
            Db.Atomic(() =>
            {
                var fresh = Load();   // yedek sürerken ayar değişmiş olabilir
                fresh.LastAt = now.ToString("o", CultureInfo.InvariantCulture);
                Save(fresh);
                Db.Exec("UPDATE problems SET resolved=$t WHERE resolved IS NULL AND kind='config'", ("$t", now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)));
            });
            log.Write($"Ayar yedeği alındı: {name}");
        }
        catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
        {
            var message = "Ayar yedeği alınamadı: " + e.Message;
            log.Write(message);
            if (Problems.Open("config", 0, Item, Item, Problems.Error, message))
                await Notifier.ReportOverdueAsync(Item, message, null);
        }
    }

    // ---- geri yükleme

    /// <summary>
    /// Ayar yedeğini bu bilgisayara yükler. Mevcut veritabanı önce yanına kopyalanır. Parolalar bu Windows
    /// hesabına göre yeniden şifrelenir; Windows görevleri program yeniden açılınca kurulur ve kaçırılan
    /// zamanlamalar için geriye dönük iş başlatılmaz. Yükleme sonrası program yeniden başlatılmalıdır.
    /// </summary>
    public static string Restore(string file, string password)
    {
        byte[] plain;
        try { plain = Decompress(Decrypt(File.ReadAllBytes(file), password)); }
        catch (Exception e) when (e is CryptographicException or InvalidDataException or ArgumentException)
        {
            throw new InvalidOperationException("Ayar yedeği açılamadı: parola yanlış ya da dosya bozuk.");
        }
        var work = WorkFolder.CreateWork();
        try
        {
            var incoming = Path.Combine(work, "gelen.db");
            File.WriteAllBytes(incoming, plain);
            using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = incoming, Pooling = false }.ToString()))
            {
                c.Open();
                using (var check = Db.Command(c, "PRAGMA integrity_check"))
                    if (check.ExecuteScalar() as string != "ok") throw new InvalidOperationException("Ayar yedeğindeki veritabanı bozuk.");
                using (var tables = Db.Command(c, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('jobs','targets','settings')"))
                    if ((long)tables.ExecuteScalar()! != 3) throw new InvalidOperationException("Dosya bir Backup360 ayar yedeği değil.");
                ConvertSecrets(c, Conceal);
                // Bu bilgisayarda görevler yeniden kurulsun; geçmişteki saatler için iş başlatılmasın.
                Exec(c, "DELETE FROM settings WHERE key='exe_path' OR key LIKE 'sched_since:%' OR key='" + TaskPlanner.LogonSetting + "'");
            }

            var previous = Path.Combine(AppPaths.DataDir, $"backup360.onceki-{DateTime.Now:yyyyMMdd-HHmmss}.db");
            using (var current = Db.Open())
            using (var keep = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = previous, Pooling = false }.ToString()))
            {
                keep.Open();
                current.BackupDatabase(keep);
            }
            using (var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = incoming, Pooling = false }.ToString()))
            using (var current = Db.Open())
            {
                source.Open();
                source.BackupDatabase(current);
            }
            return previous;
        }
        finally { Paths.TryDeleteTree(work); }
    }

    // ---- parolalar

    private static string? Reveal(string? stored)
    {
        if (string.IsNullOrEmpty(stored) || stored.StartsWith(Portable, StringComparison.Ordinal)) return stored;
        try { return Portable + Secrets.Unprotect(stored); }
        catch (InvalidOperationException) { return stored; }   // bu hesapta zaten çözülemiyordu; olduğu gibi kalır
    }

    private static string? Conceal(string? stored) =>
        stored != null && stored.StartsWith(Portable, StringComparison.Ordinal) ? Secrets.Protect(stored[Portable.Length..]) : stored;

    /// <summary>Bu hesaba bağlı şifrelenmiş tüm değerleri dönüştürür: iş parolaları, hedef tanımları, e-posta ve kurtarma parolası.</summary>
    private static void ConvertSecrets(SqliteConnection c, Func<string?, string?> convert)
    {
        foreach (var (id, data) in Rows(c, "SELECT id,data FROM jobs"))
        {
            var node = JsonNode.Parse(data)!.AsObject();
            foreach (var key in new[] { "PasswordEnc", "DbPasswordEnc" })
                if (node[key]?.GetValue<string>() is { } value) node[key] = convert(value);
            Exec(c, "UPDATE jobs SET data=$d WHERE id=$i", ("$d", node.ToJsonString()), ("$i", id));
        }
        foreach (var (name, data) in Rows(c, "SELECT name,data FROM targets"))
            Exec(c, "UPDATE targets SET data=$d WHERE name=$n", ("$d", convert(data)), ("$n", name));
        foreach (var key in new[] { "smtp", "config_backup" })
            foreach (var (_, data) in Rows(c, "SELECT key,value FROM settings WHERE key=$k", ("$k", key)))
            {
                var node = JsonNode.Parse(data)!.AsObject();
                if (node["PasswordEnc"]?.GetValue<string>() is { } value) node["PasswordEnc"] = convert(value);
                Exec(c, "UPDATE settings SET value=$v WHERE key=$k", ("$v", node.ToJsonString()), ("$k", key));
            }
    }

    private static List<(object Key, string Data)> Rows(SqliteConnection c, string sql, params (string, object?)[] args)
    {
        using var cmd = Db.Command(c, sql, args);
        using var r = cmd.ExecuteReader();
        var list = new List<(object, string)>();
        while (r.Read()) list.Add((r.GetValue(0), r.GetString(1)));
        return list;
    }

    private static void Exec(SqliteConnection c, string sql, params (string, object?)[] args)
    {
        using var cmd = Db.Command(c, sql, args);
        cmd.ExecuteNonQuery();
    }

    // ---- şifreleme: "B360CFG1" | tuz(16) | yineleme(4) | nonce(12) | etiket(16) | şifreli veri

    private static byte[] Key(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, 32);

    public static byte[] Encrypt(byte[] plain, string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var cipher = new byte[plain.Length];
        using (var aes = new AesGcm(Key(password, salt, Iterations), 16)) aes.Encrypt(nonce, plain, cipher, tag, Magic);
        using var output = new MemoryStream();
        output.Write(Magic);
        output.Write(salt);
        output.Write(BitConverter.GetBytes(Iterations));
        output.Write(nonce);
        output.Write(tag);
        output.Write(cipher);
        return output.ToArray();
    }

    public static byte[] Decrypt(byte[] data, string password)
    {
        const int header = 8 + 16 + 4 + 12 + 16;
        if (data.Length < header || !data.AsSpan(0, 8).SequenceEqual(Magic)) throw new InvalidDataException("Ayar yedeği biçimi tanınmadı.");
        var salt = data[8..24];
        var iterations = BitConverter.ToInt32(data, 24);
        if (iterations is < 100_000 or > 10_000_000) throw new InvalidDataException("Ayar yedeği biçimi tanınmadı.");
        var nonce = data[28..40];
        var tag = data[40..56];
        var cipher = data[header..];
        var plain = new byte[cipher.Length];
        using (var aes = new AesGcm(Key(password, salt, iterations), 16)) aes.Decrypt(nonce, cipher, tag, plain, Magic);
        return plain;
    }

    private static byte[] Compress(byte[] data)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize)) gzip.Write(data);
        return output.ToArray();
    }

    private static byte[] Decompress(byte[] data)
    {
        using var input = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
        using var output = new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
    }
}
