using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Backup360.Core;

public sealed class Schedule
{
    public string Type { get; set; } = "none";   // none | minutes | hourly | daily | weekly
    public int Interval { get; set; } = 1;
    public string Time { get; set; } = "02:00";
    public string Days { get; set; } = "Monday";

    private static readonly Dictionary<string, string> DayNames = new()
    {
        ["Monday"] = "Pzt", ["Tuesday"] = "Sal", ["Wednesday"] = "Çar", ["Thursday"] = "Per",
        ["Friday"] = "Cum", ["Saturday"] = "Cmt", ["Sunday"] = "Paz",
    };

    public string Describe() => Type switch
    {
        "minutes" => $"{Interval} dakikada bir",
        "hourly" => $"{Interval} saatte bir",
        "daily" => $"Her gün {Time}",
        "weekly" => $"{string.Join(", ", Days.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(d => DayNames.GetValueOrDefault(d, d)))} {Time}",
        _ => "Elle",
    };
}

public sealed class Job
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public List<string> Sources { get; set; } = new();
    public List<string> Formats { get; set; } = new() { "7z" };
    public int Level { get; set; } = 9;   // 1-9; varsayılan en yüksek sıkıştırma
    public string? PasswordEnc { get; set; }
    public string RemoteFolder { get; set; } = "Backup360";
    public int Keep { get; set; } = 7;
    /// <summary>archive: tek arşiv · dated: her alt klasöre tarihli arşiv · mirror: sıkıştırmadan birebir</summary>
    public string Mode { get; set; } = "archive";
    public string Group { get; set; } = "Genel";
    public string SyncKind { get; set; } = "folder";   // folder | sql
    public long SyncFromJob { get; set; }   // SQL eşitlemede yedekleri alınacak iş
    public bool UseDateFolder { get; set; } = true;   // false: alt klasörler çalıştırma başına tek klasöre yazılır (gg-aa-yyyy_ss_dd)
    public string DatedOutput { get; set; } = "archive";   // archive: sıkıştırılmış | folder: klasör olarak
    public int DaysFilter { get; set; }   // >0 ise yalnızca son N günde değişen alt klasörler
    public int KeepDays { get; set; }     // >0 ise N günden eski yedekler silinir
    public bool OnePerDay { get; set; }   // aynı gün içinde her öğenin yalnızca en son yedeği kalır
    /// <summary>Yerel hedefte yer kalmazsa işin en eski yedekleri sırayla silinir; her öğenin en yeni yedeği korunur.</summary>
    public bool DeleteOldestWhenFull { get; set; }
    public bool Differential { get; set; }   // tam + fark yedeği (yalnızca sıkıştırılmış yedeklerde)
    public int FullEveryDays { get; set; } = 7;   // fark açıkken tam yedek kaç günde bir alınır
    public List<string> Targets { get; set; } = new();
    public string DateBy { get; set; } = "run";   // run | folder
    public bool OnlyChanged { get; set; } = true;
    public bool MirrorDelete { get; set; }

    // Veritabanı yedeği (Mode = "database")
    public string DbEngine { get; set; } = "mssql";   // mssql | mysql | sqlite
    public string DbServer { get; set; } = "";
    public int DbPort { get; set; }
    public string DbAuth { get; set; } = "windows";   // windows | sql
    public string DbUser { get; set; } = "";
    public string? DbPasswordEnc { get; set; }
    public bool DbAll { get; set; } = true;
    public List<string> DbNames { get; set; } = new();
    public string DbType { get; set; } = "full";      // full | diff | log
    public bool DbCopyOnly { get; set; } = true;
    public bool DbRestoreTest { get; set; }   // Yedeği geçici veritabanına geri yükleyip CHECKDB çalıştır
    public string DbBackupDir { get; set; } = "";
    /// <summary>Hedefteki klasör adı; boşsa iş adı kullanılır. Tam, fark ve log işleri aynı klasöre yazsın diye plan tarafından doldurulur: geri yükleme zinciri aynı klasörde aranır.</summary>
    public string FolderName { get; set; } = "";
    public string DbAgPolicy { get; set; } = "preferred";   // preferred | current
    public bool DbMultiSubnet { get; set; }
    public List<string> Excludes { get; set; } = new();
    /// <summary>
    /// Tarih bazlı (klasör klasör) işte yedeklenmeyecek öğeler: kaynak klasörün alt klasörleri ve "_KokDosyalar".
    /// Kaynağa sonradan eklenen klasör listede olmadığı için yedeklenir. Boş: hepsi (önceki davranış).
    /// </summary>
    public List<string> ItemsOff { get; set; } = new();
    /// <summary>Öncelik sırası: listedeki öğeler bu sırayla, önce sıkıştırılıp gönderilir; listede olmayanlar sonra, ada göre. Boş: ada göre (önceki davranış).</summary>
    public List<string> ItemOrder { get; set; } = new();
    /// <summary>Tarih bazlı işte kaynak klasörün kendi dosyaları tek tek (her biri ayrı arşiv) yedeklenir; seçilip sıralanabilir. Kapalı: hepsi tek "_KokDosyalar" arşivinde (önceki davranış).</summary>
    public bool EachFile { get; set; }
    public Schedule Schedule { get; set; } = new();
    /// <summary>Yedek gecikti alarmı: 0 = zamanlamaya göre otomatik, &gt;0 = bu kadar saat başarılı yedek yoksa, &lt;0 = kapalı.</summary>
    public int AlertHours { get; set; }
    /// <summary>Düşük etki modu: 7-Zip düşük öncelikle ve çekirdeklerin yarısıyla çalışır, SQL Server yedeği sunucuda sıkıştırılır.</summary>
    public bool LowImpact { get; set; }
    /// <summary>
    /// SQL Server'ın zaten sıkıştırdığı yedek (.bak, .trn) arşive konmadan, olduğu gibi gönderilir. Parolalı işte ve SQL Server'ın
    /// sıkıştıramadığı yedekte (Express) uygulanmaz, seçili biçim kullanılır. Kapalı: her yedek arşivlenir (önceki davranış).
    /// </summary>
    public bool RawSql { get; set; }
}

public sealed class MoveRule
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string Group { get; set; } = "Genel";
    public string Source { get; set; } = "";
    public string Target { get; set; } = "";
    public bool Recursive { get; set; } = true;
    public string Pattern { get; set; } = "*";
    public string Conflict { get; set; } = "rename";   // rename | skip | overwrite
    public bool OnlyNew { get; set; } = true;
    public int StableSeconds { get; set; } = 10;
    public Schedule Schedule { get; set; } = new() { Type = "minutes", Interval = 5 };
}

public sealed record RunRecord(long Id, string Kind, long RefId, string Name, string Started, string? Ended, string Status, string Detail, long Bytes);

/// <summary>Bir işin tek güne ait yedek özeti; durum o günün en son çalışmasıdır.</summary>
public sealed record DayRuns(DateTime Day, string LastTime, int Count, long Bytes, string Status);

public static class Db
{
    public static SqliteConnection Open()
    {
        // Havuzlama kapalı ve WAL yok: veritabanı her zaman tek dosyadır, kopyalanıp taşınabilir.
        var cs = new SqliteConnectionStringBuilder { DataSource = AppPaths.Database, Pooling = false, DefaultTimeout = 30 }.ToString();
        var waited = TimeSpan.Zero;
        for (var attempt = 1; ; attempt++)
        {
            var c = new SqliteConnection(cs);
            c.Open();
            // Dosyayı başka bir araç (ör. klasörü sıkıştıran 7-Zip) yazmaya kapalı tutarken SQLite sessizce salt okunur açar;
            // o bağlantıyla yapılan her yazma "readonly database" hatası verir. Araç dosyayı bırakana kadar yeniden denenir.
            if (SQLitePCL.raw.sqlite3_db_readonly(c.Handle, "main") != 1 || waited >= HeldTimeout) return c;
            c.Dispose();
            var pause = TimeSpan.FromMilliseconds(Math.Min(2000, 250 * attempt));
            Thread.Sleep(pause);
            waited += pause;
        }
    }

    /// <summary>Veritabanı dosyası başka bir süreçte yazmaya kapalıyken en çok bu kadar beklenir.</summary>
    private static readonly TimeSpan HeldTimeout = TimeSpan.FromMinutes(2);

    public static void Init()
    {
        Exec("""
            CREATE TABLE IF NOT EXISTS users(
              id INTEGER PRIMARY KEY, username TEXT NOT NULL UNIQUE COLLATE NOCASE,
              salt BLOB NOT NULL, hash BLOB NOT NULL, iterations INTEGER NOT NULL,
              failed INTEGER NOT NULL DEFAULT 0, locked_until TEXT);
            CREATE TABLE IF NOT EXISTS jobs(id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE COLLATE NOCASE, data TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS rules(id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE COLLATE NOCASE, data TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS rule_baseline(
              rule_id INTEGER NOT NULL, rel_path TEXT NOT NULL COLLATE NOCASE, size INTEGER NOT NULL, mtime INTEGER NOT NULL,
              PRIMARY KEY(rule_id, rel_path));
            CREATE TABLE IF NOT EXISTS runs(
              id INTEGER PRIMARY KEY, kind TEXT NOT NULL, ref_id INTEGER NOT NULL, name TEXT NOT NULL,
              started TEXT NOT NULL, ended TEXT, status TEXT NOT NULL, detail TEXT NOT NULL DEFAULT '', bytes INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX IF NOT EXISTS ix_runs_ref ON runs(kind, ref_id, id);
            CREATE TABLE IF NOT EXISTS settings(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS backup_files(
              target TEXT NOT NULL, base TEXT NOT NULL, path TEXT NOT NULL, job_id INTEGER NOT NULL, job_name TEXT NOT NULL,
              size INTEGER NOT NULL, md5 TEXT NOT NULL, created TEXT NOT NULL, last_check TEXT, status TEXT NOT NULL DEFAULT 'unknown', detail TEXT NOT NULL DEFAULT '',
              PRIMARY KEY(target, base, path));
            CREATE INDEX IF NOT EXISTS ix_backup_files_job ON backup_files(job_id, created);
            CREATE TABLE IF NOT EXISTS job_state(job_id INTEGER NOT NULL, item TEXT NOT NULL COLLATE NOCASE, fingerprint TEXT NOT NULL, PRIMARY KEY(job_id, item));
            CREATE TABLE IF NOT EXISTS targets(name TEXT PRIMARY KEY COLLATE NOCASE, type TEXT NOT NULL, data TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS problems(
              id INTEGER PRIMARY KEY, time TEXT NOT NULL, kind TEXT NOT NULL, ref_id INTEGER NOT NULL, name TEXT NOT NULL,
              item TEXT NOT NULL, level TEXT NOT NULL, message TEXT NOT NULL, resolved TEXT);
            CREATE INDEX IF NOT EXISTS ix_problems_open ON problems(resolved, kind, ref_id);
            """);
        TargetStore.ImportLegacy();
    }

    private static string Now() => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public static void RecordBackup(string target, string folder, string path, long jobId, string jobName, long size, string md5) =>
        Exec("INSERT OR REPLACE INTO backup_files(target,base,path,job_id,job_name,size,md5,created,status) VALUES($t,$b,$p,$j,$n,$s,$m,$c,'unknown')",
            ("$t", target), ("$b", folder), ("$p", path), ("$j", jobId), ("$n", jobName), ("$s", size), ("$m", md5), ("$c", Now()));

    public static void ForgetBackup(string target, string folder, string path) =>
        Exec("DELETE FROM backup_files WHERE target=$t AND base=$b AND path=$p", ("$t", target), ("$b", folder), ("$p", path));

    /// <summary>İşin arşivlenmeden gönderilmiş SQL yedeği (.bak, .trn) kaydı var mı.</summary>
    public static bool HasRawBackups(long jobId)
    {
        try { return Query("SELECT 1 FROM backup_files WHERE job_id=$j AND (path LIKE '%.bak' OR path LIKE '%.trn') LIMIT 1", _ => 1, ("$j", jobId)).Count > 0; }
        catch (SqliteException) { return false; }
    }

    public static void ForgetMissingBackups() => Exec("DELETE FROM backup_files WHERE status='missing'");

    public static void UpdateBackupCheck(BackupFile f, string status, string detail) =>
        Exec("UPDATE backup_files SET last_check=$l,status=$s,detail=$d WHERE target=$t AND base=$b AND path=$p",
            ("$l", Now()), ("$s", status), ("$d", detail), ("$t", f.Target), ("$b", f.Base), ("$p", f.Path));

    public static List<BackupFile> BackupFiles() =>
        Query("SELECT target,base,path,job_id,job_name,size,md5,created,last_check,status,detail FROM backup_files",
            r => new BackupFile(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetString(4), r.GetInt64(5), r.GetString(6), r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8), r.GetString(9), r.GetString(10)));

    public static string? GetFingerprint(long jobId, string item) =>
        Query("SELECT fingerprint FROM job_state WHERE job_id=$j AND item=$i", r => r.GetString(0), ("$j", jobId), ("$i", item)).FirstOrDefault();

    public static void SetFingerprint(long jobId, string item, string fingerprint) =>
        Exec("INSERT INTO job_state(job_id,item,fingerprint) VALUES($j,$i,$f) ON CONFLICT(job_id,item) DO UPDATE SET fingerprint=$f", ("$j", jobId), ("$i", item), ("$f", fingerprint));

    public static int Exec(string sql, params (string Name, object? Value)[] args)
    {
        using var c = Open();
        using var cmd = Command(c, sql, args);
        return cmd.ExecuteNonQuery();
    }

    public static List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params (string Name, object? Value)[] args)
    {
        using var c = Open();
        using var cmd = Command(c, sql, args);
        using var r = cmd.ExecuteReader();
        var list = new List<T>();
        while (r.Read()) list.Add(map(r));
        return list;
    }

    public static SqliteCommand Command(SqliteConnection c, string sql, params (string Name, object? Value)[] args)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private static long Insert(string sql, params (string Name, object? Value)[] args)
    {
        using var c = Open();
        using var cmd = Command(c, sql + "; SELECT last_insert_rowid();", args);
        return (long)cmd.ExecuteScalar()!;
    }

    // ---- ayarlar
    public static string? GetSetting(string key) =>
        Query("SELECT value FROM settings WHERE key=$k", r => r.GetString(0), ("$k", key)).FirstOrDefault();

    public static void SetSetting(string key, string value) =>
        Exec("INSERT INTO settings(key,value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=$v", ("$k", key), ("$v", value));

    public static void DeleteSetting(string key) => Exec("DELETE FROM settings WHERE key=$k", ("$k", key));

    // ---- işler ve kurallar
    private static T Parse<T>(long id, string json) where T : class
    {
        var item = JsonSerializer.Deserialize<T>(json)!;
        typeof(T).GetProperty("Id")!.SetValue(item, id);
        return item;
    }

    public static List<Job> Jobs() => Query("SELECT id,data FROM jobs ORDER BY name", r => Parse<Job>(r.GetInt64(0), r.GetString(1)));
    public static Job? GetJob(long id) => Query("SELECT id,data FROM jobs WHERE id=$i", r => Parse<Job>(r.GetInt64(0), r.GetString(1)), ("$i", id)).FirstOrDefault();

    public static void Save(Job j)
    {
        var data = JsonSerializer.Serialize(j);
        if (j.Id == 0) j.Id = Insert("INSERT INTO jobs(name,data) VALUES($n,$d)", ("$n", j.Name), ("$d", data));
        else Exec("UPDATE jobs SET name=$n,data=$d WHERE id=$i", ("$n", j.Name), ("$d", data), ("$i", j.Id));
    }

    public static void DeleteJob(long id)
    {
        Exec("DELETE FROM job_state WHERE job_id=$i", ("$i", id));
        Exec("DELETE FROM jobs WHERE id=$i", ("$i", id));
    }

    public static List<MoveRule> Rules() => Query("SELECT id,data FROM rules ORDER BY name", r => Parse<MoveRule>(r.GetInt64(0), r.GetString(1)));
    public static MoveRule? GetRule(long id) => Query("SELECT id,data FROM rules WHERE id=$i", r => Parse<MoveRule>(r.GetInt64(0), r.GetString(1)), ("$i", id)).FirstOrDefault();

    public static void Save(MoveRule m)
    {
        var data = JsonSerializer.Serialize(m);
        if (m.Id == 0) m.Id = Insert("INSERT INTO rules(name,data) VALUES($n,$d)", ("$n", m.Name), ("$d", data));
        else Exec("UPDATE rules SET name=$n,data=$d WHERE id=$i", ("$n", m.Name), ("$d", data), ("$i", m.Id));
    }

    public static void DeleteRule(long id)
    {
        Exec("DELETE FROM rule_baseline WHERE rule_id=$i", ("$i", id));
        Exec("DELETE FROM rules WHERE id=$i", ("$i", id));
    }

    // ---- çalıştırma geçmişi
    public static long StartRun(string kind, long refId, string name) =>
        Insert("INSERT INTO runs(kind,ref_id,name,started,status) VALUES($k,$r,$n,$s,'running')",
            ("$k", kind), ("$r", refId), ("$n", name), ("$s", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)));

    public static void FinishRun(long id, string status, string detail, long bytes) =>
        Exec("UPDATE runs SET ended=$e,status=$s,detail=$d,bytes=$b WHERE id=$i",
            ("$e", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)), ("$s", status), ("$d", detail), ("$b", bytes), ("$i", id));

    public const string Interrupted = "Çalışma yarıda kesildi: uygulama veya bilgisayar kapandı.";

    /// <summary>Bir işin bitiş kaydı yazılamamış çalışmalarını kapatır.</summary>
    public static int CloseOrphanRuns(string kind, long refId) =>
        Exec("UPDATE runs SET ended=$e,status='failed',detail=$d WHERE kind=$k AND ref_id=$r AND status='running'",
            ("$e", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)), ("$d", Interrupted), ("$k", kind), ("$r", refId));

    /// <summary>
    /// İşin olağan süresi: son beş başarılı ya da uyarılı çalışmanın ortanca süresi (saniye); geçmiş yoksa -1.
    /// Canlı kartta toplam kalan süre bundan tahmin edilir.
    /// </summary>
    public static double TypicalRunSeconds(string kind, long refId)
    {
        var list = Query("SELECT started, ended FROM runs WHERE kind=$k AND ref_id=$r AND status IN ('success','warning') AND ended IS NOT NULL ORDER BY id DESC LIMIT 5",
                r => DateTime.TryParse(r.GetString(0), CultureInfo.InvariantCulture, DateTimeStyles.None, out var s) && DateTime.TryParse(r.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.None, out var e) ? (e - s).TotalSeconds : -1,
                ("$k", kind), ("$r", refId))
            .Where(x => x > 0).Order().ToList();
        return list.Count == 0 ? -1 : list[list.Count / 2];
    }

    /// <summary>Zorla durdurulan işin açık çalışmasını "iptal" olarak kapatır ve notu çalışma günlüğüne ekler.</summary>
    public static void ForceCancelRuns(string kind, long refId, string note)
    {
        var now = DateTime.Now;
        foreach (var run in Query($"SELECT {RunColumns} FROM runs WHERE kind=$k AND ref_id=$r AND status='running'", MapRun, ("$k", kind), ("$r", refId)))
        {
            Exec("UPDATE runs SET ended=$e,status='canceled',detail=$d WHERE id=$i AND status='running'",
                ("$e", now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)), ("$d", note), ("$i", run.Id));
            try { File.AppendAllText(RunLog.RunFile(run.Id), $"{now:yyyy-MM-dd HH:mm:ss}  {note}{Environment.NewLine}"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Canlı süreci kalmamış çalışmaları kapatır. Yeni başlayan iş etkilenmesin diye son iki dakika atlanır.</summary>
    public static int CloseOrphanRuns(ICollection<string> liveKeys)
    {
        var limit = DateTime.Now.AddMinutes(-2).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var closed = 0;
        foreach (var run in Query($"SELECT {RunColumns} FROM runs WHERE status='running' AND kind IN ('job','rule','audit') AND started<$l", MapRun, ("$l", limit)))
        {
            if (liveKeys.Contains($"{run.Kind}-{run.RefId}")) continue;
            closed += Exec("UPDATE runs SET ended=$e,status='failed',detail=$d WHERE id=$i AND status='running'",
                ("$e", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)), ("$d", Interrupted), ("$i", run.Id));
        }
        return closed;
    }

    public static void DeleteRun(long id) => Exec("DELETE FROM runs WHERE id=$i", ("$i", id));

    private static RunRecord MapRun(SqliteDataReader r) => new(
        r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetString(3), r.GetString(4),
        r.IsDBNull(5) ? null : r.GetString(5), r.GetString(6), r.GetString(7), r.GetInt64(8));

    private const string RunColumns = "id,kind,ref_id,name,started,ended,status,detail,bytes";

    public static List<RunRecord> RecentRuns(int limit = 300) =>
        Query($"SELECT {RunColumns} FROM runs ORDER BY id DESC LIMIT $l", MapRun, ("$l", limit));

    public static List<RunRecord> RunsOf(string kind, long refId, int limit = 30) =>
        Query($"SELECT {RunColumns} FROM runs WHERE kind=$k AND ref_id=$r ORDER BY id DESC LIMIT $l", MapRun, ("$k", kind), ("$r", refId), ("$l", limit));

    /// <summary>İşin hedeflere gönderilmiş yedekleri, en yenisi önce.</summary>
    public static List<(string Created, string Target, string Path, long Size, string Status)> BackupsOf(long jobId, int limit = 500) =>
        Query("SELECT created,target,base,path,size,status FROM backup_files WHERE job_id=$j ORDER BY created DESC LIMIT $l",
            r => (r.GetString(0), r.GetString(1), (r.GetString(2).Length > 0 ? r.GetString(2) + "/" : "") + r.GetString(3), r.GetInt64(4), r.GetString(5)),
            ("$j", jobId), ("$l", limit));

    public static RunRecord? LastRun(string kind, long refId) =>
        Query($"SELECT {RunColumns} FROM runs WHERE kind=$k AND ref_id=$r ORDER BY id DESC LIMIT 1", MapRun, ("$k", kind), ("$r", refId)).FirstOrDefault();

    public static List<DayRuns> Days(string kind, long refId, int days = 5) =>
        SummarizeDays(Query($"SELECT {RunColumns} FROM runs WHERE kind=$k AND ref_id=$r AND status<>'running' ORDER BY id DESC LIMIT 500", MapRun, ("$k", kind), ("$r", refId)), days);

    public static List<DayRuns> SummarizeDays(IEnumerable<RunRecord> runs, int days) =>
        runs.Where(r => r.Status != "running")
            .GroupBy(r => r.Started[..10])
            .OrderByDescending(g => g.Key, StringComparer.Ordinal)
            .Take(days)
            .Select(g =>
            {
                var latest = g.OrderByDescending(r => r.Started, StringComparer.Ordinal).ThenByDescending(r => r.Id).First();
                return new DayRuns(DateTime.ParseExact(g.Key, "yyyy-MM-dd", CultureInfo.InvariantCulture), latest.Started[11..16], g.Count(), g.Sum(r => r.Bytes), latest.Status);
            })
            .ToList();

    /// <summary>Çalışan uygulamayı durdurmadan veritabanının tutarlı bir kopyasını üretir.</summary>
    public static void ExportTo(string path)
    {
        if (File.Exists(path)) File.Delete(path);
        Exec("VACUUM INTO $p", ("$p", path));
    }
}

public enum LoginResult { Ok, Invalid, Locked }

public static class Auth
{
    private const int Iterations = 310_000;
    private const int MaxFailures = 5;
    public const int MinPasswordLength = 8;

    private static (byte[] Salt, byte[] Hash) Derive(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        return (salt, Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32));
    }

    public static bool HasUsers() => Db.Query("SELECT 1 FROM users LIMIT 1", r => 1).Count > 0;
    public static List<string> Users() => Db.Query("SELECT username FROM users ORDER BY username", r => r.GetString(0));

    public static void AddUser(string username, string password)
    {
        username = username.Trim();
        if (username.Length == 0) throw new ArgumentException("Kullanıcı adı boş olamaz.");
        Validate(password);
        if (Users().Contains(username, StringComparer.OrdinalIgnoreCase)) throw new ArgumentException("Bu kullanıcı adı zaten var.");
        var (salt, hash) = Derive(password);
        Db.Exec("INSERT INTO users(username,salt,hash,iterations) VALUES($u,$s,$h,$i)", ("$u", username), ("$s", salt), ("$h", hash), ("$i", Iterations));
    }

    private static void Validate(string password)
    {
        if (password.Length < MinPasswordLength) throw new ArgumentException($"Parola en az {MinPasswordLength} karakter olmalı.");
    }

    public static LoginResult Login(string username, string password)
    {
        var row = Db.Query("SELECT id,salt,hash,iterations,failed,locked_until FROM users WHERE username=$u",
            r => (Id: r.GetInt64(0), Salt: (byte[])r[1], Hash: (byte[])r[2], Iter: r.GetInt32(3), Failed: r.GetInt32(4), Locked: r.IsDBNull(5) ? null : r.GetString(5)),
            ("$u", username.Trim())).Cast<(long Id, byte[] Salt, byte[] Hash, int Iter, int Failed, string? Locked)?>().FirstOrDefault();

        if (row is not { } u)
        {
            // Bilinmeyen kullanıcıda da aynı süre harcansın: kullanıcı adı yoklanamasın.
            Rfc2898DeriveBytes.Pbkdf2(password, new byte[16], Iterations, HashAlgorithmName.SHA256, 32);
            return LoginResult.Invalid;
        }
        if (u.Locked != null && DateTime.Parse(u.Locked, CultureInfo.InvariantCulture) > DateTime.UtcNow) return LoginResult.Locked;

        var hash = Rfc2898DeriveBytes.Pbkdf2(password, u.Salt, u.Iter, HashAlgorithmName.SHA256, 32);
        if (CryptographicOperations.FixedTimeEquals(hash, u.Hash))
        {
            Db.Exec("UPDATE users SET failed=0,locked_until=NULL WHERE id=$i", ("$i", u.Id));
            return LoginResult.Ok;
        }
        var failed = u.Failed + 1;
        var lockUntil = failed >= MaxFailures ? DateTime.UtcNow.AddMinutes(1).ToString("o", CultureInfo.InvariantCulture) : null;
        Db.Exec("UPDATE users SET failed=$f,locked_until=$l WHERE id=$i", ("$f", failed >= MaxFailures ? 0 : failed), ("$l", lockUntil), ("$i", u.Id));
        return lockUntil != null ? LoginResult.Locked : LoginResult.Invalid;
    }

    public static void ChangePassword(string username, string newPassword)
    {
        Validate(newPassword);
        var (salt, hash) = Derive(newPassword);
        Db.Exec("UPDATE users SET salt=$s,hash=$h,iterations=$i,failed=0,locked_until=NULL WHERE username=$u",
            ("$s", salt), ("$h", hash), ("$i", Iterations), ("$u", username));
    }

    public static void DeleteUser(string username)
    {
        if (Users().Count <= 1) throw new InvalidOperationException("Son kullanıcı silinemez.");
        Db.Exec("DELETE FROM users WHERE username=$u", ("$u", username));
    }

    /// <summary>Parola unutulduğunda: tüm girişleri siler, ilk açılış ekranı yeniden gelir. İşler ve kurallar korunur.</summary>
    public static void ResetLogins() => Db.Exec("DELETE FROM users");
}
