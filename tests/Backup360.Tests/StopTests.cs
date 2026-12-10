using System.Diagnostics;
using System.Security.Cryptography;
using Backup360.Core;
using Xunit;

namespace Backup360.Tests;

public class StopTests
{
    /// <summary>
    /// Oturum kapalıyken çalışan görev başka Windows oturumundadır; olay nesnesi oraya ulaşmaz. Durdurma isteği
    /// dosyayla da iletilir: gerçek süreç yalnızca dosyayı görerek durmalı.
    /// </summary>
    [Fact]
    public void Running_job_stops_from_the_stop_file_alone()
    {
        using var s = new Sandbox();
        var source = Directory.CreateDirectory(Path.Combine(s.Root, "Buyuk")).FullName;
        for (var i = 0; i < 6; i++) File.WriteAllBytes(Path.Combine(source, $"veri{i}.bin"), RandomNumberGenerator.GetBytes(64 * 1024 * 1024));
        var job = new Job { Name = "Durdur", Mode = "archive", Sources = new() { source }, Formats = new() { "7z" }, Targets = new() { "gdrive" } };
        Db.Save(job);

        var exe = Path.Combine(AppContext.BaseDirectory, "Backup360.exe");
        var psi = new ProcessStartInfo(exe, $"--run-job {job.Id}") { UseShellExecute = false, CreateNoWindow = true };
        psi.Environment["BACKUP360_DATA"] = Path.Combine(s.Root, "data");
        using var p = Process.Start(psi)!;
        try
        {
            var until = DateTime.UtcNow.AddSeconds(60);
            while (DateTime.UtcNow < until && Db.LastRun("job", job.Id)?.Status != "running") Thread.Sleep(200);
            Assert.Equal("running", Db.LastRun("job", job.Id)?.Status);
            Thread.Sleep(1500);

            File.WriteAllText(Launcher.StopFile("job", job.Id), "dur");   // olay nesnesi kullanılmadan
            var watch = Stopwatch.StartNew();
            Assert.True(p.WaitForExit(30_000), "iş durdurma dosyasına rağmen sürüyor");
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30));
            Assert.Equal("canceled", Db.LastRun("job", job.Id)!.Status);
            Assert.False(File.Exists(Launcher.StopFile("job", job.Id)));   // sonraki çalışmayı durdurmasın
            Assert.Empty(Directory.GetFiles(s.Cloud1, "*.7z", SearchOption.AllDirectories));
        }
        finally
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public void Forced_stop_closes_the_run_as_canceled_and_notes_why()
    {
        using var s = new Sandbox();
        var run = Db.StartRun("job", 7, "Takili");
        Db.ForceCancelRuns("job", 7, "zorla sonlandırıldı");
        var last = Db.LastRun("job", 7)!;
        Assert.Equal(("canceled", "zorla sonlandırıldı"), (last.Status, last.Detail));
        Assert.NotNull(last.Ended);
        Assert.Contains("zorla sonlandırıldı", File.ReadAllText(RunLog.RunFile(run)));
        // Not, günlüğün satır biçiminde yazılır; adım adım görünümde kendi adımı olarak çıkar.
        Assert.Contains(RunSteps.ReadRun(run, false), i => i.Steps.Any(step => step.Text == "zorla sonlandırıldı"));
    }

    [Fact]
    public void Stop_request_from_a_previous_run_does_not_stop_the_next_one()
    {
        using var s = new Sandbox();
        var job = new Job { Name = "Eski istek", Mode = "archive", Sources = new() { s.Tree("K") }, Formats = new() { "zip" }, Targets = new() { "gdrive" } };
        Db.Save(job);
        File.WriteAllText(Launcher.StopFile("job", job.Id), "eski");
        var exe = Path.Combine(AppContext.BaseDirectory, "Backup360.exe");
        var psi = new ProcessStartInfo(exe, $"--run-job {job.Id}") { UseShellExecute = false, CreateNoWindow = true };
        psi.Environment["BACKUP360_DATA"] = Path.Combine(s.Root, "data");
        using var p = Process.Start(psi)!;
        Assert.True(p.WaitForExit(120_000));
        Assert.Equal("success", Db.LastRun("job", job.Id)!.Status);
    }
}
