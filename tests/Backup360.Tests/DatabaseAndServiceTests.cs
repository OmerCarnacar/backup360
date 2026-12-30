using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Backup360.Core;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Backup360.Tests;

public class DatabaseTests
{
    private const string LocalDb = @"(localdb)\MSSQLLocalDB";
    private static string Cs(string db) => $"Data Source={LocalDb};Initial Catalog={db};Integrated Security=true;TrustServerCertificate=true;Pooling=false";

    private static DbInfo Ag(string role, bool preferred = true, string sync = "SYNCHRONIZED") =>
        new("ERP", "ONLINE", "FULL", true, "AG1", role, sync, preferred);

    [Fact]
    public void Always_on_rules()
    {
        Assert.Equal(DecisionKind.Skip, AlwaysOn.Decide(Ag("SECONDARY", preferred: false), "full", "preferred", false).Kind);

        var secondaryFull = AlwaysOn.Decide(Ag("SECONDARY"), "full", "preferred", false);
        Assert.Equal(DecisionKind.Run, secondaryFull.Kind);
        Assert.True(secondaryFull.CopyOnly);

        var secondaryLog = AlwaysOn.Decide(Ag("SECONDARY"), "log", "preferred", true);
        Assert.Equal(DecisionKind.Run, secondaryLog.Kind);
        Assert.False(secondaryLog.CopyOnly);

        Assert.Equal(DecisionKind.Fail, AlwaysOn.Decide(Ag("SECONDARY"), "diff", "preferred", false).Kind);
        Assert.Equal(DecisionKind.Fail, AlwaysOn.Decide(Ag("SECONDARY", sync: "NOT SYNCHRONIZING"), "full", "preferred", false).Kind);
        Assert.Equal(DecisionKind.Fail, AlwaysOn.Decide(Ag("RESOLVING"), "full", "preferred", false).Kind);

        var forced = AlwaysOn.Decide(Ag("SECONDARY", preferred: false), "full", "current", false);
        Assert.Equal(DecisionKind.Run, forced.Kind);
        Assert.True(forced.CopyOnly);

        var primary = AlwaysOn.Decide(Ag("PRIMARY"), "full", "preferred", false);
        Assert.Equal(DecisionKind.Run, primary.Kind);
        Assert.False(primary.CopyOnly);
        Assert.Equal(DecisionKind.Run, AlwaysOn.Decide(Ag("PRIMARY"), "diff", "preferred", false).Kind);

        var standalone = new DbInfo("X", "ONLINE", "SIMPLE", false, null, null, null, true);
        Assert.Equal(DecisionKind.Warn, AlwaysOn.Decide(standalone, "log", "preferred", false).Kind);
        Assert.Equal(DecisionKind.Warn, AlwaysOn.Decide(standalone with { State = "OFFLINE" }, "full", "preferred", false).Kind);
    }

    private static async Task Sql(string text, string db = "master")
    {
        await using var c = new SqlConnection(Cs(db));
        await c.OpenAsync();
        await using var cmd = new SqlCommand(text, c) { CommandTimeout = 120 };
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<int> Count(string text, string db)
    {
        await using var c = new SqlConnection(Cs(db));
        await c.OpenAsync();
        await using var cmd = new SqlCommand(text, c);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    private static async Task<string> Extract(string archive, string dest)
    {
        Directory.CreateDirectory(dest);
        var (code, text) = await Proc.RunAsync(Tools.SevenZip()!, new[] { "x", "-y", "-o" + dest, archive }, null, default);
        Assert.True(code == 0, text);
        return Directory.GetFiles(dest).Single();
    }

    private static Job DbJob(string name, string engine) =>
        new() { Name = name, Mode = "database", DbEngine = engine, Formats = new() { "7z" }, Targets = new() { "gdrive" }, DbAll = false, DbSystem = false };

    private static async Task Drop(string name) =>
        await Sql($"IF DB_ID('{name}') IS NOT NULL BEGIN ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}] END");

    [Fact]
    public async Task Sql_server_full_diff_log_and_restore()
    {
        using var s = new Sandbox();
        var name = "b360_" + Guid.NewGuid().ToString("N")[..8];
        var restored = name + "_r";
        var bak = Directory.CreateDirectory(Path.Combine(s.Root, "bak")).FullName;
        var files = Directory.CreateDirectory(Path.Combine(s.Root, "mdf")).FullName;
        await Sql($"CREATE DATABASE [{name}] ON (NAME=d, FILENAME='{files}\\{name}.mdf') LOG ON (NAME=l, FILENAME='{files}\\{name}.ldf'); ALTER DATABASE [{name}] SET RECOVERY FULL");
        try
        {
            await Sql("CREATE TABLE t(id int); INSERT t VALUES (1),(2),(3)", name);
            var job = DbJob("SQL", "mssql");
            job.DbServer = LocalDb;
            job.DbNames = new() { name };
            job.DbBackupDir = bak;
            job.DbCopyOnly = false;
            Db.Save(job);

            var full = await BackupRunner.RunAsync(job.Id, null, default);
            Assert.True(full.Status == "success", full.Detail);
            Assert.Empty(Directory.GetFiles(bak));
            var archive = Directory.GetFiles(s.Cloud1, $"{name}_FULL_*.7z", SearchOption.AllDirectories).Single();
            Assert.Contains(DateTime.Now.ToString("yyyy-MM-dd"), archive);

            await Sql("INSERT t VALUES (4)", name);
            foreach (var type in new[] { "diff", "log" })
            {
                job.DbType = type;
                Db.Save(job);
                await Task.Delay(1100);
                var r = await BackupRunner.RunAsync(job.Id, null, default);
                Assert.True(r.Status == "success", r.Detail);
                Assert.Single(Directory.GetFiles(s.Cloud1, $"{name}_{type.ToUpperInvariant()}_*.7z", SearchOption.AllDirectories));
            }

            var extracted = await Extract(archive, Path.Combine(s.Root, "acik"));
            await Sql($"RESTORE DATABASE [{restored}] FROM DISK='{extracted}' WITH MOVE 'd' TO '{files}\\{restored}.mdf', MOVE 'l' TO '{files}\\{restored}.ldf'");
            Assert.Equal(3, await Count("SELECT COUNT(*) FROM t", restored));
        }
        finally
        {
            await Drop(restored);
            await Drop(name);
        }
    }

    [Fact]
    public void System_databases_are_part_of_every_full_backup_only()
    {
        var all = new[] { "Arsiv", "master", "model", "msdb", "Stok" }.Select(n => new DbInfo(n, "ONLINE", "SIMPLE", false, null, null, null, true)).ToList();
        string Names(Job j) => string.Join(",", MsSql.SelectForBackup(j, all).Select(d => d.Name).Order(StringComparer.Ordinal));

        // Bu ayar yokken kaydedilmiş iş de sistem veritabanlarını alır.
        var old = System.Text.Json.JsonSerializer.Deserialize<Job>("""{"Name":"Gece","Mode":"database","DbEngine":"mssql"}""")!;
        Assert.Equal("Arsiv,Stok,master,model,msdb", Names(old));
        var picked = new Job { DbAll = false, DbNames = new() { "Stok", "msdb" } };
        Assert.Equal("Stok,master,model,msdb", Names(picked));
        Assert.True(MsSql.IsAddedSystem(picked, "master"));
        Assert.False(MsSql.IsAddedSystem(picked, "msdb"));   // kullanıcının seçtiği işin kendi kurallarıyla alınır

        foreach (var type in new[] { "diff", "log" }) Assert.Equal("Arsiv,Stok", Names(new Job { DbType = type }));
        Assert.Equal("Arsiv,Stok", Names(new Job { DbSystem = false }));
        // Dizin bakımı gibi SQL görevlerinin "bütün veritabanları" seçimi değişmez.
        Assert.Equal(2, MsSql.Select(new Job(), all).Count());
    }

    [Fact]
    public async Task Full_backup_takes_verifies_and_restores_system_databases()
    {
        using var s = new Sandbox();
        var name = "b360_" + Guid.NewGuid().ToString("N")[..8];
        var copies = new[] { "master", "model", "msdb" }.ToDictionary(d => d, d => $"{name}_{d}");
        var bak = Directory.CreateDirectory(Path.Combine(s.Root, "bak")).FullName;
        var files = Directory.CreateDirectory(Path.Combine(s.Root, "mdf")).FullName;
        await Sql($"CREATE DATABASE [{name}] ON (NAME=d, FILENAME='{files}\\{name}.mdf') LOG ON (NAME=l, FILENAME='{files}\\{name}.ldf')");
        try
        {
            var job = DbJob("Gece", "mssql");
            job.DbServer = LocalDb;
            job.DbNames = new() { name };
            job.DbBackupDir = bak;
            job.DbSystem = true;
            job.DbCopyOnly = false;
            job.DbRestoreTest = true;   // sağlam master yedeği "bozuk" sayılmamalı
            Db.Save(job);
            var r = await BackupRunner.RunAsync(job.Id, null, default);
            Assert.True(r.Status == "success", r.Detail);

            var points = await RestoreCatalog.ListAsync(job, default);
            Assert.Equal(new[] { name + "_FULL", "master_FULL", "model_FULL", "msdb_FULL" }.Order(), points.Select(p => p.Item).Order());
            foreach (var (source, copy) in copies)
            {
                await RestoreEngine.RestoreDatabaseAsync(points.Single(p => p.Item == source + "_FULL"), points, copy, _ => { }, null, default);
                Assert.Equal(1, await Count($"SELECT COUNT(*) FROM sys.databases WHERE name='{copy}' AND state=0", "master"));
            }
            Assert.Equal(0, await TempDatabases());
        }
        finally
        {
            foreach (var copy in copies.Values) await Drop(copy);
            await Drop(name);
        }
    }

    /// <summary>
    /// Always On yük devrinden sonra: SQL Server başka bilgisayarda, "yedek klasörü" onun kendi diski. Dosyalar bu
    /// bilgisayardan yalnızca paylaşım yolundan (burada bir bağlantı klasörü) görünür.
    /// </summary>
    private static async Task OnOtherServer(Func<Sandbox, Job, string, string, Task> body, bool shared = true)
    {
        using var s = new Sandbox();
        var name = "b360_" + Guid.NewGuid().ToString("N")[..8];
        var bak = Directory.CreateDirectory(Path.Combine(s.Root, "bak")).FullName;
        var files = Directory.CreateDirectory(Path.Combine(s.Root, "mdf")).FullName;
        var link = Path.Combine(s.Root, "paylasim");
        var (code, text) = await Proc.RunAsync("cmd.exe", new[] { "/c", "mklink", "/J", link, bak }, null, default);
        Assert.True(code == 0, text);
        await Sql($"CREATE DATABASE [{name}] ON (NAME=d, FILENAME='{files}\\{name}.mdf') LOG ON (NAME=l, FILENAME='{files}\\{name}.ldf'); ALTER DATABASE [{name}] SET RECOVERY FULL");
        try
        {
            await Sql("CREATE TABLE t(id int); INSERT t VALUES (1),(2)", name);
            SqlFolder.HostOverride = _ => "SUNUCU2";
            SqlFolder.ShareOverride = (_, _) => shared ? link : null;
            SqlFolder.VisibleOverride = p => !p.StartsWith(bak, StringComparison.OrdinalIgnoreCase) && File.Exists(p);
            var job = DbJob("Gece", "mssql");
            (job.DbServer, job.DbNames, job.DbBackupDir, job.DbCopyOnly) = (LocalDb, new() { name }, bak, false);
            Db.Save(job);
            await body(s, job, bak, name);
        }
        finally
        {
            (SqlFolder.HostOverride, SqlFolder.ShareOverride, SqlFolder.VisibleOverride) = (null, null, null);
            await Drop(name);
            if (Directory.Exists(link)) Directory.Delete(link);
        }
    }

    [Fact]
    public Task Backup_written_on_the_other_always_on_server_is_read_from_its_share() => OnOtherServer(async (s, job, bak, name) =>
    {
        // Önceki gece öteki sunucuda kalan dosya, yeni yedek gönderilene kadar durur.
        var left = Path.Combine(bak, $"{name}_FULL_{DateTime.Now.AddDays(-1):yyyyMMdd-HHmmss}.bak");
        File.WriteAllText(left, "x");
        job.Targets = new() { "tanimsiz" };
        Db.Save(job);
        Assert.Equal("failed", (await BackupRunner.RunAsync(job.Id, null, default)).Status);
        Assert.True(File.Exists(left));

        job.Targets = new() { "gdrive" };
        Db.Save(job);
        (await SqlFolder.OpenAsync(job, bak, default)).Seen(job, DateTime.Now);   // geçiş bildirimi ayrı testte
        var full = await BackupRunner.RunAsync(job.Id, null, default);
        Assert.True(full.Status == "success", full.Detail);
        Assert.Single(Directory.GetFiles(s.Cloud1, $"{name}_FULL_*.7z", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(bak));   // ne ara dosya ne de eski kalıntı

        // Yeni adla geri yükleme de dosyayı öteki sunucunun okuyabildiği yere koyar.
        var points = await RestoreCatalog.ListAsync(job, default);
        await RestoreEngine.RestoreDatabaseAsync(points.Single(), points, name + "_r", _ => { }, null, default);
        try { Assert.Equal(2, await Count("SELECT COUNT(*) FROM t", name + "_r")); }
        finally { await Drop(name + "_r"); }

        // Öteki sunucuda kalmış log yedeği kaybolmaz: sonraki çalışmada kendi damgasıyla gönderilir.
        job.DbType = "log";
        Db.Save(job);
        var stamp = DateTime.Now.AddHours(-13).ToString("yyyyMMdd-HHmmss");
        await Sql($"BACKUP LOG [{name}] TO DISK='{bak}\\{name}_LOG_{stamp}.trn'");
        var log = await BackupRunner.RunAsync(job.Id, null, default);
        Assert.True(log.Status == "success", log.Detail);
        Assert.Equal(2, Directory.GetFiles(s.Cloud1, $"{name}_LOG_*.7z", SearchOption.AllDirectories).Length);
        Assert.Single(Directory.GetFiles(s.Cloud1, $"{name}_LOG_{stamp}.7z", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(bak));
    });

    [Fact]
    public Task Move_to_the_other_server_is_reported_once_with_its_cause() => OnOtherServer(async (s, job, bak, name) =>
    {
        var at = new DateTime(2026, 12, 29, 18, 3, 7);
        ClusterEvents.ReadOverride = _ => new() { (at.AddSeconds(90), 1564), (at.AddSeconds(91), 1177), (at, 1135), (at.AddSeconds(80), 1564) };
        try
        {
            // Akşam ön kontrolü de bildirir, ama gece çalışmasının bildirimini harcamaz.
            var place = await SqlFolder.OpenAsync(job, bak, default);
            Assert.Contains("SUNUCU2", place.MovedText(job, DateTime.Now));

            var first = await BackupRunner.RunAsync(job.Id, null, default);
            Assert.True(first.Status == "warning", first.Detail);
            var told = Problems.List(0, true).Single(p => p.Message.Contains("başka sunucuya geçti")).Message;
            Assert.Contains($"önceden {Environment.MachineName}, şimdi SUNUCU2", told);
            Assert.Contains("29.12 18:03 bir sunucu kümeden çıkarıldı", told);
            Assert.True(told.IndexOf("tanık", StringComparison.Ordinal) < told.IndexOf("quorum", StringComparison.Ordinal));

            var second = await BackupRunner.RunAsync(job.Id, null, default);
            Assert.True(second.Status == "success", second.Detail);

            // Geri dönünce de bir kez bildirilir; olay yoksa nerede aranacağı yazılır.
            ClusterEvents.ReadOverride = _ => new();
            SqlFolder.HostOverride = _ => Environment.MachineName;
            var back = (await SqlFolder.OpenAsync(job, bak, default)).MovedText(job, DateTime.Now);
            Assert.Contains($"önceden SUNUCU2, şimdi {Environment.MachineName}", back);
            Assert.Contains("Cluster Events", back);
        }
        finally { ClusterEvents.ReadOverride = null; }
    });

    [Fact]
    public async Task Sql_server_that_never_moved_is_not_reported()
    {
        using var s = new Sandbox();
        var job = DbJob("Gece", "mssql");
        Db.Save(job);
        SqlFolder.HostOverride = _ => Environment.MachineName;
        try
        {
            Assert.Null((await SqlFolder.OpenAsync(job, @"C:\yedek", default)).MovedText(job, DateTime.Now));
            // Ağ klasörüyle başından beri uzak sunucuyu yedekleyen iş ilk çalışmada yanlış uyarı vermez.
            SqlFolder.HostOverride = _ => "UZAK";
            Assert.Null((await SqlFolder.OpenAsync(job, @"\\nas\yedek", default)).MovedText(job, DateTime.Now));
        }
        finally { SqlFolder.HostOverride = null; }
        Assert.Empty(ClusterEvents.Read(DateTime.Now.AddDays(-7)));   // küme olmayan bilgisayarda hata vermez
    }

    [Fact]
    public Task Unreadable_other_server_stops_before_any_backup_is_taken() => OnOtherServer(async (s, job, bak, name) =>
    {
        foreach (var type in new[] { "full", "log" })
        {
            job.DbType = type;
            Db.Save(job);
            var r = await BackupRunner.RunAsync(job.Id, null, default);
            Assert.Equal("failed", r.Status);
            Assert.Contains("SUNUCU2", r.Detail);
            Assert.DoesNotContain(Directory.GetFiles(bak), f => Path.GetFileName(f).StartsWith(name));   // yalnızca küçük deneme dosyası
        }
    }, shared: false);

    [Fact]
    public Task Databases_missing_on_the_other_server_are_reported() => OnOtherServer(async (s, job, bak, name) =>
    {
        job.DbAll = true;
        Db.Save(job);
        foreach (var db in new[] { name, "Arsiv" })
            Db.RecordBackup("gdrive", "Backup360/Gece", $"2026-12-22/{db}_FULL_20261222-010011.7z", job.Id, job.Name, 1000, "a");
        Db.RecordBackup("gdrive", "Backup360/Gece", "2026-12-22/Stok_LOG_20261222-010011.7z", job.Id, job.Name, 1000, "a");
        var all = await MsSql.ListAsync(job, default);
        var place = await SqlFolder.OpenAsync(job, bak, default);
        Assert.Equal(new[] { "Arsiv" }, place.Missing(job, all.Select(x => x.Name)));
        Assert.Equal(Problems.Warning, Problems.Classify("  uyarı: " + place.MissingText(new[] { "Arsiv" }))!.Value.Level);

        // Sunucu değişmediyse eksik veritabanı silinmiş demektir; her gece uyarı verilmez.
        place.Remember(job);
        Assert.Empty(place.Missing(job, all.Select(x => x.Name)));
        Assert.Equal(@"\\SUNUCU2\Y$\YEDEK", SqlFolder.AdminShare("SUNUCU2", @"Y:\YEDEK"));
        Assert.Null(SqlFolder.AdminShare("SUNUCU2", @"\\nas\yedek"));
    });

    [Fact]
    public async Task Sql_server_copy_only_flag_and_listing()
    {
        using var s = new Sandbox();
        var name = "b360_" + Guid.NewGuid().ToString("N")[..8];
        var bak = Directory.CreateDirectory(Path.Combine(s.Root, "bak")).FullName;
        var files = Directory.CreateDirectory(Path.Combine(s.Root, "mdf")).FullName;
        await Sql($"CREATE DATABASE [{name}] ON (NAME=d, FILENAME='{files}\\{name}.mdf') LOG ON (NAME=l, FILENAME='{files}\\{name}.ldf')");
        try
        {
            var job = DbJob("COPY", "mssql");
            job.DbServer = LocalDb;
            job.DbNames = new() { name };
            job.DbBackupDir = bak;
            var all = await MsSql.ListAsync(job, default);
            Assert.Contains(all, d => d.Name == name && !d.InAg);
            Assert.DoesNotContain(all, d => d.Name == "tempdb");
            job.DbAll = true;
            Assert.DoesNotContain(MsSql.Select(job, all), d => d.Name == "master");
            job.DbAll = false;

            var path = Path.Combine(bak, "x.bak");
            await MsSql.BackupAsync(job, all.Single(d => d.Name == name), "full", true, path, null, default);
            await MsSql.VerifyAsync(job, path, null, default);
            await using var c = new SqlConnection(Cs("master"));
            await c.OpenAsync();
            await using var cmd = new SqlCommand($"RESTORE HEADERONLY FROM DISK='{path}'", c);
            await using (var r = await cmd.ExecuteReaderAsync())
            {
                Assert.True(await r.ReadAsync());
                Assert.True(Convert.ToBoolean(r["IsCopyOnly"]));
            }
        }
        finally { await Drop(name); }
    }

    [Fact]
    public async Task Always_on_query_is_valid_sql_with_expected_shape()
    {
        await using var c = new SqlConnection(Cs("master"));
        await c.OpenAsync();
        await using var cmd = new SqlCommand(MsSql.AgQuery, c);
        await using var r = await cmd.ExecuteReaderAsync();
        Assert.True(await r.ReadAsync());
        Assert.Equal(8, r.FieldCount);
        Assert.False(r.GetBoolean(3));
        Assert.True(r.GetBoolean(7));
    }

    [Fact]
    public async Task Sqlite_backup_while_open_and_restorable()
    {
        using var s = new Sandbox();
        var source = Path.Combine(s.Root, "uygulama.db");
        using var open = new SqliteConnection($"Data Source={source};Pooling=False");
        open.Open();
        using (var cmd = open.CreateCommand())
        {
            cmd.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE t(a); INSERT INTO t VALUES (7);";
            cmd.ExecuteNonQuery();
        }
        var job = DbJob("Lite", "sqlite");
        job.DbNames = new() { source };
        Db.Save(job);
        var r = await BackupRunner.RunAsync(job.Id, null, default);
        Assert.True(r.Status == "success", r.Detail);
        var extracted = await Extract(Directory.GetFiles(s.Cloud1, "*.7z", SearchOption.AllDirectories).Single(), Path.Combine(s.Root, "acik"));
        using var copy = new SqliteConnection($"Data Source={extracted};Pooling=False");
        copy.Open();
        using var q = copy.CreateCommand();
        q.CommandText = "SELECT a FROM t";
        Assert.Equal(7L, q.ExecuteScalar());
    }

    [Fact]
    public async Task Bad_sqlite_file_fails_job()
    {
        using var s = new Sandbox();
        var fake = Path.Combine(s.Root, "bozuk.db");
        File.WriteAllText(fake, "bu bir veritabani degil");
        var job = DbJob("Bozuk", "sqlite");
        job.DbNames = new() { fake };
        Db.Save(job);
        var r = await BackupRunner.RunAsync(job.Id, null, default);
        Assert.Equal("corrupt", r.Status);
        Assert.StartsWith("YEDEK BOZUK", r.Detail);
        Assert.Equal("corrupt", Db.LastRun("job", job.Id)!.Status);
        Assert.Empty(Directory.GetFiles(s.Cloud1, "*", SearchOption.AllDirectories));
    }

    private static async Task<int> TempDatabases() => await Count("SELECT COUNT(*) FROM sys.databases WHERE name LIKE 'Backup360_Verify_%'", "master");

    [Fact]
    public async Task Restore_test_proves_backup_and_leaves_nothing_behind()
    {
        using var s = new Sandbox();
        var name = "b360_" + Guid.NewGuid().ToString("N")[..8];
        var bak = Directory.CreateDirectory(Path.Combine(s.Root, "bak")).FullName;
        var files = Directory.CreateDirectory(Path.Combine(s.Root, "mdf")).FullName;
        await Sql($"CREATE DATABASE [{name}] ON (NAME=d, FILENAME='{files}\\{name}.mdf') LOG ON (NAME=l, FILENAME='{files}\\{name}.ldf')");
        try
        {
            await Sql("CREATE TABLE t(a char(4000)); INSERT t VALUES ('x'),('y')", name);
            var job = DbJob("Sinav", "mssql");
            job.DbServer = LocalDb;
            job.DbNames = new() { name };
            job.DbBackupDir = bak;
            job.DbRestoreTest = true;
            Db.Save(job);
            var lines = new List<string>();
            var r = await BackupRunner.RunAsync(job.Id, l => { lock (lines) lines.Add(l); }, default);
            Assert.True(r.Status == "success", r.Detail);
            lock (lines) Assert.Contains(lines, l => l.Contains("CHECKDB temiz"));
            Assert.Equal(0, await TempDatabases());
            Assert.Single(Directory.GetFiles(s.Cloud1, $"{name}_FULL_*.7z", SearchOption.AllDirectories));

            var db = (await MsSql.ListAsync(job, default)).Single(d => d.Name == name);
            var path = Path.Combine(bak, "h.bak");
            await MsSql.BackupAsync(job, db, "full", true, path, null, default);
            var bytes = File.ReadAllBytes(path);
            for (var i = bytes.Length / 3; i < bytes.Length * 2 / 3; i += 512) bytes[i] ^= 0xFF;
            File.WriteAllBytes(path, bytes);
            var error = await Assert.ThrowsAsync<SqlException>(() => MsSql.RestoreTestAsync(job, path, null, default));
            Assert.True(BackupHealth.IsCorruption(error), string.Join(",", error.Errors.Cast<SqlError>().Select(x => x.Number)));
            Assert.Equal(0, await TempDatabases());
        }
        finally { await Drop(name); }
    }

    [Fact]
    public async Task Low_impact_sql_job_runs_and_explains_express_has_no_backup_compression()
    {
        using var s = new Sandbox();
        var name = "b360_" + Guid.NewGuid().ToString("N")[..8];
        var bak = Directory.CreateDirectory(Path.Combine(s.Root, "bak")).FullName;
        var files = Directory.CreateDirectory(Path.Combine(s.Root, "mdf")).FullName;
        await Sql($"CREATE DATABASE [{name}] ON (NAME=d, FILENAME='{files}\\{name}.mdf') LOG ON (NAME=l, FILENAME='{files}\\{name}.ldf')");
        try
        {
            await Sql("CREATE TABLE t(a char(4000)); INSERT t VALUES ('x'),('y')", name);
            var job = DbJob("Dusuk", "mssql");
            job.DbServer = LocalDb;
            job.DbNames = new() { name };
            job.DbBackupDir = bak;
            job.LowImpact = true;
            Db.Save(job);
            Assert.False(await MsSql.SupportsCompressionAsync(job, default));   // LocalDB bir Express sürümüdür.
            var lines = new List<string>();
            var r = await BackupRunner.RunAsync(job.Id, l => { lock (lines) lines.Add(l); }, default);
            Assert.True(r.Status == "success", r.Detail);
            lock (lines) Assert.Contains(lines, l => l.Contains("Düşük etki modu") && l.Contains("Express"));
            Assert.Single(Directory.GetFiles(s.Cloud1, $"{name}_FULL_*.7z", SearchOption.AllDirectories));
            Assert.True(Db.GetJob(job.Id)!.LowImpact);
        }
        finally { await Drop(name); }
    }

    [Fact]
    public void Daily_growth_comes_from_two_full_backups()
    {
        var day = new DateTime(2026, 12, 1);
        Assert.Equal(100, MsSql.DailyGrowth(1000, day, 2000, day.AddDays(10)));
        Assert.Equal(-50, MsSql.DailyGrowth(1000, day, 500, day.AddDays(10)));
        Assert.Null(MsSql.DailyGrowth(1000, day, 2000, day.AddHours(5)));   // bir günden kısa arayla oran çıkmaz
    }

    [Fact]
    public async Task Busy_sql_server_is_retried_and_permanent_errors_are_not()
    {
        async Task<int> Run(string sql, int timeout)
        {
            await using var c = new SqlConnection(Cs("master"));
            await c.OpenAsync();
            await using var cmd = new SqlCommand(sql, c) { CommandTimeout = timeout };
            return Convert.ToInt32(await cmd.ExecuteScalarAsync());
        }
        var waits = new[] { TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50) };
        var lines = new List<string>();

        // İlk iki deneme süre aşımına uğrar, üçüncüsü yanıt alır: iş sürer.
        int calls = 0, looked = 0;
        Assert.Equal(7, await SqlPatience.TryAsync(() => ++calls < 3 ? Run("WAITFOR DELAY '00:00:05'; SELECT 1", 1) : Run("SELECT 7", 30), "veritabanı listesi", waits, lines.Add, default,
            () => { looked++; return Task.CompletedTask; }));
        Assert.Equal((3, 1), (calls, looked));
        Assert.Equal(2, lines.Count(l => l.Contains("yeniden denenecek")));
        Assert.Contains(lines, l => l.Contains("(3. deneme); iş sürüyor"));

        // Hiç yanıt yoksa anlaşılır hata; kalıcı hata (yanlış nesne) hiç beklemeden bildirilir.
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => SqlPatience.TryAsync(() => Run("WAITFOR DELAY '00:00:05'; SELECT 1", 1), "veritabanı listesi", waits, _ => { }, default));
        Assert.Contains("SQL Server yanıt vermedi: veritabanı listesi, 3 denemede", e.Message);
        Assert.Contains("meşguldü", Problems.Advice(e.Message).Text);
        calls = 0;
        await Assert.ThrowsAsync<SqlException>(() => SqlPatience.TryAsync(() => { calls++; return Run("SELECT x FROM olmayan_tablo", 30); }, "x", waits, _ => { }, default));
        Assert.Equal(1, calls);

        // Günlük iş yaklaşık yarım saat sabreder, sık çalışan iş kısa.
        Assert.Equal(33, SqlPatience.Waits(new Job { Schedule = new Schedule { Type = "daily" } }).Sum(w => w.TotalMinutes));
        Assert.True(SqlPatience.Waits(new Job { Schedule = new Schedule { Type = "minutes", Interval = 15 } }).Sum(w => w.TotalMinutes) < 2);

        // O sırada çalışan işlem günlüğe yazılır.
        var busy = Run("WAITFOR DELAY '00:00:04'; SELECT 1", 30);
        await Task.Delay(1000);
        lines.Clear();
        await SqlPatience.LogActivityAsync(new Job { DbServer = LocalDb }, lines.Add, default);
        Assert.Contains(lines, l => l.Contains("WAITFOR"));
        await busy;
    }

    [Fact]
    public async Task Database_sizes_list_data_log_and_growth()
    {
        using var s = new Sandbox();
        var files = Directory.CreateDirectory(Path.Combine(s.Root, "mdf")).FullName;
        var name = "b360_" + Guid.NewGuid().ToString("N")[..8];
        await Sql($"CREATE DATABASE [{name}] ON (NAME=d, FILENAME='{files}\\{name}.mdf', SIZE=24MB) LOG ON (NAME=l, FILENAME='{files}\\{name}.ldf', SIZE=8MB)");
        try
        {
            var job = DbJob("Boyut", "mssql");
            job.DbServer = LocalDb;
            job.DbNames = new() { name };
            var size = Assert.Single(await MsSql.SizesAsync(job, default));
            Assert.Equal(name, size.Name);
            Assert.True(size.DataBytes >= 24L << 20, size.ToString());
            Assert.True(size.LogBytes >= 8L << 20, size.ToString());
            Assert.Null(size.DailyGrowth);   // yedek geçmişi yok
        }
        finally { await Drop(name); }
    }

    [Fact]
    public void Health_check_lists_what_to_do_per_database()
    {
        var now = new DateTime(2026, 12, 11, 9, 0, 0);
        var gb = 1L << 30;
        DbFacts Facts(string recovery = "FULL", DateTime? full = null, DateTime? log = null, DateTime? check = null, bool shrink = false, string verify = "CHECKSUM") =>
            new("ERP", "ONLINE", recovery, shrink, false, verify, true, true, full, log, check, now.AddYears(-1));
        var size = new DbSize("ERP", 38 * gb, 30 * gb, 99.8, 2 * gb);

        // Sağlıklı veritabanı: bulgu yok.
        var healthyFiles = new[] { new DbFile("ERP", false, 38 * gb, -1, 256L << 20, 0, "D:/ERP.mdf", 900 * gb), new DbFile("ERP_log", true, 4 * gb, -1, 256L << 20, 0, "L:/ERP.ldf", 100 * gb) };
        Assert.Empty(DbHealth.Evaluate(Facts(full: now.AddHours(-8), log: now.AddMinutes(-30), check: now.AddDays(-2)), new DbSize("ERP", 38 * gb, 4 * gb, 20, 100L << 20), new MsSql.LogState(20, "NOTHING"), healthyFiles, now));

        // Log dolu, büyüyemiyor, log yedeği yok, CHECKDB hiç çalışmamış, AUTO_SHRINK açık, veri dosyası sınırda.
        var files = new[] { new DbFile("ERP", false, 38 * gb, 40 * gb, 256L << 20, 0, "D:/ERP.mdf", 900 * gb), new DbFile("ERP_log", true, 30 * gb, 30 * gb, 0, 0, "L:/ERP.ldf", 100 * gb) };
        var found = DbHealth.Evaluate(Facts(full: now.AddHours(-8), check: new DateTime(1900, 1, 1), shrink: true, verify: "NONE"), size, new MsSql.LogState(99.8, "LOG_BACKUP", false), files, now);
        string All() => string.Join("\n", found.Select(f => $"{f.Priority} {f.Title} | {f.Command}"));
        Assert.Contains(found, f => f.Priority == DbHealth.High && f.Title.Contains("Log dosyası dolu ve büyüyemiyor") && f.Command == "BACKUP LOG [ERP] TO DISK = N'ERP_LOG.trn' WITH COMPRESSION, CHECKSUM;");
        Assert.Single(found, f => f.NeedsLogBackup);   // aynı veritabanına tek log uyarısı
        Assert.Contains(DbHealth.Evaluate(Facts(full: now.AddHours(-8), check: now), size with { LogBytes = gb, LogUsedPercent = 30 }, new MsSql.LogState(30, "LOG_BACKUP"), healthyFiles, now),
            f => f.NeedsLogBackup && f.Title.Contains("log yedeği alınmıyor (son: hiç)") && f.Fix.Contains("SIMPLE yapmak"));
        Assert.Contains(found, f => f.Priority == DbHealth.High && f.Title.Contains("\"ERP\" üst sınırına dayandı"));
        Assert.Contains(found, f => f.Priority == DbHealth.High && f.Title.Contains("yaklaşık 1 gün sonra biter"));   // 2 GB kaldı, günde 2 GB
        Assert.Contains(found, f => f.Priority == DbHealth.Medium && f.Title.Contains("CHECKDB hiç çalıştırılmamış"));
        Assert.Contains(found, f => f.Title.Contains("AUTO_SHRINK") && f.Command == "ALTER DATABASE [ERP] SET AUTO_SHRINK OFF;");
        Assert.Contains(found, f => f.Title.Contains("Sayfa doğrulama NONE"));
        Assert.Contains(found, f => f.Title.Contains("\"ERP_log\" büyüyemez"));
        Assert.True(found.Select(f => f.Priority).SequenceEqual(found.Select(f => f.Priority).Order()), All());

        // SIMPLE modda log yedeği istenmez; yedek geçmişi okunamadıysa yedek bulgusu üretilmez.
        Assert.DoesNotContain(DbHealth.Evaluate(Facts("SIMPLE", full: now.AddHours(-8), check: now), size with { LogBytes = gb }, null, healthyFiles, now), f => f.Title.Contains("log yedeği"));
        Assert.DoesNotContain(DbHealth.Evaluate(Facts() with { BackupHistoryKnown = false }, size with { LogBytes = gb }, null, healthyFiles, now), f => f.Title.Contains("yedek"));
        // Always On: SIMPLE önerilmez; log yedeği başka replikada alınıyor olabilir, yalnızca log gerçekten bekliyorsa bildirilir.
        var ag = Facts(full: now.AddHours(-8), check: now) with { InAg = true };
        Assert.DoesNotContain(DbHealth.Evaluate(ag, size with { LogBytes = gb, LogUsedPercent = 10 }, new MsSql.LogState(10, "NOTHING"), healthyFiles, now), f => f.NeedsLogBackup);
        var waiting = Assert.Single(DbHealth.Evaluate(ag, size with { LogBytes = gb, LogUsedPercent = 40 }, new MsSql.LogState(40, "LOG_BACKUP"), healthyFiles, now), f => f.NeedsLogBackup);
        Assert.Contains("SIMPLE moda alınamaz", waiting.Fix);
        Assert.Contains(DbHealth.Evaluate(ag, size, new MsSql.LogState(95, "AVAILABILITY_REPLICA"), healthyFiles, now), f => f.Fix.Contains("ikincil replikası geride"));
        // Şişmiş log dosyası için küçültme komutu; AG'de birincilde çalıştırılır.
        Assert.Contains(DbHealth.Evaluate(ag, size with { LogBytes = 50 * gb }, new MsSql.LogState(10, "NOTHING"), files, now), f => f.Command == "USE [ERP]; DBCC SHRINKFILE (N'ERP_log', 4096);" && f.Fix.Contains("birincil replikada"));

        // Küçültme hedefi dosyadan küçük olur; 2 GB'ın altındaki log sorun sayılmaz.
        List<DbFinding> Shrink(long log) => DbHealth.Evaluate(ag, new DbSize("ERP", gb, log, 5, 0), new MsSql.LogState(5, "NOTHING"),
            new[] { healthyFiles[0], healthyFiles[1] with { Size = log } }, now).Where(f => f.Command?.Contains("SHRINKFILE") == true).ToList();
        Assert.EndsWith("(N'ERP_log', 1024);", Assert.Single(Shrink(5 * gb / 2)).Command);
        Assert.EndsWith("(N'ERP_log', 4096);", Assert.Single(Shrink(7 * gb)).Command);
        Assert.Empty(Shrink(3 * gb / 2));

        // Toplu betik: türe göre gruplanır, her komut GO ile ayrılır, log yedeği komutu girmez.
        var bulk = new List<DbReport> { new(size, files, Facts(), found), new(size with { Name = "Arsiv" }, files, ag, Shrink(7 * gb)) };
        var groups = DbHealth.CommandGroups(bulk);
        Assert.Equal(new[] { false, false, true }, groups.Select(g => g.Heavy));
        Assert.Equal(new[] { "DBCC CHECKDB ([ERP]) WITH NO_INFOMSGS;" }, groups[2].Commands);
        var script = DbHealth.Script(groups);
        Assert.DoesNotContain("BACKUP LOG", script);
        Assert.Contains("SET AUTO_SHRINK OFF;" + Environment.NewLine + "GO" + Environment.NewLine, script);
        Assert.Equal(groups.Sum(g => g.Commands.Count), script.Split(Environment.NewLine).Count(l => l == "GO"));
        Assert.Equal("", DbHealth.Script(Array.Empty<DbCommandGroup>()));

        // Çözüm işi: yalnızca log yedeği bekleyen veritabanları, saatlik, COPY_ONLY kapalı.
        var parent = new Job { Id = 5, Name = "Gece", Mode = "database", DbEngine = "mssql", DbServer = "srv", DbAll = true, DbType = "full", DbCopyOnly = true, DbRestoreTest = true, Keep = 3, Targets = new() { "gdrive" } };
        var reports = new List<DbReport> { new(size, files, Facts(), found), new(new DbSize("Temiz", gb, gb / 8, 5, 0), healthyFiles, null, new List<DbFinding>()) };
        var logJob = DbHealth.LogJobFor(parent, reports)!;
        Assert.Equal((0L, "Gece Log", "log", false, false, false), (logJob.Id, logJob.Name, logJob.DbType, logJob.DbAll, logJob.DbCopyOnly, logJob.DbRestoreTest));
        Assert.Equal(new[] { "ERP" }, logJob.DbNames);
        Assert.Equal(("minutes", 15, 0, 7), (logJob.Schedule.Type, logJob.Schedule.Interval, logJob.Keep, logJob.KeepDays));
        Assert.Equal(("full", true), (parent.DbType, parent.DbAll));   // ana iş değişmez
        Assert.Null(DbHealth.LogJobFor(parent, reports.Skip(1).ToList()));
        // Eski tam yedek.
        Assert.Contains(DbHealth.Evaluate(Facts("SIMPLE", full: now.AddDays(-9), check: now), size with { LogBytes = gb }, null, healthyFiles, now), f => f.Title == "Son tam yedek: 9 gün önce");
    }

    [Fact]
    public async Task Database_report_reads_files_settings_and_findings()
    {
        using var s = new Sandbox();
        var files = Directory.CreateDirectory(Path.Combine(s.Root, "mdf")).FullName;
        var name = "b360_" + Guid.NewGuid().ToString("N")[..8];
        await Sql($"CREATE DATABASE [{name}] ON (NAME=d, FILENAME='{files}\\{name}.mdf', SIZE=24MB, MAXSIZE=64MB, FILEGROWTH=8MB) LOG ON (NAME=l, FILENAME='{files}\\{name}.ldf', SIZE=8MB, FILEGROWTH=10%)");
        try
        {
            await Sql($"ALTER DATABASE [{name}] SET AUTO_SHRINK ON");
            var job = DbJob("Rapor", "mssql");
            job.DbServer = LocalDb;
            job.DbNames = new() { name };
            var report = Assert.Single(await MsSql.ReportAsync(job, default));
            var data = Assert.Single(report.Files, f => !f.IsLog);
            Assert.Equal((64L << 20, 8L << 20, 0), (data.Max, data.GrowthBytes, data.GrowthPercent));
            Assert.True(data.VolumeFree > 0, data.ToString());
            var log = Assert.Single(report.Files, f => f.IsLog);
            Assert.Equal(10, log.GrowthPercent);
            Assert.NotNull(report.Facts);
            Assert.True(report.Facts!.AutoShrink);
            Assert.Contains(report.Findings, f => f.Title.Contains("AUTO_SHRINK"));
            Assert.Contains(report.Findings, f => f.Title.Contains("yüzdeyle büyüyor (%10)"));
        }
        finally { await Drop(name); }
    }

    [Fact]
    public void Largest_databases_are_backed_up_first()
    {
        DbInfo Db(string n) => new(n, "ONLINE", "FULL", false, null, null, null, true);
        var sizes = new Dictionary<string, long> { ["Kucuk"] = 10, ["Buyuk"] = 900, ["Orta"] = 400 };
        var order = MsSql.LargestFirst(new[] { Db("Kucuk"), Db("Bilinmiyor"), Db("Buyuk"), Db("Orta") }, sizes).Select(d => d.Name);
        Assert.Equal(new[] { "Buyuk", "Orta", "Kucuk", "Bilinmiyor" }, order);
    }

    [Fact]
    public async Task Sql_job_backs_up_largest_first_and_overlaps_next_backup_with_compression()
    {
        using var s = new Sandbox();
        var bak = Directory.CreateDirectory(Path.Combine(s.Root, "bak")).FullName;
        var files = Directory.CreateDirectory(Path.Combine(s.Root, "mdf")).FullName;
        var tag = Guid.NewGuid().ToString("N")[..6];
        var dbs = new[] { ($"b360_a{tag}", 16), ($"b360_b{tag}", 96), ($"b360_c{tag}", 48) };
        foreach (var (n, mb) in dbs)
            await Sql($"CREATE DATABASE [{n}] ON (NAME=d, FILENAME='{files}\\{n}.mdf', SIZE={mb}MB) LOG ON (NAME=l, FILENAME='{files}\\{n}.ldf')");
        try
        {
            foreach (var (n, _) in dbs)
                await Sql("CREATE TABLE t(a char(4000)); INSERT t SELECT TOP 50 'x' FROM sys.all_objects", n);
            var job = DbJob("Sira", "mssql");
            job.DbServer = LocalDb;
            job.DbNames = dbs.Select(d => d.Item1).ToList();
            job.DbBackupDir = bak;
            Db.Save(job);
            var sizes = await MsSql.DataSizesAsync(job, default);
            Assert.True(sizes[dbs[1].Item1] > sizes[dbs[2].Item1] && sizes[dbs[2].Item1] > sizes[dbs[0].Item1], string.Join(", ", dbs.Select(d => $"{d.Item1}={sizes.GetValueOrDefault(d.Item1)}")));
            var lines = new List<string>();
            var r = await BackupRunner.RunAsync(job.Id, l => { lock (lines) lines.Add(l); }, default);
            Assert.True(r.Status == "success", r.Detail);

            List<string> snapshot;
            lock (lines) snapshot = lines.ToList();
            int At(string text) => snapshot.FindIndex(l => l.Contains(text));
            var (a, b, c) = (dbs[0].Item1, dbs[1].Item1, dbs[2].Item1);
            // Büyükten küçüğe: b (40 MB), c (20 MB), a (8 MB)
            Assert.True(At($"[{b}] SQL Server yedeği") < At($"[{c}] SQL Server yedeği") && At($"[{c}] SQL Server yedeği") < At($"[{a}] SQL Server yedeği"), string.Join("\n", snapshot));
            Assert.Contains(snapshot, l => l.Contains("Sıra büyükten küçüğe:") && l.Contains(b));
            // Sıradakinin SQL yedeği, öncekinin sıkıştırması bitmeden başlar.
            Assert.True(At($"[{c}] SQL Server yedeği") < At($"[{b}_FULL.7z] tamam."), string.Join("\n", snapshot));
            foreach (var (n, _) in dbs) Assert.Single(Directory.GetFiles(s.Cloud1, $"{n}_FULL_*.7z", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetFiles(bak));   // ara .bak dosyaları silinir
        }
        finally { foreach (var (n, _) in dbs) await Drop(n); }
    }

    [Theory]
    [InlineData(99.6, "LOG_BACKUP", false, "full", true, "is full due to 'LOG_BACKUP'")]
    [InlineData(100, "NOTHING", false, "diff", true, "is full (%100 dolu, dosya büyüyemiyor)")]
    [InlineData(99.8, "LOG_BACKUP", true, "full", false, "düzenli log yedeği")]   // büyüyebilen günlük dolu değildir: yedek alınır, uyarılır
    [InlineData(100, "NOTHING", true, "full", null, "")]
    [InlineData(99.6, "LOG_BACKUP", false, "log", null, "")]          // log yedeği günlüğü boşaltır, engellenmez
    [InlineData(93, "LOG_BACKUP", true, "full", false, "düzenli log yedeği")]
    [InlineData(93, "CHECKPOINT", true, "full", null, "")]
    [InlineData(40, "LOG_BACKUP", true, "full", null, "")]
    public void Full_transaction_log_stops_the_backup_before_it_hangs(double percent, string wait, bool canGrow, string type, bool? fail, string expected)
    {
        var check = MsSql.LogCheck("Muhasebe", new MsSql.LogState(percent, wait, canGrow), type);
        Assert.Equal(fail, check?.Fail);
        if (check is { } c) Assert.Contains(expected, c.Message);
        Assert.Null(MsSql.LogCheck("Muhasebe", null, "full"));
    }

    [Fact]
    public async Task Database_with_full_log_fails_fast_and_others_are_still_backed_up()
    {
        using var s = new Sandbox();
        var (full, ok) = ("b360_" + Guid.NewGuid().ToString("N")[..8], "b360_" + Guid.NewGuid().ToString("N")[..8]);
        var bak = Directory.CreateDirectory(Path.Combine(s.Root, "bak")).FullName;
        var files = Directory.CreateDirectory(Path.Combine(s.Root, "mdf")).FullName;
        await Sql($"CREATE DATABASE [{full}] ON (NAME=d, FILENAME='{files}\\{full}.mdf') LOG ON (NAME=l, FILENAME='{files}\\{full}.ldf', SIZE=1MB, MAXSIZE=1MB, FILEGROWTH=0)");
        await Sql($"CREATE DATABASE [{ok}] ON (NAME=d, FILENAME='{files}\\{ok}.mdf') LOG ON (NAME=l, FILENAME='{files}\\{ok}.ldf')");
        try
        {
            // Tam kurtarma modunda ilk tam yedekten sonra günlük, log yedeği alınmadıkça boşalmaz.
            await Sql($"ALTER DATABASE [{full}] SET RECOVERY FULL; ALTER DATABASE [{full}] SET AUTO_CLOSE OFF; BACKUP DATABASE [{full}] TO DISK='NUL'");
            try { await Sql("CREATE TABLE t(a char(4000)); WHILE 1=1 INSERT t VALUES ('x')", full); }
            catch (Microsoft.Data.SqlClient.SqlException e) when (e.Number == 9002) { }
            var job = DbJob("Gunluk", "mssql");
            job.DbServer = LocalDb;
            job.DbNames = new() { full, ok };
            job.DbBackupDir = bak;
            Db.Save(job);
            var states = await MsSql.LogStatesAsync(job, default);
            Assert.True(states.ContainsKey(full), string.Join(", ", states.Keys));
            Assert.True(states[full].PercentUsed >= MsSql.LogFullPercent, $"%{states[full].PercentUsed} {states[full].Wait}");
            Assert.Equal("LOG_BACKUP", states[full].Wait);
            Assert.False(states[full].CanGrow);
            Assert.True(states.GetValueOrDefault(ok)?.CanGrow ?? true);   // LocalDB kapalı (AUTO_CLOSE) veritabanını listelemeyebilir

            var lines = new List<string>();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var r = await BackupRunner.RunAsync(job.Id, l => { lock (lines) lines.Add(l); }, default);
            Assert.True(watch.Elapsed < TimeSpan.FromMinutes(2), watch.Elapsed.ToString());
            Assert.Equal("failed", r.Status);
            lock (lines) Assert.Contains(lines, l => l.Contains($"[{full}_FULL] HATA: The transaction log for database '{full}' is full due to 'LOG_BACKUP'"));
            Assert.Single(Directory.GetFiles(s.Cloud1, $"{ok}_FULL_*.7z", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetFiles(s.Cloud1, $"{full}_FULL_*", SearchOption.AllDirectories));
            var open = Problems.List(0, true).Single(p => p.Item == $"{full}_FULL");
            Assert.Contains("log yedeğini alın", Problems.Advice(open.Message).Text);
        }
        finally
        {
            try { await Sql($"BACKUP LOG [{full}] TO DISK='NUL'"); } catch (Microsoft.Data.SqlClient.SqlException) { }
            await Drop(full);
            await Drop(ok);
        }
    }

    [Fact]
    public async Task Security_notes_flag_sa_without_changing_server()
    {
        var job = DbJob("Guv", "mssql");
        job.DbServer = LocalDb;
        var windows = await MsSql.SecurityNotesAsync(job, default);
        Assert.DoesNotContain(windows, n => n.StartsWith("sa "));
        job.DbAuth = "sql";
        job.DbUser = "SA";
        Assert.Contains(await MsSql.SecurityNotesAsync(job, default), n => n.StartsWith("sa "));
    }

    [Fact]
    public async Task Damaged_sql_server_backup_is_recognized_as_corrupt()
    {
        using var s = new Sandbox();
        var name = "b360_" + Guid.NewGuid().ToString("N")[..8];
        var bak = Directory.CreateDirectory(Path.Combine(s.Root, "bak")).FullName;
        var files = Directory.CreateDirectory(Path.Combine(s.Root, "mdf")).FullName;
        await Sql($"CREATE DATABASE [{name}] ON (NAME=d, FILENAME='{files}\\{name}.mdf') LOG ON (NAME=l, FILENAME='{files}\\{name}.ldf')");
        try
        {
            await Sql("CREATE TABLE t(a char(4000)); INSERT t VALUES ('x'),('y'),('z')", name);
            var job = DbJob("Hasar", "mssql");
            job.DbServer = LocalDb;
            job.DbNames = new() { name };
            var db = (await MsSql.ListAsync(job, default)).Single(d => d.Name == name);
            var path = Path.Combine(bak, "x.bak");
            await MsSql.BackupAsync(job, db, "full", true, path, null, default);
            await MsSql.VerifyAsync(job, path, null, default);

            var bytes = File.ReadAllBytes(path);
            for (var i = bytes.Length / 3; i < bytes.Length * 2 / 3; i += 512) bytes[i] ^= 0xFF;
            File.WriteAllBytes(path, bytes);

            var error = await Assert.ThrowsAsync<SqlException>(() => MsSql.VerifyAsync(job, path, null, default));
            Assert.True(BackupHealth.IsCorruption(error), string.Join(",", error.Errors.Cast<SqlError>().Select(x => x.Number)));
        }
        finally { await Drop(name); }
    }

    [Fact]
    public async Task Mysql_dump_against_temporary_server()
    {
        var port = Environment.GetEnvironmentVariable("BACKUP360_MYSQL_TEST_PORT");
        Assert.False(string.IsNullOrEmpty(port), "BACKUP360_MYSQL_TEST_PORT ayarlanmadı");
        using var s = new Sandbox();
        var job = DbJob("My", "mysql");
        job.DbServer = "127.0.0.1";
        job.DbPort = int.Parse(port!);
        job.DbUser = "b360";
        job.DbPasswordEnc = Secrets.Protect("Pa\"ss\\w0rd!");
        job.DbAll = true;
        Assert.Contains("b360test", await MySqlEngine.ListAsync(job, default));
        Db.Save(job);
        var r = await BackupRunner.RunAsync(job.Id, null, default);
        Assert.True(r.Status == "success", r.Detail);
        var dump = await Extract(Directory.GetFiles(s.Cloud1, "b360test_*.7z", SearchOption.AllDirectories).Single(), Path.Combine(s.Root, "acik"));
        var text = File.ReadAllText(dump);
        Assert.Contains("Dump completed", text);
        Assert.Contains("ğüş", text);
    }
}

public class ServiceTests
{
    private static Job Dated(Sandbox s, string root) => new()
    {
        Name = "Gun", Mode = "dated", Sources = new() { root }, Formats = new() { "7z" }, Targets = new() { "gdrive" },
    };

    private static string[] Files(string dir) =>
        Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(dir, f).Replace('\\', '/')).OrderBy(x => x).ToArray();

    private static string Root(Sandbox s, params string[] subs)
    {
        var root = Directory.CreateDirectory(Path.Combine(s.Root, "Ana")).FullName;
        foreach (var n in subs)
        {
            Directory.CreateDirectory(Path.Combine(root, n));
            File.WriteAllText(Path.Combine(root, n, "a.txt"), n);
        }
        return root;
    }

    [Fact]
    public async Task Folder_output_is_uncompressed_in_date_folder()
    {
        using var s = new Sandbox();
        var root = Root(s, "Satis");
        File.WriteAllText(Path.Combine(root, "kok.txt"), "kok");
        var job = Dated(s, root);
        job.DatedOutput = "folder";
        job.Formats.Clear();
        Db.Save(job);
        var r = await BackupRunner.RunAsync(job.Id, null, default);
        Assert.True(r.Status == "success", r.Detail);
        var today = DateTime.Now.ToString("yyyy-MM-dd");
        Assert.Equal(new[] { $"Backup360/Gun/{today}/Satis/a.txt", $"Backup360/Gun/{today}/_KokDosyalar/kok.txt" }.OrderBy(x => x), Files(s.Cloud1));
    }

    [Fact]
    public async Task Multiple_sources_become_subfolders_of_the_day_folder()
    {
        using var s = new Sandbox();
        var a = Directory.CreateDirectory(Path.Combine(s.Root, "Muhasebe", "Faturalar")).FullName;
        var b = Directory.CreateDirectory(Path.Combine(s.Root, "Satis", "Teklifler")).FullName;
        File.WriteAllText(Path.Combine(a, "a.txt"), "a");
        File.WriteAllText(Path.Combine(b, "b.txt"), "b");
        var job = new Job { Name = "Gun", Mode = "dated", DatedOutput = "folder", Sources = new() { Path.Combine(s.Root, "Muhasebe"), Path.Combine(s.Root, "Satis") }, Targets = new() { "gdrive" } };
        Db.Save(job);
        var r = await BackupRunner.RunAsync(job.Id, null, default);
        Assert.True(r.Status == "success", r.Detail);
        var today = DateTime.Now.ToString("yyyy-MM-dd");
        Assert.Equal(new[] { $"Backup360/Gun/{today}/Muhasebe/Faturalar/a.txt", $"Backup360/Gun/{today}/Satis/Teklifler/b.txt" }, Files(s.Cloud1));

        var baseDir = Path.Combine(s.Cloud1, "J");
        foreach (var p in new[] { "2020-01-01/Muhasebe/Faturalar", "2020-01-02/Muhasebe/Faturalar", "2020-01-01/Satis/Teklifler" })
        {
            Directory.CreateDirectory(Path.Combine(baseDir, p));
            File.WriteAllText(Path.Combine(baseDir, p, "a.txt"), "x");
        }
        Assert.Equal(1, await Cloud.ApplyFolderRetentionAsync("gdrive", "J", 0, 5, null, default, 3));
        Assert.False(Directory.Exists(Path.Combine(baseDir, "2020-01-01", "Muhasebe", "Faturalar")));
        Assert.True(Directory.Exists(Path.Combine(baseDir, "2020-01-01", "Satis", "Teklifler")));
    }

    [Fact]
    public async Task Each_subfolder_becomes_its_own_archive_without_date_folder()
    {
        using var s = new Sandbox();
        var root = Root(s, "Proje1", "Proje2", "Proje3");
        File.WriteAllText(Path.Combine(root, "Proje2", "b.txt"), "ikinci");
        var job = new Job { Name = "Projeler", Mode = "dated", UseDateFolder = false, DatedOutput = "archive", Sources = new() { root }, Formats = new() { "7z" }, Targets = new() { "gdrive" } };
        Db.Save(job);
        Assert.Equal("success", (await BackupRunner.RunAsync(job.Id, null, default)).Status);
        var files = Files(s.Cloud1);
        Assert.Equal(3, files.Length);
        Assert.All(files, f => Assert.Matches(@"^Backup360/Projeler/\d{2}-\d{2}-\d{4}_\d{2}_\d{2}/Proje\d_\d{8}-\d{6}\.7z$", f));

        var dest = Path.Combine(s.Root, "acik");
        var (code, text) = await Proc.RunAsync(Tools.SevenZip()!, new[] { "x", "-y", "-o" + dest, Directory.GetFiles(s.Cloud1, "Proje2_*.7z", SearchOption.AllDirectories).Single() }, null, default);
        Assert.True(code == 0, text);
        Assert.Equal("ikinci", File.ReadAllText(Path.Combine(dest, "Proje2", "b.txt")));

        await Task.Delay(1100);
        File.AppendAllText(Path.Combine(root, "Proje3", "a.txt"), "degisti");
        Assert.Equal("success", (await BackupRunner.RunAsync(job.Id, null, default)).Status);
        var after = Files(s.Cloud1);
        Assert.Equal(4, after.Length);
        Assert.Equal(2, after.Count(f => f.Contains("/Proje3_")));
    }

    [Fact]
    public async Task Each_subfolder_can_be_sent_uncompressed_in_turn()
    {
        using var s = new Sandbox();
        var root = Root(s, "Proje1", "Proje2");
        var job = new Job { Name = "Duz", Mode = "dated", UseDateFolder = false, DatedOutput = "folder", Sources = new() { root }, Targets = new() { "gdrive" } };
        Db.Save(job);
        var r = await BackupRunner.RunAsync(job.Id, null, default);
        Assert.True(r.Status == "success", r.Detail);
        var run = Directory.GetDirectories(Path.Combine(s.Cloud1, "Backup360", "Duz")).Single();
        Assert.NotNull(WorkFolder.ParseRunFolder(Path.GetFileName(run)));
        Assert.Equal(new[] { "Proje1/a.txt", "Proje2/a.txt" }, Files(run));
    }

    [Fact]
    public async Task Days_filter_skips_old_folders()
    {
        using var s = new Sandbox();
        var root = Root(s, "Yeni", "Eski");
        File.SetLastWriteTime(Path.Combine(root, "Eski", "a.txt"), DateTime.Now.AddDays(-30));
        var job = Dated(s, root);
        job.DaysFilter = 7;
        Db.Save(job);
        Assert.Equal("success", (await BackupRunner.RunAsync(job.Id, null, default)).Status);
        Assert.Contains("/Yeni_", Files(s.Cloud1).Single());
    }

    [Fact]
    public async Task Keep_days_removes_old_but_never_the_newest()
    {
        using var s = new Sandbox();
        var root = Root(s, "Satis");
        var job = Dated(s, root);
        job.Keep = 0;
        job.KeepDays = 10;
        Db.Save(job);
        var folder = Directory.CreateDirectory(Path.Combine(s.Cloud1, "Backup360", "Gun", "2020-01-01")).FullName;
        File.WriteAllText(Path.Combine(folder, "Satis_20200101-000000.7z"), "eski");
        var lone = Directory.CreateDirectory(Path.Combine(s.Cloud1, "Backup360", "Gun", "2020-02-02")).FullName;
        File.WriteAllText(Path.Combine(lone, "Muhasebe_20200202-000000.7z"), "tek kopya");
        Assert.Equal("success", (await BackupRunner.RunAsync(job.Id, null, default)).Status);
        var names = Files(s.Cloud1);
        Assert.DoesNotContain(names, n => n.Contains("Satis_20200101"));
        Assert.Contains(names, n => n.Contains("Muhasebe_20200202"));
        Assert.Equal(2, names.Length);
    }

    [Fact]
    public async Task Folder_retention_purges_only_old_date_item_folders()
    {
        using var s = new Sandbox();
        var baseDir = Path.Combine(s.Cloud1, "J");
        foreach (var p in new[] { "2020-01-01/Satis", "2020-01-02/Satis", "2020-01-01/Tek", "_baska/klasor" })
        {
            Directory.CreateDirectory(Path.Combine(baseDir, p));
            File.WriteAllText(Path.Combine(baseDir, p, "a.txt"), "x");
        }
        Assert.Equal(1, await Cloud.ApplyFolderRetentionAsync("gdrive", "J", 0, 5, null, default));
        Assert.False(Directory.Exists(Path.Combine(baseDir, "2020-01-01", "Satis")));
        Assert.True(Directory.Exists(Path.Combine(baseDir, "2020-01-02", "Satis")));
        Assert.True(Directory.Exists(Path.Combine(baseDir, "2020-01-01", "Tek")));
        Assert.True(Directory.Exists(Path.Combine(baseDir, "_baska", "klasor")));
    }

    [Fact]
    public async Task Connection_test_measures_and_cleans_up()
    {
        using var s = new Sandbox();
        var ok = await Cloud.TestAsync("gdrive", default);
        Assert.True(ok.Ok, ok.Message);
        Assert.True(ok.UploadBytesPerSecond > 0);
        Assert.Equal(ok.UploadBytesPerSecond, Estimator.KnownSpeed("gdrive"));
        Assert.Empty(Files(s.Cloud1));
        Assert.False((await Cloud.TestAsync("bilinmeyen", default)).Ok);
    }

    [Fact]
    public void Estimate_uses_measured_speed()
    {
        using var s = new Sandbox();
        var src = s.Tree("K");
        Estimator.StoreSpeed("gdrive", 1048576);
        var job = new Job { Name = "T", Mode = "mirror", Sources = new() { src }, Targets = new() { "gdrive", "nas" } };
        var text = Estimator.Describe(job);
        Assert.Contains("Kaynak boyutu", text);
        Assert.Contains("gdrive: 1 MB/sn", text);
        Assert.Contains("nas: hız bilinmiyor", text);
    }

    [Fact]
    public async Task Compression_reports_percent()
    {
        using var s = new Sandbox();
        var dir = Directory.CreateDirectory(Path.Combine(s.Root, "b")).FullName;
        File.WriteAllBytes(Path.Combine(dir, "b.bin"), RandomNumberGenerator.GetBytes(60_000_000));
        var seen = new List<int>();
        await Archiver.CreateAsync(Formats.Get("7z"), new ArchiveRequest(new[] { dir }, Array.Empty<string>(), Path.Combine(s.Root, "c"), 9, null), null, default, seen.Add);
        Assert.Contains(seen, p => p > 0);
    }

    internal sealed class FakeSmtp : IDisposable
    {
        private readonly TcpListener _l = new(IPAddress.Loopback, 0);
        public readonly List<string> Lines = new();
        public int Port => ((IPEndPoint)_l.LocalEndpoint).Port;

        public FakeSmtp()
        {
            _l.Start();
            _ = Task.Run(Serve);
        }

        private async Task Serve()
        {
            using var c = await _l.AcceptTcpClientAsync();
            using var stream = c.GetStream();
            using var r = new StreamReader(stream, Encoding.UTF8);
            using var w = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
            await w.WriteLineAsync("220 test");
            string? line;
            var data = false;
            while ((line = await r.ReadLineAsync()) != null)
            {
                lock (Lines) Lines.Add(line);
                if (data)
                {
                    if (line == ".") { data = false; await w.WriteLineAsync("250 ok"); }
                    continue;
                }
                if (line.StartsWith("DATA")) { data = true; await w.WriteLineAsync("354 go"); }
                else if (line.StartsWith("QUIT")) { await w.WriteLineAsync("221 bye"); return; }
                else await w.WriteLineAsync("250 ok");
            }
        }

        public void Dispose() => _l.Stop();
    }

    [Fact]
    public async Task Failed_job_sends_mail_and_success_does_not()
    {
        using var s = new Sandbox();
        using var smtp = new FakeSmtp();
        Notifier.Save(new SmtpSettings { Enabled = true, Host = "127.0.0.1", Port = smtp.Port, Security = "none", From = "yedek@ornek.com", To = "bt@ornek.com" });

        var good = new Job { Name = "Iyi", Mode = "archive", Sources = new() { s.Tree("K") }, Formats = new() { "7z" }, Targets = new() { "gdrive" } };
        Db.Save(good);
        Assert.Equal("success", (await BackupRunner.RunAsync(good.Id, null, default)).Status);
        Assert.Empty(smtp.Lines);

        var bad = new Job { Name = "Kotu", Mode = "archive", Sources = new() { s.Tree("L") }, Formats = new() { "7z" }, Targets = new() { "yok" } };
        Db.Save(bad);
        Assert.Equal("failed", (await BackupRunner.RunAsync(bad.Id, null, default)).Status);
        lock (smtp.Lines)
        {
            Assert.Contains(smtp.Lines, l => l.StartsWith("RCPT TO:<bt@ornek.com>"));
            Assert.Contains(smtp.Lines, l => l.StartsWith("Subject:") && l.Contains("Kotu"));
        }
    }

    [Fact]
    public async Task Corrupt_backup_sends_distinct_mail()
    {
        using var s = new Sandbox();
        using var smtp = new FakeSmtp();
        Notifier.Save(new SmtpSettings { Enabled = true, Host = "127.0.0.1", Port = smtp.Port, Security = "none", From = "yedek@ornek.com", To = "bt@ornek.com", OnWarning = false });
        var fake = Path.Combine(s.Root, "bozuk.db");
        File.WriteAllText(fake, "bu bir veritabani degil, sadece metin dosyasi");
        var job = new Job { Name = "Kritik", Mode = "database", DbEngine = "sqlite", DbNames = new() { fake }, DbAll = false, Formats = new() { "7z" }, Targets = new() { "gdrive" } };
        Db.Save(job);
        Assert.Equal("corrupt", (await BackupRunner.RunAsync(job.Id, null, default)).Status);
        lock (smtp.Lines) Assert.Contains(smtp.Lines, l => l.StartsWith("Subject:") && l.Contains("YEDEK BOZUK") && l.Contains("Kritik"));
    }

    [Fact]
    public async Task Mail_failure_does_not_change_backup_result()
    {
        using var s = new Sandbox();
        Notifier.Save(new SmtpSettings { Enabled = true, Host = "127.0.0.1", Port = 1, Security = "none", To = "a@b.com", From = "c@d.com", OnSuccess = true });
        var job = new Job { Name = "J", Mode = "archive", Sources = new() { s.Tree("K") }, Formats = new() { "7z" }, Targets = new() { "gdrive" } };
        Db.Save(job);
        Assert.Equal("success", (await BackupRunner.RunAsync(job.Id, null, default)).Status);
    }
}
