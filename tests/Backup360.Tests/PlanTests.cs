using System.Diagnostics;
using System.Security.Cryptography;
using Backup360.Core;
using Backup360.UI;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Backup360.Tests;

/// <summary>Görev planı: oklarla bağlanan adımların sırası, koşulları, durdurulması ve SQL Server görevleri.</summary>
public class PlanTests
{
    private const string LocalDb = @"(localdb)\MSSQLLocalDB";

    private static PlanStep Step(string key, double y, string kind = "job", long id = 0) => new() { Key = key, Kind = kind, RefId = id, Y = y };
    private static PlanLink Link(string from, string to, string when = "success") => new() { From = from, To = to, When = when };

    /// <summary>Durdurma olayının adı bilgisayar genelindedir; testin numaraları gerçek işlerle çakışmasın.</summary>
    private static void HighIds()
    {
        var start = Random.Shared.Next(1_000_000, 9_000_000);
        foreach (var t in new[] { "jobs", "plans" }) Db.Exec("INSERT INTO sqlite_sequence(name,seq) VALUES($t,$s)", ("$t", t), ("$s", start));
    }

    private static Process Run(Sandbox s, Plan plan)
    {
        var psi = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Backup360.exe"), $"--run-plan {plan.Id}") { UseShellExecute = false, CreateNoWindow = true };
        psi.Environment["BACKUP360_DATA"] = Path.Combine(s.Root, "data");
        return Process.Start(psi)!;
    }

    [Theory]
    [InlineData("success", "success", true)]
    [InlineData("success", "warning", true)]
    [InlineData("success", "failed", false)]
    [InlineData("success", "skipped", false)]
    [InlineData("success", "deferred", false)]
    [InlineData("failure", "failed", true)]
    [InlineData("failure", "canceled", true)]
    [InlineData("failure", "success", false)]
    [InlineData("failure", "skipped", false)]
    [InlineData("always", "failed", true)]
    [InlineData("always", "success", true)]
    [InlineData("always", "skipped", false)]
    public void Arrow_condition_decides(string when, string status, bool runs) => Assert.Equal(runs, PlanRunner.ShouldRun(new[] { (when, status) }));

    [Fact]
    public void Several_arrows_into_one_step()
    {
        Assert.True(PlanRunner.ShouldRun(Array.Empty<(string, string)>()));
        Assert.False(PlanRunner.ShouldRun(new[] { ("success", "success"), ("success", "failed") }));   // ikisi de başarılı olmalı
        Assert.True(PlanRunner.ShouldRun(new[] { ("failure", "success"), ("failure", "failed") }));    // birinin hatası bildirime yeter
    }

    [Fact]
    public async Task Failed_job_stops_its_chain_and_runs_the_failure_branch()
    {
        using var s = new Sandbox();
        var ids = new Dictionary<string, long>();
        foreach (var n in new[] { "Gece", "Gonder", "Arsiv", "Bildir" }) { var j = new Job { Name = n }; Db.Save(j); ids[n] = j.Id; }
        var plan = new Plan
        {
            Name = "Akis",
            Steps = { Step("d", 10, id: ids["Bildir"]), Step("b", 200, id: ids["Gonder"]), Step("c", 300, id: ids["Arsiv"]), Step("a", 400, id: ids["Gece"]) },
            Links = { Link("a", "b"), Link("b", "c", "always"), Link("a", "d", "failure"), Link("silinmis", "a") },   // ucu silinmiş ok planı kilitlemez
        };
        Db.Save(plan);
        var order = new List<string>();
        var before = PlanRunner.RunChild;
        try
        {
            PlanRunner.RunChild = (_, id, _, _) =>
            {
                var name = ids.Single(x => x.Value == id).Key;
                order.Add(name);
                return Task.FromResult(new BackupRunner.Outcome(name == "Gece" ? "failed" : "success", name == "Gece" ? "disk dolu" : "", 5));
            };
            var r = await PlanRunner.RunAsync(plan.Id, null, default);
            Assert.Equal(new[] { "Gece", "Bildir" }, order);
            Assert.Equal("failed", r.Status);
            Assert.Equal("4 adım: 1 tamam, 1 hatalı, 2 atlandı", r.Detail);
            var state = Plans.State(plan.Id);
            Assert.Equal(("failed", "success", "skipped", "skipped"), (state["a"].Status, state["d"].Status, state["b"].Status, state["c"].Status));
            Assert.Empty(Problems.List(0, true));   // hata işin kendi kaydındadır, plan ikinci kez açmaz

            // Sonraki gece iş düzelir: zincir sırayla yürür, hata dalı çalışmaz.
            order.Clear();
            PlanRunner.RunChild = (_, id, _, _) => { order.Add(ids.Single(x => x.Value == id).Key); return Task.FromResult(new BackupRunner.Outcome("success", "", 5)); };
            r = await PlanRunner.RunAsync(plan.Id, null, default);
            Assert.Equal(new[] { "Gece", "Gonder", "Arsiv" }, order);
            Assert.Equal(("success", 15L), (r.Status, r.Bytes));
        }
        finally { PlanRunner.RunChild = before; }
    }

    [Fact]
    public void Two_linked_jobs_run_one_after_the_other_in_the_real_program()
    {
        using var s = new Sandbox();
        HighIds();
        Job Make(string name, string target) => new() { Name = name, Mode = "archive", Sources = new() { s.Tree(name) }, Formats = new() { "zip" }, Targets = new() { target } };
        var (first, second) = (Make("Birinci", "gdrive"), Make("Ikinci", "nas"));
        Db.Save(first);
        Db.Save(second);
        // İkinci iş ekranda yukarıda: sırayı yer değil ok belirler.
        var plan = new Plan { Name = "Gece akisi", Steps = { Step("b", 10, id: second.Id), Step("a", 200, id: first.Id) }, Links = { Link("a", "b") } };
        Db.Save(plan);
        using var p = Run(s, plan);
        Assert.True(p.WaitForExit(180_000));
        Assert.Equal(0, p.ExitCode);
        var (one, two) = (Db.LastRun("job", first.Id)!, Db.LastRun("job", second.Id)!);
        Assert.Equal(("success", "success"), (one.Status, two.Status));
        Assert.True(string.CompareOrdinal(two.Started, one.Ended) >= 0, $"{one.Ended} / {two.Started}");
        Assert.Single(Directory.GetFiles(s.Cloud1, "*.zip", SearchOption.AllDirectories));
        Assert.Single(Directory.GetFiles(s.Cloud2, "*.zip", SearchOption.AllDirectories));
        Assert.Equal(("success", "2 adım: 2 tamam"), (Db.LastRun("plan", plan.Id)!.Status, Db.LastRun("plan", plan.Id)!.Detail));
    }

    [Fact]
    public void Stopping_the_plan_stops_the_running_job_and_the_rest_never_starts()
    {
        using var s = new Sandbox();
        HighIds();
        var source = Directory.CreateDirectory(Path.Combine(s.Root, "Buyuk")).FullName;
        for (var i = 0; i < 6; i++) File.WriteAllBytes(Path.Combine(source, $"veri{i}.bin"), RandomNumberGenerator.GetBytes(64 * 1024 * 1024));
        var big = new Job { Name = "Buyuk", Mode = "archive", Sources = new() { source }, Formats = new() { "7z" }, Targets = new() { "gdrive" } };
        var next = new Job { Name = "Sonraki", Mode = "archive", Sources = new() { s.Tree("K") }, Formats = new() { "zip" }, Targets = new() { "nas" } };
        Db.Save(big);
        Db.Save(next);
        var plan = new Plan { Name = "Durdur", Steps = { Step("a", 0, id: big.Id), Step("b", 100, id: next.Id) }, Links = { Link("a", "b", "always") } };
        Db.Save(plan);
        using var p = Run(s, plan);
        try
        {
            var until = DateTime.UtcNow.AddSeconds(60);
            while (DateTime.UtcNow < until && Db.LastRun("job", big.Id)?.Status != "running") Thread.Sleep(200);
            Assert.Equal("running", Db.LastRun("job", big.Id)?.Status);
            Thread.Sleep(1000);
            Launcher.Cancel("plan", plan.Id);
            Assert.True(p.WaitForExit(60_000), "plan durmadı");
            Assert.Equal("canceled", Db.LastRun("job", big.Id)!.Status);
            Assert.Equal("canceled", Db.LastRun("plan", plan.Id)!.Status);
            Assert.Null(Db.LastRun("job", next.Id));
            Assert.Equal(("canceled", "skipped"), (Plans.State(plan.Id)["a"].Status, Plans.State(plan.Id)["b"].Status));
        }
        finally { if (!p.HasExited) p.Kill(entireProcessTree: true); }
    }

    [Fact]
    public void Plan_is_checked_before_saving()
    {
        using var s = new Sandbox();
        var job = new Job { Name = "Gece" };
        Db.Save(job);
        void Rejected(string part, Plan p) => Assert.Contains(part, Assert.Throws<ArgumentException>(() => Plans.Check(p)).Message);
        Rejected("adı boş", new Plan { Steps = { Step("a", 0, id: job.Id) } });
        Rejected("en az bir adım", new Plan { Name = "P" });
        Rejected("silinmiş", new Plan { Name = "P", Steps = { Step("a", 0, id: 777) } });
        Rejected("sunucusunu seçin", new Plan { Name = "P", Steps = { Step("a", 0, "checkdb", job.Id) } });
        var loop = new Plan { Name = "P", Steps = { Step("a", 0, id: job.Id), Step("b", 1, "mail"), Step("c", 2, "mail") }, Links = { Link("a", "b"), Link("b", "c") } };
        Plans.Check(loop);
        Assert.True(Plans.MakesLoop(loop, "c", "a"));
        Assert.False(Plans.MakesLoop(loop, "a", "c"));
        loop.Links.Add(Link("c", "a"));
        Rejected("döngü", loop);

        loop.Links.RemoveAt(2);
        Db.Save(loop);
        Rejected("zaten var", new Plan { Name = "p", Steps = { Step("a", 0, id: job.Id) } });
        Assert.Equal(new[] { "P" }, Plans.Using("job", job.Id));
        Plans.SaveState(loop.Id, new() { ["a"] = new("success", "", "", "") });
        Db.DeletePlan(loop.Id);
        Assert.Empty(Db.Plans());
        Assert.Empty(Plans.State(loop.Id));
    }

    [Fact]
    public void Ready_made_maintenance_plan_is_valid_and_linked()
    {
        using var s = new Sandbox();
        var server = new Job { Name = "Sunucu", Mode = "database", DbEngine = "mssql", DbServer = LocalDb };
        Db.Save(server);
        var plan = Plans.Maintenance(server);
        Plans.Check(plan);
        Assert.Equal(new[] { "checkdb", "reorganize", "stats" }, plan.Steps.Select(x => x.Kind));
        Assert.Equal(2, plan.Links.Count);
        Db.Save(plan);
        Assert.NotEqual(plan.Name, Plans.Maintenance(server).Name);
    }

    [Fact]
    public void Missed_plan_is_caught_up_once()
    {
        using var s = new Sandbox();
        var plan = new Plan { Name = "Gece", Schedule = new Schedule { Type = "daily", Time = "01:00" }, Steps = { Step("a", 0, "mail") } };
        Db.Save(plan);
        Db.SetSetting(TaskPlanner.SinceKey(TaskPlanner.PlanTask(plan.Id)), new DateTime(2026, 12, 20).ToString("o"));
        var now = new DateTime(2026, 12, 23, 8, 0, 0);
        Assert.Single(TaskPlanner.OverduePlans(now));
        Db.Exec("INSERT INTO runs(kind,ref_id,name,started,status) VALUES('plan',$i,'Gece','2026-12-23 07:50:00','failed')", ("$i", plan.Id));
        Assert.Empty(TaskPlanner.OverduePlans(now));
    }

    private static void WorkingHours(double from, double to) => WorkHours.Save(new WorkHoursSettings
    {
        Enabled = true, Weekend = true, Start = DateTime.Now.AddHours(from).ToString("HH:mm"), End = DateTime.Now.AddHours(to).ToString("HH:mm"),
    });

    private static Job Manual(Sandbox s, string name)
    {
        var job = new Job { Name = name, Mode = "archive", Sources = new() { s.Tree(name) }, Formats = new() { "zip" }, Targets = new() { "gdrive" }, KeepDays = 5 };
        Db.Save(job);
        return job;
    }

    /// <summary>"Elle" işi plan çalıştırıyorsa ertelenince mesai bitiminde başlar; önceden "kendiliğinden başlar" deniyor, hiç başlamıyordu.</summary>
    [Fact]
    public void Deferred_manual_job_of_a_plan_starts_after_working_hours()
    {
        using var s = new Sandbox();
        WorkingHours(-2, 2);
        Job job = Manual(s, "Gece"), alone = Manual(s, "Elle");
        Db.Save(new Plan { Name = "Akis", Schedule = new Schedule { Type = "hourly", Interval = 4 }, Steps = { Step("a", 0, id: job.Id) } });
        Assert.True(WorkHours.TryDefer(job, DateTime.Now));
        Assert.True(WorkHours.TryDefer(alone, DateTime.Now));
        Assert.Empty(WorkHours.Ready(DateTime.Now));
        Assert.Equal(job.Id, Assert.Single(WorkHours.Ready(DateTime.Now.AddHours(5))).Id);   // hiçbir planda olmayan elle iş başlatılmaz
    }

    /// <summary>Gerçek programla: mesaiye denk gelen günlük plan bütün olarak bekler, mesai bitince bütün adımlarıyla çalışır.</summary>
    [Fact]
    public async Task Daily_plan_waits_as_a_whole_for_the_end_of_working_hours()
    {
        using var s = new Sandbox();
        WorkingHours(-2, 2);
        Db.SetSetting("guard_enabled", "0");
        Job first = Manual(s, "Gece"), second = Manual(s, "Gonder");
        var plan = new Plan { Name = "Akis", Schedule = new Schedule { Type = "daily", Time = DateTime.Now.AddHours(-1).ToString("HH:mm") }, Steps = { Step("a", 0, id: first.Id), Step("b", 100, id: second.Id) }, Links = { Link("a", "b") } };
        Db.Save(plan);
        Db.SetSetting(TaskPlanner.SinceKey(TaskPlanner.PlanTask(plan.Id)), DateTime.Now.AddDays(-3).ToString("o"));
        async Task Guard()
        {
            var psi = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Backup360.exe"), "--run-guard") { UseShellExecute = false, CreateNoWindow = true };
            psi.Environment["BACKUP360_DATA"] = Path.Combine(s.Root, "data");
            using var p = Process.Start(psi)!;
            await p.WaitForExitAsync();
        }
        using (var p = Run(s, plan)) { await p.WaitForExitAsync(); Assert.Equal(0, p.ExitCode); }
        await Guard();
        await Task.Delay(1500);
        Assert.Null(Db.LastRun("plan", plan.Id));   // kayıt açılsaydı "kaçırılmış" sayılmaz, o gün hiç çalışmazdı

        WorkingHours(-3, -0.02);
        await Guard();
        for (var i = 0; i < 200 && Db.LastRun("plan", plan.Id)?.Status is null or "running"; i++) await Task.Delay(200);
        Assert.Equal("2 adım: 2 tamam", Db.LastRun("plan", plan.Id)!.Detail);
        Assert.Equal("success", Db.LastRun("job", second.Id)!.Status);
        await Task.Delay(1000);   // çalışma klasörü kapanırken süreç bitsin
    }

    /// <summary>Adımın zaman aşımı "kullanıcı iptal etti" sayılmaz: adım hatalı biter, "hata olursa" oku çalışır.</summary>
    [Fact]
    public async Task Timeout_in_a_step_is_a_failure_not_a_cancellation()
    {
        using var s = new Sandbox();
        Job slow = new() { Name = "Yavas" }, notify = new() { Name = "Bildir" };
        Db.Save(slow); Db.Save(notify);
        var plan = new Plan { Name = "Akis", Steps = { Step("a", 0, id: slow.Id), Step("b", 100, id: notify.Id) }, Links = { Link("a", "b", "failure") } };
        Db.Save(plan);
        var before = PlanRunner.RunChild;
        try
        {
            PlanRunner.RunChild = (_, id, _, _) => id == slow.Id ? throw new TaskCanceledException() : Task.FromResult(new BackupRunner.Outcome("success", "", 0));
            var r = await PlanRunner.RunAsync(plan.Id, null, default);
            Assert.Equal(("failed", "2 adım: 1 tamam, 1 hatalı"), (r.Status, r.Detail));
        }
        finally { PlanRunner.RunChild = before; }
    }

    /// <summary>Zamanlaması plana taşınan iş ön kontrolde ve disk tahmininde kalır.</summary>
    [Fact]
    public void Job_started_by_a_plan_is_still_checked_and_counted()
    {
        using var s = new Sandbox();
        const long gb = 1L << 30;
        Job job = Manual(s, "Gece"), other = Manual(s, "Baska");
        foreach (var j in new[] { job, other })
        {
            var id = Db.StartRun("job", j.Id, j.Name);
            Db.FinishRun(id, "success", "", 10 * gb);
        }
        (string, long, long)? Disk(string _) => ("Y:/", 500 * gb, 1000 * gb);
        Assert.Null(Preflight.Upcoming(job, DateTime.Now));
        Assert.Equal(10 * gb, Assert.Single(DiskSpace.Forecast(other, Disk)).DailyBytes);
        Db.Save(new Plan { Name = "Akis", Schedule = new Schedule { Type = "daily", Time = "01:00" }, Steps = { Step("a", 0, id: job.Id) } });
        Assert.NotNull(Preflight.Upcoming(job, DateTime.Now));
        Assert.Equal(20 * gb, Assert.Single(DiskSpace.Forecast(other, Disk)).DailyBytes);
    }

    // YENI-API
    [Fact]
    public void Stop_file_reaches_a_run_in_another_session()
    {
        using var s = new Sandbox();
        File.WriteAllText(Launcher.StopFile("audit", 0), "eski istek");
        using var stopped = new ManualResetEventSlim();
        using var watch = Launcher.WatchStop("audit", 0, stopped.Set);
        Assert.False(stopped.Wait(2500));   // önceki çalışmadan kalan istek sayılmaz
        File.WriteAllText(Launcher.StopFile("audit", 0), "dur");
        Assert.True(stopped.Wait(10_000));
    }
    // YENI-API-SON

    [Fact]
    public void Version_one_database_gets_the_plans_table()
    {
        using var s = new Sandbox();
        Db.Save(new Job { Name = "Gece" });
        Db.Exec("DROP TABLE plans");
        Db.Exec("PRAGMA user_version=1");
        Db.Init();
        Assert.Empty(Db.Plans());
        Assert.Equal("Gece", Db.Jobs().Single().Name);
        Assert.Equal(Db.SchemaVersion, Db.Query("PRAGMA user_version", r => r.GetInt64(0)).Single());
    }

    [Fact]
    public void Batches_are_split_on_go_lines_only() =>
        Assert.Equal(new[] { "SELECT 1", "SELECT 'GO' -- GO değil" }, PlanSql.Batches("SELECT 1\r\nGO\r\n  go ;\r\nSELECT 'GO' -- GO değil\r\nGO"));

    private static async Task<object?> Sql(string text, string db = "master")
    {
        await using var c = new SqlConnection($"Data Source={LocalDb};Initial Catalog={db};Integrated Security=true;TrustServerCertificate=true;Pooling=false");
        await c.OpenAsync();
        await using var cmd = new SqlCommand(text, c) { CommandTimeout = 120 };
        return await cmd.ExecuteScalarAsync();
    }

    [Fact]
    public async Task Sql_server_tasks_do_their_work_and_one_bad_database_does_not_stop_the_other()
    {
        using var s = new Sandbox();
        var names = new[] { "a", "b" }.Select(x => $"b360_plan_{Guid.NewGuid().ToString("N")[..8]}_{x}").ToArray();
        var pages = PlanSql.MinPages;
        try
        {
            PlanSql.MinPages = 50;
            foreach (var n in names) await Sql($"CREATE DATABASE [{n}]");
            await Sql("CREATE TABLE t(id uniqueidentifier NOT NULL, dolgu char(400) NOT NULL DEFAULT 'x', INDEX [ix]]t] CLUSTERED(id)); INSERT t(id) SELECT TOP 6000 NEWID() FROM sys.all_columns a CROSS JOIN sys.all_columns b", names[0]);
            for (var i = 0; i < 3; i++) await Sql("INSERT t(id) SELECT TOP 2000 NEWID() FROM sys.all_columns a CROSS JOIN sys.all_columns b", names[0]);
            async Task<double> Fragmentation() => Convert.ToDouble(await Sql("SELECT MAX(avg_fragmentation_in_percent) FROM sys.dm_db_index_physical_stats(DB_ID(), OBJECT_ID('t'), NULL, NULL, 'LIMITED')", names[0]));
            Assert.True(await Fragmentation() > 30);

            var server = new Job { Name = "Sunucu", Mode = "database", DbEngine = "mssql", DbServer = LocalDb };
            Db.Save(server);
            PlanStep Task_(string kind, double y, string text = "") => new() { Key = kind, Kind = kind, RefId = server.Id, Databases = names.ToList(), Y = y, Text = text };
            var plan = new Plan { Name = "Bakim", Steps = { Task_("checkdb", 0), Task_("rebuild", 1), Task_("reorganize", 2), Task_("stats", 3), Task_("tsql", 4, "CREATE TABLE iz(n int)\nGO\nINSERT iz VALUES (7)") } };
            plan.Links.AddRange(plan.Steps.Zip(plan.Steps.Skip(1), (a, b) => Link(a.Key, b.Key)));
            Plans.Check(plan);
            Db.Save(plan);
            var lines = new List<string>();
            var r = await PlanRunner.RunAsync(plan.Id, lines.Add, default);
            Assert.True(r.Status == "success", string.Join("\n", lines));
            Assert.True(await Fragmentation() < 10);
            foreach (var n in names) Assert.Equal(7, await Sql("SELECT n FROM iz", n));

            // Yalnızca ikinci veritabanında çalışabilen komut: ilki hata verir, ikincisi yine yapılır.
            await Sql("DROP TABLE iz", names[0]);
            plan.Steps.RemoveRange(0, 4);
            plan.Links.Clear();
            plan.Steps[0].Text = "UPDATE iz SET n = 8";
            Db.Save(plan);
            r = await PlanRunner.RunAsync(plan.Id, null, default);
            Assert.Equal("failed", r.Status);
            Assert.Equal(8, await Sql("SELECT n FROM iz", names[1]));
            Assert.NotEmpty(Problems.List(0, true));

            await Sql("CREATE TABLE iz(n int)", names[0]);
            Assert.Equal("success", (await PlanRunner.RunAsync(plan.Id, null, default)).Status);
            Assert.Empty(Problems.List(0, true));   // düzelince kendiliğinden kapanır
        }
        finally
        {
            PlanSql.MinPages = pages;
            SqlConnection.ClearAllPools();
            foreach (var n in names) await Sql($"IF DB_ID('{n}') IS NOT NULL BEGIN ALTER DATABASE [{n}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{n}]; END");
        }
    }
}
