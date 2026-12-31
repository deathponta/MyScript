using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PonExplorer;

public partial class MainWindow
{
    void InfoButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Window
        {
            Owner = this,
            Title = "PonExplorer 情報",
            Width = 540,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            WindowStyle = WindowStyle.SingleBorderWindow,
            ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.Height,
            Background = (Brush)FindResource("Ice"),
            Foreground = (Brush)FindResource("Ink"),
            FontFamily = (FontFamily)FindResource("Round"),
            FontSize = 14,
        };

        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock
        {
            Text = $"PonExplorer {AppVersion.Text}",
            FontSize = 18,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 0, 8),
        });

        // 最大 10 行だけ見せ、残りはスクロールする
        panel.Children.Add(new Border
        {
            Margin = new Thickness(0, 0, 0, 12),
            BorderBrush = (Brush)FindResource("SodaEdge"),
            BorderThickness = new Thickness(1),
            Child = new ScrollViewer
            {
                Height = 10 * 20,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Background = (Brush)FindResource("Ice"),
                Content = new TextBlock
                {
                    Text = AppVersion.HistoryText,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 13,
                    LineHeight = 20,
                    Padding = new Thickness(8),
                },
            },
        });

        var close = new Button
        {
            Content = "閉じる",
            MinWidth = 96,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        close.Click += (_, _) => dialog.Close();
        panel.Children.Add(close);

        dialog.Content = panel;
        dialog.ShowDialog();
    }
}
