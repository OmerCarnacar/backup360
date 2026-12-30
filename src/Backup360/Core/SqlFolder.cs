using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace Backup360.Core;

/// <summary>
/// SQL Server'ın yedek yazdığı klasörün bu bilgisayardan görünen yeri. Always On dinleyicisi, yük devrinden sonra başka
/// bir sunucuya bağlar: "Y:\YEDEK" o zaman öteki sunucunun kendi diskidir. Önceden Backup360 dosyayı kendi Y: diskinde
/// arıyor, bütün veritabanları yedeklendiği halde hiçbirini bulamıyor ve gece yedeksiz geçiyordu.
/// </summary>
public sealed class SqlFolder
{
    private static readonly Regex DrivePath = new(@"^(?<drive>[A-Za-z]):\\(?<rest>.*)$", RegexOptions.CultureInvariant);
    private static readonly TimeSpan ShareWait = TimeSpan.FromSeconds(45);
    private const string ProbeName = "b360_erisim_denemesi.bak";

    /// <summary>Testler içindir: SQL Server'ın bulunduğu bilgisayar, paylaşım yolu ve bu bilgisayardan görünürlük.</summary>
    public static Func<Job, string>? HostOverride { get; set; }
    public static Func<string, string, string?>? ShareOverride { get; set; }
    public static Func<string, bool>? VisibleOverride { get; set; }

    /// <summary>Klasörün SQL Server'daki yolu; SQL komutlarında bu kullanılır.</summary>
    public string Dir { get; }
    public string Host { get; }
    /// <summary>Klasör başka bir bilgisayarın diskindeyse yönetim paylaşımı (\\SUNUCU\Y$\YEDEK); ulaşılamıyorsa null.</summary>
    public string? Share { get; }
    /// <summary>SQL Server başka bir bilgisayarda ve klasör onun kendi diskinde.</summary>
    public bool Remote { get; }
    /// <summary>Dosyaların bu bilgisayardan okunacağı klasör.</summary>
    public string ReadDir => Share ?? Dir;

    private SqlFolder(string dir, string host, bool remote, string? share) => (Dir, Host, Remote, Share) = (dir, host, remote, share);

    /// <summary>"Y:\YEDEK" → "\\SUNUCU\Y$\YEDEK". Zaten ağ yolu olan ya da sürücü harfi taşımayan yolda null.</summary>
    public static string? AdminShare(string host, string dir) =>
        DrivePath.Match(dir) is { Success: true } m ? $@"\\{host}\{m.Groups["drive"].Value.ToUpperInvariant()}$\{m.Groups["rest"].Value}".TrimEnd('\\') : null;

    public static async Task<SqlFolder> OpenAsync(Job job, string dir, CancellationToken ct)
    {
        var host = await HostAsync(job, ct);
        var remote = !string.Equals(host, Environment.MachineName, StringComparison.OrdinalIgnoreCase) && DrivePath.IsMatch(dir);
        return new SqlFolder(dir, host, remote, remote ? await ReachableShareAsync(host, dir, ct) : null);
    }

    /// <summary>SQL Server'ın şu an üzerinde çalıştığı bilgisayar; yük devretme kümesinde o anki düğüm.</summary>
    private static async Task<string> HostAsync(Job job, CancellationToken ct)
    {
        if (HostOverride is { } known) return known(job);
        await using var c = await MsSql.OpenAsync(job, ct);
        await using var cmd = new SqlCommand("SELECT CAST(SERVERPROPERTY('ComputerNamePhysicalNetBIOS') AS nvarchar(256))", c);
        return await cmd.ExecuteScalarAsync(ct) as string ?? Environment.MachineName;
    }

    private static async Task<string?> ReachableShareAsync(string host, string dir, CancellationToken ct)
    {
        if ((ShareOverride ?? AdminShare)(host, dir) is not { } share) return null;
        // Ulaşılamayan paylaşım sorgusu uzun süre dönmeyebilir.
        try { return await Task.Run(() => Directory.Exists(share), ct).WaitAsync(ShareWait, ct) ? share : null; }
        catch (TimeoutException) { return null; }
    }

    private static bool Visible(string path) => (VisibleOverride ?? File.Exists)(path);

    /// <summary>
    /// SQL Server'ın yazdığı dosyanın bu bilgisayardaki yolu; görünmüyorsa null. Yedek sürerken yük devri olduysa dosya
    /// yeni sunucudadır, bu yüzden bulunamayınca sunucu yeniden sorulur.
    /// </summary>
    public async Task<string?> FindAsync(Job job, string path, CancellationToken ct)
    {
        if (Visible(path)) return path;
        var name = Path.GetFileName(path);
        if (Share != null && Visible(Path.Combine(Share, name))) return Path.Combine(Share, name);
        var now = await OpenAsync(job, Dir, ct);
        return now.Share != null && Visible(Path.Combine(now.Share, name)) ? Path.Combine(now.Share, name) : null;
    }

    /// <summary>
    /// Yedekler bu bilgisayardan okunabilecek mi? Başka bilgisayardaki klasörün paylaşımı açılamıyorsa küçük bir deneme
    /// yedeği (model) yazdırılıp aranır: aynı harfle bağlanmış ağ sürücüsü de olabilir. Okunamıyorsa nedeni döner.
    /// Saatlerce süren yedek bundan sonra başlar; log yedeği de boşuna alınıp zinciri bölmez.
    /// </summary>
    public async Task<string?> WhyUnreadableAsync(Job job, CancellationToken ct)
    {
        if (!Remote || Share != null) return null;
        var probe = Path.Combine(Dir, ProbeName);
        try
        {
            await using var c = await MsSql.OpenAsync(job, ct);
            await using var cmd = new SqlCommand("BACKUP DATABASE [model] TO DISK = @p WITH INIT, FORMAT, COPY_ONLY", c) { CommandTimeout = 300 };
            cmd.Parameters.AddWithValue("@p", probe);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch (SqlException) { return null; }   // deneme yapılamadı: karar yedeğin kendisine kalır
        if (Visible(probe))
        {
            try { File.Delete(probe); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return null;
        }
        return Unreadable;
    }

    public string Unreadable =>
        $"SQL Server şu an {Host} üzerinde çalışıyor, Backup360 ise {Environment.MachineName} üzerinde. Yedek {Host} sunucusunun kendi {Dir} klasörüne yazılır ve buradan okunamaz." +
        $" Bu Windows hesabına {AdminShare(Host, Dir)} yolu için erişim verin, işteki yedek klasörüne iki sunucunun da yazabildiği bir ağ yolu (UNC) yazın ya da işi doğrudan {Environment.MachineName} sunucusuna bağlayın.";

    // ---- SQL Server sunucu değiştirince bilgi

    private static string HostKey(Job job) => "sql_host_of_job:" + job.Id.ToString(CultureInfo.InvariantCulture);
    private static string HostSeenKey(Job job) => "sql_host_seen_of_job:" + job.Id.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// SQL Server önceki çalışmadan beri başka sunucuya geçtiyse (Always On yük devri) ne olduğu ve bilinen nedeni; geçmediyse
    /// null. Yük devri kendiliğinden olur, kimse fark etmeden günlerce sürebilir.
    /// </summary>
    public string? MovedText(Job job, DateTime now)
    {
        // İlk çalışmada önceki sunucu bilinmez. Klasör yerel sürücü yoluysa yedekler o güne dek bu bilgisayardan okunuyordu.
        var before = Db.GetSetting(HostKey(job)) ?? (Remote ? Environment.MachineName : Host);
        if (string.Equals(before, Host, StringComparison.OrdinalIgnoreCase)) return null;
        var oldest = now.AddDays(-7);
        var since = DateTime.TryParse(Db.GetSetting(HostSeenKey(job)), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var seen) && seen > oldest ? seen : oldest;
        var cause = ClusterEvents.Summary(ClusterEvents.Read(since));
        return $"SQL Server başka sunucuya geçti: önceden {before}, şimdi {Host}. " +
            (cause != null ? $"{Environment.MachineName} üzerindeki küme olayları: {cause}." : "Nedeni bu bilgisayarın olay günlüğünde yok; Failover Cluster Manager'da Cluster Events bölümüne bakın.") +
            $" Always On veritabanları artık {Host} üzerinde çalışıyor. Geçiş planlı değilse sunucu yöneticisine bildirin.";
    }

    /// <summary>Aynı geçiş bir kez bildirilir.</summary>
    public void Seen(Job job, DateTime now) => Db.SetSettings((HostKey(job), Host), (HostSeenKey(job), now.ToString("o", CultureInfo.InvariantCulture)));

    // ---- başka sunucuya bağlanınca listede olmayan veritabanları

    private static string ServerKey(Job job) => "sql_server_of_job:" + job.Id.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// İşin son 7 günde yedeklediği ama bağlanılan sunucuda olmayan veritabanları. Always On grubuna girmeyen veritabanı yalnızca
    /// kendi sunucusundadır; yük devrinden sonra "tüm veritabanları" seçimi onu sessizce atlıyordu. Sunucu değişmediyse
    /// veritabanı silinmiş demektir, uyarılmaz.
    /// </summary>
    public List<string> Missing(Job job, IEnumerable<string> all)
    {
        if (!job.DbAll) return new();   // seçilen veritabanı bulunamazsa iş zaten hata verir
        if (string.Equals(Db.GetSetting(ServerKey(job)) ?? Environment.MachineName, Host, StringComparison.OrdinalIgnoreCase)) return new();
        return NotIn(Recorded(job), all);
    }

    public static List<string> NotIn(IEnumerable<string> recorded, IEnumerable<string> databases)
    {
        var here = databases.Select(Cloud.SafeName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return recorded.Where(db => !here.Contains(db)).Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>İşin son günlerde bu türde yedeklediği veritabanlarının dosya adındaki adları.</summary>
    public static HashSet<string> Recorded(Job job, int days = 7)
    {
        var name = new Regex($@"(?:^|/)(?<db>[^/]+)_{Regex.Escape(job.DbType)}_\d{{8}}-\d{{6}}\.[A-Za-z0-9.]+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return Db.Query("SELECT DISTINCT path FROM backup_files WHERE job_id=$j AND created>=$s", r => r.GetString(0),
                ("$j", job.Id), ("$s", DateTime.Now.AddDays(-days).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)))
            .Select(p => name.Match(p)).Where(m => m.Success).Select(m => m.Groups["db"].Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Hiçbir veritabanı eksik değilken bağlanılan sunucu, sonraki karşılaştırma için yazılır.</summary>
    public void Remember(Job job) => Db.SetSetting(ServerKey(job), Host);

    public string MissingText(IReadOnlyCollection<string> missing) =>
        $"{missing.Count} veritabanı yedeklenmedi, çünkü bağlanılan sunucuda ({Host}) yok: {string.Join(", ", missing)}. Always On grubunda olmayan veritabanı yalnızca kendi sunucusundadır; onlar için doğrudan o sunucuya bağlanan bir iş kurun.";
}
