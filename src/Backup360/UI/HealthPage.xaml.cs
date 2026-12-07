using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Backup360.Core;
using WUI = Wpf.Ui.Controls;

namespace Backup360.UI;

public sealed record AgRow(string Status, Brush Brush, string Group, string Replica, string Role, string Database, string Sync, string Send, string Redo, string Lag);

public sealed record RuleRow(string Job, string Score, Brush Brush, string Copies, string Media, string Offsite, string Immutable, string Verified, string Encrypted, string LastGood, string Todo);

public sealed record HealthRow(string Status, Brush Brush, string Job, string Target, string File, string Size, string Checked, string Detail);

public partial class HealthPage
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly ScheduleEditor _schedule;
    private bool _wasRunning;

    public HealthPage()
    {
        InitializeComponent();
        _schedule = new ScheduleEditor(TaskPlanner.AuditSchedule());
        ScheduleHost.Content = _schedule;
        DeepBox.IsChecked = Db.GetSetting("audit_deep") == "1";
        _timer.Tick += (_, _) => Poll();
        Loaded += (_, _) => { Reload(); _timer.Start(); _ = CheckAlwaysOnAsync(); };
        Unloaded += (_, _) => _timer.Stop();
    }

    private void Reload()
    {
        var files = Db.BackupFiles();
        Files.ItemsSource = files.OrderBy(f => f.Status == BackupAudit.Ok ? 1 : 0).ThenByDescending(f => f.Created).Select(f =>
        {
            var (text, brush) = f.Status switch
            {
                BackupAudit.Ok => ("Sağlam", Fmt.Success),
                BackupAudit.Missing => ("Eksik", Fmt.Danger),
                BackupAudit.Changed => ("Bozuk", Fmt.Danger),
                _ => ("Kontrol edilmedi", Fmt.Neutral),
            };
            return new HealthRow(text, brush, f.JobName, f.Target, f.Path, Fmt.Size(f.Size), f.LastCheck ?? "", f.Detail);
        }).ToList();
        TotalText.Text = files.Count.ToString();
        OkText.Text = files.Count(f => f.Status == BackupAudit.Ok).ToString();
        BadText.Text = files.Count(f => f.Status is BackupAudit.Changed or BackupAudit.Missing).ToString();
        LastText.Text = files.Select(f => f.LastCheck).Where(x => x != null).DefaultIfEmpty("—").Max()![..Math.Min(16, files.Select(f => f.LastCheck).Where(x => x != null).DefaultIfEmpty("—").Max()!.Length)];
        Empty.Visibility = files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        static string Mark(bool ok, string text = "") => (ok ? "✓" : "✗") + (text.Length > 0 ? " " + text : "");
        RuleGrid.ItemsSource = Compliance.Evaluate(DateTime.Now).OrderBy(r => r.Score).ThenBy(r => r.Job.Name).Select(r => new RuleRow(
            r.Job.Name, $"{r.Score}/5", r.Score == 5 ? Fmt.Success : r.Score >= 3 ? Fmt.Warning : Fmt.Danger,
            Mark(r.ThreeCopies, r.Copies.ToString()), Mark(r.TwoMedia, r.Media.ToString()), Mark(r.Offsite), Mark(r.Immutable), Mark(r.Verified), Mark(r.Encrypted),
            r.LastGood?.ToString("dd.MM.yyyy HH:mm") ?? "yok",
            r.Advice.Count == 0 ? "Tüm kurallar karşılanıyor." : string.Join(Environment.NewLine, r.Advice.Select(a => "• " + a)))).ToList();
    }

    /// <summary>SQL Server işlerinin sunucularındaki Always On gruplarını okur; grup yoksa bölüm gizli kalır.</summary>
    private async Task CheckAlwaysOnAsync()
    {
        var jobs = Db.Jobs().Where(j => j.Mode == "database" && j.DbEngine == "mssql")
            .DistinctBy(j => (j.DbServer.Trim().ToUpperInvariant(), j.DbPort, j.DbAuth, j.DbUser)).ToList();
        if (jobs.Count == 0) return;
        AgButton.IsEnabled = false;
        AgSummary.Text = "Always On durumu okunuyor...";
        var rows = new List<AgRow>();
        var notes = new List<string>();
        var found = false;
        foreach (var job in jobs)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                if (await Task.Run(() => AgHealth.ReadAsync(job, cts.Token)) is not { } ag) continue;
                found = true;
                var issues = AgHealth.Evaluate(ag);
                foreach (var i in issues) notes.Add($"{(i.Level == Problems.Error ? "HATA" : "Uyarı")} · {ag.Server} · {i.Group} · {i.Subject}: {i.Message}");
                foreach (var d in ag.Databases)
                {
                    var replica = ag.Replicas.FirstOrDefault(r => r.Group == d.Group && r.Replica == d.Replica);
                    var mine = issues.Where(i => i.Group == d.Group && (i.Subject == $"{d.Database} @ {d.Replica}" || i.Subject == d.Replica || i.Subject == d.Group)).ToList();
                    var (text, brush) = mine.Any(i => i.Level == Problems.Error) ? ("Sorunlu", Fmt.Danger) : mine.Count > 0 ? ("Uyarı", Fmt.Warning) : ("Sağlıklı", Fmt.Success);
                    var lag = AgHealth.Lag(ag, d);
                    rows.Add(new AgRow(text, brush, d.Group, d.Replica, replica?.Role ?? "", d.Database,
                        d.Suspended ? "ASKIDA" : d.SyncState, AgHealth.Mb(d.SendQueueKb), AgHealth.Mb(d.RedoQueueKb),
                        lag is { } l ? (l.TotalSeconds < 60 ? $"{(int)l.TotalSeconds} sn" : $"{(int)l.TotalMinutes} dk") : "—"));
                }
            }
            catch (Exception e) when (e is Microsoft.Data.SqlClient.SqlException or InvalidOperationException or OperationCanceledException)
            {
                notes.Add($"{job.DbServer}: Always On durumu okunamadı ({e.Message})");
            }
        }
        AgPanel.Visibility = found || notes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AgGrid.ItemsSource = rows;
        AgSummary.Text = notes.Count == 0 ? $"Tüm replikalar bağlı ve eşitleniyor. Son denetim: {DateTime.Now:HH:mm:ss}" : string.Join(Environment.NewLine, notes);
        AgButton.IsEnabled = true;
    }

    private async void Ag_Click(object sender, RoutedEventArgs e) => await CheckAlwaysOnAsync();

    private void Poll()
    {
        var state = LiveFiles.ReadAll().FirstOrDefault(s => s.Kind == "audit");
        var view = LivePanel.Children.OfType<ActivityView>().FirstOrDefault();
        if (state != null)
        {
            if (view == null) LivePanel.Children.Add(new ActivityView(state));
            else view.Update(state);
            _wasRunning = true;
            return;
        }
        if (view != null) LivePanel.Children.Remove(view);
        if (!_wasRunning) return;
        _wasRunning = false;
        Reload();
        if (Db.LastRun("audit", 0) is { } last)
        {
            var severity = last.Status switch { "success" => WUI.InfoBarSeverity.Success, "corrupt" or "failed" => WUI.InfoBarSeverity.Error, "warning" => WUI.InfoBarSeverity.Warning, _ => WUI.InfoBarSeverity.Informational };
            Notify(last.Detail, severity);
        }
    }

    private void Notify(string text, WUI.InfoBarSeverity severity)
    {
        Notice.Message = text;
        Notice.Severity = severity;
        Notice.IsOpen = true;
    }

    private void Start(bool deep)
    {
        if (_wasRunning) { Notify("Denetim zaten çalışıyor.", WUI.InfoBarSeverity.Informational); return; }
        _wasRunning = true;
        Launcher.StartAudit(deep);
        Notify(deep ? "Tam kontrol başladı; son yedekler indirilip açılacak." : "Hızlı kontrol başladı.", WUI.InfoBarSeverity.Informational);
    }

    private void Quick_Click(object sender, RoutedEventArgs e) => Start(false);
    private void Deep_Click(object sender, RoutedEventArgs e) => Start(true);

    private void Forget_Click(object sender, RoutedEventArgs e) => Ui.Guard(async () =>
    {
        if (!await Ui.Confirm("Eksik görünen yedekler listeden kaldırılsın mı? Hedefteki dosyalara dokunulmaz.")) return;
        Db.ForgetMissingBackups();
        Problems.ResolveMissingBackups();
        Reload();
    });

    private void SaveSchedule_Click(object sender, RoutedEventArgs e) => Ui.Guard(async () =>
    {
        await TaskPlanner.SaveAuditAsync(_schedule.Value, DeepBox.IsChecked == true);
        Notify("Otomatik denetim kaydedildi.", WUI.InfoBarSeverity.Success);
    });
}
