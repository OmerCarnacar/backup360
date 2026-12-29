using Backup360.Core;
using Backup360.UI;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Backup360.Tests;

/// <summary>Akşam ön kontrolü: gece yedeğini engelleyecek sorunlar önceden bulunmalı, sağlam iş için alarm çıkmamalı.</summary>
public class PreflightTests
{
    private const string LocalDb = @"(localdb)\MSSQLLocalDB";
    private static readonly DateTime Evening = new(2026, 12, 17, 18, 5, 0);
    private static readonly TimeSpan[] NoWait = Array.Empty<TimeSpan>();

    private static Func<Task<Dictionary<string, (DateTime?, DateTime?)>>> Tasks(params Job[] jobs) =>
        () => Task.FromResult(jobs.ToDictionary(j => TaskPlanner.JobTask(j.Id), _ => ((DateTime?)Evening.AddHours(7), (DateTime?)null)).Append(new(TaskPlanner.GuardTask, (Evening, null))).ToDictionary(x => x.Key, x => x.Value));

    private static Job Folder(Sandbox s, string target = "gdrive", string time = "01:00")
    {
        var job = new Job { Name = "Gece", Mode = "projects", Sources = new() { s.Tree("kaynak") }, Targets = new() { target }, Schedule = new Schedule { Type = "daily", Time = time } };
        Db.Save(job);
        return job;
    }

    private static List<Problem> Open() => Problems.List(0, true);

    [Fact]
    public async Task Healthy_job_raises_nothing_and_leaves_no_file_behind()
    {
        using var s = new Sandbox();
        var job = Folder(s);
        var (result, mail) = await Preflight.RunAsync(Evening, true, default, Tasks(job), NoWait);
        Assert.Empty(result.Issues);
        Assert.Empty(mail);
        Assert.Empty(Open());
        Assert.Empty(Directory.GetFileSystemEntries(s.Cloud1));
        Assert.Contains("1 iş denetlendi, yedeği engelleyecek bir şey bulunmadı", Preflight.LastSummary);
    }

    [Fact]
    public async Task Broken_parts_are_reported_before_the_night_and_close_when_fixed()
    {
        using var s = new Sandbox();
        TargetStore.Save(new TargetDefinition { Name = "nas", Type = "alias", Auth = "none", Path = @"Q:\olmayan-surucu\yedek" });
        var job = Folder(s, "nas");
        job.Sources.Add(Path.Combine(s.Root, "silinmis"));
        job.Targets.Add("tanimsiz");
        Db.Save(job);

        var (result, mail) = await Preflight.RunAsync(Evening, true, default, Tasks(), NoWait);
        Assert.Equal(4, result.Issues.Count);
        Assert.Equal(4, mail.Count);
        Assert.Contains(result.Issues, i => i.Topic == "Windows görevi" && i.Level == Problems.Error);
        Assert.Contains(result.Issues, i => i.Topic.StartsWith("Kaynak ") && i.Level == Problems.Warning);   // öteki kaynak duruyor
        Assert.Contains(result.Issues, i => i.Topic == "Hedef nas" && i.Message.Contains("bağlı değil"));
        Assert.Contains(result.Issues, i => i.Topic == "Hedef tanimsiz" && i.Message.Contains("tanımlı değil"));
        Assert.Equal(4, Open().Count);
        Assert.All(ProblemsPage.GroupOpen(Open()), r => Assert.DoesNotContain("yeniden çalıştırın", r.Advice));

        // Saatlik yineleme aynı sorunu yeniden bildirmez ve kaydı çoğaltmaz.
        Assert.False(Preflight.RecheckDue(Evening.AddMinutes(30)));
        Assert.True(Preflight.RecheckDue(Evening.AddMinutes(61)));
        Assert.Empty((await Preflight.RunAsync(Evening.AddMinutes(61), false, default, Tasks(), NoWait)).Mail);
        Assert.Equal(4, Open().Count);
        // Ertesi akşam hâlâ duruyorsa yeniden bildirilir.
        Assert.Equal(4, (await Preflight.RunAsync(Evening.AddDays(1), true, default, Tasks(), NoWait)).Mail.Count);

        job.Sources.RemoveAt(1);
        job.Targets = new() { "gdrive" };
        Db.Save(job);
        await Preflight.RunAsync(Evening.AddDays(1).AddHours(2), false, default, Tasks(job), NoWait);
        Assert.Empty(Open());
        Assert.False(Preflight.RecheckDue(Evening.AddDays(3)));
    }

    [Fact]
    public async Task Only_jobs_due_within_a_day_are_checked_and_other_problems_stay()
    {
        using var s = new Sandbox();
        var weekly = Folder(s, "tanimsiz");
        weekly.Schedule = new Schedule { Type = "weekly", Days = "Monday", Time = "01:00" };   // 17.12.2026 Perşembe
        Db.Save(weekly);
        Problems.Open("job", weekly.Id, weekly.Name, "Rapor", Problems.Error, "eski hata");
        var (result, _) = await Preflight.RunAsync(Evening, true, default, Tasks(weekly), NoWait);
        Assert.Empty(result.Jobs);
        Assert.Equal("Rapor", Assert.Single(Open()).Item);
        Assert.Equal(new DateTime(2026, 12, 21, 1, 0, 0), Preflight.Upcoming(weekly, new DateTime(2026, 12, 20, 18, 0, 0)));
        Assert.Null(Preflight.Upcoming(new Job { Schedule = new Schedule { Type = "minutes", Interval = 15 } }, Evening));
    }

    [Fact]
    public async Task Daily_check_runs_once_after_its_time_and_can_be_turned_off()
    {
        using var s = new Sandbox();
        Assert.Equal((true, "18:00"), (Preflight.Load().Enabled, Preflight.Load().Time));
        await Preflight.RunAsync(Evening.AddDays(-1), true, default, Tasks(), NoWait);
        Assert.False(Preflight.DailyDue(Evening.Date.AddHours(17)));
        Assert.True(Preflight.DailyDue(Evening));
        Assert.True(Preflight.DailyDue(Evening.AddHours(10)));   // o saatte kapalı olan bilgisayar açılınca
        await Preflight.RunAsync(Evening, true, default, Tasks(), NoWait);
        Assert.False(Preflight.DailyDue(Evening.AddHours(10)));

        Assert.Throws<ArgumentException>(() => Preflight.Save(new PreflightSettings { Time = "25:99" }));
        await Preflight.RunAsync(Evening, true, default, Tasks(Folder(s, "tanimsiz")), NoWait);
        Assert.NotEmpty(Open());
        Preflight.Save(new PreflightSettings { Enabled = false, Time = "9:30" });
        Assert.Equal("09:30", Preflight.Load().Time);
        Assert.False(Preflight.DailyDue(Evening.AddDays(5)));
        Assert.Empty(Open());
    }

    [Fact]
    public async Task Sql_server_job_reports_a_missing_database_folder_and_unreachable_server()
    {
        using var s = new Sandbox();
        var job = new Job
        {
            Name = "Gece SQL", Mode = "database", DbEngine = "mssql", DbServer = LocalDb, DbAll = false, DbSystem = false, DbNames = new() { "b360_yok" }, DbType = "full",
            DbBackupDir = s.Cloud2, Targets = new() { "gdrive" }, Schedule = new Schedule { Type = "daily", Time = "01:00" },
        };
        Db.Save(job);
        Assert.Contains("veritabanı sunucuda bulunamadı", Assert.Single((await Preflight.RunAsync(Evening, true, default, Tasks(job), NoWait)).Result.Issues).Message);

        job.DbNames = new() { "msdb" };
        Db.Save(job);
        Assert.Empty((await Preflight.RunAsync(Evening, true, default, Tasks(job), NoWait)).Result.Issues);

        job.DbBackupDir = Path.Combine(s.Root, "silinmis");
        Db.Save(job);
        Assert.Equal("SQL yedek klasörü", Assert.Single((await Preflight.RunAsync(Evening, true, default, Tasks(job), NoWait)).Result.Issues).Topic);

        job.DbServer = @"(localdb)\b360_olmayan_ornek";
        Db.Save(job);
        Assert.Equal("Veritabanı sunucusu", Assert.Single((await Preflight.RunAsync(Evening, true, default, Tasks(job), NoWait)).Result.Issues).Topic);
    }

    [Fact]
    public async Task Account_without_backup_permission_is_found()
    {
        var login = "b360_" + Guid.NewGuid().ToString("N")[..8];
        await using var c = new SqlConnection($"Server={LocalDb};Integrated Security=true;Pooling=false");
        await c.OpenAsync();
        async Task<List<string>> Run(string sql)
        {
            await using var cmd = new SqlCommand(sql, c);
            await using var r = await cmd.ExecuteReaderAsync();
            var names = new List<string>();
            while (await r.ReadAsync()) names.Add(r.GetString(0));
            return names;
        }
        var query = string.Format(MsSql.DeniedQuery, "'BACKUP DATABASE'");
        Assert.Empty(await Run(query));   // sysadmin
        await Run($"CREATE LOGIN [{login}] WITH PASSWORD = '{Guid.NewGuid():N}aA1!'");
        try
        {
            await Run($"USE msdb; CREATE USER [{login}] FOR LOGIN [{login}]; USE master");
            Assert.Contains("msdb", await Run($"EXECUTE AS LOGIN = '{login}'; {query}; REVERT"));
            await Run($"USE msdb; ALTER ROLE db_backupoperator ADD MEMBER [{login}]; USE master");
            Assert.DoesNotContain("msdb", await Run($"EXECUTE AS LOGIN = '{login}'; {query}; REVERT"));
        }
        finally { await Run($"USE msdb; DROP USER IF EXISTS [{login}]; USE master; DROP LOGIN [{login}]"); }
    }

    [Fact]
    public async Task Findings_are_mailed_in_one_message()
    {
        using var s = new Sandbox();
        using var smtp = new ServiceTests.FakeSmtp();
        Notifier.Save(new SmtpSettings { Enabled = true, Host = "127.0.0.1", Port = smtp.Port, Security = "none", From = "yedek@ornek.com", To = "bt@ornek.com" });
        var lines = new List<string>();
        await Notifier.ReportPreflightAsync(Array.Empty<PreflightIssue>(), lines.Add);
        Assert.Empty(lines);
        await Notifier.ReportPreflightAsync(new[] { new PreflightIssue(1, "Gece", "Hedef nas", Problems.Error, "Hedefe yazılamıyor"), new PreflightIssue(1, "Gece", "ERP logu", Problems.Warning, "log doluyor") }, lines.Add);
        Assert.Equal("E-posta bildirimi gönderildi.", Assert.Single(lines));
    }

    [Fact]
    public void Log_that_cannot_grow_is_reported_before_it_is_full()
    {
        Assert.Null(Preflight.LogIssue("ERP", new MsSql.LogState(75, "LOG_BACKUP", CanGrow: true), "full"));
        Assert.Null(Preflight.LogIssue("ERP", new MsSql.LogState(75, "NOTHING", CanGrow: false), "full"));
        Assert.Null(Preflight.LogIssue("ERP", new MsSql.LogState(60, "LOG_BACKUP", CanGrow: false), "full"));
        // Bir sonraki checkpoint'te kendiliğinden boşalır: gece yedeği "uyarı" ile bitmemeli.
        Assert.Null(Preflight.LogIssue("msdb", new MsSql.LogState(95, "OLDEST_PAGE", CanGrow: false), "full"));
        Assert.Null(MsSql.LogCheck("msdb", new MsSql.LogState(95, "OLDEST_PAGE"), "full"));
        var near = Preflight.LogIssue("ERP", new MsSql.LogState(75, "LOG_BACKUP", CanGrow: false), "full")!.Value;
        Assert.False(near.Fail);
        Assert.Contains("%75 dolu ve log dosyası daha fazla büyüyemiyor", near.Message);
        Assert.True(Preflight.LogIssue("ERP", new MsSql.LogState(99.5, "LOG_BACKUP", CanGrow: false), "full")!.Value.Fail);
    }

    [Fact]
    public void Disk_forecast_follows_a_sudden_growth_instead_of_the_old_average()
    {
        using var s = new Sandbox();
        const long gb = 1L << 30;
        var job = Folder(s);
        foreach (var (day, size) in new[] { (3, 80), (2, 80), (1, 100) })
        {
            var id = Db.StartRun("job", job.Id, job.Name);
            Db.FinishRun(id, "success", "", size * gb);
            Db.Exec("UPDATE runs SET started=$s WHERE id=$i", ("$s", DateTime.Today.AddDays(-day).ToString("yyyy-MM-dd 01:00:00")), ("$i", id));
        }
        Assert.Equal(100 * gb, DiskOutlook.StreamOf(job, "gdrive", 900 * gb)!.PerDay);
    }
}
