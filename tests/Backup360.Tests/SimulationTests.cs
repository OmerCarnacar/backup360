using Backup360.Core;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Backup360.Tests;

/// <summary>Simülasyon hiçbir şeyi değiştirmez ve gerçek çalışmanın yapacağını söyler.</summary>
public class SimulationTests
{
    private const long Gb = 1L << 30;

    private static Dictionary<string, long> Files(string dir) =>
        Directory.GetFiles(dir, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(dir, f).Replace('\\', '/'), f => new FileInfo(f).Length);

    private static string Item(string path) => System.Text.RegularExpressions.Regex.Replace(Path.GetFileName(path), @"_\d{8}-\d{6}\..+$", "");

    /// <summary>Hedefe, verilen gün önce alınmış gibi görünen yedek koyar ve kaydeder.</summary>
    private static string Old(Job job, string target, string item, int days, int bytes, string ext = "zip")
    {
        var at = DateTime.Now.AddDays(-days);
        var path = $"{at:yyyy-MM-dd}/{item}_{at:yyyyMMdd-HHmmss}.{ext}";
        var file = Path.Combine(target, Cloud.JobFolder(job), path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, new byte[bytes]);
        Db.RecordBackup("gdrive", Cloud.JobFolder(job), path, job.Id, job.Name, bytes, "a");
        return path;
    }

    private static Job Folders(Sandbox s)
    {
        foreach (var name in new[] { "Muhasebe", "Stok", "Arsiv" })
        {
            var dir = Directory.CreateDirectory(Path.Combine(s.Root, "kaynak", name)).FullName;
            File.WriteAllBytes(Path.Combine(dir, "veri.bin"), System.Security.Cryptography.RandomNumberGenerator.GetBytes(60_000 + name.Length * 10_000));
        }
        File.WriteAllText(Path.Combine(s.Root, "kaynak", "not.txt"), "kök dosyası");
        var job = new Job { Name = "Projeler", Mode = "dated", Sources = { Path.Combine(s.Root, "kaynak") }, Formats = new() { "zip" }, Level = 1, Keep = 0, KeepDays = 3, OnlyChanged = false, OnePerDay = true, Targets = { "gdrive" } };
        Db.Save(job);
        return job;
    }

    [Fact]
    public async Task Says_what_the_real_run_then_does_and_changes_nothing()
    {
        using var s = new Sandbox();
        var job = Folders(s);
        Assert.Equal("success", (await BackupRunner.RunAsync(job.Id, null, default)).Status);
        await Task.Delay(1100);   // yeni çalışmanın damgası farklı olsun
        foreach (var item in new[] { "Muhasebe", "Stok" }) { Old(job, s.Cloud1, item, 5, 40_000); Old(job, s.Cloud1, item, 2, 30_000); }
        Old(job, s.Cloud1, "Silinmis", 9, 20_000);   // kaynağı kalmayan öğenin tek yedeği korunur
        var before = Files(s.Cloud1);
        long Count(string table) => Db.Query($"SELECT COUNT(*) FROM {table}", r => r.GetInt64(0))[0];
        var counts = new[] { "runs", "problems", "backup_files" }.Select(Count).ToList();

        var sim = await Simulation.RunAsync(job, DateTime.Now, default, measure: _ => ("D:\\", 100 * Gb));

        Assert.Equal(before, Files(s.Cloud1));
        Assert.Equal(counts, new[] { "runs", "problems", "backup_files" }.Select(Count));
        Assert.True(sim.Level == "ok", sim.ToText());
        Assert.StartsWith("Yedek sığar", sim.Verdict);

        Assert.Equal("success", (await BackupRunner.RunAsync(job.Id, null, default)).Status);
        var after = Files(s.Cloud1);
        Assert.Equal(after.Keys.Except(before.Keys).Select(Item).Order(StringComparer.Ordinal), sim.Rows.Where(r => r.Step == "Yedekle").Select(r => r.What).Order(StringComparer.Ordinal));
        var disk = Assert.Single(sim.Disks);
        // Aynı içerik yeniden arşivlendi: diskte kalan yer de bayt bayt tutmalı.
        Assert.Equal(after.Values.Sum() - before.Values.Sum(), disk.FreeNow - disk.FreeAfter);
        Assert.Equal(80_000, sim.Rows.Where(r => r.Step == "Sil").Sum(r => r.Bytes));
        Assert.True(disk.Lowest < disk.FreeAfter);
        Assert.Equal(disk.FreeAfter, sim.Rows.Last(r => r.Step == "Yedekle").FreeAfter);
        // Satırlar ara dosyaları saymaz: her öğeden sonra yalnızca hedefte kalıcı değişen yer görünür.
        Assert.All(sim.Rows.Where(r => r.Step == "Yedekle"), r => Assert.True(r.FreeAfter >= disk.FreeAfter - after.Values.Sum() && r.FreeAfter > disk.Lowest));
    }

    [Fact]
    public async Task Says_which_item_does_not_fit()
    {
        using var s = new Sandbox();
        var job = Folders(s);
        (job.KeepDays, job.OnePerDay, job.ItemOrder) = (0, false, new() { "Arsiv", "Muhasebe", "Stok", "_KokDosyalar" });
        Db.Save(job);
        foreach (var item in new[] { "Muhasebe", "Stok", "Arsiv", "_KokDosyalar" }) Old(job, s.Cloud1, item, 1, 1000);
        Db.Exec("UPDATE backup_files SET size=$s WHERE path LIKE '%Muhasebe%'", ("$s", 90 * Gb));
        var sim = await Simulation.RunAsync(job, DateTime.Now, default, measure: _ => ("D:\\", 100 * Gb));
        Assert.Equal("error", sim.Level);
        Assert.StartsWith("Yedek sığmaz: D:\\ diskinde Muhasebe", sim.Verdict);
        Assert.Contains("80 GB yer eksik", sim.Verdict);   // arşiv ve hedefteki kopya aynı diskte: 180 GB gerekir

        // Hedef ayrı diskteyse aynı yedek sığar.
        sim = await Simulation.RunAsync(job, DateTime.Now, default, measure: p => (p.StartsWith(s.Cloud1, StringComparison.OrdinalIgnoreCase) ? "E:\\" : "D:\\", 100 * Gb));
        Assert.True(sim.Level == "ok", sim.ToText());
        Assert.Equal(2, sim.Disks.Count);
    }

    [Fact]
    public async Task Oldest_backups_are_deleted_only_until_there_is_room()
    {
        using var s = new Sandbox();
        var job = Folders(s);
        (job.KeepDays, job.OnePerDay, job.DeleteOldestWhenFull, job.ItemsOff) = (0, false, true, new() { "Stok", "Arsiv", "_KokDosyalar" });
        Db.Save(job);
        var free = Cloud.RoomMargin + 70_000L;
        foreach (var days in new[] { 4, 3, 2, 1 }) Old(job, s.Cloud1, "Muhasebe", days, 50_000);
        // Geçici klasör başka diskte; hedefte 50.000 bayta yer var, ama son yedek 100.000 bayt.
        Db.Exec("UPDATE backup_files SET size=100000 WHERE path LIKE $p", ("$p", $"{DateTime.Now.AddDays(-1):yyyy-MM-dd}%"));
        var sim = await Simulation.RunAsync(job, DateTime.Now, default, measure: p => p.StartsWith(s.Cloud1, StringComparison.OrdinalIgnoreCase) ? ("E:\\", free) : ("D:\\", 100 * Gb));
        var row = Assert.Single(sim.Rows, r => r.Step == "Yedekle");
        Assert.Contains("eski 1 yedek silinir", row.Detail);
        Assert.Equal(free + 50_000 - 100_000, row.FreeAfter);
        Assert.Equal(4, Files(s.Cloud1).Count);
    }

    [Fact]
    public async Task Broken_target_and_source_are_reported_and_first_backup_is_estimated()
    {
        using var s = new Sandbox();
        var job = Folders(s);
        var first = await Simulation.RunAsync(job, DateTime.Now, default, measure: _ => ("D:\\", 100 * Gb));
        Assert.Equal("ok", first.Level);
        Assert.All(first.Rows.Where(r => r.Step == "Yedekle"), r => Assert.True(r.Estimated && r.Bytes > 0));

        job.Sources = new() { Path.Combine(s.Root, "yok") };
        job.Targets = new() { "gdrive", "tanimsiz" };
        var broken = await Simulation.RunAsync(job, DateTime.Now, default, measure: _ => ("D:\\", 100 * Gb));
        Assert.Equal("error", broken.Level);
        Assert.Contains("2 kontrol", broken.Verdict);
        Assert.Contains("HATA", broken.ToText());
        Assert.Contains(broken.Rows, r => r.What.StartsWith("Hedef", StringComparison.Ordinal) && r.Level == "ok");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sql_server_job_lists_the_databases_the_real_run_takes(bool rawSql)
    {
        using var s = new Sandbox();
        const string server = @"(localdb)\MSSQLLocalDB";
        var name = "b360s_" + Guid.NewGuid().ToString("N")[..8];
        async Task Sql(string sql)
        {
            await using var c = new SqlConnection($"Data Source={server};Integrated Security=true;TrustServerCertificate=true;Pooling=false");
            await c.OpenAsync();
            await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 120 };
            await cmd.ExecuteNonQueryAsync();
        }
        var dir = Directory.CreateDirectory(Path.Combine(s.Root, "bak")).FullName;
        await Sql($"CREATE DATABASE [{name}] ON (NAME=d, FILENAME='{s.Root}\\{name}.mdf') LOG ON (NAME=l, FILENAME='{s.Root}\\{name}.ldf')");
        try
        {
            var job = new Job { Name = "Gece", Mode = "database", DbServer = server, DbAll = false, DbNames = { name }, DbBackupDir = dir, DbAgPolicy = "current", RawSql = rawSql, Formats = new() { "7z" }, Level = 1, Keep = 0, KeepDays = 3, OnePerDay = true, Targets = { "gdrive" } };
            Db.Save(job);
            var first = await Simulation.RunAsync(job, DateTime.Now, default, measure: _ => ("D:\\", 100 * Gb));
            Assert.True(first.Level == "ok", first.ToText());
            Assert.Empty(Files(s.Cloud1));
            Assert.Empty(Files(dir));
            Assert.Equal("success", (await BackupRunner.RunAsync(job.Id, null, default)).Status);
            var real = Files(s.Cloud1);
            Assert.Equal(real.Keys.Select(Item).Order(StringComparer.Ordinal), first.Rows.Where(r => r.Step == "Yedekle").Select(r => r.What).Order(StringComparer.Ordinal));

            // İkinci hesap gerçek boyutları bilir; bugünkü yedekler yenileriyle değişeceği için hedefte yer değişmez.
            var second = await Simulation.RunAsync(job, DateTime.Now.AddSeconds(2), default, measure: _ => ("D:\\", 100 * Gb));
            Assert.Equal(real.Values.Sum(), second.Bytes);
            Assert.All(second.Rows.Where(r => r.Step == "Yedekle"), r => Assert.False(r.Estimated));
            Assert.Equal(second.Disks[0].FreeNow, second.Disks[0].FreeAfter);
            Assert.Equal(real, Files(s.Cloud1));
        }
        finally { await Sql($"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]"); }
    }
}
