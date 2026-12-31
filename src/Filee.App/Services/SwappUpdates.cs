// Swapp's update source: version.json on GitHub, the remembered state (last check, downloaded installer) and the
// silent install of a required update at the next start. UpdateService drives these.

using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Filee.Core.Settings;
using Microsoft.Extensions.Logging;

namespace Filee.App.Services;

/// <summary>The content of version.json.</summary>
internal sealed record SwappManifest(string Version, bool IsCritical, string DownloadUrl, string Sha256)
{
    public const string Url = "https://raw.githubusercontent.com/tunghung10040-ux/swapp/main/version.json";

    public static SwappManifest? Parse(JsonElement root)
    {
        static string Text(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";

        if (root.ValueKind != JsonValueKind.Object || Text(root, "version") is not { Length: > 0 } version)
            return null;
        var critical = root.TryGetProperty("is_critical", out var c) && c.ValueKind == JsonValueKind.True;
        return new SwappManifest(version, critical, Text(root, "download_url"), Text(root, "sha256").ToLowerInvariant());
    }
}

/// <summary>What is kept between runs, in swapp-update.json next to the settings.</summary>
internal sealed class SwappUpdateState
{
    public DateTimeOffset LastCheck { get; set; } = DateTimeOffset.MinValue;
    public SwappManifest? Latest { get; set; }

    /// <summary>The unpacked installer waiting to run, and its own SHA-256 (the temp folder is writable).</summary>
    public string SetupPath { get; set; } = "";
    public string SetupSha256 { get; set; } = "";
    public string SetupVersion { get; set; } = "";
    public int InstallAttempts { get; set; }

    private static string FilePath => Path.Combine(UserDataStore.DefaultDirectory, "swapp-update.json");

    public static SwappUpdateState Load()
    {
        var state = new SwappUpdateState();
        try
        {
            if (!File.Exists(FilePath))
                return state;
            using var stream = File.OpenRead(FilePath);
            using var json = JsonDocument.Parse(stream);
            var root = json.RootElement;
            if (root.TryGetProperty("last_check", out var last) && last.TryGetInt64(out var seconds))
                state.LastCheck = DateTimeOffset.FromUnixTimeSeconds(seconds);
            if (root.TryGetProperty("latest", out var latest))
                state.Latest = SwappManifest.Parse(latest);
            state.SetupPath = Text(root, "setup_path");
            state.SetupSha256 = Text(root, "setup_sha256");
            state.SetupVersion = Text(root, "setup_version");
            if (root.TryGetProperty("install_attempts", out var attempts) && attempts.TryGetInt32(out var count))
                state.InstallAttempts = count;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                       or InvalidOperationException or ArgumentOutOfRangeException)
        {
            // A damaged file only means: check again.
        }
        return state;

        static string Text(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var temporary = FilePath + ".tmp";
            using (var stream = File.Create(temporary))
            using (var json = new Utf8JsonWriter(stream))
            {
                json.WriteStartObject();
                json.WriteNumber("last_check", LastCheck == DateTimeOffset.MinValue ? 0 : LastCheck.ToUnixTimeSeconds());
                if (Latest is { } latest)
                {
                    json.WriteStartObject("latest");
                    json.WriteString("version", latest.Version);
                    json.WriteBoolean("is_critical", latest.IsCritical);
                    json.WriteString("download_url", latest.DownloadUrl);
                    json.WriteString("sha256", latest.Sha256);
                    json.WriteEndObject();
                }
                json.WriteString("setup_path", SetupPath);
                json.WriteString("setup_sha256", SetupSha256);
                json.WriteString("setup_version", SetupVersion);
                json.WriteNumber("install_attempts", InstallAttempts);
                json.WriteEndObject();
            }
            File.Move(temporary, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not fatal: the next start checks again.
        }
    }

    public void ForgetSetup()
    {
        SetupPath = SetupSha256 = SetupVersion = "";
        InstallAttempts = 0;
    }
}

internal static class SwappInstaller
{
    public static string DownloadFolder => Path.Combine(Path.GetTempPath(), "Swapp-update");

    private const long MaxBytes = 1024L * 1024 * 1024;

    /// <summary>
    /// Streams the file of <paramref name="manifest"/> into the temp folder, checks its SHA-256, and unpacks the
    /// installer when it is a zip. Returns the installer's path and SHA-256. Throws <see cref="InvalidDataException"/>
    /// when the file doesn't match.
    /// </summary>
    public static async Task<(string Path, string Sha256)> DownloadAsync(HttpClient http, SwappManifest manifest,
        TimeSpan stallTimeout, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(manifest.DownloadUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("version.json has no https download_url");
        if (manifest.Sha256.Length != 64)
            throw new InvalidDataException("version.json has no sha256");

        var folder = DownloadFolder;
        DeleteDownloads();
        Directory.CreateDirectory(folder);
        var isZip = url.AbsolutePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        var download = Path.Combine(folder, isZip ? "Swapp-update.zip" : "Swapp-Setup.exe");

        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stall.CancelAfter(stallTimeout);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? 0;
            await using var source = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
            await using var target = File.Create(download);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long done = 0;
            var shown = -1;
            int read;
            while ((read = await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false)) > 0)
            {
                stall.CancelAfter(stallTimeout);
                done += read;
                if (done > MaxBytes)
                    throw new InvalidDataException("The download is too large");
                hash.AppendData(buffer, 0, read);
                await target.WriteAsync(buffer.AsMemory(0, read), stall.Token).ConfigureAwait(false);
                var percent = total > 0 ? (int)Math.Min(100, done * 100 / total) : 0;
                if (percent != shown)
                    progress?.Report(shown = percent);
            }
            var actual = Convert.ToHexStringLower(hash.GetHashAndReset());
            if (actual != manifest.Sha256)
                throw new InvalidDataException("SHA-256 mismatch");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        var setup = download;
        if (isZip)
        {
            setup = Path.Combine(folder, "Swapp-Setup.exe");
            using (var zip = ZipFile.OpenRead(download))
            {
                var entry = zip.Entries.FirstOrDefault(e => e.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                            ?? throw new InvalidDataException("The zip has no installer");
                entry.ExtractToFile(setup, overwrite: true);
            }
            File.Delete(download);
        }
        return (setup, await Sha256Async(setup, cancellationToken).ConfigureAwait(false));
    }

    public static async Task<string> Sha256Async(string path, CancellationToken cancellationToken = default)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
    }

    public static void DeleteDownloads()
    {
        try
        {
            if (Directory.Exists(DownloadFolder))
                Directory.Delete(DownloadFolder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still in use (the installer is finishing): the next start removes it.
        }
    }

    /// <summary>
    /// Runs the installer. <paramref name="relaunch"/> ("background" or "show") makes Setup start Swapp again when it
    /// is done (SwappSetup.iss, /SWAPPRELAUNCH).
    /// </summary>
    public static bool Run(string setup, bool verySilent, string relaunch, ILogger log)
    {
        var arguments = (verySilent ? "/VERYSILENT /SUPPRESSMSGBOXES" : "/SILENT")
                        + " /NORESTART /SWAPPRELAUNCH=" + relaunch;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(setup, arguments) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            log.LogWarning(ex, "Could not start the installer");
            return false;
        }
    }

    /// <summary>
    /// At start-up: installs a required update downloaded earlier. Only for a plain start (opened by hand or with
    /// Windows), never when files are being handed to Swapp. True when the installer runs and this process must exit.
    /// Also removes the temp files once that version is installed.
    /// </summary>
    public static bool TryInstallPending(string[] args, ILogger log)
    {
        if (!OperatingSystem.IsWindows())
            return false;
        var state = SwappUpdateState.Load();
        if (state.SetupPath.Length == 0)
            return false;
        if (!UpdateService.IsNewer(state.SetupVersion, UpdateService.CurrentVersion))
        {
            DeleteDownloads();
            state.ForgetSetup();
            state.Save();
            return false;
        }

        var background = args is ["--background"];
        if (!(args.Length == 0 || background) || !UpdateService.IsInstalled || state.Latest is not { IsCritical: true })
            return false;

        // Twice at most: a Setup that keeps failing must not keep Swapp from opening.
        if (state.InstallAttempts >= 2)
            return false;
        try
        {
            var path = Path.GetFullPath(state.SetupPath);
            if (!path.StartsWith(Path.GetFullPath(DownloadFolder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || !File.Exists(path)
                || Sha256Async(path).GetAwaiter().GetResult() != state.SetupSha256)
            {
                state.ForgetSetup();
                state.Save();
                return false;
            }
            state.InstallAttempts++;
            state.Save();
            log.LogInformation("Installing the required update {Version}", state.SetupVersion);
            return Run(path, verySilent: true, background ? "background" : "show", log);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            log.LogWarning(ex, "Could not install the downloaded update");
            return false;
        }
    }
}
