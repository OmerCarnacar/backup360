using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;

namespace Backup360.Core;

/// <summary>Yedek veya kaynak veritabanı bozuk: normal bir bağlantı hatasından ayrı bildirilir.</summary>
public sealed class BackupCorruptException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>Yedek alındı ama bu bilgisayardan okunamıyor: ayar sorunudur, yinelemek yalnızca sunucuyu yorar.</summary>
public sealed class BackupUnreachableException(string message) : IOException(message);

public static class BackupHealth
{
    // 3043: yedeklenirken bozuk sayfa · 3183/3189/3241-3243/3256: bozuk yedek kümesi · 823/824: disk veya sayfa bozulması
    private static readonly HashSet<int> CorruptionErrors = new() { 823, 824, 3043, 3183, 3189, 3241, 3242, 3243, 3256 };

    // 89xx: DBCC CHECKDB tutarlılık hataları (8921 yalnızca kaynak yetersizliğidir)
    public static bool IsCorruption(SqlException e) =>
        e.Errors.Cast<SqlError>().Any(x => CorruptionErrors.Contains(x.Number) || (x.Number is >= 8900 and <= 8999 && x.Number != 8921));
}

/// <summary>Bir veritabanının boyutları: veri dosyaları, günlük dosyası, günlüğün doluluğu (%) ve günlük büyüme (bayt/gün).</summary>
public sealed record DbSize(string Name, long DataBytes, long LogBytes, double? LogUsedPercent, long? DailyGrowth);

public sealed record DbInfo(string Name, string State, string Recovery, bool InAg, string? AgName, string? Role, string? SyncState, bool Preferred)
{
    public string Label => InAg ? $"{Name}   [Always On: {AgName} · {Role} · {SyncState}]" : Name;
}

public enum DecisionKind { Run, Skip, Warn, Fail }

public sealed record BackupDecision(DecisionKind Kind, bool CopyOnly, string Reason);

/// <summary>Bir veritabanının bu replikada, istenen türde yedeklenip yedeklenemeyeceğine karar verir.</summary>
public static class AlwaysOn
{
    public static BackupDecision Decide(DbInfo db, string type, string policy, bool copyOnlyFull)
    {
        var secondary = false;
        if (db.InAg)
        {
            if (policy == "preferred" && !db.Preferred)
                return new(DecisionKind.Skip, false, "Tercih edilen yedek replikası değil; yedeği diğer replika alır.");
            if (db.Role is not ("PRIMARY" or "SECONDARY"))
                return new(DecisionKind.Fail, false, $"Replika rolü belirsiz: {db.Role ?? "bilinmiyor"}.");
            secondary = db.Role == "SECONDARY";
            if (secondary)
            {
                if (type == "diff")
                    return new(DecisionKind.Fail, false, "Always On ikincil replikasında fark (differential) yedeği alınamaz. Birincil replikaya bağlanın.");
                if (db.SyncState is not ("SYNCHRONIZED" or "SYNCHRONIZING"))
                    return new(DecisionKind.Fail, false, $"Replika eşitlenmiyor ({db.SyncState ?? "bilinmiyor"}); ikincilden yedek alınamaz.");
            }
        }
        else if (!string.Equals(db.State, "ONLINE", StringComparison.OrdinalIgnoreCase))
        {
            return new(DecisionKind.Warn, false, $"Veritabanı çevrimiçi değil ({db.State}).");
        }

        if (type == "log" && string.Equals(db.Recovery, "SIMPLE", StringComparison.OrdinalIgnoreCase))
            return new(DecisionKind.Warn, false, "SIMPLE kurtarma modelinde günlük (log) yedeği alınamaz.");
        if (type == "diff" && string.Equals(db.Name, "master", StringComparison.OrdinalIgnoreCase))
            return new(DecisionKind.Warn, false, "master veritabanının fark yedeği alınamaz.");

        // İkincilde tam yedek yalnızca COPY_ONLY olabilir.
        return new(DecisionKind.Run, type == "full" && (secondary || copyOnlyFull), "");
    }
}

public static class MsSql
{
    private static readonly string[] SystemDbs = { "master", "model", "msdb", "tempdb" };

    private static string ConnectionString(Job j)
    {
        var b = new SqlConnectionStringBuilder
        {
            DataSource = j.DbPort > 0 ? $"{j.DbServer},{j.DbPort}" : j.DbServer,
            InitialCatalog = "master",
            IntegratedSecurity = j.DbAuth != "sql",
            Encrypt = SqlConnectionEncryptOption.Optional,
            TrustServerCertificate = true,
            ConnectTimeout = 20,
            CommandTimeout = SqlPatience.QuerySeconds,   // varsayılan 30 saniye meşgul sunucuda yetmiyor
            MultiSubnetFailover = j.DbMultiSubnet,
            ApplicationName = "Backup360",
            Pooling = false,
        };
        if (j.DbAuth == "sql")
        {
            b.UserID = j.DbUser;
            b.Password = Secrets.Unprotect(j.DbPasswordEnc) ?? "";
        }
        return b.ConnectionString;
    }

    public static async Task<SqlConnection> OpenAsync(Job j, CancellationToken ct)
    {
        var c = new SqlConnection(ConnectionString(j));
        await c.OpenAsync(ct);
        return c;
    }

    /// <summary>Veri dosyalarının toplam boyutu (bayt); büyük veritabanları önce yedeklensin diye.</summary>
    public static async Task<Dictionary<string, long>> DataSizesAsync(Job j, CancellationToken ct)
    {
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        await using var c = await OpenAsync(j, ct);
        await using var cmd = new SqlCommand("SELECT d.name, SUM(CAST(mf.size AS bigint)) * 8192 FROM sys.master_files mf JOIN sys.databases d ON d.database_id = mf.database_id WHERE mf.type = 0 GROUP BY d.name", c);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) result[r.GetString(0)] = r.GetInt64(1);
        return result;
    }

    private const string GrowthQuery = """
        WITH b AS (
            SELECT database_name, CAST(backup_size AS float) AS size, backup_finish_date AS at,
                   ROW_NUMBER() OVER (PARTITION BY database_name ORDER BY backup_finish_date) AS first_no,
                   ROW_NUMBER() OVER (PARTITION BY database_name ORDER BY backup_finish_date DESC) AS last_no
            FROM msdb.dbo.backupset
            WHERE type = 'D' AND backup_finish_date >= DATEADD(day, -60, GETDATE()))
        SELECT f.database_name, f.size, f.at, l.size, l.at
        FROM b f JOIN b l ON l.database_name = f.database_name AND l.last_no = 1
        WHERE f.first_no = 1
        """;

    /// <summary>
    /// İki tam yedek arasındaki boyut farkından günlük büyüme (bayt/gün). Aradaki süre bir günden kısaysa
    /// güvenilir bir oran çıkmaz, null döner. Küçülme negatif değerdir.
    /// </summary>
    public static long? DailyGrowth(double firstSize, DateTime first, double lastSize, DateTime last)
    {
        var days = (last - first).TotalDays;
        return days < 1 ? null : (long)((lastSize - firstSize) / days);
    }

    /// <summary>
    /// İşin veritabanlarının veri ve günlük (log) dosyası boyutları, günlüğün doluluğu ve günlük büyüme.
    /// Büyüme, SQL Server'ın yedek geçmişindeki (msdb) son 60 günün ilk ve son tam yedeğinden hesaplanır;
    /// geçmiş yoksa ya da okunamıyorsa null kalır. Büyükten küçüğe sıralıdır.
    /// </summary>
    public static async Task<List<DbSize>> SizesAsync(Job j, CancellationToken ct)
    {
        var names = Select(j, await ListAsync(j, ct)).Select(d => d.Name).ToList();
        var data = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var log = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var growth = new Dictionary<string, long?>(StringComparer.OrdinalIgnoreCase);
        await using (var c = await OpenAsync(j, ct))
        {
            await using (var cmd = new SqlCommand("SELECT d.name, mf.type, SUM(CAST(mf.size AS bigint)) * 8192 FROM sys.master_files mf JOIN sys.databases d ON d.database_id = mf.database_id WHERE mf.type IN (0, 1) GROUP BY d.name, mf.type", c))
            await using (var r = await cmd.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct)) (r.GetByte(1) == 0 ? data : log)[r.GetString(0)] = r.GetInt64(2);
            try
            {
                await using var cmd = new SqlCommand(GrowthQuery, c);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                    growth[r.GetString(0)] = DailyGrowth(r.GetDouble(1), r.GetDateTime(2), r.GetDouble(3), r.GetDateTime(4));
            }
            catch (SqlException) { }   // msdb okunamıyorsa büyüme gösterilmez
        }
        var states = new Dictionary<string, LogState>();
        try { states = await LogStatesAsync(j, ct); }
        catch (SqlException) { }
        return names.Select(n => new DbSize(n, data.GetValueOrDefault(n), log.GetValueOrDefault(n),
                states.TryGetValue(n, out var st) ? st.PercentUsed : null, growth.GetValueOrDefault(n)))
            .OrderByDescending(d => d.DataBytes + d.LogBytes).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private const string FilesQuery = """
        SELECT d.name, mf.name, mf.type, CAST(mf.size AS bigint) * 8192,
               CASE WHEN mf.max_size IN (-1, 268435456) THEN CAST(-1 AS bigint) ELSE CAST(mf.max_size AS bigint) * 8192 END,
               CASE WHEN mf.is_percent_growth = 1 THEN CAST(0 AS bigint) ELSE CAST(mf.growth AS bigint) * 8192 END,
               CASE WHEN mf.is_percent_growth = 1 THEN mf.growth ELSE 0 END,
               mf.physical_name, {0}
        FROM sys.databases d
        JOIN sys.master_files mf ON mf.database_id = d.database_id AND mf.type IN (0, 1)
        {1}
        ORDER BY d.name, mf.type, mf.file_id
        """;

    private const string FactsQuery = """
        SELECT d.name, d.state_desc, d.recovery_model_desc, d.is_auto_shrink_on, d.is_auto_close_on, d.page_verify_option_desc,
               d.is_auto_create_stats_on, d.is_auto_update_stats_on, d.create_date,
               CONVERT(datetime, DATABASEPROPERTYEX(d.name, 'LastGoodCheckDbTime')), {0}, {1}
        FROM sys.databases d
        """;

    /// <summary>
    /// İşin veritabanlarının tam görünümü: boyutlar, dosyalar (üst sınır, büyüme adımı, diskteki yer), ayarlar ve
    /// yapılması gerekenler. Yalnızca okur. Yetki eksikse okunamayan bölüm boş kalır, denetimin kalanı çalışır.
    /// Yedek tarihleri bağlanılan SQL Server'ın kaydından (msdb) gelir.
    /// </summary>
    public static async Task<List<DbReport>> ReportAsync(Job j, CancellationToken ct)
    {
        var sizes = await SizesAsync(j, ct);
        var inAg = (await ListAsync(j, ct)).Where(d => d.InAg).Select(d => d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var files = new Dictionary<string, List<DbFile>>(StringComparer.OrdinalIgnoreCase);
        var facts = new Dictionary<string, DbFacts>(StringComparer.OrdinalIgnoreCase);
        await using (var c = await OpenAsync(j, ct))
        {
            async Task ReadFiles(bool volumes)
            {
                files.Clear();
                var sql = string.Format(System.Globalization.CultureInfo.InvariantCulture, FilesQuery,
                    volumes ? "vs.available_bytes" : "CAST(NULL AS bigint)", volumes ? "OUTER APPLY sys.dm_os_volume_stats(mf.database_id, mf.file_id) vs" : "");
                await using var cmd = new SqlCommand(sql, c);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    if (!files.TryGetValue(r.GetString(0), out var list)) files[r.GetString(0)] = list = new();
                    list.Add(new DbFile(r.GetString(1), r.GetByte(2) == 1, r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), r.GetInt32(6), r.GetString(7), r.IsDBNull(8) ? null : r.GetInt64(8)));
                }
            }
            try { await ReadFiles(true); }
            catch (SqlException) { try { await ReadFiles(false); } catch (SqlException) { files.Clear(); } }

            async Task ReadFacts(bool history)
            {
                facts.Clear();
                var sql = string.Format(System.Globalization.CultureInfo.InvariantCulture, FactsQuery,
                    history ? "(SELECT MAX(b.backup_finish_date) FROM msdb.dbo.backupset b WHERE b.database_name = d.name AND b.type = 'D')" : "CAST(NULL AS datetime)",
                    history ? "(SELECT MAX(b.backup_finish_date) FROM msdb.dbo.backupset b WHERE b.database_name = d.name AND b.type = 'L')" : "CAST(NULL AS datetime)");
                await using var cmd = new SqlCommand(sql, c);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                DateTime? Date(int i) => r.IsDBNull(i) ? null : r.GetDateTime(i);
                while (await r.ReadAsync(ct))
                    facts[r.GetString(0)] = new DbFacts(r.GetString(0), r.GetString(1), r.GetString(2), r.GetBoolean(3), r.GetBoolean(4), r.IsDBNull(5) ? "" : r.GetString(5),
                        r.IsDBNull(6) || r.GetBoolean(6), r.IsDBNull(7) || r.GetBoolean(7), Date(10), Date(11), Date(9), r.GetDateTime(8), history);
            }
            try { await ReadFacts(true); }
            catch (SqlException) { try { await ReadFacts(false); } catch (SqlException) { facts.Clear(); } }
        }
        var states = new Dictionary<string, LogState>();
        try { states = await LogStatesAsync(j, ct); }
        catch (SqlException) { }

        var now = DateTime.Now;
        return sizes.Select(size =>
        {
            var list = (IReadOnlyList<DbFile>)(files.GetValueOrDefault(size.Name) ?? new());
            var fact = facts.GetValueOrDefault(size.Name);
            if (fact != null && inAg.Contains(size.Name)) fact = fact with { InAg = true };
            return new DbReport(size, list, fact, DbHealth.Evaluate(fact, size, states.GetValueOrDefault(size.Name), list, now));
        }).ToList();
    }

    /// <summary>
    /// Yedekleme sırası: büyükten küçüğe. En büyük veritabanının uzun süren gönderimi en başta başlar ve
    /// diğerleri sıkıştırılırken arka planda sürer; sona kalıp işi saatlerce uzatmaz. Boyutu bilinmeyen sona.
    /// </summary>
    public static List<DbInfo> LargestFirst(IEnumerable<DbInfo> dbs, IReadOnlyDictionary<string, long> sizes) =>
        dbs.OrderByDescending(d => sizes.TryGetValue(d.Name, out var s) ? s : -1).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// Veritabanının işlem günlüğü: doluluk yüzdesi, neden boşaltılamadığı (log_reuse_wait_desc) ve dosyanın
    /// büyüyüp büyüyemeyeceği. Büyüyebilen günlük %100 görünse de dolu değildir: SQL Server dosyayı büyütür ve
    /// yedek alınır. Büyüme durumu okunamazsa büyüyebilir sayılır; emin olunmadan yedek engellenmez.
    /// </summary>
    public sealed record LogState(double PercentUsed, string Wait, bool CanGrow = true);

    // Günlük dosyası büyüyemez: büyüme kapalı, üst sınıra ulaşmış ya da diskte bir büyüme adımı kadar yer yok.
    private const string LogGrowthQuery = """
        SELECT d.name,
               MAX(CASE WHEN mf.growth = 0 THEN 0
                        WHEN mf.max_size NOT IN (-1, 268435456) AND mf.size >= mf.max_size THEN 0
                        WHEN vs.available_bytes IS NOT NULL AND vs.available_bytes <
                             CASE WHEN mf.is_percent_growth = 1 THEN CAST(mf.size AS bigint) * 8192 * mf.growth / 100
                                  ELSE CAST(mf.growth AS bigint) * 8192 END THEN 0
                        ELSE 1 END)
        FROM sys.databases d
        JOIN sys.master_files mf ON mf.database_id = d.database_id AND mf.type = 1
        OUTER APPLY sys.dm_os_volume_stats(mf.database_id, mf.file_id) vs
        GROUP BY d.name
        """;

    /// <summary>
    /// Tüm veritabanlarının günlük doluluğu tek sorguda okunur. Yetki yoksa (VIEW SERVER STATE) boş döner;
    /// denetim yapılamaması yedeği durdurmaz.
    /// </summary>
    public static async Task<Dictionary<string, LogState>> LogStatesAsync(Job j, CancellationToken ct)
    {
        var result = new Dictionary<string, LogState>(StringComparer.OrdinalIgnoreCase);
        await using var c = await OpenAsync(j, ct);
        var waits = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using (var cmd = new SqlCommand("SELECT name, log_reuse_wait_desc FROM sys.databases", c))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) waits[r.GetString(0)] = r.IsDBNull(1) ? "" : r.GetString(1);
        // Tüm sürümlerde (Express ve LocalDB dahil) çalışır: Database Name, Log Size (MB), Log Space Used (%), Status.
        await using (var cmd = new SqlCommand("DBCC SQLPERF(LOGSPACE) WITH NO_INFOMSGS", c))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
            {
                var name = r.GetString(0);
                result[name] = new LogState(Convert.ToDouble(r.GetValue(2), System.Globalization.CultureInfo.InvariantCulture), waits.GetValueOrDefault(name, ""));
            }
        try
        {
            await using var cmd = new SqlCommand(LogGrowthQuery, c);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                if (result.TryGetValue(r.GetString(0), out var state) && !r.IsDBNull(1) && r.GetInt32(1) == 0)
                    result[r.GetString(0)] = state with { CanGrow = false };
        }
        catch (SqlException) { }   // yetki yoksa büyüyebilir sayılır
        return result;
    }

    public const double LogFullPercent = 99, LogWarnPercent = 90;

    /// <summary>
    /// Günlüğü dolu ve büyüyemeyen veritabanında tam/fark yedeği SQL Server'ın denetim noktasını (checkpoint) bekler,
    /// saatlerce asılı kalıp sonunda hata verir; diğer veritabanlarının yedeği de bu sürede bekler. Bu durumda yedek
    /// hiç başlatılmaz, hata hemen bildirilir. Günlük büyüyebiliyorsa yedek alınır, yalnızca uyarılır. Günlük
    /// yedeği günlüğü boşaltan işlemdir, onu asla engellemez.
    /// </summary>
    public static (bool Fail, string Message)? LogCheck(string db, LogState? state, string dbType)
    {
        if (state == null || dbType == "log") return null;
        var percent = state.PercentUsed.ToString("0.#", System.Globalization.CultureInfo.GetCultureInfo("tr-TR"));
        var reason = state.Wait is "" or "NOTHING" ? "" : $" due to '{state.Wait}'";
        if (state.PercentUsed >= LogFullPercent && !state.CanGrow)
            return (true, $"The transaction log for database '{db}' is full{reason} (%{percent} dolu, dosya büyüyemiyor). Yedek başlatılmadı: SQL Server bu durumda yedeği saatlerce bekletip sonunda hata veriyor.");
        if (state.PercentUsed >= LogWarnPercent && state.Wait is not ("" or "NOTHING" or "CHECKPOINT" or "OLDEST_PAGE"))
            return (false, $"işlem günlüğü %{percent} dolu ve boşaltılamıyor ({state.Wait}); dolarsa veritabanına yazılamaz ve yedek alınamaz." +
                (state.Wait == "LOG_BACKUP" ? " Bu veritabanı için düzenli log yedeği alın." : ""));
        return null;
    }

    private const string PlainQuery =
        "SELECT d.name, d.state_desc, d.recovery_model_desc, CAST(0 AS bit), CAST(NULL AS sysname), CAST(NULL AS nvarchar(60)), CAST(NULL AS nvarchar(60)), CAST(1 AS bit) FROM sys.databases d WHERE d.name <> 'tempdb' ORDER BY d.name";

    public const string AgQuery = """
        SELECT d.name, d.state_desc, d.recovery_model_desc,
               CAST(CASE WHEN d.replica_id IS NULL THEN 0 ELSE 1 END AS bit),
               ag.name, ars.role_desc, drs.synchronization_state_desc,
               CAST(CASE WHEN d.replica_id IS NULL THEN 1 ELSE sys.fn_hadr_backup_is_preferred_replica(d.name) END AS bit)
        FROM sys.databases d
        LEFT JOIN sys.dm_hadr_availability_replica_states ars ON ars.replica_id = d.replica_id AND ars.is_local = 1
        LEFT JOIN sys.availability_groups ag ON ag.group_id = ars.group_id
        LEFT JOIN sys.dm_hadr_database_replica_states drs ON drs.database_id = d.database_id AND drs.is_local = 1
        WHERE d.name <> 'tempdb' ORDER BY d.name
        """;

    public static async Task<List<DbInfo>> ListAsync(Job j, CancellationToken ct)
    {
        await using var c = await OpenAsync(j, ct);
        await using var probe = new SqlCommand("SELECT ISNULL(CAST(SERVERPROPERTY('IsHadrEnabled') AS int), 0)", c);
        var hadr = Convert.ToInt32(await probe.ExecuteScalarAsync(ct)) == 1;
        await using var cmd = new SqlCommand(hadr ? AgQuery : PlainQuery, c);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var list = new List<DbInfo>();
        while (await r.ReadAsync(ct))
            list.Add(new DbInfo(r.GetString(0), r.GetString(1), r.GetString(2), r.GetBoolean(3),
                r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6), r.GetBoolean(7)));
        return list;
    }

    public static IEnumerable<DbInfo> Select(Job j, List<DbInfo> all) =>
        j.DbAll ? all.Where(d => !SystemDbs.Contains(d.Name, StringComparer.OrdinalIgnoreCase)) : all.Where(d => j.DbNames.Contains(d.Name, StringComparer.OrdinalIgnoreCase));

    /// <summary>Yedek işinin veritabanları: seçilenler ve tam yedekte, işte kapatılmadıysa, sistem veritabanları.</summary>
    public static IEnumerable<DbInfo> SelectForBackup(Job j, List<DbInfo> all)
    {
        var chosen = Select(j, all).ToList();
        return j.DbSystem && j.DbType == "full" ? chosen.Concat(all.Where(d => IsAddedSystem(j, d.Name))) : chosen;
    }

    public static bool IsSystem(string name) => SystemDbs.Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>Kullanıcının tek tek seçmediği, işin kendiliğinden eklediği sistem veritabanı mı?</summary>
    public static bool IsAddedSystem(Job j, string name) =>
        SystemDbs.Contains(name, StringComparer.OrdinalIgnoreCase) && (j.DbAll || !j.DbNames.Contains(name, StringComparer.OrdinalIgnoreCase));

    /// <summary>Bağlanılan sunucunun adı. Sistem veritabanları sunucuya özeldir; dinleyici adresi hangi sunucu olduğunu söylemez.</summary>
    public static async Task<string> ServerNameAsync(Job j, CancellationToken ct)
    {
        await using var c = await OpenAsync(j, ct);
        await using var cmd = new SqlCommand("SELECT CAST(SERVERPROPERTY('ServerName') AS nvarchar(256))", c);
        return await cmd.ExecuteScalarAsync(ct) as string ?? j.DbServer;
    }

    /// <summary>
    /// Yedek master veritabanının mı? Başka adla geri yüklenen master'da DBCC CHECKDB, yedek sağlam olsa da hata verir
    /// (sunucuya ait kayıtlar yeni kopyayla eşleşmez); bu yüzden orada çalıştırılmaz. Sayfalar geri yüklemede CHECKSUM ile sınanır.
    /// </summary>
    private static async Task<bool> IsMasterAsync(SqlConnection c, string path, CancellationToken ct)
    {
        await using var header = new SqlCommand("RESTORE HEADERONLY FROM DISK = @p", c) { CommandTimeout = 0 };
        header.Parameters.AddWithValue("@p", path);
        await using var r = await header.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) && string.Equals(r["DatabaseName"] as string, "master", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Saldırılarda sık kullanılan zayıf SQL Server ayarlarını bildirir; hiçbir ayarı değiştirmez.</summary>
    public static async Task<List<string>> SecurityNotesAsync(Job j, CancellationToken ct)
    {
        var notes = new List<string>();
        if (string.Equals(j.DbUser, "sa", StringComparison.OrdinalIgnoreCase) && j.DbAuth == "sql")
            notes.Add("sa hesabı kullanılıyor: yalnızca yedek yetkili ayrı bir hesap daha güvenlidir.");
        try
        {
            await using var c = await OpenAsync(j, ct);
            await using var cmd = new SqlCommand("SELECT CAST(value_in_use AS int) FROM sys.configurations WHERE name = 'xp_cmdshell'", c);
            if (Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1)
                notes.Add("xp_cmdshell açık: saldırganların SQL üzerinden komut çalıştırmasına izin verir, kapatılması önerilir.");
        }
        catch (SqlException) { }
        return notes;
    }

    /// <summary>Bağlanılan hesabın yedekleme yetkisi olmadığı kesin olan veritabanları. Yetkisi belirlenemeyenler listeye girmez.</summary>
    public const string DeniedQuery = "SELECT name FROM sys.databases WHERE state = 0 AND ISNULL(IS_SRVROLEMEMBER('sysadmin'), 0) = 0 AND HAS_PERMS_BY_NAME(QUOTENAME(name), 'DATABASE', {0}) = 0";

    public static async Task<List<string>> DeniedBackupAsync(Job j, CancellationToken ct)
    {
        await using var c = await OpenAsync(j, ct);
        await using var cmd = new SqlCommand(string.Format(System.Globalization.CultureInfo.InvariantCulture, DeniedQuery, j.DbType == "log" ? "'BACKUP LOG'" : "'BACKUP DATABASE'"), c);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var names = new List<string>();
        while (await r.ReadAsync(ct)) names.Add(r.GetString(0));
        return names;
    }

    public static async Task<string> BackupFolderAsync(Job j, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(j.DbBackupDir)) return j.DbBackupDir.Trim();
        await using var c = await OpenAsync(j, ct);
        await using var cmd = new SqlCommand("SELECT CAST(SERVERPROPERTY('InstanceDefaultBackupPath') AS nvarchar(4000))", c);
        var path = await cmd.ExecuteScalarAsync(ct) as string;
        return string.IsNullOrWhiteSpace(path) ? throw new InvalidOperationException("Sunucunun varsayılan yedek klasörü okunamadı. İşte bir yedek klasörü belirtin.") : path;
    }

    private static string Quote(string name) => "[" + name.Replace("]", "]]") + "]";

    /// <summary>Komutu çalıştırırken ayrı bağlantıdan sunucunun bildirdiği yüzdeyi izler.</summary>
    private static async Task RunWithProgressAsync(Job j, string sql, string path, Action<int>? percent, CancellationToken ct)
    {
        // Yalnızca bağlantı yeniden denenir; yarıda kalan yedek komutu tekrarlanmaz.
        await using var c = await SqlPatience.TryAsync(() => OpenAsync(j, ct), "bağlantı", new[] { TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(60) }, _ => { }, ct);
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 0 };
        cmd.Parameters.AddWithValue("@p", path);
        var spid = c.ServerProcessId;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var monitor = MonitorAsync(j, spid, percent, stop.Token);
        try { await cmd.ExecuteNonQueryAsync(ct); }
        finally
        {
            stop.Cancel();
            try { await monitor; } catch (OperationCanceledException) { }
        }
    }

    private static async Task MonitorAsync(Job j, int spid, Action<int>? percent, CancellationToken ct)
    {
        if (percent == null) return;
        try
        {
            await using var c = await OpenAsync(j, ct);
            await using var cmd = new SqlCommand("SELECT percent_complete FROM sys.dm_exec_requests WHERE session_id = @s", c);
            cmd.Parameters.AddWithValue("@s", spid);
            while (!ct.IsCancellationRequested)
            {
                if (await cmd.ExecuteScalarAsync(ct) is float value) percent((int)value);
                await Task.Delay(700, ct);
            }
        }
        // Yüzde bilgisi yoksa yedek yine sürer; izleme bağlantısının hiçbir hatası alınmış yedeği başarısız yapmamalı.
        catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException)) { }
    }

    public static Task BackupAsync(Job j, DbInfo db, string type, bool copyOnly, string path, Action<int>? percent, CancellationToken ct, bool compress = false)
    {
        var kind = type == "log" ? "LOG" : "DATABASE";
        return RunWithProgressAsync(j, $"BACKUP {kind} {Quote(db.Name)} TO DISK = @p WITH {string.Join(", ", BackupOptions(type, copyOnly, compress))}", path, percent, ct);
    }

    /// <summary>
    /// Normalde sunucu tarafında sıkıştırılmaz: asıl sıkıştırmayı arşiv formatı en yüksek oranla yapar. Düşük etki
    /// modunda COMPRESSION açılır: SQL Server diske birkaç kat az yazar, arşivleyici de daha az veri okur.
    /// </summary>
    public static List<string> BackupOptions(string type, bool copyOnly, bool compress)
    {
        var options = new List<string> { "INIT", "FORMAT", "CHECKSUM" };
        if (type == "diff") options.Add("DIFFERENTIAL");
        if (copyOnly) options.Add("COPY_ONLY");
        if (compress) options.Add("COMPRESSION");
        return options;
    }

    /// <summary>Yedek sıkıştırması Express (ve LocalDB) dışındaki sürümlerde vardır.</summary>
    public static async Task<bool> SupportsCompressionAsync(Job j, CancellationToken ct)
    {
        await using var c = await OpenAsync(j, ct);
        await using var cmd = new SqlCommand("SELECT CAST(SERVERPROPERTY('EngineEdition') AS int)", c);
        return SupportsCompression(Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)));
    }

    /// <summary>
    /// Yedek dosyasını SQL Server sıkıştırmış mı? Ayara değil yedeğin başlığına bakılır: sunucunun "varsayılan olarak
    /// sıkıştır" ayarı da dosyayı sıkıştırabilir. Şifreli yedek de yeniden sıkışmaz.
    /// </summary>
    public static async Task<bool> IsCompressedAsync(Job j, string path, CancellationToken ct)
    {
        if (CompressedOverride is { } known) return known;
        await using var c = await OpenAsync(j, ct);
        await using var cmd = new SqlCommand("RESTORE HEADERONLY FROM DISK = @p", c) { CommandTimeout = 300 };
        cmd.Parameters.AddWithValue("@p", path);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return false;
        for (var i = 0; i < r.FieldCount; i++)
        {
            if (r.IsDBNull(i)) continue;
            if (r.GetName(i).Equals("Compressed", StringComparison.OrdinalIgnoreCase) && Convert.ToInt32(r.GetValue(i)) != 0) return true;
            if (r.GetName(i).Equals("EncryptorType", StringComparison.OrdinalIgnoreCase) && r.GetValue(i).ToString() is { Length: > 0 }) return true;
        }
        return false;
    }

    /// <summary>EngineEdition 4 = Express; diğer sürümler (Standard, Enterprise, Developer, bulut) sıkıştırır.</summary>
    public static bool SupportsCompression(int engineEdition) => engineEdition != 4;

    /// <summary>
    /// Yedeğin gerçekten açıldığını kanıtlar: geçici veritabanına geri yükler, DBCC CHECKDB çalıştırır ve siler.
    /// CHECKDB çalıştıysa true; master yedeğinde çalıştırılmaz.
    /// Üretim veritabanına dokunmaz; geçici olarak veritabanı kadar disk alanı kullanır.
    /// </summary>
    public static async Task<bool> RestoreTestAsync(Job j, string path, Action<int>? percent, CancellationToken ct)
    {
        var temp = "Backup360_Verify_" + Guid.NewGuid().ToString("N")[..10];
        await using var c = await OpenAsync(j, ct);

        string dataDir, logDir;
        await using (var folders = new SqlCommand("SELECT CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS nvarchar(4000)), CAST(SERVERPROPERTY('InstanceDefaultLogPath') AS nvarchar(4000))", c))
        await using (var r = await folders.ExecuteReaderAsync(ct))
        {
            await r.ReadAsync(ct);
            var fallback = Path.GetDirectoryName(path)!;
            dataDir = r.IsDBNull(0) || r.GetString(0).Length == 0 ? fallback : r.GetString(0);
            logDir = r.IsDBNull(1) || r.GetString(1).Length == 0 ? fallback : r.GetString(1);
        }

        var files = new List<(string Logical, string Type)>();
        await using (var list = new SqlCommand("RESTORE FILELISTONLY FROM DISK = @p", c) { CommandTimeout = 0 })
        {
            list.Parameters.AddWithValue("@p", path);
            await using var r = await list.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) files.Add(((string)r["LogicalName"], (string)r["Type"]));
        }

        var moves = new List<string>();
        await using var restore = new SqlCommand { Connection = c, CommandTimeout = 0 };
        restore.Parameters.AddWithValue("@p", path);
        for (var i = 0; i < files.Count; i++)
        {
            var (logical, type) = files[i];
            var target = type == "L" ? Path.Combine(logDir, $"{temp}_{i}.ldf") : Path.Combine(dataDir, type == "D" ? $"{temp}_{i}.mdf" : $"{temp}_{i}");
            restore.Parameters.AddWithValue($"@l{i}", logical);
            restore.Parameters.AddWithValue($"@t{i}", target);
            moves.Add($"MOVE @l{i} TO @t{i}");
        }
        restore.CommandText = $"RESTORE DATABASE {Quote(temp)} FROM DISK = @p WITH CHECKSUM, RECOVERY, {string.Join(", ", moves)}";

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var monitor = MonitorAsync(j, c.ServerProcessId, percent, stop.Token);
        try
        {
            await restore.ExecuteNonQueryAsync(ct);
            if (await IsMasterAsync(c, path, ct)) return false;
            await using var check = new SqlCommand($"DBCC CHECKDB ({Quote(temp)}) WITH NO_INFOMSGS, ALL_ERRORMSGS", c) { CommandTimeout = 0 };
            await check.ExecuteNonQueryAsync(ct);
            return true;
        }
        finally
        {
            stop.Cancel();
            try { await monitor; } catch (OperationCanceledException) { }
            await DropTempAsync(j, temp);
        }
    }

    /// <summary>Yedek zincirini yeni adla geri yükler ve DBCC CHECKDB ile doğrular. CHECKDB çalıştıysa true; master yedeğinde çalıştırılmaz.</summary>
    public static async Task<bool> RestoreAsNewAsync(Job j, IReadOnlyList<string> files, string newName, Action<int>? percent, CancellationToken ct)
    {
        await using var c = await OpenAsync(j, ct);
        string dataDir, logDir;
        await using (var folders = new SqlCommand("SELECT CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS nvarchar(4000)), CAST(SERVERPROPERTY('InstanceDefaultLogPath') AS nvarchar(4000))", c))
        await using (var r = await folders.ExecuteReaderAsync(ct))
        {
            await r.ReadAsync(ct);
            var fallback = Path.GetDirectoryName(files[0])!;
            dataDir = r.IsDBNull(0) || r.GetString(0).Length == 0 ? fallback : r.GetString(0);
            logDir = r.IsDBNull(1) || r.GetString(1).Length == 0 ? fallback : r.GetString(1);
        }

        var logical = new List<(string Name, string Type)>();
        await using (var list = new SqlCommand("RESTORE FILELISTONLY FROM DISK = @p", c) { CommandTimeout = 0 })
        {
            list.Parameters.AddWithValue("@p", files[0]);
            await using var r = await list.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) logical.Add(((string)r["LogicalName"], (string)r["Type"]));
        }

        static string Str(string s) => "N'" + s.Replace("'", "''") + "'";
        var stem = Cloud.SafeName(newName).Replace(' ', '_');
        var moves = logical.Select((f, i) => $"MOVE {Str(f.Name)} TO {Str(f.Type == "L" ? Path.Combine(logDir, $"{stem}_{i}.ldf") : Path.Combine(dataDir, f.Type == "D" ? $"{stem}_{i}.mdf" : $"{stem}_{i}"))}");
        var db = Quote(newName);
        var completed = false;
        try
        {
            for (var i = 0; i < files.Count; i++)
            {
                var isLog = files[i].EndsWith(".trn", StringComparison.OrdinalIgnoreCase);
                var options = new List<string> { "CHECKSUM", "NORECOVERY" };
                if (i == 0) options.AddRange(moves);
                try { await RunWithProgressAsync(j, $"RESTORE {(isLog ? "LOG" : "DATABASE")} {db} FROM DISK = @p WITH {string.Join(", ", options)}", files[i], percent, ct); }
                catch (SqlException e) when (isLog && e.Errors.Cast<SqlError>().Any(x => x.Number == 4326))
                {
                    // Tam yedek sürerken alınmış log yedeği: içindekiler tam yedekte zaten var, atlanır. Seçilen (son) log
                    // atlanıyorsa tam yedek o andan sonra alınmıştır: devam edilirse veritabanı seçilen zamana değil, tam
                    // yedeğin alındığı ana döner. Önceden bu sessizce "başarılı" bitiyordu.
                    if (i == files.Count - 1 && i > 0)
                        throw new InvalidOperationException($"Seçilen log noktası ({Path.GetFileName(files[i])}) tam yedekten öncesine ait; bu tam yedekle o ana dönülemez. Daha yeni bir log noktası seçin ya da daha eski bir tam yedeğin loglarını kullanın.", e);
                }
                catch (SqlException e) when (isLog && e.Errors.Cast<SqlError>().Any(x => x.Number == 4305))
                {
                    throw new InvalidOperationException($"Log yedekleri arasında boşluk var; {Path.GetFileName(files[i])} uygulanamadı. Daha eski bir log noktasını ya da tam yedeği seçin. ({e.Message})", e);
                }
            }
            await using (var finish = new SqlCommand($"RESTORE DATABASE {db} WITH RECOVERY", c) { CommandTimeout = 0 }) await finish.ExecuteNonQueryAsync(ct);
            var master = await IsMasterAsync(c, files[0], ct);
            if (!master)
                await using (var check = new SqlCommand($"DBCC CHECKDB ({db}) WITH NO_INFOMSGS, ALL_ERRORMSGS", c) { CommandTimeout = 0 }) await check.ExecuteNonQueryAsync(ct);
            completed = true;
            return !master;
        }
        catch (SqlException e) when (BackupHealth.IsCorruption(e))
        {
            throw new BackupCorruptException($"Yedek bozuk, geri yüklenemedi: {e.Message}", e);
        }
        finally
        {
            if (!completed) await DropTempAsync(j, newName);
        }
    }

    /// <summary>Geçici veritabanını her durumda kaldırır; iptal edilse de sunucuda iz bırakmaz.</summary>
    private static async Task DropTempAsync(Job j, string temp)
    {
        try
        {
            await using var c = await OpenAsync(j, CancellationToken.None);
            await using var drop = new SqlCommand($"IF DB_ID(N'{temp}') IS NOT NULL BEGIN ALTER DATABASE {Quote(temp)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {Quote(temp)}; END", c) { CommandTimeout = 120 };
            await drop.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch (SqlException) { }
    }

    /// <summary>Testler için: LocalDB yedeği sıkıştıramaz, sıkıştırılmış sayılması gereken yollar böyle sınanır.</summary>
    public static bool? CompressedOverride { get; set; }

    public static Task VerifyAsync(Job j, string path, Action<int>? percent, CancellationToken ct) =>
        RunWithProgressAsync(j, "RESTORE VERIFYONLY FROM DISK = @p WITH CHECKSUM", path, percent, ct);
}

public static class MySqlEngine
{
    private static readonly string[] SystemDbs = { "information_schema", "performance_schema", "mysql", "sys" };

    public static string? BinDir()
    {
        var env = Environment.GetEnvironmentVariable("BACKUP360_MYSQL_BIN");
        if (!string.IsNullOrEmpty(env) && File.Exists(Path.Combine(env, "mysqldump.exe"))) return env;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            if (File.Exists(Path.Combine(dir.Trim(), "mysqldump.exe"))) return dir.Trim();
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var roots = new[] { Path.Combine(pf, "MySQL"), pf, @"C:\xampp", @"C:\wamp64\bin\mysql" };
        foreach (var root in roots.Where(Directory.Exists))
            foreach (var dir in Directory.GetDirectories(root).Where(d => Path.GetFileName(d).StartsWith("MySQL", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(d).StartsWith("MariaDB", StringComparison.OrdinalIgnoreCase)).OrderByDescending(d => d))
                if (File.Exists(Path.Combine(dir, "bin", "mysqldump.exe"))) return Path.Combine(dir, "bin");
        return null;
    }

    private static string Bin(string exe)
    {
        var dir = BinDir() ?? throw new InvalidOperationException("mysqldump bulunamadı. MySQL veya MariaDB istemci araçlarını kurun.");
        return Path.Combine(dir, exe);
    }

    private static string Escape(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>Parola komut satırında görünmesin diye geçici seçenek dosyasıyla verilir.</summary>
    private static string WriteOptions(Job j, string work)
    {
        var path = Path.Combine(work, $"my-{Guid.NewGuid():N}.cnf");
        var text = new StringBuilder("[client]\n");
        text.Append($"host={Escape(j.DbServer)}\n");
        if (j.DbPort > 0) text.Append($"port={j.DbPort}\n");
        text.Append($"user={Escape(j.DbUser)}\n");
        var password = Secrets.Unprotect(j.DbPasswordEnc);
        if (!string.IsNullOrEmpty(password)) text.Append($"password={Escape(password)}\n");
        File.WriteAllText(path, text.ToString(), new UTF8Encoding(false));
        return path;
    }

    public static async Task<List<string>> ListAsync(Job j, CancellationToken ct)
    {
        var work = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "Backup360", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var options = WriteOptions(j, work);
            var (code, text) = await Proc.RunAsync(Bin("mysql.exe"), new[] { "--defaults-extra-file=" + options, "-N", "-B", "-e", "SHOW DATABASES" }, null, ct);
            if (code != 0) throw new IOException("MySQL bağlantısı kurulamadı: " + text.Trim());
            return text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(n => !SystemDbs.Contains(n, StringComparer.OrdinalIgnoreCase)).OrderBy(n => n).ToList();
        }
        finally { Paths.TryDeleteTree(work); }
    }

    /// <summary>Dökümü yeni veritabanı adına yönlendirip yükler.</summary>
    public static async Task RestoreAsNewAsync(Job j, string dump, string newName, string work, CancellationToken ct)
    {
        if ((await ListAsync(j, ct)).Contains(newName, StringComparer.OrdinalIgnoreCase)) throw new ArgumentException($"{newName} adında veritabanı zaten var; üzerine yazılmaz.");
        var rewritten = Path.Combine(work, "yonlendirilmis.sql");
        using (var reader = new StreamReader(dump, new UTF8Encoding(false)))
        await using (var writer = new StreamWriter(rewritten, false, new UTF8Encoding(false)))
        {
            string? line;
            while ((line = await reader.ReadLineAsync(ct)) != null)
            {
                if (line.StartsWith("CREATE DATABASE", StringComparison.OrdinalIgnoreCase) || line.StartsWith("USE `", StringComparison.Ordinal))
                    line = System.Text.RegularExpressions.Regex.Replace(line, "`[^`]+`", "`" + newName.Replace("`", "``") + "`");
                await writer.WriteLineAsync(line);
            }
        }
        var options = WriteOptions(j, work);
        try
        {
            var (code, text) = await Proc.RunAsync(Bin("mysql.exe"), new[] { "--defaults-extra-file=" + options, "--default-character-set=utf8mb4", "-e", "source " + rewritten.Replace('\\', '/') }, null, ct);
            if (code != 0) throw new IOException("MySQL geri yüklenemedi: " + text.Trim());
        }
        finally { File.Delete(options); }
    }

    public static async Task DumpAsync(Job j, string database, string path, string work, CancellationToken ct)
    {
        var options = WriteOptions(j, work);
        try
        {
            var (code, text) = await Proc.RunAsync(Bin("mysqldump.exe"), new[]
            {
                "--defaults-extra-file=" + options, "--single-transaction", "--routines", "--events", "--triggers", "--hex-blob",
                "--default-character-set=utf8mb4", "--result-file=" + path, "--databases", ClientTools.Argument(database),
            }, null, ct);
            if (code != 0) throw new IOException($"mysqldump hata verdi (kod {code}): {text.Trim()}");
        }
        finally { File.Delete(options); }

        // mysqldump yarıda kalırsa bu satır yazılmaz.
        using var f = File.OpenRead(path);
        f.Seek(Math.Max(0, f.Length - 256), SeekOrigin.Begin);
        using var r = new StreamReader(f);
        if (!r.ReadToEnd().Contains("Dump completed")) throw new BackupCorruptException("MySQL dökümü eksik: tamamlanma satırı yok.");
    }
}

public static class SqliteEngine
{
    /// <summary>SQLite çevrimiçi yedek API'si kullanılır: uygulama veritabanına yazarken de tutarlı kopya alınır.</summary>
    public static void Backup(string source, string destination)
    {
        if (!File.Exists(source)) throw new FileNotFoundException("SQLite dosyası bulunamadı: " + source);
        try { Copy(source, destination); }
        catch (SqliteException e) when (e.SqliteErrorCode is 11 or 26)
        {
            throw new BackupCorruptException($"SQLite dosyası bozuk: {source}", e);
        }
    }

    private static void Copy(string source, string destination)
    {
        using (var from = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = source, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        using (var to = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = destination, Pooling = false }.ToString()))
        {
            from.Open();
            to.Open();
            from.BackupDatabase(to);
        }
        using var check = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = destination, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        check.Open();
        using var cmd = check.CreateCommand();
        cmd.CommandText = "PRAGMA integrity_check";
        var result = cmd.ExecuteScalar() as string;
        if (result != "ok") throw new BackupCorruptException("SQLite bütünlük denetimi başarısız: " + result);
    }
}
