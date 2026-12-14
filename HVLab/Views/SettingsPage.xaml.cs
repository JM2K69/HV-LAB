using HVLab.Helpers;
using HVLab.Services;
using HVLab.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HVLab.Views;

public sealed partial class SettingsPage : Page
{
    public SettingsViewModel ViewModel { get; } = App.GetService<SettingsViewModel>();
    public UpdateViewModel Updates { get; } = App.GetService<UpdateViewModel>();
    public LocalizationService Loc => LocalizationService.Instance;

    public SettingsPage() => InitializeComponent();

    protected override void OnNavigatedTo(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _ = ViewModel.LoadHostSettingsAsync();
    }

    private void BrowseBaseImages_Click(object sender, RoutedEventArgs e)
    {
        var hwnd   = WinRT.Interop.WindowNative.GetWindowHandle(App.MainAppWindow);
        var folder = Win32FolderPicker.Pick(hwnd, Loc["SET_PickBaseFolder"]);
        if (folder is not null) ViewModel.BaseImagesFolder = folder;
    }

    private void BrowseVms_Click(object sender, RoutedEventArgs e)
    {
        var hwnd   = WinRT.Interop.WindowNative.GetWindowHandle(App.MainAppWindow);
        var folder = Win32FolderPicker.Pick(hwnd, Loc["SET_PickVmsFolder"]);
        if (folder is not null) ViewModel.VmsFolder = folder;
    }
}
