using Backup360.Core;
using Xunit;

namespace Backup360.Tests;

/// <summary>Birden çok adımlı kayıtlar ya hep ya hiç yazılır; silinen işin izleri yeni işe geçmez.</summary>
public class AtomicTests
{
    private static Job NewJob(string name) => new() { Name = name, Sources = { @"C:\Yok" }, Targets = { "nas" } };

    [Fact]
    public void Number_of_a_deleted_job_is_never_given_to_a_new_job()
    {
        using var s = new Sandbox();
        var old = NewJob("Eski");
        Db.Save(old);
        Db.FinishRun(Db.StartRun("job", old.Id, old.Name), "success", "", 5);
        Db.DeleteJob(old.Id);

        var fresh = NewJob("Yeni");
        Db.Save(fresh);
        Assert.NotEqual(old.Id, fresh.Id);
        Assert.Empty(Db.RunsOf("job", fresh.Id));
    }

    [Fact]
    public void Deleting_a_job_closes_its_open_problems()
    {
        using var s = new Sandbox();
        var job = NewJob("Gece");
        Db.Save(job);
        Assert.True(Problems.Open("job", job.Id, job.Name, "Stok", Problems.Error, "olmadı"));
        Db.DeleteJob(job.Id);
        Assert.Equal((0, 0), Problems.OpenCounts());
    }

    [Fact]
    public void Renamed_job_is_shown_with_its_current_name()
    {
        using var s = new Sandbox();
        var job = NewJob("Gece");
        Db.Save(job);
        Db.RecordBackup("nas", "Backup360/Gece", "Stok.7z", job.Id, job.Name, 1, "x");
        Problems.Open("job", job.Id, job.Name, "Stok", Problems.Error, "olmadı");
        job.Name = "Gece yedeği";
        Db.Save(job);
        Assert.Equal("Gece yedeği", Assert.Single(Db.BackupFiles()).JobName);
        Assert.Equal("Gece yedeği", Assert.Single(Problems.List(0, true)).Name);
        Db.DeleteJob(job.Id);
        Assert.Equal("Gece", Assert.Single(Db.BackupFiles()).JobName);   // iş silinince kayıttaki ad gösterilir
    }

    [Fact]
    public void Same_problem_opened_at_the_same_time_is_recorded_once()
    {
        using var s = new Sandbox();
        var opened = 0;
        for (var round = 0; round < 10; round++)
        {
            var item = "Stok" + round;
            Parallel.For(0, 6, new ParallelOptions { MaxDegreeOfParallelism = 6 }, _ =>
            {
                if (Problems.Open("job", 1, "Gece", item, Problems.Error, "olmadı")) Interlocked.Increment(ref opened);
            });
        }
        Assert.Equal(10, opened);
        Assert.Equal(10, Problems.OpenCounts().Errors);
    }

    [Fact]
    public void Wrong_passwords_tried_at_the_same_time_are_all_counted()
    {
        using var s = new Sandbox();
        Auth.AddUser("yonetici", "dogru-parola");
        Parallel.For(0, 4, new ParallelOptions { MaxDegreeOfParallelism = 4 }, _ => Auth.Login("yonetici", "yanlis-parola"));
        Assert.Equal(4, Db.Query("SELECT failed FROM users", r => r.GetInt32(0)).Single());
        Assert.Equal(LoginResult.Locked, Auth.Login("yonetici", "yanlis-parola"));
        Assert.Equal(LoginResult.Locked, Auth.Login("yonetici", "dogru-parola"));
    }
}
