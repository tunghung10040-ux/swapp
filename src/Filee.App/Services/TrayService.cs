// System tray icon: open settings, pause gestures, install a new version, quit.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Filee.Core.Localization;
using Filee.Core.Platform;
using Filee.Core.Settings;

namespace Filee.App.Services;

public sealed class TrayService(UserDataStore store, ILocalizer loc, IPlatformServices platform, WindowService windows,
    UpdateService updates)
{
    private TrayIcon? _tray;
    private NativeMenuItem? _open, _pause, _quit, _update, _check, _feedback;
    private (bool Template, bool Dot)? _icon;
    // The two Windows icons are made once and reused, so no icon handles pile up while Swapp sits in the tray.
    private WindowIcon? _plain, _dotted;

    public void Create(Application app)
    {
        // Avalonia builds the Windows tray menu in a window of its own, named "AvaloniaTrayPopupRoot_<tooltip>".
        Control.LoadedEvent.AddClassHandler<Window>((window, _) =>
        {
            if (window.Name?.StartsWith("AvaloniaTrayPopupRoot_", StringComparison.Ordinal) == true)
                window.RequestedThemeVariant = Application.Current?.RequestedThemeVariant;
        });

        _open = new NativeMenuItem();
        _open.Click += (_, _) => windows.ShowMain();
        _pause = new NativeMenuItem();
        _pause.Click += (_, _) =>
        {
            store.Settings.Paused = !store.Settings.Paused;
            store.SaveSettings();
        };
        _quit = new NativeMenuItem();
        _quit.Click += (_, _) => (app.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
        _update = new NativeMenuItem();
        _update.Click += async (_, _) => await windows.StartUpdateAsync(updates);
        _check = new NativeMenuItem();
        _check.Click += async (_, _) => await CheckNowAsync();
        _feedback = new NativeMenuItem();
        _feedback.Click += (_, _) => Views.FeedbackWindow.Open();

        _tray = new TrayIcon
        {
            // Set before the icon is attached: on macOS Avalonia passes the tooltip to native code, which can't take null.
            ToolTipText = platform.SupportsDockVisibility ? "" : "Swapp",
            Menu = new NativeMenu { Items = { _open, _pause, _check, _feedback, new NativeMenuItemSeparator(), _quit } },
            IsVisible = store.Settings.ShowMenuBarIcon,
        };
        ApplyIcon();
        _tray.Clicked += (_, _) => windows.ShowMain();
        TrayIcon.SetIcons(app, [_tray]);

        Refresh();
        loc.LanguageChanged += (_, _) => Refresh();
        store.SettingsChanged += (_, _) => Refresh();
        updates.PropertyChanged += (_, e) =>
        {
            if (UpdateTexts.Affects(e.PropertyName))
                Refresh();
        };
    }

    private void Refresh()
    {
        if (_tray?.Menu is not { } menu)
            return;
        _tray.IsVisible = store.Settings.ShowMenuBarIcon;
        ApplyIcon();
        // "Update now" sits at the top of the menu while a newer version is out ("Downloading… 42%" meanwhile).
        if (updates.LatestVersion is { } latest)
        {
            _update!.Header = updates.Step is UpdateStep.Downloading or UpdateStep.Installing
                ? UpdateTexts.Short(updates, loc)
                : loc.Format("tray.update_now", latest);
            if (!menu.Items.Contains(_update))
                menu.Items.Insert(0, _update);
        }
        else
        {
            menu.Items.Remove(_update!);
        }
        _open!.Header = loc["tray.open"];
        _pause!.Header = store.Settings.Paused ? loc["tray.resume"] : loc["tray.pause"];
        _check!.Header = loc["tray.check_updates"];
        _feedback!.Header = loc["tray.feedback"];
        _quit!.Header = loc["tray.quit"];
        _tray.ToolTipText = ToolTip();
    }

    /// <summary>
    /// The hint shown when the pointer rests on the icon. The macOS menu bar icon has none: macOS 27.2 can leave a
    /// menu bar item's tooltip on screen, far from the icon, until the item is hovered or clicked (#1193), and the
    /// menu already says whether shortcuts are paused.
    /// </summary>
    private string ToolTip()
    {
        if (platform.SupportsDockVisibility)
            return "";
        if (updates.LatestVersion is { } latest)
            return loc.Format("tray.tooltip_update", latest);
        var drag = store.Settings.Triggers.FirstOrDefault(t => t.Enabled && t.Kind == TriggerKind.Drag);
        return store.Settings.Paused
            ? loc["triggers.paused"]
            : loc.Format("tray.tooltip", drag is null ? "—" : GestureText.Modifiers(drag.Modifiers));
    }

    /// <summary>The menu's "Check for updates": says what came of it.</summary>
    private async Task CheckNowAsync()
    {
        var newer = await updates.CheckAsync();
        var message = updates.LastCheckFailed ? loc["update.check_failed"]
            : newer is not null ? loc.Format("general.update_available", newer)
            : loc.Format("general.update_none", UpdateService.CurrentVersion);
        await windows.MessageAsync(null, message);
    }

    /// <summary>
    /// The macOS menu bar gets a one-colour template icon unless the coloured one is chosen; the system paints a
    /// template white or black to match the bar. Windows and Linux keep the coloured icon, with a blue-green dot in
    /// the lower corner while an update is out.
    /// </summary>
    private void ApplyIcon()
    {
        var template = platform.SupportsDockVisibility && !store.Settings.ColoredMenuBarIcon;
        var dot = !template && updates.LatestVersion is not null;
        if (_tray is null || _icon == (template, dot))
            return;
        _icon = (template, dot);
        // Icon first: Avalonia marks the image already in the menu bar as a template, not the next one.
        if (template)
        {
            using var stream = AssetLoader.Open(new Uri("avares://Swapp/Assets/Icons/swapp-logo.png"));
            _tray.Icon = new WindowIcon(stream);
        }
        else
        {
            _tray.Icon = dot ? _dotted ??= MakeDottedIcon() : _plain ??= MakeIcon();
        }
        MacOSProperties.SetIsTemplateIcon(_tray, template);
    }

    private static WindowIcon MakeIcon()
    {
        using var stream = AssetLoader.Open(new Uri("avares://Swapp/Assets/Icons/swapp.ico"));
        return new WindowIcon(stream);
    }

    private static WindowIcon MakeDottedIcon()
    {
        const int size = 64;
        using var stream = AssetLoader.Open(new Uri("avares://Swapp/Assets/Icons/swapp.ico"));
        using var source = new Bitmap(stream);
        using var target = new RenderTargetBitmap(new PixelSize(size, size));
        using (var context = target.CreateDrawingContext())
        {
            context.DrawImage(source, new Rect(source.Size), new Rect(0, 0, size, size));
            var centre = new Point(size - 16, size - 16);
            context.DrawEllipse(Brushes.White, null, centre, 16, 16);
            context.DrawEllipse(new SolidColorBrush(Color.Parse("#0EA5E9")), null, centre, 12, 12);
        }
        using var png = new MemoryStream();
        target.Save(png);
        png.Position = 0;
        return new WindowIcon(png);
    }

    public void Dispose() => _tray?.Dispose();
}
