using Backup360.Core;
using Xunit;

namespace Backup360.Tests;

/// <summary>Zamanlama saatinde zaten sürmekte olan çalışma o saatin yedeği sayılır; iş ikinci kez başlatılmaz.</summary>
public class RunningAtDueTests
{
    [Theory]
    [InlineData("15:52:55", "16:23:16", "success", false)]   // elle başlatıldı, 16:00'da sürüyordu
    [InlineData("15:52:55", "16:23:16", "warning", false)]
    [InlineData("15:52:55", null, "running", false)]          // hâlâ sürüyor
    [InlineData("15:52:55", "16:23:16", "failed", true)]      // yedek alınamadı: yeniden denenir
    [InlineData("15:31:02", "15:34:13", "success", true)]     // saatten önce bitti: 16:00 yedeği ayrıca alınır
    [InlineData("16:00:03", "16:23:16", "success", false)]    // olağan çalışma
    public void Run_in_progress_at_the_scheduled_time_counts(string started, string? ended, string status, bool missed)
    {
        using var s = new Sandbox();
        var job = new Job { Name = "Projeler", Schedule = new Schedule { Type = "daily", Time = "16:00" } };
        Db.Save(job);
        Db.SetSetting(TaskPlanner.SinceKey(TaskPlanner.JobTask(job.Id)), new DateTime(2026, 12, 20).ToString("o"));
        Db.Exec("INSERT INTO runs(kind,ref_id,name,started,ended,status,bytes) VALUES('job',$i,'Projeler',$s,$e,$t,5)",
            ("$i", job.Id), ("$s", "2026-12-23 " + started), ("$e", ended == null ? null : "2026-12-23 " + ended), ("$t", status));
        Assert.Equal(missed, TaskPlanner.Overdue(new DateTime(2026, 12, 23, 16, 27, 56)).Count == 1);
    }
}
