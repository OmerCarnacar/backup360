using Backup360.Core;
using Xunit;

namespace Backup360.Tests;

/// <summary>Çalışma sırasında kaynak ölçümü (CPU, GPU, bellek, disk) ve disk alanı denetimi.</summary>
public class ResourceAndDiskTests
{
    private static ResourceSample S(int second, double cpu, double gpu = 10, double memory = 40) =>
        new(new DateTime(2026, 12, 8, 9, 0, 0).AddSeconds(second * 5), cpu, cpu / 2, gpu, memory, 12.5);

    [Fact]
    public void Excess_needs_three_samples_in_a_row_and_summary_reports_average_and_peak()
    {
        var samples = new[] { S(0, 50), S(1, 95), S(2, 97), S(3, 50), S(4, 92), S(5, 93), S(6, 99), S(7, 60, gpu: -1) };
        var episode = Assert.Single(ResourceMonitor.Episodes(samples));   // 2 ölçümlük sıçrama sayılmaz
        Assert.Equal(("CPU", 99d), (episode.Resource, episode.Peak));
        Assert.Equal(samples[4].At, episode.Start);

        Assert.Empty(ResourceMonitor.Hot(samples));
        Assert.Equal(new[] { "CPU" }, ResourceMonitor.Hot(samples[..7]));
        Assert.Equal(new[] { "CPU", "GPU" }, ResourceMonitor.Hot(new[] { S(0, 91, 95), S(1, 92, 96), S(2, 93, 97) }));

        var summary = ResourceMonitor.Summary(samples);
        Assert.StartsWith("Kaynak kullanımı: CPU ort. %80, en çok %99", summary);
        Assert.Contains("GPU ort. %10, en çok %10", summary);   // bilinmeyen (-1) GPU ölçümü ortalamaya girmez
        Assert.Matches(@"disk ort\. 12[.,]5 MB/sn", summary);
    }

    [Fact]
    public async Task Monitor_measures_real_cpu_memory_and_own_share()
    {
        var seen = new List<ResourceSample>();
        using (var m = new ResourceMonitor(s => { lock (seen) seen.Add(s); }))
        {
            var until = DateTime.Now.AddSeconds(11);
            // Biraz iş yapalım ki Backup360'ın payı sıfırdan büyük olsun.
            await Task.Run(() => { var x = 0d; while (DateTime.Now < until) x += Math.Sqrt(x + 1); return x; });
            Assert.True(m.Samples.Count >= 2, $"{m.Samples.Count} ölçüm");
        }
        lock (seen)
        {
            Assert.All(seen, s => Assert.InRange(s.Cpu, 0, 100));
            Assert.All(seen, s => Assert.InRange(s.Memory, 1, 100));
            Assert.All(seen, s => Assert.InRange(s.Gpu, -1, 100));
            Assert.Contains(seen, s => s.Own > 0);
        }
    }

    [Fact]
    public async Task Run_log_records_usage_summary_and_samples_file()
    {
        using var s = new Sandbox();
        long runId;
        var lines = new List<string>();
        using (var log = new RunLog("Deneme", l => { lock (lines) lines.Add(l); }, "job", 99, "Deneme"))
        {
            runId = Db.StartRun("job", 99, "Deneme");
            log.AttachRun(runId);
            await Task.Delay(TimeSpan.FromSeconds(6));
        }
        lock (lines) Assert.Contains(lines, l => l.Contains("Kaynak kullanımı: CPU ort."));
        Assert.NotEmpty(ResourceMonitor.Load(runId));
        Assert.Contains("Kaynak kullanımı", File.ReadAllText(RunLog.RunFile(runId)));
    }

    [Fact]
    public void Disk_check_warns_once_by_email_worthy_issue_and_closes_when_space_is_freed()
    {
        using var s = new Sandbox();
        var target = Directory.CreateDirectory(Path.Combine(s.Root, "yerel")).FullName;
        var job = new Job { Name = "Muhasebe", Mode = "archive", Sources = new() { s.Tree("M") }, Formats = new() { "7z" }, Targets = new() { target } };
        Db.Save(job);
        var id = Db.StartRun("job", job.Id, job.Name);
        Db.FinishRun(id, "success", "", 3L << 30);   // son yedek 3 GB: 6 GB gerekir
        Assert.Equal(6L << 30, DiskSpace.Need(job));

        long free = 2L << 30;
        (string, long, long)? Fake(string path) => path.StartsWith(target, StringComparison.OrdinalIgnoreCase) ? ("Y:\\", free, 500L << 30) : ("Z:\\", 400L << 30, 500L << 30);

        var (all, raised) = DiskSpace.Raise(Db.Jobs(), Fake);
        var issue = Assert.Single(raised);
        Assert.Equal(("Y:\\", Problems.Error), (issue.Root, issue.Level));
        Assert.Contains("yer yetersiz", issue.Message);
        Assert.Contains("Muhasebe: yerel hedef", issue.Message);
        Assert.Single(all);

        Assert.Empty(DiskSpace.Raise(Db.Jobs(), Fake).New);   // aynı sorun için e-posta bir kez gider

        free = 20L << 30;   // yer açıldı ama disk %4 boş: dolmak üzere uyarısı
        var warn = Assert.Single(DiskSpace.Raise(Db.Jobs(), Fake).New);
        Assert.Equal(Problems.Warning, warn.Level);
        Assert.Single(Problems.List(0, true), p => p.Kind == DiskSpace.Kind);

        free = 200L << 30;
        Assert.Empty(DiskSpace.Raise(Db.Jobs(), Fake).All);
        Assert.DoesNotContain(Problems.List(0, true), p => p.Kind == DiskSpace.Kind);
    }

    [Fact]
    public async Task Disk_issue_is_emailed()
    {
        using var s = new Sandbox();
        using var smtp = new ServiceTests.FakeSmtp();
        Notifier.Save(new SmtpSettings { Enabled = true, Host = "127.0.0.1", Port = smtp.Port, Security = "none", From = "yedek@ornek.com", To = "bt@ornek.com" });
        var issue = new DiskIssue("E:\\", "Muhasebe: yerel hedef", 1L << 30, 500L << 30, 6L << 30, Problems.Error, "E:\\ diskinde yer yetersiz: boş 1,0 GB.");
        var lines = new List<string>();
        await Notifier.ReportDiskAsync(issue, lines.Add);
        Assert.Contains("E-posta bildirimi gönderildi.", lines);
        lock (smtp.Lines) Assert.Contains(smtp.Lines, l => l.Contains("DİSK ALANI YETERSİZ") || l.Contains("=?utf-8?", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Disk_measure_reads_real_free_space()
    {
        var m = DiskSpace.Measure(Path.Combine(Path.GetTempPath(), "olmayan-klasor", "alt"));
        Assert.NotNull(m);
        Assert.True(m.Value.Free > 0 && m.Value.Total >= m.Value.Free);
        // Erişilemeyen ağ paylaşımı: yerel diskin boş alanı onun yerine raporlanmamalı.
        Assert.Null(DiskSpace.Measure(@"\\olmayan-sunucu-b360\paylasim\Yedekler"));
    }
}

public class DiskForecastTests
{
    [Fact]
    public void Target_disk_forecast_uses_daily_average_and_free_space()
    {
        using var s = new Sandbox();
        var job = new Job { Name = "Tahmin", Mode = "archive", Sources = new() { s.Tree("K") }, Formats = new() { "zip" }, Targets = new() { "gdrive" } };
        Db.Save(job);
        (string Root, long Free, long Total)? Disk(string path) => ("Y:/", 300L << 30, 2000L << 30);

        // Geçmiş yokken yalnızca boş alan yazılır.
        var empty = Assert.Single(DiskSpace.Forecast(job, Disk));
        Assert.Null(empty.DaysLeft);
        Assert.Equal("Y:/ hedef diski: 300,0 GB boş (toplam 2000,0 GB).", DiskSpace.Describe(empty));

        // Aynı gün iki çalışma toplanır: 100 GB/gün → 300 GB boş alan 3 günde dolar.
        Db.FinishRun(Db.StartRun("job", job.Id, job.Name), "success", "", 60L << 30);
        Db.FinishRun(Db.StartRun("job", job.Id, job.Name), "failed", "", 40L << 30);
        var f = Assert.Single(DiskSpace.Forecast(job, Disk));
        Assert.Equal(100L << 30, f.DailyBytes);
        Assert.Equal(3, f.DaysLeft!.Value, 3);
        Assert.Contains("günde yaklaşık 100,0 GB yazılıyor · saklama kuralına rağmen yaklaşık 3 gün sonra dolar. Dolmaması için", DiskSpace.Describe(f));

        // Boş alan bir günlük yedeğe yetmiyorsa açıkça söylenir.
        var tight = Assert.Single(DiskSpace.Forecast(job, _ => ("Y:/", 40L << 30, 2000L << 30)));
        Assert.Contains("bir sonraki yedeğe yer yetmiyor.", DiskSpace.Describe(tight));

        // Bulut hedefinde tahmin yoktur.
        job.Targets = new() { "olmayan-bulut" };
        Assert.Empty(DiskSpace.Forecast(job, Disk));
    }

    [Fact]
    public void Forecast_counts_backups_the_retention_rule_deletes()
    {
        var today = new DateTime(2026, 12, 16);   // Çarşamba
        const long gb = 1L << 30;
        DiskStream Daily(int keepDays, int keep = 0, int stored = 0) => new("Gece", 80 * gb, _ => true, keepDays, keep,
            Enumerable.Range(0, stored).Select(i => (today.AddDays(i - stored + 1), 80 * gb)).ToList());

        // 4 gün saklanır ve 4 yedek duruyor: her gün bir yedek yazılır, bir yedek silinir; en dolu an +1 yedektir.
        Assert.Equal((null, 220 * gb), DiskOutlook.Simulate(new[] { Daily(4, stored: 4) }, 300 * gb, today));
        // Henüz 2 yedek var: 4'e çıkar, yazarken 5.
        Assert.Equal((null, 60 * gb), DiskOutlook.Simulate(new[] { Daily(4, stored: 2) }, 300 * gb, today));
        Assert.Equal((null, 60 * gb), DiskOutlook.Simulate(new[] { Daily(0, 4, 2) }, 300 * gb, today));   // sayıyla saklama aynı sonuç
        // Kural yetmiyor ve kural yok: dolar.
        Assert.Equal(3, DiskOutlook.Simulate(new[] { Daily(10, stored: 2) }, 300 * gb, today).FullAfter);
        Assert.Equal(3, DiskOutlook.Simulate(new[] { Daily(0) }, 300 * gb, today).FullAfter);
        // Haftalık iş yalnızca gününde yazar: ilk Pazar 4 gün sonra; en yeni yedek süresi geçse de silinmez.
        var weekly = new DiskStream("Haftalık", 200 * gb, d => d == DayOfWeek.Sunday, 3, 0, Array.Empty<(DateTime, long)>());
        Assert.Equal((null, 100 * gb), DiskOutlook.Simulate(new[] { weekly }, 500 * gb, today));
        // Aynı diske yazan iki iş birlikte sayılır.
        Assert.NotNull(DiskOutlook.Simulate(new[] { weekly, Daily(4) }, 500 * gb, today).FullAfter);

        // Uçtan uca: yedek kayıtları ve saklama kuralı işten okunur.
        using var s = new Sandbox();
        var job = new Job { Name = "Gece", Mode = "archive", Sources = new() { s.Tree("K") }, Formats = new() { "zip" }, Targets = new() { "gdrive" }, Keep = 0, KeepDays = 4, Schedule = new Schedule { Type = "daily", Time = "01:00" } };
        Db.Save(job);
        Db.FinishRun(Db.StartRun("job", job.Id, job.Name), "success", "", 80 * gb);
        Db.RecordBackup("gdrive", "Backup360", "Gece_20261216-010000.zip", job.Id, job.Name, 80 * gb, "x");
        (string, long, long)? Disk(string path, long free) => path.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase) && !path.StartsWith(s.Root, StringComparison.OrdinalIgnoreCase) ? ("C:/", 900 * gb, 1000 * gb) : ("Y:/", free, 1000 * gb);
        var ok = Assert.Single(DiskSpace.Forecast(job, p => Disk(p, 450 * gb)));
        Assert.Null(ok.DaysLeft);
        Assert.Contains("eski yedekler silindiği için dolmaz; en dolu anda yaklaşık 130,0 GB boş kalır.", DiskSpace.Describe(ok));
        Assert.Empty(DiskSpace.Check(Db.Jobs(), p => Disk(p, 450 * gb)));
        // 250 GB: 4. gün süresi dolan yedek yenisi yazılırken birkaç dakika erken silinir, sığar; dolacak denmez.
        // Önceden "3 gün sonra dolar" deniyordu.
        Assert.Null(Assert.Single(DiskSpace.Forecast(job, p => Disk(p, 250 * gb))).DaysLeft);
        // Gerçekten sığmıyorsa sığan en uzun süre önerilir ve önceden uyarılır.
        var bad = Assert.Single(DiskSpace.Forecast(job, p => Disk(p, 230 * gb)));
        Assert.Equal((2.0, 3), (bad.DaysLeft!.Value, bad.MaxKeepDays!.Value));
        var issue = Assert.Single(DiskSpace.Check(Db.Jobs(), p => Disk(p, 230 * gb)));
        Assert.Equal(Problems.Warning, issue.Level);
        Assert.Contains("yaklaşık 2 gün sonra dolar. Dolmaması için bu işte en çok 3 günlük yedek saklayın.", issue.Message);
        // Log işinin ilk çalışması birikmiş logu taşır; günlük ortalamaya katılmaz (48 × 1 GB), ama diskteki yeri sayılır.
        var logJob = new Job { Name = "Gece Log", Mode = "database", DbType = "log", Targets = new() { "gdrive" }, Keep = 0, KeepDays = 7, Schedule = new Schedule { Type = "minutes", Interval = 30 } };
        Db.Save(logJob);
        Db.FinishRun(Db.StartRun("job", logJob.Id, logJob.Name), "success", "", 90 * gb);
        Db.FinishRun(Db.StartRun("job", logJob.Id, logJob.Name), "success", "", gb);
        Db.FinishRun(Db.StartRun("job", logJob.Id, logJob.Name), "success", "", gb);
        var logs = DiskOutlook.StreamOf(logJob, "gdrive", 500 * gb)!;
        Assert.Equal((48 * gb, 7, 92 * gb), (logs.PerDay, logs.KeepDays, logs.Stored.Sum(x => x.Bytes)));
        Assert.Equal((80 + 48) * gb, Assert.Single(DiskSpace.Forecast(job, p => Disk(p, 900 * gb))).DailyBytes);
        Db.Exec("DELETE FROM jobs WHERE id=$i", ("$i", logJob.Id));
        // Saklama kuralı olmayan iş adıyla söylenir.
        job.KeepDays = 0;
        Assert.Contains("eski yedekler silinmediği için (Gece) yaklaşık 3 gün sonra dolar.", DiskSpace.Describe(Assert.Single(DiskSpace.Forecast(job, p => Disk(p, 250 * gb)))));
    }
}

public class JobBoardTests
{
    [Fact]
    public void Job_board_summarizes_recent_runs()
    {
        RunRecord Run(long id, string status, string start, string? end, long bytes) => new(id, "job", 1, "Gece", start, end, status, "", bytes);
        var runs = new List<RunRecord>
        {
            Run(5, "running", "2026-03-05 02:00:00", null, 0),
            Run(4, "failed", "2026-03-04 02:00:00", "2026-03-04 02:10:00", 0),
            Run(3, "skipped", "2026-03-03 12:00:00", "2026-03-03 12:00:01", 0),
            Run(2, "success", "2026-03-03 02:00:00", "2026-03-03 03:00:00", 3600L * 1000),
            Run(1, "success", "2026-03-02 02:00:00", "2026-03-02 02:30:00", 1800L * 3000),
        };
        var board = Backup360.UI.JobBoard.From(runs);
        Assert.Equal((5L, 2L), (board.Last!.Id, board.LastGood!.Id));
        Assert.Equal((3, 2), (board.Finished, board.Good));   // süren ve atlanan sayılmaz
        Assert.Equal(2700, board.AverageSeconds);
        Assert.Equal((3600L * 1000 + 1800L * 3000) / 2.0, board.AverageBytes);
        Assert.Equal((3600L * 1000 + 1800L * 3000) / 5400.0, board.BytesPerSecond);

        var empty = Backup360.UI.JobBoard.From(new List<RunRecord>());
        Assert.Null(empty.Last);
        Assert.Equal((0, 0d), (empty.Finished, empty.AverageSeconds));
        Assert.Equal("3 saat önce", Backup360.UI.JobBoardView.Ago(TimeSpan.FromHours(3.5)));
    }
}
