using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Backup360.Core;
using WUI = Wpf.Ui.Controls;

namespace Backup360.UI;

/// <summary>
/// Görev planı tasarımcısı: soldaki görevler tıklanarak ya da sürüklenerek ortadaki alana eklenir, kutular fareyle
/// taşınır, kutunun altındaki noktadan başka bir kutuya çekilen ok iki işi birbirine bağlar. Plan çalışırken kutular
/// adımın durumuna göre renklenir.
/// </summary>
public sealed class PlanWindow : WUI.FluentWindow
{
    private const double BoxWidth = 250, BoxHeight = 72, Gap = 60;
    private const string DragFormat = "Backup360.PlanStep";

    private readonly Plan _original;
    private readonly WUI.TextBox _name = new() { PlaceholderText = "örn: Gece akışı" };
    private readonly ScheduleEditor _schedule;
    private readonly Canvas _canvas = new() { MinWidth = 520, MinHeight = 460, Background = Dots(), AllowDrop = true, Focusable = true, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private readonly StackPanel _toolbox = new(), _side = new();
    private readonly TextBlock _empty = new() { Text = "Soldan bir görev seçin: tıklayınca eklenir, buraya sürükleyip de bırakabilirsiniz.\nArka arkaya eklenen görevler kendiliğinden bağlanır.", Opacity = 0.65, TextAlignment = TextAlignment.Center, IsHitTestVisible = false };
    private readonly Dictionary<string, Border> _boxes = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly List<Job> _jobs = Db.Jobs();
    private readonly List<MoveRule> _rules = Db.Rules();
    private Dictionary<string, PlanStepState> _state = new();
    private string _stateKey = "";
    private object? _selected;   // PlanStep | PlanLink
    private PlanStep? _moving, _linking;
    private Point _grab;
    private Line? _rubber;

    /// <summary>Düzenlenen kopya; "Kaydet"e basılana kadar asıl plan değişmez.</summary>
    public Plan Plan { get; }

    public PlanWindow(Plan plan)
    {
        _original = plan;
        Plan = JsonSerializer.Deserialize<Plan>(JsonSerializer.Serialize(plan))!;
        Title = plan.Id == 0 ? "Yeni görev planı" : "Görev planı";
        (Width, Height, MinWidth, MinHeight) = (1160, 780, 900, 560);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ExtendsContentIntoTitleBar = true;
        WindowBackdropType = WUI.WindowBackdropType.Mica;
        Ui.FitToScreen(this);
        _name.Text = plan.Name;
        _schedule = new ScheduleEditor(plan.Schedule);

        var root = new Grid();
        foreach (var h in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) root.RowDefinitions.Add(new RowDefinition { Height = h });
        root.Children.Add(new WUI.TitleBar { Title = Title, ShowMinimize = false });

        var head = new Grid { Margin = new Thickness(20, 4, 20, 12) };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(320) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        head.ColumnDefinitions.Add(new ColumnDefinition());
        head.Children.Add(Labeled("Plan adı", _name));
        var when = Labeled("Ne zaman çalışsın", _schedule);
        Grid.SetColumn(when, 2);
        head.Children.Add(when);
        Grid.SetRow(head, 1);
        root.Children.Add(head);

        var body = new Grid { Margin = new Thickness(20, 0, 20, 0) };
        foreach (var w in new[] { new GridLength(232), new GridLength(1, GridUnitType.Star), new GridLength(270) }) body.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
        body.Children.Add(Panel(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _toolbox }));
        var surface = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _canvas };
        surface.SizeChanged += (_, _) => (_canvas.MinWidth, _canvas.MinHeight) = (Math.Max(0, surface.ActualWidth - 2), Math.Max(0, surface.ActualHeight - 2));   // zemin bütün alanı kaplar
        var middle = Panel(surface, new Thickness(12, 0, 12, 0));
        middle.Padding = new Thickness(2);
        Grid.SetColumn(middle, 1);
        body.Children.Add(middle);
        var right = Panel(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _side });
        Grid.SetColumn(right, 2);
        body.Children.Add(right);
        Grid.SetRow(body, 2);
        root.Children.Add(body);

        var foot = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(20, 12, 20, 16) };
        foot.Children.Add(new WUI.Button { Content = "Vazgeç", MinWidth = 100, Margin = new Thickness(0, 0, 8, 0), IsCancel = true });
        var save = new WUI.Button { Content = "Kaydet", Icon = Ui.Symbol(WUI.SymbolRegular.Save24), Appearance = WUI.ControlAppearance.Primary, MinWidth = 120 };
        save.Click += async (_, _) =>
        {
            try { Apply(); DialogResult = true; }
            catch (ArgumentException x) { await Ui.Info(x.Message, "Eksik bilgi"); }
        };
        foot.Children.Add(save);
        Grid.SetRow(foot, 3);
        root.Children.Add(foot);
        Content = root;

        BuildToolbox();
        _canvas.MouseLeftButtonDown += (_, e) => { if (e.OriginalSource == _canvas) { Select(null); _canvas.Focus(); } };
        _canvas.MouseMove += Canvas_MouseMove;
        _canvas.MouseLeftButtonUp += Canvas_MouseUp;
        _canvas.LostMouseCapture += (_, _) => EndDrag();
        _canvas.DragOver += (_, e) => { e.Effects = e.Data.GetDataPresent(DragFormat) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
        _canvas.Drop += (_, e) =>
        {
            if (e.Data.GetData(DragFormat) is not PlanStep step) return;
            var at = e.GetPosition(_canvas);
            Add(step, new Point(at.X - BoxWidth / 2, at.Y - BoxHeight / 2));
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Delete || _selected == null || Keyboard.FocusedElement is TextBox) return;
            Remove(_selected);
            e.Handled = true;
        };
        _timer.Tick += (_, _) => RefreshState();
        Loaded += (_, _) => { if (plan.Id != 0) _timer.Start(); };
        Closed += (_, _) => _timer.Stop();
        if (plan.Id != 0) _state = Plans.State(plan.Id);
        Draw();
        ShowSide();
    }

    /// <summary>Verilen işle başlayan yeni plan; sonradan tıklanan ilk görev bu işe bağlanır.</summary>
    public static PlanWindow StartingWith(Plan plan, Job job)
    {
        plan.Name = job.Name + " akışı";
        for (var i = 2; Db.Plans().Any(p => string.Equals(p.Name, plan.Name, StringComparison.OrdinalIgnoreCase)); i++) plan.Name = $"{job.Name} akışı {i}";
        var window = new PlanWindow(plan);
        window.Add(new PlanStep { Kind = "job", RefId = job.Id });
        return window;
    }

    /// <summary>Ekrandakini planın asıl kaydına yazar; eksik varsa ArgumentException.</summary>
    public void Apply()
    {
        (Plan.Name, Plan.Schedule) = (_name.Text.Trim(), _schedule.Value);
        Plans.Check(Plan);
        (_original.Name, _original.Schedule, _original.Steps, _original.Links) = (Plan.Name, Plan.Schedule, Plan.Steps, Plan.Links);
    }

    // ---- görev kutusu -----------------------------------------------------------------------------

    private void BuildToolbox()
    {
        if (_jobs.Count + _rules.Count > 0) Header("İşlerim");
        foreach (var j in _jobs) Tool(j.Name, "Bu işi çalıştırır. İşin kendi ayarları geçerlidir.", () => new PlanStep { Kind = "job", RefId = j.Id }, Look(new PlanStep { Kind = "job", RefId = j.Id }));
        foreach (var r in _rules) Tool(r.Name, "Klasör taşıma kuralını çalıştırır.", () => new PlanStep { Kind = "rule", RefId = r.Id }, Look(new PlanStep { Kind = "rule" }));
        Header("SQL Server bakımı");
        foreach (var (kind, label, hint) in Plans.SqlTasks) Tool(label, hint, () => new PlanStep { Kind = kind, RefId = SqlServers().FirstOrDefault()?.Id ?? 0 }, Look(new PlanStep { Kind = kind }));
        Header("Diğer");
        Tool("Yedek denetimi", "Hedefteki yedeklerin sağlam olduğunu denetler (hızlı denetim).", () => new PlanStep { Kind = "audit" }, Look(new PlanStep { Kind = "audit" }));
        Tool("E-posta gönder", "Ayarlar'daki e-posta adresine o ana kadarki sonucu gönderir.", () => new PlanStep { Kind = "mail" }, Look(new PlanStep { Kind = "mail" }));
    }

    private List<Job> SqlServers() => _jobs.Where(j => j is { Mode: "database", DbEngine: "mssql" }).ToList();

    private void Header(string text) => _toolbox.Children.Add(new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, FontSize = 12, Opacity = 0.7, Margin = new Thickness(4, _toolbox.Children.Count == 0 ? 0 : 12, 0, 4) });

    private void Tool(string label, string hint, Func<PlanStep> make, (WUI.SymbolRegular Icon, Brush Color) look)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(Tile(look.Icon, look.Color, 26, soft: true));
        row.Children.Add(new TextBlock { Text = label, FontSize = 12.5, MaxWidth = 146, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        var item = new Border { Child = row, Padding = new Thickness(6, 4, 6, 4), CornerRadius = new CornerRadius(8), Background = Brushes.Transparent, Cursor = Cursors.Hand, ToolTip = $"{label}\n{hint}" };
        item.MouseEnter += (_, _) => item.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
        item.MouseLeave += (_, _) => item.Background = Brushes.Transparent;
        Point? down = null;
        item.MouseLeftButtonDown += (_, e) => down = e.GetPosition(this);
        item.MouseMove += (_, e) =>
        {
            if (down is not { } from || e.LeftButton != MouseButtonState.Pressed) return;
            var d = e.GetPosition(this) - from;
            if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            down = null;
            DragDrop.DoDragDrop(item, new DataObject(DragFormat, make()), DragDropEffects.Copy);
        };
        item.MouseLeftButtonUp += (_, _) => { if (down != null) { down = null; Add(make()); } };
        _toolbox.Children.Add(item);
    }

    // ---- adım ve ok ekleme ------------------------------------------------------------------------

    /// <summary>Adım ekler. Yer verilmezse seçili (yoksa en alttaki) kutunun altına konur ve ona bağlanır.</summary>
    public PlanStep Add(PlanStep step, Point? at = null)
    {
        if (at is { } p) (step.X, step.Y) = (Math.Max(8, p.X), Math.Max(8, p.Y));
        else
        {
            var above = _selected as PlanStep ?? Plan.Steps.OrderBy(s => s.Y).LastOrDefault();
            (step.X, step.Y) = above == null ? (24, 24) : (above.X, above.Y + BoxHeight + Gap);
            while (Plan.Steps.Any(s => Math.Abs(s.X - step.X) < BoxWidth && Math.Abs(s.Y - step.Y) < BoxHeight)) step.X += BoxWidth + 30;
            if (above != null) Plan.Links.Add(new PlanLink { From = above.Key, To = step.Key });
        }
        Plan.Steps.Add(step);
        Select(step);
        _boxes[step.Key].BringIntoView();
        return step;
    }

    /// <summary>İki adımı okla bağlar; aynı ok varsa ya da döngü oluşacaksa eklenmez ve nedeni döner.</summary>
    public string? Connect(PlanStep from, PlanStep to, string when = "success")
    {
        if (from == to) return null;
        if (Plan.Links.FirstOrDefault(l => l.From == from.Key && l.To == to.Key) is { } known) { Select(known); return null; }
        if (Plans.MakesLoop(Plan, from.Key, to.Key)) return "Bu ok bir döngü oluşturur: adımlar birbirini bekler ve plan hiç bitmez.";
        var link = new PlanLink { From = from.Key, To = to.Key, When = when };
        Plan.Links.Add(link);
        Select(link);
        return null;
    }

    private void Remove(object item)
    {
        if (item is PlanStep s)
        {
            Plan.Steps.Remove(s);
            Plan.Links.RemoveAll(l => l.From == s.Key || l.To == s.Key);
        }
        else if (item is PlanLink l) Plan.Links.Remove(l);
        Select(null);
    }

    private void Select(object? item)
    {
        _selected = item;
        Draw();
        ShowSide();
    }

    // ---- çizim ------------------------------------------------------------------------------------

    private (WUI.SymbolRegular Icon, Brush Color) Look(PlanStep s) => s.Kind switch
    {
        "job" => _jobs.FirstOrDefault(j => j.Id == s.RefId)?.Mode switch
        {
            "database" => (WUI.SymbolRegular.Database24, Fmt.Violet),
            "sync" => (WUI.SymbolRegular.ArrowSync24, Fmt.Success),
            _ => (WUI.SymbolRegular.Folder24, Fmt.Indigo),
        },
        "rule" => (WUI.SymbolRegular.FolderArrowRight24, Fmt.Indigo),
        "audit" => (WUI.SymbolRegular.ShieldCheckmark24, Fmt.Success),
        "mail" => (WUI.SymbolRegular.Mail24, Fmt.Warning),
        "checkdb" => (WUI.SymbolRegular.DatabaseSearch24, Fmt.Teal),
        "tsql" => (WUI.SymbolRegular.Code24, Fmt.Teal),
        "stats" => (WUI.SymbolRegular.DataBarVertical24, Fmt.Teal),
        _ => (WUI.SymbolRegular.Wrench24, Fmt.Teal),
    };

    /// <summary>Tasarım alanının noktalı zemini.</summary>
    private static Brush Dots()
    {
        var dot = new GeometryDrawing(new SolidColorBrush(Color.FromArgb(46, 128, 140, 160)), null, new EllipseGeometry(new Point(12, 12), 1.1, 1.1));
        var brush = new DrawingBrush(dot) { TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 24, 24), ViewportUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, 24, 24), ViewboxUnits = BrushMappingMode.Absolute };
        brush.Freeze();
        return brush;
    }

    /// <summary>Simge kutucuğu: soft açık tonlu zemin, değilse renk geçişli zemin üzerinde beyaz simge.</summary>
    private static Border Tile(WUI.SymbolRegular icon, Brush color, double size, bool soft = false)
    {
        var c = ((SolidColorBrush)color).Color;
        static byte Darker(byte v) => (byte)(v * 0.68);
        Brush back = soft ? new SolidColorBrush(Color.FromArgb(38, c.R, c.G, c.B)) : new LinearGradientBrush(c, Color.FromRgb(Darker(c.R), Darker(c.G), Darker(c.B)), 50);
        return new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(size * 0.28), Background = back, Margin = new Thickness(0, 0, size > 30 ? 12 : 9, 0), VerticalAlignment = VerticalAlignment.Center,
            Child = new WUI.SymbolIcon { Symbol = icon, FontSize = size * 0.54, Foreground = soft ? color : Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
    }

    /// <summary>Kutunun sağındaki durum simgesi; süren adımda dönen halka.</summary>
    private static UIElement? Badge(string status) => status switch
    {
        "running" => new WUI.ProgressRing { IsIndeterminate = true, Width = 20, Height = 20, VerticalAlignment = VerticalAlignment.Center },
        "success" => Mark(WUI.SymbolRegular.CheckmarkCircle24, Fmt.Success),
        "warning" or "deferred" => Mark(WUI.SymbolRegular.Warning24, Fmt.Warning),
        "failed" or "corrupt" or "ransomware" => Mark(WUI.SymbolRegular.DismissCircle24, Fmt.Danger),
        "waiting" => Mark(WUI.SymbolRegular.Clock24, Fmt.Neutral),
        _ => Mark(WUI.SymbolRegular.SubtractCircle24, Fmt.Neutral),
    };

    private static WUI.SymbolIcon Mark(WUI.SymbolRegular icon, Brush color) => new() { Symbol = icon, Foreground = color, FontSize = 20, Filled = true, VerticalAlignment = VerticalAlignment.Center };

    public static (string Text, Brush Color) When(string when) => when switch
    {
        "failure" => ("hata olursa", Fmt.Danger),
        "always" => ("her durumda", Fmt.Indigo),
        _ => ("başarılıysa", Fmt.Success),
    };

    private void Draw()
    {
        _canvas.Children.Clear();
        _boxes.Clear();
        // Koşul etiketleri en son çizilir: başka bir okun çizgisi yazının üstünden geçmesin.
        foreach (var tag in Plan.Links.Select(DrawLink).ToList()) tag?.Invoke();
        foreach (var s in Plan.Steps) DrawBox(s);
        if (Plan.Steps.Count == 0)
        {
            Canvas.SetLeft(_empty, 24);
            Canvas.SetTop(_empty, 150);
            _canvas.Children.Add(_empty);
        }
        _canvas.Width = Math.Max(520, Plan.Steps.Select(s => s.X + BoxWidth + 20).DefaultIfEmpty(0).Max());
        _canvas.Height = Math.Max(460, Plan.Steps.Select(s => s.Y + BoxHeight + 50).DefaultIfEmpty(0).Max());
    }

    private void DrawBox(PlanStep s)
    {
        var (title, sub) = Plans.Describe(s);
        var (icon, color) = Look(s);
        var state = _state.GetValueOrDefault(s.Key);
        var chosen = _selected == s;

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(Tile(icon, color, 42));
        if (state != null && Badge(state.Status) is { } badge)
        {
            Grid.SetColumn(badge, 2);
            grid.Children.Add(badge);
        }
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        text.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 13.5, TextTrimming = TextTrimming.CharacterEllipsis });
        var second = new TextBlock { Text = sub, FontSize = 11.5, Opacity = 0.7, TextTrimming = TextTrimming.CharacterEllipsis };
        if (state is { Status: not "waiting" })
        {
            var (label, brush) = state.Status == "deferred" ? ("Ertelendi", Fmt.Warning) : Fmt.Status(state.Status);
            (second.Text, second.Foreground, second.Opacity) = (label + (state.Ended.Length > 0 ? " · " + state.Ended[..5] : state.Started.Length > 0 ? " · " + state.Started[..5] + " başladı" : ""), brush, 1);
        }
        else if (state != null) second.Text = "Bekliyor";
        text.Children.Add(second);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        // Gölge ayrı bir katmandadır: efekt verilen kutunun yazısı bulanıklaşır.
        var shadow = new Border { Width = BoxWidth, Height = BoxHeight, CornerRadius = new CornerRadius(14), IsHitTestVisible = false, Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = chosen ? 26 : 16, ShadowDepth = 4, Direction = 270, Opacity = chosen ? 0.45 : 0.28 } };
        shadow.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorTertiaryBrush");
        Place(shadow, s.X, s.Y);
        var box = new Border { Width = BoxWidth, Height = BoxHeight, CornerRadius = new CornerRadius(14), Padding = new Thickness(14, 0, 12, 0), BorderThickness = new Thickness(chosen ? 2 : 1), Child = grid, Cursor = Cursors.SizeAll,
            ToolTip = state is { Detail.Length: > 0 } ? $"{title}\n{state.Detail}" : title };
        box.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorTertiaryBrush");
        if (chosen) box.SetResourceReference(Border.BorderBrushProperty, "AccentFillColorDefaultBrush");
        else if (state is { Status: not ("waiting" or "skipped") }) box.BorderBrush = Fmt.Status(state.Status).Color;
        else box.SetResourceReference(Border.BorderBrushProperty, "ControlStrokeColorDefaultBrush");
        box.MouseLeftButtonDown += (_, e) =>
        {
            _grab = e.GetPosition(_canvas) - new Vector(s.X, s.Y);
            Select(s);
            _moving = s;
            _canvas.Focus();
            _canvas.CaptureMouse();
            e.Handled = true;
        };
        Place(box, s.X, s.Y);
        _boxes[s.Key] = box;

        var port = new Ellipse { Width = 16, Height = 16, Fill = Fmt.Success, Stroke = Brushes.White, StrokeThickness = 2.5, Cursor = Cursors.Cross, ToolTip = "Bağlamak için buradan başka bir kutuya sürükleyin" };
        port.MouseLeftButtonDown += (_, e) =>
        {
            _linking = s;
            _rubber = new Line { X1 = s.X + BoxWidth / 2, Y1 = s.Y + BoxHeight, X2 = s.X + BoxWidth / 2, Y2 = s.Y + BoxHeight, Stroke = Fmt.Success, StrokeThickness = 2, StrokeDashArray = new DoubleCollection { 4, 3 }, IsHitTestVisible = false };
            _canvas.Children.Add(_rubber);
            _canvas.CaptureMouse();
            e.Handled = true;
        };
        Place(port, s.X + BoxWidth / 2 - 8, s.Y + BoxHeight - 8);
    }

    private void Place(UIElement element, double x, double y)
    {
        Canvas.SetLeft(element, x);
        Canvas.SetTop(element, y);
        _canvas.Children.Add(element);
    }

    private Action? DrawLink(PlanLink l)
    {
        if (Plan.Steps.FirstOrDefault(s => s.Key == l.From) is not { } a || Plan.Steps.FirstOrDefault(s => s.Key == l.To) is not { } b) return null;
        var (label, color) = When(l.When);
        var (from, to) = (new Point(a.X + BoxWidth / 2, a.Y + BoxHeight + 6), new Point(b.X + BoxWidth / 2, b.Y - 2));
        var bend = Math.Max(24, Math.Abs(to.Y - from.Y) / 2);
        var line = new PathGeometry(new[] { new PathFigure(from, new[] { new BezierSegment(new Point(from.X, from.Y + bend), new Point(to.X, to.Y - bend), new Point(to.X, to.Y - 8), true) }, false) });
        var head = new PathGeometry(new[] { new PathFigure(to, new[] { new LineSegment(new Point(to.X - 6, to.Y - 10), true), new LineSegment(new Point(to.X + 6, to.Y - 10), true) }, true) });
        void Pick(object _, MouseButtonEventArgs e) { Select(l); _canvas.Focus(); e.Handled = true; }
        // İnce çizgiye tıklamak zor: altında görünmeyen kalın bir çizgi durur.
        var hit = new System.Windows.Shapes.Path { Data = line, Stroke = Brushes.Transparent, StrokeThickness = 16, Cursor = Cursors.Hand };
        hit.MouseLeftButtonDown += Pick;
        _canvas.Children.Add(new System.Windows.Shapes.Path { Data = line, Stroke = color, StrokeThickness = _selected == l ? 4 : 2.5, StrokeStartLineCap = PenLineCap.Round, IsHitTestVisible = false });
        _canvas.Children.Add(new System.Windows.Shapes.Path { Data = head, Fill = color, IsHitTestVisible = false });
        _canvas.Children.Add(hit);
        var tag = new Border { CornerRadius = new CornerRadius(11), Padding = new Thickness(9, 2, 9, 3), BorderBrush = color, BorderThickness = new Thickness(1.5), Cursor = Cursors.Hand, ToolTip = "Koşulu değiştirmek için tıklayın", Child = new TextBlock { Text = label, FontSize = 11, Foreground = color, FontWeight = FontWeights.SemiBold } };
        tag.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
        tag.MouseLeftButtonDown += Pick;
        return () => Place(tag, (from.X + to.X) / 2 + 10, (from.Y + to.Y) / 2 - 14);
    }

    // ---- fare -------------------------------------------------------------------------------------

    private void Canvas_MouseMove(object sender, MouseEventArgs e)
    {
        var at = e.GetPosition(_canvas);
        if (_moving is { } s)
        {
            (s.X, s.Y) = (Math.Max(8, Math.Round((at.X - _grab.X) / 8) * 8), Math.Max(8, Math.Round((at.Y - _grab.Y) / 8) * 8));
            Draw();
        }
        else if (_rubber != null) (_rubber.X2, _rubber.Y2) = (at.X, at.Y);
    }

    private void Canvas_MouseUp(object sender, MouseButtonEventArgs e) => Release(e.GetPosition(_canvas));

    /// <summary>Fare bırakıldı: çekilen ok bir kutunun üstündeyse iki adım bağlanır.</summary>
    public void Release(Point at)
    {
        var from = _linking;
        _canvas.ReleaseMouseCapture();
        EndDrag();
        if (from == null || Plan.Steps.LastOrDefault(s => new Rect(s.X, s.Y - 10, BoxWidth, BoxHeight + 20).Contains(at)) is not { } to) return;
        if (Connect(from, to) is { } why) Ui.Guard(() => Ui.Info(why, "Bağlanamadı"));
    }

    private void EndDrag()
    {
        (_moving, _linking) = (null, null);
        if (_rubber != null) _canvas.Children.Remove(_rubber);
        _rubber = null;
    }

    private void RefreshState()
    {
        if (_moving != null || _linking != null) return;
        try
        {
            var state = Plans.State(_original.Id);
            var key = JsonSerializer.Serialize(state);
            if (key == _stateKey) return;
            (_state, _stateKey) = (state, key);
            Draw();
        }
        catch (Microsoft.Data.Sqlite.SqliteException) { }   // sonraki turda okunur
    }

    // ---- sağ panel --------------------------------------------------------------------------------

    private void ShowSide()
    {
        _side.Children.Clear();
        if (_selected is PlanLink link) ShowLink(link);
        else if (_selected is PlanStep step) ShowStep(step);
        else
        {
            Heading("Nasıl çalışır");
            Tip(WUI.SymbolRegular.Add24, Fmt.Indigo, "Görev ekle", "Soldan tıklayın ya da sürükleyin.");
            Tip(WUI.SymbolRegular.Link24, Fmt.Success, "İki işi bağla", "İlk kutunun altındaki yeşil noktayı ikinci kutuya sürükleyin; ilk iş bitince ikincisi başlar.");
            Tip(WUI.SymbolRegular.BranchFork24, Fmt.Warning, "Koşul seç", "Oka tıklayın: başarılıysa, hata olursa ya da her durumda.");
            Tip(WUI.SymbolRegular.Delete24, Fmt.Danger, "Sil", "Kutuyu ya da oku seçip Delete'e basın.");
            Tip(WUI.SymbolRegular.ArrowDown24, Fmt.Teal, "Sıra", "Ok bağlanmamış kutular da çalışır; yukarıdan aşağıya.");
        }
    }

    private void Tip(WUI.SymbolRegular icon, Brush color, string title, string text)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        var tile = Tile(icon, color, 28, soft: true);
        tile.VerticalAlignment = VerticalAlignment.Top;
        row.Children.Add(tile);
        row.Children.Add(new StackPanel { Children = { new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 12.5 }, new TextBlock { Text = text, FontSize = 12, Opacity = 0.75, TextWrapping = TextWrapping.Wrap } } });
        _side.Children.Add(row);
    }

    private void Heading(string text) => _side.Children.Add(new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
    private TextBlock Text(string text, Brush? color = null)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Margin = new Thickness(0, 0, 0, 10) };
        if (color != null) block.Foreground = color; else block.Opacity = 0.8;
        _side.Children.Add(block);
        return block;
    }
    private void Caption(string text) => _side.Children.Add(new TextBlock { Text = text, FontSize = 12, Opacity = 0.8, Margin = new Thickness(0, 4, 0, 4) });

    private void DeleteButton(string label, object item)
    {
        var button = new WUI.Button { Content = label, Icon = Ui.Symbol(WUI.SymbolRegular.Delete24), Margin = new Thickness(0, 12, 0, 0) };
        button.Click += (_, _) => Remove(item);
        _side.Children.Add(button);
    }

    private void ShowLink(PlanLink l)
    {
        string Name(string key) => Plan.Steps.FirstOrDefault(s => s.Key == key) is { } s ? Plans.Describe(s).Title : "?";
        Heading("Bağlantı");
        Text($"{Name(l.From)}  →  {Name(l.To)}");
        Caption("İkinci adım ne zaman başlasın");
        foreach (var (key, label) in new[] { ("success", "Birinci başarılıysa"), ("failure", "Birinci hata verirse"), ("always", "Her durumda, birinci bitince") })
        {
            var radio = new RadioButton { Content = label, IsChecked = l.When == key };
            radio.Checked += (_, _) => { l.When = key; Draw(); };
            _side.Children.Add(radio);
        }
        DeleteButton("Oku sil", l);
    }

    private void ShowStep(PlanStep s)
    {
        if (Plan.Steps.Count == 1) Tip(WUI.SymbolRegular.Link24, Fmt.Success, "Şimdi ikinci işi seçin", "Soldaki listeden tıklayın; bu kutuya kendiliğinden bağlanır ve bu iş bitince başlar.");
        Heading(Plans.Label(s.Kind));
        if (_state.GetValueOrDefault(s.Key) is { Detail.Length: > 0 } state) Text("Son çalışma: " + state.Detail, Fmt.Status(state.Status).Color);
        if (s.Kind == "job")
        {
            Choice("Çalıştırılacak iş", _jobs, s, j => j.Name, j => j.Id);
            if (_jobs.FirstOrDefault(j => j.Id == s.RefId) is { Schedule.Type: not "none" } own)
                Text($"Bu işin kendi zamanlaması da açık ({own.Schedule.Describe()}). Plan da çalıştırırsa iki kez yedek alınır; yalnızca plan başlatsın istiyorsanız işin zamanlamasını \"Elle\" yapın.", Fmt.Warning);
        }
        else if (s.Kind == "rule") Choice("Taşıma kuralı", _rules, s, r => r.Name, r => r.Id);
        else if (Plans.IsSql(s.Kind)) ShowSql(s);
        else if (s.Kind == "mail")
        {
            Caption("Eklemek istediğiniz ileti (isteğe bağlı)");
            Editor(s, 90);
            if (Notifier.Load() is { Host.Length: 0 }) Text("E-posta ayarı yapılmamış; önce Ayarlar sayfasında tanımlayın, yoksa bu adım hata verir.", Fmt.Warning);
            else Text("O ana kadar biten adımların sonucu e-postaya eklenir.");
        }
        else Text("Hedefteki yedeklerin yerinde ve sağlam olduğuna bakar; haftalık hızlı denetimin aynısıdır.");
        DeleteButton("Adımı sil", s);
    }

    private void Choice<T>(string label, List<T> list, PlanStep s, Func<T, string> name, Func<T, long> id)
    {
        Caption(label);
        var box = new ComboBox { Margin = new Thickness(0, 0, 0, 10) };
        foreach (var item in list) box.Items.Add(name(item));
        box.SelectedIndex = list.FindIndex(x => id(x) == s.RefId);
        box.SelectionChanged += (_, _) => { if (box.SelectedIndex >= 0) { s.RefId = id(list[box.SelectedIndex]); Dispatcher.BeginInvoke(() => Select(s)); } };
        _side.Children.Add(box);
    }

    private void Editor(PlanStep s, double height, string? font = null)
    {
        var box = new TextBox { Text = s.Text, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = height, VerticalContentAlignment = VerticalAlignment.Top, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, 0, 10) };
        if (font != null) box.FontFamily = new FontFamily(font);
        box.TextChanged += (_, _) => s.Text = box.Text;
        box.LostFocus += (_, _) => Draw();
        _side.Children.Add(box);
    }

    private void ShowSql(PlanStep s)
    {
        Text(Plans.SqlTasks.First(t => t.Kind == s.Kind).Hint);
        var servers = SqlServers();
        if (servers.Count == 0)
        {
            Text("Önce SQL Yedekleme sayfasında bir SQL Server işi tanımlayın; bağlantı bilgisi o işten alınır.", Fmt.Warning);
            return;
        }
        Choice("Sunucu (bağlantısı kullanılacak iş)", servers, s, j => $"{j.DbServer} ({j.Name})", j => j.Id);
        if (s.Kind == "tsql")
        {
            Caption("Komut");
            Editor(s, 130, "Cascadia Mono, Consolas");
        }
        Caption(s.Kind == "tsql" ? "Veritabanları (seçilmezse master)" : "Veritabanları (seçilmezse hepsi)");
        var list = new StackPanel();
        void Fill(IEnumerable<string> names)
        {
            list.Children.Clear();
            foreach (var n in names.Union(s.Databases, StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase))
            {
                var check = new CheckBox { Content = new TextBlock { Text = n }, IsChecked = s.Databases.Contains(n, StringComparer.OrdinalIgnoreCase) };
                check.Click += (_, _) =>
                {
                    s.Databases.RemoveAll(d => string.Equals(d, n, StringComparison.OrdinalIgnoreCase));
                    if (check.IsChecked == true) s.Databases.Add(n);
                    Draw();
                };
                list.Children.Add(check);
            }
        }
        Fill(Array.Empty<string>());
        _side.Children.Add(list);
        var load = new WUI.Button { Content = "Veritabanlarını listele", Icon = Ui.Symbol(WUI.SymbolRegular.Database24) };
        load.Click += (_, _) => Ui.Guard(async () =>
        {
            if (servers.FirstOrDefault(j => j.Id == s.RefId) is not { } server) return;
            load.IsEnabled = false;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                var all = await Task.Run(() => MsSql.ListAsync(server, cts.Token), cts.Token);
                Fill(MsSql.Select(new Job { DbAll = true }, all).Select(d => d.Name));
            }
            finally { load.IsEnabled = true; }
        });
        _side.Children.Add(load);
    }

    private static StackPanel Labeled(string label, UIElement content) =>
        new() { Children = { new TextBlock { Text = label, FontSize = 12, Opacity = 0.8, Margin = new Thickness(0, 0, 0, 5) }, content } };

    private static Border Panel(UIElement content, Thickness margin = default)
    {
        var border = new Border { Child = content, Padding = new Thickness(12), Margin = margin, CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1) };
        border.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        return border;
    }
}

public sealed class PlansPage : BoardPage
{
    protected override string? LiveKind => "plan";

    public PlansPage()
    {
        Board.Setup("Görev Planları", "İşleri ve SQL Server bakımını oklarla birbirine bağlayın; biri bitince sıradaki kendiliğinden başlar.", "Henüz plan yok. Yeni plan ile başlayın.");
        Board.AddTop("SQL bakım planı", WUI.SymbolRegular.Wrench24, () => Ui.Guard(async () =>
        {
            if (Db.Jobs().FirstOrDefault(j => j is { Mode: "database", DbEngine: "mssql" }) is { } server) await EditAsync(Plans.Maintenance(server));
            else await Ui.Info("Önce SQL Yedekleme sayfasında bir SQL Server işi tanımlayın; bakım o işin sunucu bağlantısını kullanır.");
        }));
        Board.AddTop("Yeni plan", WUI.SymbolRegular.Add24, () => Ui.Guard(() => EditAsync(new Plan())), primary: true);
    }

    protected override Task ReloadAsync()
    {
        var cards = Db.Plans().Select(p =>
        {
            var last = Db.LastRun("plan", p.Id);
            var (status, color) = Fmt.Status(last?.Status);
            var chips = p.Steps.OrderBy(s => s.Y).ThenBy(s => s.X).Select((s, i) => $"{i + 1}. {Plans.Describe(s).Title}").ToList();
            if (chips.Count > 5) chips = chips.Take(5).Append($"+{chips.Count - 5}").ToList();
            var open = new RelayCommand(() => Ui.Guard(() => EditAsync(p)));
            var actions = new[]
            {
                new CardAction("Şimdi çalıştır", WUI.SymbolRegular.Play24, new RelayCommand(() => Ui.Guard(() => RunAsync(p)))),
                new CardAction("Düzenle", WUI.SymbolRegular.Edit24, open),
                new CardAction("Sil", WUI.SymbolRegular.Delete24, new RelayCommand(() => Ui.Guard(() => DeleteAsync(p))), true),
            };
            return new CardVm(WUI.SymbolRegular.Flow20, Fmt.Teal, p.Name, $"{p.Steps.Count} adım", chips.ToArray(), status, color, p.Schedule.Describe() + LastTime(last), actions) { Live = LiveFor("plan", p.Id), Open = open };
        }).ToList();
        Board.SetGroups(cards.GroupBy(_ => "Planlar"));
        return Task.CompletedTask;
    }

    private async Task RunAsync(Plan plan)
    {
        if (await Ui.ConfirmWorkHours(plan.Steps.Where(s => s.Kind == "job").Select(s => Db.GetJob(s.RefId)).OfType<Job>().ToArray())) StartRun("plan", plan.Id, plan.Name);
    }

    private async Task EditAsync(Plan plan)
    {
        if (await SaveAsync(new PlanWindow(plan) { Owner = OwnerWindow }, plan)) await ReloadAsync();
    }

    /// <summary>İşi başka bir işe bağlar: işin planı varsa o açılır, yoksa ilk kutusu bu iş olan yeni bir plan.</summary>
    public static async Task LinkAsync(Job job, Window owner)
    {
        var plan = Db.Plans().FirstOrDefault(p => p.Steps.Any(s => s.Kind == "job" && s.RefId == job.Id));
        var window = plan != null ? new PlanWindow(plan) : PlanWindow.StartingWith(plan = new Plan(), job);
        window.Owner = owner;
        await SaveAsync(window, plan);
    }

    private static async Task<bool> SaveAsync(PlanWindow window, Plan plan)
    {
        if (window.ShowDialog() != true) return false;
        Db.Save(plan);
        // Adımlar değişmiş olabilir: eski adımların açık sorunları hiç kapanmazdı. Sorun sürüyorsa sonraki çalışma yeniden açar.
        Problems.Resolve(Problems.List(0, true).Where(p => p.Kind == "plan" && p.RefId == plan.Id).Select(p => p.Id));
        await TaskPlanner.ApplyAsync(plan);
        return true;
    }

    private async Task DeleteAsync(Plan plan)
    {
        if (!await Ui.Confirm($"\"{plan.Name}\" planı ve zamanlaması silinsin mi? İçindeki işler ve yedekler silinmez.")) return;
        await TaskPlanner.RemoveAsync(TaskPlanner.PlanTask(plan.Id));
        Db.DeletePlan(plan.Id);
        await ReloadAsync();
    }
}
