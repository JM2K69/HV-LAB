using System.Runtime.InteropServices;
using HVLab.Services;
using Microsoft.UI.Xaml;

namespace HVLab.Relink;

public partial class RelinkApp : Application
{
    private readonly AppSettings _settings;
    private RelinkWindow? _window;

    public RelinkApp()
    {
        UnhandledException += (_, e) =>
        {
            if (_window is null) return;   // before the window: Program shows the error
            e.Handled = true;              // keep the window: the error shows in its banner
            _window.ViewModel.ErrorMessage = e.Exception.Message;
        };

        CrashLogger.Enabled = false;   // the HV-LAB log folder belongs to the app
        // The settings of HV-LAB, read only: language, theme, base images folder
        _settings = AppSettings.Peek();
        LocalizationService.Instance.SetLanguage(_settings.Language);
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            _window = new RelinkWindow(_settings);
            _window.Activate();
        }
        catch (Exception ex)
        {
            _ = MessageBox(IntPtr.Zero, ex.ToString(), LocalizationService.T("RLKUI_Fatal"), 0x10);
            Exit();
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(IntPtr hWnd, string text, string caption, uint type);
}
