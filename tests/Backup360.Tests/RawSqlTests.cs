using Backup360.Core;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Backup360.Tests;

/// <summary>SQL Server'ın sıkıştırdığı yedeği arşive koymadan gönderme seçeneği.</summary>
public class RawSqlTests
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

    private static string[] Files(string root, string pattern) => Directory.GetFiles(root, pattern, SearchOption.AllDirectories);

    private static async Task WithDatabase(Func<Sandbox, string, Func<string, string, Job>, Task> body)
    {
        using var s = new Sandbox();
        var name = "b360_" + Guid.NewGuid().ToString("N")[..8];
        var bak = Directory.CreateDirectory(Path.Combine(s.Root, "bak")).FullName;
        CpuLimit.SqlServerOverride = false;
        // LocalDB yedeği sıkıştıramaz; sıkıştırılmış sayılır.
        MsSql.CompressedOverride = true;
        await Sql($"CREATE DATABASE [{name}] ON (NAME=d, FILENAME='{s.Root}\\{name}.mdf') LOG ON (NAME=l, FILENAME='{s.Root}\\{name}.ldf'); ALTER DATABASE [{name}] SET RECOVERY FULL");
        try
        {
            await Sql("CREATE TABLE t(id int); INSERT t VALUES (1)", name);
            await body(s, name, (title, type) => new Job
            {
                Name = title, FolderName = "Gece", Mode = "database", DbEngine = "mssql", DbServer = LocalDb, DbAll = false, DbSystem = false, DbNames = new() { name }, DbBackupDir = bak,
                DbType = type, DbCopyOnly = false, Formats = new() { "7z" }, Targets = new() { "nas" }, RawSql = true,
            });
            Assert.Empty(Files(bak, "*.bak"));
            Assert.Empty(Files(bak, "*.trn"));
        }
        finally
        {
            MsSql.CompressedOverride = null;
            await Drop(name + "_geri");
            await Drop(name);
        }
    }

    [Fact]
    public Task Full_and_log_go_without_an_archive_and_restore_as_a_chain() => WithDatabase(async (s, name, make) =>
    {
        var (full, logs) = (make("Gece", "full"), make("Gece Log", "log"));
        Db.Save(full);
        Db.Save(logs);
        Assert.True(Db.GetJob(full.Id)!.RawSql);
        Assert.Equal("success", (await BackupRunner.RunAsync(full.Id, null, default)).Status);
        await Task.Delay(1100);
        await Sql("INSERT t VALUES (2)", name);
        Assert.Equal("success", (await BackupRunner.RunAsync(logs.Id, null, default)).Status);

        Assert.Empty(Files(s.Cloud2, "*.7z"));
        var bak = Assert.Single(Files(s.Cloud2, "*_FULL_*.bak"));
        Assert.Single(Files(s.Cloud2, "*_LOG_*.trn"));
        Assert.Equal(BackupAudit.Md5Of(bak, null, default), Db.BackupFiles().Single(f => f.Path.EndsWith(".bak")).Md5, ignoreCase: true);

        var points = await RestoreCatalog.ListAsync(logs, default);
        await RestoreEngine.RestoreDatabaseAsync(points.Single(p => p.Item.EndsWith("_LOG")), points, name + "_geri", _ => { }, null, default);
        Assert.Equal(2, await Sql("SELECT COUNT(*) FROM t", name + "_geri"));
    });

    [Fact]
    public Task Old_archives_restore_and_expire_after_the_switch() => WithDatabase(async (s, name, make) =>
    {
        var job = make("Gece", "full");
        job.RawSql = false;
        job.KeepDays = 4;
        job.Keep = 0;
        Db.Save(job);
        Assert.Equal("success", (await BackupRunner.RunAsync(job.Id, null, default)).Status);
        var old = Assert.Single(Files(s.Cloud2, "*_FULL_*.7z"));   // seçenek kapalıyken davranış değişmez

        await Task.Delay(1100);
        job.RawSql = true;
        Db.Save(job);
        Assert.Equal("success", (await BackupRunner.RunAsync(job.Id, null, default)).Status);
        Assert.True(File.Exists(old));   // süresi dolmadı
        Assert.Single(Files(s.Cloud2, "*_FULL_*.bak"));

        var points = await RestoreCatalog.ListAsync(job, default);
        Assert.Equal(2, points.Count);
        await RestoreEngine.RestoreDatabaseAsync(points.Single(p => p.Extension == "7z"), points, name + "_geri", _ => { }, null, default);
        Assert.Equal(1, await Sql("SELECT COUNT(*) FROM t", name + "_geri"));

        // 7z yedeğin süresi dolar: kendi türünün en yenisi olsa da yerine .bak geçtiği için silinir.
        var aged = Path.Combine(Path.GetDirectoryName(old)!, $"{name}_FULL_{DateTime.Now.AddDays(-9):yyyyMMdd-HHmmss}.7z");
        File.Move(old, aged);
        Assert.Equal(1, await Expiry.RunAsync(new[] { job }, new HashSet<long>(), _ => { }, default));
        Assert.False(File.Exists(aged));
        Assert.Single(Files(s.Cloud2, "*_FULL_*.bak"));
    });

    [Fact]
    public Task Password_or_an_uncompressed_backup_still_uses_the_archive() => WithDatabase(async (s, _, make) =>
    {
        var job = make("Gece", "full");
        job.PasswordEnc = Secrets.Protect("Gizli1!");
        Db.Save(job);
        Assert.Equal("success", (await BackupRunner.RunAsync(job.Id, null, default)).Status);
        Assert.Single(Files(s.Cloud2, "*.7z"));

        await Task.Delay(1100);
        MsSql.CompressedOverride = false;
        job.PasswordEnc = null;
        Db.Save(job);
        Assert.Equal("success", (await BackupRunner.RunAsync(job.Id, null, default)).Status);
        Assert.Equal(2, Files(s.Cloud2, "*.7z").Length);
        Assert.Empty(Files(s.Cloud2, "*.bak"));
    });

    [Fact]
    public Task Undelivered_raw_log_is_kept_and_sent_next_time() => WithDatabase(async (s, name, make) =>
    {
        var (full, logs) = (make("Gece", "full"), make("Gece Log", "log"));
        Db.Save(full);
        Db.Save(logs);
        Assert.Equal("success", (await BackupRunner.RunAsync(full.Id, null, default)).Status);
        await Task.Delay(1100);
        await Sql("INSERT t VALUES (2)", name);

        var blocked = Path.Combine(s.Root, "klasor-degil");
        File.WriteAllText(blocked, "x");
        TargetStore.Save(new TargetDefinition { Name = "nas", Type = "alias", Auth = "none", Path = blocked });
        Assert.Equal("failed", (await BackupRunner.RunAsync(logs.Id, null, default)).Status);
        Assert.Equal(1, PendingLogs.List(logs).Count + PendingLogs.Raw(logs).Count);

        TargetStore.Save(new TargetDefinition { Name = "nas", Type = "alias", Auth = "none", Path = s.Cloud2 });
        await Task.Delay(1100);
        await BackupRunner.RunAsync(logs.Id, null, default);
        Assert.Equal(0, PendingLogs.List(logs).Count + PendingLogs.Raw(logs).Count);
        Assert.Equal(2, Files(s.Cloud2, "*_LOG_*.trn").Length);
    });

    [Fact]
    public async Task Making_room_drops_the_replaced_archive_but_never_the_newest_backup_or_a_foreign_file()
    {
        using var s = new Sandbox();
        string Put(string item, int daysAgo, string ext)
        {
            var path = Path.Combine(Directory.CreateDirectory(Path.Combine(s.Cloud2, "gunluk")).FullName, $"{item}_FULL_{DateTime.Now.AddDays(-daysAgo):yyyyMMdd}-010000.{ext}");
            File.WriteAllText(path, new string('x', 1000));
            return path;
        }
        var replaced = Put("ERP", 2, "7z");
        var fresh = Put("ERP", 1, "bak");
        var only = Put("Muhasebe", 3, "7z");      // yerine geçen yeni yedek yok
        var foreign = Put("ERP", 5, "bak");       // Backup360 göndermedi
        Db.RecordBackup("nas", "gunluk", Path.GetFileName(fresh), 1, "Gece", 1000, "");
        Assert.Equal(1, await Cloud.MakeRoomAsync("nas", "gunluk", 1_000_000, null, default, () => 0));
        Assert.False(File.Exists(replaced));
        Assert.True(File.Exists(fresh) && File.Exists(only) && File.Exists(foreign));
    }

    [Fact]
    public async Task A_file_that_is_not_a_sql_backup_is_refused()
    {
        using var s = new Sandbox();
        var file = Path.Combine(s.Root, "a.bak");
        File.WriteAllText(file, "bozuk dosya");
        await Assert.ThrowsAsync<IOException>(() => Archiver.VerifyAsync(Formats.Get("bak"), file, null, default));
    }

    [Fact]
    public void Sync_selection_follows_the_backup_when_the_extension_changes()
    {
        var known = new[] { "Muhasebe_FULL.7z", "ERP_FULL.7z", "ERP_FULL.bak" };
        Assert.Equal("Muhasebe_FULL.7z", Cloud.KnownKey("Muhasebe_FULL.bak", known));
        Assert.Equal("ERP_FULL.bak", Cloud.KnownKey("ERP_FULL.bak", known));
        Assert.Equal("Muhasebe_FULL.zip", Cloud.KnownKey("Muhasebe_FULL.zip", known));
        Assert.Equal("Yeni_FULL.bak", Cloud.KnownKey("Yeni_FULL.bak", known));
    }
}
