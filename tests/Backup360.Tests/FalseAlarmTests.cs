using Backup360.Core;
using Xunit;

namespace Backup360.Tests;

/// <summary>Sunucuda görülen yanlış alarmlar: başarılı gecenin ardından "Yedek gecikti" ve yedek sürerken "yer yetersiz".</summary>
public class FalseAlarmTests
{
    private const long Gb = 1L << 30;

    [Fact]
    public void Two_hour_alert_on_a_daily_job_does_not_fire_after_a_good_night()
    {
        var daily = new Job { AlertHours = 2, Schedule = new Schedule { Type = "daily", Time = "01:00" } };
        Assert.Equal(TimeSpan.FromHours(30), Freshness.Limit(daily));
        daily.AlertHours = 36;
        Assert.Equal(TimeSpan.FromHours(36), Freshness.Limit(daily));
        var logs = new Job { AlertHours = 2, Schedule = new Schedule { Type = "minutes", Interval = 15 } };
        Assert.Equal(TimeSpan.FromHours(2), Freshness.Limit(logs));
        Assert.Equal(TimeSpan.FromHours(2), Freshness.Limit(new Job { AlertHours = 2 }));
    }

    /// <summary>Gece işi: 27 veritabanı, gecede 79 GB, en büyük iki dosya 54 ve 20 GB, 4 gün saklanıyor.</summary>
    private static Job Night(Sandbox s, string temp, int newest = 1, long perNight = 0)
    {
        TargetStore.Save(new TargetDefinition { Name = "yedekdisk", Type = "alias", Auth = "none", Path = s.Cloud2 });
        WorkFolder.Save(temp, 1);
        var job = new Job
        {
            Name = "Gece", Mode = "database", DbEngine = "mssql", DbType = "full", Targets = new() { "yedekdisk" }, KeepDays = 4, Keep = 0,
            Schedule = new Schedule { Type = "daily", Time = "01:00" },
        };
        Db.Save(job);
        var sizes = new long[] { 54, 20 }.Select(x => x * Gb).Concat(Enumerable.Repeat(5L * Gb / 25, 25)).ToList();
        var total = (double)sizes.Sum();
        if (perNight > 0) sizes = sizes.Select(x => (long)(x / total * perNight)).ToList();
        for (var day = newest + 3; day >= newest; day--)
        {
            var at = DateTime.Today.AddDays(-day).AddHours(1).ToString("yyyy-MM-dd HH:mm:ss");
            var id = Db.StartRun("job", job.Id, job.Name);
            Db.FinishRun(id, "success", "", sizes.Sum());
            Db.Exec("UPDATE runs SET started=$s WHERE id=$i", ("$s", at), ("$i", id));
            for (var i = 0; i < sizes.Count; i++)
            {
                var path = $"{DateTime.Today.AddDays(-day):yyyy-MM-dd}/DB{i}_FULL.bak.7z";
                Db.RecordBackup("yedekdisk", "Backup360/Gece", path, job.Id, job.Name, sizes[i], "");
                Db.Exec("UPDATE backup_files SET created=$c WHERE path=$p", ("$c", at), ("$p", path));
            }
        }
        return job;
    }

    [Fact]
    public void Night_job_with_retention_needs_no_alarm_for_the_same_free_space_as_on_the_server()
    {
        using var s = new Sandbox();
        var temp = Directory.CreateDirectory(Path.Combine(s.Root, "gecici")).FullName;
        var job = Night(s, temp);
        Assert.Equal((54L + 20) * Gb * 11 / 10, DiskSpace.WorkNeed(job));
        (string, long, long)? Disk(string p) => p.StartsWith(s.Cloud2, StringComparison.OrdinalIgnoreCase) ? ("Y:\\", 123 * Gb, 500 * Gb) : ("C:\\", 105 * Gb, 476 * Gb);
        Assert.Empty(DiskSpace.Check(Db.Jobs(), Disk));

        // Geçici diskte gerçekten yer yoksa yine söylenir.
        (string, long, long)? Small(string p) => p.StartsWith(s.Cloud2, StringComparison.OrdinalIgnoreCase) ? ("Y:\\", 123 * Gb, 500 * Gb) : ("C:\\", 60 * Gb, 476 * Gb);
        var c = Assert.Single(DiskSpace.Check(Db.Jobs(), Small));
        Assert.Equal(("C:\\", Problems.Error), (c.Root, c.Level));

        // 10 GB boş olsa da sığar: süresi dolan en eski gece yeni yedekten önce silinir (yalnızca "dolmak üzere" uyarısı).
        (string, long, long)? Tight(string p) => p.StartsWith(s.Cloud2, StringComparison.OrdinalIgnoreCase) ? ("Y:\\", 10 * Gb, 400 * Gb) : ("C:\\", 105 * Gb, 476 * Gb);
        Assert.Equal(Problems.Warning, Assert.Single(DiskSpace.Check(Db.Jobs(), Tight)).Level);
        // Saklama süresi uzatılınca silinecek yedek kalmaz: yeni yedek sığmıyor, hata.
        job.KeepDays = 6;
        Db.Save(job);
        (string, long, long)? Full(string p) => p.StartsWith(s.Cloud2, StringComparison.OrdinalIgnoreCase) ? ("Y:\\", 10 * Gb, 400 * Gb) : ("C:\\", 105 * Gb, 476 * Gb);
        var y = Assert.Single(DiskSpace.Check(Db.Jobs(), Full), i => i.Root == "Y:\\");
        Assert.Equal(Problems.Error, y.Level);
        Assert.Contains("eski yedekler silindikten sonra da", y.Message);
    }

    /// <summary>
    /// Sunucudaki durum (21.12 sabahı): bu gecenin yedeği alınmış, 18–21.12 arası dört gece duruyor, gecede yaklaşık
    /// 92 GB, Y:\ 500 GB ve 81,4 GB boş. Bu gece 18.12 yeni yedekten önce silinir; yer yeter, hata çıkmaz.
    /// Önceden 18.12 yeni yedek yazıldıktan sonra siliniyor sayılıyor, "eski yedekler silindikten sonra da yer yetmiyor" deniyordu.
    /// </summary>
    [Fact]
    public void Server_disk_after_tonights_run_is_not_reported_full_when_the_oldest_night_expires_first()
    {
        using var s = new Sandbox();
        var temp = Directory.CreateDirectory(Path.Combine(s.Root, "gecici")).FullName;
        Night(s, temp, newest: 0, perNight: 92 * Gb);
        (string, long, long)? Disk(string p) => p.StartsWith(s.Cloud2, StringComparison.OrdinalIgnoreCase) ? ("Y:\\", 81 * Gb + 400L * (1 << 20), 500 * Gb) : ("C:\\", 105 * Gb, 476 * Gb);
        Assert.DoesNotContain(DiskSpace.Check(Db.Jobs(), Disk), i => i.Level == Problems.Error);
        var f = Assert.Single(DiskSpace.Forecast(Db.Jobs().Single(), Disk));
        Assert.True(f.DaysLeft == null, DiskSpace.Describe(f));

        // Gerçekten yer yoksa (ör. 1,7 GB boş ve aynı diskte 90 GB başka dosya) yine hata verilir.
        (string, long, long)? Full(string p) => p.StartsWith(s.Cloud2, StringComparison.OrdinalIgnoreCase) ? ("Y:\\", 1 * Gb, 500 * Gb) : ("C:\\", 105 * Gb, 476 * Gb);
        var job = Db.Jobs().Single();
        job.KeepDays = 5;
        Db.Save(job);
        Assert.Contains(DiskSpace.Check(Db.Jobs(), Full), i => i.Root == "Y:\\" && i.Level == Problems.Error);
    }

    /// <summary>
    /// Diske yalnızca üç gece sığıyor, saklama dört gün ve "yer kalmazsa en eskileri sil" açık: yedek her gece alınır.
    /// Önceden her gün "yer yetersiz" hatası çıkıyordu; şimdi tek uyarı, diski neyin doldurduğu rakamla yazılır.
    /// </summary>
    [Fact]
    public void Disk_that_makes_room_by_deleting_the_oldest_is_a_warning_with_figures_not_a_daily_error()
    {
        using var s = new Sandbox();
        var temp = Directory.CreateDirectory(Path.Combine(s.Root, "gecici")).FullName;
        var job = Night(s, temp, newest: 0, perNight: 92 * Gb);
        Db.Exec("DELETE FROM backup_files WHERE created<$d", ("$d", DateTime.Today.AddDays(-2).ToString("yyyy-MM-dd")));   // üç gece kaldı
        (string, long, long)? Disk(string p) => p.StartsWith(s.Cloud2, StringComparison.OrdinalIgnoreCase) ? ("Y:\\", 81 * Gb, 500 * Gb) : ("C:\\", 105 * Gb, 476 * Gb);

        var closed = Assert.Single(DiskSpace.Check(Db.Jobs(), Disk));
        Assert.Equal(Problems.Error, closed.Level);   // kutu kapalı: süresi dolmamış yedek silinmez, gerçekten sığmaz
        Assert.Contains("bu işin 3 günlük yedeği", closed.Message);

        job.DeleteOldestWhenFull = true;
        Db.Save(job);
        var open = Assert.Single(DiskSpace.Check(Db.Jobs(), Disk));
        Assert.Equal(Problems.Warning, open.Level);
        Assert.Contains("Yedek yine alınır", open.Message);
        Assert.Contains("başka dosyalar", open.Message);
        Assert.Contains("Diske 3 günlük yedek sığıyor", open.Message);
    }

    /// <summary>
    /// Sunucudaki durum (29.12): dört gece duruyor, gecede yaklaşık 95 GB, 500 GB diskte 48,8 GB boş. Uyarı yalnızca "dolmak
    /// üzere" diyordu; sıradaki yedeğin sığdığını ve yeri neyin doldurduğunu da yazar. Açık kayıttaki rakamlar güncel kalır.
    /// </summary>
    [Fact]
    public void Low_disk_warning_says_that_the_next_backup_fits_and_what_fills_the_disk()
    {
        using var s = new Sandbox();
        var temp = Directory.CreateDirectory(Path.Combine(s.Root, "gecici")).FullName;
        Night(s, temp, newest: 0, perNight: 95 * Gb);
        var free = 48 * Gb + 820L * (1 << 20);
        (string, long, long)? Disk(string p) => p.StartsWith(s.Cloud2, StringComparison.OrdinalIgnoreCase) ? ("Y:\\", free, 500 * Gb) : ("C:\\", 105 * Gb, 476 * Gb);

        var issue = Assert.Single(DiskSpace.Raise(Db.Jobs(), Disk, _ => false).New);
        Assert.Equal(Problems.Warning, issue.Level);
        Assert.StartsWith("Y:\\ diski dolmak üzere (Gece): boş 48,8 GB (%9,7).", issue.Message);
        Assert.Contains("Sıradaki yedek sığar", issue.Message);
        Assert.Contains("bu işin 4 günlük yedeği 380,0 GB", issue.Message);
        Assert.Contains("başka dosyalar 71,2 GB", issue.Message);
        Assert.Contains("günde yaklaşık 95,0 GB", issue.Message);

        free = 45 * Gb;
        Assert.Empty(DiskSpace.Raise(Db.Jobs(), Disk, _ => false).New);   // yeniden bildirilmez
        Assert.Contains("boş 45,0 GB", Assert.Single(Problems.List(0, true)).Message);
    }

    /// <summary>Günde bir çalışan iş bir gün iki kez çalıştırılınca gecelik tahmin şişmez.</summary>
    [Fact]
    public void Extra_manual_run_does_not_inflate_the_nightly_estimate()
    {
        using var s = new Sandbox();
        var temp = Directory.CreateDirectory(Path.Combine(s.Root, "gecici")).FullName;
        var job = Night(s, temp, newest: 0, perNight: 92 * Gb);
        var before = DiskOutlook.StreamOf(job, "yedekdisk", 400 * Gb)!.PerDay;
        var id = Db.StartRun("job", job.Id, job.Name);
        Db.FinishRun(id, "success", "", 90 * Gb);
        Assert.Equal(before, DiskOutlook.StreamOf(job, "yedekdisk", 400 * Gb)!.PerDay);
    }

    [Fact]
    public void Disk_used_by_a_running_backup_is_neither_raised_nor_cleared()
    {
        using var s = new Sandbox();
        var temp = Directory.CreateDirectory(Path.Combine(s.Root, "gecici")).FullName;
        var job = Night(s, temp);
        long cFree = 30 * Gb;
        (string, long, long)? Disk(string p) => p.StartsWith(s.Cloud2, StringComparison.OrdinalIgnoreCase) ? ("Y:\\", 123 * Gb, 500 * Gb) : ("C:\\", cFree, 476 * Gb);

        Assert.Empty(DiskSpace.Raise(Db.Jobs(), Disk, _ => true).All);
        Assert.DoesNotContain(Problems.List(0, true), p => p.Kind == DiskSpace.Kind);
        Assert.Single(DiskSpace.Raise(Db.Jobs(), Disk, _ => false).New);
        cFree = 200 * Gb;
        DiskSpace.Raise(Db.Jobs(), Disk, _ => true);
        Assert.Single(Problems.List(0, true), p => p.Kind == DiskSpace.Kind);   // yedek sürerken kapanmaz da
        DiskSpace.Raise(Db.Jobs(), Disk, _ => false);
        Assert.DoesNotContain(Problems.List(0, true), p => p.Kind == DiskSpace.Kind);

        using (RunGate.TryEnter($"job-{job.Id}")) Assert.True(DiskSpace.Running(job));
        Assert.False(DiskSpace.Running(job));
    }
}
