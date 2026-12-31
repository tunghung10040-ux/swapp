using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Filee.App.Services;
using Filee.Core.Localization;

namespace Filee.App.Views;

/// <summary>"Sent" or "not sent", closed by its button or after 2.5 seconds.</summary>
public partial class FeedbackResultWindow : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2.5) };

    public FeedbackResultWindow()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => Close();
        Opened += (_, _) => _timer.Start();
        Closed += (_, _) => _timer.Stop();
    }

    /// <summary>Shows the card; completes when it has closed.</summary>
    public static Task ShowAsync(string messageKey, bool success)
    {
        var window = new FeedbackResultWindow();
        window.Message.Text = AppHost.Get<ILocalizer>()[messageKey];
        window.Mark.Data = Application.Current?.FindResource(success ? "Icon.Check" : "Icon.Alert") as Geometry;
        window.Mark.Foreground = new SolidColorBrush(Color.Parse(success ? "#10B981" : "#F43F5E"));
        var closed = new TaskCompletionSource();
        window.Closed += (_, _) => closed.TrySetResult();
        window.Show();
        window.Activate();
        return closed.Task;
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
