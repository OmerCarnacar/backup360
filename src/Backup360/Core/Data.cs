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
    /// <summary>SQL Server tam yedeğinde sistem veritabanları (master, model, msdb) da alınır: oturumlar, SQL Agent işleri ve sunucu ayarları bunlardadır. Fark ve log işinde uygulanmaz.</summary>
    public bool DbSystem { get; set; } = true;
    /// <summary>Adres bir Always On dinleyicisiyse gruptaki bütün sunucular yedeklenir: gruba girmeyen veritabanları bulundukları sunucudan alınır. Kapalı: yalnızca o an bağlanılan sunucu.</summary>
    public bool DbAllServers { get; set; } = true;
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
    /// <summary>Yalnızca bu çalışma için (kaydedilmez): fark ve "yalnızca değişenler" uygulanmaz, her öğenin tam yedeği alınır.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool FullNow { get; set; }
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
        var cs = new SqliteConnectionStringBuilder { DataSource = AppPaths.Database, Pooling = false, DefaultTimeout = 30, ForeignKeys = true }.ToString();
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

    /// <summary>Şemanın sürümü; veritabanında PRAGMA user_version olarak durur. 0: 2026.12.22.1053 ve öncesi.</summary>
    public const int SchemaVersion = 2;

    /// <summary>Tabloları kurar ya da eski sürümün tablolarını yeni şemaya geçirir. Geçiş ya tamamen yapılır ya hiç.</summary>
    public static void Init()
    {
        if (Version() < SchemaVersion)
            Atomic(() =>
            {
                if (Version() >= SchemaVersion) return;   // beklerken başka bir süreç geçirdi
                if (Version() < 1)
                {
                    CreateBase();
                    AddKeys();
                }
                // Sürüm 2: görev planları. Yalnızca yeni tablo; önceki sürüm de bu veritabanını açabilir.
                Exec("CREATE TABLE IF NOT EXISTS plans(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL UNIQUE COLLATE NOCASE, data TEXT NOT NULL)");
                Exec($"PRAGMA user_version={SchemaVersion}");
            });
        TargetStore.ImportLegacy();
    }

    private static long Version() => Query("PRAGMA user_version", r => r.GetInt64(0)).First();

    private static void CreateBase() =>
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

    /// <summary>
    /// Sürüm 1: iş ve kural numaraları bir daha kullanılmaz (AUTOINCREMENT). Önceden silinen işin numarası yeni işe
    /// veriliyor, yeni iş eskisinin geçmişini ve bekleyen log dosyalarını devralıyordu. İşe bağlı satırlar da yabancı
    /// anahtarla bağlanır: iş silinince kendiliğinden silinir, sahipsiz satır kalmaz. Sütunlar aynıdır; önceki sürüm de açabilir.
    /// </summary>
    private static void AddKeys() =>
        Exec("""
            CREATE TABLE jobs_new(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL UNIQUE COLLATE NOCASE, data TEXT NOT NULL);
            INSERT INTO jobs_new(id,name,data) SELECT id,name,data FROM jobs;
            CREATE TABLE rules_new(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL UNIQUE COLLATE NOCASE, data TEXT NOT NULL);
            INSERT INTO rules_new(id,name,data) SELECT id,name,data FROM rules;
            DROP TABLE jobs;
            ALTER TABLE jobs_new RENAME TO jobs;
            DROP TABLE rules;
            ALTER TABLE rules_new RENAME TO rules;
            DELETE FROM sqlite_sequence WHERE name IN ('jobs','rules');
            INSERT INTO sqlite_sequence(name,seq) SELECT 'jobs', COALESCE(MAX(id),0) FROM (
              SELECT id FROM jobs UNION ALL SELECT ref_id FROM runs WHERE kind='job' UNION ALL SELECT ref_id FROM problems WHERE kind='job'
              UNION ALL SELECT job_id FROM backup_files UNION ALL SELECT job_id FROM job_state);
            INSERT INTO sqlite_sequence(name,seq) SELECT 'rules', COALESCE(MAX(id),0) FROM (
              SELECT id FROM rules UNION ALL SELECT ref_id FROM runs WHERE kind='rule' UNION ALL SELECT ref_id FROM problems WHERE kind='rule'
              UNION ALL SELECT rule_id FROM rule_baseline);
            CREATE TABLE job_state_new(
              job_id INTEGER NOT NULL REFERENCES jobs(id) ON DELETE CASCADE, item TEXT NOT NULL COLLATE NOCASE, fingerprint TEXT NOT NULL,
              PRIMARY KEY(job_id, item));
            INSERT INTO job_state_new(job_id,item,fingerprint) SELECT job_id,item,fingerprint FROM job_state WHERE job_id IN (SELECT id FROM jobs);
            DROP TABLE job_state;
            ALTER TABLE job_state_new RENAME TO job_state;
            CREATE TABLE rule_baseline_new(
              rule_id INTEGER NOT NULL REFERENCES rules(id) ON DELETE CASCADE, rel_path TEXT NOT NULL COLLATE NOCASE, size INTEGER NOT NULL, mtime INTEGER NOT NULL,
              PRIMARY KEY(rule_id, rel_path));
            INSERT INTO rule_baseline_new(rule_id,rel_path,size,mtime) SELECT rule_id,rel_path,size,mtime FROM rule_baseline WHERE rule_id IN (SELECT id FROM rules);
            DROP TABLE rule_baseline;
            ALTER TABLE rule_baseline_new RENAME TO rule_baseline;
            """);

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
        // İşin adı işler tablosundan okunur (yeniden adlandırılmış olabilir); kayıttaki ad yalnızca silinmiş iş içindir.
        Query("SELECT f.target,f.base,f.path,f.job_id,COALESCE(j.name,f.job_name),f.size,f.md5,f.created,f.last_check,f.status,f.detail FROM backup_files f LEFT JOIN jobs j ON j.id=f.job_id",
            r => new BackupFile(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetString(4), r.GetInt64(5), r.GetString(6), r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8), r.GetString(9), r.GetString(10)));

    public static string? GetFingerprint(long jobId, string item) =>
        Query("SELECT fingerprint FROM job_state WHERE job_id=$j AND item=$i", r => r.GetString(0), ("$j", jobId), ("$i", item)).FirstOrDefault();

    public static void SetFingerprint(long jobId, string item, string fingerprint) =>
        // İş çalışırken silindiyse kayıt yazılmaz; yabancı anahtar hatası yedeği düşürmez.
        Exec("INSERT INTO job_state(job_id,item,fingerprint) SELECT $j,$i,$f WHERE EXISTS(SELECT 1 FROM jobs WHERE id=$j) ON CONFLICT(job_id,item) DO UPDATE SET fingerprint=$f", ("$j", jobId), ("$i", item), ("$f", fingerprint));

    [ThreadStatic] private static SqliteConnection? _atomic;

    /// <summary>
    /// İçindeki bütün okuma ve yazmaları tek işlemde yapar: hepsi yazılır ya da hiçbiri yazılmaz, araya başka süreç giremez.
    /// Yazma kilidini baştan alır; bu yüzden içinde dosya taraması, ağ ya da await olmamalıdır. İç içe çağrı dıştakine katılır.
    /// </summary>
    public static void Atomic(Action work)
    {
        if (_atomic != null) { work(); return; }
        using var c = Open();
        using var tx = c.BeginTransaction();
        _atomic = c;
        try
        {
            work();
            tx.Commit();
        }
        finally { _atomic = null; }
    }

    private static T Run<T>(string sql, (string Name, object? Value)[] args, Func<SqliteCommand, T> run)
    {
        using var own = _atomic == null ? Open() : null;
        using var cmd = Command(own ?? _atomic!, sql, args);
        return run(cmd);
    }

    public static int Exec(string sql, params (string Name, object? Value)[] args) => Run(sql, args, cmd => cmd.ExecuteNonQuery());

    public static List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params (string Name, object? Value)[] args) => Run(sql, args, cmd =>
    {
        using var r = cmd.ExecuteReader();
        var list = new List<T>();
        while (r.Read()) list.Add(map(r));
        return list;
    });

    public static SqliteCommand Command(SqliteConnection c, string sql, params (string Name, object? Value)[] args)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private static long Insert(string sql, params (string Name, object? Value)[] args) =>
        Run(sql + "; SELECT last_insert_rowid();", args, cmd => (long)cmd.ExecuteScalar()!);

    // ---- ayarlar
    public static string? GetSetting(string key) =>
        Query("SELECT value FROM settings WHERE key=$k", r => r.GetString(0), ("$k", key)).FirstOrDefault();

    public static void SetSetting(string key, string value) =>
        Exec("INSERT INTO settings(key,value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=$v", ("$k", key), ("$v", value));

    /// <summary>Birbirine bağlı ayarları birlikte yazar; yarısı yeni, yarısı eski kalmaz.</summary>
    public static void SetSettings(params (string Key, string Value)[] settings) => Atomic(() =>
    {
        foreach (var (key, value) in settings) SetSetting(key, value);
    });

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

    /// <summary>İşi ve yalnızca ona ait kayıtları siler, açık sorunlarını kapatır. Çalışma geçmişi ve yedek kayıtları kalır.</summary>
    public static void DeleteJob(long id) => Atomic(() =>
    {
        Exec("DELETE FROM jobs WHERE id=$i", ("$i", id));   // job_state yabancı anahtarla birlikte silinir
        Forget("job", id, TaskPlanner.JobTask(id));
        DeleteSetting(WorkHours.Key(id));
    });

    private static void Forget(string kind, long id, string task)
    {
        DeleteSetting(TaskPlanner.SinceKey(task));
        Exec("UPDATE problems SET resolved=$t WHERE resolved IS NULL AND kind=$k AND ref_id=$r", ("$t", Now()), ("$k", kind), ("$r", id));
    }

    public static List<MoveRule> Rules() => Query("SELECT id,data FROM rules ORDER BY name", r => Parse<MoveRule>(r.GetInt64(0), r.GetString(1)));
    public static MoveRule? GetRule(long id) => Query("SELECT id,data FROM rules WHERE id=$i", r => Parse<MoveRule>(r.GetInt64(0), r.GetString(1)), ("$i", id)).FirstOrDefault();

    public static void Save(MoveRule m)
    {
        var data = JsonSerializer.Serialize(m);
        if (m.Id == 0) m.Id = Insert("INSERT INTO rules(name,data) VALUES($n,$d)", ("$n", m.Name), ("$d", data));
        else Exec("UPDATE rules SET name=$n,data=$d WHERE id=$i", ("$n", m.Name), ("$d", data), ("$i", m.Id));
    }

    public static void DeleteRule(long id) => Atomic(() =>
    {
        Exec("DELETE FROM rules WHERE id=$i", ("$i", id));   // rule_baseline yabancı anahtarla birlikte silinir
        Forget("rule", id, TaskPlanner.RuleTask(id));
    });

    public static List<Plan> Plans() => Query("SELECT id,data FROM plans ORDER BY name", r => Parse<Plan>(r.GetInt64(0), r.GetString(1)));
    public static Plan? GetPlan(long id) => Query("SELECT id,data FROM plans WHERE id=$i", r => Parse<Plan>(r.GetInt64(0), r.GetString(1)), ("$i", id)).FirstOrDefault();

    public static void Save(Plan p)
    {
        var data = JsonSerializer.Serialize(p);
        if (p.Id == 0) p.Id = Insert("INSERT INTO plans(name,data) VALUES($n,$d)", ("$n", p.Name), ("$d", data));
        else Exec("UPDATE plans SET name=$n,data=$d WHERE id=$i", ("$n", p.Name), ("$d", data), ("$i", p.Id));
    }

    public static void DeletePlan(long id) => Atomic(() =>
    {
        Exec("DELETE FROM plans WHERE id=$i", ("$i", id));
        Forget("plan", id, TaskPlanner.PlanTask(id));
        Core.Plans.ForgetState(id);
    });

    /// <summary>Kuralın başlangıç içeriğini değiştirir; <see cref="Atomic"/> içinde çağrılır.</summary>
    public static void ReplaceBaseline(long ruleId, List<(string Path, long Size, long Mtime)> files)
    {
        Exec("DELETE FROM rule_baseline WHERE rule_id=$r", ("$r", ruleId));
        if (files.Count == 0) return;
        Run("INSERT OR REPLACE INTO rule_baseline(rule_id,rel_path,size,mtime) VALUES($r,$p,$s,$m)", new (string, object?)[] { ("$r", ruleId), ("$p", ""), ("$s", 0L), ("$m", 0L) }, cmd =>
        {
            foreach (var (path, size, mtime) in files)
            {
                (cmd.Parameters["$p"].Value, cmd.Parameters["$s"].Value, cmd.Parameters["$m"].Value) = (path, size, mtime);
                cmd.ExecuteNonQuery();
            }
            return files.Count;
        });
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
        foreach (var run in Query($"SELECT {RunColumns} FROM runs WHERE status='running' AND kind IN ('job','rule','audit','plan') AND started<$l", MapRun, ("$l", limit)))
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
        // Önce geçici ada yazılır: dışa aktarma yarıda kalırsa önceki dosya bozulmaz.
        var temp = path + AtomicFile.Temporary;
        if (File.Exists(temp)) File.Delete(temp);
        try
        {
            Exec("VACUUM INTO $p", ("$p", temp));
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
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
        // Sayaç veritabanında artırılır: aynı anda denenen iki yanlış parola tek deneme sayılmaz.
        var locked = false;
        Db.Atomic(() =>
        {
            Db.Exec("UPDATE users SET failed=CASE WHEN failed+1>=$m THEN 0 ELSE failed+1 END, locked_until=CASE WHEN failed+1>=$m THEN $l ELSE NULL END WHERE id=$i",
                ("$m", MaxFailures), ("$l", DateTime.UtcNow.AddMinutes(1).ToString("o", CultureInfo.InvariantCulture)), ("$i", u.Id));
            locked = Db.Query("SELECT locked_until IS NOT NULL FROM users WHERE id=$i", r => r.GetBoolean(0), ("$i", u.Id)).FirstOrDefault();
        });
        return locked ? LoginResult.Locked : LoginResult.Invalid;
    }

    public static void ChangePassword(string username, string newPassword)
    {
        Validate(newPassword);
        var (salt, hash) = Derive(newPassword);
        Db.Exec("UPDATE users SET salt=$s,hash=$h,iterations=$i,failed=0,locked_until=NULL WHERE username=$u",
            ("$s", salt), ("$h", hash), ("$i", Iterations), ("$u", username));
    }

    public static void DeleteUser(string username) => Db.Atomic(() =>
    {
        if (Users().Count <= 1) throw new InvalidOperationException("Son kullanıcı silinemez.");
        Db.Exec("DELETE FROM users WHERE username=$u", ("$u", username));
    });

    /// <summary>Parola unutulduğunda: tüm girişleri siler, ilk açılış ekranı yeniden gelir. İşler ve kurallar korunur.</summary>
    public static void ResetLogins() => Db.Exec("DELETE FROM users");
}
