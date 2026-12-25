using System.Diagnostics;
using System.Numerics;
using System.Security.Cryptography;
using Backup360.Core;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Backup360.Tests;

/// <summary>Üretim sunucusunda işlemci yükü: yeniden sıkıştırmama, çekirdek sınırı, öncelik ve mesai koruması.</summary>
public class ServerLoadTests
{
    private const string LocalDb = @"(localdb)\MSSQLLocalDB";

    /// <summary>SQL Server'ın sıkıştırdığı yedek gibi, yeniden sıkışmayan dosya.</summary>
    private static string Packed(Sandbox s, int megabytes = 4)
    {
        var path = Path.Combine(s.Root, "ERP_FULL.bak");
        File.WriteAllBytes(path, RandomNumberGenerator.GetBytes(megabytes << 20));
        return path;
    }

    private static ArchiveRequest Request(Sandbox s, string source, string name, string? password, bool stored) =>
        new(new[] { source }, Array.Empty<string>(), Path.Combine(s.Root, name), 9, password, Stored: stored);

    private static async Task<string> MethodOf(string archive, string? password)
    {
        var args = new List<string> { "l", "-slt", archive };
        if (password != null) args.Add("-p" + password);
        return (await Proc.RunAsync(Tools.SevenZip()!, args, null, default)).Output;
    }

    [Theory]
    [InlineData("7z", null, "Method = Copy")]
    [InlineData("7z", "Gizli1!", "Method = Copy 7zAES")]
    [InlineData("zip", null, "Method = Store")]
    [InlineData("zip", "Gizli1!", "Method = AES-256 Store")]
    public async Task Compressed_sql_backup_is_stored_not_compressed_again_and_opens_with_its_password(string key, string? password, string method)
    {
        using var s = new Sandbox();
        var bak = Packed(s);
        var f = Formats.Get(key);
        var request = Request(s, bak, "arsiv", password, stored: true);
        Assert.Equal(0, Archiver.LevelOf(f, request));
        var archive = (await Archiver.CreateAsync(f, request, null, default)).Path;
        Assert.Contains(method, await MethodOf(archive, password));

        await Archiver.VerifyAsync(f, archive, password, default);
        if (password != null) await Assert.ThrowsAsync<IOException>(() => Archiver.VerifyAsync(f, archive, "yanlis", default));
        var back = Path.Combine(s.Root, "geri");
        await Archiver.ExtractAsync(f, archive, back, password, default);
        Assert.Equal(BackupAudit.Md5Of(bak), BackupAudit.Md5Of(Path.Combine(back, "ERP_FULL.bak")));
    }

    [Theory]
    [InlineData("tar.gz", 1)]
    [InlineData("tar.xz", 1)]
    [InlineData("tar.zst", 1)]
    [InlineData("tar", 1)]
    public async Task Formats_without_a_store_mode_use_the_fastest_level_and_still_open(string key, int level)
    {
        using var s = new Sandbox();
        var bak = Packed(s, 1);
        var f = Formats.Get(key);
        var request = Request(s, bak, "arsiv", null, stored: true);
        Assert.Equal(level, Archiver.LevelOf(f, request));
        var archive = (await Archiver.CreateAsync(f, request, null, default)).Path;
        await Archiver.VerifyAsync(f, archive, null, default);
        var back = Path.Combine(s.Root, "geri");
        await Archiver.ExtractAsync(f, archive, back, null, default);
        Assert.Equal(BackupAudit.Md5Of(bak), BackupAudit.Md5Of(Path.Combine(back, "ERP_FULL.bak")));
    }

    [Fact]
    public async Task Other_files_keep_the_chosen_level_and_archives_from_older_versions_open()
    {
        using var s = new Sandbox();
        var text = Path.Combine(s.Root, "veri.sql");
        File.WriteAllText(text, string.Concat(Enumerable.Repeat("INSERT INTO T VALUES (1);\n", 100000)));
        var f = Formats.Get("7z");
        var request = Request(s, text, "eski", "Gizli1!", stored: false);
        Assert.Equal(9, Archiver.LevelOf(f, request));
        // Önceki sürümler bu argümanlarla yazıyordu; çekirdek sınırı açıkken de açılmalı.
        var archive = (await Archiver.CreateAsync(f, request, null, default)).Path;
        Assert.Contains("LZMA", await MethodOf(archive, "Gizli1!"));
        Assert.True(new FileInfo(archive).Length < new FileInfo(text).Length / 10);
        CpuLimit.Save(1);
        await Archiver.VerifyAsync(f, archive, "Gizli1!", default);
        await Archiver.ExtractAsync(f, archive, Path.Combine(s.Root, "geri"), "Gizli1!", default);
        Assert.Equal(File.ReadAllText(text), File.ReadAllText(Path.Combine(s.Root, "geri", "veri.sql")));
    }

    [Fact]
    public async Task Backup_header_tells_whether_sql_server_compressed_the_file()
    {
        using var s = new Sandbox();
        const string db = "B360Baslik";
        async Task Sql(string sql)
        {
            await using var c = new SqlConnection($"Server={LocalDb};Integrated Security=true;Pooling=false");
            await c.OpenAsync();
            await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 120 };
            await cmd.ExecuteNonQueryAsync();
        }
        var drop = $"IF DB_ID('{db}') IS NOT NULL DROP DATABASE [{db}]";
        await Sql(drop);
        await Sql($"CREATE DATABASE [{db}]");
        try
        {
            var bak = Path.Combine(s.Root, "duz.bak");
            await Sql($"BACKUP DATABASE [{db}] TO DISK = N'{bak}' WITH COPY_ONLY, CHECKSUM");
            // LocalDB yedeği sıkıştırmaz: dosya arşivde sıkıştırılmaya devam etmeli.
            Assert.False(await MsSql.IsCompressedAsync(new Job { Mode = "database", DbServer = LocalDb }, bak, default));
        }
        finally { await Sql(drop); }
    }

    [Fact]
    public void Core_limit_defaults_to_two_on_a_sql_server_machine_and_is_off_elsewhere()
    {
        using var s = new Sandbox();
        try
        {
            Assert.Equal(0, CpuLimit.Cores);
            Assert.Equal(ProcessPriorityClass.BelowNormal, Archiver.Priority);
            Assert.Empty(Archiver.CompressionArgs(Formats.Get("7z"), 0, false));

            CpuLimit.SqlServerOverride = true;
            Assert.Equal(2, CpuLimit.Cores);
            Assert.Equal(ProcessPriorityClass.Idle, Archiver.Priority);
            Assert.Equal(new[] { "-mmt=2" }, Archiver.CompressionArgs(Formats.Get("7z"), 0, false));
            Assert.Equal(new[] { "-mmt=2" }, Archiver.VerifyArgs(false));
            // Düşük etki modu sınırı yükseltemez.
            Assert.Equal(new[] { "-mmt=2" }, Archiver.CompressionArgs(Formats.Get("7z"), 0, true));

            CpuLimit.Save(0);   // kullanıcı sınırı bilerek kaldırdı
            Assert.Equal(0, CpuLimit.Cores);
            CpuLimit.Save(100000);
            Assert.Equal(0, CpuLimit.Cores);
            Db.SetSetting(CpuLimit.Setting, "bozuk");
            Assert.Equal(2, CpuLimit.Cores);
        }
        finally { CpuLimit.SqlServerOverride = false; }
        Assert.True(CpuLimit.IsSqlServerService("MSSQLSERVER"));
        Assert.True(CpuLimit.IsSqlServerService("MSSQL$ERP"));
        Assert.False(CpuLimit.IsSqlServerService("MSSQLFDLauncher"));
        Assert.Equal(0b1100_0000UL, CpuLimit.Mask(0xFF, 2));
        Assert.Equal(0UL, CpuLimit.Mask(0xFF, 8));
        Assert.Equal(0UL, CpuLimit.Mask(0xFF, 0));
    }

    /// <summary>İki iş aynı anda sıkıştırırken ikisi de aynı iki çekirdekte kalır; toplam kullanım iki çekirdeği aşamaz.</summary>
    [Fact]
    public async Task Two_parallel_jobs_together_stay_within_the_core_limit()
    {
        if (Environment.ProcessorCount < 4) return;
        using var s = new Sandbox();
        CpuLimit.Save(2);
        var bak = Packed(s, 48);
        Process Start(string name)
        {
            var args = new List<string> { "a", "-t7z", "-mx=5", "-bd" };   // iş parçacığı sınırı verilmese de
            args.Add(Path.Combine(s.Root, name));
            args.Add(bak);
            return Proc.Start(Tools.SevenZip()!, args, priority: Archiver.Priority);
        }
        var clock = Stopwatch.StartNew();
        using var one = Start("bir.7z");
        using var two = Start("iki.7z");
        var masks = new[] { (ulong)one.ProcessorAffinity, (ulong)two.ProcessorAffinity };
        Assert.Equal(masks[0], masks[1]);
        Assert.Equal(2, BitOperations.PopCount(masks[0]));
        await Task.WhenAll(one.StandardOutput.ReadToEndAsync(), two.StandardOutput.ReadToEndAsync());
        await Task.WhenAll(one.WaitForExitAsync(), two.WaitForExitAsync());
        var used = (one.TotalProcessorTime + two.TotalProcessorTime).TotalSeconds / clock.Elapsed.TotalSeconds;
        Assert.Equal((0, 0), (one.ExitCode, two.ExitCode));
        Assert.InRange(used, 0.5, 2.1);
    }

    /// <summary>Gerçek yedek süreci: sınır sürecin kendisine de uygulanır (zstd, parmak izi, kopyalama).</summary>
    [Fact]
    public async Task Backup_process_itself_runs_inside_the_core_limit()
    {
        if (Environment.ProcessorCount < 4) return;
        using var s = new Sandbox();
        CpuLimit.Save(2);
        var job = new Job { Name = "Sinirli", Mode = "archive", Sources = new() { Packed(s, 48) }, Formats = new() { "tar.zst" }, Level = 5, Targets = new() { "gdrive" } };
        Db.Save(job);
        var psi = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Backup360.exe"), $"--run-job {job.Id}") { UseShellExecute = false, CreateNoWindow = true };
        psi.Environment[RunLog.TriggerVariable] = "kullanici";
        psi.Environment["BACKUP360_DATA"] = Path.Combine(s.Root, "data");
        using var p = Process.Start(psi)!;
        var cores = 99;
        while (!p.HasExited)
        {
            try { p.Refresh(); cores = Math.Min(cores, BitOperations.PopCount((ulong)p.ProcessorAffinity)); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            await Task.Delay(50);
        }
        Assert.Equal(0, p.ExitCode);
        Assert.Equal(2, cores);
        Assert.Contains("Çekirdek sınırı", File.ReadAllText(RunLog.RunFile(Db.LastRun("job", job.Id)!.Id)));
    }

    [Fact]
    public void Heavy_work_inside_the_window_process_is_limited_only_on_its_own_thread()
    {
        using var s = new Sandbox();
        try
        {
            CpuLimit.SqlServerOverride = true;
            var before = Process.GetCurrentProcess().ProcessorAffinity;
            using (CpuLimit.HeavyThread()) Assert.Equal(ThreadPriority.Lowest, Thread.CurrentThread.Priority);
            Assert.Equal(ThreadPriority.Normal, Thread.CurrentThread.Priority);
            Assert.Equal(before, Process.GetCurrentProcess().ProcessorAffinity);
        }
        finally { CpuLimit.SqlServerOverride = false; }
    }

    private static readonly DateTime Thursday = new(2026, 12, 17);

    [Fact]
    public void Working_hours_window_covers_weekdays_and_may_cross_midnight()
    {
        var off = new WorkHoursSettings();
        Assert.False(off.Enabled);   // varsayılan kapalı: eski davranış
        Assert.Null(WorkHours.EndOf(off, Thursday.AddHours(10)));

        var day = new WorkHoursSettings { Enabled = true };
        Assert.Equal(Thursday.AddHours(19), WorkHours.EndOf(day, Thursday.AddHours(8)));
        Assert.Equal(Thursday.AddHours(19), WorkHours.EndOf(day, Thursday.AddHours(18.99)));
        Assert.Null(WorkHours.EndOf(day, Thursday.AddHours(19)));
        Assert.Null(WorkHours.EndOf(day, Thursday.AddHours(1)));
        Assert.Null(WorkHours.EndOf(day, Thursday.AddDays(2).AddHours(10)));   // cumartesi
        day.Weekend = true;
        Assert.NotNull(WorkHours.EndOf(day, Thursday.AddDays(2).AddHours(10)));

        var night = new WorkHoursSettings { Enabled = true, Start = "22:00", End = "06:00" };
        Assert.Equal(Thursday.AddHours(30), WorkHours.EndOf(night, Thursday.AddHours(23)));
        Assert.Equal(Thursday.AddHours(6), WorkHours.EndOf(night, Thursday.AddHours(3)));
        Assert.Null(WorkHours.EndOf(night, Thursday.AddHours(12)));
    }

    [Fact]
    public void Invalid_hours_are_rejected_and_a_broken_setting_means_off()
    {
        using var s = new Sandbox();
        Assert.Throws<ArgumentException>(() => WorkHours.Save(new WorkHoursSettings { Enabled = true, Start = "sekiz" }));
        Assert.Throws<ArgumentException>(() => WorkHours.Save(new WorkHoursSettings { Enabled = true, Start = "08:00", End = "08:00" }));
        Db.SetSetting("work_hours", "{bozuk");
        Assert.False(WorkHours.Load().Enabled);
    }

    /// <summary>Şu anı mutlaka içine alan mesai aralığı.</summary>
    private static void WorkNow() => WorkHours.Save(new WorkHoursSettings
    {
        Enabled = true, Weekend = true,
        Start = DateTime.Now.AddHours(-2).ToString("HH:mm"), End = DateTime.Now.AddHours(2).ToString("HH:mm"),
    });

    [Fact]
    public async Task Scheduled_backup_waits_for_the_end_of_working_hours_and_is_shown_as_deferred()
    {
        using var s = new Sandbox();
        WorkNow();
        var job = new Job { Name = "Gece", Mode = "archive", Sources = new() { s.Tree("V") }, Formats = new() { "zip" }, Targets = new() { "gdrive" }, Schedule = new Schedule { Type = "daily", Time = "01:00" } };
        Db.Save(job);

        Assert.Equal("deferred", (await BackupRunner.RunAsync(job.Id, null, default)).Status);
        Assert.Equal("deferred", (await BackupRunner.RunAsync(job.Id, null, default)).Status);
        // Çalışma kaydı açılmaz (açılsaydı "kaçırılmış" sayılmazdı), ama erteleme görünür ve bir kez yazılır.
        Assert.Empty(Db.RunsOf("job", job.Id));
        Assert.NotNull(WorkHours.DeferredUntil(job, DateTime.Now));
        var problem = Assert.Single(Problems.List(0, true), p => p.Item == WorkHours.Item);
        Assert.Equal(Problems.Warning, problem.Level);
        Assert.Contains("ertelendi", problem.Message);
        Assert.Equal(Problems.GoSettings, Problems.Advice(problem.Message).Go);

        // Mesai sürerken başlatılmaz, bitince sıradadır.
        Assert.Empty(WorkHours.Ready(DateTime.Now));
        Assert.Equal(job.Id, Assert.Single(WorkHours.Ready(DateTime.Now.AddHours(5))).Id);

        WorkHours.Save(new WorkHoursSettings());
        Assert.Equal("success", (await BackupRunner.RunAsync(job.Id, null, default)).Status);
        Assert.Null(WorkHours.DeferredUntil(job, DateTime.Now));
        Assert.Empty(WorkHours.Ready(DateTime.Now));
        Assert.DoesNotContain(Problems.List(0, true), p => p.Item == WorkHours.Item);
    }

    /// <summary>Gerçek koruma görevi: mesaide ertelenen işi başlatmaz, mesai bitince başlatır.</summary>
    [Fact]
    public async Task Guard_task_starts_the_deferred_backup_only_after_working_hours()
    {
        using var s = new Sandbox();
        WorkNow();
        Db.SetSetting("guard_enabled", "0");
        // Zamanlaması haftalık ve uzak: işi yalnızca erteleme kaydı başlatabilir.
        var job = new Job { Name = "Ertelenen", Mode = "archive", Sources = new() { s.Tree("V") }, Formats = new() { "zip" }, Targets = new() { "gdrive" }, Schedule = new Schedule { Type = "weekly", Days = DateTime.Now.AddDays(-1).DayOfWeek.ToString(), Time = "01:00" } };
        Db.Save(job);
        Assert.True(WorkHours.TryDefer(job, DateTime.Now));
        async Task Guard()
        {
            var psi = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Backup360.exe"), "--run-guard") { UseShellExecute = false, CreateNoWindow = true };
            psi.Environment["BACKUP360_DATA"] = Path.Combine(s.Root, "data");
            using var p = Process.Start(psi)!;
            await p.WaitForExitAsync();
        }
        await Guard();
        await Task.Delay(1500);
        Assert.Empty(Db.RunsOf("job", job.Id));
        Assert.True(WorkHours.IsDeferred(job.Id));

        WorkHours.Save(new WorkHoursSettings { Enabled = true, Weekend = true, Start = DateTime.Now.AddHours(-3).ToString("HH:mm"), End = DateTime.Now.AddMinutes(-1).ToString("HH:mm") });
        await Guard();
        for (var i = 0; i < 100 && Db.LastRun("job", job.Id)?.Status is null or "running"; i++) await Task.Delay(200);
        Assert.Equal("success", Db.LastRun("job", job.Id)!.Status);
        Assert.False(WorkHours.IsDeferred(job.Id));
        Assert.Contains("mesai bitince ertelenen yedeği başlatma", RunSteps.ReadText(Db.LastRun("job", job.Id)!.Id));   // süreç günlüğü hâlâ açık tutuyor olabilir
        await Task.Delay(1000);   // çalışma klasörü kapanırken süreç bitsin
    }

    [Fact]
    public async Task Manual_start_is_questioned_but_not_blocked_and_log_backups_are_never_deferred()
    {
        using var s = new Sandbox();
        WorkNow();
        var job = new Job { Name = "Elle", Mode = "archive", Sources = new() { s.Tree("V") }, Formats = new() { "zip" }, Targets = new() { "gdrive" } };
        Db.Save(job);
        Assert.Contains("Mesai saatindesiniz", WorkHours.ManualWarning(new[] { job }, DateTime.Now));
        Environment.SetEnvironmentVariable(RunLog.TriggerVariable, "kullanici");
        try { Assert.Equal("success", (await BackupRunner.RunAsync(job.Id, null, default)).Status); }
        finally { Environment.SetEnvironmentVariable(RunLog.TriggerVariable, null); }

        var log = new Job { Name = "Log", Mode = "database", DbEngine = "mssql", DbType = "log" };
        Assert.False(WorkHours.TryDefer(log, DateTime.Now));
        Assert.Null(WorkHours.ManualWarning(new[] { log }, DateTime.Now));
        foreach (var type in new[] { "full", "diff" })
            Assert.NotNull(WorkHours.Blocks(new Job { Mode = "database", DbEngine = "mssql", DbType = type }, DateTime.Now));
    }
}
