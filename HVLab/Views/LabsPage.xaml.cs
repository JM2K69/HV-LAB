using HVLab.Helpers;
using HVLab.Services;
using HVLab.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace HVLab.Views;

/// <summary>Lab blueprints: the list of the Blueprints folder and the graphical editor of one lab.</summary>
public sealed partial class LabsPage : Page
{
    public LabsViewModel ViewModel { get; } = App.GetService<LabsViewModel>();

    public LabsPage() => InitializeComponent();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _ = ViewModel.LoadAsync();   // also opens a blueprint the VM list just exported
    }

    /// <summary>A blueprint .json chosen anywhere (the Win32 dialog: the WinRT picker does not open in an elevated app).</summary>
    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainAppWindow);
        var file = Win32FolderPicker.PickFile(hwnd, LocalizationService.T("LABS_ImportTitle"), "JSON", "*.json");
        if (file is not null) await ViewModel.ImportCommand.ExecuteAsync(file);
    }

    /// <summary>
    /// An editable list leaves its text box without a size for a text it got before its first display (the editor is
    /// filled while hidden), and looks empty: it gets its size back, as WinUI does for a text that comes later.
    /// </summary>
    private void EditableList_SizeChanged(object sender, SizeChangedEventArgs e)
        // Once the control has finished its own set-up
        => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (sender is not ComboBox { Text.Length: > 0, SelectedItem: null } list || InnerTextBox(list) is not { Width: 0 } box) return;
            box.Width = double.NaN;
            box.Height = double.NaN;
        });

    private static TextBox? InnerTextBox(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if ((child as TextBox ?? InnerTextBox(child)) is { } box) return box;
        }
        return null;
    }

    // Explorer and Notepad run as the user, not elevated
    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var folder = ViewModel.BlueprintsFolder;
        Directory.CreateDirectory(folder);
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        UnelevatedLauncher.Start(explorer, $"\"{folder}\"", explorer, $"\"{folder}\"");
    }

    /// <summary>The JSON behind the editor, for those who prefer the text (reload the page after editing it).</summary>
    private void OpenJson_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.CurrentPath is not { } file) return;
        var notepad = UnelevatedLauncher.System32("notepad.exe");
        UnelevatedLauncher.Start(notepad, $"\"{file}\"", notepad, $"\"{file}\"");
    }
}
