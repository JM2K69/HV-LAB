using HVLab.Models;
using static HVLab.Services.LocalizationService;

namespace HVLab.Services;

public enum RelinkMode { Help, Import, Repair }

/// <summary>Command line of HVLab-Relink-Cli.</summary>
public sealed record RelinkOptions(RelinkMode Mode, string? Folder, IReadOnlyList<string> Bases, string? Switch, bool Apply)
{
    /// <summary>repair: only these VMs (all the registered VMs when empty).</summary>
    public IReadOnlyList<string> Vms { get; init; } = [];

    /// <summary>
    /// <c>import &lt;folder&gt; [--bases &lt;folder&gt;]... [--switch &lt;name&gt;] [--apply]</c>,
    /// <c>repair [--vm &lt;name&gt;]... [--bases &lt;folder&gt;]... [--apply]</c>, or help. Returns the options, or a
    /// localized error.
    /// </summary>
    public static (RelinkOptions? Options, string? Error) Parse(IReadOnlyList<string> args)
    {
        if (args.Count == 0 || args[0] is "help" or "-h" or "--help" or "/?" or "-?")
            return (new RelinkOptions(RelinkMode.Help, null, [], null, false), null);

        var mode = args[0].ToLowerInvariant() switch
        {
            "import" => RelinkMode.Import,
            "repair" => RelinkMode.Repair,
            _        => (RelinkMode?)null,
        };
        if (mode is null) return (null, T("RLK_ErrCommand", args[0]));

        string? folder = null, sw = null;
        var bases = new List<string>();
        var vms = new List<string>();
        var apply = false;
        for (var i = 1; i < args.Count; i++)
        {
            var a = args[i];
            switch (a.ToLowerInvariant())
            {
                case "--apply":
                    apply = true;
                    break;
                case "--bases" or "--switch" or "--vm":
                    if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        return (null, T("RLK_ErrValue", a));
                    var value = args[++i];
                    switch (a.ToLowerInvariant())
                    {
                        case "--bases": bases.Add(value); break;
                        case "--switch": sw = value; break;
                        default: vms.Add(value); break;
                    }
                    break;
                default:
                    if (a.StartsWith("--", StringComparison.Ordinal) || mode != RelinkMode.Import || folder is not null)
                        return (null, T("RLK_ErrArgument", a));
                    folder = a;
                    break;
            }
        }
        if (mode == RelinkMode.Import && folder is null) return (null, T("RLK_ErrFolder"));
        if (mode == RelinkMode.Repair && sw is not null) return (null, T("RLK_ErrArgument", "--switch"));
        if (mode == RelinkMode.Import && vms.Count > 0) return (null, T("RLK_ErrArgument", "--vm"));
        return (new RelinkOptions(mode.Value, folder, bases, sw, apply) { Vms = vms }, null);
    }
}

/// <summary>
/// HVLab-Relink-Cli: imports into Hyper-V the VMs of a recovered folder, as the import page does, after pointing their
/// differencing disks at the base images where they now are; or repairs the links of registered VMs whose base moved.
/// Without --apply it only reports what it would do.
/// </summary>
public sealed class RelinkCommand(IVmRelinkService service, TextWriter output, LabPackageService? packages = null)
{
    public const int ExitOk = 0, ExitFailed = 1, ExitUsage = 2, ExitNotElevated = 3;

    /// <summary>The switches the network of a carried lab brings: the cards of its VMs are not left without one.</summary>
    private readonly HashSet<string> _created = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="defaultBases">Base folder of the HV-LAB settings, searched when no --bases is given.</param>
    public async Task<int> RunAsync(RelinkOptions options, string defaultBases)
    {
        if (options.Mode == RelinkMode.Help)
        {
            output.WriteLine(T("RLK_Usage", defaultBases));
            return ExitOk;
        }

        var bases = (options.Bases.Count > 0 ? options.Bases : [defaultBases])
                    .Select(b => Path.GetFullPath(b.Trim('"'))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var b in bases.Where(b => !Directory.Exists(b)))
            output.WriteLine(T("RLK_WarnBases", b));
        output.WriteLine(T("RLK_Bases", string.Join(", ", bases)));
        output.WriteLine();

        return options.Mode == RelinkMode.Import
            ? await ImportAsync(Path.GetFullPath(options.Folder!.Trim('"')), bases, options.Switch, options.Apply)
            : await RepairAsync(bases, options.Vms, options.Apply);
    }

    // ─── import ───────────────────────────────────────────────────────────────

    private async Task<int> ImportAsync(string folder, List<string> bases, string? switchName, bool apply)
    {
        if (!Directory.Exists(folder))
        {
            output.WriteLine(T("RLK_ErrFolderMissing", folder));
            return ExitUsage;
        }
        if (switchName is not null && !await service.SwitchExistsAsync(switchName))
        {
            output.WriteLine(T("RLK_ErrSwitch", switchName));
            return ExitUsage;
        }

        output.WriteLine(T("RLK_Scanning", folder));
        var networks = await ReadNetworksAsync(folder);
        var (vms, repairs) = await VmRelinkService.AnalyzeImportAsync(service, folder, bases);
        if (vms.Count == 0)
        {
            output.WriteLine(T("RLK_NoVm", folder));
            if (repairs.Count == 0) return ExitOk;
        }

        foreach (var vm in vms)
        {
            output.WriteLine();
            output.WriteLine(T("RLK_Vm", vm.Name, vm.ConfigPath));
            if (vm.AlreadyRegistered) { output.WriteLine(T("RLK_Registered")); continue; }
            foreach (var r in VmRelinkService.RepairsOf(vm, repairs)) WriteRepair(r);
            foreach (var issue in vm.Issues) WriteIssue(issue, vm, folder, switchName);
            output.WriteLine(T(VmRelinkService.CanImport(vm, repairs, folder) ? "RLK_Ready" : "RLK_Blocked"));
        }
        var others = repairs.Where(r => !vms.Any(vm => VmRelinkService.IsUnder(r.Link.Disk, vm.Folder))).ToList();
        if (others.Count > 0)
        {
            output.WriteLine();
            output.WriteLine(T("RLK_OtherDisks"));
            foreach (var r in others) WriteRepair(r);
        }

        output.WriteLine();
        if (!apply)
        {
            output.WriteLine(T("RLK_DryRun"));
            return networks.All(n => n.Possible) && repairs.All(r => r.Found) && vms.All(vm => vm.AlreadyRegistered || VmRelinkService.CanImport(vm, repairs, folder))
                ? ExitOk : ExitFailed;
        }

        // The network first: the VMs find their switch. If it fails, they would be imported disconnected: nothing else is
        // done. A redirection that fails only counts as an error: the VMs work without it
        var failedForwards = 0;
        foreach (var (lab, _) in networks.Where(n => n.Possible))
            try
            {
                var problems = await packages!.CreateNetworkAsync(lab);
                output.WriteLine(T("RLK_NetworkReady", lab.Name));
                foreach (var problem in problems) output.WriteLine("  " + problem);
                failedForwards += problems.Count;
            }
            catch (Exception ex)
            {
                output.WriteLine(T("RLK_NetworkFailed", lab.Name, ex.Message));
                return ExitFailed;
            }

        var (relinked, failedLinks) = await RelinkAsync(repairs);
        int imported = 0, failed = failedLinks.Count + failedForwards;
        foreach (var vm in vms.Where(v => !v.AlreadyRegistered))
        {
            var blocked = !VmRelinkService.CanImport(vm, repairs, folder)
                          || failedLinks.Any(r => VmRelinkService.IsUnder(r.Link.Disk, vm.Folder));
            if (blocked)
            {
                output.WriteLine(T("RLK_Skipped", vm.Name));
                failed++;
                continue;
            }
            try
            {
                var name = await service.ImportAsync(vm.ConfigPath, folder, switchName);
                output.WriteLine(T("RLK_Imported", name.Length > 0 ? name : vm.Name));
                imported++;
            }
            catch (Exception ex)
            {
                output.WriteLine(T("RLK_ImportFailed", vm.Name, ex.Message));
                failed++;
            }
        }
        output.WriteLine();
        output.WriteLine(T("RLK_SummaryImport", imported, relinked, failed));
        return failed == 0 ? ExitOk : ExitFailed;
    }

    /// <summary>The networks of the labs HV-LAB carried to this folder; not possible when this host refuses a part of one.</summary>
    private async Task<List<(LabPackage Lab, bool Possible)>> ReadNetworksAsync(string folder)
    {
        var networks = new List<(LabPackage, bool)>();
        if (packages is null) return networks;
        foreach (var (_, lab) in LabPackage.FindIn(folder))
        {
            var steps = await packages.PlanNetworkAsync(lab);
            if (steps.Count == 0) continue;
            output.WriteLine();
            output.WriteLine(T("RLKUI_LabNetwork", lab.Name));
            foreach (var step in steps) output.WriteLine("  " + ViewModels.RelinkViewModel.NetworkLine(step));
            var possible = steps.All(s => s.Action != LabBlueprintService.Missing);
            if (possible) _created.UnionWith(steps.Where(s => s.Kind == "switch" && s.Action == LabBlueprintService.Create).Select(s => s.Name));
            networks.Add((lab, possible));
        }
        return networks;
    }

    // ─── repair ───────────────────────────────────────────────────────────────

    private async Task<int> RepairAsync(List<string> bases, IReadOnlyList<string> onlyVms, bool apply)
    {
        output.WriteLine(T("RLK_ScanningVms"));
        var repairs = await VmRelinkService.AnalyzeRepairAsync(service, bases, onlyVms);
        if (repairs.Count == 0)
        {
            output.WriteLine(T("RLK_NoBrokenLink"));
            return ExitOk;
        }
        foreach (var vm in repairs.GroupBy(r => r.Link.VmName ?? "", StringComparer.OrdinalIgnoreCase))
        {
            output.WriteLine();
            output.WriteLine(T("RLK_RepairVm", vm.Key, State(vm.First().Link.VmState)));
            foreach (var r in vm)
            {
                WriteRepair(r);
                if (IsRunning(r.Link)) output.WriteLine(T("RLK_Running"));
            }
        }

        output.WriteLine();
        if (!apply)
        {
            output.WriteLine(T("RLK_DryRun"));
            return repairs.All(r => r.Found && !IsRunning(r.Link)) ? ExitOk : ExitFailed;
        }
        var (relinked, failed) = await RelinkAsync(repairs.Where(r => !IsRunning(r.Link)).ToList());
        var errors = failed.Count + repairs.Count(r => IsRunning(r.Link));   // not found, refused, or VM running
        output.WriteLine();
        output.WriteLine(T("RLK_SummaryRepair", relinked, errors));
        return errors == 0 ? ExitOk : ExitFailed;
    }

    private static bool IsRunning(BrokenLink link) => VmRelinkService.IsRunning(link);

    private static string State(string? state) => string.IsNullOrEmpty(state) ? "" : Instance.Display("State_", state);

    // ─── shared ───────────────────────────────────────────────────────────────

    /// <summary>Makes every link whose parent was found; returns how many succeeded and those that failed or were not found.</summary>
    private async Task<(int Relinked, List<LinkRepair> Failed)> RelinkAsync(List<LinkRepair> repairs)
    {
        var relinked = 0;
        var failed = new List<LinkRepair>();
        foreach (var r in repairs)
        {
            if (!r.Found) { failed.Add(r); continue; }
            try
            {
                await service.RelinkAsync(r.Link.Disk, r.NewParent!);
                output.WriteLine(T("RLK_Relinked", Path.GetFileName(r.Link.Disk), r.NewParent));
                relinked++;
            }
            catch (Exception ex)
            {
                output.WriteLine(T("RLK_RelinkFailed", Path.GetFileName(r.Link.Disk), ex.Message));
                failed.Add(r);
            }
        }
        return (relinked, failed);
    }

    private void WriteRepair(LinkRepair r)
    {
        output.WriteLine(T("RLK_Disk", r.Link.Disk));
        output.WriteLine(T(r.Link.WrongParent ? "RLK_WrongParent" : "RLK_Expected", r.Link.MissingParent));
        if (r.Found) output.WriteLine(T("RLK_Found", r.NewParent));
        else if (r.Ambiguous) output.WriteLine(T("RLK_Ambiguous", string.Join(", ", r.Candidates)));
        else output.WriteLine(T("RLK_NotFound"));
        if (!r.Found && r.OtherDisks.Count > 0) output.WriteLine(T("RLK_SameName", string.Join(", ", r.OtherDisks)));
    }

    private void WriteIssue(VmIssue issue, RecoveredVm vm, string folder, string? switchName)
    {
        switch (issue.Kind)
        {
            case VmIssueKind.Network when issue.Path is { } name && _created.Contains(name):
                output.WriteLine("  " + T("RLKUI_NetworkLab", name));
                break;
            case VmIssueKind.Network:
                output.WriteLine(T("RLK_Network", issue.Message));
                output.WriteLine(switchName is null ? T("RLK_NetworkOff") : T("RLK_NetworkTo", switchName));
                break;
            case VmIssueKind.Dvd:
                output.WriteLine(T("RLK_Dvd", issue.Path ?? issue.Message));
                break;
            case VmIssueKind.Disk:
                var moved = VmRelinkService.MovedDisk(issue, vm, folder);
                output.WriteLine(moved is null ? T("RLK_DiskMissing", issue.Path ?? issue.Message) : T("RLK_DiskMoved", issue.Path, moved));
                break;
            case VmIssueKind.Group:
                output.WriteLine(T("RLK_Group", issue.Message));
                break;
            case VmIssueKind.Memory:
                output.WriteLine(T("RLK_Memory", issue.Message));
                break;
            default:
                output.WriteLine(T("RLK_Problem", issue.Message));
                break;
        }
    }
}
