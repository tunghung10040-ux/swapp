// Command-line handling for first and later launches. A "--convert" request never opens the main window.
// Replaces ListenForLaterLaunches, HandleCommandLine and OpenPendingFiles in App.axaml.cs.

using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Filee.App.Services;
using Filee.App.Services.Triggers;
using Filee.App.Views;
using Filee.Core.Platform;
using Filee.Core.Settings;
using Microsoft.Extensions.Logging;

namespace Filee.App;

public partial class App
{
    /// <summary>Where the cursor was when the first file of the pending batch arrived.</summary>
    private (int X, int Y)? _launchCursor;

    private void ListenForLaterLaunches(SingleInstance instance, ILogger log)
    {
        instance.ArgumentsReceived += args =>
        {
            if (Throttle.TryEnter("forwarded", out var held))
                log.LogInformation("A later launch handed over {Count} argument(s){Held}", args.Length, LogThrottle.HeldText(held));
            Dispatcher.UIThread.Post(() => HandleCommandLine(CommandLine.Parse(args), forwarded: true, args: args));
        };
        instance.ListeningFailed += ex =>
        {
            if (Throttle.TryEnter("listening", out var held))
                log.LogWarning(ex, "A later launch couldn't be taken, trying the next{Held}", LogThrottle.HeldText(held));
        };
        instance.StartListening();
    }

    private void HandleCommandLine(CommandLine options, bool firstLaunch = false, bool forwarded = false,
        IReadOnlyList<string>? args = null)
    {
        args ??= Environment.GetCommandLineArgs();
        var isConvertRequest = args.Any(a => a.Equals("--convert", StringComparison.OrdinalIgnoreCase));

        // Pairs with "A later launch handed over …": the request reached the UI thread too.
        if (forwarded && Throttle.TryEnter("forwarded-handled", out var held))
            AppHost.Get<ILogger<App>>().LogInformation("Handling a later launch: {Request}{Held}",
                options.Quit ? "quit" : options.ConvertFiles.Count > 0 ? $"convert {options.ConvertFiles.Count} file(s)"
                    : isConvertRequest ? "convert without files" : "show Filee",
                LogThrottle.HeldText(held));
        if (options.Quit)
        {
            // The installer is about to replace or remove Filee's files (Program.RunInstallerCommand waits for this).
            (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
            return;
        }
        // The Windows 11 Explorer menu hands over huge selections in a temp file; its paths are in ConvertFiles now.
        options.DeleteListFile();
        if (options.ConvertFiles.Count > 0)
        {
            // Explorer may start one process per selected file: the first one brings the selection, or (when it can't
            // be read) they are collected for a moment and later ones join the donut (see OpenPendingFiles).
            _launches ??= new SelectionLaunches(ReadSelectionForLaunch);
            var added = _launches.Arrived(options.ConvertFiles);
            if (added.Count == 0)
                return;
            // "Convert with Swapp" right after "Clean with Filee" (or the other way round): each opens its own files.
            if (_pendingConvertFiles.Count > 0 && _pendingClean != options.Clean)
                OpenPendingFiles();
            if (_pendingConvertFiles.Count == 0)
                _launchCursor = ReadCursor();
            _pendingConvertFiles.AddRange(added);
            _pendingClean = options.Clean;
            _convertDebounce?.Dispose();
            _convertDebounce = DispatcherTimer.RunOnce(OpenPendingFiles, TimeSpan.FromMilliseconds(350));
            return;
        }

        // "--convert" whose files were not understood must not fall through to the main window.
        if (isConvertRequest)
        {
            AppHost.Get<ILogger<App>>().LogWarning(
                "A --convert launch named no file Filee could use ({Count} argument(s)); rejected: {Rejected}",
                args.Count, string.Join(" | ", options.Rejected ?? []));
            return;
        }

        var store = AppHost.Get<UserDataStore>();
        ApplyInstallerChoices(options, store);
        if (!options.Background || options.ShowSettings || !firstLaunch)
            AppHost.Get<WindowService>().ShowMain(store.Settings.FirstRunCompleted ? null : "home");

        if (options.InstallEngines is { } engines)
        {
            // Picked on the installer's engine page: download them now. Picking none answers the first-run question.
            if (engines.Count > 0)
                AppHost.Get<WindowService>().ShowEngineSetup(engines);
        }
        if (!store.Settings.FirstRunCompleted)
        {
            store.Settings.FirstRunCompleted = true;
            store.SaveSettings();
        }
    }

    private void OpenPendingFiles()
    {
        var files = _pendingConvertFiles.Distinct(FileSystemPaths.Comparer).ToList();
        _pendingConvertFiles.Clear();
        var launchCursor = _launchCursor;
        _launchCursor = null;
        if (files.Count == 0)
            return;

        // The system's cursor first: right after a cold start the input hook has not seen the pointer yet.
        int x, y;
        if (launchCursor is { } read)
            (x, y) = read;
        else
            (x, y) = AppHost.Get<TriggerService>().LastCursor;

        if (_pendingClean)
        {
            // "Clean with Filee": the files open in Clean, not in the donut.
            _pendingClean = false;
            AppHost.Get<WindowService>().ShowCleanWindow(files, CleanToolOf(AppHost.Get<UserDataStore>()), new PixelPoint(x, y));
            return;
        }
        var radial = AppHost.Get<RadialController>();
        // A launch that came after a longer gap belongs with the ones the open donut has: replacing them lost those files.
        if (radial.TryAddFiles(files))
            return;
        // (0,0) without a system cursor: Filee hasn't seen the pointer, as under XWayland.
        var cursorKnown = launchCursor is not null || (x, y) != (0, 0);
        if (!cursorKnown && AppHost.Get<WindowService>().Main is { } main)
            (x, y) = (main.Position.X + 200, main.Position.Y + 200);
        radial.ShowForFiles(x, y, files, forAnotherProcess: true, cursorKnown: cursorKnown);
    }

    /// <summary>The cursor in physical screen pixels, on Windows only.</summary>
    private static (int X, int Y)? ReadCursor() =>
        OperatingSystem.IsWindows() && GetCursorPos(out var point) ? (point.X, point.Y) : null;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);
}
