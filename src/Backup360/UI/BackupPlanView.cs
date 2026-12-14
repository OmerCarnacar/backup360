using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Backup360.Core;
using WUI = Wpf.Ui.Controls;

namespace Backup360.UI;

/// <summary>Önerilen yedekleme planı: veritabanı başına düzen ve nedeni, notlar ve üç adımı açan düğmeler.</summary>
public static class BackupPlanView
{
    /// <summary>apply(kind): "full", "diff" ya da "log" işinin düzenleme penceresini açar; kaydedildiyse true döner.</summary>
    public static FrameworkElement Build(BackupPlan plan, Action back, Func<string, Task<bool>> apply)
    {
        var root = new StackPanel();
        var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        var backButton = new WUI.Button { Content = "Tüm veritabanları", Icon = new WUI.SymbolIcon { Symbol = WUI.SymbolRegular.ArrowLeft24 }, Margin = new Thickness(0, 0, 14, 0) };
        backButton.Click += (_, _) => back();
        head.Children.Add(backButton);
        head.Children.Add(new TextBlock { Text = "Önerilen yedekleme planı: tam + fark + log", FontSize = 17, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        root.Children.Add(head);

        // Üç adım: her biri hazır doldurulmuş iş penceresini açar; Kaydet'e basılmadan hiçbir şey değişmez.
        var steps = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1, Margin = new Thickness(-4, 0, -4, 10) };
        steps.Children.Add(Step("1", "Tam yedek: haftada bir", $"\"{plan.Full.Name}\" işi {plan.Full.Schedule.Describe()} çalışır, COPY_ONLY kapanır.", "Tam yedek işini düzenle", "full", apply));
        if (plan.Diff != null)
            steps.Children.Add(Step("2", "Fark yedeği: diğer günler", $"Yeni iş \"{plan.Diff.Name}\": {plan.Diff.Schedule.Describe()}.", "Fark işini oluştur", "diff", apply));
        if (plan.Log != null)
            steps.Children.Add(Step("3", $"Log yedeği: {plan.Log.Schedule.Describe()}", $"Yeni iş \"{plan.Log.Name}\": {plan.Log.DbNames.Count} veritabanı.", "Log işini oluştur", "log", apply));
        root.Children.Add(steps);

        root.Children.Add(new TextBlock { Text = "Veritabanı başına öneri", FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 6) });
        var table = new Grid();
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(200) });
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(300) });
        table.ColumnDefinitions.Add(new ColumnDefinition());
        void Row(int row, string a, string b, string c, bool header)
        {
            table.RowDefinitions.Add(new RowDefinition());
            var texts = new[] { a, b, c };
            for (var i = 0; i < 3; i++)
            {
                var t = new TextBlock { Text = texts[i], FontSize = header ? 12 : 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 14, 3), FontWeight = !header && i == 0 ? FontWeights.SemiBold : FontWeights.Normal };
                if (header || i == 2) t.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
                Grid.SetRow(t, row);
                Grid.SetColumn(t, i);
                table.Children.Add(t);
            }
        }
        Row(0, "Veritabanı", "Önerilen düzen", "Neden", true);
        for (var i = 0; i < plan.Advice.Count; i++) Row(i + 1, plan.Advice[i].Database, plan.Advice[i].Strategy, plan.Advice[i].Reason, false);
        root.Children.Add(table);

        root.Children.Add(new TextBlock { Text = "Bilmeniz gerekenler", FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 6) });
        foreach (var note in plan.Notes)
        {
            var t = new TextBlock { Text = "• " + note, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 5) };
            t.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            root.Children.Add(t);
        }
        return root;
    }

    private static FrameworkElement Step(string number, string title, string detail, string action, string kind, Func<string, Task<bool>> apply)
    {
        var panel = new StackPanel();
        var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        head.Children.Add(new Border
        {
            Width = 22, Height = 22, CornerRadius = new CornerRadius(11), Background = Fmt.Indigo, Margin = new Thickness(0, 0, 8, 0),
            Child = new TextBlock { Text = number, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        });
        head.Children.Add(new TextBlock { Text = title, FontSize = 13.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        panel.Children.Add(head);
        var text = new TextBlock { Text = detail, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, MinHeight = 36 };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        panel.Children.Add(text);
        var button = new WUI.Button { Content = action, Appearance = WUI.ControlAppearance.Primary, Margin = new Thickness(0, 8, 0, 0), Padding = new Thickness(12, 6, 12, 6) };
        button.Click += async (_, _) =>
        {
            if (!await apply(kind)) return;
            button.Content = "Kaydedildi";
            button.IsEnabled = false;
        };
        panel.Children.Add(button);
        return new WUI.Card { Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(4, 0, 4, 0), VerticalAlignment = VerticalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Top, Content = panel };
    }
}
