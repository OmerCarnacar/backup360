using System.Globalization;
using Backup360.Core;
using Xunit;

namespace Backup360.Tests;

/// <summary>Tam + fark yedeği: alma, saklama ve geri yükleme.</summary>
public class DifferentialTests
{
    private static string[] Rel(string dir) =>
        Directory.Exists(dir) ? Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(dir, f).Replace('\\', '/')).OrderBy(f => f, StringComparer.Ordinal).ToArray() : Array.Empty<string>();

    private static Job DailyJob(Sandbox s, string root, string local) =>
        new()
        {
            Name = "Gunluk", Mode = "dated", UseDateFolder = false, DatedOutput = "archive", OnlyChanged = true,
            Sources = new() { root }, Formats = new() { "zip" }, Targets = new() { local }, RemoteFolder = "Yedek",
            Keep = 0, Differential = true, FullEveryDays = 7,
        };

    [Fact]
    public async Task Full_then_differential_backup_restores_the_latest_state_exactly()
    {
        using var s = new Sandbox();
        var local = Path.Combine(s.Root, "Yerel");
        var root = Path.Combine(s.Root, "Projeler");
        var p1 = Directory.CreateDirectory(Path.Combine(root, "P1", "src")).FullName;
        File.WriteAllText(Path.Combine(p1, "a.txt"), "ilk");
        File.WriteAllText(Path.Combine(p1, "silinecek.txt"), "gidecek");
        File.WriteAllBytes(Path.Combine(p1, "buyuk.bin"), new byte[300_000]);
        Directory.CreateDirectory(Path.Combine(root, "P1", "eski-klasor"));
        File.WriteAllText(Path.Combine(root, "P1", "eski-klasor", "x.txt"), "x");
        Directory.CreateDirectory(Path.Combine(root, "P2"));
        File.WriteAllText(Path.Combine(root, "P2", "b.txt"), "dokunulmadı");
        var job = DailyJob(s, root, local);
        Db.Save(job);

        Assert.Equal("success", (await BackupRunner.RunAsync(job.Id, null, default)).Status);
        var fulls = Rel(local);
        Assert.Equal(2, fulls.Length);
        Assert.All(fulls, f => Assert.DoesNotContain("_FARK-", f));

        // P1 değişir: bir dosya düzenlenir, biri eklenir, biri ve bir klasör silinir, boş bir klasör eklenir.
        await Task.Delay(1100);
        File.WriteAllText(Path.Combine(p1, "a.txt"), "değişti, daha uzun");
        File.WriteAllText(Path.Combine(p1, "yeni.txt"), "yeni dosya");
        File.Delete(Path.Combine(p1, "silinecek.txt"));
        Directory.Delete(Path.Combine(root, "P1", "eski-klasor"), true);
        Directory.CreateDirectory(Path.Combine(root, "P1", "bos"));
        var lines = new List<string>();
        Assert.Equal("success", (await BackupRunner.RunAsync(job.Id, l => { lock (lines) lines.Add(l); }, default)).Status);
        var diff = Assert.Single(Rel(local).Except(fulls));
        Assert.Matches(@"/P1_FARK-\d{8}-\d{6}_\d{8}-\d{6}\.zip$", diff);
        Assert.Contains(lines, l => l.Contains("fark yedeği") && l.Contains("2 yeni/değişen") && l.Contains("3 silinen"));
        // Fark yalnızca değişenleri taşır: 300 KB'lık değişmeyen dosya içinde yok.
        Assert.True(new FileInfo(Path.Combine(local, diff)).Length < 100_000);

        var points = await RestoreCatalog.ListAsync(job, default);
        var point = points.Single(p => p.IsDiff);
        Assert.Equal("P1", point.Item);
        var dest = await RestoreEngine.RestoreFilesAsync(point, Directory.CreateDirectory(Path.Combine(s.Root, "don")).FullName, _ => { }, null, default);
        Assert.Equal(Sandbox.Hashes(Path.Combine(root, "P1")), Sandbox.Hashes(Path.Combine(dest, "P1")));
        Assert.True(Directory.Exists(Path.Combine(dest, "P1", "bos")));
        Assert.False(Directory.Exists(Path.Combine(dest, "P1", "eski-klasor")));
        Assert.False(File.Exists(Path.Combine(dest, Differential.MarkerFile)));

        // Tam yedeğin kendisi de tek başına geri yüklenir ve ilk hâli verir.
        var full = points.Single(p => !p.IsDiff && p.Item == "P1");
        var first = await RestoreEngine.RestoreFilesAsync(full, Directory.CreateDirectory(Path.Combine(s.Root, "ilk")).FullName, _ => { }, null, default);
        Assert.Equal("ilk", File.ReadAllText(Path.Combine(first, "P1", "src", "a.txt")));
        Assert.True(File.Exists(Path.Combine(first, "P1", "src", "silinecek.txt")));
    }

    [Fact]
    public async Task New_full_backup_is_taken_when_due_or_when_the_base_is_gone()
    {
        using var s = new Sandbox();
        var local = Path.Combine(s.Root, "Yerel");
        var root = Path.Combine(s.Root, "Projeler");
        Directory.CreateDirectory(Path.Combine(root, "P1"));
        var file = Path.Combine(root, "P1", "a.txt");
        File.WriteAllText(file, "1");
        var job = DailyJob(s, root, local);
        Db.Save(job);
        async Task<string> NextAsync(string content)
        {
            var before = Rel(local);
            await Task.Delay(1100);
            File.WriteAllText(file, content);
            Assert.Equal("success", (await BackupRunner.RunAsync(job.Id, null, default)).Status);
            return Path.GetFileName(Assert.Single(Rel(local).Except(before)));
        }

        Assert.DoesNotContain("_FARK-", await NextAsync("1"));
        Assert.Contains("_FARK-", await NextAsync("22"));

        // Tam yedeğin üzerinden 7 gün geçti: yeni tam yedek.
        var snapshot = Differential.Load(job.Id, "P1")!;
        Differential.Save(job.Id, "P1", snapshot with { Created = DateTime.Now.AddDays(-7) });
        var full = await NextAsync("333");
        Assert.DoesNotContain("_FARK-", full);
        Assert.Contains("_FARK-", await NextAsync("4444"));

        // Dayanılacak tam yedek silinmişse fark alınmaz, yeniden tam yedek alınır.
        File.Delete(Directory.GetFiles(local, full, SearchOption.AllDirectories).Single());
        Assert.DoesNotContain("_FARK-", await NextAsync("55555"));
    }

    /// <summary>Tam, fark ve log işleri aynı klasöre yazar; her işin saklama kuralı yalnızca kendi türüne dokunur.</summary>
    [Fact]
    public async Task Sql_jobs_sharing_a_folder_only_expire_their_own_backup_type()
    {
        using var s = new Sandbox();
        var root = Directory.CreateDirectory(Path.Combine(s.Cloud1, "plan")).FullName;
        string Stamp(int hoursAgo) => DateTime.Now.AddHours(-hoursAgo).ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string Put(string name) { var p = Path.Combine(root, name); File.WriteAllText(p, "x"); return p; }
        var full3 = Put($"ERP_FULL_{Stamp(72)}.7z");
        var full2 = Put($"ERP_FULL_{Stamp(48)}.7z");
        var full1 = Put($"ERP_FULL_{Stamp(24)}.7z");
        var diff = Put($"ERP_DIFF_{Stamp(12)}.7z");
        // Loglar en yeni tam yedekten önce: en yeni tam yedekten sonrakiler sayı kuralıyla da silinmez (ayrı testte).
        var logs = Enumerable.Range(1, 5).Select(h => Put($"ERP_LOG_{Stamp(h + 29)}.7z")).ToList();

        var fullJob = new Job { Name = "Gece", Mode = "database", DbEngine = "mssql", DbType = "full" };
        var logJob = new Job { Name = "Gece Log", FolderName = "Gece", Mode = "database", DbEngine = "mssql", DbType = "log", RemoteFolder = "Yedek" };
        Assert.Equal(("_FULL", "_LOG"), (BackupRunner.RetentionSuffix(fullJob), BackupRunner.RetentionSuffix(logJob)));
        Assert.Null(BackupRunner.RetentionSuffix(new Job { Mode = "dated" }));
        Assert.Equal("Yedek/Gece", Cloud.JobFolder(logJob));   // log işi tam yedek işinin klasörüne yazar

        // Tam yedek işi: son 2 tam yedek. Fark ve log yedeklerine dokunmaz.
        Assert.Equal(1, await Cloud.ApplyRetentionAsync("gdrive", "plan", "7z", 2, 0, null, default, false, "_FULL"));
        Assert.False(File.Exists(full3));
        Assert.True(File.Exists(full2) && File.Exists(full1) && File.Exists(diff));
        Assert.All(logs, l => Assert.True(File.Exists(l)));

        // Log işi: son 3 log. Tam ve fark yedeklerine dokunmaz.
        Assert.Equal(2, await Cloud.ApplyRetentionAsync("gdrive", "plan", "7z", 3, 0, null, default, false, "_LOG"));
        Assert.Equal(3, logs.Count(File.Exists));
        Assert.True(File.Exists(full2) && File.Exists(full1) && File.Exists(diff));
    }

    [Fact]
    public async Task Full_target_frees_room_by_deleting_oldest_backups_but_keeps_newest_of_each_item()
    {
        using var s = new Sandbox();
        var root = Path.Combine(s.Cloud1, "gunluk");
        string Stamp(int daysAgo) => DateTime.Today.AddDays(-daysAgo).AddHours(1).ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string Put(string name, string? folder = null)
        {
            var dir = Directory.CreateDirectory(folder == null ? root : Path.Combine(root, folder)).FullName;
            var path = Path.Combine(dir, name);
            File.WriteAllText(path, new string('x', 1000));
            return path;
        }
        long Used() => Directory.GetFiles(root, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);

        var day = DateTime.Today.AddDays(-4).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var erp4 = Put($"ERP_FULL_{Stamp(4)}.7z", day);        // tarih klasöründeki yedek
        var erp3 = Put($"ERP_FULL_{Stamp(3)}.7z");
        var erp1 = Put($"ERP_FULL_{Stamp(1)}.7z");
        var crm2 = Put($"CRM_FULL_{Stamp(2)}.7z");            // tek yedek: silinmez
        var a5 = Put($"A_{Stamp(5)}.zip");                    // en eski zincir: tam
        var a5diff = Put($"A_FARK-{Stamp(5)}_{Stamp(4)}.zip"); // ona dayanan fark, tamdan önce silinir
        var a0 = Put($"A_{Stamp(0)}.zip");
        var note = Put("notlar.txt");                         // Backup360 dosyası değil: dokunulmaz

        // Disk: şu an 500 bayt (+pay) boş; silinen her dosya 1000 bayt açar.
        var capacity = Used() + Cloud.RoomMargin + 500;
        long? Free() => capacity - Used();

        // Kutu kapalı iş: yalnızca kendi türünde ve süresi bugün dolan yedek silinir; daha yenisine ve başka işe dokunulmaz.
        var due = Put($"MUH_FULL_{Stamp(4)}.7z");
        var dueNew = Put($"MUH_FULL_{Stamp(3)}.7z");
        var last = Put($"MUH_FULL_{Stamp(1)}.7z");
        Assert.Equal(1, await Cloud.MakeRoomAsync("gdrive", "gunluk", 1_000_000, null, default, () => 0, 4, "_FULL") - 1);   // erp4 de dolmuştu
        Assert.False(File.Exists(due) || File.Exists(erp4));
        Assert.True(File.Exists(dueNew) && File.Exists(last) && File.Exists(erp3) && File.Exists(a5) && File.Exists(a5diff));
        File.Delete(dueNew);
        File.Delete(last);
        Put($"ERP_FULL_{Stamp(4)}.7z", day);

        // Yer yetiyorsa hiçbir şey silinmez.
        Assert.Equal(0, await Cloud.MakeRoomAsync("gdrive", "gunluk", 400, null, default, Free));
        Assert.Equal(8, Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length);

        // 2500 bayt gerek: iki dosya yeter; en eski zincirin önce farkı, sonra tamı silinir.
        var lines = new List<string>();
        Assert.Equal(2, await Cloud.MakeRoomAsync("gdrive", "gunluk", 2500, lines.Add, default, Free));
        Assert.False(File.Exists(a5diff));
        Assert.False(File.Exists(a5));
        Assert.True(File.Exists(erp4) && File.Exists(erp3));
        Assert.True(lines[0].Contains("yer açmak için en eski yedek silindi") && lines[0].Contains("A_FARK-"), string.Join("\n", lines));

        // Çok büyük ihtiyaç: silinebilenlerin hepsi gider, her öğenin en yenisi ve yabancı dosya kalır; uyarı yazılır.
        lines.Clear();
        Assert.Equal(2, await Cloud.MakeRoomAsync("gdrive", "gunluk", 1_000_000, lines.Add, default, Free));
        Assert.False(File.Exists(erp4) || File.Exists(erp3));
        Assert.False(Directory.Exists(Path.Combine(root, day)));   // boşalan klasör kaldırılır
        Assert.True(File.Exists(erp1) && File.Exists(crm2) && File.Exists(a0) && File.Exists(note));
        Assert.Contains(lines, l => l.Contains("uyarı") && l.Contains("yer yetmiyor"));

        // Boş alan ölçülemiyorsa ve bulut hedefinde hiçbir şey silinmez.
        Assert.Equal(0, await Cloud.MakeRoomAsync("gdrive", "gunluk", 1_000_000, null, default, () => null));
    }

    /// <summary>
    /// Tam yedek işi günlerce başarısız olur, log işi 4 gün saklar. Önceden süresi geçen loglar siliniyor, elde kalan
    /// tek tam yedekten ileri gidilemiyordu; yer açarken de bu loglar siliniyordu. Şimdi en yeni tam yedekten sonraki
    /// loglar korunur; yeni tam yedek alınınca eskileri yine silinir.
    /// </summary>
    [Fact]
    public async Task Logs_after_the_newest_full_backup_are_kept_by_retention_and_when_making_room()
    {
        using var s = new Sandbox();
        var root = Path.Combine(s.Cloud1, "gece");
        string Stamp(int daysAgo, int hour) => DateTime.Today.AddDays(-daysAgo).AddHours(hour).ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string Put(string name)
        {
            var path = Path.Combine(Directory.CreateDirectory(root).FullName, name);
            File.WriteAllText(path, new string('x', 1000));
            return path;
        }
        var olderFull = Put($"ERP_FULL_{Stamp(8, 1)}.7z");
        var full = Put($"ERP_FULL_{Stamp(6, 1)}.7z");                  // son başarılı tam yedek: 6 gün önce
        var beforeFull = Put($"ERP_LOG_{Stamp(7, 2)}.7z");             // ondan önceki log: gerekmez
        var logs = Enumerable.Range(0, 7).Select(d => Put($"ERP_LOG_{Stamp(6 - d, 2)}.7z")).ToList();   // 6 gün önceden bugüne

        // Saklama: 4 günden eski loglar en yeni tam yedekten sonraysa silinmez; öncesindeki silinir.
        var lines = new List<string>();
        Assert.Equal(1, await Cloud.ApplyRetentionAsync("gdrive", "gece", "7z", 0, 4, lines.Add, default, itemSuffix: "_LOG"));
        Assert.False(File.Exists(beforeFull));
        Assert.All(logs, l => Assert.True(File.Exists(l), l));
        Assert.Contains(lines, l => l.Contains("log yedeği silinmedi"));
        // Saklama açıklaması aynı kararı gösterir.
        var names = Directory.GetFiles(root).Select(Path.GetFileName).ToList();
        Assert.Empty(Cloud.Expired(names!, "7z", 0, 4, DateTime.Now, false, "_LOG", Cloud.NewestFulls(names!)));
        Assert.Equal(3, Cloud.Expired(names!, "7z", 0, 4, DateTime.Now, false, "_LOG").Count);   // koruma olmadan 6, 5 ve 4 gün öncekiler silinirdi

        // Yer açma: en yeni tam yedekten sonraki loglar ve en yeni tam yedek kalır; eski tam yedek gider.
        long Used() => Directory.GetFiles(root).Sum(f => new FileInfo(f).Length);
        var capacity = Used() + Cloud.RoomMargin;
        Assert.Equal(1, await Cloud.MakeRoomAsync("gdrive", "gece", 1_000_000, null, default, () => capacity - Used()));
        Assert.False(File.Exists(olderFull));
        Assert.True(File.Exists(full));
        Assert.All(logs, l => Assert.True(File.Exists(l), l));

        // Yeni tam yedek alındı: artık ondan önceki eski loglar silinebilir.
        Put($"ERP_FULL_{Stamp(1, 1)}.7z");
        // 6, 5 ve 4 gün önceki loglar 4 günü doldurdu ve yeni tam yedekten önce; 3 gün öncesi kalır.
        Assert.Equal(3, await Cloud.ApplyRetentionAsync("gdrive", "gece", "7z", 0, 4, null, default, itemSuffix: "_LOG"));
        Assert.False(File.Exists(logs[0]) || File.Exists(logs[1]) || File.Exists(logs[2]));
        Assert.True(File.Exists(logs[3]));
    }

    [Fact]
    public async Task Retention_never_deletes_a_full_backup_while_a_differential_depends_on_it()
    {
        using var s = new Sandbox();
        var root = Path.Combine(s.Cloud1, "gunluk");
        string Stamp(int daysAgo, int hour = 16) => DateTime.Today.AddDays(-daysAgo).AddHours(hour).ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        void Put(string name)
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, name), name);
        }

        var oldFull = Stamp(10);
        var newFull = Stamp(3);
        Put($"A_{oldFull}.zip");
        Put($"A_FARK-{oldFull}_{Stamp(9)}.zip");
        Put($"A_FARK-{oldFull}_{Stamp(2)}.zip");   // eski tam yedeğe dayanan, saklanacak fark
        Put($"A_{newFull}.zip");
        Put($"A_FARK-{newFull}_{Stamp(1)}.zip");

        // 5 günden eskiler silinir: eski fark gider, eski tam yedek ona dayanan yeni fark yüzünden kalır.
        var lines = new List<string>();
        Assert.Equal(1, await Cloud.ApplyRetentionAsync("gdrive", "gunluk", "zip", 0, 5, lines.Add, default));
        Assert.False(File.Exists(Path.Combine(root, $"A_FARK-{oldFull}_{Stamp(9)}.zip")));
        // Günlükte silinen dosyanın iş klasörüyle birlikte tam yolu yazar.
        Assert.Contains(lines, l => l.Contains($"gdrive:gunluk/A_FARK-{oldFull}_{Stamp(9)}.zip"));
        Assert.True(File.Exists(Path.Combine(root, $"A_{oldFull}.zip")));

        // Ona dayanan son fark da silinince eski tam yedek de gider.
        File.Delete(Path.Combine(root, $"A_FARK-{oldFull}_{Stamp(2)}.zip"));
        Assert.Equal(1, await Cloud.ApplyRetentionAsync("gdrive", "gunluk", "zip", 0, 5, null, default));
        Assert.False(File.Exists(Path.Combine(root, $"A_{oldFull}.zip")));

        // Aynı gün sabah tam, akşam fark: "aynı günde tek yedek" tam yedeği silmez.
        var morning = Stamp(0, 8);
        Put($"B_{morning}.zip");
        Put($"B_FARK-{morning}_{Stamp(0, 16)}.zip");
        await Cloud.ApplyRetentionAsync("gdrive", "gunluk", "zip", 0, 0, null, default, onePerDay: true);
        Assert.True(File.Exists(Path.Combine(root, $"B_{morning}.zip")));
        Assert.True(File.Exists(Path.Combine(root, $"B_FARK-{morning}_{Stamp(0, 16)}.zip")));
    }

    [Fact]
    public void Differential_names_and_restore_paths_are_safe()
    {
        Assert.Equal(("Proje_X", "20261118-160000"), Differential.Split("Proje_X_FARK-20261118-160000"));
        Assert.Equal(("Proje_X", (string?)null), Differential.Split("Proje_X"));

        using var s = new Sandbox();
        var diff = Directory.CreateDirectory(Path.Combine(s.Root, "fark")).FullName;
        var dest = Directory.CreateDirectory(Path.Combine(s.Root, "hedef")).FullName;
        var outside = Path.Combine(s.Root, "disarida.txt");
        File.WriteAllText(outside, "dokunulmamalı");
        File.WriteAllLines(Path.Combine(diff, Differential.MarkerFile), new[] { "tam=20261118-160000", "silinen=../disarida.txt", @"silinen=..\disarida.txt" });
        Differential.Apply(diff, dest);
        Assert.True(File.Exists(outside));
    }

    [Fact]
    public async Task No_empty_differential_is_made_when_nothing_really_changed()
    {
        using var s = new Sandbox();
        var local = Path.Combine(s.Root, "Yerel");
        var root = Path.Combine(s.Root, "Projeler");
        Directory.CreateDirectory(Path.Combine(root, "P1"));
        File.WriteAllText(Path.Combine(root, "P1", "a.txt"), "1");
        var job = DailyJob(s, root, local);
        Db.Save(job);
        Assert.Equal("success", (await BackupRunner.RunAsync(job.Id, null, default)).Status);
        var before = Rel(local);

        // Parmak izi değişsin ama dosya içerikleri ve zamanları aynı kalsın.
        Db.SetFingerprint(job.Id, "P1", "eski");
        var lines = new List<string>();
        Assert.Equal("success", (await BackupRunner.RunAsync(job.Id, l => { lock (lines) lines.Add(l); }, default)).Status);
        Assert.Equal(before, Rel(local));
        Assert.Contains(lines, l => l.Contains("fark yedeği gerekmedi"));
        Assert.NotEqual("eski", Db.GetFingerprint(job.Id, "P1"));
    }

    [Fact]
    public async Task Read_only_files_like_git_objects_leave_no_temporary_folders_behind()
    {
        using var s = new Sandbox();
        var local = Path.Combine(s.Root, "Yerel");
        var root = Path.Combine(s.Root, "Projeler");
        var objects = Directory.CreateDirectory(Path.Combine(root, "P1", ".git", "objects", "ab")).FullName;
        File.WriteAllText(Path.Combine(root, "P1", "a.txt"), "1");
        var job = DailyJob(s, root, local);
        Db.Save(job);
        Db.SetSetting("work_dir", Path.Combine(s.Root, "Gecici"));
        var work = Path.Combine(s.Root, "Gecici", "_calisma");
        Assert.Equal("success", (await BackupRunner.RunAsync(job.Id, null, default)).Status);

        // Git nesneleri salt okunurdur; fark yedeği onları geçici klasöre kopyalar.
        await Task.Delay(1100);
        var obj = Path.Combine(objects, "cdef");
        File.WriteAllText(obj, "nesne");
        File.SetAttributes(obj, FileAttributes.ReadOnly);
        Assert.Equal("success", (await BackupRunner.RunAsync(job.Id, null, default)).Status);
        Assert.Contains(Rel(local), f => f.Contains("_FARK-"));
        Assert.Empty(Directory.GetDirectories(work));

        // Eski sürümün bıraktığı kalıntı, sonraki çalışmada süpürülür; silinemeyen biri ötekileri durdurmaz.
        foreach (var name in new[] { "eski1", "eski2" })
        {
            var leftover = Directory.CreateDirectory(Path.Combine(work, name, "fark-1", ".git")).FullName;
            File.WriteAllText(Path.Combine(leftover, "x"), "x");
            File.SetAttributes(Path.Combine(leftover, "x"), FileAttributes.ReadOnly);
            foreach (var e in new DirectoryInfo(Path.Combine(work, name)).EnumerateFileSystemInfos("*", SearchOption.AllDirectories).Append(new DirectoryInfo(Path.Combine(work, name))))
                e.LastWriteTimeUtc = DateTime.UtcNow.AddDays(-1);
        }
        Assert.Equal(2, WorkFolder.SweepStale(work, TimeSpan.FromHours(6)));
        Assert.Empty(Directory.GetDirectories(work));
    }

    [Fact]
    public void Restoring_a_differential_over_read_only_files_and_local_target_deletes_work()
    {
        using var s = new Sandbox();
        var dest = Directory.CreateDirectory(Path.Combine(s.Root, "hedef", "P1")).FullName;
        var changed = Path.Combine(dest, "degisen.txt");
        var gone = Path.Combine(dest, "silinen.txt");
        var goneDir = Directory.CreateDirectory(Path.Combine(dest, ".git", "objects")).FullName;
        foreach (var f in new[] { changed, gone, Path.Combine(goneDir, "o") })
        {
            File.WriteAllText(f, "eski");
            File.SetAttributes(f, FileAttributes.ReadOnly);
        }
        var diff = Directory.CreateDirectory(Path.Combine(s.Root, "fark")).FullName;
        File.WriteAllText(Path.Combine(diff, "degisen.txt"), "yeni");
        File.WriteAllLines(Path.Combine(diff, Differential.MarkerFile), new[] { "tam=20261118-160000", "silinen=silinen.txt", "silinen=.git" });

        Assert.Equal((1, 2), Differential.Apply(diff, dest));
        Assert.Equal("yeni", File.ReadAllText(changed));
        Assert.False(File.Exists(gone));
        Assert.False(Directory.Exists(Path.Combine(dest, ".git")));

        // Yerel hedefte salt okunur dosya içeren eski klasör ve dosya da silinir.
        var target = Directory.CreateDirectory(Path.Combine(s.Root, "yerel-hedef", "2026-11-18", "P1")).FullName;
        File.WriteAllText(Path.Combine(target, "ro"), "x");
        File.SetAttributes(Path.Combine(target, "ro"), FileAttributes.ReadOnly);
        Paths.DeleteTree(Path.GetDirectoryName(target)!);
        Assert.False(Directory.Exists(Path.GetDirectoryName(target)));
        var file = Path.Combine(s.Root, "tek.zip");
        File.WriteAllText(file, "x");
        File.SetAttributes(file, FileAttributes.ReadOnly);
        Paths.DeleteFile(file);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void Option_is_off_by_default_and_only_for_compressed_backups()
    {
        Assert.False(new Job().Differential);
        Assert.False(Differential.Applies(new Job { Mode = "dated", DatedOutput = "folder", Differential = true }));
        Assert.False(Differential.Applies(new Job { Mode = "database", Differential = true }));
        Assert.False(Differential.Applies(new Job { Mode = "mirror", Differential = true }));
        Assert.True(Differential.Applies(new Job { Mode = "archive", Differential = true }));
        Assert.True(Differential.Applies(new Job { Mode = "dated", DatedOutput = "archive", Differential = true }));
    }
}
