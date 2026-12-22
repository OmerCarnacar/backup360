using System.Globalization;
using Microsoft.Data.SqlClient;

namespace Backup360.Core;

public sealed record AgGroupState(string Group, string Primary, string Health);
public sealed record AgReplicaState(string Group, string Replica, string Role, string Connected, string Health, string Mode, string Failover);
/// <param name="CaughtUp">Gecikme yeniden ölçülünce kaybolmuş: o an yolda olan günlüktü, replika geride değil.</param>
public sealed record AgDatabaseState(string Group, string Replica, string Database, string SyncState, string Health,
    long SendQueueKb, long RedoQueueKb, DateTime? LastCommit, bool Suspended, string? SuspendReason, bool CaughtUp = false);

/// <summary>Sunucudaki Always On grupları, replikaları ve veritabanı replikalarının anlık durumu.</summary>
public sealed record AgSnapshot(string Server, List<AgGroupState> Groups, List<AgReplicaState> Replicas, List<AgDatabaseState> Databases);

public sealed record AgIssue(string Level, string Group, string Subject, string Message);

/// <summary>
/// Always On (Availability Group) sağlığı. Yedek, ancak replikalar eşitleniyorsa güvenilirdir: ikinciden alınan
/// yedek geride kalmış olabilir, askıya alınmış veri taşıma ya da kopuk replika yük devretmede veri kaybı demektir.
/// Hiçbir ayar değiştirilmez; yalnızca SQL Server'ın sistem görünümleri okunur.
/// </summary>
public static class AgHealth
{
    /// <summary>Uyarı eşikleri: gönderilmemiş günlük, uygulanmamış günlük ve olası veri kaybı süresi.</summary>
    public const long SendQueueWarnKb = 100 * 1024, RedoQueueWarnKb = 1024 * 1024;
    public static readonly TimeSpan LagWarn = TimeSpan.FromMinutes(5);

    private const string Query = """
        SELECT ag.name, ISNULL(ags.primary_replica, ''), ISNULL(ags.synchronization_health_desc, '')
        FROM sys.availability_groups ag
        LEFT JOIN sys.dm_hadr_availability_group_states ags ON ags.group_id = ag.group_id
        ORDER BY ag.name;

        SELECT ag.name, ar.replica_server_name, ISNULL(ars.role_desc, ''), ISNULL(ars.connected_state_desc, ''),
               ISNULL(ars.synchronization_health_desc, ''), ar.availability_mode_desc, ar.failover_mode_desc
        FROM sys.availability_replicas ar
        JOIN sys.availability_groups ag ON ag.group_id = ar.group_id
        LEFT JOIN sys.dm_hadr_availability_replica_states ars ON ars.replica_id = ar.replica_id
        ORDER BY ag.name, ar.replica_server_name;

        SELECT ag.name, ar.replica_server_name, COALESCE(adc.database_name, DB_NAME(drs.database_id), ''),
               ISNULL(drs.synchronization_state_desc, ''), ISNULL(drs.synchronization_health_desc, ''),
               ISNULL(drs.log_send_queue_size, 0), ISNULL(drs.redo_queue_size, 0), drs.last_commit_time,
               drs.is_suspended, drs.suspend_reason_desc
        FROM sys.dm_hadr_database_replica_states drs
        JOIN sys.availability_replicas ar ON ar.replica_id = drs.replica_id
        JOIN sys.availability_groups ag ON ag.group_id = drs.group_id
        LEFT JOIN sys.availability_databases_cluster adc ON adc.group_id = drs.group_id AND adc.group_database_id = drs.group_database_id
        ORDER BY ag.name, 3, ar.replica_server_name;
        """;

    /// <summary>Gecikme görülünce kaç kez ve ne arayla yeniden ölçüleceği.</summary>
    private const int Rereads = 3;
    private static readonly TimeSpan RereadPause = TimeSpan.FromSeconds(3);

    /// <summary>Always On kapalıysa ya da sunucuda grup yoksa null. Gecikme görünüyorsa birkaç saniye arayla yeniden ölçülür.</summary>
    public static Task<AgSnapshot?> ReadAsync(Job j, CancellationToken ct) => ConfirmAsync(() => ReadOnceAsync(j, ct), RereadPause, ct);

    /// <summary>
    /// Gecikmeyi yalnızca her ölçümde sürüyorsa gerçek sayar. Az kullanılan veritabanında son işlem dakikalar öncesine
    /// aittir; tam ölçüm anında birkaç KB günlük yoldaysa replika "15 dakika geride" görünüyor, her gece yanlış uyarı
    /// çıkıyordu. Askıya alınmış ya da eşitlenmeyen replika için beklenmez: orada gecikme gerçektir.
    /// </summary>
    public static async Task<AgSnapshot?> ConfirmAsync(Func<Task<AgSnapshot?>> read, TimeSpan pause, CancellationToken ct)
    {
        if (await read() is not { } last) return null;
        var caught = new HashSet<(string, string, string)>();
        static (string, string, string) Key(AgDatabaseState d) => (d.Group, d.Replica, d.Database);
        bool Doubtful(AgSnapshot s, AgDatabaseState d) => Moving(d) && !caught.Contains(Key(d)) && Lag(s, d) > LagWarn;
        for (var i = 0; i < Rereads; i++)
        {
            var behind = last.Databases.Where(d => Doubtful(last, d)).Select(Key).ToHashSet();
            if (behind.Count == 0) break;
            await Task.Delay(pause, ct);
            AgSnapshot? again;
            try { again = await read(); }
            catch (SqlException) when (!ct.IsCancellationRequested) { break; }   // ilk ölçüm geçerli kalır
            if (again == null) break;
            foreach (var d in again.Databases.Where(d => behind.Contains(Key(d)) && Moving(d) && Lag(again, d) <= LagWarn)) caught.Add(Key(d));
            // Yeni ölçümde ilk kez geride görünen de doğrulanmadan bildirilmez: döngü onun için sürer.
            last = again;
        }
        return last with { Databases = last.Databases.Select(d => caught.Contains(Key(d)) && Moving(d) ? d with { CaughtUp = true } : d).ToList() };
    }

    private static bool Moving(AgDatabaseState d) => !d.Suspended && d.SyncState is "SYNCHRONIZED" or "SYNCHRONIZING";

    private static async Task<AgSnapshot?> ReadOnceAsync(Job j, CancellationToken ct)
    {
        await using var c = await MsSql.OpenAsync(j, ct);
        await using (var probe = new SqlCommand("SELECT ISNULL(CAST(SERVERPROPERTY('IsHadrEnabled') AS int), 0)", c))
            if (Convert.ToInt32(await probe.ExecuteScalarAsync(ct)) != 1) return null;
        await using var cmd = new SqlCommand(Query, c);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var groups = new List<AgGroupState>();
        while (await r.ReadAsync(ct)) groups.Add(new(r.GetString(0), r.GetString(1), r.GetString(2)));
        await r.NextResultAsync(ct);
        var replicas = new List<AgReplicaState>();
        while (await r.ReadAsync(ct)) replicas.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6)));
        await r.NextResultAsync(ct);
        var databases = new List<AgDatabaseState>();
        while (await r.ReadAsync(ct))
            databases.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt64(5), r.GetInt64(6),
                r.IsDBNull(7) ? null : r.GetDateTime(7), !r.IsDBNull(8) && r.GetBoolean(8), r.IsDBNull(9) ? null : r.GetString(9)));
        return groups.Count == 0 ? null : new AgSnapshot(j.DbServer, groups, replicas, databases);
    }

    /// <summary>Bu sunucudaki (yerel) replikada veritabanının uygulanmayı bekleyen günlüğü (KB); Always On'da değilse null.</summary>
    public static async Task<long?> LocalRedoQueueKbAsync(Job j, string database, CancellationToken ct)
    {
        await using var c = await MsSql.OpenAsync(j, ct);
        await using var cmd = new SqlCommand("SELECT TOP 1 ISNULL(redo_queue_size, 0) FROM sys.dm_hadr_database_replica_states WHERE is_local = 1 AND database_id = DB_ID(@n)", c);
        cmd.Parameters.AddWithValue("@n", database);
        return await cmd.ExecuteScalarAsync(ct) is long kb ? kb : null;
    }

    /// <summary>Anlık durumdaki sorunlar; boşsa her şey sağlıklıdır.</summary>
    public static List<AgIssue> Evaluate(AgSnapshot s)
    {
        var issues = new List<AgIssue>();
        void Add(string level, string group, string subject, string message) => issues.Add(new(level, group, subject, message));

        foreach (var g in s.Groups)
        {
            if (g.Health == "NOT_HEALTHY") Add(Problems.Error, g.Group, g.Group, "Grup sağlıksız: replikalardan en az biri eşitlenmiyor ya da bağlı değil.");
            else if (g.Health == "PARTIALLY_HEALTHY") Add(Problems.Warning, g.Group, g.Group, "Grup kısmen sağlıklı: bazı replikalar hedeflenen eşitleme durumunda değil.");
            if (g.Primary.Length == 0 && s.Replicas.Any(r => r.Group == g.Group && r.Role.Length > 0))
                Add(Problems.Warning, g.Group, g.Group, "Birincil replika bu sunucudan görülemiyor; tam durum yalnızca birincil replikada okunabilir.");
        }

        foreach (var r in s.Replicas)
        {
            if (r.Connected == "DISCONNECTED") Add(Problems.Error, r.Group, r.Replica, "Replika bağlı değil: veri bu replikaya gönderilmiyor.");
            if (r.Role == "RESOLVING") Add(Problems.Error, r.Group, r.Replica, "Replika rolü belirsiz (RESOLVING): yük devretme sürüyor ya da küme sorunu var.");
            if (r.Health == "NOT_HEALTHY") Add(Problems.Error, r.Group, r.Replica, "Replika sağlıksız.");
            else if (r.Health == "PARTIALLY_HEALTHY") Add(Problems.Warning, r.Group, r.Replica, "Replika kısmen sağlıklı: veritabanlarından bazıları eşitlenmiyor.");
        }

        var primaries = s.Replicas.Where(r => r.Role == "PRIMARY").Select(r => (r.Group, r.Replica)).ToHashSet();
        foreach (var d in s.Databases)
        {
            var replica = s.Replicas.FirstOrDefault(r => r.Group == d.Group && r.Replica == d.Replica);
            var subject = $"{d.Database} @ {d.Replica}";
            var isPrimary = primaries.Contains((d.Group, d.Replica));
            if (d.Suspended)
                Add(Problems.Error, d.Group, subject, $"Veri taşıma askıya alınmış ({d.SuspendReason ?? "neden bilinmiyor"}). Replika geride kalıyor; ALTER DATABASE ... SET HADR RESUME ile sürdürün.");
            else if (!isPrimary && d.SyncState == "NOT SYNCHRONIZING")
                Add(Problems.Error, d.Group, subject, "Veritabanı eşitlenmiyor: bu replikadaki kopya güncel değil.");
            else if (!isPrimary && replica?.Mode == "SYNCHRONOUS_COMMIT" && d.SyncState == "SYNCHRONIZING")
                Add(Problems.Warning, d.Group, subject, "Senkron replika henüz eşitlenmedi (SYNCHRONIZING)" +
                    (replica.Failover == "AUTOMATIC" ? "; otomatik yük devretmeye hazır değil." : "."));
            else if (d.Health == "NOT_HEALTHY")
                Add(Problems.Error, d.Group, subject, "Veritabanı replikası sağlıksız.");

            if (d.SendQueueKb >= SendQueueWarnKb)
                Add(Problems.Warning, d.Group, subject, $"Gönderilmeyi bekleyen günlük {Mb(d.SendQueueKb)}: birincil çökerse bu kadar veri kaybolabilir.");
            if (d.RedoQueueKb >= RedoQueueWarnKb)
                Add(Problems.Warning, d.Group, subject, $"Uygulanmayı bekleyen günlük {Mb(d.RedoQueueKb)}: yük devretme ve bu replikadan alınan yedek gecikir.");

            if (!isPrimary && Lag(s, d) is { } lag && lag > LagWarn)
                Add(Problems.Warning, d.Group, subject, $"Replika birincilin {Minutes(lag)} gerisinde: bu replikadan yedek alınırsa o kadar eski veri içerir.");
        }
        return issues;
    }

    /// <summary>
    /// Birincildeki son işleme göre bu replikanın gecikmesi; birincilde ya da bilgi yoksa null. Gönderilmeyi ya da
    /// uygulanmayı bekleyen günlük yoksa eşitlenmekte olan replika birincille aynı veriyi taşır: gecikme sıfırdır. Önceden yalnızca iki
    /// son işlem zamanı karşılaştırılıyordu; az kullanılan veritabanında birincilin zamanı log yedeği gibi sistem
    /// işlemleriyle ilerliyor, replikada eksik veri olmadığı halde "15 dakika geride" uyarısı çıkıyordu.
    /// </summary>
    public static TimeSpan? Lag(AgSnapshot s, AgDatabaseState d)
    {
        var primary = s.Replicas.FirstOrDefault(r => r.Group == d.Group && r.Role == "PRIMARY")?.Replica;
        if (primary == null || primary == d.Replica || d.LastCommit is not { } mine) return null;
        // Askıya alınmış ya da eşitlenmeyen replikada kuyruk ölçülmez (sıfır görünür); orada gecikme gerçektir.
        if (Moving(d) && (d.CaughtUp || (d.SendQueueKb <= 0 && d.RedoQueueKb <= 0))) return TimeSpan.Zero;
        var theirs = s.Databases.FirstOrDefault(p => p.Group == d.Group && p.Database == d.Database && p.Replica == primary)?.LastCommit;
        return theirs is { } t ? (t > mine ? t - mine : TimeSpan.Zero) : null;
    }

    public static string Mb(long kb) => (kb / 1024.0).ToString("0.0", CultureInfo.GetCultureInfo("tr-TR")) + " MB";

    private static string Minutes(TimeSpan t) => t.TotalMinutes >= 120 ? $"{(int)t.TotalHours} saat" : $"{(int)t.TotalMinutes} dakika";
}
