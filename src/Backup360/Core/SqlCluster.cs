using System.Data.Common;
using System.Net;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Backup360.Core;

/// <summary>İşin yedek aldığı bir SQL Server: bağlantısı, yedek klasörü ve bu çalışmada ondan alınacak veritabanları.</summary>
public sealed class SqlNode
{
    /// <summary>İşin bu sunucuya bağlanan kopyası; adresten başka her şey işle aynıdır.</summary>
    public required Job Job { get; init; }
    public required string Name { get; init; }
    public required SqlFolder Place { get; init; }
    public required List<DbInfo> All { get; init; }
    /// <summary>İşteki adresin o an bağladığı sunucu.</summary>
    public bool Connected { get; init; }
    /// <summary>Doluysa yedekler bu sunucunun diskinden okunamıyor; nedeni.</summary>
    public string? Unreadable { get; init; }
    public List<DbInfo> Chosen { get; } = new();
}

/// <summary>
/// İşin yedek alacağı sunucular. Dinleyici (listener) adresi yük devrinden sonra başka sunucuya bağlar: gruba girmeyen
/// veritabanları öteki sunucuda kalır, yedek dosyası da bu bilgisayardan okunamayabilir. Dinleyiciye bağlanan iş bu yüzden
/// kümedeki bütün sunucuları tanır ve her veritabanını bulunduğu, dosyası okunabilen sunucudan alır; SQL Server'ın o an
/// nerede çalıştığı sonucu değiştirmez. Doğrudan bir sunucuya bağlanan iş yalnızca o sunucuyu yedekler.
/// </summary>
public sealed class SqlCluster
{
    /// <summary>Testler içindir: işteki adresin arkasındaki sunucular. Doluyken sunucunun adı, bağlanılan adrestir.</summary>
    public static Func<Job, List<string>>? MembersOverride { get; set; }

    public List<SqlNode> Nodes { get; } = new();
    public List<string> Warnings { get; } = new();
    public List<string> Notes { get; } = new();
    /// <summary>Hiçbir sunucudan alınamayan Always On veritabanları ve nedeni.</summary>
    public List<(string Db, string Reason)> Failed { get; } = new();
    /// <summary>Doluysa hiçbir veritabanı yedeklenemez; nedeni.</summary>
    public string? Blocked { get; private set; }
    /// <summary>Always On grubundaki veritabanları.</summary>
    public HashSet<string> AgNames { get; } = new(StringComparer.OrdinalIgnoreCase);

    private readonly List<string> _members = new();
    private readonly HashSet<string> _suffixed = new(StringComparer.OrdinalIgnoreCase);
    private string _home = "";

    public bool Many => _members.Count > 1;
    public SqlNode? Connected => Nodes.FirstOrDefault(n => n.Connected);
    public bool Has(string db) => Nodes.Any(n => n.All.Any(d => string.Equals(d.Name, db, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Yedeğin adı. master gibi her sunucuda ayrı bulunan veritabanı, ana sunucu dışında sunucu adını da taşır
    /// ("master_SUNUCU2"); yoksa iki sunucunun yedekleri aynı öğe sayılır, saklama kuralı birini siler.
    /// Ana sunucu Backup360'ın çalıştığı sunucudur ve yük devriyle değişmez.
    /// </summary>
    public string Label(SqlNode node, string db) => _suffixed.Contains(node.Name + "\n" + db) ? Suffixed(node, db) : db;
    private static string Suffixed(SqlNode node, string db) => $"{db}_{Cloud.SafeName(node.Name)}";

    // ---- sunucuları bulma

    private static string MembersKey(Job job) => "sql_members_of_job:" + job.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static List<string> Remembered(Job job)
    {
        if (!job.DbAllServers || Db.GetSetting(MembersKey(job)) is not { Length: > 0 } text) return new();
        var lines = text.Split('\n');
        return lines[0] == job.DbServer ? lines[1..].ToList() : new();   // adres değiştiyse eski liste geçersizdir
    }

    /// <summary>İşteki adres sunucunun kendi adı mı, yoksa hangi sunucuya bağlayacağı değişebilen bir ad (dinleyici) mı?</summary>
    public static bool Follows(string address, IEnumerable<string> ownNames, IEnumerable<string> listenerIps)
    {
        var host = address.Trim();
        if (host.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)) host = host[4..];
        host = host.Split(',')[0].Split('\\')[0].Trim();
        if (IPAddress.TryParse(host, out _)) return listenerIps.Contains(host, StringComparer.OrdinalIgnoreCase);
        var label = host.Split('.')[0];
        if (label is "" or "(local)" || label.StartsWith("(localdb)", StringComparison.OrdinalIgnoreCase) || label.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return false;
        return !ownNames.Any(n => string.Equals(n.Split('\\')[0], label, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<List<string>> MembersAsync(Job job, CancellationToken ct)
    {
        if (!job.DbAllServers) return new();
        if (MembersOverride is { } known) return known(job);
        var (names, groups, ips, own) = (new List<string>(), new HashSet<string>(StringComparer.OrdinalIgnoreCase), new List<string>(), new List<string>());
        try
        {
            await using var c = await MsSql.OpenAsync(job, ct);
            async Task Read(string sql, Action<DbDataReader> row)
            {
                await using var cmd = new SqlCommand(sql, c);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) row(r);
            }
            void Add(DbDataReader r, ICollection<string> to) { for (var i = 0; i < r.FieldCount; i++) if (!r.IsDBNull(i)) to.Add(r.GetString(i)); }
            await Read("SELECT CAST(SERVERPROPERTY('MachineName') AS nvarchar(256)), CAST(SERVERPROPERTY('ComputerNamePhysicalNetBIOS') AS nvarchar(256)), CAST(SERVERPROPERTY('ServerName') AS nvarchar(256))", r => Add(r, own));
            await Read("SELECT DISTINCT replica_server_name FROM sys.availability_replicas", r => Add(r, names));
            await Read("SELECT name FROM sys.availability_groups", r => Add(r, groups));
            await Read("SELECT ip_address FROM sys.availability_group_listener_ip_addresses", r => Add(r, ips));
        }
        catch (SqlException) { return new(); }   // Always On görünümleri okunamıyorsa yalnızca bağlanılan sunucu yedeklenir
        // Dağıtılmış grupta "replika adı" başka bir grubun adıdır, sunucu değildir.
        names.RemoveAll(groups.Contains);
        return names.Count > 1 && Follows(job.DbServer, own, ips) ? names : new();
    }

    /// <summary>İşin, adı verilen sunucuya doğrudan bağlanan kopyası.</summary>
    private static Job JobFor(Job job, string server, bool withPort)
    {
        var copy = JsonSerializer.Deserialize<Job>(JsonSerializer.Serialize(job))!;
        (copy.DbServer, copy.DbMultiSubnet, copy.DbAgPolicy, copy.FullNow) = (server, false, "current", job.FullNow);
        if (!withPort) copy.DbPort = 0;
        return copy;
    }

    private static async Task<SqlNode> NodeAsync(Job job, bool connected, Func<string, Func<Task>, Task> patient, CancellationToken ct)
    {
        List<DbInfo> all = new();
        var (name, dir) = ("", "");
        SqlFolder? place = null;
        await patient("veritabanı listesi", async () => all = await MsSql.ListAsync(job, ct));
        await patient("yedek klasörü", async () => dir = await MsSql.BackupFolderAsync(job, ct));
        await patient("sunucu adı", async () => { name = MembersOverride != null ? job.DbServer : await MsSql.ServerNameAsync(job, ct); place = await SqlFolder.OpenAsync(job, dir, ct); });
        return new SqlNode { Job = job, Name = name, All = all, Place = place!, Connected = connected, Unreadable = await place!.WhyUnreadableAsync(job, ct) };
    }

    private static async Task<SqlNode> MemberAsync(Job job, string server, CancellationToken ct)
    {
        Task Once(string what, Func<Task> read) => SqlPatience.TryAsync(async () => { await read(); return true; }, what, new[] { TimeSpan.FromSeconds(10) }, _ => { }, ct);
        try { return await NodeAsync(JobFor(job, server, false), false, Once, ct); }
        catch (Exception e) when (e is SqlException or InvalidOperationException && job.DbPort > 0 && !server.Contains('\\'))
        {
            return await NodeAsync(JobFor(job, server, true), false, Once, ct);   // sunucular dinleyiciyle aynı özel portu kullanıyor olabilir
        }
    }

    /// <param name="patient">Bağlanılan sunucuya sorulan soruyu, meşgulse bekleyip yineleyen çağıran.</param>
    public static async Task<SqlCluster> OpenAsync(Job job, Func<string, Func<Task>, Task> patient, CancellationToken ct)
    {
        var cluster = new SqlCluster();
        try
        {
            var first = await NodeAsync(job, true, patient, ct);
            cluster.Nodes.Add(first);
            cluster._members.AddRange(await MembersAsync(job, ct));
            Db.SetSetting(MembersKey(job), cluster.Many ? job.DbServer + "\n" + string.Join('\n', cluster._members) : "");
        }
        // Dinleyici yanıt vermiyor: küme dağılmış olabilir. Sunucular önceki çalışmadan biliniyorsa doğrudan onlara bağlanılır.
        catch (Exception e) when (e is SqlException or InvalidOperationException && cluster.Nodes.Count == 0 && Remembered(job).Count > 1)
        {
            cluster._members.AddRange(Remembered(job));
            foreach (var server in cluster._members)
                try { cluster.Nodes.Add(await MemberAsync(job, server, ct)); }
                catch (Exception x) when (x is SqlException or InvalidOperationException) { cluster.Unreachable(server, x.Message); }
            if (cluster.Nodes.Count == 0) throw;
            cluster.Warnings.Add($"{job.DbServer} adresine bağlanılamadı, yedek doğrudan sunuculardan alınıyor: {string.Join(", ", cluster.Nodes.Select(n => n.Name))}. Neden: {e.Message}");
            cluster.Choose(job);
            return cluster;
        }
        if (cluster.Many)
            foreach (var server in cluster._members.Where(m => !string.Equals(m, cluster.Nodes[0].Name, StringComparison.OrdinalIgnoreCase)).ToList())
                try { cluster.Nodes.Add(await MemberAsync(job, server, ct)); }
                catch (Exception e) when (e is SqlException or InvalidOperationException) { cluster.Unreachable(server, e.Message); }
        cluster.Choose(job);
        return cluster;
    }

    private const string TurnOff = " Bu sunucuyu yedeklemek istemiyorsanız işin Veritabanı sekmesinde \"Bütün Always On sunucularından al\" kutusunu kapatın.";
    private readonly List<(string Server, string Reason)> _unreachable = new();
    private void Unreachable(string server, string reason) => _unreachable.Add((server, reason));

    // ---- hangi veritabanı hangi sunucudan

    /// <summary>Bağlanılmış sunucular için kararı verir; sunuculara yeniden bağlanmaz.</summary>
    public static SqlCluster Plan(Job job, IEnumerable<string> members, IEnumerable<SqlNode> nodes, params (string Server, string Reason)[] unreachable)
    {
        var cluster = new SqlCluster();
        cluster._members.AddRange(members);
        cluster.Nodes.AddRange(nodes);
        cluster._unreachable.AddRange(unreachable);
        cluster.Choose(job);
        return cluster;
    }

    private void Choose(Job job)
    {
        if (!Many)
        {
            var only = Nodes[0];
            only.Chosen.AddRange(MsSql.SelectForBackup(job, only.All));
            Blocked = only.Unreadable;
            if (Blocked != null) return;
            if (only.Place.Missing(job, only.All.Select(d => d.Name)) is { Count: > 0 } absent) Warnings.Add(only.Place.MissingText(absent));
            else only.Place.Remember(job);
            return;
        }

        _home = _members.FirstOrDefault(m => string.Equals(m.Split('\\')[0], Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            ?? _members.Order(StringComparer.OrdinalIgnoreCase).First();
        var scope = Nodes.ToDictionary(n => n, n => MsSql.SelectForBackup(job, n.All).ToList());
        foreach (var d in scope.Values.SelectMany(x => x).Where(d => d.InAg)) AgNames.Add(d.Name);

        var copies = new Dictionary<string, List<string>>();
        foreach (var name in AgNames.Order(StringComparer.OrdinalIgnoreCase))
        {
            var having = Nodes.Select(n => (Node: n, Info: scope[n].FirstOrDefault(d => d.InAg && string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase))))
                .Where(x => x.Info != null).Select(x => (x.Node, Info: x.Info!)).ToList();
            var best = having.Where(x => x.Node.Unreadable == null && AlwaysOn.Decide(x.Info, job.DbType, "current", job.DbCopyOnly).Kind == DecisionKind.Run)
                .OrderBy(x => job.DbAgPolicy == "preferred" && x.Info.Preferred ? 0 : 1).ThenBy(x => x.Node.Connected ? 0 : 1).ThenBy(x => x.Info.Role == "PRIMARY" ? 0 : 1).ToList();
            if (best.Count > 0)
            {
                best[0].Node.Chosen.Add(best[0].Info);
                if (Connected is { Unreadable: not null } && !best[0].Node.Connected) (copies.TryGetValue(best[0].Node.Name, out var l) ? l : copies[best[0].Node.Name] = new()).Add(name);
                continue;
            }
            var main = having.OrderBy(x => x.Node.Connected ? 0 : 1).First();
            if (main.Node.Unreadable is { } why) Failed.Add((name, why));
            else main.Node.Chosen.Add(main.Info);   // neden alınamadığını iş her zamanki gibi yazar
        }
        foreach (var (server, names) in copies)
            Notes.Add($"not: {Connected!.Name} sunucusunun yedek klasörü buradan okunamıyor; {names.Count} veritabanı {server} üzerindeki eşitlenen Always On kopyasından alınıyor.");

        // Gruba girmeyenler: her sunucu kendi veritabanlarını verir.
        var alone = scope.SelectMany(x => x.Value.Where(d => !d.InAg && !AgNames.Contains(d.Name)).Select(d => (Node: x.Key, Info: d))).GroupBy(x => x.Info.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var lostByNode = new Dictionary<SqlNode, List<string>>();
        var recorded = SqlFolder.Recorded(job);
        // Adresin bağlamadığı sunucuda tam yedeği olmayan veritabanının fark ve log yedeği alınamaz; log yedeği başka bir aracın
        // zincirini de böler. Orada yalnızca bu işin önceden yedeklediği (yük devrinden önce bağlanılan sunucudaki) veritabanları sürer.
        var known = job.DbType == "full" ? null : job.DbType == "log" ? SqlFolder.Recorded(job, 30) : Cloud.NewestFulls(Array.Empty<string>()).Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Usable(SqlNode n, DbInfo d) => n.Connected || !job.DbAll ||
            (string.Equals(d.State, "ONLINE", StringComparison.OrdinalIgnoreCase) && !(job.DbType == "log" && string.Equals(d.Recovery, "SIMPLE", StringComparison.OrdinalIgnoreCase))
             && (known == null || known.Contains(Cloud.SafeName(d.Name)) || known.Contains(Cloud.SafeName(Suffixed(n, d.Name)))));
        foreach (var skipped in alone.SelectMany(g => g).Where(x => !Usable(x.Node, x.Info)).GroupBy(x => x.Node))
            Notes.Add($"not: {skipped.Key.Name} üzerinde alınmayan veritabanları (çevrimdışı, SIMPLE ya da önceki yedeği yok): {string.Join(", ", skipped.Select(x => x.Info.Name))}.");
        foreach (var group in alone.Select(g => g.Where(x => Usable(x.Node, x.Info)).ToList()).Where(g => g.Count > 0))
        {
            var online = group.Where(x => string.Equals(x.Info.State, "ONLINE", StringComparison.OrdinalIgnoreCase)).ToList();
            var from = online.Count > 0 ? online : group.Take(1).ToList();
            foreach (var (node, info) in from)
            {
                if (!string.Equals(node.Name, _home, StringComparison.OrdinalIgnoreCase)
                    && (MsSql.IsSystem(info.Name) || from.Count > 1 || recorded.Contains(Cloud.SafeName(Suffixed(node, info.Name)))))
                    _suffixed.Add(node.Name + "\n" + info.Name);
                if (node.Unreadable == null) node.Chosen.Add(info);
                else (lostByNode.TryGetValue(node, out var l) ? l : lostByNode[node] = new()).Add(info.Name);
            }
        }
        foreach (var (node, names) in lostByNode)
            Warnings.Add($"{node.Name} sunucusundaki {names.Count} veritabanı yedeklenmedi: {string.Join(", ", names)}. {node.Unreadable}{(node.Connected || names.Any(n => !MsSql.IsSystem(n)) ? "" : TurnOff)}");

        var here = Nodes.SelectMany(n => n.All.SelectMany(d => new[] { d.Name, Suffixed(n, d.Name) }));
        var missing = _unreachable.Count > 0 && job.DbAll ? SqlFolder.NotIn(recorded, here) : new List<string>();
        foreach (var (server, reason) in _unreachable)
        {
            var text = $"{server} sunucusuna bağlanılamadı: {reason.Trim()}";
            if (missing.Count > 0) Warnings.Add($"{text} Son 7 günde yedeklenen {missing.Count} veritabanı bu yüzden alınmadı: {string.Join(", ", missing)}.");
            else if (job.DbSystem && job.DbType == "full") Warnings.Add($"{text} Bu sunucunun sistem veritabanları ve yalnızca orada duran veritabanları alınmadı.{TurnOff}");
            else Notes.Add("not: " + text);
        }
        if (_unreachable.Count == 0) Connected?.Place.Remember(job);
        if (Nodes.All(n => n.Chosen.Count == 0)) Blocked = Failed.Select(f => f.Reason).FirstOrDefault() ?? Nodes.Select(n => n.Unreadable).FirstOrDefault(x => x != null);

        Notes.Insert(0, "Always On sunucuları: " + string.Join("; ", Nodes.Select(n => $"{n.Name}{(n.Connected ? " (adresin bağladığı)" : "")}: {(n.Chosen.Count == 0 ? "alınacak veritabanı yok" : $"{n.Chosen.Count} veritabanı")}")) + ".");
        foreach (var n in Nodes.Where(n => !n.Connected && n.Chosen.Any(d => !d.InAg)))
            Notes.Add($"{n.Name} üzerinden, gruba girmediği için: {string.Join(", ", n.Chosen.Where(d => !d.InAg).Select(d => d.Name))}.");
    }
}
