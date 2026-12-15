using Backup360.Core;

namespace Backup360.UI;

public partial class MainWindow
{
    // Seçili menü öğesi: antrasit temada bal sarısı zemin üzerinde koyu yazı, diğer temalarda turuncu üzerinde beyaz.
    private static System.Windows.Media.Brush SelectedBrush => ThemeService.IsAntrasit ? Fmt.Brush(0xF5, 0xB9, 0x42) : Fmt.Brush(234, 88, 12);
    private static System.Windows.Media.Brush SelectedText => ThemeService.IsAntrasit ? Fmt.Brush(0x1B, 0x1D, 0x1F) : System.Windows.Media.Brushes.White;

    private static IEnumerable<System.Windows.DependencyObject> Tree(System.Windows.DependencyObject root)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            yield return child;
            if (child is Wpf.Ui.Controls.NavigationViewItem) continue;   // alt satırlar kendi başına boyanır
            foreach (var x in Tree(child)) yield return x;
        }
    }

    /// <summary>Seçili menü öğesini turuncu boyar.</summary>
    private void PaintMenu()
    {
        var top = Nav.MenuItems.OfType<Wpf.Ui.Controls.NavigationViewItem>().Concat(Nav.FooterMenuItems.OfType<Wpf.Ui.Controls.NavigationViewItem>()).ToList();
        foreach (var item in top.Concat(top.SelectMany(t => t.MenuItems.OfType<Wpf.Ui.Controls.NavigationViewItem>())))
        {
            var parts = Tree(item).ToList();
            var fill = parts.OfType<System.Windows.Controls.Border>().FirstOrDefault(b => b.CornerRadius.TopLeft > 0);
            if (fill != null)
            {
                if (item.IsActive) fill.Background = SelectedBrush;
                else fill.ClearValue(System.Windows.Controls.Border.BackgroundProperty);
            }
            foreach (var text in parts.OfType<System.Windows.Controls.TextBlock>().Where(t => t.Parent is not System.Windows.Controls.Border))
            {
                if (item.IsActive) text.Foreground = SelectedText;
                else text.ClearValue(System.Windows.Controls.TextBlock.ForegroundProperty);
            }
        }
    }

    public static string CurrentUser { get; private set; } = "";

    /// <summary>Gerçek uygulamada pencere kapanınca süreç kesin olarak biter.</summary>
    public static bool ExitProcessOnClose { get; set; }

    /// <summary>Başka bir sayfaya geçer; hata göstergelerinden Sorunlar sayfasına gitmek için kullanılır.</summary>
    public void Go(Type page) => Nav.Navigate(page);

    public MainWindow(string user)
    {
        CurrentUser = user;
        InitializeComponent();
        Ui.FitToScreen(this);
        if (ExitProcessOnClose) WindowState = System.Windows.WindowState.Maximized;
        Bar.Title = $"Backup360 {AppInfo.Version}  ·  {user}";
        Nav.Navigated += (_, _) => Dispatcher.BeginInvoke(PaintMenu, System.Windows.Threading.DispatcherPriority.Loaded);
        Closing += (_, e) =>
        {
            if (e.Cancel) return;
            // WPF'in kapanış telemetrisi tek dosyalık pakette hata verip süreci görünmez bırakıyor.
            if (ExitProcessOnClose) Environment.Exit(0);
        };
        Loaded += async (_, _) =>
        {
            Db.CloseOrphanRuns(LiveFiles.ReadAll().Select(s => s.Key).ToHashSet());
            Nav.Navigate(typeof(DashboardPage));
            StartSidebar();
            PaintMenu();
            try
            {
                await TaskPlanner.ResyncIfMovedAsync();
                if (ExitProcessOnClose)
                {
                    await TaskPlanner.EnsureAuditAsync();
                    await TaskPlanner.EnsureGuardAsync();
                }
            }
            catch (InvalidOperationException e) { await Ui.Info(e.Message); }
            // Windows parolası değiştiyse görevler (koruma görevi dahil) hiç başlamaz; bunu ancak program fark edebilir.
            if (ExitProcessOnClose && await TaskPlanner.LogonProblemAsync() is { } logon)
            {
                Problems.Open("logon", 0, "Zamanlanmış yedekler", "Windows oturumu", Problems.Error,
                    "Zamanlanmış görevler başlatılamıyor, yedek alınmıyor: " + logon + " Ayarlar → Zamanlanmış yedekler bölümünden parolayı yeniden girin.");
                var nl = Environment.NewLine + Environment.NewLine;
                await Ui.Info("Zamanlanmış yedekler çalışmıyor." + nl + logon + nl + "Ayarlar → Zamanlanmış yedekler bölümünden Windows parolasını yeniden girin.", "Backup360: yedekler çalışmıyor");
            }
            if (ExitProcessOnClose && await UpdateCheck.LatestAsync() is { } latest && UpdateCheck.IsNewer(latest, AppInfo.Version))
            {
                Bar.Title += $"  ·  Yeni sürüm var: {latest} (Hakkında)";
                ShowUpdateBadge(latest);
            }
        };
    }
}
