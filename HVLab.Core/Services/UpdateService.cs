using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using HVLab.Models;

namespace HVLab.Services;

/// <summary>New versions of HV-LAB Manager, published as GitHub releases.</summary>
public interface IUpdateService
{
    /// <summary>The latest release (drafts and pre-releases excluded), or null when GitHub has none with a zip.</summary>
    Task<UpdateInfo?> GetLatestAsync(CancellationToken ct = default);

    /// <summary>
    /// Downloads the zip of <paramref name="update"/>, checks its SHA-256 and extracts it; returns the folder that holds
    /// Install.ps1 and HVLab.exe. <paramref name="progress"/> receives the downloaded fraction (0 to 1).
    /// </summary>
    Task<string> DownloadAsync(UpdateInfo update, IProgress<double>? progress = null, CancellationToken ct = default);

    /// <summary>
    /// Starts Install.ps1 of <paramref name="folder"/> on the installation <paramref name="destination"/>, in a hidden
    /// Windows PowerShell; it waits for the app to close, installs, then starts the app again (the former version when
    /// the installation failed). The output goes to the update log.
    /// </summary>
    void StartInstaller(string folder, string destination);
}

/// <summary>
/// Reads the latest release of the GitHub repository (REST API, no account needed), downloads its zip into the
/// admin-only %ProgramData%\HV-LAB\updates (<see cref="AppData"/>: never the user's %TEMP%, which a program running
/// without elevation could change between the check and the installation), and hands it to Install.ps1.
/// </summary>
public sealed class UpdateService(HttpClient http, string? updatesFolder = null) : IUpdateService
{
    public const string Repository = "JM2K69/HV-LAB";
    public const string LatestReleaseApi = $"https://api.github.com/repos/{Repository}/releases/latest";

    /// <summary>Written by Install.ps1 in every installation folder: only an installed copy updates itself.</summary>
    public const string InstallMarker = ".hvlab-install";

    private const string ExeName = "HVLab.exe";
    private const string InstallerName = "Install.ps1";

    /// <summary>The release zip is about 90 MB: anything far larger is not ours.</summary>
    internal const long MaxZipSize = 1L << 30;

    public static string DefaultUpdatesFolder => Path.Combine(AppData.Folder, "updates");
    public static string LogFile => Path.Combine(AppData.LogFolder, "update.log");

    private readonly string _updatesFolder = updatesFolder ?? DefaultUpdatesFolder;

    /// <summary>The HTTP client of the app: GitHub asks every API client for a User-Agent (the app name, nothing personal).</summary>
    public static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };   // each call has its own deadline or cancel
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("HV-LAB-Manager", CurrentVersion()));
        return client;
    }

    /// <summary>Version of the running app: "2.3.1", or "2.4.0-beta.1" (informational version without the commit hash).</summary>
    public static string CurrentVersion()
    {
        var asm  = Assembly.GetEntryAssembly() ?? typeof(UpdateService).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return !string.IsNullOrEmpty(info) ? info.Split('+')[0] : asm.GetName().Version?.ToString(3) ?? "0.0.0";
    }

    /// <summary>
    /// The installation folder of the running app (made by Install.ps1, so it holds <see cref="InstallMarker"/>), or
    /// null for a copy run from a build folder: that one is never overwritten by an update.
    /// </summary>
    public static string? InstalledFolder(string? appFolder = null)
    {
        var dir = Path.TrimEndingDirectorySeparator(appFolder ?? AppContext.BaseDirectory);
        return File.Exists(Path.Combine(dir, InstallMarker)) ? dir : null;
    }

    // ─── Versions ─────────────────────────────────────────────────────────────

    /// <summary>"v2.4.0", "2.4.0-beta.1+sha" → 2.4.0 and its pre-release label ("" for a release).</summary>
    internal static bool TryParseVersion(string? text, out Version version, out string preRelease)
    {
        version = new Version(0, 0, 0);
        preRelease = "";
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.Trim().Split('+')[0];
        if (t.StartsWith('v') || t.StartsWith('V')) t = t[1..];
        var dash = t.IndexOf('-');
        if (dash >= 0) { preRelease = t[(dash + 1)..]; t = t[..dash]; }
        if (!Version.TryParse(t, out var v)) return false;
        version = new Version(v.Major, v.Minor, Math.Max(v.Build, 0));
        return true;
    }

    /// <summary>
    /// True when <paramref name="candidate"/> comes after <paramref name="current"/>: 2.10.0 after 2.9.9, and a release
    /// after its own pre-releases (2.4.0 after 2.4.0-beta.1). An unreadable version is never offered.
    /// </summary>
    public static bool IsNewer(string? candidate, string? current)
    {
        if (!TryParseVersion(candidate, out var c, out var cPre) || !TryParseVersion(current, out var i, out var iPre)) return false;
        var cmp = c.CompareTo(i);
        if (cmp != 0) return cmp > 0;
        if (cPre.Length == 0) return iPre.Length > 0;
        return iPre.Length > 0 && string.Compare(cPre, iPre, StringComparison.OrdinalIgnoreCase) > 0;
    }

    /// <summary>Same version, whatever the "v" prefix or build metadata ("v2.4.0" and "2.4.0").</summary>
    public static bool SameVersion(string? a, string? b)
        => TryParseVersion(a, out var va, out var pa) && TryParseVersion(b, out var vb, out var pb)
           && va == vb && string.Equals(pa, pb, StringComparison.OrdinalIgnoreCase);

    // ─── GitHub ───────────────────────────────────────────────────────────────

    public async Task<UpdateInfo?> GetLatestAsync(CancellationToken ct = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        using var response = await http.SendAsync(request, deadline.Token).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;   // no release published yet
        response.EnsureSuccessStatusCode();
        return Parse(await response.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false));
    }

    /// <summary>
    /// The release described by the JSON of the GitHub API, or null when it is a draft or a pre-release, has no
    /// readable version, or no zip of this repository. Download links are only taken from this repository's releases.
    /// </summary>
    internal static UpdateInfo? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (IsTrue(root, "draft") || IsTrue(root, "prerelease")) return null;
        var tag = Text(root, "tag_name");
        if (!TryParseVersion(tag, out _, out _)) return null;
        var version = tag!.Trim().TrimStart('v', 'V');
        var zipName = $"HV-LAB-{version}-win-x64.zip";

        string? zipUrl = null, sha256 = null, sha256Url = null;
        long size = 0;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = Text(asset, "name");
                var url  = Text(asset, "browser_download_url");
                if (!IsReleaseAsset(url)) continue;
                if (string.Equals(name, zipName, StringComparison.OrdinalIgnoreCase))
                {
                    zipUrl = url;
                    size = asset.TryGetProperty("size", out var s) && s.TryGetInt64(out var n) ? n : 0;
                    var digest = Text(asset, "digest");
                    if (digest is not null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                        && IsSha256(digest[7..]))
                        sha256 = digest[7..].ToLowerInvariant();
                }
                else if (string.Equals(name, zipName + ".sha256", StringComparison.OrdinalIgnoreCase))
                    sha256Url = url;
            }
        }
        if (zipUrl is null) return null;

        var page = Text(root, "html_url");
        if (page is null || !page.StartsWith($"https://github.com/{Repository}/releases/", StringComparison.OrdinalIgnoreCase))
            page = $"https://github.com/{Repository}/releases/tag/{Uri.EscapeDataString(tag.Trim())}";
        return new UpdateInfo(version, page, zipUrl, size, sha256, sha256Url);
    }

    private static bool IsTrue(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    private static string? Text(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>An https link to a file of a release of this repository (GitHub then redirects to its storage).</summary>
    internal static bool IsReleaseAsset(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri)
           && uri.Scheme == Uri.UriSchemeHttps
           && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
           && uri.AbsolutePath.StartsWith($"/{Repository}/releases/download/", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSha256(string? text) => text is { Length: 64 } && text.All(Uri.IsHexDigit);

    // ─── Download ─────────────────────────────────────────────────────────────

    public async Task<string> DownloadAsync(UpdateInfo update, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (!IsReleaseAsset(update.ZipUrl)) throw new InvalidDataException(LocalizationService.T("UPD_BadPackage"));
        var expected = update.Sha256 ?? await ReadSha256Async(update.Sha256Url, ct).ConfigureAwait(false)
                       ?? throw new InvalidDataException(LocalizationService.T("UPD_NoChecksum"));

        ResetFolder(_updatesFolder);
        var zip = Path.Combine(_updatesFolder, $"HV-LAB-{update.Version}-win-x64.zip");
        string actual;
        using (var response = await http.GetAsync(update.ZipUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? update.ZipSize;
            if (total > MaxZipSize) throw new InvalidDataException(LocalizationService.T("UPD_BadPackage"));

            await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var target = new FileStream(zip, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[1 << 16];
            long read = 0;
            var reported = -1;
            int n;
            while ((n = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                read += n;
                if (read > MaxZipSize) throw new InvalidDataException(LocalizationService.T("UPD_BadPackage"));
                hash.AppendData(buffer, 0, n);
                await target.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                var percent = total > 0 ? (int)Math.Min(100, read * 100 / total) : 0;
                if (percent != reported) { reported = percent; progress?.Report(percent / 100.0); }
            }
            actual = Convert.ToHexStringLower(hash.GetHashAndReset());
        }

        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(zip);
            throw new InvalidDataException(LocalizationService.T("UPD_BadChecksum"));
        }

        var folder = Path.Combine(_updatesFolder, update.Version);
        await Task.Run(() =>
        {
            ZipFile.ExtractToDirectory(zip, folder);   // throws on an entry that would land outside the folder
            File.Delete(zip);
        }, ct).ConfigureAwait(false);
        if (!File.Exists(Path.Combine(folder, InstallerName)) || !File.Exists(Path.Combine(folder, ExeName)))
            throw new InvalidDataException(LocalizationService.T("UPD_BadPackage"));
        return folder;
    }

    /// <summary>The hash of a "&lt;sha256&gt;  &lt;file name&gt;" file (the format of the release workflow).</summary>
    private async Task<string?> ReadSha256Async(string? url, CancellationToken ct)
    {
        if (!IsReleaseAsset(url)) return null;
        var text = await http.GetStringAsync(url, ct).ConfigureAwait(false);
        var hash = text.Trim().Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return IsSha256(hash) ? hash!.ToLowerInvariant() : null;
    }

    /// <summary>Empties the download folder; a link found in its place is removed, never followed.</summary>
    private static void ResetFolder(string folder)
    {
        var dir = new DirectoryInfo(folder);
        if (dir.Exists)
        {
            if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) dir.Delete();
            else dir.Delete(recursive: true);
        }
        Directory.CreateDirectory(folder);
    }

    /// <summary>Removes what a previous update left (called at startup, once the installer has finished).</summary>
    public static void PurgeDownloads()
    {
        try
        {
            var dir = new DirectoryInfo(DefaultUpdatesFolder);
            if (!dir.Exists) return;
            if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) dir.Delete();
            else dir.Delete(recursive: true);
        }
        catch (Exception ex) { CrashLogger.Log("UpdateService.PurgeDownloads", ex); }
    }

    // ─── Installation ─────────────────────────────────────────────────────────

    public void StartInstaller(string folder, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LogFile)!);
        using var process = Process.Start(InstallerStartInfo(folder, destination, LogFile))
                            ?? throw new InvalidOperationException("powershell.exe");
    }

    /// <summary>Hidden Windows PowerShell 5.1 running <see cref="InstallerCommand"/>.</summary>
    internal static ProcessStartInfo InstallerStartInfo(string folder, string destination, string log)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            // Not the installation folder: a process whose current folder is inside it would block the folder swap
            WorkingDirectory = folder,
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", InstallerCommand(folder, destination, log) })
            psi.ArgumentList.Add(arg);
        psi.Environment["PSModulePath"] = PowerShellWorker.WindowsPowerShellModulePath();
        return psi;
    }

    /// <summary>
    /// The PowerShell command of <see cref="StartInstaller"/>. Install.ps1 closes the running app itself; whatever its
    /// result, the app installed in <paramref name="destination"/> is started again.
    /// </summary>
    internal static string InstallerCommand(string folder, string destination, string log)
    {
        static string Q(string s) => "'" + PowerShellRunner.Esc(s) + "'";   // also doubles ‘ ’ ‚ ‛, quotes for PowerShell too
        destination = Path.TrimEndingDirectorySeparator(destination);
        var installer = Path.Combine(folder, InstallerName);
        var exe = Path.Combine(destination, ExeName);
        return $"try {{ & {Q(installer)} -Source {Q(folder)} -Destination {Q(destination)} *> {Q(log)} }} "
             + $"catch {{ $_ | Out-File -LiteralPath {Q(log)} -Append }} "
             + $"finally {{ Start-Process -FilePath {Q(exe)} }}";
    }
}
