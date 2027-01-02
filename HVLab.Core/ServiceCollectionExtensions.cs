using HVLab.Services;
using HVLab.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace HVLab;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the UI-independent services (singletons) and view models (transient).
    /// The UI layer adds <see cref="IThemeService"/> and <see cref="IDialogService"/>.
    /// </summary>
    public static IServiceCollection AddHVLabCore(this IServiceCollection services)
    {
        services.AddSingleton<IPowerShellRunner, PowerShellRunner>();
        services.AddSingleton<IHyperVWmi, Services.Wmi.HyperVWmi>();
        services.AddSingleton<IHyperVService, HyperVService>();
        // Its parts, each the same instance: one PowerShell pool, one shared VM list snapshot
        services.AddSingleton<IHostService>(sp => sp.GetRequiredService<IHyperVService>());
        services.AddSingleton<IVmService>(sp => sp.GetRequiredService<IHyperVService>());
        services.AddSingleton<IGuestService>(sp => sp.GetRequiredService<IHyperVService>());
        services.AddSingleton<INetworkService>(sp => sp.GetRequiredService<IHyperVService>());
        services.AddSingleton<IVhdxService, VhdxService>();
        services.AddSingleton<INatService, NatService>();
        services.AddSingleton<IPortForwardService, PortForwardService>();
        services.AddSingleton<AppStartupCache>();
        services.AddSingleton<LabBlueprintService>();
        services.AddSingleton<LabPackageService>();
        services.AddSingleton<IVmRelinkService, VmRelinkService>();
        // The copy of a lab goes on when the VM page is left
        services.AddSingleton<LabCarryViewModel>();
        services.AddSingleton<IUpdateService>(_ => new UpdateService(UpdateService.CreateHttpClient()));
        // Shared by the startup popup, the download bar of the main window and the Settings page
        services.AddSingleton<UpdateViewModel>();

        services.AddTransient<DashboardViewModel>();
        services.AddTransient<VirtualMachinesViewModel>();
        services.AddTransient<VirtualSwitchesViewModel>();
        services.AddTransient<BaseVhdxViewModel>();
        services.AddTransient<CreateVmViewModel>();
        services.AddTransient<QuickVmViewModel>();
        services.AddTransient<SettingsViewModel>();
        services.AddTransient<LabsViewModel>();
        services.AddTransient(sp => new RelinkViewModel(sp.GetRequiredService<IVmRelinkService>(), sp.GetRequiredService<IDialogService>(),
                                                        AppSettings.Current.BaseImagesFolder, sp.GetRequiredService<LabPackageService>()));
        return services;
    }
}
