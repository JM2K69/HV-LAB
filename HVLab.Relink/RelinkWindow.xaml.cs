using System.Runtime.InteropServices;
using HVLab.Helpers;
using HVLab.Services;
using HVLab.ViewModels;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using static HVLab.Services.LocalizationService;

namespace HVLab.Relink;

/// <summary>The window of HVLab-Relink: inputs, analysis per VM, apply. The logic is in <see cref="RelinkViewModel"/>.</summary>
public sealed partial class RelinkWindow : Window
{
    private const int DefaultWidth = 1100, DefaultHeight = 780;
    private const int MinWidth = 800, MinHeight = 600;

    private readonly PowerShellRunner _runner = new();
    private readonly HyperVService _hyperV;

    public RelinkViewModel ViewModel { get; }

    public RelinkWindow(AppSettings settings)
    {
        _hyperV = new HyperVService(_runner);
        ViewModel = new RelinkViewModel(new VmRelinkService(_runner), new DialogService(() => Content?.XamlRoot), settings.BaseImagesFolder,
                                        new LabPackageService(_runner, _hyperV, new NatService(_runner)));
        _runner.Warmup();   // Hyper-V loads while the window shows
        InitializeComponent();
        // Theme of HV-LAB, on the root (as the app does): System, Light or Dark
        RootGrid.RequestedTheme = settings.Theme switch
        {
            "Light" => ElementTheme.Light,
            "Dark"  => ElementTheme.Dark,
            _       => ElementTheme.Default,
        };

        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Images", "AppIcon.ico"));
        Place();

        // Caption buttons follow the app theme
        RootGrid.ActualThemeChanged += (s, _) => ApplyTitleBar(s.ActualTheme);
        RootGrid.Loaded += async (_, _) =>
        {
            ApplyTitleBar(RootGrid.ActualTheme);
            await ViewModel.LoadSwitchesAsync();
        };
        Closed += (_, _) =>
        {
            _hyperV.Dispose();
            _runner.Dispose();
        };
    }

    private void ApplyTitleBar(ElementTheme theme)
        => AppWindow.TitleBar.PreferredTheme = theme == ElementTheme.Dark ? TitleBarTheme.Dark : TitleBarTheme.Light;

    private IntPtr Handle => WinRT.Interop.WindowNative.GetWindowHandle(this);

    private void BrowseRecovered_Click(object sender, RoutedEventArgs e)
    {
        if (Win32FolderPicker.Pick(Handle, T("RLKUI_PickRecovered")) is { } folder) ViewModel.RecoveredFolder = folder;
    }

    private void AddBase_Click(object sender, RoutedEventArgs e)
    {
        if (Win32FolderPicker.Pick(Handle, T("RLKUI_PickBases")) is { } folder) ViewModel.AddBasesFolder(folder);
    }

    /// <summary>Default size centred on the nearest monitor, and a minimum size, both in DIPs scaled by the DPI.</summary>
    private void Place()
    {
        var scale = GetDpiForWindow(Handle) / 96.0;
        var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        var w = Math.Min((int)(DefaultWidth * scale), work.Width);
        var h = Math.Min((int)(DefaultHeight * scale), work.Height);
        AppWindow.MoveAndResize(new RectInt32(work.X + (work.Width - w) / 2, work.Y + (work.Height - h) / 2, w, h));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = (int)(MinWidth * scale);
            presenter.PreferredMinimumHeight = (int)(MinHeight * scale);
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
}
