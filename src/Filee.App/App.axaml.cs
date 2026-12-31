// Application start-up: builds services, applies settings, wires global gestures to the donut toolbar.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Filee.App.Controls;
using Filee.App.Services;
using Filee.App.Services.Triggers;
using Filee.App.Views;
using Filee.Core.Conversion;
using Filee.Core.Localization;
using Filee.Core.Platform;
using Filee.Core.Presets;
using Filee.Core.Settings;
using Filee.Core.Web;
using Filee.Engines.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Filee.App;

public partial class App : Application
{
    private readonly List<string> _pendingConvertFiles = [];
    private IDisposable? _convertDebounce;
    private SelectionLaunches? _launches;
    private bool _selectionPending;

    /// <summary>Forwarded launches and empty selections can come in bursts: a few lines a minute are enough.</summary>
    private static readonly LogThrottle Throttle = new(TimeSpan.FromSeconds(30));

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        SingleSelectionGuard.Register();
        ClickAwayFocus.Register();
        CommandWClose.Register();
    }

    public override async void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            try { await PortableFirstStart.RunAsync(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Program.Log.LogError(ex, "Portable first-start preparation failed");
                desktop.Shutdown(1);
                return;
            }
            // macOS preloads settings to configure its Dock; reload after a possible import.
            if (PortableMode.IsEnabled) Program.PreloadedStore?.Load();
            AppHost.Build(preloadedStore: Program.PreloadedStore);
            Start(desktop);
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Ends Filee as the tray's Quit does.</summary>
    public static void Quit() => (Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();

    private void Start(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var log = AppHost.Get<ILogger<App>>();
        // macOS: "Convert with Swapp" in Finder's right-click menu. Registered first, so a service picked while
        // Filee wasn't running is delivered as soon as it starts. A request without files Filee can find (another
        // file manager put its selection on the pasteboard in a form Filee doesn't read) is logged with what it held.
        if (OperatingSystem.IsMacOS())
            Filee.Platform.MacOS.MacOSServicesProvider.Register(
                files => Dispatcher.UIThread.Post(() => HandleCommandLine(CommandLine.Parse(["--convert", .. files]))),
                types => log.LogWarning("Convert with Swapp was picked, but the request named no existing file; it held: {Types}",
                    types.Count == 0 ? "nothing" : string.Join(", ", types)));
        // Exceptions in UI event handlers end Filee; write them down first (they are not marked handled).
        Dispatcher.UIThread.UnhandledException += (_, e) =>
            log.LogCritical(e.Exception, "Unhandled exception on the UI thread");
        var watchdog = new UiWatchdog(action => Dispatcher.UIThread.Post(action), AppHost.Get<ILogger<UiWatchdog>>());
        watchdog.Start();
        var store = AppHost.Get<UserDataStore>();
        if (Program.PreloadedStore is null)
            store.Load();
        // The lightweight build ships with English only. Normalize older profiles so hidden language controls
        // cannot leave the application in an unsupported locale.
        if (!string.Equals(store.Settings.Language, "en", StringComparison.OrdinalIgnoreCase))
        {
            store.Settings.Language = "en";
            store.SaveSettings();
        }
        // Watermark logos (#2093) are read from this data folder's copies. Copies no preset or history entry names (a
        // logo replaced, a preset deleted) are removed now, before anything converts: a conversion running when a
        // logo was replaced still read the old one. Only the app removes them, so an unsaved choice in its preset
        // editor is never taken from under it by a command-line run.
        store.UseWatermarkLogos();
        try
        {
            store.RemoveUnusedWatermarkLogos();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "Could not tidy the watermark logos; unused ones stay until the next start");
        }
        // Before anything downloads: the proxy from Settings, read for each request so a change there applies at once.
        ProxySetting.Use(() => store.Settings.Proxy);
        if (!string.IsNullOrWhiteSpace(store.Settings.Proxy))
        {
            if (ProxySetting.TryParse(store.Settings.Proxy, out var proxy) && proxy is not null)
                log.LogInformation("Downloads go through the proxy {Proxy}", ProxySetting.Describe(proxy));
            else
                log.LogWarning("The proxy in the settings isn't a proxy address; downloads use the system's");
        }

        var loc = AppHost.Get<LocalizationService>();
        loc.Attach(this);
        if (AppHost.Get<SystemIntegrationService>().SyncFromSystem(store.Settings))
            store.SaveSettings();
        ApplySettings(store.Settings);
        // Window zoom: set once here, not with the other settings, since the zoom saves itself (UiZoom) without
        // raising SettingsChanged.
        UiZoom.Configure(store.Settings.UiScale, scale =>
        {
            try
            {
                store.SaveUiScale(scale);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.LogWarning(ex, "Could not remember the window zoom");
            }
        });
        // Every engine's availability, checked once off the UI thread: the first donut or drop otherwise starts
        // every engine's check (FFmpeg -version, folder searches) on the UI thread and freezes it meanwhile.
        var catalog = AppHost.Get<ConverterCatalog>();
        _ = catalog.CheckInBackgroundAsync();
        Filee.Engines.Translation.TranslatorConverter.StatusChanged += () =>
            Dispatcher.UIThread.Post(() =>
            {
                catalog.Refresh();
                _ = catalog.CheckInBackgroundAsync();
            });

        // Global gestures → donut toolbar
        var triggers = AppHost.Get<TriggerService>();
        var radial = AppHost.Get<RadialController>();
        var platform = AppHost.Get<IPlatformServices>();
        triggers.SelectionGesture += async (_, e) =>
        {
            if (_selectionPending || store.Settings.Paused)
                return;
            _selectionPending = true;
            try
            {
                // A clipboard shortcut converts the clipboard only: with nothing convertible on it, it does nothing.
                // Falling back to the file manager's selection would convert whatever is selected in a window in
                // the background, from any app, for a shortcut set to Everywhere.
                if (e.Gesture is { Clipboard: true })
                {
                    if (platform.SupportsClipboard)
                    {
                        if (e.Gesture.OpensClean)
                            CleanClipboard(platform, store, e.X, e.Y, log);
                        else
                            ShowForClipboard(radial, platform, e.X, e.Y, OpensBack(e), log);
                    }
                    return;
                }
                // A file manager whose selection can't be read copies it instead, where the shortcut is set to (#2504).
                var copy = e.Gesture is { Kind: TriggerKind.KeyChord, CopySelection: true } && platform.SupportsCopySelection
                    ? await platform.CopyFileManagerSelectionAsync(e.KeyCode, triggers.ExpectSentCopy) : null;
                var files = copy?.Files ?? (OperatingSystem.IsMacOS()
                    ? await Task.Run(platform.GetFileManagerSelection) : platform.GetFileManagerSelection());
                if (copy is not null)
                {
                    log.LogInformation("The selection shortcut copied from {Process}: {Outcome}, {Count} file(s){Detail}{Restored}",
                        copy.Process, copy.Outcome, copy.Files.Count, copy.Detail.Length > 0 ? $" ({copy.Detail})" : "",
                        copy.Restored switch
                        {
                            false => "; the clipboard was not put back",
                            null => "; watching for a late copy",
                            _ => "",
                        });
                    if (copy.Late is { } late)
                        _ = LogLateCopyAsync(late, copy.Process, log);
                }
                // How many selected items Explorer gave and how many were files, without paths (#2432).
                else if (platform.DescribeLastSelection() is { Length: > 0 } read)
                    log.LogInformation("The selection shortcut: {Read}", read);
                if (files.Count > 0 && !store.Settings.Paused && e.Gesture is { OpensClean: true })
                    AppHost.Get<WindowService>().ShowCleanWindow(files, CleanToolOf(store), new PixelPoint(e.X, e.Y));
                else if (files.Count > 0 && !store.Settings.Paused)
                    radial.ShowForFiles(e.X, e.Y, files, backFace: OpensBack(e));
                else if (copy is null && files.Count == 0 && Throttle.TryEnter("empty-selection", out var held))
                    log.LogInformation("The selection shortcut found no selected files in {Window}{Elevation}{Held}",
                        platform.DescribeForegroundWindow() is { Length: > 0 } window ? window : "the foreground window",
                        Program.Elevation.ShellCannotReachFilee ? " (Filee runs as administrator and can't read Explorer)" : "",
                        LogThrottle.HeldText(held));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                log.LogWarning(ex, "Could not read the file manager selection");
                AppHost.Get<WindowService>().ShowMain("triggers");
                if (AppHost.Get<WindowService>().Main is { } window)
                    _ = AppHost.Get<WindowService>().MessageAsync(window, ex.Message);
            }
            finally
            {
                _selectionPending = false;
            }
        };
        triggers.ClickTriggered += async (_, e) =>
        {
            if (_selectionPending || store.Settings.Paused)
                return;
            try
            {
                var files = platform.IsFileManagerAt(e.X, e.Y)
                    ? (OperatingSystem.IsMacOS() ? await Task.Run(platform.GetFileManagerSelection) : platform.GetFileManagerSelection())
                    : (IReadOnlyList<string>)[];
                if (files.Count > 0)
                {
                    radial.ShowForFiles(e.X, e.Y, files);
                }
                else
                {
                    radial.ShowForConnect(e.X, e.Y);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                log.LogWarning(ex, "Could not check file manager selection on click");
                radial.ShowForConnect(e.X, e.Y);
            }
        };
        triggers.Start();
        log.LogInformation("Filee {Version} started", UpdateService.CurrentVersion);
        // Which way the transparent windows (donut, toast) are drawn, for reports of one that isn't see-through (#269).
        if (OperatingSystem.IsWindows())
        {
            log.LogInformation("{Rendering}", WindowsRendering.Describe(Environment.GetEnvironmentVariable(WindowsRendering.Variable)));
            TransparentWindows.Watch(log);
        }
        else if (Program.LinuxDrawsInSoftware)
            log.LogInformation("Rendering: software ({Variable})", WindowsRendering.Variable);
        // macOS: ask for Accessibility with the system's own alert when the user opened Filee (not at sign-in) and
        // a drag gesture is on, once ever (see ShouldAskForPermission). The home page keeps a reminder until it is
        // given. Asked once the main window is up: asked earlier, the alert ends up behind it.
        if (OperatingSystem.IsMacOS() && !Program.Options.Background
            && platform is Filee.Platform.MacOS.MacOSPlatformServices mac
            && TriggerService.ShouldAskForPermission(store.Settings, triggers.NeedsPermission))
            DispatcherTimer.RunOnce(() =>
            {
                if (!OperatingSystem.IsMacOS() || !TriggerService.ShouldAskForPermission(store.Settings, triggers.NeedsPermission))
                    return;
                store.Settings.AccessibilityPromptShown = true;
                store.SaveSettings();
                mac.RequestAccessibilityPermission();
            }, TimeSpan.FromSeconds(1.5));

        store.SettingsChanged += (_, _) => ApplySettings(store.Settings);

        AppHost.Get<TrayService>().Create(this);
        AppHost.Get<ConversionService>().AskArchivePassword = AppHost.Get<WindowService>().AskArchivePasswordAsync;
        // Watch folders remain available in settings data, but are dormant in the lightweight build.
        // Originals of files from a browser that a crash kept from being deleted ("Save only the converted file").
        _ = Task.Run(() => Filee.Core.Web.WebDrop.DeleteStale(Filee.Core.Web.WebDrop.DefaultWorkRoot, TimeSpan.FromDays(1)));
        // Likewise the work folders of conversions that never got to clean up after themselves.
        _ = Task.Run(() => JobQueue.DeleteStaleWorkFolders(JobQueue.DefaultWorkRoot, TimeSpan.FromDays(1)));
        // Clean up portable backups and workspaces, or stale workspaces for installed copies.
        if (OperatingSystem.IsLinux() && PortableMode.IsEnabled)
            _ = Task.Run(() => UpdateService.CleanupPortableUpdateArtifacts(
                AppContext.BaseDirectory, UpdateService.GetDefaultWorkspaceBaseDirectory(), log));
        else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            _ = Task.Run(() => UpdateService.DeleteStaleWorkspaces());
        else if (OperatingSystem.IsWindows())
            _ = Task.Run(() => UpdateService.CleanupPortableUpdateArtifacts(log: log));
        // Once LibreOffice is installed: prepare its profiles while the user isn't converting yet.
        AppHost.Get<EngineDownloadService>().WarmUpInBackground(TimeSpan.FromSeconds(10));

        // Later launches (context menu, Send To, double-clicking the exe) forward their arguments here.
        if (Program.Instance is { } instance)
            ListenForLaterLaunches(instance, log);
        Program.InstanceAcquired += again => ListenForLaterLaunches(again, log);

        desktop.Exit += (_, _) =>
        {
            UiZoom.Flush();
            DonutLookSave.Flush();
            watchdog.Dispose();
            AppHost.Get<MemoryTrimmer>().Dispose();
            AppHost.Get<TriggerService>().Dispose();
            AppHost.Get<TrayService>().Dispose();
            AppHost.Get<WatchFolderService>().DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
            AppHost.Get<MarkedFrames>().Dispose();
            Filee.App.ViewModels.OllamaModelManagerViewModel.StopFileeStartedServer();
        };

        // Before HandleCommandLine marks the first run complete: a fresh install gets no slides (an update by the
        // installer does, even when its settings are gone). Without the main window (sign-in, the Explorer menu) they
        // wait until the user opens Filee, unless the installer asked for them.
        AppHost.Get<WhatsNewService>().CheckAtStartup(
            background: Program.Options.Background && !Program.Options.ShowSettings && !Program.Options.WhatsNew
                        || Program.Options.ConvertFiles.Count > 0,
            updated: Program.Options.WhatsNew, updatedFrom: Program.Options.UpdatedFrom);
        HandleCommandLine(Program.Options, firstLaunch: true);
        if (OperatingSystem.IsMacOS())
            this.TryGetFeature<IActivatableLifetime>()?.Activated += (_, e) =>
            {
                if (e.Kind == ActivationKind.Reopen)
                    Dispatcher.UIThread.Post(() =>
                    {
                        // Clicking the Dock icon or opening Filee again in Finder brings the window back, as Mac apps do
                        // (#232), also while it only runs in the background.
                        AppHost.Get<WindowService>().ShowMain(store.Settings.FirstRunCompleted ? null : "home");
                        if (!store.Settings.ShowInDock && !platform.TrySetShowInDock(false))
                            log.LogWarning("Could not restore the macOS Dock visibility policy after reopening Filee");
                    });
            };
        WatchForUpdates(store);
        // Started to the tray (at sign-in): no job or window would ask for a trim, however long Filee waits there (#957).
        if (AppHost.Get<WindowService>().Main is null)
            AppHost.Get<MemoryTrimmer>().Request();
        // Filee runs as administrator while Explorer doesn't (an installer started "as administrator" started it):
        // say so once, next to the tray, and on the Home page for as long as it lasts.
        if (AppHost.Get<ElevationService>().ShellCannotReachFilee)
            DispatcherTimer.RunOnce(() => AppHost.Get<WindowService>().ShowElevationNotice(), TimeSpan.FromSeconds(2));
    }

    /// <summary>The gesture is set to open the donut on its back face.</summary>
    private static bool OpensBack(GestureEventArgs e) => e.Gesture is { Face: DonutFace.Back };

    /// <summary>Says in the log what became of a copy that came after the shortcut had given up on it.</summary>
    private static async Task LogLateCopyAsync(Task<LateCopy> late, string process, ILogger log)
    {
        var message = await late switch
        {
            LateCopy.PutBack => "A late copy from {Process} came: the clipboard was put back",
            LateCopy.Left => "The clipboard changed late and isn't known to be {Process}'s copy: left as it is",
            LateCopy.Failed => "A late copy from {Process}: the clipboard could not be put back",
            _ => null,
        };
        if (message is not null)
            log.LogInformation(message, process);
    }

    /// <summary>The "Clean" tool as saved in the library, or the built-in one.</summary>
    internal static Preset CleanToolOf(UserDataStore store) =>
        store.FindPreset(BuiltInData.CleanId) is { IsCleanTool: true } saved ? saved : BuiltInData.CleanPresets().Single();

    /// <summary>
    /// A Clean shortcut with the clipboard: the files on it, else its picture (a screenshot), open in Clean; the cleaned
    /// copies go back on the clipboard. A screenshot is kept in a work folder of its own (only this user can open it,
    /// named like a job's, so the sweep after a crash takes it) while it is cleaned and deleted once the window is closed
    /// and its conversions have ended; its cleaned copy is saved where pictures from a browser go.
    /// </summary>
    private static void CleanClipboard(IPlatformServices platform, UserDataStore store, int x, int y, ILogger log)
    {
        ClipboardContent? content;
        try
        {
            content = platform.ReadClipboard();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.LogWarning(ex, "Could not read the clipboard");
            return;
        }
        var windows = AppHost.Get<WindowService>();
        if (content is { Files.Count: > 0 })
        {
            windows.ShowCleanWindow(content.Files, CleanToolOf(store), new PixelPoint(x, y), toClipboard: true);
            return;
        }
        if (content?.Picture is not { Length: > 0 } picture)
            return;
        var folder = Path.Combine(JobQueue.DefaultWorkRoot, Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"Screenshot {DateTime.Now:yyyy-MM-dd HH.mm.ss}.{content.PictureExtension ?? "png"}");
        File.WriteAllBytes(path, picture);
        log.LogInformation("The Clean shortcut opens a {Extension} picture of {Bytes} bytes from the clipboard", content.PictureExtension, picture.Length);
        windows.ShowCleanWindow([path], CleanToolOf(store), new PixelPoint(x, y), toClipboard: true,
            outputFolder: AppHost.Get<ConversionService>().BrowserDropOptions().Folder, deleteWhenDone: folder);
    }

    /// <summary>
    /// Opens the donut for the files on the clipboard, else for its picture (a screenshot), which is saved when it
    /// converts, like a picture from a browser, without keeping the original. The results go back on the clipboard.
    /// With neither on the clipboard, nothing opens.
    /// </summary>
    private static void ShowForClipboard(RadialController radial, IPlatformServices platform, int x, int y, bool backFace, ILogger log)
    {
        ClipboardContent? content;
        try
        {
            content = platform.ReadClipboard();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.LogWarning(ex, "Could not read the clipboard");
            return;
        }
        if (content is { Files.Count: > 0 })
        {
            radial.ShowForFiles(x, y, content.Files, toClipboard: true, backFace: backFace);
            return;
        }
        if (content?.Picture is not { Length: > 0 } picture)
        {
            if (Throttle.TryEnter("empty-clipboard", out var held))
                log.LogInformation("Nothing to convert on the clipboard{Held}", LogThrottle.HeldText(held));
            return;
        }
        var name = $"Clipboard {DateTime.Now:yyyy-MM-dd HH.mm.ss}.{content.PictureExtension ?? "png"}";
        var web = new Filee.Core.Web.WebDrop([Filee.Core.Web.WebDropItem.FromBytes(name, picture)], Filee.Core.Web.WebDrop.DefaultWorkRoot)
        {
            SaveOnlyConverted = true,
        };
        log.LogInformation("The clipboard shortcut opens the donut for a {Extension} picture of {Bytes} bytes",
            content.PictureExtension, picture.Length);
        radial.ShowForFiles(x, y, web.Placeholders, web: web, toClipboard: true, backFace: backFace);
    }

    private static void WatchForUpdates(UserDataStore store)
    {
        var updates = AppHost.Get<UpdateService>();
        updates.RequestApplicationShutdown = Quit;
        var notices = AppHost.Get<QuietNotices>();
        var windows = AppHost.Get<WindowService>();
        // Using Filee again: the main window comes up, the donut opens, or a conversion the user started ends. Posted,
        // so a notice doesn't open in the middle of a drag over the donut.
        void UserIsBack(object? sender, EventArgs e) => Dispatcher.UIThread.Post(notices.UserIsBack, DispatcherPriority.Background);
        windows.MainShown += UserIsBack;
        windows.MainActivated += UserIsBack;
        AppHost.Get<RadialController>().Opened += UserIsBack;
        AppHost.Get<ConversionService>().UserJobFinished += UserIsBack;
        // UpdateFound comes after every check that finds a newer version (every few hours), so the rules decide. A
        // required card comes once per run: shownThisRun. Frequent releases no longer ask every day.
        string? shownThisRun = null;
        bool IsDue(string version) =>
            UpdateNoticeRules.IsDue(store.Settings, version, updates.Level, DateTimeOffset.UtcNow, shownThisRun);
        updates.UpdateFound += (_, version) =>
        {
            if (!IsDue(version))
                return;
            // Recorded only once it shows: a notice still waiting when Filee quits comes back next time. It may have
            // waited, so it asks again.
            notices.Show(QuietNotice.Update, () =>
            {
                if (!IsDue(version))
                    return;
                shownThisRun = version;
                UpdateNoticeRules.Shown(store.Settings, version);
                store.SaveSettings();
                windows.ShowUpdateNotice(version,
                    later: () =>
                    {
                        UpdateNoticeRules.Later(store.Settings, version, updates.Level, DateTimeOffset.UtcNow);
                        store.SaveSettings();
                    },
                    skip: () =>
                    {
                        UpdateNoticeRules.Skip(store.Settings, version);
                        store.SaveSettings();
                    });
            });
        };
        updates.UpdateFailed += async (_, _) => await AppHost.Get<WindowService>().ShowUpdateFailedAsync();
        // The last run's archive update failed after Filee closed: the installer rolled back and started this copy.
        if (updates.CheckPendingFailure(store.Directory))
            Dispatcher.UIThread.Post(async () => await AppHost.Get<WindowService>().ShowUpdateRolledBackAsync(updates.LastFailureLogPath));
        updates.StartPeriodicChecks(() => store.Settings.CheckForUpdates, TimeSpan.FromSeconds(20));
        DispatcherTimer.RunOnce(() => NotifyEngineUpdates(store), TimeSpan.FromSeconds(25));
    }

    /// <summary>
    /// Engines the user downloaded that are older than the versions this Filee pins (it was updated since): one
    /// notice per new version, only to people who installed that engine, and only while update checks are on. Like
    /// the update notice it waits while the user is busy, and the versions count as notified only once it shows.
    /// </summary>
    private static void NotifyEngineUpdates(UserDataStore store)
    {
        if (!store.Settings.CheckForUpdates)
            return;
        var downloads = AppHost.Get<EngineDownloadService>();
        downloads.RefreshStatus();
        if (!HasUnnotifiedEngines(store, downloads.Outdated))
            return;
        AppHost.Get<QuietNotices>().Show(QuietNotice.EngineUpdate, () =>
        {
            // It may have waited, and the user may have updated some meanwhile (Settings, Engines).
            downloads.RefreshStatus();
            var outdated = downloads.Outdated;
            if (!HasUnnotifiedEngines(store, outdated))
                return;
            foreach (var package in outdated)
                store.Settings.NotifiedEngineVersions[package.Package.Id] = package.Version ?? "";
            store.SaveSettings();
            AppHost.Get<WindowService>().ShowEngineUpdateNotice(outdated);
        });
    }

    private static bool HasUnnotifiedEngines(UserDataStore store, IEnumerable<EnginePackageState> outdated) =>
        outdated.Any(p => store.Settings.NotifiedEngineVersions.GetValueOrDefault(p.Package.Id) != p.Version);

    /// <summary>Applies everything derived from settings. Called at start-up and whenever settings are saved.</summary>
    private static void ApplySettings(AppSettings settings)
    {
        // Before the catalog is created (the first time) or re-checked: engines look for the user's own copies first.
        var ownCopiesChanged = !EngineEnvironment.OwnCopies.OrderBy(p => p.Key).SequenceEqual(settings.EngineOwnCopies.OrderBy(p => p.Key));
        if (ownCopiesChanged)
            EngineEnvironment.OwnCopies = new Dictionary<string, string>(settings.EngineOwnCopies);
        EngineEnvironment.WhisperExtraArguments = settings.WhisperExtraArguments;
        var routesChanged = EngineEnvironment.LibreOfficeForSlides != settings.LibreOfficeForSlides
                            || EngineEnvironment.LibreOfficeForHwp != settings.LibreOfficeForHwp
                            || EngineEnvironment.LibreOfficeForDocuments != settings.LibreOfficeForDocuments
                            || EngineEnvironment.LibreOfficeForSheets != settings.LibreOfficeForSheets;
        EngineEnvironment.LibreOfficeForSlides = settings.LibreOfficeForSlides;
        EngineEnvironment.LibreOfficeForHwp = settings.LibreOfficeForHwp;
        EngineEnvironment.LibreOfficeForDocuments = settings.LibreOfficeForDocuments;
        EngineEnvironment.LibreOfficeForSheets = settings.LibreOfficeForSheets;
        var aiServerChanged = Filee.Engines.Translation.AiServer.Kind != settings.AiServer
                              || Filee.Engines.Translation.AiServer.OpenAiUrl != settings.OpenAiServerUrl;
        Filee.Engines.Translation.AiServer.Kind = settings.AiServer;
        Filee.Engines.Translation.AiServer.OpenAiUrl = settings.OpenAiServerUrl;
        Filee.Engines.Translation.AiServer.AnswerTimeout = settings.AiServerTimeout;

        var loc = AppHost.Get<LocalizationService>();
        if (loc.NeedsUpdate(settings.Language))
            loc.SetLanguage(settings.Language);

        var custom = CustomTheme.Load(AppHost.Get<UserDataStore>().Directory, AppHost.Get<ILogger<App>>());
        AppHost.Get<ThemeService>().Apply(settings.Theme, loc.Language, custom);
        AppHost.Get<TriggerService>().Apply(settings);
        AppHost.Get<ImageMemoryGate>().ManualLimit = AppSettings.NormalizeImageParallelism(settings.ImageParallelism);
        AppHost.Get<ConverterCatalog>().Priority = settings.EnginePriority;
        if (ownCopiesChanged || routesChanged)
        {
            AppHost.Get<ConverterCatalog>().Refresh();
            AppHost.Get<EngineDownloadService>().RefreshStatus();
        }
        if (aiServerChanged)
        {
            // The translator's status is cached: ask the server now chosen, then show its answer.
            _ = Task.Run(() =>
            {
                Filee.Engines.Translation.TranslatorConverter.PerformCheck();
                Dispatcher.UIThread.Post(() => AppHost.Get<ConverterCatalog>().Refresh());
            });
        }
        AppHost.Get<SystemIntegrationService>().Apply(settings);
    }

    private static void ApplyInstallerChoices(CommandLine options, UserDataStore store)
    {
        // Only Filee's languages; anything else keeps the setting (normally "auto", Windows' language).
        var language = LocalizationService.Languages.FirstOrDefault(l => l.Code.Equals(options.Language, StringComparison.OrdinalIgnoreCase)).Code;
        if (options.StartWithWindows is null && options.ContextMenu is null && language is null)
            return;
        if (options.StartWithWindows is { } start)
            store.Settings.StartWithSystem = start;
        if (options.ContextMenu is { } menu)
            store.Settings.ContextMenuEnabled = menu;
        if (language is not null)
            store.Settings.Language = language;
        store.SaveSettings();
    }

    /// <summary>The files collected from later launches came from "Clean with Filee".</summary>
    private bool _pendingClean;

    private static IReadOnlyList<string> ReadSelectionForLaunch()
    {
        if (!OperatingSystem.IsWindows())
            return [];
        var log = AppHost.Get<ILogger<App>>();
        try
        {
            var selection = AppHost.Get<IPlatformServices>().GetFileManagerSelection();
            log.LogInformation("A launch for one file found {Count} selected file(s) in {Window}", selection.Count,
                AppHost.Get<IPlatformServices>().DescribeForegroundWindow());
            return selection;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.LogWarning(ex, "Could not read the selection for a launch");
            return [];
        }
    }

}
