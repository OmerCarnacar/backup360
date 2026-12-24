using System.IO.Enumeration;
using System.Security.Cryptography;

namespace Backup360.Core;

public static class Validation
{
    public static void Check(Job j)
    {
        if (string.IsNullOrWhiteSpace(j.Name)) throw new ArgumentException("İş adı boş olamaz.");
        if (j.Mode == "sync")
        {
            if (j.Sources.Count == 0 && j.SyncFromJob == 0) throw new ArgumentException("Eşitlenecek kaynağı seçin.");
            if (j.Targets.Count == 0) throw new ArgumentException("En az bir hedef seçin.");
            return;
        }
        if (j.Mode == "database")
        {
            if (j.DbEngine != "sqlite" && string.IsNullOrWhiteSpace(j.DbServer)) throw new ArgumentException("Veritabanı sunucusunu yazın.");
            if (j.DbEngine is "mysql" or "postgres" or "firebird" && string.IsNullOrWhiteSpace(j.DbUser)) throw new ArgumentException("Veritabanı kullanıcı adını yazın.");
            if ((j.DbEngine is "sqlite" or "firebird" || !j.DbAll) && j.DbNames.Count == 0) throw new ArgumentException("En az bir veritabanı seçin.");
            var stems = j.DbEngine is "sqlite" or "firebird" ? j.DbNames.Select(Path.GetFileNameWithoutExtension) : j.DbNames;
            if (stems.GroupBy(s => Cloud.SafeName(s ?? ""), StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } clash)
                throw new ArgumentException($"Aynı ada sahip iki veritabanı seçilemez: {clash.Key}");
        }
        else if (j.Sources.Count == 0) throw new ArgumentException("En az bir dosya veya klasör seçin.");
        if (j.Targets.Count == 0) throw new ArgumentException("Yerel klasöre yedeklemeyi veya en az bir hedefe göndermeyi seçin.");
        // Yedek klasörü kaynağın içindeyse her çalışmada kendi yedeklerini de yedekler.
        foreach (var local in j.Targets.Where(Cloud.IsLocalPath))
            if (j.Mode != "database" && j.Sources.FirstOrDefault(s => Directory.Exists(s) && WorkFolder.IsInside(local, s)) is { } inside)
                throw new ArgumentException($"Yerel yedek klasörü yedeklenen klasörün içinde olamaz: {inside}");
        if (j.Mode == "mirror" || (j.Mode == "dated" && j.DatedOutput == "folder")) return;   // Sıkıştırmasız gönderimde arşiv ayarları kullanılmaz.
        if (j.Formats.Count == 0) throw new ArgumentException("En az bir sıkıştırma formatı seçin.");

        var duplicate = j.Sources.GroupBy(s => Path.GetFileName(Path.TrimEndingDirectorySeparator(s)), StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(g => g.Key.Length > 0 && g.Count() > 1);
        if (duplicate != null)
            throw new ArgumentException($"Aynı ada sahip iki kaynak aynı arşive konamaz: {duplicate.Key}");

        if (j.PasswordEnc != null)
        {
            var unsupported = j.Formats.Where(f => !Formats.Get(f).Password).ToList();
            if (unsupported.Count > 0)
                throw new ArgumentException($"Parola yalnızca 7z, zip ve rar için geçerlidir. Şunları kaldırın veya parolayı silin: {string.Join(", ", unsupported)}");
        }
    }

    public static void Check(MoveRule r)
    {
        if (string.IsNullOrWhiteSpace(r.Name)) throw new ArgumentException("Kural adı boş olamaz.");
        if (string.IsNullOrWhiteSpace(r.Source) || string.IsNullOrWhiteSpace(r.Target)) throw new ArgumentException("Kaynak ve hedef klasörü seçin.");
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(r.Source)) + Path.DirectorySeparatorChar;
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(r.Target)) + Path.DirectorySeparatorChar;
        if (target.StartsWith(source, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Hedef klasör, kaynak klasörle aynı veya onun içinde olamaz.");
    }
}

public static class JobModes
{
    /// <summary>Ekrandaki seçimi kayıt biçimine çevirir: sıkıştırma yalnızca istenirse uygulanır.</summary>
    public static (string Mode, string DatedOutput) Map(bool dated, bool database, bool compress) =>
        database ? ("database", "archive")
        : dated ? ("dated", compress ? "archive" : "folder")
        : (compress ? "archive" : "mirror", "archive");
}

public static class MoveEngine
{
    public sealed record Outcome(string Status, int Moved, int Failed, long Bytes);

    private static readonly string[] IgnoredPatterns = { "*.tmp", "~$*", "*.crdownload", "*.part", "*.partial", "*.b360tmp", "desktop.ini", "thumbs.db" };

    public static string RelativeKey(string root, string file) => Path.GetRelativePath(root, file);

    private static IEnumerable<FileInfo> Enumerate(MoveRule r)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = r.Recursive,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint,
        };
        return new DirectoryInfo(r.Source).EnumerateFiles("*", options);
    }

    /// <summary>
    /// Kuralı ve başlangıç içeriğini birlikte kaydeder. Önceden iki ayrı adımdı: arada program kapanırsa ya da görev
    /// çalışırsa "yalnızca yeni dosyalar" kuralı klasördeki eski dosyaları da yeni sanıp taşıyabilirdi.
    /// </summary>
    public static void SaveRule(MoveRule r, bool baseline)
    {
        var files = baseline ? Snapshot(r) : null;   // klasör taraması veritabanı kilidinin dışında
        var id = r.Id;
        try
        {
            Db.Atomic(() =>
            {
                Db.Save(r);
                if (files != null) Db.ReplaceBaseline(r.Id, files);
            });
        }
        catch { r.Id = id; throw; }   // geri alınan kaydın numarası kuralda kalmasın
    }

    /// <summary>"Yalnızca yeni dosyalar" için kuralın başladığı andaki klasör içeriği.</summary>
    private static List<(string Path, long Size, long Mtime)> Snapshot(MoveRule r) =>
        r.OnlyNew && Directory.Exists(r.Source) ? Enumerate(r).Select(f => (RelativeKey(r.Source, f.FullName), f.Length, f.LastWriteTimeUtc.Ticks)).ToList() : new();

    private static Dictionary<string, (long Size, long Mtime)> LoadBaseline(long ruleId)
    {
        var map = new Dictionary<string, (long, long)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (p, s, m) in Db.Query("SELECT rel_path,size,mtime FROM rule_baseline WHERE rule_id=$r",
                     x => (x.GetString(0), x.GetInt64(1), x.GetInt64(2)), ("$r", ruleId)))
            map[p] = (s, m);
        return map;
    }

    private static bool Matches(string name, string[] patterns, IEnumerable<string> list) =>
        list.Any(p => FileSystemName.MatchesSimpleExpression(p, name)) is var ignored && !ignored
        && patterns.Any(p => FileSystemName.MatchesSimpleExpression(p, name));

    private static bool IsLocked(FileInfo f)
    {
        try
        {
            using var s = f.Open(FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    private static string? ResolveTarget(string path, string conflict)
    {
        if (!File.Exists(path) || conflict == "overwrite") return path;
        if (conflict == "skip") return null;
        var dir = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 1; ; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }

    private static byte[] Hash(string path)
    {
        using var s = File.OpenRead(path);
        return SHA256.HashData(s);
    }

    /// <summary>Farklı sürücüde önce kopyalar, özeti doğrular; kaynak ancak bundan sonra silinir.</summary>
    private static void MoveFile(string source, string target, bool overwrite)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (string.Equals(Path.GetPathRoot(source), Path.GetPathRoot(target), StringComparison.OrdinalIgnoreCase))
        {
            File.Move(source, target, overwrite);
            return;
        }
        AtomicFile.Copy(source, target, overwrite, temp =>
        {
            if (!Hash(source).SequenceEqual(Hash(temp))) throw new IOException("Kopya doğrulanamadı.");
        });
        File.Delete(source);
    }

    public static async Task<Outcome> RunAsync(long ruleId, Action<string>? ui, CancellationToken ct)
    {
        var rule = Db.GetRule(ruleId) ?? throw new InvalidOperationException($"Kural bulunamadı: {ruleId}");
        return await Task.Run(() => Run(rule, ui, ct), ct);
    }

    private static Outcome Run(MoveRule r, Action<string>? ui, CancellationToken ct)
    {
        using var gate = RunGate.TryEnter($"rule-{r.Id}");
        if (gate == null) return new Outcome("skipped", 0, 0, 0);
        try
        {
            Validation.Check(r);
            if (!Directory.Exists(r.Source)) throw new DirectoryNotFoundException("Kaynak klasör bulunamadı: " + r.Source);
            Directory.CreateDirectory(r.Target);

            var baseline = r.OnlyNew ? LoadBaseline(r.Id) : new();
            var patterns = r.Pattern.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (patterns.Length == 0) patterns = new[] { "*" };

            RunLog? log = null;
            int moved = 0, failed = 0, waiting = 0;
            long bytes = 0;
            var errors = new List<string>();
            foreach (var file in Enumerate(r).ToList())
            {
                ct.ThrowIfCancellationRequested();
                if (!Matches(file.Name, patterns, IgnoredPatterns)) continue;
                var rel = RelativeKey(r.Source, file.FullName);
                if (baseline.TryGetValue(rel, out var known) && known.Size == file.Length && known.Mtime == file.LastWriteTimeUtc.Ticks) continue;

                // Hâlâ yazılan veya başka program tarafından açık dosya sonraki turda alınır.
                if ((DateTime.UtcNow - file.LastWriteTimeUtc).TotalSeconds < r.StableSeconds || IsLocked(file)) { waiting++; continue; }

                var target = ResolveTarget(Path.Combine(r.Target, rel), r.Conflict);
                if (target == null) { waiting++; continue; }

                log ??= new RunLog($"Taşıma: {r.Name}", ui, "rule", r.Id, r.Name, "move");
                log.Update(l => { l.Stage = "move"; l.Item = rel; l.Files = moved; });
                try
                {
                    var length = file.Length;
                    MoveFile(file.FullName, target, r.Conflict == "overwrite");
                    moved++;
                    bytes += length;
                    log.Update(l => { l.Done = bytes; l.Files = moved; });
                    log.Write($"  {rel} -> {target}");
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    failed++;
                    errors.Add($"{rel}: {e.Message}");
                    log.Write($"  HATA {rel}: {e.Message}");
                }
            }

            log?.Dispose();
            var status = failed > 0 ? "failed" : "success";
            // Boş turlar geçmişi doldurmasın: yalnızca iş yapıldıysa kayıt düşülür.
            if (moved > 0 || failed > 0)
            {
                var id = Db.StartRun("rule", r.Id, r.Name);
                var summary = $"{moved} dosya taşındı" + (failed > 0 ? $", {failed} hata: {string.Join(" ; ", errors.Take(5))}" : "");
                Db.FinishRun(id, status, summary, bytes);
                if (failed > 0) Notifier.ReportAsync("Klasör taşıma", r.Name, status, summary, DateTime.Now, bytes, null).GetAwaiter().GetResult();
            }
            else ui?.Invoke($"{DateTime.Now:HH:mm:ss}  Yeni dosya yok" + (waiting > 0 ? $" ({waiting} dosya bekliyor)." : "."));
            return new Outcome(status, moved, failed, bytes);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            var id = Db.StartRun("rule", r.Id, r.Name);
            Db.FinishRun(id, "failed", e.Message, 0);
            new RunLog($"Taşıma: {r.Name}", ui).Write("HATA: " + e.Message);
            Notifier.ReportAsync("Klasör taşıma", r.Name, "failed", e.Message, DateTime.Now, 0, null).GetAwaiter().GetResult();
            return new Outcome("failed", 0, 1, 0);
        }
    }
}

/// <summary>Zamanlama Windows Görev Zamanlayıcı'da tutulur: uygulama kapalıyken de çalışır.</summary>
public static class TaskPlanner
{
    public static string JobTask(long id) => $"Backup360-Yedek-{id}";
    public static string RuleTask(long id) => $"Backup360-Tasima-{id}";
    public static string PlanTask(long id) => $"Backup360-Plan-{id}";

    private static string Quote(string s) => "'" + s.Replace("'", "''") + "'";

    private static async Task PowerShellAsync(string script, string? password = null)
    {
        _times = null;   // görev değişiyor: panonun bildiği zamanlar eskidi
        // Sondaki "exit 0": gerçek hata betiği durdurur (Stop) ve buraya gelinmez; bastırılmış bir
        // "bulunamadı" ise çıkış kodunu bozmaz.
        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes("$ErrorActionPreference='Stop';$ProgressPreference='SilentlyContinue';" + script.TrimEnd().TrimEnd(';') + ";exit 0"));
        // Parola komut satırına yazılmaz (süreç listesinde görünürdü); yalnızca bu sürecin ortamına verilir.
        var env = password == null ? null : new Dictionary<string, string> { [PasswordVariable] = password };
        var (code, text) = await Proc.RunAsync("powershell.exe",
            new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded }, null, CancellationToken.None, env: env);
        if (code == 0) return;
        var detail = string.Join(" ", text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(4));
        throw new InvalidOperationException("Zamanlama kaydedilemedi: " + (ExplainLogon(detail) ?? (detail.Length > 0 ? detail : $"Windows Görev Zamanlayıcı yanıt vermedi (kod {code}).")));
    }

    // ---- Oturum kapalıyken çalışma ----------------------------------------------------------------
    // Varsayılan olarak görevler yalnızca kullanıcı oturum açıkken çalışır. Sunucuda oturum kapatılınca ya da
    // yeniden başlatmadan sonra kimse oturum açmazsa yedek alınmaz. Windows parolası verilirse görevler
    // "oturum açılmasa da çalıştır" olarak kaydedilir; parola Windows'un görev deposunda ve DPAPI ile
    // şifrelenmiş olarak bu programda durur (zamanlama değişince görevler yeniden kaydedilebilsin diye).

    private const string PasswordVariable = "BACKUP360_TASK_PASSWORD";
    public const string LogonSetting = "task_password";

    /// <summary>Görevler oturum kapalıyken de çalışacak şekilde mi kaydediliyor?</summary>
    public static bool RunsLoggedOff => Db.GetSetting(LogonSetting) is { Length: > 0 };

    public static string CurrentAccount => System.Security.Principal.WindowsIdentity.GetCurrent().Name;

    private static string? StoredPassword()
    {
        // Ayar okunamazsa (veritabanı henüz yok ya da parola bu hesapta çözülemiyor) görev oturum açıkken çalışacak şekilde kaydedilir.
        try { return Secrets.Unprotect(Db.GetSetting(LogonSetting)); }
        catch (Exception e) when (e is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException) { return null; }
    }

    /// <summary>Görev Zamanlayıcı'nın oturum hatalarını anlaşılır Türkçeye çevirir.</summary>
    public static string? ExplainLogon(string detail)
    {
        if (detail.Contains("user name or password is incorrect", StringComparison.OrdinalIgnoreCase) || detail.Contains("Kullanıcı adı veya parola", StringComparison.CurrentCultureIgnoreCase)
            || detail.Contains("0x8007052E", StringComparison.OrdinalIgnoreCase))
            return $"Windows parolası yanlış ({CurrentAccount}). Bu hesabın Windows'ta oturum açarken kullandığı parolayı girin.";
        if (detail.Contains("requested logon type", StringComparison.OrdinalIgnoreCase) || detail.Contains("istenen oturum açma türü", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("0x80070569", StringComparison.OrdinalIgnoreCase))
            return $"{CurrentAccount} hesabının \"Toplu iş olarak oturum açma\" (Log on as a batch job) hakkı yok. Sunucu yöneticisi bu hakkı yerel güvenlik ilkesinden (secpol.msc → Kullanıcı Hakları Ataması) versin ya da hesabı Yöneticiler grubuna eklesin.";
        return null;
    }

    /// <summary>
    /// Parola verilirse görevler oturum kapalıyken de çalışacak şekilde, null verilirse yalnızca oturum açıkken
    /// çalışacak şekilde yeniden kaydedilir. Parola yanlışsa hiçbir görev değişmez ve hata fırlatılır.
    /// </summary>
    public static async Task SetLogonAsync(string? password)
    {
        var previous = Db.GetSetting(LogonSetting);
        Db.SetSetting(LogonSetting, password == null ? "" : Secrets.Protect(password));
        try
        {
            // Önce koruma görevi: parola yanlışsa burada durulur, diğer görevler eski hâlinde kalır.
            await SaveGuardAsync(RansomGuard.Enabled, GuardMinutes);
            await ReapplyAllAsync();
            // Parola yeniden girildi: "görevler başlatılamıyor" kaydı kapanır.
            Problems.ResolveItem("logon", "Windows oturumu");
        }
        catch
        {
            Db.SetSetting(LogonSetting, previous ?? "");
            throw;
        }
    }

    /// <summary>
    /// Görevlerin son sonucu oturum hatasıysa (parola değişmiş ya da hak kaldırılmış) açıklaması; sorun yoksa null.
    /// Bu durumda hiçbir yedek ve koruma görevi çalışmaz; ancak program açılınca fark edilebilir.
    /// </summary>
    public static async Task<string?> LogonProblemAsync()
    {
        var script = "$ProgressPreference='SilentlyContinue';[Console]::OutputEncoding=[Text.Encoding]::UTF8;" +
                     "Get-ScheduledTask -TaskName 'Backup360-*' -ErrorAction SilentlyContinue | Get-ScheduledTaskInfo | ForEach-Object { '0x{0:X8}' -f $_.LastTaskResult }";
        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
        var (_, text) = await Proc.RunAsync("powershell.exe", new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded }, null, CancellationToken.None);
        foreach (var code in new[] { "0x8007052E", "0x80070569" })
            if (text.Contains(code, StringComparison.OrdinalIgnoreCase)) return ExplainLogon(code);
        return null;
    }

    private static string Trigger(Schedule s) => s.Type switch
    {
        "minutes" => $"New-ScheduledTaskTrigger -Once -At (Get-Date) -RepetitionInterval (New-TimeSpan -Minutes {Math.Max(1, s.Interval)})",
        "hourly" => $"New-ScheduledTaskTrigger -Once -At (Get-Date) -RepetitionInterval (New-TimeSpan -Hours {Math.Max(1, s.Interval)})",
        "daily" => $"New-ScheduledTaskTrigger -Daily -At {Quote(s.Time)}",
        "weekly" => $"New-ScheduledTaskTrigger -Weekly -DaysOfWeek {s.Days} -At {Quote(s.Time)}",
        _ => throw new ArgumentException("Geçersiz zamanlama."),
    };

    /// <summary>Kayıt komutu: parola varsa oturum kapalıyken de çalışır, yoksa yalnızca oturum açıkken.</summary>
    private static string Register(string taskName) => StoredPassword() is null
        ? $"$p = New-ScheduledTaskPrincipal -UserId ([Security.Principal.WindowsIdentity]::GetCurrent().Name) -LogonType Interactive -RunLevel Limited; " +
          $"Register-ScheduledTask -TaskName {Quote(taskName)} -Action $a -Trigger $t -Settings $o -Principal $p -Force | Out-Null"
        : $"Register-ScheduledTask -TaskName {Quote(taskName)} -Action $a -Trigger $t -Settings $o -User ([Security.Principal.WindowsIdentity]::GetCurrent().Name) -Password $env:{PasswordVariable} -RunLevel Limited -Force | Out-Null";

    public static async Task ApplyAsync(string taskName, string arguments, Schedule s)
    {
        var password = StoredPassword();
        if (s.Type == "none")
        {
            await RemoveAsync(taskName);
            return;
        }
        // Zamanlama bu andan itibaren geçerlidir; öncesine ait bir saat "kaçırılmış" sayılmaz.
        // Bu not yazılamazsa görev yine kaydedilir.
        try { Db.SetSetting(SinceKey(taskName), DateTime.Now.ToString("o", System.Globalization.CultureInfo.InvariantCulture)); }
        catch (Microsoft.Data.Sqlite.SqliteException) { }
        await PowerShellAsync($"""
            $a = New-ScheduledTaskAction -Execute {Quote(AppPaths.ExePath)} -Argument {Quote(arguments)} -WorkingDirectory {Quote(AppPaths.BaseDir.TrimEnd('\\'))};
            $t = {Trigger(s)};
            $o = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Seconds 0);
            {Register(taskName)}
            """, password);
    }

    /// <summary>Görevi kaldırır. Görev zaten yoksa (zamanlaması "Elle" olan iş) hata sayılmaz.</summary>
    public static Task RemoveAsync(string taskName) =>
        PowerShellAsync($"$found = Get-ScheduledTask -TaskName {Quote(taskName)} -ErrorAction SilentlyContinue; if ($found) {{ $found | Unregister-ScheduledTask -Confirm:$false }}");

    public static Task<bool> ExistsAsync(string taskName) => Task.Run(async () =>
    {
        var (_, text) = await Proc.RunAsync("schtasks.exe", new[] { "/Query", "/TN", taskName, "/FO", "LIST" }, null, CancellationToken.None);
        return text.Contains(taskName, StringComparison.OrdinalIgnoreCase);
    });

    private static readonly TimeSpan TimesAge = TimeSpan.FromMinutes(5);
    private static (DateTime At, Dictionary<string, (DateTime? Next, DateTime? Last)> Times)? _times;

    /// <summary>
    /// Pano için görev zamanları: her okuma yeni bir PowerShell başlatır, 30 saniyede bir yapılması sunucuyu yoruyordu.
    /// Son okuma, bir görevin sırası gelene ya da bir görev değişene kadar en çok 5 dakika kullanılır.
    /// </summary>
    public static async Task<Dictionary<string, (DateTime? Next, DateTime? Last)>> RecentTimesAsync()
    {
        if (_times is { } known && Fresh(known.At, known.Times.Values.Select(t => t.Next), DateTime.Now)) return known.Times;
        var asked = DateTime.Now;
        var times = await ReadTimesAsync();
        if (times.Count > 0) _times = (asked, times);
        return times;
    }

    /// <summary>Okunan zamanlar hâlâ geçerli mi. Görevin saati geçtikten sonra Windows yeni saati yazana kadar kısa bir süre tanınır.</summary>
    public static bool Fresh(DateTime at, IEnumerable<DateTime?> next, DateTime now) =>
        now >= at && now - at < TimesAge && !next.Any(n => n > at && now > n.Value.AddSeconds(2));

    /// <summary>Windows'un kendi kaydından sonraki ve son çalışma zamanlarını okur.</summary>
    public static async Task<Dictionary<string, (DateTime? Next, DateTime? Last)>> ReadTimesAsync()
    {
        var script = "$ErrorActionPreference='SilentlyContinue';$ProgressPreference='SilentlyContinue';[Console]::OutputEncoding=[Text.Encoding]::UTF8;" +
                     "@(Get-ScheduledTask -TaskName 'Backup360-*' | Get-ScheduledTaskInfo | ForEach-Object { [pscustomobject]@{N=$_.TaskName;A=if($_.NextRunTime){$_.NextRunTime.ToString('o')}else{''};L=if($_.LastRunTime -and $_.LastRunTime.Year -gt 2000){$_.LastRunTime.ToString('o')}else{''}} }) | ConvertTo-Json -Compress";
        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
        var (_, text) = await Proc.RunAsync("powershell.exe", new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded }, null, CancellationToken.None);
        var map = new Dictionary<string, (DateTime?, DateTime?)>(StringComparer.OrdinalIgnoreCase);
        // Çıktıya PowerShell'in stderr satırları karışabilir; yalnızca JSON satırı alınır.
        text = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault(l => l.StartsWith('[') || l.StartsWith('{')) ?? "";
        if (text.Length == 0) return map;
        using var doc = System.Text.Json.JsonDocument.Parse(text.StartsWith('[') ? text : $"[{text}]");
        static DateTime? Parse(string? s) => DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var d) ? d : null;
        foreach (var e in doc.RootElement.EnumerateArray())
            map[e.GetProperty("N").GetString()!] = (Parse(e.GetProperty("A").GetString()), Parse(e.GetProperty("L").GetString()));
        return map;
    }

    public const string AuditTask = "Backup360-Saglik";

    public static Schedule AuditSchedule() =>
        Db.GetSetting("audit_schedule") is { } json ? System.Text.Json.JsonSerializer.Deserialize<Schedule>(json) ?? new() : new Schedule { Type = "weekly", Days = "Sunday", Time = "03:00" };

    private static Task ApplyAuditAsync() =>
        ApplyAsync(AuditTask, Db.GetSetting("audit_deep") == "1" ? "--run-audit deep" : "--run-audit quick", AuditSchedule());

    public static async Task SaveAuditAsync(Schedule schedule, bool deep)
    {
        Db.SetSettings(("audit_schedule", System.Text.Json.JsonSerializer.Serialize(schedule)), ("audit_deep", deep ? "1" : "0"));
        await ApplyAuditAsync();
    }

    public const string GuardTask = "Backup360-Koruma";

    public static int GuardMinutes => int.TryParse(Db.GetSetting("guard_minutes"), out var m) && m > 0 ? m : 15;

    public static async Task SaveGuardAsync(bool enabled, int minutes)
    {
        Db.SetSettings(("guard_enabled", enabled ? "1" : "0"), ("guard_minutes", Math.Max(1, minutes).ToString()));
        // Koruma görevi fidye yazılımı koruması kapalıyken de çalışır: kaçırılan yedeği başlatır ve gecikmiş yedeği bildirir.
        await ApplyAsync(GuardTask, "--run-guard", new Schedule { Type = "minutes", Interval = Math.Max(1, minutes) });
    }

    /// <summary>Süresi geçen yedekleri 5 dakikada bir silen görev (<see cref="Expiry"/>).</summary>
    public static Task ApplyExpiryAsync() => ApplyAsync(Expiry.Task, "--run-expire", new Schedule { Type = "minutes", Interval = Expiry.Minutes });

    public static async Task EnsureGuardAsync()
    {
        if (Db.GetSetting("expiry_task") == null)
        {
            await ApplyExpiryAsync();
            Db.SetSetting("expiry_task", "1");
        }
        if (Db.GetSetting("guard_minutes") == null) await SaveGuardAsync(true, 15);
        else if (Db.GetSetting("guard_always") == null) await SaveGuardAsync(RansomGuard.Enabled, GuardMinutes);   // eski sürümde koruma kapalıyken görev de dururdu
        Db.SetSetting("guard_always", "1");
    }

    /// <summary>İlk açılışta haftalık hızlı denetimi kurar.</summary>
    public static async Task EnsureAuditAsync()
    {
        if (Db.GetSetting("audit_schedule") == null) await SaveAuditAsync(AuditSchedule(), false);
    }

    public static Task ApplyAsync(Job j) => ApplyAsync(JobTask(j.Id), $"--run-job {j.Id}", j.Schedule);

    public static string SinceKey(string taskName) => "sched_since:" + taskName;

    /// <summary>Günlük ya da haftalık zamanlamanın, verilen andan önceki son çalışma saati.</summary>
    public static DateTime? LastDue(Schedule s, DateTime now)
    {
        if (s.Type is not ("daily" or "weekly")) return null;
        if (!TimeSpan.TryParse(s.Time, System.Globalization.CultureInfo.InvariantCulture, out var time)) return null;
        var days = s.Days.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(d => Enum.TryParse<DayOfWeek>(d, true, out var day) ? day : (DayOfWeek?)null).Where(d => d != null).ToList();
        for (var back = 0; back <= 7; back++)
        {
            var due = now.Date.AddDays(-back) + time;
            if (due > now) continue;
            if (s.Type == "daily" || days.Contains(due.DayOfWeek)) return due;
        }
        return null;
    }

    /// <summary>
    /// Görevin saati bilgisayar kapalı ya da uykudayken geçti mi? Windows uykudan çıkışta kaçan görevi her
    /// zaman başlatmaz; bu yüzden koruma görevi her çalıştığında buraya bakar. Zamanlama o saatten sonra
    /// kaydedildiyse ya da o saatten beri bir çalışma varsa kaçırılmış sayılmaz.
    /// </summary>
    private static bool Missed(string taskName, Schedule schedule, string kind, long refId, DateTime now)
    {
        if (LastDue(schedule, now) is not { } due) return false;
        // İlk dakikalar Windows'un kendi başlatmasına bırakılır.
        if (now - due < TimeSpan.FromMinutes(20)) return false;
        if (!DateTime.TryParse(Db.GetSetting(SinceKey(taskName)), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var since))
        {
            // Bu özellikten önce kaydedilmiş zamanlama: takip şimdi başlar, geçmiş için iş başlatılmaz.
            Db.SetSetting(SinceKey(taskName), now.ToString("o", System.Globalization.CultureInfo.InvariantCulture));
            return false;
        }
        if (since > due) return false;
        static DateTime? When(string? text) =>
            DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d) ? d : null;
        // Saat geldiğinde sürmekte olan çalışma (ör. az önce elle başlatılan) o saatin yedeğidir: Windows'un başlattığı ikinci
        // kopya "zaten çalışıyor" diye çıkar. Önceden yalnızca başlangıca bakılıyor, iş bitince aynı yedek baştan alınıyordu.
        // Hatayla bittiyse sayılmaz, yedek yeniden denenir.
        bool Covers(RunRecord r) => When(r.Started) < due && r.Status != "failed" && (r.Status == "running" || When(r.Ended) >= due);
        // O saatten beri başlamış bir çalışma varsa saat kaçmamıştır; yarıda kaldıysa WasInterrupted sürdürür.
        // Yalnızca bu işin çalışmalarına bakılır: ortak listede 15 dakikada bir çalışan bir iş, haftalık işin kaydını birkaç günde dışarı iter.
        return !Db.RunsOf(kind, refId, 200).Any(r => When(r.Started) >= due.AddMinutes(-1) || Covers(r));
    }

    /// <summary>
    /// Son çalışması bilgisayar kapandığı, uykuya geçtiği ya da elektrik kesildiği için yarıda kalmış mı?
    /// Zamanlamadan ve kimin başlattığından bağımsızdır: elle başlatılan iş de sürdürülür. Art arda üç kez
    /// yarıda kalan ya da bir haftadan eski olan çalışma sonsuza dek denenmez.
    /// </summary>
    public static bool WasInterrupted(string kind, long refId, DateTime now)
    {
        var runs = Db.RunsOf(kind, refId);
        if (runs.Count == 0) return false;
        if (!DateTime.TryParse(runs[0].Started, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var started)
            || now - started > TimeSpan.FromDays(7)) return false;
        var streak = runs.TakeWhile(r => r.Status == "running" || (r.Status == "failed" && r.Detail == Db.Interrupted)).Count();
        if (streak == 0 || streak >= 3) return false;
        if (runs[0].Status != "running") return true;
        // "Çalışıyor" görünen kayıt: kilidi kimse tutmuyorsa süreci elektrik kesilmesiyle ölmüştür.
        using var gate = RunGate.TryEnter(kind == "audit" ? "audit" : $"{kind}-{refId}");
        return gate != null;
    }

    /// <summary>Saati kaçmış yedek işleri.</summary>
    public static List<Job> Overdue(DateTime now) =>
        Db.Jobs().Where(j => Missed(JobTask(j.Id), j.Schedule, "job", j.Id, now)).ToList();

    /// <summary>
    /// Zamanlanmış çalışması hiçbir yedek alamadan hatayla biten işler: o andaki bir arıza (meşgul sunucu, kapalı
    /// paylaşım, kopuk ağ) bir sonraki geceyi beklemesin. Saatinden sonraki altı saat içinde, hatadan en az yarım saat
    /// sonra ve en çok iki kez yeniden başlatılır. Bozuk yedek, fidye şüphesi ve kullanıcının durdurması yinelenmez.
    /// </summary>
    public static List<Job> FailedToRetry(DateTime now) => Db.Jobs().Where(j =>
    {
        if (LastDue(j.Schedule, now) is not { } due || now - due > TimeSpan.FromHours(6)) return false;
        static DateTime When(string? text) => DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d) ? d : DateTime.MinValue;
        var runs = Db.RunsOf("job", j.Id).Where(r => When(r.Started) >= due.AddMinutes(-1)).ToList();
        if (runs.Count is 0 or > 2 || runs.Any(r => r.Status != "failed" || r.Bytes > 0 || r.Detail == Db.Interrupted)) return false;
        return now - When(runs[0].Ended) >= TimeSpan.FromMinutes(30);
    }).ToList();

    /// <summary>Yarıda kalmış, kaldığı yerden sürdürülecek yedek işleri.</summary>
    public static List<Job> Interrupted(DateTime now) =>
        Db.Jobs().Where(j => WasInterrupted("job", j.Id, now)).ToList();

    /// <summary>Saati kaçmış ya da yarıda kalmış yedek denetimi (haftalık denetim çoğu zaman gece saatine kuruludur).</summary>
    public static bool AuditOverdue(DateTime now) => Missed(AuditTask, AuditSchedule(), "audit", 0, now) || WasInterrupted("audit", 0, now);
    public static Task ApplyAsync(Plan p) => ApplyAsync(PlanTask(p.Id), $"--run-plan {p.Id}", p.Schedule);

    /// <summary>Saati kaçmış görev planları. Yarıda kalan plan kendiliğinden sürdürülmez: biten adımlar (ör. T-SQL) ikinci kez çalışmasın.</summary>
    public static List<Plan> OverduePlans(DateTime now) =>
        Db.Plans().Where(p => Missed(PlanTask(p.Id), p.Schedule, "plan", p.Id, now)).ToList();

    public static Task ApplyAsync(MoveRule r) => ApplyAsync(RuleTask(r.Id), $"--run-rule {r.Id}", r.Schedule);

    /// <summary>Uygulama klasörü taşındıysa görevleri yeni exe yoluna göre yeniden kaydeder.</summary>
    public static async Task ResyncIfMovedAsync()
    {
        if (string.Equals(Db.GetSetting("exe_path"), AppPaths.ExePath, StringComparison.OrdinalIgnoreCase)) return;
        await ReapplyAllAsync();
        if (Db.GetSetting("guard_minutes") != null) await SaveGuardAsync(RansomGuard.Enabled, GuardMinutes);
        if (Db.GetSetting("expiry_task") != null) await ApplyExpiryAsync();
        Db.SetSetting("exe_path", AppPaths.ExePath);
    }

    /// <summary>Tüm iş, kural ve denetim görevlerini güncel ayarlarla yeniden kaydeder.</summary>
    private static async Task ReapplyAllAsync()
    {
        foreach (var j in Db.Jobs()) await ApplyAsync(j);
        foreach (var r in Db.Rules()) await ApplyAsync(r);
        foreach (var p in Db.Plans()) await ApplyAsync(p);
        if (Db.GetSetting("audit_schedule") != null) await ApplyAuditAsync();
    }
}
