using HVLab.Helpers;
using HVLab.Services;
using HVLab.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace HVLab.Views;

/// <summary>
/// Import of a recovered VM folder or of a carried lab, and repair of the links to the bases: inputs, analysis per VM,
/// apply. The logic is in <see cref="RelinkViewModel"/>, shared with HVLab-Relink-Cli.exe.
/// </summary>
public sealed partial class ImportPage : Page
{
    public RelinkViewModel ViewModel { get; } = App.GetService<RelinkViewModel>();

    public ImportPage() => InitializeComponent();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _ = ViewModel.RefreshAsync(AppSettings.Current.BaseImagesFolder);
    }

    private void BrowseRecovered_Click(object sender, RoutedEventArgs e)
    {
        if (Pick("RLKUI_PickRecovered") is { } folder) ViewModel.RecoveredFolder = folder;
    }

    private void AddBase_Click(object sender, RoutedEventArgs e)
    {
        if (Pick("RLKUI_PickBases") is { } folder) ViewModel.AddBasesFolder(folder);
    }

    private static string? Pick(string titleKey)
        => Win32FolderPicker.Pick(WinRT.Interop.WindowNative.GetWindowHandle(App.MainAppWindow), LocalizationService.T(titleKey));
}
