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
        // Baştaki silmeler güne göre toplanır, sonrakiler tek tek yazılır: hepsinin toplamı gerçekte silinenlerdir.
        Assert.Equal(before.Where(f => !after.ContainsKey(f.Key)).Sum(f => f.Value), sim.Rows.Where(r => r.Step == "Sil").Sum(r => r.Bytes));
        Assert.True(disk.Lowest < disk.FreeAfter);
        var use = Assert.Single(sim.Usage);
        Assert.Equal((before.Count, before.Values.Sum(), after.Count, after.Values.Sum()), (use.Files, use.Bytes, use.FilesAfter, use.BytesAfter));
        Assert.Equal(disk.FreeAfter, sim.Rows[^1].FreeAfter);
        // Satırlar ara dosyaları saymaz: her öğeden sonra yalnızca hedefte kalıcı değişen yer görünür.
        Assert.All(sim.Rows.Where(r => r.Step == "Yedekle"), r => Assert.True(r.FreeAfter > disk.Lowest));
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
        // Silme ayrı bir işlemdir ve yazmadan önce gelir; yalnızca en eski yedek silinir.
        var steps = sim.Rows.Where(r => r.Step is Simulation.RoomStep or "Yedekle").ToList();
        Assert.Equal(new[] { Simulation.RoomStep, "Yedekle" }, steps.Select(r => r.Step));
        Assert.StartsWith($"Muhasebe · {DateTime.Now.AddDays(-4):dd.MM.yyyy}", steps[0].What);
        Assert.Contains("hedefe yazılırken yer yetmiyor", steps[0].Detail);
        Assert.Equal((free + 50_000, free + 50_000 - 100_000), (steps[0].FreeAfter, steps[1].FreeAfter));
        Assert.Equal(4, Files(s.Cloud1).Count);
    }

    [Fact]
    public async Task Tells_whether_deleting_the_oldest_would_make_it_fit()
    {
        using var s = new Sandbox();
        var job = Folders(s);
        (job.KeepDays, job.OnePerDay, job.ItemsOff) = (0, false, new() { "Arsiv", "_KokDosyalar" });
        Db.Save(job);
        foreach (var days in new[] { 3, 2, 1 }) foreach (var item in new[] { "Muhasebe", "Stok" }) Old(job, s.Cloud1, item, days, 50_000);
        Func<string, (string, long)?> Free(long free) => p => p.StartsWith(s.Cloud1, StringComparison.OrdinalIgnoreCase) ? ("E:\\", free) : ("D:\\", 100 * Gb);

        // Bir öğeye yer var, ikincisi sığmaz. Seçenek kapalıyken hiçbir yedek silinmez, açılırsa ne olacağı yazılır.
        var sim = await Simulation.RunAsync(job, DateTime.Now, default, measure: Free(60_000));
        Assert.Equal("error", sim.Level);
        Assert.EndsWith("seçeneği açılırsa sığar.", sim.Verdict);
        Assert.DoesNotContain(sim.Rows, r => r.Step == Simulation.RoomStep);
        Assert.Contains("eski yedek silinir", Assert.Single(sim.Rows, r => r.Step == "Öneri").Detail);

        job.DeleteOldestWhenFull = true;
        sim = await Simulation.RunAsync(job, DateTime.Now, default, measure: Free(60_000));
        Assert.NotEqual("error", sim.Level);
        Assert.DoesNotContain(sim.Rows, r => r.Step == "Öneri");
        // İlk öğe yazılana dek onun son yedeği korunur; yenisi yazılınca bir önceki de yer açmak için silinebilir.
        var steps = sim.Rows.Where(r => r.Step is Simulation.RoomStep or "Yedekle").Select(r => r.What).ToList();
        var written = steps.IndexOf("Muhasebe");
        var last = $"{DateTime.Now.AddDays(-1):dd.MM.yyyy}";
        Assert.DoesNotContain(steps.Take(written), x => x.Contains(last));
        Assert.Contains(steps.Skip(written), x => x.StartsWith("Muhasebe · " + last, StringComparison.Ordinal));
        Assert.DoesNotContain(steps, x => x.StartsWith("Stok · " + last, StringComparison.Ordinal));
        Assert.Equal(6, Files(s.Cloud1).Count);

        // Eski yedeklerin hepsi silinse de yetmiyorsa bu da söylenir.
        job.DeleteOldestWhenFull = false;
        Db.Exec("UPDATE backup_files SET size=$s", ("$s", 10 * Gb));
        sim = await Simulation.RunAsync(job, DateTime.Now, default, measure: Free(60_000));
        Assert.StartsWith("Yine sığmaz", Assert.Single(sim.Rows, r => r.Step == "Öneri").Detail);
        Assert.DoesNotContain("açılırsa", sim.Verdict);
    }

    [Fact]
    public void Occupied_space_and_daily_growth_come_from_the_kept_backups()
    {
        using var s = new Sandbox();
        var job = new Job { Name = "Gece", Mode = "database", DbServer = "SUNUCU1", Formats = new() { "7z" }, Targets = { "gdrive" } };
        Db.Save(job);
        var mb = 1 << 20;
        void Add(string target, string path, long size) => Db.RecordBackup(target, "Backup360/Gece", path, job.Id, job.Name, size, "a");
        foreach (var target in new[] { "gdrive", "nas" })
        {
            Add(target, "2026-12-27/ERP_FULL_20261227-010000.7z", 1000L * mb);
            Add(target, "2026-12-28/ERP_FULL_20261228-010000.7z", 1015L * mb);
            Add(target, "2026-12-30/ERP_FULL_20261230-010000.7z", 1060L * mb);
            Add(target, "2026-12-30/Stok_FULL_20261230-010000.7z", 10L * mb);
        }
        var usage = BackupUsage.Read(job);   // iki hedefteki kopyalar iki kez sayılmaz
        Assert.Equal((3, 3075L * mb, 20L * mb), (usage["ERP"].Count, usage["ERP"].Total, usage["ERP"].PerDay));
        Assert.Null(usage["Stok"].PerDay);   // tek yedekten büyüme çıkmaz
        var (start, end) = (new DateTime(2026, 12, 30, 0, 59, 50), new DateTime(2026, 12, 30, 2, 0, 0));
        Assert.Equal("1 GB · toplam 3 GB · günde +20 MB", UI.JobDetailWindow.SpaceText("ERP", 0, usage, start, end));
        Assert.Equal("10 MB · toplam 10 MB", UI.JobDetailWindow.SpaceText("Stok", 0, usage, start, end));
        Assert.Equal("1 GB · toplam 3 GB · günde +20 MB", UI.JobDetailWindow.SpaceText(RunSteps.General, 1070L * mb, usage, start, end));
        Assert.Equal("toplam 3 GB · günde +20 MB", UI.JobDetailWindow.SpaceText("ERP", 0, usage, start.AddDays(-5), end.AddDays(-5)));   // yedeği silinmiş eski çalışma
        Assert.Equal("", UI.JobDetailWindow.SpaceText("Yok", 0, usage, start, end));
        Assert.Equal(("büyüme yok", "günde −5 MB", ""), (BackupUsage.Growth(1000), BackupUsage.Growth(-5L * mb), BackupUsage.Growth(null)));

        job.DbType = "log";   // log yedeğinin boyutu büyüme sayılmaz
        Assert.Null(BackupUsage.Of(job, new[] { ("2026-12-27/ERP_LOG_20261227-010000.7z", 5L), ("2026-12-30/ERP_LOG_20261230-010000.7z", 9L) })["ERP"].PerDay);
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
