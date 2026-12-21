using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Backup360.Core;
using Microsoft.Win32;

namespace Backup360.UI;

public partial class SettingsPage
{
    private static readonly string[] Securities = { "auto", "ssl", "starttls", "none" };
    private bool _loading;

    public SettingsPage()
    {
        InitializeComponent();
        Loaded += (_, _) => Reload();
        foreach (var (key, label, color) in ThemeService.Accents)
        {
            var dot = new Button { Width = 34, Height = 34, Margin = new Thickness(0, 0, 8, 0), ToolTip = label, Padding = new Thickness(0), Background = Brushes.Transparent, BorderThickness = new Thickness(0), Content = new Ellipse { Width = 24, Height = 24, Fill = new SolidColorBrush(color) } };
            dot.Click += (_, _) => ThemeService.Set(ThemeService.Mode, key);
            AccentRow.Children.Add(dot);
        }
    }

    private void ShowLogon()
    {
        var on = TaskPlanner.RunsLoggedOff;
        LogonState.Text = on
            ? $"Görevler oturum kapalıyken de çalışıyor ({TaskPlanner.CurrentAccount})."
            : $"Görevler yalnızca {TaskPlanner.CurrentAccount} oturum açıkken çalışıyor. Sunucuda oturum kapatılırsa yedek alınmaz.";
        LogonState.Foreground = on ? Fmt.Success : Fmt.Warning;
        LogonOffButton.IsEnabled = on;
    }

    private async Task ApplyLogonAsync(string? password, string done)
    {
        LogonResult.Text = "Görevler yeniden kaydediliyor...";
        LogonResult.ClearValue(TextBlock.ForegroundProperty);
        IsEnabled = false;
        try
        {
            await TaskPlanner.SetLogonAsync(password);
            LogonPass.Password = "";
            LogonResult.Text = done;
            LogonResult.Foreground = Fmt.Success;
        }
        catch (InvalidOperationException x)
        {
            LogonResult.Text = x.Message;
            LogonResult.Foreground = Fmt.Danger;
        }
        finally
        {
            IsEnabled = true;
            ShowLogon();
        }
    }

    private async void LogonOn_Click(object sender, RoutedEventArgs e)
    {
        if (LogonPass.Password.Length == 0)
        {
            LogonResult.Text = $"{TaskPlanner.CurrentAccount} hesabının Windows parolasını yazın.";
            LogonResult.Foreground = Fmt.Warning;
            return;
        }
        await ApplyLogonAsync(LogonPass.Password, "Tamam. Tüm görevler oturum kapalıyken de çalışacak şekilde kaydedildi.");
    }

    private async void LogonOff_Click(object sender, RoutedEventArgs e)
    {
        if (!await Ui.Confirm("Görevler yalnızca oturum açıkken çalışacak. Sunucuda oturum kapatılırsa yedek alınmaz. Devam edilsin mi?")) return;
        await ApplyLogonAsync(null, "Görevler yalnızca oturum açıkken çalışacak şekilde kaydedildi; saklanan Windows parolası silindi.");
    }

    private void Reload()
    {
        ShowLogon();
        _loading = true;
        ThemeBox.SelectedIndex = Array.FindIndex(ThemeService.Themes, t => t.Key == ThemeService.Mode);
        AccentRow.IsEnabled = !ThemeService.IsAntrasit;
        _loading = false;

        WorkDir.Text = WorkFolder.Chosen ?? "";
        WorkKeep.Value = WorkFolder.KeepDays;
        GuardOn.IsChecked = RansomGuard.Enabled;
        GuardMinutes.Value = TaskPlanner.GuardMinutes;
        Users.ItemsSource = Auth.Users();
        DbPath.Text = AppPaths.Database;
        static string S(string? p) => p != null ? "hazır" : "bulunamadı";
        ToolsText.Text = $"7-Zip: {S(Tools.SevenZip())}   ·   WinRAR: {S(Tools.Rar())}   ·   mysqldump: {S(MySqlEngine.BinDir())}";

        LoadCfg();

        CpuCores.Value = CpuLimit.Cores;
        CpuHint.Text = $"Bu bilgisayarda {CpuLimit.MachineCores} çekirdek var. Aynı anda çalışan bütün işlerin toplamı bu sınırı aşmaz." +
            (CpuLimit.SqlServerHere ? $" Bu makinede SQL Server bulundu: varsayılan {CpuLimit.SqlServerDefault} çekirdektir ve yedekler yalnızca boşta kalan işlemciyi kullanır." : "");
        var work = WorkHours.Load();
        WorkOn.IsChecked = work.Enabled;
        WorkStart.Text = work.Start;
        WorkEnd.Text = work.End;
        WorkWeekend.IsChecked = work.Weekend;
        var pre = Preflight.Load();
        PreOn.IsChecked = pre.Enabled;
        PreTime.Text = pre.Time;
        PreResult.Text = Preflight.LastSummary ?? "Henüz kontrol yapılmadı.";

        var s = Notifier.Load();
        MailOn.IsChecked = s.Enabled;
        OnWarn.IsChecked = s.OnWarning;
        OnOk.IsChecked = s.OnSuccess;
        Host.Text = s.Host;
        Port.Text = s.Port.ToString();
        Security.SelectedIndex = Math.Max(0, Array.IndexOf(Securities, s.Security));
        SmtpUser.Text = s.User;
        From.Text = s.From;
        To.Text = s.To;
    }

    private void Theme_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ThemeBox.SelectedIndex < 0) return;
        ThemeService.Set(ThemeService.Themes[ThemeBox.SelectedIndex].Key, ThemeService.AccentKey);
        // Antrasit temanın vurgusu sabittir (bal sarısı).
        AccentRow.IsEnabled = !ThemeService.IsAntrasit;
    }

    private void SaveLoad_Click(object sender, RoutedEventArgs e) => Ui.Guard(() =>
    {
        var work = new WorkHoursSettings { Enabled = WorkOn.IsChecked == true, Start = WorkStart.Text.Trim(), End = WorkEnd.Text.Trim(), Weekend = WorkWeekend.IsChecked == true };
        WorkHours.Save(work);
        CpuLimit.Save((int)(CpuCores.Value ?? 0));
        // Saati mesaiye denk gelen işler artık mesai bitince başlar; kullanıcı bunu kaydederken görsün.
        var moved = !work.Enabled ? new List<string>() : Db.Jobs().Where(j => j.Schedule.Type is "daily" or "weekly" && WorkHours.Covers(j)
            && TaskPlanner.LastDue(j.Schedule, DateTime.Now) is { } due && WorkHours.EndOf(work, due) != null).Select(j => $"{j.Name} ({j.Schedule.Time})").ToList();
        LoadResult.Text = "Kaydedildi. Çekirdek sınırı bundan sonra başlayan işlerde geçerlidir." +
            (moved.Count > 0 ? $" Saati mesaiye denk geldiği için mesai bitince başlayacak işler: {string.Join(", ", moved)}" : "");
        return Task.CompletedTask;
    });

    private void SavePre_Click(object sender, RoutedEventArgs e) => Ui.Guard(() =>
    {
        Preflight.Save(new PreflightSettings { Enabled = PreOn.IsChecked == true, Time = PreTime.Text });
        PreTime.Text = Preflight.Load().Time;
        PreResult.Text = PreOn.IsChecked == true ? $"Kaydedildi. Her gün {PreTime.Text} sonrasında kontrol edilecek." : "Kaydedildi. Ön kontrol kapalı.";
        return Task.CompletedTask;
    });

    private void RunPre_Click(object sender, RoutedEventArgs e) => Ui.Guard(async () =>
    {
        PreRun.IsEnabled = false;
        PreResult.Text = "Kontrol ediliyor...";
        try
        {
            var (result, _) = await Task.Run(() => Preflight.RunAsync(DateTime.Now, false, CancellationToken.None, sqlWaits: Array.Empty<TimeSpan>()));
            PreResult.Text = Preflight.Describe(result);
        }
        catch { PreResult.Text = "Kontrol tamamlanamadı."; throw; }
        finally { PreRun.IsEnabled = true; }
    });

    private void SaveGuard_Click(object sender, RoutedEventArgs e) => Ui.Guard(async () =>
    {
        await TaskPlanner.SaveGuardAsync(GuardOn.IsChecked == true, (int)(GuardMinutes.Value ?? 15));
        GuardResult.Text = "Kaydedildi.";
    });

    private void ScanGuard_Click(object sender, RoutedEventArgs e) => Ui.Guard(async () =>
    {
        GuardResult.Text = "Taranıyor...";
        var r = await Task.Run(() => RansomGuard.Scan(RansomGuard.JobSources(), DateTime.Now.AddDays(-30), CancellationToken.None));
        GuardResult.Text = (r.Alarm ? "ŞÜPHE VAR. " : "Sorun bulunmadı. ") + r.Summary;
    });

    private void PickWork_Click(object sender, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog { Title = "Geçici klasör" };
        if (d.ShowDialog(Ui.Owner(this)) == true) WorkDir.Text = d.FolderName;
    }

    private void SaveWork_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            WorkFolder.Save(WorkDir.Text, (int)(WorkKeep.Value ?? 1));
            var path = WorkFolder.Chosen;
            WorkResult.Text = path == null ? "Kaydedildi. Windows geçici klasörü kullanılacak." : $"Kaydedildi. Boş alan: {Fmt.Size(new DriveInfo(path).AvailableFreeSpace)}";
        }
        catch (Exception x) when (x is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            WorkResult.Text = x.Message;
        }
    }

    // ---- ayar yedeği

    private void LoadCfg()
    {
        var c = ConfigBackup.Load();
        CfgOn.IsChecked = c.Enabled;
        CfgKeep.Value = c.Keep;
        var named = TargetStore.List();
        CfgFolder.Text = c.Targets.FirstOrDefault(Cloud.IsLocalPath) ?? "";
        CfgTargets.Children.Clear();
        foreach (var t in named)
            CfgTargets.Children.Add(new CheckBox { Content = $"{t.Name}  ({t.TypeLabel})", Tag = t.Name, IsChecked = c.Targets.Contains(t.Name), Margin = new Thickness(0, 2, 0, 2) });
        if (named.Count == 0) CfgTargets.Children.Add(new TextBlock { Text = "Tanımlı hedef yok.", Style = (Style)FindResource("Muted") });
        CfgResult.Text = DateTime.TryParse(c.LastAt, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var last)
            ? $"Son ayar yedeği: {last:dd.MM.yyyy HH:mm}" : c.Enabled ? "Henüz ayar yedeği alınmadı." : "";
    }

    private ConfigBackupSettings ReadCfg()
    {
        var c = ConfigBackup.Load();
        c.Enabled = CfgOn.IsChecked == true;
        c.Keep = Math.Max(1, (int)(CfgKeep.Value ?? 30));
        var folder = CfgFolder.Text.Trim();
        if (folder.Length > 0 && !Cloud.IsLocalPath(folder)) throw new ArgumentException("Klasör tam bir yol olmalıdır (ör. E:\\Yedek ya da \\\\nas\\yedek).");
        c.Targets = (folder.Length > 0 ? new[] { folder } : Array.Empty<string>())
            .Concat(CfgTargets.Children.OfType<CheckBox>().Where(x => x.IsChecked == true).Select(x => (string)x.Tag)).ToList();
        if (CfgPass.Password.Length > 0 || CfgPass2.Password.Length > 0)
        {
            if (CfgPass.Password != CfgPass2.Password) throw new ArgumentException("Kurtarma parolaları aynı değil.");
            if (CfgPass.Password.Length < ConfigBackup.MinPassword) throw new ArgumentException($"Kurtarma parolası en az {ConfigBackup.MinPassword} karakter olmalıdır.");
            c.PasswordEnc = Secrets.Protect(CfgPass.Password);
        }
        if (c.Enabled && c.Targets.Count == 0) throw new ArgumentException("Ayar yedeğinin yazılacağı klasörü ya da en az bir hedefi seçin.");
        if (c.Enabled && c.PasswordEnc == null) throw new ArgumentException("Kurtarma parolasını belirleyin.");
        return c;
    }

    private void PickCfgFolder_Click(object sender, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog { Title = "Ayar yedeklerinin yazılacağı klasör" };
        if (d.ShowDialog(Ui.Owner(this)) == true) CfgFolder.Text = d.FolderName;
    }

    private void SaveCfg_Click(object sender, RoutedEventArgs e) => Ui.Guard(() =>
    {
        ConfigBackup.Save(ReadCfg());
        CfgPass.Password = CfgPass2.Password = "";
        LoadCfg();
        CfgResult.Text = "Kaydedildi. " + CfgResult.Text;
        return Task.CompletedTask;
    });

    private void RunCfg_Click(object sender, RoutedEventArgs e) => Ui.Guard(async () =>
    {
        var c = ReadCfg();
        if (c.Targets.Count == 0) throw new ArgumentException("Ayar yedeğinin yazılacağı klasörü ya da en az bir hedefi seçin.");
        if (c.PasswordEnc == null) throw new ArgumentException("Kurtarma parolasını belirleyin.");
        ConfigBackup.Save(c);
        CfgPass.Password = CfgPass2.Password = "";
        CfgResult.Text = "Ayar yedeği alınıyor...";
        var name = await Task.Run(() => ConfigBackup.RunAsync(c, null, CancellationToken.None));
        c = ConfigBackup.Load();
        c.LastAt = DateTime.Now.ToString("o", System.Globalization.CultureInfo.InvariantCulture);
        ConfigBackup.Save(c);
        LoadCfg();
        CfgResult.Text = $"Ayar yedeği alındı: {name}";
    });

    private void RestoreCfg_Click(object sender, RoutedEventArgs e) => Ui.Guard(async () =>
    {
        var d = new OpenFileDialog { Title = "Ayar yedeği", Filter = $"Backup360 ayar yedeği (*.{ConfigBackup.Extension})|*.{ConfigBackup.Extension}" };
        if (d.ShowDialog(Ui.Owner(this)) != true) return;
        var window = new PromptWindow("Kurtarma parolası", "Ayar yedeği alınırken belirlenen kurtarma parolası:", "", password: true) { Owner = Ui.Owner(this) };
        if (window.ShowDialog() != true) return;
        if (LiveFiles.ReadAll().Count > 0) throw new InvalidOperationException("Çalışan bir yedek var. Bitmesini bekleyip yeniden deneyin.");
        if (!await Ui.Confirm("Bu bilgisayardaki tüm işler, hedefler, ayarlar ve geçmiş, ayar yedeğindekilerle değiştirilecek. Mevcut ayarlar veri klasörüne kopyalanır. Program ardından yeniden başlatılacak. Devam edilsin mi?")) return;
        var password = window.Value;
        var previous = await Task.Run(() => ConfigBackup.Restore(d.FileName, password));
        await Ui.Info($"Ayarlar geri yüklendi. Önceki ayarlar şuraya kopyalandı:\n{previous}\n\nProgram yeniden başlatılıyor; giriş için ayar yedeğindeki kullanıcı adı ve parolayı kullanın.");
        Process.Start(new ProcessStartInfo(AppPaths.ExePath, Program.RestartArg) { UseShellExecute = false });
        Application.Current.Shutdown();
    });

    private SmtpSettings ReadMail()
    {
        if (!int.TryParse(Port.Text, out var port) || port is < 1 or > 65535) throw new ArgumentException("Port 1-65535 arasında olmalı.");
        return new SmtpSettings
        {
            Enabled = MailOn.IsChecked == true, OnWarning = OnWarn.IsChecked == true, OnSuccess = OnOk.IsChecked == true,
            Host = Host.Text.Trim(), Port = port, Security = Securities[Math.Max(0, Security.SelectedIndex)],
            User = SmtpUser.Text.Trim(), From = From.Text.Trim(), To = To.Text.Trim(),
            PasswordEnc = SmtpPass.Password.Length > 0 ? Secrets.Protect(SmtpPass.Password) : Notifier.Load().PasswordEnc,
        };
    }

    private void SaveMail_Click(object sender, RoutedEventArgs e) => Ui.Guard(() =>
    {
        Notifier.Save(ReadMail());
        SmtpPass.Password = "";
        MailResult.Text = "Kaydedildi.";
        return Task.CompletedTask;
    });

    private async void TestMail_Click(object sender, RoutedEventArgs e)
    {
        MailResult.Text = "Gönderiliyor...";
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await Notifier.SendAsync(ReadMail(), "[Backup360] Test e-postası", $"SMTP ayarlarınız çalışıyor.\nBilgisayar: {Environment.MachineName}", cts.Token);
            MailResult.Text = "Test e-postası gönderildi.";
        }
        catch (Exception x) when (x is not OutOfMemoryException)
        {
            MailResult.Text = x.Message;
        }
    }

    private string? AskPassword(string title)
    {
        var window = new PromptWindow(title, $"En az {Auth.MinPasswordLength} karakter:", "", password: true) { Owner = Ui.Owner(this) };
        return window.ShowDialog() == true ? window.Value : null;
    }

    private void ChangePassword_Click(object sender, RoutedEventArgs e) => Ui.Guard(async () =>
    {
        var p = AskPassword("Yeni parola");
        if (p == null) return;
        Auth.ChangePassword(MainWindow.CurrentUser, p);
        await Ui.Info("Parola değiştirildi.");
    });

    private void AddUser_Click(object sender, RoutedEventArgs e) => Ui.Guard(() =>
    {
        var name = Ui.Prompt(Ui.Owner(this), "Kullanıcı ekle", "Kullanıcı adı:");
        if (string.IsNullOrEmpty(name)) return Task.CompletedTask;
        var p = AskPassword("Parola");
        if (p != null) { Auth.AddUser(name, p); Reload(); }
        return Task.CompletedTask;
    });

    private void DeleteUser_Click(object sender, RoutedEventArgs e) => Ui.Guard(async () =>
    {
        if (Users.SelectedItem is not string name) return;
        if (string.Equals(name, MainWindow.CurrentUser, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Açık oturumdaki kullanıcı silinemez.");
        if (!await Ui.Confirm($"{name} silinsin mi?")) return;
        Auth.DeleteUser(name);
        Reload();
    });

    private void Export_Click(object sender, RoutedEventArgs e) => Ui.Guard(async () =>
    {
        var d = new SaveFileDialog { FileName = $"backup360-{DateTime.Now:yyyyMMdd}.db", Filter = "SQLite veritabanı|*.db" };
        if (d.ShowDialog() != true) return;
        Db.ExportTo(d.FileName);
        await Ui.Info("Veritabanı dışa aktarıldı.");
    });

    private void OpenData_Click(object sender, RoutedEventArgs e) => Process.Start("explorer.exe", AppPaths.DataDir);
}
