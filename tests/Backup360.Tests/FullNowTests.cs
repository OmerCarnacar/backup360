using Backup360.Core;
using Xunit;

namespace Backup360.Tests;

/// <summary>"Tam yedek al" ve aynı gün ikinci çalıştırmada bugünkü eski yedekleri silme.</summary>
public class FullNowTests
{
    private static (Job Job, string Local, string Root) Setup(Sandbox s)
    {
        var (local, root) = (Path.Combine(s.Root, "Yerel"), Path.Combine(s.Root, "Projeler"));
        foreach (var p in new[] { "P1", "P2" })
        {
            Directory.CreateDirectory(Path.Combine(root, p));
            File.WriteAllText(Path.Combine(root, p, "a.txt"), p);
        }
        var job = new Job
        {
            Name = "Gunluk", Mode = "dated", UseDateFolder = false, DatedOutput = "archive", OnlyChanged = true, Sources = { root },
            Formats = new() { "zip" }, Targets = { local }, RemoteFolder = "Yedek", Keep = 0, Differential = true, FullEveryDays = 7,
        };
        Db.Save(job);
        return (job, local, root);
    }

    private static List<string> Files(string dir) => Directory.EnumerateFiles(dir, "*.zip", SearchOption.AllDirectories).Select(f => Path.GetFileName(f)!).Order().ToList();

    private static async Task Run(Job job, bool full = false, bool replace = false)
    {
        await Task.Delay(1100);   // ad damgası saniyeliktir
        Assert.Equal("success", (await BackupRunner.RunAsync(job.Id, null, default, full, replace)).Status);
    }

    [Fact]
    public async Task Full_backup_on_request_takes_every_item_and_becomes_the_new_base()
    {
        using var s = new Sandbox();
        var (job, local, root) = Setup(s);
        await Run(job);
        await Run(job);
        Assert.Equal(2, Files(local).Count);   // değişmeyen atlanır: önceki davranış

        File.WriteAllText(Path.Combine(root, "P1", "b.txt"), "yeni");
        await Run(job, full: true);
        var files = Files(local);
        Assert.Equal(4, files.Count);   // değişmeyen P2 de alındı
        Assert.DoesNotContain(files, f => f.Contains(Differential.Mark));
        Assert.True(Db.GetJob(job.Id) is { OnlyChanged: true, Differential: true, FullNow: false });   // işin ayarı değişmez

        // Sonraki olağan çalışma: P2 atlanır, P1 yeni tam yedeğe göre fark alır.
        File.WriteAllText(Path.Combine(root, "P1", "c.txt"), "yeni");
        await Run(job);
        var diff = Assert.Single(Files(local).Except(files));
        var newest = files.Where(f => f.StartsWith("P1_")).Max()!;
        Assert.StartsWith("P1" + Differential.Mark + newest[3..18], diff);
    }

    [Fact]
    public async Task Older_backups_of_today_are_deleted_only_when_asked()
    {
        using var s = new Sandbox();
        var (job, local, root) = Setup(s);
        Assert.Null(BackupRunner.TodaysBackup(job, DateTime.Now));
        await Run(job);
        Assert.NotNull(BackupRunner.TodaysBackup(job, DateTime.Now));
        Assert.Null(BackupRunner.TodaysBackup(job, DateTime.Now.AddDays(1)));

        // Önceki günün iki yedeği: bugün sorulan soru onları ilgilendirmez.
        var folder = Path.GetDirectoryName(Directory.EnumerateFiles(local, "*.zip", SearchOption.AllDirectories).First())!;
        var day = DateTime.Today.AddDays(-1).ToString("yyyyMMdd");
        foreach (var time in new[] { "100000", "110000" }) File.WriteAllText(Path.Combine(folder, $"P1_{day}-{time}.zip"), "x");

        await Run(job, full: true);
        Assert.Equal(6, Files(local).Count);
        await Run(job, full: true, replace: true);
        var left = Files(local);
        Assert.Equal(2, left.Count(f => f.Contains(day)));
        Assert.Equal(new[] { "P1", "P2" }, left.Where(f => !f.Contains(day)).Select(f => f[..2]));

        // Fark yedeği alınırken bugünkü eski fark silinir, dayandığı tam yedek kalır.
        File.WriteAllText(Path.Combine(root, "P1", "b.txt"), "1");
        await Run(job, replace: true);
        File.WriteAllText(Path.Combine(root, "P1", "c.txt"), "2");
        await Run(job, replace: true);
        var today = Files(local).Where(f => !f.Contains(day) && f.StartsWith("P1")).ToList();
        Assert.Equal(2, today.Count);
        Assert.Single(today, f => f.Contains(Differential.Mark));
        Assert.Equal(new[] { "b.txt", "c.txt" }, Names(Directory.EnumerateFiles(local, today.Single(f => f.Contains(Differential.Mark)), SearchOption.AllDirectories).Single()));
    }

    private static IEnumerable<string> Names(string zip)
    {
        using var z = System.IO.Compression.ZipFile.OpenRead(zip);
        return z.Entries.Where(e => e.Name.EndsWith(".txt") && e.Name != Differential.MarkerFile).Select(e => e.Name).Order().ToList();
    }

    [Fact]
    public async Task Failed_run_deletes_nothing()
    {
        using var s = new Sandbox();
        var (job, local, root) = Setup(s);
        await Run(job);
        await Run(job, full: true);
        var before = Files(local);
        Directory.Move(root, root + "-yok");
        var status = "failed";
        try { status = (await BackupRunner.RunAsync(job.Id, null, default, true, true)).Status; } catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException) { }
        Assert.Equal("failed", status);
        Assert.Equal(before, Files(local));
    }

    [Fact]
    public void Question_is_not_asked_where_older_backups_are_needed_or_already_removed()
    {
        using var s = new Sandbox();
        foreach (var (job, asked) in new[]
        {
            (new Job { Name = "a" }, true), (new Job { Name = "b", OnePerDay = true }, false), (new Job { Name = "c", Mode = "sync" }, false), (new Job { Name = "d", Mode = "mirror" }, false),
            (new Job { Name = "e", Mode = "database" }, true), (new Job { Name = "f", Mode = "database", DbType = "log" }, false), (new Job { Name = "g", Mode = "database", DbType = "diff" }, false),
        })
        {
            Db.Save(job);
            Db.FinishRun(Db.StartRun("job", job.Id, job.Name), "success", "", 5);
            Assert.Equal(asked, BackupRunner.TodaysBackup(job, DateTime.Now) != null);
        }
    }
}
