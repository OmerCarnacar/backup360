using System.Diagnostics.Eventing.Reader;
using System.Globalization;

namespace Backup360.Core;

/// <summary>
/// SQL Server'ın neden başka sunucuya geçtiğini Windows'un küme (Failover Cluster) olaylarından okur. Yalnızca bu
/// bilgisayarın Sistem günlüğüne bakar, hiçbir şey değiştirmez.
/// </summary>
public static class ClusterEvents
{
    private const string Provider = "Microsoft-Windows-FailoverClustering";

    /// <summary>Nedeni anlatan olaylar, açıklayıcı olandan başlayarak. 1205 ve 1254 bunların sonucudur, ayrıca yazılmaz.</summary>
    private static readonly (int Id, string Text)[] Known =
    {
        (1135, "bir sunucu kümeden çıkarıldı (ağ bağlantısı koptu ya da küme hizmeti durdu)"),
        (1177, "bu sunucu küme çoğunluğunu (quorum) kaybetti, küme hizmeti durdu"),
        (1564, "tanık paylaşımına (file share witness) ulaşılamadı"),
        (1069, "bir küme kaynağı hata verdi"),
    };

    /// <summary>Testler içindir.</summary>
    public static Func<DateTime, List<(DateTime Time, int Id)>>? ReadOverride { get; set; }

    public static List<(DateTime Time, int Id)> Read(DateTime since)
    {
        if (ReadOverride is { } fake) return fake(since);
        var found = new List<(DateTime, int)>();
        try
        {
            var ids = string.Join(" or ", Known.Select(k => "EventID=" + k.Id.ToString(CultureInfo.InvariantCulture)));
            var from = since.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.000'Z'", CultureInfo.InvariantCulture);
            using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, $"*[System[Provider[@Name='{Provider}'] and ({ids}) and TimeCreated[@SystemTime>='{from}']]]"));
            // Bağlantı gidip geliyorsa binlerce olay birikebilir; neden ilk olaylardadır.
            while (found.Count < 2000 && reader.ReadEvent() is { } e)
                using (e)
                    if (e.TimeCreated is { } time) found.Add((time, e.Id));
        }
        catch (Exception e) when (e is EventLogException or UnauthorizedAccessException) { }   // neden okunamadıysa bilgi nedensiz verilir
        return found;
    }

    /// <summary>"29.12 18:03: ...; 29.12 18:04: ..." biçiminde özet; olay yoksa null.</summary>
    public static string? Summary(IReadOnlyCollection<(DateTime Time, int Id)> events)
    {
        var lines = Known.Select(k => (k.Text, Times: events.Where(e => e.Id == k.Id).Select(e => e.Time).ToList())).Where(x => x.Times.Count > 0)
            .Select(x => (x.Text, First: x.Times.Min())).OrderBy(x => x.First)
            .Select(x => $"{x.First.ToString("dd.MM HH:mm", CultureInfo.InvariantCulture)} {x.Text}").ToList();
        return lines.Count == 0 ? null : string.Join("; ", lines);
    }
}
