using Backup360.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Backup360.Tests;

/// <summary>Önceki sürümün veritabanı veri kaybetmeden yeni şemaya geçer.</summary>
public class SchemaTests
{
    /// <summary>2026.12.22.1053'ün şeması.</summary>
    private const string Old = """
        CREATE TABLE users(id INTEGER PRIMARY KEY, username TEXT NOT NULL UNIQUE COLLATE NOCASE, salt BLOB NOT NULL, hash BLOB NOT NULL, iterations INTEGER NOT NULL, failed INTEGER NOT NULL DEFAULT 0, locked_until TEXT);
        CREATE TABLE jobs(id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE COLLATE NOCASE, data TEXT NOT NULL);
        CREATE TABLE rules(id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE COLLATE NOCASE, data TEXT NOT NULL);
        CREATE TABLE rule_baseline(rule_id INTEGER NOT NULL, rel_path TEXT NOT NULL COLLATE NOCASE, size INTEGER NOT NULL, mtime INTEGER NOT NULL, PRIMARY KEY(rule_id, rel_path));
        CREATE TABLE runs(id INTEGER PRIMARY KEY, kind TEXT NOT NULL, ref_id INTEGER NOT NULL, name TEXT NOT NULL, started TEXT NOT NULL, ended TEXT, status TEXT NOT NULL, detail TEXT NOT NULL DEFAULT '', bytes INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE settings(key TEXT PRIMARY KEY, value TEXT NOT NULL);
        CREATE TABLE backup_files(target TEXT NOT NULL, base TEXT NOT NULL, path TEXT NOT NULL, job_id INTEGER NOT NULL, job_name TEXT NOT NULL, size INTEGER NOT NULL, md5 TEXT NOT NULL, created TEXT NOT NULL, last_check TEXT, status TEXT NOT NULL DEFAULT 'unknown', detail TEXT NOT NULL DEFAULT '', PRIMARY KEY(target, base, path));
        CREATE TABLE job_state(job_id INTEGER NOT NULL, item TEXT NOT NULL COLLATE NOCASE, fingerprint TEXT NOT NULL, PRIMARY KEY(job_id, item));
        CREATE TABLE targets(name TEXT PRIMARY KEY COLLATE NOCASE, type TEXT NOT NULL, data TEXT NOT NULL);
        CREATE TABLE problems(id INTEGER PRIMARY KEY, time TEXT NOT NULL, kind TEXT NOT NULL, ref_id INTEGER NOT NULL, name TEXT NOT NULL, item TEXT NOT NULL, level TEXT NOT NULL, message TEXT NOT NULL, resolved TEXT);
        INSERT INTO jobs VALUES(1,'Gece','{"Name":"Gece","Keep":4}'),(3,'Arsiv','{"Name":"Arsiv","Keep":9}');
        INSERT INTO rules VALUES(2,'Tasi','{"Name":"Tasi"}');
        INSERT INTO rule_baseline VALUES(2,'a.txt',1,2),(8,'b.txt',1,2);
        INSERT INTO job_state VALUES(1,'Stok','p1'),(3,'Muhasebe','p3'),(7,'Silinmis','p7');
        INSERT INTO runs(kind,ref_id,name,started,status) VALUES('job',9,'Silinmis','2026-12-01 01:00:00','success'),('rule',5,'Silinmis','2026-12-01 01:00:00','success');
        INSERT INTO settings VALUES('theme','light');
        INSERT INTO backup_files(target,base,path,job_id,job_name,size,md5,created) VALUES('nas','Backup360/Gece','Stok.7z',1,'Gece',10,'x','2026-12-01 01:00:00');
        """;

    private static void Recreate(string sql)
    {
        File.Delete(AppPaths.Database);
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = AppPaths.Database, Pooling = false }.ToString());
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static long Version() => Db.Query("PRAGMA user_version", r => r.GetInt64(0)).Single();

    [Fact]
    public void Old_database_is_converted_without_losing_records()
    {
        using var s = new Sandbox();
        Recreate(Old);
        Parallel.For(0, 4, _ => Db.Init());   // pano ve görevler aynı anda açılabilir
        Db.Init();

        Assert.Equal(Db.SchemaVersion, Version());
        Assert.Equal(new[] { (3L, "Arsiv", 9), (1L, "Gece", 4) }, Db.Jobs().Select(j => (j.Id, j.Name, j.Keep)));
        Assert.Equal(2, Db.Rules().Single().Id);
        Assert.Equal("p1", Db.GetFingerprint(1, "stok"));
        Assert.Equal("p3", Db.GetFingerprint(3, "Muhasebe"));
        Assert.Null(Db.GetFingerprint(7, "Silinmis"));   // sahipsiz satır taşınmaz
        Assert.Equal(1, Db.Query("SELECT COUNT(*) FROM rule_baseline", r => r.GetInt32(0)).Single());
        Assert.Equal("light", Db.GetSetting("theme"));
        Assert.Single(Db.BackupFiles());
        Assert.Equal(2, Db.RecentRuns().Count);
        Assert.Empty(Db.Query("PRAGMA foreign_key_check", _ => 1));
        Assert.Equal("ok", Db.Query("PRAGMA integrity_check", r => r.GetString(0)).Single());

        // Geçmişte 9 numaralı iş ve 8 numaralı kural izi vardı: numaraları yeniden verilmez.
        var job = new Job { Name = "Yeni" };
        Db.Save(job);
        Assert.Equal(10, job.Id);
        var rule = new MoveRule { Name = "Yeni" };
        Db.Save(rule);
        Assert.Equal(9, rule.Id);

        Db.DeleteJob(1);
        Assert.Null(Db.GetFingerprint(1, "Stok"));
        Db.SetFingerprint(1, "Stok", "geç");   // iş çalışırken silindi: hata vermez, satır da kalmaz
        Assert.Null(Db.GetFingerprint(1, "Stok"));
    }

    [Fact]
    public void Failed_conversion_leaves_the_old_database_untouched()
    {
        using var s = new Sandbox();
        Recreate(Old + "CREATE TABLE rule_baseline_new(x);");   // geçişin son adımı düşer
        Assert.Throws<SqliteException>(Db.Init);
        Assert.Equal(0, Version());
        Assert.Equal(2, Db.Jobs().Count);
        Assert.Equal(3, Db.Query("SELECT COUNT(*) FROM job_state", r => r.GetInt32(0)).Single());
        Assert.DoesNotContain("jobs_new", Db.Query("SELECT name FROM sqlite_master", r => r.GetString(0)));
    }

    [Fact]
    public void Atomic_block_writes_all_or_nothing()
    {
        using var s = new Sandbox();
        Db.SetSettings(("a", "1"), ("b", "1"));
        Assert.Throws<InvalidOperationException>(() => Db.Atomic(() =>
        {
            Db.SetSettings(("a", "2"), ("b", "2"));   // iç içe çağrı dıştakine katılır
            Assert.Equal("2", Db.GetSetting("a"));
            throw new InvalidOperationException();
        }));
        Assert.Equal(("1", "1"), (Db.GetSetting("a"), Db.GetSetting("b")));
        Db.SetSetting("a", "3");
        Assert.Equal("3", Db.GetSetting("a"));
    }

    [Fact]
    public void Rule_and_its_starting_files_are_saved_together()
    {
        using var s = new Sandbox();
        var rule = new MoveRule { Name = "Tasi", Source = s.Tree("gelen"), Target = Path.Combine(s.Root, "giden") };
        MoveEngine.SaveRule(rule, true);
        Assert.Equal(2, Db.Query("SELECT COUNT(*) FROM rule_baseline", r => r.GetInt32(0)).Single());

        var same = new MoveRule { Name = "tasi", Source = rule.Source, Target = rule.Target };
        Assert.Throws<SqliteException>(() => MoveEngine.SaveRule(same, true));
        Assert.Equal(0, same.Id);
        Assert.Single(Db.Rules());

        Db.DeleteRule(rule.Id);
        Assert.Equal(0, Db.Query("SELECT COUNT(*) FROM rule_baseline", r => r.GetInt32(0)).Single());
    }

    [Fact]
    public void File_is_replaced_only_when_the_new_one_is_complete()
    {
        using var s = new Sandbox();
        var (source, target) = (Path.Combine(s.Root, "yeni.txt"), Path.Combine(s.Root, "eski.txt"));
        File.WriteAllText(source, "yeni");
        File.WriteAllText(target, "eski");
        var time = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(source, time);
        File.SetAttributes(source, FileAttributes.ReadOnly);

        Assert.Throws<IOException>(() => AtomicFile.Copy(source, target, true, _ => throw new IOException()));
        Assert.Equal("eski", File.ReadAllText(target));
        Assert.False(File.Exists(target + AtomicFile.Temporary));

        AtomicFile.Copy(source, target);
        Assert.Equal("yeni", File.ReadAllText(target));
        Assert.Equal(time, File.GetLastWriteTimeUtc(target));
        File.SetAttributes(source, FileAttributes.Normal);
        File.SetAttributes(target, FileAttributes.Normal);
    }

    [Fact]
    public void Half_copied_pending_log_is_not_sent()
    {
        using var s = new Sandbox();
        var job = new Job { Id = 1, Name = "Log" };
        var file = Path.Combine(s.Root, "Stok_LOG_20261222-010000.7z");
        File.WriteAllText(file, "log");
        Assert.True(PendingLogs.Keep(job, "2026-12-22", file, _ => { }));
        File.WriteAllText(Path.Combine(PendingLogs.Folder(1), "2026-12-22", "Stok_LOG_20261222-011500.7z" + AtomicFile.Temporary), "yarı");
        Assert.Equal("2026-12-22/Stok_LOG_20261222-010000.7z", Assert.Single(PendingLogs.List(job)).Relative);
    }
}
