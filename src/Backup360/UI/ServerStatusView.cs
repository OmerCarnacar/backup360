using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Backup360.Core;
using WUI = Wpf.Ui.Controls;

namespace Backup360.UI;

/// <summary>Bir SQL Server'ın panodaki anlık durumu. Ag: Always On yoksa null. Reports: okunamadıysa null.</summary>
public sealed record ServerStatus(string Server, AgSnapshot? Ag, IReadOnlyList<DbReport>? Reports, string? Error, DateTime Read);

/// <summary>
/// Panodaki iki canlı kart: Always On durumu (replikalar, eşitleme, gecikme) ve veritabanı durumu
/// (boyut, büyüme, dikkat isteyen veritabanları). Yalnızca özet gösterir; ayrıntı tıklanınca açılır.
/// </summary>
public static class ServerStatusView
{
    public const int MaxRows = 6;
    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");

    public static FrameworkElement Build(ServerStatus s, Action? openHealth = null, Action? openDatabases = null, bool animate = true)
    {
        var grid = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        var cards = new List<FrameworkElement>();
        if (s.Ag != null) cards.Add(AgCard(s, openHealth, animate));
        if (s.Reports != null) cards.Add(DbCard(s, openDatabases));
        if (cards.Count == 0) cards.Add(Card($"SQL Server · {s.Server}", ("Okunamadı", Fmt.Danger), new[] { Muted(s.Error ?? "Sunucu durumu okunamadı.") }, s.Read, null));
        for (var i = 0; i < cards.Count; i++)
        {
            if (i > 0) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(cards[i], i * 2);
            grid.Children.Add(cards[i]);
        }
        return grid;
    }

    /// <summary>Replika başına bir satır: rol, eşitleme kipi, eşit veritabanı sayısı ve en büyük gecikme.</summary>
    public static List<(string Replica, string Detail, Brush Brush)> ReplicaRows(AgSnapshot ag, List<AgIssue> issues, ICollection<string>? skipGroups = null)
    {
        var rows = new List<(string, string, Brush)>();
        foreach (var r in ag.Replicas.Where(r => skipGroups?.Contains(r.Group) != true).OrderBy(r => r.Group, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Role == "PRIMARY" ? 0 : 1).ThenBy(r => r.Replica, StringComparer.OrdinalIgnoreCase))
        {
            var dbs = ag.Databases.Where(d => d.Group == r.Group && d.Replica == r.Replica).ToList();
            var mine = issues.Where(i => i.Group == r.Group && (i.Subject == r.Replica || i.Subject.EndsWith(" @ " + r.Replica, StringComparison.Ordinal))).ToList();
            var brush = mine.Any(i => i.Level == Problems.Error) ? Fmt.Danger : mine.Count > 0 ? Fmt.Warning : Fmt.Success;
            var parts = new List<string>
            {
                r.Role switch { "PRIMARY" => "Birincil", "SECONDARY" => "İkincil", "RESOLVING" => "Rol belirsiz", _ => "Rol bilinmiyor" },
                r.Mode == "SYNCHRONOUS_COMMIT" ? "senkron" : "asenkron",
            };
            if (r.Connected == "DISCONNECTED") parts.Add("BAĞLI DEĞİL");
            if (dbs.Count > 0)
            {
                // Senkron replikada hedef SYNCHRONIZED, asenkronda SYNCHRONIZING'dir.
                var good = dbs.Count(d => !d.Suspended && (d.SyncState == "SYNCHRONIZED" || (r.Mode != "SYNCHRONOUS_COMMIT" && d.SyncState == "SYNCHRONIZING")));
                parts.Add($"{good}/{dbs.Count} veritabanı eşit");
                var suspended = dbs.Count(d => d.Suspended);
                if (suspended > 0) parts.Add($"{suspended} askıda");
                var lag = dbs.Select(d => AgHealth.Lag(ag, d)).Where(l => l != null).Select(l => l!.Value).DefaultIfEmpty().Max();
                if (r.Role != "PRIMARY" && lag >= TimeSpan.FromSeconds(1)) parts.Add("gecikme " + (lag.TotalSeconds < 60 ? $"{(int)lag.TotalSeconds} sn" : $"{(int)lag.TotalMinutes} dk"));
                var queue = dbs.Sum(d => d.SendQueueKb) + dbs.Sum(d => d.RedoQueueKb);
                if (r.Role != "PRIMARY" && queue >= 1024) parts.Add("kuyruk " + AgHealth.Mb(queue));
            }
            rows.Add((ag.Groups.Count > 1 ? $"{r.Group} · {r.Replica}" : r.Replica, string.Join(" · ", parts), brush));
        }
        return rows;
    }

    /// <summary>Bir düğümler arası bağlantı: aktif düğümden pasif düğüme veri akışı.</summary>
    public sealed record Link(string Group, string From, string To, string Label, Brush Brush, bool Flowing);

    /// <summary>
    /// Aktif (birincil) düğümden her pasif (ikincil) düğüme bir bağlantı. Flowing: veri gerçekten akıyor
    /// (bağlı, askıda değil, eşitleniyor); akmıyorsa şemada çizgi durur.
    /// </summary>
    public static List<Link> Links(AgSnapshot ag, List<AgIssue> issues)
    {
        var links = new List<Link>();
        foreach (var g in ag.Groups)
        {
            var primary = ag.Replicas.FirstOrDefault(r => r.Group == g.Group && r.Role == "PRIMARY");
            if (primary == null) continue;
            foreach (var r in ag.Replicas.Where(r => r.Group == g.Group && r.Role != "PRIMARY").OrderBy(r => r.Replica, StringComparer.OrdinalIgnoreCase))
            {
                var dbs = ag.Databases.Where(d => d.Group == r.Group && d.Replica == r.Replica).ToList();
                var sync = r.Mode == "SYNCHRONOUS_COMMIT";
                var stopped = dbs.Count(d => d.Suspended || d.SyncState == "NOT SYNCHRONIZING");
                var behind = sync ? dbs.Count(d => !d.Suspended && d.SyncState == "SYNCHRONIZING") : 0;
                var lag = dbs.Select(d => AgHealth.Lag(ag, d)).Where(l => l != null).Select(l => l!.Value).DefaultIfEmpty().Max();
                var mine = issues.Where(i => i.Group == r.Group && (i.Subject == r.Replica || i.Subject.EndsWith(" @ " + r.Replica, StringComparison.Ordinal))).ToList();
                var brush = mine.Any(i => i.Level == Problems.Error) ? Fmt.Danger : mine.Count > 0 ? Fmt.Warning : Fmt.Success;
                var state = r.Connected == "DISCONNECTED" ? "BAĞLI DEĞİL"
                    : dbs.Count > 0 && stopped == dbs.Count ? "akış durdu"
                    : stopped > 0 ? $"{stopped} veritabanında akış durdu"
                    : behind > 0 ? $"{behind} veritabanı yetişiyor"
                    : sync ? "eşit" : "eşitleniyor";
                if (r.Connected != "DISCONNECTED" && lag >= TimeSpan.FromSeconds(1)) state += " · gecikme " + (lag.TotalSeconds < 60 ? $"{(int)lag.TotalSeconds} sn" : $"{(int)lag.TotalMinutes} dk");
                var flowing = r.Connected != "DISCONNECTED" && (dbs.Count == 0 || stopped < dbs.Count);
                links.Add(new(g.Group, primary.Replica, r.Replica, (sync ? "senkron" : "asenkron") + " · " + state, brush, flowing));
            }
        }
        return links;
    }

    /// <summary>Düğüm şeması: solda aktif düğüm, sağda pasif düğümler; aradaki çizgide veri akış yönünde kayan kesikler.</summary>
    private static FrameworkElement Topology(AgSnapshot ag, string group, List<Link> links, List<AgIssue> issues, bool animate)
    {
        var primary = links[0].From;
        var primaryBad = issues.Where(i => i.Group == group && (i.Subject == primary || i.Subject.EndsWith(" @ " + primary, StringComparison.Ordinal))).ToList();
        var primaryBrush = primaryBad.Any(i => i.Level == Problems.Error) ? Fmt.Danger : primaryBad.Count > 0 ? Fmt.Warning : Fmt.Success;
        var grid = new Grid { Margin = new Thickness(0, 2, 0, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { MinWidth = 150 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        foreach (var _ in links) grid.RowDefinitions.Add(new RowDefinition());

        var count = ag.Databases.Count(d => d.Group == group && d.Replica == primary);
        var active = Node("AKTİF", primary, count > 0 ? $"{count} veritabanı" : "birincil", primaryBrush);
        active.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetRowSpan(active, links.Count);
        grid.Children.Add(active);

        for (var i = 0; i < links.Count; i++)
        {
            var link = links[i];
            var lane = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 4, 6, 4) };
            var label = new TextBlock { Text = link.Label, FontSize = 11.5, Foreground = link.Brush, HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = link.Label };
            lane.Children.Add(label);
            var wire = new Grid { Height = 10, Margin = new Thickness(0, 2, 0, 0) };
            var line = new System.Windows.Shapes.Line
            {
                X1 = 0, X2 = 1, Stretch = Stretch.Fill, Stroke = link.Brush, StrokeThickness = 2.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0),
                StrokeDashArray = link.Flowing ? new DoubleCollection { 3, 2 } : new DoubleCollection { 1, 3 }, Opacity = link.Flowing ? 1 : 0.55,
            };
            if (link.Flowing && animate)
                line.BeginAnimation(System.Windows.Shapes.Shape.StrokeDashOffsetProperty, new System.Windows.Media.Animation.DoubleAnimation(5, 0, TimeSpan.FromSeconds(0.7)) { RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever });
            wire.Children.Add(line);
            // Ok ucu akış yönünü gösterir; akış durduysa çarpı.
            wire.Children.Add(link.Flowing
                ? new System.Windows.Shapes.Polygon { Points = new PointCollection { new(0, 0), new(9, 5), new(0, 10) }, Fill = link.Brush, HorizontalAlignment = HorizontalAlignment.Right }
                : new TextBlock { Text = "✕", FontSize = 10, FontWeight = FontWeights.Bold, Foreground = link.Brush, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, -3, 0, 0) });
            lane.Children.Add(wire);
            Grid.SetRow(lane, i);
            Grid.SetColumn(lane, 1);
            grid.Children.Add(lane);

            var dbs = ag.Databases.Where(d => d.Group == group && d.Replica == link.To).ToList();
            var replica = ag.Replicas.First(r => r.Group == group && r.Replica == link.To);
            var good = dbs.Count(d => !d.Suspended && (d.SyncState == "SYNCHRONIZED" || (replica.Mode != "SYNCHRONOUS_COMMIT" && d.SyncState == "SYNCHRONIZING")));
            var passive = Node("PASİF", link.To, dbs.Count > 0 ? $"{good}/{dbs.Count} veritabanı eşit" : "ikincil", link.Brush);
            passive.Margin = new Thickness(0, 3, 0, 3);
            Grid.SetRow(passive, i);
            Grid.SetColumn(passive, 2);
            grid.Children.Add(passive);
        }
        return grid;
    }

    /// <summary>
    /// Gruptaki her veritabanının pasif düğümlerdeki eşitleme durumu; en kötü durum renk ve metni belirler.
    /// Sorunlular başta gelir.
    /// </summary>
    public static List<(string Database, string State, Brush Brush)> DatabaseStates(AgSnapshot ag, string group)
    {
        var modes = ag.Replicas.Where(r => r.Group == group).ToDictionary(r => r.Replica, r => r, StringComparer.OrdinalIgnoreCase);
        var list = new List<(string, string, Brush, int)>();
        foreach (var db in ag.Databases.Where(d => d.Group == group).GroupBy(d => d.Database, StringComparer.OrdinalIgnoreCase))
        {
            var parts = new List<string>();
            var worst = 0;
            foreach (var d in db.OrderBy(d => d.Replica, StringComparer.OrdinalIgnoreCase))
            {
                if (!modes.TryGetValue(d.Replica, out var r) || r.Role == "PRIMARY") continue;
                var (text, level) = r.Connected == "DISCONNECTED" ? ("bağlı değil", 2)
                    : d.Suspended ? ("askıda", 2)
                    : d.SyncState == "NOT SYNCHRONIZING" ? ("eşitlenmiyor", 2)
                    : d.SyncState == "SYNCHRONIZED" ? ("eşit", 0)
                    : r.Mode == "SYNCHRONOUS_COMMIT" ? ("yetişiyor", 1) : ("eşitleniyor", 0);
                if (AgHealth.Lag(ag, d) is { } lag && lag >= AgHealth.LagWarn) { text += $", {(int)lag.TotalMinutes} dk geride"; level = Math.Max(level, 1); }
                parts.Add($"{d.Replica}: {text}");
                worst = Math.Max(worst, level);
            }
            if (parts.Count > 0) list.Add((db.Key, string.Join(" · ", parts), worst == 2 ? Fmt.Danger : worst == 1 ? Fmt.Warning : Fmt.Success, worst));
        }
        return list.OrderByDescending(x => x.Item4).ThenBy(x => x.Item1, StringComparer.OrdinalIgnoreCase).Select(x => (x.Item1, x.Item2, x.Item3)).ToList();
    }

    public const int MaxDatabases = 40;

    /// <summary>Veritabanı başına renkli bir etiket; ayrıntı ipucunda. Sorunluların durumu etikette de yazar.</summary>
    private static FrameworkElement DatabaseChips(List<(string Database, string State, Brush Brush)> states)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
        var good = states.Count(s => ReferenceEquals(s.Brush, Fmt.Success));
        panel.Children.Add(Muted($"Eşitlenen veritabanları: {good}/{states.Count}", 12));
        var wrap = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        foreach (var (database, state, brush) in states.Take(MaxDatabases))
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            line.Children.Add(new Border { Width = 7, Height = 7, CornerRadius = new CornerRadius(4), Background = brush, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center });
            line.Children.Add(new TextBlock { Text = ReferenceEquals(brush, Fmt.Success) ? database : $"{database} ({state})", FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center });
            var chip = new Border { CornerRadius = new CornerRadius(9), Padding = new Thickness(7, 1, 8, 2), Margin = new Thickness(0, 0, 5, 4), BorderThickness = new Thickness(1), BorderBrush = brush, Child = line, ToolTip = $"{database} · {state}" };
            wrap.Children.Add(chip);
        }
        panel.Children.Add(wrap);
        if (states.Count > MaxDatabases) panel.Children.Add(Muted($"ve {states.Count - MaxDatabases} veritabanı daha; tümü Yedek Sağlığı sayfasında.", 11.5));
        return panel;
    }

    private static Border Node(string role, string name, string note, Brush brush)
    {
        var panel = new StackPanel();
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        head.Children.Add(new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Background = brush, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
        head.Children.Add(Muted(role, 10.5, VerticalAlignment.Center));
        panel.Children.Add(head);
        panel.Children.Add(new TextBlock { Text = name, FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 170 });
        panel.Children.Add(Muted(note, 11.5));
        var node = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1.5), BorderBrush = brush, Padding = new Thickness(10, 6, 12, 7), MinWidth = 120, Child = panel };
        node.SetResourceReference(Border.BackgroundProperty, "ControlFillColorSecondaryBrush");
        return node;
    }

    private static FrameworkElement AgCard(ServerStatus s, Action? open, bool animate)
    {
        var ag = s.Ag!;
        var issues = AgHealth.Evaluate(ag);
        var state = issues.Any(i => i.Level == Problems.Error) ? ("Sorunlu", Fmt.Danger) : issues.Count > 0 ? ("Uyarı", Fmt.Warning) : ("Sağlıklı", Fmt.Success);
        var body = new List<FrameworkElement>();
        // Birincil görünüyorsa düğüm şeması; görünmüyorsa (ikincile bağlıyken) replika satırları.
        var links = Links(ag, issues);
        var drawn = new HashSet<string>();
        foreach (var g in links.GroupBy(l => l.Group))
        {
            if (ag.Groups.Count > 1) body.Add(Muted(g.Key, 12));
            body.Add(Topology(ag, g.Key, g.ToList(), issues, animate));
            var states = DatabaseStates(ag, g.Key);
            if (states.Count > 0) body.Add(DatabaseChips(states));
            drawn.Add(g.Key);
        }
        foreach (var (replica, detail, brush) in ReplicaRows(ag, issues, drawn)) body.Add(Row(brush, replica, detail));
        foreach (var i in issues.OrderBy(i => i.Level == Problems.Error ? 0 : 1).Take(3))
            body.Add(Note($"{i.Subject}: {i.Message}", i.Level == Problems.Error ? Fmt.Danger : Fmt.Warning));
        if (issues.Count > 3) body.Add(Muted($"ve {issues.Count - 3} sorun daha; tümü Yedek Sağlığı sayfasında."));
        var groups = string.Join(", ", ag.Groups.Select(g => g.Group));
        return Card($"Always On · {(groups.Length > 0 ? groups : s.Server)}", state, body, s.Read, open);
    }

    private static FrameworkElement DbCard(ServerStatus s, Action? open)
    {
        var reports = s.Reports!;
        var sizes = reports.Select(r => r.Size).ToList();
        var high = reports.Count(r => r.Findings.Any(f => f.Priority == DbHealth.High));
        var medium = reports.Count(r => r.Findings.Count > 0 && r.Findings.All(f => f.Priority != DbHealth.High) && r.Findings.Any(f => f.Priority == DbHealth.Medium));
        var state = high > 0 ? ($"{high} veritabanı acil", Fmt.Danger) : medium > 0 ? ($"{medium} veritabanı uyarılı", Fmt.Warning) : ("Sağlıklı", Fmt.Success);
        var summary = $"{sizes.Count} veritabanı · Veri {Fmt.Size(sizes.Sum(d => d.DataBytes))} · Log {Fmt.Size(sizes.Sum(d => d.LogBytes))}";
        var growing = sizes.Where(d => d.DailyGrowth != null).ToList();
        if (growing.Count > 0) summary += $" · Günde {DbSizeView.Signed(growing.Sum(d => d.DailyGrowth!.Value))}";
        var body = new List<FrameworkElement> { Muted(summary, 12.5) };

        var attention = reports.Where(r => r.Findings.Any(f => f.Priority <= DbHealth.Medium))
            .OrderBy(r => r.Findings.Min(f => f.Priority)).ThenByDescending(r => r.Size.LogUsedPercent ?? 0).ThenBy(r => r.Size.Name, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var r in attention.Take(MaxRows))
        {
            var top = r.Findings.OrderBy(f => f.Priority).First();
            var log = r.Size.LogUsedPercent is { } p ? $"log %{DbSizeView.Percent(p)} · " : "";
            var more = r.Findings.Count > 1 ? $" (+{r.Findings.Count - 1})" : "";
            body.Add(Row(top.Priority == DbHealth.High ? Fmt.Danger : Fmt.Warning, r.Size.Name, log + top.Title + more));
        }
        if (attention.Count > MaxRows) body.Add(Muted($"ve {attention.Count - MaxRows} veritabanı daha; tümünü görmek için tıklayın."));
        if (attention.Count == 0) body.Add(Row(Fmt.Success, "Tümü", "yapılması gereken önemli bir şey yok"));
        return Card($"Veritabanları · {s.Server}", state, body, s.Read, open);
    }

    private static FrameworkElement Card(string title, (string Text, Brush Brush) state, IEnumerable<FrameworkElement> body, DateTime read, Action? open)
    {
        var panel = new StackPanel();
        var head = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        head.ColumnDefinitions.Add(new ColumnDefinition());
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.Children.Add(new TextBlock { Text = title, FontSize = 13.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        var chip = new Border
        {
            CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 1, 8, 2), Margin = new Thickness(8, 0, 8, 0), Background = state.Brush, VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = state.Text, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White },
        };
        Grid.SetColumn(chip, 1);
        head.Children.Add(chip);
        var time = Muted("anlık · " + read.ToString("HH:mm:ss", Tr), 11.5, VerticalAlignment.Center);
        Grid.SetColumn(time, 2);
        head.Children.Add(time);
        panel.Children.Add(head);
        foreach (var b in body) panel.Children.Add(b);
        var card = new WUI.Card { Padding = new Thickness(12, 10, 12, 10), VerticalAlignment = VerticalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Top, Content = panel };
        if (open != null)
        {
            card.Cursor = Cursors.Hand;
            card.ToolTip = "Ayrıntıları göster";
            card.MouseLeftButtonUp += (_, _) => open();
        }
        return card;
    }

    private static FrameworkElement Row(Brush brush, string name, string detail)
    {
        var grid = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MaxWidth = 220 });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.Children.Add(new Border { Width = 9, Height = 9, CornerRadius = new CornerRadius(5), Background = brush, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
        var label = new TextBlock { Text = name, FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);
        var text = Muted(detail, 12, VerticalAlignment.Center);
        text.TextWrapping = TextWrapping.NoWrap;
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        text.ToolTip = detail;
        Grid.SetColumn(text, 2);
        grid.Children.Add(text);
        return grid;
    }

    private static FrameworkElement Note(string text, Brush brush) =>
        new TextBlock { Text = text, FontSize = 12, Foreground = brush, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(17, 3, 0, 0) };

    private static TextBlock Muted(string text, double size = 12.5, VerticalAlignment align = VerticalAlignment.Top)
    {
        var t = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, VerticalAlignment = align };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        return t;
    }
}
