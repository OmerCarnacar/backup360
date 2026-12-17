using System.Globalization;
using Microsoft.Data.SqlClient;

namespace Backup360.Core;

/// <summary>
/// Meşgul ya da o an ulaşılamayan SQL Server'da iş hemen bırakılmaz: geçici hatalarda beklenip yeniden denenir.
/// Gece yedeği, sunucunun birkaç dakikalık yoğunluğu ya da yük devretmesi yüzünden kaçmamalıdır.
/// </summary>
public static class SqlPatience
{
    /// <summary>Sistem görünümü sorgularının süre sınırı (saniye); yedek ve geri yükleme komutlarında sınır yoktur.</summary>
    public const int QuerySeconds = 120;

    // -2: süre aşımı · 1205/1222: kilit · 2, 53, 64, 121, 233, 258, 100xx, 11001: ağ · 921, 922, 976, 978, 983: açılıyor ya da rol değiştiriyor
    // 701, 8645, 8651: bellek yetersiz · 6005, 17142, 17187, 18401: kapanıyor ya da başlıyor
    private static readonly HashSet<int> Transient = new()
    {
        -2, -1, 2, 53, 64, 121, 233, 258, 1205, 1222, 10053, 10054, 10060, 10061, 11001, 701, 8645, 8651, 921, 922, 976, 978, 983, 6005, 17142, 17187, 18401,
    };

    public static bool IsTransient(SqlException e) => e.Errors.Cast<SqlError>().Any(x => Transient.Contains(x.Number));

    /// <summary>Denemeler arası beklemeler. Sık çalışan işte sıradaki çalışma yakındır, elle başlatılanda kullanıcı bekler: kısa tutulur.</summary>
    public static IReadOnlyList<TimeSpan> Waits(Job job) => job.Schedule.Type switch
    {
        "daily" or "weekly" => new[] { 1, 2, 5, 10, 15 }.Select(m => TimeSpan.FromMinutes(m)).ToList(),
        _ => new[] { 20, 60 }.Select(s => TimeSpan.FromSeconds(s)).ToList(),
    };

    /// <summary>Geçici hatada bekleyip yeniden dener. Kalıcı hata (yetki, parola) hemen bildirilir.</summary>
    public static async Task<T> TryAsync<T>(Func<Task<T>> action, string what, IReadOnlyList<TimeSpan> waits, Action<string> log, CancellationToken ct, Func<Task>? onFailure = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var result = await action();
                if (attempt > 0) log($"  SQL Server yanıt verdi ({attempt + 1}. deneme); iş sürüyor.");
                return result;
            }
            catch (SqlException e) when (IsTransient(e))
            {
                if (attempt == 0 && onFailure != null) await onFailure();
                if (attempt >= waits.Count)
                    throw new InvalidOperationException($"SQL Server yanıt vermedi: {what}, {attempt + 1} denemede de tamamlanamadı. Son hata: {e.Message}", e);
                var wait = waits[attempt];
                log($"  not: {what}: SQL Server yanıt vermedi ({e.Message.Trim()}). {(wait.TotalMinutes >= 1 ? $"{wait.TotalMinutes:0} dakika" : $"{wait.TotalSeconds:0} saniye")} sonra yeniden denenecek ({attempt + 1}/{waits.Count}).");
                await Task.Delay(wait, ct);
            }
        }
    }

    /// <summary>
    /// Sunucu yanıt vermediğinde nedenini günlüğe yazar: o anda en uzun süredir çalışan işlemler ve kilit bekleyenler.
    /// Okunamazsa sessizce geçilir; asıl iş bundan etkilenmez.
    /// </summary>
    public static async Task LogActivityAsync(Job job, Action<string> log, CancellationToken ct)
    {
        const string query = """
            SELECT TOP 6 CAST(r.session_id AS int), r.command, ISNULL(s.program_name, ''), CAST(r.total_elapsed_time / 1000 AS int), ISNULL(r.wait_type, ''), CAST(r.blocking_session_id AS int)
            FROM sys.dm_exec_requests r JOIN sys.dm_exec_sessions s ON s.session_id = r.session_id
            WHERE s.is_user_process = 1 AND r.session_id <> @@SPID
            ORDER BY r.total_elapsed_time DESC
            """;
        try
        {
            await using var c = await MsSql.OpenAsync(job, ct);
            await using var cmd = new SqlCommand(query, c) { CommandTimeout = 20 };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            var lines = new List<string>();
            while (await r.ReadAsync(ct))
                lines.Add($"    oturum {r.GetInt32(0)}: {r.GetString(1).Trim()}, {TimeSpan.FromSeconds(r.GetInt32(3)).ToString("c", CultureInfo.InvariantCulture)} süredir, program: {r.GetString(2).Trim()}" +
                    (r.GetString(4).Length > 0 ? $", bekliyor: {r.GetString(4)}" : "") + (r.GetInt32(5) > 0 ? $", {r.GetInt32(5)} numaralı oturum engelliyor" : ""));
            log(lines.Count == 0 ? "  Sunucuda o anda çalışan başka işlem görünmüyor." : "  Sunucuda o anda çalışan işlemler:");
            foreach (var line in lines) log(line);
        }
        catch (Exception e) when (e is SqlException or InvalidOperationException) { log("  not: sunucudaki işlemler okunamadı: " + e.Message.Trim()); }
    }
}
