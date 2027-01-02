using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HVLab.Models;
using HVLab.Services;
using static HVLab.Services.LocalizationService;

namespace HVLab.ViewModels;

/// <summary>
/// "Carry the lab": copies VMs, their base and the description of their network to a folder for another PC (singleton:
/// the copy of several gigabytes goes on, with its banner, when the user leaves the VM page and comes back).
/// </summary>
public partial class LabCarryViewModel(LabPackageService packages, IDialogService dialogs) : ObservableObject
{
    private CancellationTokenSource? _copy;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(CancelCommand))] private bool isRunning;
    /// <summary>The line of the progress banner.</summary>
    [ObservableProperty] private string status = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasResult))] private string result = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasError))] private string error = "";
    /// <summary>Neither done nor failed: the user cancelled.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasNotice))] private string notice = "";
    public bool HasResult => Result.Length > 0;
    public bool HasNotice => Notice.Length > 0;
    public bool HasError => Error.Length > 0;

    /// <param name="name">Name of the lab: of the folder, and shown at the import.</param>
    /// <param name="pickFolder">Asks where (null: the user gave up); called once the VMs are known to be ready.</param>
    public async Task CarryAsync(string name, IReadOnlyList<VirtualMachine> vms, Func<string?> pickFolder)
    {
        if (IsRunning || vms.Count == 0) return;
        Dismiss();
        if (vms.Where(v => v.State != "Off").Select(v => v.Name).ToList() is { Count: > 0 } on)
        {
            Error = T("PKG_ErrOn", string.Join(", ", on));
            return;
        }
        using var copy = new CancellationTokenSource();
        _copy = copy;
        Status = T("PKG_Reading", name);
        IsRunning = true;
        try
        {
            var plan = await packages.PlanAsync(name, vms);
            if (copy.IsCancellationRequested || pickFolder() is not { } destination) return;
            var text = T("PKG_ConfirmText", plan.Lab.Vms.Count, LabPackageService.Size(plan.Bytes), destination,
                         plan.Lab.Bases.Count > 0 ? string.Join(", ", plan.Lab.Bases) : "—");
            if (plan.Lab.Switches.SelectMany(s => s.Forwards).Select(f => $"{f.Port} → {f.Address}:{f.TargetPort}").ToList() is { Count: > 0 } forwards)
                text += Environment.NewLine + Environment.NewLine + T("PKG_ConfirmForwards", string.Join(", ", forwards));
            foreach (var warning in plan.Warnings) text += Environment.NewLine + Environment.NewLine + warning;
            if (!await dialogs.ConfirmAsync(T("PKG_ConfirmTitle", name), text, T("PKG_Confirm"))) return;

            var progress = new Progress<string>(line => { if (IsRunning && !copy.IsCancellationRequested) Status = line; });
            Result = T("PKG_Done", await Task.Run(() => packages.ExportAsync(plan, destination, progress, copy.Token)));
        }
        catch (OperationCanceledException) when (copy.IsCancellationRequested) { Notice = T("PKG_Cancelled"); }
        catch (Exception ex) { Error = ex.Message; }
        finally
        {
            _copy = null;
            IsRunning = false;
        }
    }

    private bool CanCancel => IsRunning && _copy is { IsCancellationRequested: false };

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        _copy?.Cancel();
        Status = T("LABS_Cancelling");
        CancelCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void Dismiss() => Result = Error = Notice = "";
}
