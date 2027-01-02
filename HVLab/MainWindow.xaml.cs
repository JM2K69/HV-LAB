using HVLab.Helpers;
using HVLab.Services;
using HVLab.ViewModels;
using HVLab.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace HVLab;
public sealed partial class MainWindow : Window
{
    public LocalizationService Loc => LocalizationService.Instance;
    public UpdateViewModel Updates { get; } = App.GetService<UpdateViewModel>();

    public MainWindow()
    {
        InitializeComponent();

        // ── Mica backdrop ────────────────────────────────────────────────────
        SystemBackdrop = new MicaBackdrop();

        // ── Custom title bar ─────────────────────────────────────────────────
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        // ── Icône de l'application (barre des tâches / titre) ──────────────
        AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Images", "AppIcon.ico"));

        // ── Window size: DPI-aware, minimum size, last placement restored ────
        WindowPlacement.Attach(this);

        // ── Caption buttons follow the app theme (also when "System" changes) ─
        RootGrid.ActualThemeChanged += (s, _) => ThemeService.ApplyTitleBar(AppWindow, s.ActualTheme);
        RootGrid.Loaded             += (s, _) => ThemeService.ApplyTitleBar(AppWindow, RootGrid.ActualTheme);

        ShowEnvironment(App.GetService<AppStartupCache>().Environment);

        // Updates: offered once the window is shown; the installer closes the app and starts it again
        RootGrid.Loaded += CheckForUpdatesOnce;
        Updates.InstallerStarted += (_, _) => DispatcherQueue.TryEnqueue(App.ExitForUpdate);
    }

    private async void CheckForUpdatesOnce(object sender, RoutedEventArgs e)
    {
        RootGrid.Loaded -= CheckForUpdatesOnce;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3));   // the first page loads before a popup shows
            await Updates.CheckAtStartupAsync();
        }
        catch (Exception ex) { CrashLogger.Log("Update check at startup", ex); }   // another dialog was open…
    }

    private void ShowEnvironment(HyperVEnvironment env)
    {
        EnvInfoBar.IsOpen = env != HyperVEnvironment.Ok;
        EnvInfoBar.Message = env switch
        {
            HyperVEnvironment.FeatureMissing => Loc["Env_FeatureMissing"],
            HyperVEnvironment.ServiceStopped => Loc["Env_ServiceStopped"],
            _ => string.Empty,
        };
        EnvStartServiceButton.Visibility = env == HyperVEnvironment.ServiceStopped
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void EnvStartService_Click(object sender, RoutedEventArgs e)
    {
        var hv = App.GetService<IHostService>();
        EnvStartServiceButton.IsEnabled = false;
        try
        {
            await hv.StartHyperVServiceAsync();
            ShowEnvironment(await hv.GetEnvironmentStatusAsync());
        }
        catch (Exception ex) { EnvInfoBar.Message = ex.Message; }
        finally { EnvStartServiceButton.IsEnabled = true; }
    }

    private void NavView_Loaded(object sender, RoutedEventArgs e)
        => NavView.SelectedItem = NavView.MenuItems[0];

    /// <summary>Selects the navigation item with the given tag (e.g. "quickvm").</summary>
    public void NavigateTo(string tag)
        => NavView.SelectedItem = NavView.MenuItems.Concat(NavView.FooterMenuItems)
               .OfType<NavigationViewItem>()
               .FirstOrDefault(i => i.Tag as string == tag);

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem item) return;

        var pageType = item.Tag?.ToString() switch
        {
            "dashboard" => typeof(DashboardPage),
            "vms"       => typeof(VirtualMachinesPage),
            "switches"  => typeof(VirtualSwitchesPage),
            "basevhdx"  => typeof(BaseVhdxPage),
            "createvm"  => typeof(CreateVmPage),
            "quickvm"   => typeof(QuickVmPage),
            "labs"      => typeof(LabsPage),
            "import"    => typeof(ImportPage),
            "settings"  => typeof(SettingsPage),
            _           => (Type?)null
        };
        if (pageType is not null && ContentFrame.CurrentSourcePageType != pageType)
            ContentFrame.Navigate(pageType, null, args.RecommendedNavigationTransitionInfo);
    }
}

