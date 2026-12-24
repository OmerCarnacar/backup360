using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Backup360.Core;
using Wpf.Ui.Appearance;
using WUI = Wpf.Ui.Controls;

namespace Backup360.UI;

public static class ThemeService
{
    public static readonly (string Key, string Label, Color Color)[] Accents =
    {
        ("indigo", "İndigo", Color.FromRgb(79, 70, 229)),
        ("turuncu", "Turuncu", Color.FromRgb(234, 88, 12)),
        ("mavi", "Mavi", Color.FromRgb(0, 120, 212)),
        ("turkuaz", "Turkuaz", Color.FromRgb(8, 145, 178)),
        ("yesil", "Yeşil", Color.FromRgb(5, 150, 105)),
        ("mor", "Mor", Color.FromRgb(124, 58, 237)),
        ("pembe", "Pembe", Color.FromRgb(219, 39, 119)),
    };

    /// <summary>Tema anahtarları: "dark" (Koyu), "light" (Açık), "antrasit" (antrasit zemin, bal sarısı vurgu).</summary>
    public static readonly (string Key, string Label)[] Themes = { ("dark", "Koyu"), ("light", "Açık"), ("antrasit", "Antrasit") };

    public static string Mode => Db.GetSetting("theme") is { } t && Themes.Any(x => x.Key == t) ? t : "dark";
    public static bool IsDark => Mode != "light";
    public static bool IsAntrasit => Mode == "antrasit";
    public static string AccentKey => Db.GetSetting("accent") ?? "indigo";

    /// <summary>Antrasit tema: zemin, paneller, metin ve vurgu renkleri sabittir.</summary>
    public static readonly Color AntrasitBackground = Color.FromRgb(0x1B, 0x1D, 0x1F),
        AntrasitPanel = Color.FromRgb(0x25, 0x28, 0x2B),
        AntrasitAccent = Color.FromRgb(0xF5, 0xB9, 0x42),
        AntrasitText = Color.FromRgb(0xF7, 0xF4, 0xEB);

    /// <summary>Antrasit temada kütüphanenin koyu tema renklerinin üzerine yazılan renkler.</summary>
    public static IReadOnlyDictionary<string, Color> AntrasitColors { get; } = new Dictionary<string, Color>
    {
        ["ApplicationBackgroundColor"] = AntrasitBackground,
        ["SolidBackgroundFillColorBase"] = AntrasitBackground,
        ["SolidBackgroundFillColorBaseAlt"] = Color.FromRgb(0x15, 0x17, 0x18),
        ["SolidBackgroundFillColorSecondary"] = AntrasitPanel,
        ["SolidBackgroundFillColorTertiary"] = Color.FromRgb(0x2E, 0x32, 0x36),
        ["SolidBackgroundFillColorQuarternary"] = Color.FromRgb(0x34, 0x38, 0x3C),
        ["CardBackgroundFillColorDefault"] = AntrasitPanel,
        ["CardBackgroundFillColorSecondary"] = Color.FromRgb(0x22, 0x25, 0x28),
        ["LayerFillColorDefault"] = Color.FromRgb(0x21, 0x23, 0x26),
        ["LayerFillColorAlt"] = AntrasitPanel,
        ["LayerOnMicaBaseAltFillColorDefault"] = AntrasitPanel,
        ["LayerOnMicaBaseAltFillColorSecondary"] = Color.FromRgb(0x2E, 0x32, 0x36),
        ["ControlFillColorDefault"] = Color.FromRgb(0x2E, 0x32, 0x36),
        ["ControlFillColorSecondary"] = Color.FromRgb(0x35, 0x39, 0x3D),
        ["ControlFillColorTertiary"] = Color.FromRgb(0x29, 0x2C, 0x2F),
        ["ControlFillColorInputActive"] = Color.FromRgb(0x1F, 0x22, 0x24),
        ["ControlSolidFillColorDefault"] = Color.FromRgb(0x2E, 0x32, 0x36),
        ["SubtleFillColorSecondary"] = Color.FromRgb(0x2C, 0x2F, 0x32),
        ["SubtleFillColorTertiary"] = AntrasitPanel,
        ["CardStrokeColorDefault"] = Color.FromRgb(0x33, 0x37, 0x3B),
        ["CardStrokeColorDefaultSolid"] = Color.FromRgb(0x33, 0x37, 0x3B),
        ["ControlStrokeColorDefault"] = Color.FromRgb(0x3A, 0x3E, 0x42),
        ["ControlStrokeColorSecondary"] = Color.FromRgb(0x46, 0x4A, 0x4E),
        ["ControlStrongStrokeColorDefault"] = Color.FromRgb(0x5A, 0x5E, 0x62),
        ["DividerStrokeColorDefault"] = Color.FromRgb(0x33, 0x37, 0x3B),
        ["SurfaceStrokeColorDefault"] = Color.FromRgb(0x33, 0x37, 0x3B),
        ["TextFillColorPrimary"] = AntrasitText,
        ["TextFillColorSecondary"] = Color.FromRgb(0xC9, 0xC5, 0xBA),
        ["TextFillColorTertiary"] = Color.FromRgb(0x9E, 0x9B, 0x93),
        ["TextFillColorDisabled"] = Color.FromRgb(0x6E, 0x6C, 0x68),
    };

    private static bool _hooked;

    public static void Apply()
    {
        var theme = IsDark ? ApplicationTheme.Dark : ApplicationTheme.Light;
        ApplicationThemeManager.Apply(theme, WUI.WindowBackdropType.Mica, false);
        var color = IsAntrasit ? AntrasitAccent : Accents.FirstOrDefault(a => a.Key == AccentKey, Accents[0]).Color;
        ApplicationAccentColorManager.Apply(color, theme);

        // Uygulama düzeyindeki kaynaklar tema sözlüğünden önce gelir: antrasit renkler buraya yazılır,
        // başka temaya geçince silinir ve kütüphanenin renkleri geri gelir.
        if (Application.Current is not { } app) return;
        foreach (var (key, c) in AntrasitColors)
        {
            app.Resources.Remove(key);
            app.Resources.Remove(key + "Brush");
            if (!IsAntrasit) continue;
            app.Resources[key] = c;
            var brush = new SolidColorBrush(c);
            brush.Freeze();
            app.Resources[key + "Brush"] = brush;
        }
        // Zemin fırçasının adı rengin adından türemez (ApplicationBackgroundBrush).
        app.Resources.Remove("ApplicationBackgroundBrush");
        if (IsAntrasit)
        {
            var bg = new SolidColorBrush(AntrasitBackground);
            bg.Freeze();
            app.Resources["ApplicationBackgroundBrush"] = bg;
        }
        app.Resources.Remove("TextOnAccentFillColorPrimaryBrush");
        app.Resources.Remove("TextOnAccentFillColorPrimary");
        if (IsAntrasit)
        {
            // Bal sarısı açık bir renk: üzerindeki yazı koyu olur.
            app.Resources["TextOnAccentFillColorPrimary"] = AntrasitBackground;
            app.Resources["TextOnAccentFillColorPrimaryBrush"] = new SolidColorBrush(AntrasitBackground);
        }

        // Mica, Windows'un kendi rengini gösterir; antrasit temada pencereler düz antrasit zemin kullanır.
        if (!_hooked)
        {
            _hooked = true;
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((sender, _) => Backdrop(sender as Window)));
        }
        foreach (Window w in app.Windows) Backdrop(w);
    }

    private static readonly HashSet<Window> Painted = new();

    /// <summary>
    /// Mica, Windows'un kendi rengini gösterir. Antrasit temada pencerenin zemini opak antrasit boyanır ve Mica'yı örter.
    /// Pencere açıkken arka plan türü değiştirilmez (kütüphane bu durumda hata veriyor); yalnızca zemin boyanır.
    /// </summary>
    private static void Backdrop(Window? window)
    {
        if (window is not WUI.FluentWindow w) return;
        if (IsAntrasit)
        {
            w.SetResourceReference(Control.BackgroundProperty, "ApplicationBackgroundBrush");
            if (Painted.Add(w)) w.Closed += (_, _) => Painted.Remove(w);
        }
        else if (Painted.Remove(w))
            w.Background = Brushes.Transparent;
    }

    public static void Set(string mode, string accent)
    {
        Db.SetSettings(("theme", Themes.Any(t => t.Key == mode) ? mode : "dark"), ("accent", accent));
        Apply();
    }
}

public static class Fmt
{
    public static string Size(double bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        var i = 0;
        while (bytes >= 1024 && i < units.Length - 1) { bytes /= 1024; i++; }
        return $"{bytes:0.#} {units[i]}";
    }

    public static string Duration(long seconds)
    {
        if (seconds < 0) return "—";
        var t = TimeSpan.FromSeconds(seconds);
        if (t.TotalDays >= 1) return $"{(int)t.TotalDays} g {t.Hours} sa";
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours} sa {t.Minutes} dk";
        if (t.TotalMinutes >= 1) return $"{t.Minutes} dk {t.Seconds} sn";
        return $"{t.Seconds} sn";
    }

    /// <summary>Canlı göstergelerdeki tek süre biçimi: saat:dakika:saniye.</summary>
    public static string Clock(double seconds)
    {
        if (seconds < 0 || double.IsNaN(seconds) || double.IsInfinity(seconds)) return "—";
        var t = TimeSpan.FromSeconds(Math.Min(seconds, 359_999));
        return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}";
    }

    public static double RunSeconds(RunRecord r) =>
        DateTime.TryParse(r.Started, out var s) && DateTime.TryParse(r.Ended, out var e) ? Math.Max(0, (e - s).TotalSeconds) : 0;

    public static Brush Brush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public static readonly Brush Success = Brush(16, 185, 129);
    public static readonly Brush Warning = Brush(245, 158, 11);
    public static readonly Brush Danger = Brush(239, 68, 68);
    public static readonly Brush Neutral = Brush(148, 163, 184);
    public static readonly Brush Indigo = Brush(99, 102, 241);
    public static readonly Brush Teal = Brush(6, 182, 212);
    public static readonly Brush Violet = Brush(139, 92, 246);

    public static (string Text, Brush Color) Status(string? status) => status switch
    {
        "success" => ("Başarılı", Success),
        "warning" => ("Uyarılı", Warning),
        "corrupt" => ("Yedek bozuk", Danger),
        "ransomware" => ("Fidye şüphesi", Danger),
        "failed" => ("Hata", Danger),
        "canceled" => ("İptal", Neutral),
        "skipped" => ("Atlandı", Neutral),
        "running" => ("Çalışıyor", Indigo),
        _ => ("Çalışmadı", Neutral),
    };
}

public sealed class RelayCommand(Action run) : ICommand
{
    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => run();
}

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

public sealed record CardAction(string Label, WUI.SymbolRegular Icon, ICommand Command, bool Danger = false);

/// <summary>Kart üzerindeki canlı durum: yüzde, o anki işlem ve kayıt akışı.</summary>
public sealed class LiveCardVm(ICommand? stop = null) : Observable
{
    private static readonly Dictionary<string, string> Stages = new()
    {
        ["scan"] = "Karşılaştırılıyor", ["archive"] = "Sıkıştırılıyor", ["verify"] = "Arşiv doğrulanıyor", ["upload"] = "Aktarılıyor", ["check"] = "Hedefteki kopya doğrulanıyor",
        ["retention"] = "Eski yedekler temizleniyor", ["sqlbackup"] = "Veritabanı yedekleniyor", ["sqlverify"] = "Yedek doğrulanıyor", ["sqlrestore"] = "Geri yükleme sınavı ve CHECKDB", ["move"] = "Taşınıyor", ["plan"] = "Adım çalışıyor",
    };

    public const int FlowLines = 7;

    private Visibility _visibility = Visibility.Collapsed;
    private double _percent;
    private bool _indeterminate = true;
    private string _stage = "", _percentText = "", _item = "", _stats = "", _flow = "", _sending = "";
    private Visibility _stopVisibility = Visibility.Collapsed;
    private Visibility _sendingVisibility = Visibility.Collapsed;

    public ICommand? Stop { get; } = stop;
    public Visibility Visibility { get => _visibility; private set => Set(ref _visibility, value); }
    public double Percent { get => _percent; private set => Set(ref _percent, value); }
    public bool Indeterminate { get => _indeterminate; private set => Set(ref _indeterminate, value); }
    public string Stage { get => _stage; private set => Set(ref _stage, value); }
    public string PercentText { get => _percentText; private set => Set(ref _percentText, value); }
    public string Item { get => _item; private set => Set(ref _item, value); }
    public string Stats { get => _stats; private set => Set(ref _stats, value); }
    public string Flow { get => _flow; private set => Set(ref _flow, value); }
    public string Sending
    {
        get => _sending;
        private set
        {
            Set(ref _sending, value);
            SendingVisibility = value.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }
    public Visibility SendingVisibility { get => _sendingVisibility; private set => Set(ref _sendingVisibility, value); }
    public Visibility StopVisibility { get => _stopVisibility; private set => Set(ref _stopVisibility, value); }

    // Her işte aynı yerde duran altı gösterge; bilinmeyen değer "—" olarak görünür.
    private string _speed = "—", _eta = "—", _elapsed = "—", _size = "—", _files = "—", _step = "—";
    public string Speed { get => _speed; private set => Set(ref _speed, value); }
    public string Eta { get => _eta; private set => Set(ref _eta, value); }
    public string Elapsed { get => _elapsed; private set => Set(ref _elapsed, value); }
    public string SizeText { get => _size; private set => Set(ref _size, value); }
    public string Files { get => _files; private set => Set(ref _files, value); }
    public string StepText { get => _step; private set => Set(ref _step, value); }

    private string _trackKey = "";
    private DateTime _trackStart;
    private int _trackPercent;

    /// <summary>
    /// Kalan süre: aktarımda sağlayıcının hesabı kullanılır. Sıkıştırma gibi yalnızca yüzde bildiren
    /// aşamalarda, o öğenin şimdiye kadarki ilerleme hızından tahmin edilir.
    /// </summary>
    public double EstimateEta(LiveState s, DateTime now)
    {
        var key = $"{s.Stage}|{s.Item}";
        if (key != _trackKey || s.Percent < _trackPercent) (_trackKey, _trackStart, _trackPercent) = (key, now, Math.Max(0, s.Percent));
        if (s.Eta >= 0) return s.Eta;
        var gained = s.Percent - _trackPercent;
        var spent = (now - _trackStart).TotalSeconds;
        return gained >= 2 && spent >= 3 && s.Percent < 100 ? spent * (100 - s.Percent) / gained : -1;
    }

    /// <summary>
    /// İşin tamamı için kalan süre. Önce işin olağan süresinden (son çalışmaların ortancası), geçmiş yoksa
    /// tamamlanan adımların hızından, o da yoksa süren öğenin kalanından hesaplanır. Olağan süre aşıldıysa
    /// Late true döner: iş her zamankinden uzun sürüyor demektir.
    /// </summary>
    public static (double Seconds, bool Late) EstimateTotal(double elapsed, double typical, int step, int steps, double itemEta)
    {
        if (elapsed < 0) return (itemEta, false);
        if (typical > 0)
        {
            var left = typical - elapsed;
            if (left > 0) return (Math.Max(left, itemEta), false);
            return (itemEta, true);
        }
        if (step >= 2 && steps > step) return (Math.Max(elapsed * (steps - step) / step, itemEta), false);
        return (itemEta, false);
    }

    private static readonly Dictionary<string, (DateTime At, double Seconds)> Typical = new();

    private static double TypicalFor(LiveState s, DateTime now)
    {
        if (s.RefId <= 0 || s.Kind.Length == 0) return -1;
        lock (Typical)
        {
            if (Typical.TryGetValue(s.Key, out var c) && now - c.At < TimeSpan.FromMinutes(2)) return c.Seconds;
            double seconds;
            try { seconds = Db.TypicalRunSeconds(s.Kind, s.RefId); }
            catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException) { seconds = -1; }
            Typical[s.Key] = (now, seconds);
            return seconds;
        }
    }

    /// <summary>Kartlarda gösterilen toplam kalan süre ve işin olağan süresini anlatan satır.</summary>
    public (string Eta, string Usual) TotalEta(LiveState s, DateTime now)
    {
        var typical = TypicalFor(s, now);
        var (left, late) = EstimateTotal(ElapsedSeconds(s.Started, now), typical, s.Step, s.Steps, EstimateEta(s, now));
        var usual = typical <= 0 ? "" : late
            ? $"Her zamankinden uzun sürüyor: bu iş genelde {Fmt.Duration((long)typical)} sürer."
            : $"Bu iş genelde {Fmt.Duration((long)typical)} sürer.";
        return (late && left < 0 ? "Gecikiyor" : Fmt.Clock(left), usual);
    }

    private string _usual = "";
    /// <summary>"Genelde 1 sa 20 dk sürer" ya da "Her zamankinden uzun sürüyor (genelde ...)".</summary>
    public string Usual { get => _usual; private set => Set(ref _usual, value); }

    public static double ElapsedSeconds(string started, DateTime now)
    {
        if (!TimeSpan.TryParse(started, out var time)) return -1;
        var begin = now.Date + time;
        if (begin > now.AddMinutes(1)) begin = begin.AddDays(-1);   // Gece yarısından önce başlamış
        return Math.Max(0, (now - begin).TotalSeconds);
    }

    public bool IsActive => Visibility == Visibility.Visible;
    public DateTime StartedAt { get; private set; }
    public bool PendingExpired => DateTime.Now - StartedAt > TimeSpan.FromSeconds(10);

    public void Begin(string stage = "Başlatılıyor")
    {
        StartedAt = DateTime.Now;
        Stage = stage;
        Item = Stats = PercentText = Sending = "";
        Speed = Eta = Elapsed = SizeText = Files = StepText = "—";
        Usual = "";
        Flow = "";
        Indeterminate = true;
        StopVisibility = stop != null ? Visibility.Visible : Visibility.Collapsed;
        Visibility = Visibility.Visible;
    }

    public void Step(string stage) => Stage = stage;

    public void Update(LiveState s)
    {
        if (!IsActive) StartedAt = DateTime.Now;
        Visibility = Visibility.Visible;
        StopVisibility = stop != null ? Visibility.Visible : Visibility.Collapsed;
        Stage = Stages.GetValueOrDefault(s.Stage, "Hazırlanıyor");
        Indeterminate = s.Percent < 0;
        Percent = Math.Max(0, s.Percent);
        PercentText = s.Percent >= 0 ? $"%{s.Percent}" : "";
        Item = s.Item;
        var now = DateTime.Now;
        Speed = s.Speed > 0 ? $"{Fmt.Size(s.Speed)}/sn" : "—";
        (Eta, Usual) = TotalEta(s, now);
        Elapsed = Fmt.Clock(ElapsedSeconds(s.Started, now));
        SizeText = s.Total > 0 ? $"{Fmt.Size(s.Done)} / {Fmt.Size(s.Total)}" : "—";
        Files = s.FilesTotal > 0 ? $"{s.Files} / {s.FilesTotal}" : "—";
        StepText = s.Steps > 0 ? $"{s.Step} / {s.Steps}" : "—";
        var parts = new List<string>();
        if (s.Speed > 0) parts.Add($"{Fmt.Size(s.Speed)}/sn");
        if (s.Eta >= 0) parts.Add($"Kalan {Fmt.Duration(s.Eta)}");
        if (s.Total > 0) parts.Add($"{Fmt.Size(s.Done)} / {Fmt.Size(s.Total)}");
        if (s.FilesTotal > 0) parts.Add($"Dosya {s.Files}/{s.FilesTotal}");
        Stats = string.Join("  ·  ", parts);
        Sending = string.Join("\n", s.Sending.Select(l =>
            $"{Stages.GetValueOrDefault(l.Stage, l.Stage)}: {l.Label}{(l.Percent >= 0 ? $"  %{l.Percent}" : "")}{(l.Speed > 0 ? $"  ·  {Fmt.Size(l.Speed)}/sn" : "")}{(l.Eta >= 0 ? $"  ·  Kalan {Fmt.Clock(l.Eta)}" : "")}"));
        // Akış alanı her kartta aynı yükseklikte: önce süren aktarımlar, sonra son kayıtlar.
        var active = s.Transfers.Take(3).ToList();
        Flow = string.Join("\n", active.Concat(s.Log.TakeLast(FlowLines - active.Count)));
    }

    public void Hide() => Visibility = Visibility.Collapsed;
}

public sealed record DayRowVm(string Day, string Time, string Count, string Size, string Status, Brush StatusBrush);

public sealed record CardVm(WUI.SymbolRegular Icon, Brush Accent, string Title, string Subtitle, string[] Chips, string StatusText, Brush StatusBrush, string Footer, CardAction[] Actions)
{
    public LiveCardVm Live { get; init; } = new();
    public ImageSource? Logo { get; init; }
    public Visibility LogoVisibility => Logo != null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility IconVisibility => Logo == null ? Visibility.Visible : Visibility.Collapsed;
    public IReadOnlyList<DayRowVm> Days { get; init; } = Array.Empty<DayRowVm>();
    public Visibility DaysVisibility => Days.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>Durum etiketine tıklanınca çalışır; hata veya uyarıda Sorunlar sayfasını açar.</summary>
    public ICommand? StatusCommand { get; init; }
    /// <summary>Karta tıklanınca ayrıntı penceresini açar.</summary>
    public ICommand? Open { get; init; }
    public Cursor StatusCursor => StatusCommand != null ? Cursors.Hand : Cursors.Arrow;
    public string? StatusTip => StatusCommand != null ? "Sorunları ve çözümünü göster" : null;
}

public sealed record GroupVm(string Name, int Count, ObservableCollection<CardVm> Cards, CardAction? Action, Visibility ActionVisibility);

public static class Ui
{
    private static async Task<WUI.MessageBoxResult> Box(string title, string text, string? primary, string close)
    {
        var box = new WUI.MessageBox { Title = title, Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 460 }, CloseButtonText = close };
        if (primary != null) { box.PrimaryButtonText = primary; box.PrimaryButtonAppearance = WUI.ControlAppearance.Primary; }
        return await box.ShowDialogAsync();
    }

    public static Task Info(string text, string title = "Backup360") => Box(title, text, null, "Tamam");
    public static async Task<bool> Confirm(string text) => await Box("Backup360", text, "Evet", "Vazgeç") == WUI.MessageBoxResult.Primary;

    /// <summary>Mesai saatinde elle başlatmadan önce sorar; mesai koruması kapalıysa ya da mesai dışındaysa sormaz.</summary>
    public static async Task<bool> ConfirmWorkHours(params Job[] jobs) => WorkHours.ManualWarning(jobs, DateTime.Now) is not { } text || await Confirm(text);

    /// <summary>İki seçenekli soru; ilk seçenek seçilirse true.</summary>
    public static async Task<bool> Choose(string title, string text, string yes, string no) => await Box(title, text, yes, no) == WUI.MessageBoxResult.Primary;

    /// <summary>
    /// Elle başlatmadan önce sorar: fark mı tam mı, bugün yedek alındıysa eskileri silinsin mi. Sorulacak bir şey yoksa
    /// pencere açılmaz, iş hemen başlar. Vazgeçilirse null.
    /// </summary>
    public static async Task<(bool Full, bool ReplaceToday)?> AskRun(Job job)
    {
        var today = BackupRunner.TodaysBackup(job, DateTime.Now);
        if (today == null && !BackupRunner.CanForceFull(job)) return (false, false);
        var (content, answer) = RunQuestion(job, today);
        var box = new WUI.MessageBox { Title = job.Name, Content = content, PrimaryButtonText = "Başlat", CloseButtonText = "Vazgeç", PrimaryButtonAppearance = WUI.ControlAppearance.Primary };
        return await box.ShowDialogAsync() == WUI.MessageBoxResult.Primary ? answer() : null;
    }

    /// <summary>Başlatma sorusunun içeriği ve seçilen yanıt. İlk seçim önceki davranıştır: işin kendi ayarı, silme yok.</summary>
    public static (FrameworkElement Content, Func<(bool Full, bool ReplaceToday)> Answer) RunQuestion(Job job, RunRecord? today)
    {
        var panel = new StackPanel { MaxWidth = 460 };
        TextBlock Note(string text, double left = 28) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Opacity = 0.75, FontSize = 12, Margin = new Thickness(left, 0, 0, 10) };
        RadioButton? full = null;
        if (BackupRunner.CanForceFull(job))
        {
            panel.Children.Add(new RadioButton { Content = "Yalnızca değişenler", IsChecked = true });
            panel.Children.Add(Note(Differential.Applies(job) ? "Değişmeyen klasörler atlanır, değişenlerin fark yedeği alınır. Hızlıdır, az yer tutar." : "Değişmeyen klasörler atlanır. Hızlıdır, az yer tutar."));
            panel.Children.Add(full = new RadioButton { Content = "Tam yedek" });
            panel.Children.Add(Note("Seçili bütün klasörler baştan yedeklenir. Uzun sürer, çok yer tutar. İşin ayarı değişmez."));
        }
        CheckBox? replace = null;
        if (today != null)
        {
            panel.Children.Add(new TextBlock { Text = $"Bu iş bugün {today.Started[11..16]} çalışmasında {Fmt.Size(today.Bytes)} yedek aldı.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 4) });
            panel.Children.Add(replace = new CheckBox { Content = "Yeni yedek alınınca bugünkü eskileri sil" });
            panel.Children.Add(Note("Önceki günler, her klasörün en yeni yedeği ve fark yedeğinin dayandığı tam yedek silinmez. Yeni yedek alınamazsa hiçbir şey silinmez."));
        }
        return (panel, () => (full?.IsChecked == true, replace?.IsChecked == true));
    }

    public static async void Guard(Func<Task> action)
    {
        try { await action(); }
        catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            new RunLog("Arayüz işlemi", null).Write(e.Message);
            await Info(e.Message, "İşlem tamamlanamadı");
        }
    }

    public static string? Prompt(Window owner, string title, string label, string initial = "")
    {
        var window = new PromptWindow(title, label, initial) { Owner = owner };
        return window.ShowDialog() == true ? window.Value : null;
    }

    /// <summary>Pencereyi çalışma alanına sığdırır; küçük ekranda taşmaz.</summary>
    public static void FitToScreen(Window w)
    {
        var area = SystemParameters.WorkArea;
        w.MinWidth = Math.Min(w.MinWidth, area.Width - 24);
        w.MinHeight = Math.Min(w.MinHeight, area.Height - 24);
        w.Width = Math.Min(w.Width, area.Width - 24);
        w.Height = Math.Min(w.Height, area.Height - 24);
    }

    public static Window Owner(DependencyObject d) => Window.GetWindow(d) ?? Application.Current.MainWindow;

    /// <summary>Sayfadan başka bir sayfaya geçer (örneğin hata göstergesinden Sorunlar sayfasına).</summary>
    public static void Navigate(DependencyObject from, Type page)
    {
        if (Owner(from) is MainWindow main) main.Go(page);
    }

    public static WUI.SymbolIcon Symbol(WUI.SymbolRegular s) => new() { Symbol = s };
}
