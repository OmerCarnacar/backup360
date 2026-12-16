using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using WUI = Wpf.Ui.Controls;

namespace Backup360.UI;

/// <summary>
/// Sunucudan okunan bir görünümün üst satırı: son okuma saati ve Yenile düğmesi. Okuma sürerken düğme kapanır,
/// ekrandaki bilgi yerinde kalır; okunamazsa nedeni burada yazar. load, hata iletisini ya da başarılıysa null döner.
/// </summary>
public sealed class RefreshBar : Grid
{
    private readonly Func<Task<string?>> _load;
    private readonly TextBlock _state = new() { FontSize = 12.5, Opacity = 0.75, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(2, 0, 12, 0) };
    private readonly WUI.Button _button = new() { Content = "Yenile", Icon = new WUI.SymbolIcon(WUI.SymbolRegular.ArrowClockwise24), Padding = new Thickness(12, 5, 12, 5) };
    private DateTime? _last;

    public string State => _state.Text;
    public bool Busy => !_button.IsEnabled;

    public RefreshBar(Func<Task<string?>> load)
    {
        _load = load;
        Margin = new Thickness(0, 10, 8, 6);
        ColumnDefinitions.Add(new ColumnDefinition());
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Children.Add(_state);
        SetColumn(_button, 1);
        Children.Add(_button);
        _button.Click += async (_, _) => await RunAsync();
    }

    public async Task RunAsync()
    {
        if (Busy) return;
        _button.IsEnabled = false;
        _state.Text = "Sunucudan okunuyor…";
        _state.ToolTip = null;
        string? error = null;
        try
        {
            error = await _load();
            if (error == null) _last = DateTime.Now;
        }
        finally
        {
            var last = _last is { } t ? "Son okuma: " + t.ToString("HH:mm:ss", CultureInfo.InvariantCulture) : "";
            _state.Text = error == null ? last : $"Okunamadı: {error}" + (last == "" ? "" : $" ({last})");
            _state.ToolTip = error;
            _button.IsEnabled = true;
        }
    }
}
