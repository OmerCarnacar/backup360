using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Backup360.Core;
using WUI = Wpf.Ui.Controls;

namespace Backup360.UI;

/// <summary>
/// Yan menü rozetleri ve iş grupları. İş sayfalarının satırında iş sayısı görünür; çalışan iş varsa yeşil,
/// son çalışması başarısız iş varsa kırmızı olur. Birden fazla grubu olan sayfanın altında grupları listelenir;
/// gruba tıklayınca sayfa o grubun başına kayar.
/// </summary>
public partial class MainWindow
{
    private static readonly Brush BadgeNeutral = Fmt.Brush(100, 116, 139);
    private readonly System.Windows.Threading.DispatcherTimer _sidebarTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly Dictionary<WUI.NavigationViewItem, (string Label, Border Badge, TextBlock Text)> _badges = new();
    private readonly Dictionary<string, string> _groupKeys = new();
    private string? _latest;

    private (WUI.NavigationViewItem Item, string Section, Type Page)[] JobSections() =>
    [
        (NavFolder, "folder", typeof(FolderBackupPage)),
        (NavSql, "sql", typeof(SqlBackupPage)),
        (NavFolderSync, "folder-sync", typeof(FolderSyncPage)),
        (NavSqlSync, "sql-sync", typeof(SqlSyncPage)),
    ];

    private void StartSidebar()
    {
        foreach (var item in new[] { NavDash, NavFolder, NavSql, NavFolderSync, NavSqlSync, NavProblems, NavAbout }) Badge(item);
        _sidebarTimer.Tick += (_, _) => RefreshSidebar();
        _sidebarTimer.Start();
        Closed += (_, _) => _sidebarTimer.Stop();
        RefreshSidebar();
    }

    /// <summary>Satırın içeriğini "ad + rozet" düzenine çevirir; rozet boşken görünmez.</summary>
    private (string Label, Border Badge, TextBlock Text) Badge(WUI.NavigationViewItem item, string? label = null)
    {
        if (_badges.TryGetValue(item, out var made)) return made;
        label ??= item.Content as string ?? "";
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        var text = new TextBlock { FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center };
        var badge = new Border { CornerRadius = new CornerRadius(8), MinWidth = 20, Padding = new Thickness(6, 0, 6, 1), Margin = new Thickness(6, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, Child = text, Visibility = Visibility.Collapsed };
        Grid.SetColumn(badge, 1);
        row.Children.Add(badge);
        item.Content = row;
        return _badges[item] = (label, badge, text);
    }

    private void SetBadge(WUI.NavigationViewItem item, string text, Brush? color, string? tip = null)
    {
        var (_, badge, value) = Badge(item);
        badge.Visibility = text.Length > 0 && color != null ? Visibility.Visible : Visibility.Collapsed;
        value.Text = text;
        badge.Background = color;
        item.ToolTip = tip;
    }

    private void RefreshSidebar()
    {
        try
        {
            var jobs = Db.Jobs();
            var running = LiveFiles.ReadAll().Where(s => s.Kind == "job").Select(s => s.RefId).ToHashSet();
            var failing = jobs.Where(j => Db.LastRun("job", j.Id)?.Status is "failed" or "corrupt" or "ransomware").Select(j => j.Id).ToHashSet();

            foreach (var (item, section, page) in JobSections())
            {
                var mine = jobs.Where(j => JobsPageBase.SectionOf(j) == section).ToList();
                SetJobBadge(item, mine, running, failing);
                SyncGroups(item, section, page, mine, running, failing);
            }

            SetBadge(NavDash, running.Count > 0 ? running.Count.ToString() : "", running.Count > 0 ? Fmt.Success : null,
                running.Count > 0 ? $"{running.Count} iş şu an çalışıyor" : null);

            var (errors, warnings) = Problems.OpenCounts();
            SetBadge(NavProblems, errors + warnings > 0 ? (errors + warnings).ToString() : "", errors > 0 ? Fmt.Danger : warnings > 0 ? Fmt.Warning : null,
                errors + warnings > 0 ? $"{errors} hata, {warnings} uyarı" : null);

            SetBadge(NavAbout, _latest != null ? "Yeni" : "", _latest != null ? Fmt.Indigo : null, _latest != null ? $"Yeni sürüm var: {_latest}" : null);
        }
        catch (Exception e) when (e is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or IOException) { }
    }

    private void SetJobBadge(WUI.NavigationViewItem item, List<Job> jobs, HashSet<long> running, HashSet<long> failing)
    {
        var run = jobs.Count(j => running.Contains(j.Id));
        var fail = jobs.Count(j => failing.Contains(j.Id));
        var tip = $"{jobs.Count} iş" + (run > 0 ? $", {run} çalışıyor" : "") + (fail > 0 ? $", {fail} başarısız" : "");
        SetBadge(item, jobs.Count > 0 ? jobs.Count.ToString() : "", fail > 0 ? Fmt.Danger : run > 0 ? Fmt.Success : BadgeNeutral, tip);
    }

    /// <summary>Sayfanın gruplarını alt satır olarak gösterir; grup listesi değişmedikçe satırlar yeniden kurulmaz.</summary>
    private void SyncGroups(WUI.NavigationViewItem parent, string section, Type page, List<Job> jobs, HashSet<long> running, HashSet<long> failing)
    {
        var groups = jobs.GroupBy(j => j.Group, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (groups.Count < 2) groups.Clear();
        var key = string.Join("\n", groups.Select(g => g.Key));
        if (_groupKeys.GetValueOrDefault(section) != key)
        {
            _groupKeys[section] = key;
            foreach (var old in parent.MenuItems.OfType<WUI.NavigationViewItem>()) _badges.Remove(old);
            parent.MenuItems.Clear();
            foreach (var g in groups)
            {
                var child = new WUI.NavigationViewItem { FontSize = 12, Height = 28, MinHeight = 0, Tag = g.Key };
                Badge(child, g.Key);
                var name = g.Key;
                child.Click += (_, e) =>
                {
                    e.Handled = true;
                    if (!JobsPageBase.ShowGroup(section, name)) Nav.Navigate(page);
                };
                parent.MenuItems.Add(child);
            }
            parent.IsExpanded = groups.Count > 0;
            parent.Height = groups.Count > 0 ? double.NaN : 32;
        }
        foreach (var child in parent.MenuItems.OfType<WUI.NavigationViewItem>())
        {
            var mine = jobs.Where(j => string.Equals(j.Group, (string)child.Tag, StringComparison.OrdinalIgnoreCase)).ToList();
            SetJobBadge(child, mine, running, failing);
        }
    }

    private void ShowUpdateBadge(string latest)
    {
        _latest = latest;
        RefreshSidebar();
    }
}
