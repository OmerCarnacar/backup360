using System.Globalization;
using System.Runtime.CompilerServices;
using Backup360.Core;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Backup360.Tests;

/// <summary>Yeniden deneme beklemeleri testlerde sıfırdır.</summary>
internal static class FastRetries
{
    [ModuleInitializer]
    internal static void Set()
    {
        BackupRunner.PauseScale = 0;
        // Testler, çalıştıkları makinede SQL Server kurulu olup olmamasından etkilenmez.
        CpuLimit.SqlServerOverride = false;
    }
}

/// <summary>Tek bir arıza çalışmanın tamamını düşürmemeli.</summary>
public class ResilienceTests
{
    private const string LocalDb = @"(localdb)\MSSQLLocalDB";

    private static async Task<int> Sql(string sql, string db = "master")
    {
        await using var c = new SqlConnection($@"Server={LocalDb};Integrated Security=true;Database={db};Pooling=false");
        await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 120 };
        return await cmd.ExecuteScalarAsync() is int n ? n : 0;
    }

    private static Task Drop(string db) => Sql($"IF DB_ID('{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}] END");

    private static void Point(string name, string path) => TargetStore.Save(new TargetDefinition { Name = name, Type = "alias", Auth = "none", Path = path });

    /// <summary>Klasör yerine dosya: bu hedefe hiçbir şey yazılamaz.</summary>
    private static string Broken(Sandbox s)
    {
        var file = Path.Combine(s.Root, "klasor-degil");
        File.WriteAllText(file, "x");
        return file;
    }

    private static string[] Files(string root, string pattern) => Directory.GetFiles(root, pattern, SearchOption.AllDirectories);

    [Fact]
    public async Task One_failing_target_does_not_stop_the_others()
    {
        using var s = new Sandbox();
        Point("gdrive", Broken(s));
        var job = new Job { Name = "Cift", Mode = "archive", Sources = new() { s.Tree("V") }, Formats = new() { "zip" }, Targets = new() { "gdrive", "nas" } };
        Db.Save(job);
        var r = await BackupRunner.RunAsync(job.Id, null, default);
        Assert.Equal("failed", r.Status);
        Assert.True(r.Bytes > 0);
        Assert.Single(Files(s.Cloud2, "*.zip"));

        // Hedef tanımı silinmişse de ötekine gider.
        await Task.Delay(1100);   // dosya adı saniye damgalıdır
        TargetStore.Delete("gdrive");
        Assert.Equal("failed", (await BackupRunner.RunAsync(job.Id, null, default)).Status);
        Assert.Equal(2, Db.BackupFiles().Count(f => f.Target == "nas"));
    }

    [Fact]
    public async Task Retention_problem_is_a_warning_not_a_failed_backup()
    {
        using var s = new Sandbox();
        var job = new Job { Name = "Eski", Mode = "archive", Sources = new() { s.Tree("V") }, Formats = new() { "zip" }, Targets = new() { "nas" }, Keep = 1 };
        Db.Save(job);
        Assert.Equal("success", (await BackupRunner.RunAsync(job.Id, null, default)).Status);
        await Task.Delay(1100);
        using (new FileStream(Files(s.Cloud2, "*.zip").Single(), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var r = await BackupRunner.RunAsync(job.Id, null, default);
            Assert.Equal("warning", r.Status);
            Assert.Contains("silinemedi", r.Detail);
            Assert.Equal(2, Files(s.Cloud2, "*.zip").Length);
        }
    }

    [Fact]
    public async Task Setup_failure_closes_the_run_instead_of_leaving_it_running()
    {
        using var s = new Sandbox();
        var job = new Job { Name = "Hazirlik", Mode = "archive", Sources = new() { s.Tree("V") }, Formats = new() { "zip" }, Targets = new() { "nas" } };
        Db.Save(job);
        var (tmp, temp) = (Environment.GetEnvironmentVariable("TMP"), Environment.GetEnvironmentVariable("TEMP"));
        var bad = Broken(s);
        try
        {
            Environment.SetEnvironmentVariable("TMP", bad);
            Environment.SetEnvironmentVariable("TEMP", bad);
            Assert.Equal("failed", (await BackupRunner.RunAsync(job.Id, null, default)).Status);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TMP", tmp);
            Environment.SetEnvironmentVariable("TEMP", temp);
        }
        Assert.Equal("failed", Db.LastRun("job", job.Id)!.Status);
    }

    [Fact]
    public async Task Failed_database_is_tried_again_after_the_others()
    {
        using var s = new Sandbox();
        string Make(string name)
        {
            var path = Path.Combine(s.Root, name + ".db");
            using var c = new SqliteConnection($"Data Source={path};Pooling=false");
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "CREATE TABLE t(id int); INSERT INTO t VALUES (1)";
            cmd.ExecuteNonQuery();
            return path;
        }
        var (a, b) = (Make("a"), Make("b"));
        var job = new Job { Name = "Iki", Mode = "database", DbEngine = "sqlite", DbAll = false, DbNames = new() { a, b }, Formats = new() { "zip" }, Targets = new() { "nas" } };
        Db.Save(job);
        var held = new FileStream(a, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var order = new List<string>();
        var r = await BackupRunner.RunAsync(job.Id, line => { lock (order) order.Add(line); if (line.Contains("diğerleri bitince")) held.Dispose(); }, default);
        Assert.True(r.Status == "success", r.Detail + "\n" + string.Join("\n", order));
        Assert.Equal(2, Files(s.Cloud2, "*.zip").Length);
        Assert.Contains(order, l => l.Contains("yeniden denenecek: a"));

        Assert.False(BackupRunner.WorthRetry(new BackupCorruptException("x")));
        Assert.True(BackupRunner.WorthRetry(new IOException("x")));
    }

    /// <summary>
    /// Log yedeği alındıktan sonra iş durdurulur (doğrulama sırasında). Önceden dosya siliniyordu ve SQL Server o log
    /// parçasını bir daha vermediği için zincir kopuyordu; şimdi bekletilir, sonraki çalışmada kendi zamanıyla gönderilir.
    /// </summary>
    [Fact]
    public async Task Log_backup_taken_before_a_stop_is_kept_and_the_chain_restores_every_row()
    {
        using var s = new Sandbox();
        var name = "b360_" + Guid.NewGuid().ToString("N")[..8];
        var copy = name + "_geri";
        var bak = Directory.CreateDirectory(Path.Combine(s.Root, "bak")).FullName;
        await Sql($"CREATE DATABASE [{name}] ON (NAME=d, FILENAME='{s.Root}\\{name}.mdf') LOG ON (NAME=l, FILENAME='{s.Root}\\{name}.ldf'); ALTER DATABASE [{name}] SET RECOVERY FULL");
        try
        {
            await Sql("CREATE TABLE t(id int); INSERT t VALUES (1)", name);
            Job Make(string title, string type) => new()
            {
                Name = title, Mode = "database", DbEngine = "mssql", DbServer = LocalDb, DbAll = false, DbSystem = false, DbNames = new() { name }, DbBackupDir = bak,
                DbType = type, DbCopyOnly = false, Formats = new() { "7z" }, Targets = new() { "nas" },
            };
            var full = Make("Gece", "full");
            var logs = Make("Gece Log", "log");
            Db.Save(full);
            Db.Save(logs);
            Assert.Equal("success", (await BackupRunner.RunAsync(full.Id, null, default)).Status);
            await Task.Delay(1100);

            // Log yedeği alındı, doğrulanırken iş durduruldu: ikinci satır yalnızca bu yedekte.
            await Sql("INSERT t VALUES (2)", name);
            using (var stop = new CancellationTokenSource())
            {
                var r = await BackupRunner.RunAsync(logs.Id, line => { if (line.Contains("RESTORE VERIFYONLY")) stop.Cancel(); }, stop.Token);
                Assert.Equal("canceled", r.Status);
            }
            var waiting = Assert.Single(PendingLogs.Raw(logs));
            Assert.Empty(Directory.GetFiles(bak, "*.trn"));
            Assert.Empty(Files(s.Cloud2, "*_LOG_*.7z"));

            await Task.Delay(1100);
            await Sql("INSERT t VALUES (3)", name);
            var lines = new List<string>();
            Assert.Equal("success", (await BackupRunner.RunAsync(logs.Id, l => { lock (lines) lines.Add(l); }, default)).Status);
            Assert.Empty(PendingLogs.Raw(logs));
            Assert.Contains(lines, l => l.Contains("önceki çalışmada alınmış log yedeği"));
            // Bekleyen yedek kendi alındığı zamanla adlandırılır: zincirde yeri doğru.
            var stamp = Path.GetFileNameWithoutExtension(waiting)[^15..];
            Assert.Single(Files(s.Cloud2, $"*_LOG_{stamp}.7z"));
            Assert.Equal(2, Files(s.Cloud2, "*_LOG_*.7z").Length);

            var points = await RestoreCatalog.ListAsync(logs, default);
            Assert.Equal(2, points.Count);
            await RestoreEngine.RestoreDatabaseAsync(points[0], points, copy, _ => { }, null, default);
            Assert.Equal(3, await Sql("SELECT COUNT(*) FROM t", copy));
        }
        finally
        {
            await Drop(copy);
            await Drop(name);
        }
    }

    /// <summary>
    /// Tam yedeğin adındaki zaman gerçek alınış anından önce olabilir (27 veritabanı aynı çalışma zamanıyla adlanır).
    /// Seçilen log o tam yedekten önceye düşerse geri yükleme önceden sessizce tam yedeğin anına dönüp "başarılı"
    /// bitiyordu; şimdi açık bir hatayla durur ve yarım veritabanı kalmaz.
    /// </summary>
    [Fact]
    public async Task Restore_to_a_log_point_before_the_chosen_full_stops_instead_of_returning_a_later_state()
    {
        using var s = new Sandbox();
        var name = "b360_" + Guid.NewGuid().ToString("N")[..8];
        var copy = name + "_geri";
        var bak = Directory.CreateDirectory(Path.Combine(s.Root, "bak")).FullName;
        await Sql($"CREATE DATABASE [{name}] ON (NAME=d, FILENAME='{s.Root}\\{name}.mdf') LOG ON (NAME=l, FILENAME='{s.Root}\\{name}.ldf'); ALTER DATABASE [{name}] SET RECOVERY FULL");
        try
        {
            await Sql("CREATE TABLE t(id int); INSERT t VALUES (1)", name);
            Job Make(string title, string type) => new()
            {
                Name = title, Mode = "database", DbEngine = "mssql", DbServer = LocalDb, DbAll = false, DbSystem = false, DbNames = new() { name }, DbBackupDir = bak,
                DbType = type, DbCopyOnly = false, Formats = new() { "7z" }, Targets = new() { "nas" },
            };
            var full = Make("Gece", "full");
            var logs = Make("Gece Log", "log");
            Db.Save(full);
            Db.Save(logs);
            Assert.Equal("success", (await BackupRunner.RunAsync(full.Id, null, default)).Status);
            // Logun bir saniye öncesi ilk tam yedeğin adıyla çakışmasın.
            await Task.Delay(2100);
            await Sql("INSERT t VALUES (2)", name);
            Assert.Equal("success", (await BackupRunner.RunAsync(logs.Id, null, default)).Status);
            await Task.Delay(1100);
            await Sql("INSERT t VALUES (3)", name);
            Assert.Equal("success", (await BackupRunner.RunAsync(full.Id, null, default)).Status);

            // İkinci tam yedek, adına göre logdan önce alınmış görünür (gerçekte sonra alındı).
            var log = Assert.Single(Files(s.Cloud2, "*_LOG_*.7z"));
            var logStamp = DateTime.ParseExact(Path.GetFileNameWithoutExtension(log)[^15..], "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var second = Files(s.Cloud2, "*_FULL_*.7z").OrderBy(f => f, StringComparer.Ordinal).Last();
            File.Move(second, Path.Combine(Path.GetDirectoryName(second)!, $"{name}_FULL_{logStamp.AddSeconds(-1):yyyyMMdd-HHmmss}.7z"));

            var points = await RestoreCatalog.ListAsync(logs, default);
            var chosen = points.Single(p => p.Item.EndsWith("_LOG", StringComparison.OrdinalIgnoreCase));
            var e = await Assert.ThrowsAsync<InvalidOperationException>(() => RestoreEngine.RestoreDatabaseAsync(chosen, points, copy, _ => { }, null, default));
            Assert.Contains("tam yedekten öncesine ait", e.Message);
            Assert.Equal(0, await Sql($"SELECT COUNT(*) FROM sys.databases WHERE name = '{copy}'"));
        }
        finally
        {
            await Drop(copy);
            await Drop(name);
        }
    }

    [Fact]
    public async Task Undelivered_log_backup_is_kept_sent_later_and_restored_with_the_full_of_another_job()
    {
        using var s = new Sandbox();
        var name = "b360_" + Guid.NewGuid().ToString("N")[..8];
        var copy = name + "_geri";
        var bak = Directory.CreateDirectory(Path.Combine(s.Root, "bak")).FullName;
        await Sql($"CREATE DATABASE [{name}] ON (NAME=d, FILENAME='{s.Root}\\{name}.mdf') LOG ON (NAME=l, FILENAME='{s.Root}\\{name}.ldf'); ALTER DATABASE [{name}] SET RECOVERY FULL");
        try
        {
            await Sql("CREATE TABLE t(id int); INSERT t VALUES (1)", name);
            Job Make(string title, string type, string target) => new()
            {
                Name = title, Mode = "database", DbEngine = "mssql", DbServer = LocalDb, DbAll = false, DbSystem = false, DbNames = new() { name }, DbBackupDir = bak,
                DbType = type, DbCopyOnly = false, Formats = new() { "7z" }, Targets = new() { target },
            };
            var full = Make("Gece", "full", "nas");
            var logs = Make("Gece Log", "log", "gdrive");
            Db.Save(full);
            Db.Save(logs);
            Assert.Equal("success", (await BackupRunner.RunAsync(full.Id, null, default)).Status);
            await Task.Delay(1100);

            await Sql("INSERT t VALUES (2)", name);
            Point("gdrive", Broken(s));
            Assert.Equal("failed", (await BackupRunner.RunAsync(logs.Id, null, default)).Status);
            Assert.Single(PendingLogs.List(logs));

            await Task.Delay(1100);
            await Sql("INSERT t VALUES (3)", name);
            Point("gdrive", s.Cloud1);
            Assert.Equal("success", (await BackupRunner.RunAsync(logs.Id, null, default)).Status);
            Assert.Empty(PendingLogs.List(logs));

            var points = await RestoreCatalog.ListAsync(logs, default);
            Assert.Equal(2, points.Count);
            await RestoreEngine.RestoreDatabaseAsync(points[0], points, copy, _ => { }, null, default);
            Assert.Equal(3, await Sql("SELECT COUNT(*) FROM t", copy));
        }
        finally
        {
            await Drop(copy);
            await Drop(name);
        }
    }

    [Fact]
    public async Task Log_taken_during_the_full_backup_is_skipped_and_a_gap_is_explained()
    {
        using var s = new Sandbox();
        var name = "b360_" + Guid.NewGuid().ToString("N")[..8];
        var copy = name + "_geri";
        string F(string file) => Path.Combine(s.Root, file);
        var job = new Job { Mode = "database", DbEngine = "mssql", DbServer = LocalDb };
        await Sql($"CREATE DATABASE [{name}] ON (NAME=d, FILENAME='{F(name)}.mdf') LOG ON (NAME=l, FILENAME='{F(name)}.ldf'); ALTER DATABASE [{name}] SET RECOVERY FULL");
        try
        {
            await Sql("CREATE TABLE t(id int); INSERT t VALUES (1)", name);
            await Sql($"BACKUP DATABASE [{name}] TO DISK='{F("f1.bak")}' WITH CHECKSUM");
            await Sql("INSERT t VALUES (2)", name);
            await Sql($"BACKUP LOG [{name}] TO DISK='{F("l1.trn")}' WITH CHECKSUM");
            await Sql("INSERT t VALUES (3)", name);
            await Sql($"BACKUP DATABASE [{name}] TO DISK='{F("f2.bak")}' WITH CHECKSUM");
            await Sql("INSERT t VALUES (4)", name);
            await Sql($"BACKUP LOG [{name}] TO DISK='{F("l2.trn")}' WITH CHECKSUM");

            await MsSql.RestoreAsNewAsync(job, new[] { F("f2.bak"), F("l1.trn"), F("l2.trn") }, copy, null, default);
            Assert.Equal(4, await Sql("SELECT COUNT(*) FROM t", copy));
            await Drop(copy);

            var gap = await Assert.ThrowsAsync<InvalidOperationException>(() => MsSql.RestoreAsNewAsync(job, new[] { F("f1.bak"), F("l2.trn") }, copy, null, default));
            Assert.Contains("boşluk", gap.Message);
        }
        finally
        {
            await Drop(copy);
            await Drop(name);
        }
    }

    private static void Add(Job job, string started, string ended, string status, long bytes = 0, string detail = "x")
    {
        var run = Db.StartRun("job", job.Id, job.Name);
        Db.FinishRun(run, status, detail, bytes);
        Db.Exec("UPDATE runs SET started=$s, ended=$e WHERE id=$i", ("$s", started), ("$e", ended), ("$i", run));
    }

    [Fact]
    public void Frequent_job_does_not_make_the_weekly_one_look_missed()
    {
        using var s = new Sandbox();
        var weekly = new Job { Name = "Haftalik", Mode = "archive", Sources = new() { s.Tree("V") }, Formats = new() { "zip" }, Targets = new() { "nas" }, Schedule = new Schedule { Type = "weekly", Days = "Sunday", Time = "01:00" } };
        var often = new Job { Name = "Sik", Mode = "archive", Sources = new() { s.Tree("V2") }, Formats = new() { "zip" }, Targets = new() { "nas" } };
        Db.Save(weekly);
        Db.Save(often);
        Db.SetSetting(TaskPlanner.SinceKey(TaskPlanner.JobTask(weekly.Id)), "2026-11-01T09:00:00.0000000");
        Add(weekly, "2026-12-13 01:00:02", "2026-12-13 02:00:00", "success", 5);
        for (var i = 0; i < 320; i++) Add(often, "2026-12-14 01:00:00", "2026-12-14 01:00:05", "success", 5);
        Assert.Empty(TaskPlanner.Overdue(new DateTime(2026, 12, 17, 9, 0, 0)));
    }

    [Fact]
    public void Nightly_run_that_saved_nothing_is_started_again_but_not_forever()
    {
        using var s = new Sandbox();
        var job = new Job { Name = "Gece", Mode = "archive", Sources = new() { s.Tree("V") }, Formats = new() { "zip" }, Targets = new() { "nas" }, Schedule = new Schedule { Type = "daily", Time = "01:00" } };
        Db.Save(job);
        bool Due(int hour, int minute) => TaskPlanner.FailedToRetry(new DateTime(2026, 12, 17, hour, minute, 0)).Count == 1;
        Assert.False(Due(1, 45));

        Add(job, "2026-12-17 01:00:01", "2026-12-17 01:00:32", "failed");
        Assert.False(Due(1, 15));
        Assert.True(Due(1, 45));
        Assert.False(Due(8, 0));    // mesai saatine taşmaz

        Add(job, "2026-12-17 01:45:00", "2026-12-17 01:46:00", "failed");
        Assert.True(Due(2, 30));
        Add(job, "2026-12-17 02:30:00", "2026-12-17 02:31:00", "failed");
        Assert.False(Due(3, 30));

        foreach (var (status, bytes) in new[] { ("failed", 10L), ("canceled", 0L), ("corrupt", 0L), ("ransomware", 0L), ("success", 0L) })
        {
            Db.Exec("DELETE FROM runs");
            Add(job, "2026-12-17 01:00:01", "2026-12-17 01:00:32", status, bytes);
            Assert.False(Due(1, 45), status);
        }
    }

    [Fact]
    public async Task Unplugged_disk_is_unreachable_not_empty_and_half_copies_are_cleaned()
    {
        using var s = new Sandbox();
        var free = Enumerable.Range('D', 23).Select(c => $@"{(char)c}:\").First(d => !Directory.Exists(d));
        Point("gdrive", free + "Yedek");
        await Assert.ThrowsAnyAsync<IOException>(() => Cloud.ListHashesAsync("gdrive", "Is", default));
        Assert.Empty(await Cloud.ListHashesAsync("nas", "HenuzYok", default));

        var folder = Directory.CreateDirectory(Path.Combine(s.Cloud2, "Is")).FullName;
        var (old, fresh) = (Path.Combine(folder, "a.7z" + Web.Partial), Path.Combine(folder, "b.7z" + Web.Partial));
        File.WriteAllText(old, "x");
        File.WriteAllText(fresh, "x");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));
        // Başka bir işin o an yazdığı dosya listeyi düşürmez.
        using (new FileStream(Path.Combine(folder, "c.7z"), FileMode.Create, FileAccess.Write, FileShare.None))
            Assert.Equal("", (await Cloud.ListHashesAsync("nas", "Is", default))["c.7z"].Md5);
        await Cloud.ApplyRetentionAsync("nas", "Is", "7z", 3, 0, null, default);
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(fresh));
    }
}
