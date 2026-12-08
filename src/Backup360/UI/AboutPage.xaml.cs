using System.Windows;

namespace Backup360.UI;

public partial class AboutPage
{
    public AboutPage()
    {
        InitializeComponent();
        VersionText.Text = $"Sürüm {AppInfo.Version}  ·  Yapı kodu {AppInfo.BuildCode}";
        AuthorText.Text = AppInfo.Author;
        MailLink.Content = AppInfo.Email;
        Loaded += async (_, _) =>
        {
            var latest = await Core.UpdateCheck.LatestAsync();
            if (latest == null) { LatestText.Text = "En son sürüm denetlenemedi (internet bağlantısı yok)."; return; }
            var newer = Core.UpdateCheck.IsNewer(latest, AppInfo.Version);
            LatestText.Text = newer ? $"En son sürüm: {latest} · yeni sürüm var, \"Son sürümü indir\" ile alın." : $"En son sürüm: {latest} · kullandığınız sürüm güncel.";
            if (newer) LatestText.Foreground = Fmt.Warning;
        };
    }

    private void Mail_Click(object sender, RoutedEventArgs e) => Launcher.Open($"mailto:{AppInfo.Email}?subject=Backup360");

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(AppInfo.Email);
        CopyButton.Content = "Kopyalandı";
    }

    private void Link_Click(object sender, RoutedEventArgs e) => Launcher.Open(((FrameworkElement)sender).Tag switch
    {
        "linkedin" => AppInfo.LinkedIn,
        "twitter" => AppInfo.Twitter,
        "github" => AppInfo.GitHub,
        _ => AppInfo.Releases,
    });
}
