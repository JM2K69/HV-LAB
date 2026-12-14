using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HVLab.Models;
using HVLab.Services;
using static HVLab.Services.LocalizationService;

namespace HVLab.ViewModels;

/// <summary>
/// Updates of the app (singleton): at startup, a newer GitHub release is offered in a popup; the Settings page checks
/// on demand. "Update" downloads the release zip (progress bar of the main window, cancellable), checks its SHA-256,
/// asks a last confirmation, then starts Install.ps1 and lets the UI close the app (<see cref="InstallerStarted"/>).
/// </summary>
public partial class UpdateViewModel : ObservableObject
{
    private readonly IUpdateService _updates;
    private readonly IDialogService? _dialogs;
    private readonly AppSettings _settings;
    private readonly Func<AppSettings, Task> _save;
    private CancellationTokenSource? _download;
    private (string Version, string Folder)? _prepared;

    /// <summary>Version of the running app ("2.3.1").</summary>
    public string CurrentVersion { get; }

    /// <summary>Installation folder of the running app; null for a build folder, which only gets the release link.</summary>
    public string? InstallFolder { get; }
    public bool CanInstall => InstallFolder is not null;

    /// <summary>Raised once the installer runs: the UI closes the app, and the installer starts it again.</summary>
    public event EventHandler? InstallerStarted;

    [ObservableProperty] private bool checkForUpdates;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy), nameof(CanCheck))]
    [NotifyCanExecuteChangedFor(nameof(CheckNowCommand))]
    private bool isChecking;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy), nameof(CanCheck))]
    [NotifyCanExecuteChangedFor(nameof(CheckNowCommand))]
    private bool isDownloading;

    [ObservableProperty] private double downloadPercent;
    [ObservableProperty] private string downloadTitle = "";
    [ObservableProperty] private string status = "";
    [ObservableProperty] private string errorMessage = "";
    /// <summary>Error bar of the main window (two-way: the user closes it).</summary>
    [ObservableProperty] private bool isErrorOpen;

    public bool IsBusy   => IsChecking || IsDownloading;
    public bool CanCheck => !IsBusy;

    public UpdateViewModel(IUpdateService updates, IDialogService? dialogs = null)
        : this(updates, dialogs, AppSettings.Current, s => s.SaveAsync(),
               UpdateService.CurrentVersion(), UpdateService.InstalledFolder()) { }

    /// <param name="save">Persists <paramref name="settings"/> (the tests never write the user's settings file).</param>
    internal UpdateViewModel(IUpdateService updates, IDialogService? dialogs, AppSettings settings, Func<AppSettings, Task> save,
                             string currentVersion, string? installFolder)
    {
        _updates = updates;
        _dialogs = dialogs;
        _settings = settings;
        _save = save;
        CurrentVersion = currentVersion;
        InstallFolder = installFolder;
        checkForUpdates = settings.CheckForUpdates;
        status = T("UPD_Installed", currentVersion);
    }

    partial void OnCheckForUpdatesChanged(bool value)
    {
        _settings.CheckForUpdates = value;
        _ = SaveSettingsAsync();
    }

    /// <summary>
    /// At startup: an installed copy, with the check on, offers a newer release unless the user skipped that version.
    /// Silent when GitHub cannot be reached (offline host, rate limit): a manual check shows the error.
    /// </summary>
    public async Task CheckAtStartupAsync()
    {
        if (!CanInstall || !_settings.CheckForUpdates || IsBusy) return;
        UpdateInfo? latest;
        try { latest = await _updates.GetLatestAsync(); }
        catch (Exception) { return; }
        if (latest is null || !UpdateService.IsNewer(latest.Version, CurrentVersion)) return;
        if (UpdateService.SameVersion(latest.Version, _settings.SkippedUpdateVersion))
        {
            Status = T("UPD_Available", latest.Version);
            return;
        }
        await OfferAsync(latest);
    }

    /// <summary>Settings page: looks for a newer release and offers it, a skipped version included.</summary>
    [RelayCommand(CanExecute = nameof(CanCheck))]
    public async Task CheckNowAsync()
    {
        if (IsBusy) return;
        IsChecking = true;
        Status = T("UPD_Checking");
        UpdateInfo? latest;
        try { latest = await _updates.GetLatestAsync(); }
        catch (Exception ex)
        {
            Status = T("UPD_CheckError", ex.Message);
            return;
        }
        finally { IsChecking = false; }

        if (latest is null || !UpdateService.IsNewer(latest.Version, CurrentVersion))
        {
            Status = T("UPD_UpToDate", CurrentVersion);
            return;
        }
        await OfferAsync(latest);
    }

    private async Task OfferAsync(UpdateInfo latest)
    {
        Status = T("UPD_Available", latest.Version);
        if (_dialogs is null) return;
        var text = T("UPD_Text", latest.Version, CurrentVersion) + "\n\n" + T(CanInstall ? "UPD_TextInstall" : "UPD_TextManual");
        Uri.TryCreate(latest.PageUrl, UriKind.Absolute, out var page);
        var choice = await _dialogs.ChooseAsync(T("UPD_Title"), text, CanInstall ? T("UPD_Install") : null,
                                                T("UPD_Skip"), T("UPD_Later"), T("UPD_Notes"), page);
        switch (choice)
        {
            case DialogChoice.Primary when CanInstall:
                await InstallAsync(latest);
                break;
            case DialogChoice.Secondary:
                _settings.SkippedUpdateVersion = latest.Version;
                await SaveSettingsAsync();
                Status = T("UPD_Skipped", latest.Version);
                break;
        }
    }

    /// <summary>Downloads and checks the release (once), asks a last confirmation, then starts the installer.</summary>
    public async Task InstallAsync(UpdateInfo update)
    {
        if (InstallFolder is null || IsBusy) return;
        IsErrorOpen = false;
        string folder;
        if (_prepared is { } ready && UpdateService.SameVersion(ready.Version, update.Version) && Directory.Exists(ready.Folder))
            folder = ready.Folder;
        else
        {
            var download = _download = new CancellationTokenSource();
            DownloadPercent = 0;
            DownloadTitle = Status = T("UPD_Downloading", update.Version);
            IsDownloading = true;
            try
            {
                folder = await _updates.DownloadAsync(update, new Progress<double>(f => DownloadPercent = f * 100), download.Token);
                _prepared = (update.Version, folder);
            }
            catch (OperationCanceledException)
            {
                Status = T("UPD_Cancelled");
                return;
            }
            catch (Exception ex)
            {
                ShowError(ex);
                return;
            }
            finally
            {
                IsDownloading = false;
                _download = null;
                download.Dispose();
            }
        }

        if (_dialogs is not null
            && !await _dialogs.ConfirmAsync(T("UPD_ReadyTitle"), T("UPD_ReadyText", update.Version), T("UPD_InstallNow")))
        {
            Status = T("UPD_Ready", update.Version);
            return;
        }
        try
        {
            _updates.StartInstaller(folder, InstallFolder);
            Status = T("UPD_Installing", update.Version);
            InstallerStarted?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) { ShowError(ex); }
    }

    /// <summary>Cancel button of the download bar.</summary>
    [RelayCommand]
    public void CancelDownload() => _download?.Cancel();

    private void ShowError(Exception ex)
    {
        ErrorMessage = Status = T("UPD_Error", ex.Message);
        IsErrorOpen = true;
        CrashLogger.Log("Update", ex);
    }

    private async Task SaveSettingsAsync()
    {
        try { await _save(_settings); }
        catch (Exception ex) { Status = $"{Instance["SET_SavedError"]} : {ex.Message}"; }
    }
}
