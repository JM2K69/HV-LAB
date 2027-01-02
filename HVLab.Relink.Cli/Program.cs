using System.Security.Principal;
using System.Text;
using HVLab.Services;

// HVLab-Relink-Cli: see RelinkCommand (HVLab.Core) for what it does; this file only wires the console.
// The import page of HV-LAB uses the same analysis through RelinkViewModel.
Console.OutputEncoding = Encoding.UTF8;
CrashLogger.Enabled = false;   // the HV-LAB log folder belongs to the app

var settings = AppSettings.Peek();
LocalizationService.Instance.SetLanguage(settings.Language);

var (options, error) = RelinkOptions.Parse(args);
if (options is null)
{
    Console.Error.WriteLine(error);
    return RelinkCommand.ExitUsage;
}

if (options.Mode != RelinkMode.Help && !new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
{
    Console.Error.WriteLine(LocalizationService.T("RLK_ErrNotElevated"));
    return RelinkCommand.ExitNotElevated;
}

using var runner = new PowerShellRunner();
try
{
    using var hyperV = new HyperVService(runner);
    return await new RelinkCommand(new VmRelinkService(runner), Console.Out,
                                   new LabPackageService(runner, hyperV, new NatService(runner), new PortForwardService(runner)))
        .RunAsync(options, settings.BaseImagesFolder);
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    return RelinkCommand.ExitFailed;
}
