using System.Text.Json;
using Backup360.Core;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Backup360.Tests;

/// <summary>Always On yük devri: SQL Server hangi sunucuda çalışırsa çalışsın aynı veritabanları yedeklenir.</summary>
public class SqlClusterTests
{
    private const string One = @"(localdb)\b360iki", Two = @"(localdb)\MSSQLLocalDB";

    private static async Task Sql(string server, string sql)
    {
        await using var c = new SqlConnection($"Data Source={server};Integrated Security=true;TrustServerCertificate=true;Pooling=false");
        await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 120 };
        await cmd.ExecuteNonQueryAsync();
    }

    private static Job NewJob(string type = "full") => new()
    {
        Name = "Gece", Mode = "database", DbEngine = "mssql", DbServer = "DINLEYICI", DbAll = true, DbType = type, DbCopyOnly = true, DbAgPolicy = "current",
        RemoteFolder = "Backup360", Targets = new() { "gdrive" }, Formats = new() { "7z" },
    };

    private static DbInfo Ag(string name, string role, string sync = "SYNCHRONIZED", bool preferred = true) => new(name, "ONLINE", "FULL", true, "AG1", role, sync, preferred);
    private static DbInfo Own(string name, string recovery = "FULL", string state = "ONLINE") => new(name, state, recovery, false, null, null, null, true);

    private static async Task<SqlNode> Node(Job job, string name, bool connected, string? unreadable, params DbInfo[] all) => new()
    {
        Job = job, Name = name, Connected = connected, Unreadable = unreadable, All = all.Append(Own("master")).ToList(), Place = await SqlFolder.OpenAsync(job, @"Y:\yedek", default),
    };

    /// <summary>"sunucu: yedek adları" biçiminde, hangi veritabanının nereden alınacağı.</summary>
    private static string Map(SqlCluster c) => string.Join(" | ", c.Nodes.OrderBy(n => n.Name, StringComparer.Ordinal).Select(n => n.Name + ": " + string.Join(",", n.Chosen.Select(d => c.Label(n, d.Name)).Order(StringComparer.Ordinal))));

    private static readonly string[] Members = { Environment.MachineName, "SUNUCU2" };

    private static async Task WithHost(Func<Task> body)
    {
        using var s = new Sandbox();
        SqlFolder.HostOverride = _ => Environment.MachineName;
        try { await body(); }
        finally { SqlFolder.HostOverride = null; }
    }

    [Fact]
    public Task Databases_outside_the_group_are_taken_from_their_own_server_wherever_the_primary_is() => WithHost(async () =>
    {
        var job = NewJob();
        Db.Save(job);
        var here = Environment.MachineName;
        async Task<SqlCluster> At(bool moved) => SqlCluster.Plan(job, Members, new[]
        {
            await Node(job, moved ? "SUNUCU2" : here, true, null, moved ? new[] { Ag("ERP", "PRIMARY") } : new[] { Ag("ERP", "PRIMARY"), Own("Stok") }),
            await Node(job, moved ? here : "SUNUCU2", false, null, moved ? new[] { Ag("ERP", "SECONDARY"), Own("Stok") } : new[] { Ag("ERP", "SECONDARY") }),
        });
        string Names(SqlCluster c) => string.Join(",", c.Nodes.SelectMany(n => n.Chosen.Select(d => c.Label(n, d.Name))).Order(StringComparer.Ordinal));
        var (before, after) = (await At(false), await At(true));
        Assert.Equal("ERP,Stok,master,master_SUNUCU2", Names(before));
        Assert.Equal(Names(before), Names(after));   // yedek adları da aynı kalır: saklama ve log zinciri bölünmez
        Assert.Equal("SUNUCU2", after.Nodes.Single(n => n.Chosen.Any(d => d.Name == "ERP")).Name);
        Assert.Empty(after.Warnings);
        Assert.Null(after.Blocked);
    });

    [Fact]
    public Task Unreadable_primary_disk_falls_back_to_the_synchronized_copy() => WithHost(async () =>
    {
        var here = Environment.MachineName;
        async Task<SqlCluster> With(string type, string sync)
        {
            var job = NewJob(type);
            job.Name += " " + type + " " + sync;
            Db.Save(job);
            Db.RecordBackup("gdrive", "Backup360/Gece", "2026-12-22/Stok_FULL_20261222-010011.7z", job.Id, job.Name, 10, "a");
            return SqlCluster.Plan(job, Members, new[]
            {
                await Node(job, "SUNUCU2", true, "disk okunamıyor", Ag("ERP", "PRIMARY")),
                await Node(job, here, false, null, Ag("ERP", "SECONDARY", sync), Own("Stok")),
            });
        }
        var full = await With("full", "SYNCHRONIZED");
        Assert.Contains(full.Nodes.Single(n => n.Name == here).Chosen, d => d.Name == "ERP");
        Assert.Contains(full.Notes, n => n.Contains("eşitlenen Always On kopyasından"));
        Assert.Contains("master", Assert.Single(full.Warnings));   // öteki sunucunun sistem veritabanları alınamadı
        Assert.Empty(full.Failed);

        // Eşitlenmeyen kopya eski veri taşır, ikincilden fark yedeği alınamaz: açıkça hata verilir, kalanlar yedeklenir.
        foreach (var c in new[] { await With("full", "NOT SYNCHRONIZING"), await With("diff", "SYNCHRONIZED") })
        {
            Assert.Equal(("ERP", "disk okunamıyor"), Assert.Single(c.Failed));
            Assert.Contains(c.Nodes.Single(n => n.Name == here).Chosen, d => d.Name == "Stok");
            Assert.Null(c.Blocked);
        }
    });

    [Fact]
    public Task Unreachable_server_is_reported_with_the_databases_left_out() => WithHost(async () =>
    {
        var job = NewJob();
        Db.Save(job);
        var stamp = DateTime.Now.AddDays(-1).ToString("yyyyMMdd-HHmmss");
        Db.RecordBackup("gdrive", "Backup360/Gece", $"x/Stok_FULL_{stamp}.7z", job.Id, job.Name, 10, "a");
        Db.RecordBackup("gdrive", "Backup360/Gece", $"x/ERP_FULL_{stamp}.7z", job.Id, job.Name, 10, "a");
        var c = SqlCluster.Plan(job, Members, new[] { await Node(job, "SUNUCU2", true, null, Ag("ERP", "PRIMARY")) }, (Environment.MachineName, "ağ yolu yok"));
        Assert.Contains("1 veritabanı bu yüzden alınmadı: Stok.", Assert.Single(c.Warnings));
        Assert.Contains(c.Nodes[0].Chosen, d => d.Name == "ERP");
        Assert.Equal("master_SUNUCU2", c.Label(c.Nodes[0], "master"));
    });

    [Fact]
    public Task Log_backup_on_the_other_server_continues_only_known_databases() => WithHost(async () =>
    {
        var job = NewJob("log");
        Db.Save(job);
        Db.RecordBackup("gdrive", "Backup360/Gece", $"x/Stok_LOG_{DateTime.Now:yyyyMMdd-HHmmss}.7z", job.Id, job.Name, 10, "a");
        var c = SqlCluster.Plan(job, Members, new[]
        {
            await Node(job, "SUNUCU2", true, null, Ag("ERP", "PRIMARY")),
            await Node(job, Environment.MachineName, false, null, Ag("ERP", "SECONDARY"), Own("Stok"), Own("Baska"), Own("Rapor", "SIMPLE"), Own("Eski", "FULL", "OFFLINE")),
        });
        Assert.Equal(new[] { "Stok" }, c.Nodes[1].Chosen.Select(d => d.Name));
        Assert.Equal(new[] { "ERP" }, c.Nodes[0].Chosen.Select(d => d.Name));
        Assert.Empty(c.Warnings);   // on beş dakikada bir aynı uyarı verilmez
        Assert.Contains(c.Notes, n => n.Contains("Baska, Rapor, Eski"));
    });

    [Theory]
    [InlineData("SQLAG", true)]
    [InlineData("sqlag.firma.local,1433", true)]
    [InlineData("tcp:SUNUCU1", false)]
    [InlineData("sunucu1.firma.local", false)]
    [InlineData(@"SUNUCU1\ERP", false)]
    [InlineData("localhost", false)]
    [InlineData(".", false)]
    [InlineData(@"(localdb)\MSSQLLocalDB", false)]
    [InlineData("10.0.0.5", true)]
    [InlineData("10.0.0.9", false)]
    public void Only_a_listener_address_expands_to_all_servers(string address, bool follows) =>
        Assert.Equal(follows, SqlCluster.Follows(address, new[] { "SUNUCU1", @"SUNUCU1\ERP" }, new[] { "10.0.0.5" }));

    [Fact]
    public void Existing_jobs_are_read_with_the_setting_on() => Assert.True(JsonSerializer.Deserialize<Job>("""{"Name":"Gece","DbServer":"SQLAG"}""")!.DbAllServers);

    [Fact]
    public async Task Same_backups_are_taken_from_two_real_servers_before_and_after_the_move()
    {
        var (code, text) = await Proc.RunAsync("sqllocaldb", new[] { "create", "b360iki", "-s" }, null, default);
        Assert.True(code == 0, text);
        using var s = new Sandbox();
        var id = Guid.NewGuid().ToString("N")[..8];
        var (a, b) = ($"b360a_{id}", $"b360b_{id}");
        var dir = Directory.CreateDirectory(Path.Combine(s.Root, "bak")).FullName;
        var mdf = Directory.CreateDirectory(Path.Combine(s.Root, "mdf")).FullName;
        string Create(string n) => $"CREATE DATABASE [{n}] ON (NAME=d, FILENAME='{mdf}\\{n}.mdf') LOG ON (NAME=l, FILENAME='{mdf}\\{n}.ldf')";
        string Drop(string n) => $"IF DB_ID('{n}') IS NOT NULL BEGIN ALTER DATABASE [{n}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{n}] END";
        await Sql(One, Create(a));
        await Sql(Two, Create(b));
        SqlCluster.MembersOverride = _ => new() { One, Two };
        try
        {
            var job = NewJob();
            (job.DbServer, job.DbAll, job.DbNames, job.DbBackupDir) = (One, false, new() { a, b }, dir);
            Db.Save(job);
            async Task<List<string>> Run(string address)
            {
                job.DbServer = address;
                Db.Save(job);
                var r = await BackupRunner.RunAsync(job.Id, null, default);
                Assert.True(r.Status == "success", r.Detail);
                Assert.Empty(Directory.GetFiles(dir));
                var files = Directory.GetFiles(s.Cloud1, "*.7z", SearchOption.AllDirectories);
                var names = files.Select(f => System.Text.RegularExpressions.Regex.Replace(Path.GetFileName(f), @"_\d{8}-\d{6}\.7z$", "")).Order(StringComparer.Ordinal).ToList();
                foreach (var f in files) File.Delete(f);
                return names;
            }
            var before = await Run(One);
            Assert.Equal(8, before.Count);   // iki veritabanı, iki sunucunun master, model ve msdb'si
            Assert.Contains(a + "_FULL", before);
            Assert.Contains(b + "_FULL", before);
            Assert.Equal(before, await Run(Two));

            // Dinleyici hiç yanıt vermezse önceki çalışmadan bilinen sunuculara doğrudan bağlanılır.
            var direct = await SqlCluster.OpenAsync(job, (_, _) => throw new InvalidOperationException("SQL Server yanıt vermedi"), default);
            Assert.Equal(8, direct.Nodes.Sum(n => n.Chosen.Count));
            Assert.Contains("adresine bağlanılamadı", Assert.Single(direct.Warnings));

            // Kutu kapalıysa önceki davranış: yalnızca bağlanılan sunucu, düz adlarla.
            job.DbAllServers = false;
            (job.DbNames, job.DbServer) = (new() { b }, Two);
            Db.Save(job);
            Assert.Equal(new[] { b + "_FULL", "master_FULL", "model_FULL", "msdb_FULL" }, await Run(Two));
        }
        finally
        {
            SqlCluster.MembersOverride = null;
            await Sql(One, Drop(a));
            await Sql(Two, Drop(b));
        }
    }
}
