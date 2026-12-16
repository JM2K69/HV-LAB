using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace HVLab.Relink;

public static class Program
{
    [STAThread]
    static void Main()
    {
        // Self-contained: the Windows App Runtime is in the folder, no Bootstrap.Initialize() (see HVLab/Program.cs)
        try
        {
            WinRT.ComWrappersSupport.InitializeComWrappers();
            Application.Start(p =>
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
                _ = new RelinkApp();
            });
        }
        catch (Exception ex)
        {
            _ = MessageBox(IntPtr.Zero, ex.ToString(), HVLab.Services.LocalizationService.T("RLKUI_Fatal"), 0x10);
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(IntPtr hWnd, string text, string caption, uint type);
}
