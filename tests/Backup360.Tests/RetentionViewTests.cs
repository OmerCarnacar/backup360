using System.Globalization;
using Backup360.Core;
using Xunit;

namespace Backup360.Tests;

public class RetentionViewTests
{
    private static Job SqlJob(string name, string type) => new()
    {
        Name = name, Mode = "database", DbEngine = "mssql", DbType = type, KeepDays = 4,
        Formats = new() { "7z" }, Targets = new() { "gdrive" },
    };

    private static void Put(string dir, string name, int mb, DateTime? written = null)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        using (var f = File.Create(path)) f.SetLength(mb << 20);
        if (written != null) File.SetLastWriteTime(path, written.Value);
    }

    private static string Stamp(DateTime t) => t.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);

    [Fact]
    public async Task Job_window_shows_what_is_kept_what_is_overdue_and_what_else_fills_the_disk()
    {
        using var s = new Sandbox();
        var now = new DateTime(2026, 12, 21, 7, 0, 0);
        var full = SqlJob("Gece", "full");
        var log = SqlJob("GeceLog", "log");
        Db.Save(full);
        Db.Save(log);
        var fullDir = Path.Combine(s.Cloud1, Cloud.JobFolder(full).Replace('/', Path.DirectorySeparatorChar));
        var logDir = Path.Combine(s.Cloud1, Cloud.JobFolder(log).Replace('/', Path.DirectorySeparatorChar));
        foreach (var db in new[] { "Muhasebe", "Satis" })
            for (var d = 0; d < 4; d++)
                Put(fullDir, $"{db}_FULL_{Stamp(now.Date.AddDays(-d).AddHours(1))}.7z", 2);
        // Saklama süresi (4 gün) geçmiş, silinmemiş bir yedek; elle konmuş bir dosya; log işinin yedekleri.
        Put(fullDir, $"Muhasebe_FULL_{Stamp(now.Date.AddDays(-6).AddHours(1))}.7z", 3);
        Put(fullDir, "elle_kopya.bak", 5);
        for (var i = 0; i < 4; i++) Put(logDir, $"Muhasebe_LOG_{Stamp(now.AddMinutes(-15 * i))}.7z", 1);

        (string, long, long)? Disk(string _) => ("T:\\", 100L << 30, (100L << 30) + (28L << 20) + (2L << 30));
        var report = Assert.Single(RetentionView.Read(full, Db.Jobs(), now, p => Disk(p)));
        Assert.Equal(9, report.Files);
        Assert.Equal(5, report.Days);
        Assert.Equal(19L << 20, report.Bytes);
        Assert.Equal(1, report.Overdue);
        Assert.Equal(3L << 20, report.OverdueBytes);
        Assert.Equal(1, report.Foreign);
        Assert.Equal(5L << 20, report.ForeignBytes);
        var other = Assert.Single(report.Others);
        Assert.Equal(("GeceLog", 4L << 20), other);
        Assert.Null(report.LastDeleted);

        var lines = RetentionView.Describe(full, report);
        Assert.Contains("5 günlük yedeği duruyor (15.12–21.12 · 9 dosya", lines[0].Text);
        Assert.Contains("4 günden eskiler silinir", lines[0].Text);
        Assert.Contains(lines, l => l.Danger && l.Text.Contains("silinmemiş 1 yedek", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Text.Contains("dokunmadığı 1 dosya", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Text.Contains("GeceLog 4 MB · başka dosyalar 2,0 GB", StringComparison.Ordinal));
        Assert.Equal(2L << 30, report.Rest);

        // Ekrandaki karar silmeyle aynıdır: silinen tam olarak "silinmemiş" görünen yedektir. Log işinin
        // yedeklerine ve elle konmuş dosyaya dokunulmaz.
        var deleted = new List<string>();
        Assert.Equal(1, await Cloud.ApplyRetentionAsync("gdrive", Cloud.JobFolder(full), "7z", 0, 4, deleted.Add, default, false, BackupRunner.RetentionSuffix(full)));
        Assert.Contains("(0 GB)", Assert.Single(deleted));
        Assert.True(File.Exists(Path.Combine(fullDir, "elle_kopya.bak")));
        Assert.Equal(4, Directory.GetFiles(logDir).Length);

        // Son çalışmanın günlüğündeki silmeler pencerede görünür.
        var run = Db.StartRun("job", full.Id, full.Name);
        File.WriteAllText(RunLog.RunFile(run), string.Join("\n",
            "2026-12-21 01:00:05    eski yedek silindi: Y:/Gece/Muhasebe_FULL_20261216-010000.7z (45,5 GB)",
            "2026-12-21 01:00:06    eski yedek silindi: Y:/Gece/Satis_FULL_20261216-010000.7z (1,25 GB)", "") );
        Db.FinishRun(run, "success", "", 1);
        var after = Assert.Single(RetentionView.Read(full, Db.Jobs(), now, p => Disk(p)));
        Assert.Equal(0, after.Overdue);
        Assert.Equal(2, after.LastDeleted);
        Assert.Equal((long)(46.75 * (1L << 30)), after.LastDeletedBytes);
        Assert.Contains("Son çalışmada 2 eski yedek silindi (46,8 GB)", RetentionView.Describe(full, after)[0].Text);
    }

    [Fact]
    public void Expired_keeps_newest_copy_and_matches_only_the_jobs_own_type()
    {
        var now = new DateTime(2026, 12, 21, 7, 0, 0);
        var paths = new[] { "A_FULL_20261210-010000.7z", "A_FULL_20261220-010000.7z", "B_FULL_20261201-010000.7z", "A_LOG_20261201-010000.7z", "rastgele.7z" };
        Assert.Equal(new[] { "A_FULL_20261210-010000.7z" }, Cloud.Expired(paths, "7z", 0, 4, now, false, "_FULL"));
        Assert.Empty(Cloud.Expired(paths, "7z", 0, 0, now, false, "_FULL"));
    }
}
