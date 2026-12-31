using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Filee.App.Services;
using Filee.Core.Localization;

namespace Filee.App.Views;

/// <summary>The feedback form. One at a time; everything it holds is released when it closes.</summary>
public partial class FeedbackWindow : Window
{
    private const int MaxImages = 3;

    private static FeedbackWindow? _open;

    private readonly ILocalizer _loc = AppHost.Get<ILocalizer>();
    private readonly List<FeedbackImage> _bugImages = [];
    private readonly List<FeedbackImage> _featureImages = [];
    private readonly CancellationTokenSource _closing = new();
    private int _rating;
    private bool _sending;
    private string _statusKey = "";

    public FeedbackWindow()
    {
        InitializeComponent();
        Motion.Track(this);
        UiZoom.Track(this);
        VersionBox.Text = UpdateService.CurrentVersion;
        _loc.LanguageChanged += OnLanguageChanged;
        RefreshTexts();
    }

    /// <summary>Opens the form (or brings the open one forward), with a box already ticked if asked.</summary>
    public static void Open(bool bug = false, bool feature = false)
    {
        _open ??= new FeedbackWindow();
        if (bug)
            _open.BugBox.IsChecked = true;
        if (feature)
            _open.FeatureBox.IsChecked = true;
        _open.Show();
        if (_open.WindowState == WindowState.Minimized)
            _open.WindowState = WindowState.Normal;
        _open.Activate();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _closing.Cancel();
        _loc.LanguageChanged -= OnLanguageChanged;
        if (ReferenceEquals(_open, this))
            _open = null;
        ReleaseImages();
    }

    private void ReleaseImages()
    {
        foreach (var image in _bugImages.Concat(_featureImages))
            Array.Clear(image.Data);
        _bugImages.Clear();
        _featureImages.Clear();
        BugList.Children.Clear();
        FeatureList.Children.Clear();
        GC.Collect();
    }

    private void OnLanguageChanged(object? sender, EventArgs e) => RefreshTexts();

    private void RefreshTexts()
    {
        foreach (var star in Stars.Children.OfType<Button>())
        {
            var text = _loc.Format("feedback.star", Value(star));
            ToolTip.SetTip(star, text);
            Avalonia.Automation.AutomationProperties.SetName(star, text);
        }
        BugAdd.Content = _loc.Format("feedback.add_images", _bugImages.Count);
        FeatureAdd.Content = _loc.Format("feedback.add_images", _featureImages.Count);
        BugAdd.IsEnabled = _bugImages.Count < MaxImages;
        FeatureAdd.IsEnabled = _featureImages.Count < MaxImages;
        Status.Text = _statusKey.Length == 0 ? "" : _loc[_statusKey];
    }

    private void ShowStatus(string key)
    {
        _statusKey = key;
        RefreshTexts();
    }

    private static int Value(Button star) => int.Parse((string)star.Tag!, System.Globalization.CultureInfo.InvariantCulture);

    private void OnStar(object? sender, RoutedEventArgs e)
    {
        _rating = Value((Button)sender!);
        foreach (var star in Stars.Children.OfType<Button>())
            star.Classes.Set("on", Value(star) <= _rating);
        if (_statusKey == "feedback.need_rating")
            ShowStatus("");
    }

    private async void OnAddBugImages(object? sender, RoutedEventArgs e) => await AddImagesAsync(_bugImages, BugList);

    private async void OnAddFeatureImages(object? sender, RoutedEventArgs e) => await AddImagesAsync(_featureImages, FeatureList);

    private async Task AddImagesAsync(List<FeedbackImage> images, WrapPanel list)
    {
        var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType("PNG, JPEG") { Patterns = ["*.png", "*.jpg", "*.jpeg"] }],
        });
        var paths = picked.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
        foreach (var file in picked)
            file.Dispose();
        foreach (var path in paths)
        {
            if (images.Count >= MaxImages || _closing.IsCancellationRequested)
                break;
            var image = await Task.Run(() => FeedbackSender.LoadImage(path));
            if (image is null)
            {
                ShowStatus("feedback.bad_image");
                continue;
            }
            if (images.Count >= MaxImages || _closing.IsCancellationRequested)
                break;
            images.Add(image);
            var chip = new Button { Content = image.Name + "  ✕", Margin = new Avalonia.Thickness(0, 0, 6, 6) };
            ToolTip.SetTip(chip, _loc["feedback.remove_image"]);
            chip.Click += (_, _) =>
            {
                if (_sending)
                    return;
                images.Remove(image);
                list.Children.Remove(chip);
                Array.Clear(image.Data);
                RefreshTexts();
            };
            list.Children.Add(chip);
            RefreshTexts();
        }
    }

    private async void OnSend(object? sender, RoutedEventArgs e)
    {
        if (_sending)
            return;
        if (_rating == 0)
        {
            ShowStatus("feedback.need_rating");
            return;
        }
        var bug = BugBox.IsChecked == true;
        var feature = FeatureBox.IsChecked == true;
        var feedback = new Feedback(
            _loc.Language == "vi" ? "VI" : "EN", _rating,
            bug, bug ? BugText.Text?.Trim() ?? "" : "", bug ? [.. _bugImages] : [],
            feature, feature ? FeatureText.Text?.Trim() ?? "" : "", feature ? [.. _featureImages] : [],
            NoteText.Text?.Trim() ?? "", ContactText.Text?.Trim() ?? "");

        _sending = true;
        Form.IsEnabled = false;
        SendButton.IsEnabled = false;
        ShowStatus("feedback.sending");
        // The form goes away at once and the sending carries on in the background; a card says how it went.
        // It is only hidden, so nothing typed is lost if it fails.
        Hide();
        var sent = await Task.Run(() => FeedbackSender.SendAsync(feedback, CancellationToken.None));
        _sending = false;
        if (sent)
        {
            Close(); // releases the pictures
            await FeedbackResultWindow.ShowAsync("feedback.sent", success: true);
            return;
        }
        Form.IsEnabled = true;
        SendButton.IsEnabled = true;
        ShowStatus("");
        await FeedbackResultWindow.ShowAsync("feedback.failed", success: false);
        Show(); // back with everything still filled in, to try again
        Activate();
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
