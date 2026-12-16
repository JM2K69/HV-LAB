using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using HVLab.Models;
using HVLab.Services;
using HVLab.ViewModels;

namespace HVLab.Core.Tests;

/// <summary>Runs only with HVLAB_LIVE_GITHUB=1 (never in CI): reads github.com and downloads the latest release zip.</summary>
public sealed class LiveGitHubFactAttribute : FactAttribute
{
    public LiveGitHubFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("HVLAB_LIVE_GITHUB") != "1")
            Skip = "GitHub live test: set HVLAB_LIVE_GITHUB=1 (downloads the latest release, about 90 MB)";
    }
}

public class UpdateServiceTests
{
    private const string Download = "https://github.com/JM2K69/HV-LAB/releases/download";

    [Theory]
    [InlineData("v2.4.0", "2.3.1", true)]
    [InlineData("2.3.2", "2.3.1", true)]
    [InlineData("v2.10.0", "2.9.9", true)]
    [InlineData("v2.3.1", "2.3.1", false)]
    [InlineData("v2.3.0", "2.3.1", false)]
    [InlineData("v2.4.0", "2.4.0-beta.1", true)]
    [InlineData("v2.4.0-beta.2", "2.4.0-beta.1", true)]
    [InlineData("v2.4.0-beta.1", "2.4.0", false)]
    [InlineData("v3.0.0", "2.3.1+abc123", true)]
    [InlineData("latest", "2.3.1", false)]
    [InlineData("v2.4.0", "", false)]
    public void A_release_is_newer_only_when_its_version_comes_after_the_running_one(string candidate, string current, bool newer)
        => Assert.Equal(newer, UpdateService.IsNewer(candidate, current));

    [Fact]
    public void The_release_zip_and_its_digest_are_read_from_the_github_answer()
    {
        var info = UpdateService.Parse(ReleaseJson("v2.4.0", digest: "sha256:" + new string('A', 64)));
        Assert.NotNull(info);
        Assert.Equal("2.4.0", info.Version);
        Assert.Equal($"{Download}/v2.4.0/HV-LAB-2.4.0-win-x64.zip", info.ZipUrl);
        Assert.Equal(1234, info.ZipSize);
        Assert.Equal(new string('a', 64), info.Sha256);
        Assert.Equal($"{Download}/v2.4.0/HV-LAB-2.4.0-win-x64.zip.sha256", info.Sha256Url);
        Assert.Equal("https://github.com/JM2K69/HV-LAB/releases/tag/v2.4.0", info.PageUrl);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Drafts_and_pre_releases_are_never_offered(bool draft, bool prerelease)
        => Assert.Null(UpdateService.Parse(ReleaseJson("v2.4.0", draft: draft, prerelease: prerelease)));

    [Theory]
    [InlineData("https://evil.example/JM2K69/HV-LAB/releases/download/v2.4.0/HV-LAB-2.4.0-win-x64.zip")]
    [InlineData("http://github.com/JM2K69/HV-LAB/releases/download/v2.4.0/HV-LAB-2.4.0-win-x64.zip")]
    [InlineData("https://github.com/someone/HV-LAB/releases/download/v2.4.0/HV-LAB-2.4.0-win-x64.zip")]
    public void A_zip_outside_the_releases_of_the_repository_is_ignored(string zipUrl)
        => Assert.Null(UpdateService.Parse(ReleaseJson("v2.4.0", zipUrl: zipUrl)));

    [Fact]
    public void Without_a_digest_the_sha256_file_of_the_release_is_used()
    {
        var info = UpdateService.Parse(ReleaseJson("v2.4.0", digest: null));
        Assert.NotNull(info);
        Assert.Null(info.Sha256);
        Assert.EndsWith(".zip.sha256", info.Sha256Url);
    }

    [Fact]
    public async Task The_latest_release_is_asked_to_the_github_api_with_a_user_agent()
    {
        HttpRequestMessage? sent = null;
        var http = Client(r => { sent = r; return Json(ReleaseJson("v2.4.0")); });
        http.DefaultRequestHeaders.UserAgent.ParseAdd("HV-LAB-Manager/2.3.1");

        var info = await new UpdateService(http).GetLatestAsync();

        Assert.Equal("2.4.0", info?.Version);
        Assert.Equal(UpdateService.LatestReleaseApi, sent!.RequestUri!.ToString());
        Assert.Contains("application/vnd.github+json", sent.Headers.Accept.ToString());
        Assert.True(sent.Headers.Contains("X-GitHub-Api-Version"));
    }

    [Fact]
    public async Task A_repository_without_release_has_no_update()
    {
        var http = Client(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        Assert.Null(await new UpdateService(http).GetLatestAsync());
    }

    [Fact]
    public async Task The_download_is_checked_then_extracted_with_its_installer()
    {
        var zip = ReleaseZip();
        var folder = TempFolder();
        try
        {
            var http = Client(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) });
            var progress = new List<double>();
            var update = Update(Sha(zip));

            var extracted = await new UpdateService(http, folder).DownloadAsync(update, new SyncProgress(progress.Add));

            Assert.Equal(Path.Combine(folder, "2.4.0"), extracted);
            Assert.True(File.Exists(Path.Combine(extracted, "Install.ps1")));
            Assert.True(File.Exists(Path.Combine(extracted, "HVLab.exe")));
            Assert.False(File.Exists(Path.Combine(folder, "HV-LAB-2.4.0-win-x64.zip")));   // the zip is removed once extracted
            Assert.Equal(1.0, progress[^1]);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task A_download_whose_checksum_differs_is_deleted_and_never_extracted()
    {
        var zip = ReleaseZip();
        var folder = TempFolder();
        try
        {
            var http = Client(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) });
            var ex = await Assert.ThrowsAsync<InvalidDataException>(
                () => new UpdateService(http, folder).DownloadAsync(Update(new string('0', 64))));

            Assert.Equal(LocalizationService.T("UPD_BadChecksum"), ex.Message);
            Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task The_sha256_file_of_the_release_checks_the_download_when_github_gives_no_digest()
    {
        var zip = ReleaseZip();
        var folder = TempFolder();
        try
        {
            var http = Client(r => r.RequestUri!.AbsolutePath.EndsWith(".sha256")
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{Sha(zip)}  HV-LAB-2.4.0-win-x64.zip\n") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) });
            var update = Update(null) with { Sha256Url = $"{Download}/v2.4.0/HV-LAB-2.4.0-win-x64.zip.sha256" };

            var extracted = await new UpdateService(http, folder).DownloadAsync(update);
            Assert.True(File.Exists(Path.Combine(extracted, "Install.ps1")));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task A_release_without_any_checksum_is_not_downloaded()
    {
        var calls = 0;
        var http = Client(_ => { calls++; return new HttpResponseMessage(HttpStatusCode.OK); });
        var folder = Path.Combine(Path.GetTempPath(), "HVLab.UpdateTests", Guid.NewGuid().ToString("N"));
        var ex = await Assert.ThrowsAsync<InvalidDataException>(
            () => new UpdateService(http, folder).DownloadAsync(Update(null)));
        Assert.Equal(LocalizationService.T("UPD_NoChecksum"), ex.Message);
        Assert.Equal(0, calls);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public async Task An_archive_without_installer_is_refused()
    {
        var zip = ReleaseZip(withInstaller: false);
        var folder = TempFolder();
        try
        {
            var http = Client(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) });
            var ex = await Assert.ThrowsAsync<InvalidDataException>(
                () => new UpdateService(http, folder).DownloadAsync(Update(Sha(zip))));
            Assert.Equal(LocalizationService.T("UPD_BadPackage"), ex.Message);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void The_installer_command_quotes_its_paths_and_always_starts_the_app_again()
    {
        var command = UpdateService.InstallerCommand(@"C:\ProgramData\HV-LAB\updates\2.4.0", @"D:\Apps\O'Neil HV-LAB\",
                                                     @"C:\ProgramData\HV-LAB\logs\update.log");

        Assert.Contains(@"& 'C:\ProgramData\HV-LAB\updates\2.4.0\Install.ps1' -Source 'C:\ProgramData\HV-LAB\updates\2.4.0'", command);
        Assert.Contains(@"-Destination 'D:\Apps\O''Neil HV-LAB'", command);   // apostrophe doubled, no trailing \
        Assert.Contains(@"*> 'C:\ProgramData\HV-LAB\logs\update.log'", command);
        Assert.EndsWith(@"finally { Start-Process -FilePath 'D:\Apps\O''Neil HV-LAB\HVLab.exe' }", command);
        Assert.DoesNotContain("\"", command);
    }

    [Fact]
    public void A_typographic_apostrophe_in_a_path_cannot_end_the_quoted_string()
    {
        // PowerShell also closes a single-quoted string on ‘ ’ ‚ ‛: they are doubled like '
        var command = UpdateService.InstallerCommand(@"C:\u", @"D:\Jo’s HV-LAB", @"C:\l.log");
        Assert.Contains(@"-Destination 'D:\Jo’’s HV-LAB'", command);
    }

    [Fact]
    public async Task Windows_powershell_runs_the_installer_of_the_release_with_its_paths_intact()
    {
        var root = TempFolder();
        try
        {
            var release = Path.Combine(root, "updates 2.4.0");
            var destination = Path.Combine(root, "O'Neil HV-LAB");
            var log = Path.Combine(root, "update.log");
            Directory.CreateDirectory(release);
            Directory.CreateDirectory(destination);
            // Stand-in for Install.ps1: records what it receives, like the real one it writes to the host
            File.WriteAllText(Path.Combine(release, "Install.ps1"),
                "param([string]$Source, [string]$Destination)\r\n"
              + "Write-Host \"source=$Source\"\r\nWrite-Host \"destination=$Destination\"\r\nexit 1\r\n");

            using var process = System.Diagnostics.Process.Start(UpdateService.InstallerStartInfo(release, destination + @"\", log))!;
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));

            var output = File.ReadAllText(log);   // *> writes UTF-16 with a BOM: ReadAllText detects it
            Assert.Contains($"source={release}", output);
            Assert.Contains($"destination={destination}", output);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Only_a_folder_made_by_the_installer_updates_itself()
    {
        var folder = TempFolder();
        try
        {
            Assert.Null(UpdateService.InstalledFolder(folder + Path.DirectorySeparatorChar));   // a build folder
            File.WriteAllText(Path.Combine(folder, UpdateService.InstallMarker), "HV-LAB Manager");
            Assert.Equal(folder, UpdateService.InstalledFolder(folder + Path.DirectorySeparatorChar));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// <summary>The real thing: the GitHub API, the redirect to the release storage, the digest of the real zip (~90 MB).</summary>
    [LiveGitHubFact]
    public async Task The_latest_github_release_downloads_and_matches_its_digest()
    {
        var folder = Path.Combine(Path.GetTempPath(), "HVLab.UpdateTests", Guid.NewGuid().ToString("N"));
        try
        {
            var service = new UpdateService(UpdateService.CreateHttpClient(), folder);
            var latest = await service.GetLatestAsync();
            Assert.NotNull(latest);
            Assert.NotNull(latest.Sha256 ?? latest.Sha256Url);

            var extracted = await service.DownloadAsync(latest);
            Assert.True(File.Exists(Path.Combine(extracted, "Install.ps1")));
            Assert.True(File.Exists(Path.Combine(extracted, "HVLab.exe")));
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
    }

    // ─── Helpers ──────────────────────────────────────────────────────────────

    internal static UpdateInfo Update(string? sha256, string version = "2.4.0")
        => new(version, $"https://github.com/JM2K69/HV-LAB/releases/tag/v{version}",
               $"{Download}/v{version}/HV-LAB-{version}-win-x64.zip", 0, sha256, null);

    private static string ReleaseJson(string tag, bool draft = false, bool prerelease = false, string? digest = "sha256:" + "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
                                      string? zipUrl = null)
    {
        var version = tag.TrimStart('v');
        var name = $"HV-LAB-{version}-win-x64.zip";
        zipUrl ??= $"{Download}/{tag}/{name}";
        return JsonSerializer.Serialize(new
        {
            tag_name = tag,
            html_url = $"https://github.com/JM2K69/HV-LAB/releases/tag/{tag}",
            draft,
            prerelease,
            body = "## Installation",
            assets = new object[]
            {
                new { name, size = 1234, browser_download_url = zipUrl, digest },
                new { name = name + ".sha256", size = 92, browser_download_url = $"{Download}/{tag}/{name}.sha256", digest = (string?)null },
            },
        });
    }

    private static byte[] ReleaseZip(bool withInstaller = true)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, string text)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(text);
            }
            Add("HVLab.exe", "MZ");
            Add("README.md", "# HV-LAB");
            if (withInstaller) Add("Install.ps1", "# installer");
        }
        return stream.ToArray();
    }

    private static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static string TempFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "HVLab.UpdateTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> respond) => new(new FakeHttpHandler(respond));

    private static HttpResponseMessage Json(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private sealed class FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(respond(request));
    }

    /// <summary>Reports synchronously (Progress&lt;T&gt; posts to the thread pool: the last value could arrive late).</summary>
    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}

public class UpdateViewModelTests
{
    private const string InstallFolder = @"C:\Program Files\HV-LAB";

    [Fact]
    public async Task A_newer_release_is_offered_at_startup()
    {
        var dialogs = new FakeDialogService { Choice = DialogChoice.None };
        var vm = Vm(new FakeUpdates(UpdateServiceTests.Update("abc")), dialogs, out _);

        await vm.CheckAtStartupAsync();

        Assert.Equal(1, dialogs.Calls);
        Assert.Equal(LocalizationService.T("UPD_Install"), dialogs.LastPrimaryButton);
        Assert.Equal("https://github.com/JM2K69/HV-LAB/releases/tag/v2.4.0", dialogs.LastLink?.ToString());
        Assert.Equal(LocalizationService.T("UPD_Available", "2.4.0"), vm.Status);
    }

    [Fact]
    public async Task The_same_version_is_not_offered_at_startup()
    {
        var dialogs = new FakeDialogService();
        var vm = Vm(new FakeUpdates(UpdateServiceTests.Update("abc", "2.3.1")), dialogs, out _);
        await vm.CheckAtStartupAsync();
        Assert.Equal(0, dialogs.Calls);
    }

    [Fact]
    public async Task A_skipped_version_is_not_offered_at_startup_but_a_manual_check_still_offers_it()
    {
        var dialogs = new FakeDialogService();
        var vm = Vm(new FakeUpdates(UpdateServiceTests.Update("abc")), dialogs, out var settings);
        settings.SkippedUpdateVersion = "2.4.0";

        await vm.CheckAtStartupAsync();
        Assert.Equal(0, dialogs.Calls);

        await vm.CheckNowCommand.ExecuteAsync(null);
        Assert.Equal(1, dialogs.Calls);
    }

    [Fact]
    public async Task Nothing_is_checked_at_startup_when_the_check_is_off_or_the_app_is_not_installed()
    {
        var updates = new FakeUpdates(UpdateServiceTests.Update("abc"));
        var off = Vm(updates, new FakeDialogService(), out _);
        off.CheckForUpdates = false;
        await off.CheckAtStartupAsync();

        var build = Vm(updates, new FakeDialogService(), out _, installFolder: null);
        await build.CheckAtStartupAsync();

        Assert.Equal(0, updates.Checks);
    }

    [Fact]
    public async Task The_check_setting_is_saved_as_soon_as_it_changes()
    {
        var vm = Vm(new FakeUpdates(null), new FakeDialogService(), out var settings, saves: out var saves);
        vm.CheckForUpdates = false;
        await Task.Yield();
        Assert.False(settings.CheckForUpdates);
        Assert.Equal(1, saves());
    }

    [Fact]
    public async Task Skip_this_version_remembers_it()
    {
        var dialogs = new FakeDialogService { Choice = DialogChoice.Secondary };
        var vm = Vm(new FakeUpdates(UpdateServiceTests.Update("abc")), dialogs, out var settings, saves: out var saves);

        await vm.CheckAtStartupAsync();

        Assert.Equal("2.4.0", settings.SkippedUpdateVersion);
        Assert.Equal(1, saves());
        Assert.Equal(LocalizationService.T("UPD_Skipped", "2.4.0"), vm.Status);
    }

    [Fact]
    public async Task Update_downloads_then_starts_the_installer_on_the_installation_folder_and_closes_the_app()
    {
        var updates = new FakeUpdates(UpdateServiceTests.Update("abc"));
        var dialogs = new FakeDialogService(answer: true) { Choice = DialogChoice.Primary };
        var vm = Vm(updates, dialogs, out _);
        var closed = false;
        vm.InstallerStarted += (_, _) => closed = true;

        await vm.CheckAtStartupAsync();

        Assert.Equal(1, updates.Downloads);
        Assert.Equal((FakeUpdates.Folder, InstallFolder), updates.Started);
        Assert.True(closed);
        Assert.False(vm.IsDownloading);
    }

    [Fact]
    public async Task Declining_the_last_confirmation_keeps_the_download_for_the_next_time()
    {
        var updates = new FakeUpdates(UpdateServiceTests.Update("abc"));
        var dialogs = new FakeDialogService(answer: false) { Choice = DialogChoice.Primary };
        var vm = Vm(updates, dialogs, out _);

        await vm.CheckAtStartupAsync();
        Assert.Null(updates.Started);
        Assert.Equal(LocalizationService.T("UPD_Ready", "2.4.0"), vm.Status);

        await vm.InstallAsync(UpdateServiceTests.Update("abc"));
        Assert.Equal(1, updates.Downloads);   // not downloaded again
    }

    [Fact]
    public async Task A_failed_download_shows_the_error_bar_and_never_starts_the_installer()
    {
        var updates = new FakeUpdates(UpdateServiceTests.Update("abc")) { DownloadError = new InvalidDataException("bad") };
        var vm = Vm(updates, new FakeDialogService { Choice = DialogChoice.Primary }, out _);

        await vm.CheckAtStartupAsync();

        Assert.True(vm.IsErrorOpen);
        Assert.Equal(LocalizationService.T("UPD_Error", "bad"), vm.ErrorMessage);
        Assert.Null(updates.Started);
    }

    [Fact]
    public async Task A_copy_that_is_not_installed_only_gets_the_release_link()
    {
        var dialogs = new FakeDialogService { Choice = DialogChoice.Primary };
        var updates = new FakeUpdates(UpdateServiceTests.Update("abc"));
        var vm = Vm(updates, dialogs, out _, installFolder: null);

        await vm.CheckNowCommand.ExecuteAsync(null);

        Assert.Null(dialogs.LastPrimaryButton);
        Assert.NotNull(dialogs.LastLink);
        Assert.Equal(0, updates.Downloads);
    }

    [Fact]
    public async Task A_manual_check_reports_an_up_to_date_app_or_the_error()
    {
        var upToDate = Vm(new FakeUpdates(UpdateServiceTests.Update("abc", "2.3.1")), new FakeDialogService(), out _);
        await upToDate.CheckNowCommand.ExecuteAsync(null);
        Assert.Equal(LocalizationService.T("UPD_UpToDate", "2.3.1"), upToDate.Status);

        var offline = Vm(new FakeUpdates(null) { CheckError = new HttpRequestException("offline") }, new FakeDialogService(), out _);
        await offline.CheckNowCommand.ExecuteAsync(null);
        Assert.Equal(LocalizationService.T("UPD_CheckError", "offline"), offline.Status);
        Assert.False(offline.IsChecking);
    }

    private static UpdateViewModel Vm(IUpdateService updates, IDialogService dialogs, out AppSettings settings,
                                      string? installFolder = InstallFolder)
        => Vm(updates, dialogs, out settings, out _, installFolder);

    private static UpdateViewModel Vm(IUpdateService updates, IDialogService dialogs, out AppSettings settings,
                                      out Func<int> saves, string? installFolder = InstallFolder)
    {
        var count = 0;
        settings = new AppSettings();
        saves = () => count;
        return new UpdateViewModel(updates, dialogs, settings, _ => { count++; return Task.CompletedTask; }, "2.3.1", installFolder);
    }

    private sealed class FakeUpdates(UpdateInfo? latest) : IUpdateService
    {
        /// <summary>The "extracted" release: it must exist for a declined installation to reuse it.</summary>
        public static readonly string Folder = Path.Combine(Path.GetTempPath(), "HVLab.UpdateTests", "prepared-2.4.0");
        public int Checks { get; private set; }
        public int Downloads { get; private set; }
        public (string Folder, string Destination)? Started { get; private set; }
        public Exception? CheckError { get; init; }
        public Exception? DownloadError { get; init; }

        public Task<UpdateInfo?> GetLatestAsync(CancellationToken ct = default)
        {
            Checks++;
            return CheckError is null ? Task.FromResult(latest) : Task.FromException<UpdateInfo?>(CheckError);
        }

        public Task<string> DownloadAsync(UpdateInfo update, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            Downloads++;
            if (DownloadError is not null) return Task.FromException<string>(DownloadError);
            Directory.CreateDirectory(Folder);
            return Task.FromResult(Folder);
        }

        public void StartInstaller(string folder, string destination) => Started = (folder, destination);
    }
}
