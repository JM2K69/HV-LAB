using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HVLab.Models;
using HVLab.Services;
using static HVLab.Services.LocalizationService;

namespace HVLab.ViewModels;

/// <summary>
/// The VM list: live rows, per-row actions, group filter and bulk actions on the selection.
/// The details of one VM (screen, credentials, checkpoints, settings) live in its own window (<see cref="VmDetailsViewModel"/>).
/// </summary>
public partial class VirtualMachinesViewModel(IHyperVService hvService, IDialogService dialogs, LabBlueprintService? labs = null,
                                              LabCarryViewModel? carry = null)
    : PageViewModelBase
{
    private readonly IHyperVService _hvService = hvService;
    private readonly IDialogService _dialogs   = dialogs;

    // ─── Lab blueprints (edited and deployed on the Labs page) ──────────────

    /// <summary>A blueprint was exported: the page opens it in the Labs editor.</summary>
    public event EventHandler<string>? BlueprintWritten;

    /// <summary>The selection as a blueprint (bulk bar).</summary>
    [RelayCommand]
    private Task ExportBlueprintAsync() => ExportBlueprintAsync(_selection);

    /// <summary>
    /// Writes <paramref name="vms"/> as a blueprint (VMs folder\Blueprints\name.json, never overwriting one), named
    /// after their group, else their common prefix, and asks the Labs page to open it; the password is left to fill in.
    /// </summary>
    public async Task ExportBlueprintAsync(IReadOnlyList<VirtualMachine> vms)
    {
        if (labs is null || vms.Count == 0) return;
        ClearActionError();
        var name = LabNameOf(vms);
        try
        {
            var lab = await labs.ExportAsync(name, vms);
            var file = labs.FreePath(name);
            await File.WriteAllTextAsync(file, lab.ToJson());
            Status = T("LAB_Exported", file);
            labs.RequestedFile = file;
            BlueprintWritten?.Invoke(this, file);
        }
        catch (Exception ex) { ShowActionError(ex); }
    }

    /// <summary>The group of the VMs, else the prefix they share.</summary>
    private static string LabNameOf(IReadOnlyList<VirtualMachine> vms)
        => vms.Select(v => v.GroupName).FirstOrDefault(g => g.Length > 0) ?? CommonPrefix(vms);

    /// <summary>The copy of a lab to a folder for another PC, and its banner.</summary>
    public LabCarryViewModel? Carry { get; } = carry;

    /// <summary>Copies <paramref name="vms"/>, their base and their network to the folder <paramref name="pickFolder"/> gives.</summary>
    public Task CarryAsync(IReadOnlyList<VirtualMachine> vms, Func<string?> pickFolder)
        => Carry is null || vms.Count == 0 ? Task.CompletedTask : Carry.CarryAsync(LabNameOf(vms), vms, pickFolder);

    /// <summary>Every VM of the host, updated in place on each refresh.</summary>
    [ObservableProperty] private ObservableCollection<VirtualMachine> virtualMachines = [];
    /// <summary>The VMs shown in the list: <see cref="VirtualMachines"/> filtered by the group.</summary>
    public ObservableCollection<VirtualMachine> VisibleMachines { get; } = [];

    [ObservableProperty] private bool   isLoading;
    [ObservableProperty] private string status = T("St_Ready");

    /// <summary>True once a successful refresh returned no VM: shows the empty state.</summary>
    public bool IsEmpty => IsEmptyAfterLoad(VirtualMachines.Count);

    protected override void OnEmptyStateChanged() => OnPropertyChanged(nameof(IsEmpty));

    // Serializes refreshes: a poll tick never overlaps a manual refresh.
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    // ─── Refresh ────────────────────────────────────────────────────────────
    /// <param name="silent">Background poll: no loading indicator, skipped if a refresh is running.</param>
    public async Task RefreshAsync(bool silent = false)
    {
        if (!await _refreshGate.WaitAsync(silent ? 0 : Timeout.Infinite)) return;
        if (!silent) IsLoading = true;
        try
        {
            var vms = await _hvService.GetVirtualMachinesAsync();
            ApplyDiff(vms);
            RefreshGroups();
            SyncVisible();
            Status = T("VM_Count", vms.Count);
            MarkLoaded();
        }
        catch (Exception ex) { ShowError(ex); }
        finally
        {
            if (!silent) IsLoading = false;
            _refreshGate.Release();
        }
    }

    /// <summary>Key of a row: the Hyper-V GUID (stable across renames), else the name.</summary>
    private static string Key(VirtualMachine v) => v.Id.Length > 0 ? v.Id : v.Name;

    /// <summary>
    /// Updates the collection in-place: adds new entries, removes deleted ones,
    /// updates changed ones — avoids a full redraw on every poll.
    /// </summary>
    private void ApplyDiff(List<VirtualMachine> fresh)
    {
        var freshKeys = fresh.Select(Key).ToHashSet();
        foreach (var v in VirtualMachines.Where(v => !freshKeys.Contains(Key(v))).ToList())
            VirtualMachines.Remove(v);

        foreach (var f in fresh)
        {
            var existing = VirtualMachines.FirstOrDefault(v => Key(v) == Key(f));
            if (existing is null)          VirtualMachines.Add(f);
            else if (!existing.IsBusy)     existing.UpdateFrom(f);   // busy: keep the optimistic state until the action ends
        }
    }

    // ─── Group filter ───────────────────────────────────────────────────────

    /// <summary>"All groups" followed by the Hyper-V VM groups of the host.</summary>
    public ObservableCollection<string> Groups { get; } = [T("VM_GroupAll")];
    [ObservableProperty] private string? selectedGroup;

    private bool ShowsAllGroups => string.IsNullOrEmpty(SelectedGroup) || SelectedGroup == Groups[0];

    partial void OnSelectedGroupChanged(string? value) => SyncVisible();

    // ─── Tag filter ─────────────────────────────────────────────────────────

    /// <summary>"All tags" followed by the tags of the host's VMs (kept in their notes).</summary>
    public ObservableCollection<string> TagFilters { get; } = [T("VM_TagAll")];
    [ObservableProperty] private string? selectedTag;

    private bool ShowsAllTags => string.IsNullOrEmpty(SelectedTag) || SelectedTag == TagFilters[0];

    partial void OnSelectedTagChanged(string? value) => SyncVisible();

    // ─── Search and state filter ────────────────────────────────────────────

    /// <summary>Matches the name, IP address, guest OS, group and tags (case-insensitive, any part).</summary>
    [ObservableProperty] private string searchText = "";
    partial void OnSearchTextChanged(string value) => SyncVisible();

    /// <summary>0 = all, 1 = running, 2 = off, 3 = saved or paused.</summary>
    [ObservableProperty] private int stateFilterIndex;
    partial void OnStateFilterIndexChanged(int value) => SyncVisible();

    public IReadOnlyList<string> StateFilters { get; } =
        [T("VM_FilterAll"), T("VM_FilterRunning"), T("VM_FilterStopped"), T("VM_FilterOther")];

    internal bool Matches(VirtualMachine v)
    {
        if (!ShowsAllGroups && v.GroupName != SelectedGroup) return false;
        if (!ShowsAllTags && !v.Tags.Contains(SelectedTag!, StringComparer.OrdinalIgnoreCase)) return false;
        var stateOk = StateFilterIndex switch
        {
            1 => v.IsRunning,
            2 => v.State == "Off",
            3 => v.State is "Saved" or "Paused",
            _ => true,
        };
        if (!stateOk) return false;
        var q = SearchText.Trim();
        return q.Length == 0
            || new[] { v.Name, v.IpAddress, v.GuestOs, v.GroupName }.Concat(v.Tags)
                   .Any(f => f.Contains(q, StringComparison.OrdinalIgnoreCase));
    }

    private void RefreshGroups()
    {
        var names = VirtualMachines.Select(v => v.GroupName).Where(g => g.Length > 0).Distinct().Order().ToList();
        foreach (var g in Groups.Skip(1).Where(g => !names.Contains(g)).ToList()) Groups.Remove(g);
        foreach (var g in names.Where(g => !Groups.Contains(g))) Groups.Add(g);
        if (!ShowsAllGroups && !Groups.Contains(SelectedGroup!)) SelectedGroup = Groups[0];

        var tags = VirtualMachines.SelectMany(v => v.Tags).Distinct(StringComparer.OrdinalIgnoreCase)
                                  .Order(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var t in TagFilters.Skip(1).Where(t => !tags.Contains(t)).ToList()) TagFilters.Remove(t);
        foreach (var t in tags.Where(t => !TagFilters.Skip(1).Contains(t))) TagFilters.Add(t);
        if (!ShowsAllTags && !TagFilters.Skip(1).Contains(SelectedTag!)) SelectedTag = TagFilters[0];
    }

    /// <summary>Brings <see cref="VisibleMachines"/> in line with the filter, keeping row instances (and the selection).</summary>
    private void SyncVisible()
    {
        var wanted = VirtualMachines.Where(Matches).ToList();
        for (int i = VisibleMachines.Count - 1; i >= 0; i--)
            if (!wanted.Contains(VisibleMachines[i])) VisibleMachines.RemoveAt(i);
        for (int i = 0; i < wanted.Count; i++)
        {
            if (i < VisibleMachines.Count && ReferenceEquals(VisibleMachines[i], wanted[i])) continue;
            var at = VisibleMachines.IndexOf(wanted[i]);
            if (at >= 0) VisibleMachines.Move(at, i); else VisibleMachines.Insert(i, wanted[i]);
        }
    }

    // ─── Selection (bulk bar for several VMs) ───────────────────────────────

    private List<VirtualMachine> _selection = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasMultiSelection), nameof(SelectionText))]
    private int selectionCount;

    public bool   HasMultiSelection => SelectionCount > 1;
    public string SelectionText     => T("VM_SelectionCount", SelectionCount);

    /// <summary>Called by the view when the list selection changes.</summary>
    public void SetSelection(IEnumerable<VirtualMachine> items)
    {
        _selection = items.ToList();
        SelectionCount = _selection.Count;
    }

    // ─── Single-VM actions ──────────────────────────────────────────────────

    [RelayCommand]
    private Task ReloadAsync() => RefreshAsync();

    [RelayCommand] public Task StartVmAsync(VirtualMachine vm)   => PowerAsync(vm, VmPowerAction.Start,    "Starting", "VM_Starting");
    [RelayCommand] public Task StopVmAsync(VirtualMachine vm)    => PowerAsync(vm, VmPowerAction.Shutdown, "Stopping", "VM_Stopping");
    [RelayCommand] public Task TurnOffVmAsync(VirtualMachine vm) => PowerAsync(vm, VmPowerAction.TurnOff,  "Stopping", "VM_TurningOff");
    [RelayCommand] public Task SaveVmAsync(VirtualMachine vm)    => PowerAsync(vm, VmPowerAction.Save,     "Saving",   "VM_Saving");
    [RelayCommand] public Task PauseVmAsync(VirtualMachine vm)   => PowerAsync(vm, VmPowerAction.Pause,    "Pausing",  "VM_Pausing");
    [RelayCommand] public Task ResumeVmAsync(VirtualMachine vm)  => PowerAsync(vm, VmPowerAction.Resume,   "Resuming", "VM_Resuming");
    [RelayCommand] public Task ResetVmAsync(VirtualMachine vm)   => PowerAsync(vm, VmPowerAction.Reset,    null,       "VM_Resetting");
    [RelayCommand] public Task RestartVmAsync(VirtualMachine vm) => PowerAsync(vm, VmPowerAction.Restart,  null,       "VM_Restarting");

    private Task PowerAsync(VirtualMachine vm, VmPowerAction action, string? optimisticState, string statusKey)
        => RunVmActionAsync(vm, optimisticState, T(statusKey, vm.Name), () => _hvService.PowerAsync(vm.Id, action));

    [RelayCommand]
    public async Task RemoveVmAsync(VirtualMachine vm)
    {
        var plan = await TryDeletePlanAsync(vm);
        var content = T("VM_DeleteConfirmText", vm.Name) + FilesText(plan is null ? [] : [plan]);
        var (confirmed, withFiles) = await _dialogs.ConfirmWithOptionAsync(T("VM_DeleteTitle"), content, T("VM_DeleteConfirm"),
            plan?.Files.Count > 0 ? T("VM_DeleteWithDisks") : null, true);
        if (confirmed)
            await RunVmActionAsync(vm, null, T("VM_Removing", vm.Name),
                () => _hvService.RemoveVMAsync(vm.Target, withFiles ? plan?.Files : null));
    }

    /// <summary>Disk plan of a delete; null when it cannot be computed (the VM is then deleted without its files).</summary>
    private async Task<VmDeletePlan?> TryDeletePlanAsync(VirtualMachine vm)
    {
        try { return await _hvService.GetDeletePlanAsync(vm.Target); }
        catch (Exception ex) { CrashLogger.Log($"Delete plan of {vm.Name}", ex); return null; }
    }

    /// <summary>Files listed in the delete confirmation (at most 12), plus the shared parents that are kept.</summary>
    private static string FilesText(IReadOnlyList<VmDeletePlan> plans)
    {
        var files = plans.SelectMany(p => p.Files).ToList();
        var kept  = plans.SelectMany(p => p.KeptParents).Distinct().ToList();
        var text = "";
        if (files.Count > 0)
            text += "\n\n" + T("VM_DeleteFiles", files.Count) + "\n" +
                    string.Join("\n", files.Take(12).Select(f => "• " + Path.GetFileName(f))) + (files.Count > 12 ? "\n…" : "");
        if (kept.Count > 0)
            text += "\n\n" + T("VM_DeleteKept", string.Join(", ", kept.Select(Path.GetFileName)));
        return text;
    }

    [RelayCommand]
    private void ConnectVm(VirtualMachine vm)
    {
        try   { _hvService.ConnectToVMConsole(vm.Target); }
        catch (Exception ex) { ShowActionError(ex, T("VM_ErrConsole")); }
    }

    /// <summary>
    /// Runs one action per VM at a time: shows the transitional state immediately,
    /// then refreshes the list once the action completes.
    /// </summary>
    private async Task RunVmActionAsync(VirtualMachine vm, string? optimisticState, string status, Func<Task> action,
                                        bool refresh = true)
    {
        if (vm.IsBusy) return;
        if (refresh) ClearActionError();   // bulk actions clear it once, before the first VM
        vm.IsBusy = true;
        var previousState = vm.State;
        if (optimisticState is not null) vm.State = optimisticState;
        Status = status;
        try
        {
            await action();
            Status = T("VM_ActionOk", vm.Name);
        }
        catch (Exception ex)
        {
            vm.State = previousState;
            ShowActionError(ex);
        }
        finally { vm.IsBusy = false; }
        if (refresh) await RefreshAsync(silent: true);
    }

    // ─── Bulk actions on the selection ──────────────────────────────────────

    [RelayCommand] private Task StartSelectedAsync()   => BulkPowerAsync(VmPowerAction.Start,    "Starting", v => v.CanStart);
    [RelayCommand] private Task StopSelectedAsync()    => BulkPowerAsync(VmPowerAction.Shutdown, "Stopping", v => v.CanStop);
    [RelayCommand] private Task TurnOffSelectedAsync() => BulkPowerAsync(VmPowerAction.TurnOff,  "Stopping", v => v.CanTurnOff);

    /// <summary>Same action on every selected VM where it applies, in parallel (one action per VM at a time).</summary>
    private async Task BulkPowerAsync(VmPowerAction action, string optimisticState, Func<VirtualMachine, bool> applies)
    {
        var targets = _selection.Where(applies).ToList();
        if (targets.Count == 0) return;
        ClearActionError();
        await Task.WhenAll(targets.Select(v => RunVmActionAsync(v, optimisticState, T("VM_BulkAction", targets.Count),
            () => _hvService.PowerAsync(v.Id, action), refresh: false)));
        await RefreshAsync(silent: true);
    }

    [RelayCommand]
    private async Task RemoveSelectedAsync()
    {
        var targets = _selection.Where(v => v.CanRemove).ToList();
        if (targets.Count == 0) { Status = T("VM_BulkNothingToDelete"); return; }
        var plans = new Dictionary<VirtualMachine, VmDeletePlan?>();
        foreach (var v in targets) plans[v] = await TryDeletePlanAsync(v);
        var known = plans.Values.OfType<VmDeletePlan>().ToList();
        var content = T("VM_BulkDeleteText", targets.Count, string.Join(", ", targets.Select(v => v.Name))) + FilesText(known);
        var (confirmed, withFiles) = await _dialogs.ConfirmWithOptionAsync(T("VM_DeleteTitle"), content, T("VM_DeleteConfirm"),
            known.Any(p => p.Files.Count > 0) ? T("VM_DeleteWithDisks") : null, true);
        if (!confirmed) return;
        ClearActionError();
        foreach (var v in targets)
            await RunVmActionAsync(v, null, T("VM_Removing", v.Name),
                () => _hvService.RemoveVMAsync(v.Target, withFiles ? plans[v]?.Files : null), refresh: false);
        await RefreshAsync(silent: true);
    }

    // ─── Lab operations on the selection ────────────────────────────────────

    /// <summary>
    /// One checkpoint of the same name on every selected VM. The running ones are paused first and resumed after,
    /// so the whole lab is captured at the same moment (a DC and its members stay consistent).
    /// </summary>
    [RelayCommand]
    private async Task CheckpointSelectedAsync()
    {
        var targets = _selection.ToList();
        if (targets.Count == 0) return;
        var name = await _dialogs.PromptAsync(T("VM_LabCheckpointTitle"), T("VM_LabCheckpointName"),
                                              $"{CommonPrefix(targets)} {DateTime.Now:yyyy-MM-dd HH-mm}");
        if (string.IsNullOrWhiteSpace(name)) return;
        name = name.Trim();
        ClearActionError();
        Status = T("VM_LabCheckpointing", targets.Count);
        var paused = new List<VirtualMachine>();
        var errors = new List<string>();
        try
        {
            foreach (var v in targets.Where(v => v.IsRunning))
            {
                try { await _hvService.PowerAsync(v.Id, VmPowerAction.Pause); paused.Add(v); }
                catch (Exception ex) { errors.Add($"{v.Name}: {ex.Message}"); }
            }
            foreach (var v in targets)
            {
                try { await _hvService.CreateCheckpointAsync(v.Target, name); }
                catch (Exception ex) { errors.Add($"{v.Name}: {ex.Message}"); }
            }
        }
        finally
        {
            foreach (var v in paused)
            {
                try { await _hvService.PowerAsync(v.Id, VmPowerAction.Resume); }
                catch (Exception ex) { errors.Add($"{v.Name}: {ex.Message}"); }
            }
        }
        Status = errors.Count == 0 ? T("VM_LabCheckpointDone", name, targets.Count) : T("St_Ready");
        if (errors.Count > 0) ShowActionError(string.Join(Environment.NewLine, errors));
        await RefreshAsync(silent: true);
    }

    /// <summary>
    /// Takes the whole selection back to one checkpoint that every VM has (the same name, as
    /// <see cref="CheckpointSelectedAsync"/> gives it). Every VM is off before the first one goes back: a domain
    /// controller and its members never run at two different dates. They are started again by name, if asked.
    /// </summary>
    [RelayCommand]
    private async Task RestoreSelectedAsync()
    {
        var targets = _selection.OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase).ToList();
        if (targets.Count == 0) return;
        ClearActionError();
        var rows = new List<List<CheckpointRow>>();
        try { foreach (var v in targets) rows.Add((await _hvService.GetCheckpointsAsync(v.Id)).Where(c => !c.IsNow).ToList()); }
        catch (Exception ex) { ShowActionError(ex); return; }

        var common = CommonCheckpoints(rows);
        if (common.Count == 0)
        {
            var without = targets.Where((_, i) => rows[i].Count == 0).Select(v => v.Name).ToList();
            ShowActionError(without.Count > 0 ? T("VM_LabRestoreWithout", string.Join(", ", without)) : T("VM_LabRestoreNone", targets.Count));
            return;
        }
        var answer = await _dialogs.PickAsync(T("VM_LabRestoreTitle"),
            T("VM_LabRestoreText", targets.Count, string.Join(", ", targets.Select(v => v.Name))), T("VM_LabRestoreLabel"),
            common.Select(c => $"{c[0].Name}  ·  {c[0].CreatedDisplay}").ToList(),
            T("VM_LabRestoreConfirm"), T("VM_LabRestoreStart"), targets.Any(v => v.IsRunning));
        if (answer is not { } pick) return;

        var chosen = common[pick.Index];
        var errors = new List<string>();
        var started = false;
        foreach (var v in targets) v.IsBusy = true;
        try
        {
            Status = T("VM_LabRestoring", chosen[0].Name, targets.Count);
            // A VM that stays on would keep its date: nothing goes back until all are off
            foreach (var v in targets.Where(v => v.State is not ("Off" or "Saved")))
            {
                try { await _hvService.PowerAsync(v.Id, VmPowerAction.TurnOff); }
                catch (Exception ex) { errors.Add($"{v.Name}: {ex.Message}"); }
            }
            started = errors.Count == 0;
            for (var i = 0; started && i < targets.Count; i++)
            {
                try { await _hvService.ApplyCheckpointAsync(targets[i].Target, chosen[i].Id, restart: false); }
                catch (Exception ex) { errors.Add($"{targets[i].Name}: {ex.Message}"); }
            }
        }
        finally { foreach (var v in targets) v.IsBusy = false; }

        if (errors.Count > 0)
            ShowActionError(string.Join(Environment.NewLine, errors.Append(T(started ? "VM_LabRestorePartial" : "VM_LabRestoreNotStarted"))));
        else if (pick.Option) await StartInSequenceAsync(targets);
        await RefreshAsync(silent: true);
        Status = errors.Count == 0 ? T("VM_LabRestored", targets.Count, chosen[0].Name) : T("St_Ready");
    }

    /// <summary>
    /// The checkpoint names that every VM has, the newest first; each entry holds the checkpoint of each VM, in the
    /// order of <paramref name="vms"/> (the newest one when a VM has several of that name).
    /// </summary>
    internal static List<List<CheckpointRow>> CommonCheckpoints(IReadOnlyList<List<CheckpointRow>> vms)
        => vms.Count == 0 ? [] : vms[0].Select(c => c.Name).Distinct()
            .Select(name => vms.Select(rows => rows.Where(c => c.Name == name).MaxBy(c => c.Created ?? DateTime.MinValue)).OfType<CheckpointRow>().ToList())
            .Where(found => found.Count == vms.Count)
            .OrderByDescending(found => found[0].Created ?? DateTime.MinValue)
            .ToList();

    /// <summary>How long a VM of a sequence may take to report its heartbeat before the next one starts anyway.</summary>
    internal TimeSpan SequenceHeartbeatTimeout { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Starts the selected VMs one after the other, by name (01-DC, 02-SRV…), each waiting for the previous one to
    /// report its heartbeat: the domain controller is up before its members boot.
    /// </summary>
    [RelayCommand]
    private async Task StartSelectedInSequenceAsync()
    {
        var targets = _selection.Where(v => v.CanStart).OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase).ToList();
        if (targets.Count == 0) return;
        ClearActionError();
        await StartInSequenceAsync(targets);
        if (!HasError) Status = T("VM_SeqDone", targets.Count);
        await RefreshAsync(silent: true);
    }

    /// <summary>Starts <paramref name="targets"/> in this order; the first failure is shown and stops the sequence.</summary>
    private async Task StartInSequenceAsync(IReadOnlyList<VirtualMachine> targets)
    {
        for (var i = 0; i < targets.Count; i++)
        {
            var v = targets[i];
            Status = T("VM_SeqStarting", i + 1, targets.Count, v.Name);
            try { await _hvService.PowerAsync(v.Id, VmPowerAction.Start); }
            catch (Exception ex) { ShowActionError(ex, v.Name + ":"); break; }
            if (i < targets.Count - 1) await WaitForHeartbeatAsync(v.Id, SequenceHeartbeatTimeout);
        }
    }

    private async Task WaitForHeartbeatAsync(string vmId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if ((await _hvService.GetVirtualMachinesAsync()).FirstOrDefault(x => x.Id == vmId)?.Heartbeat == "OK") return;
            }
            catch (Exception) { /* a missed read: try again */ }
            await Task.Delay(TimeSpan.FromSeconds(3));
        }
    }

    [RelayCommand]
    private async Task GroupSelectedAsync()
    {
        if (_selection.Count == 0) return;
        var suggested = LabNameOf(_selection);
        var name = await _dialogs.PromptAsync(T("VM_GroupTitle"), T("VM_GroupName"), suggested);
        if (name is null) return;
        await RunAsync(T("VM_Grouping", name), () => _hvService.AddToGroupAsync(name, _selection.Select(v => v.Target).ToList()));
    }

    [RelayCommand]
    private Task TagSelectedAsync() => EditTagsAsync(_selection);

    /// <summary>
    /// Edits the tags of <paramref name="vms"/>. The prompt shows the tags they all share: a tag added there goes to
    /// every VM, a tag removed leaves every VM, and the tags that only some VMs have stay as they are.
    /// </summary>
    public async Task EditTagsAsync(IReadOnlyList<VirtualMachine> vms)
    {
        if (vms.Count == 0) return;
        var common = vms.Skip(1).Aggregate(vms[0].Tags.AsEnumerable(),
                                           (shared, v) => shared.Intersect(v.Tags, StringComparer.OrdinalIgnoreCase)).ToList();
        var subject = vms.Count == 1 ? vms[0].Name : T("VM_SelectionCount", vms.Count);
        var answer = await _dialogs.PromptAsync(T("VM_TagsTitle", subject), T("VM_TagsLabel"), string.Join(", ", common),
                                                allowEmpty: true);
        if (answer is null) return;
        var wanted = VmNotes.ParseTags(answer);
        await RunAsync(T("VM_Tagging", vms.Count), async () =>
        {
            foreach (var v in vms)
            {
                var tags = v.Tags.Where(t => !common.Contains(t, StringComparer.OrdinalIgnoreCase)).Concat(wanted)
                                 .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (tags.Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(v.Tags.Order(StringComparer.OrdinalIgnoreCase),
                                                                               StringComparer.OrdinalIgnoreCase)) continue;
                await _hvService.SetNotesAsync(v.Target, VmNotes.WithTags(v.Notes, tags));
            }
        });
    }

    [RelayCommand]
    private Task UngroupSelectedAsync()
        => _selection.Count == 0 ? Task.CompletedTask
         : RunAsync(T("VM_Ungrouping"), () => _hvService.RemoveFromGroupsAsync(_selection.Select(v => v.Target).ToList()));

    /// <summary>"SRV-01", "SRV-02" → "SRV": the bulk-creation prefix, as a group name suggestion.</summary>
    internal static string CommonPrefix(IReadOnlyList<VirtualMachine> vms)
    {
        if (vms.Count == 0) return "";
        var prefix = vms[0].Name;
        foreach (var v in vms.Skip(1))
            while (!v.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) prefix = prefix[..^1];
        return prefix.TrimEnd('-', '_', ' ', '0', '1', '2', '3', '4', '5', '6', '7', '8', '9') is { Length: > 0 } p ? p : vms[0].Name;
    }

    /// <summary>Non-VM action (group…): status, error banner, then a silent refresh.</summary>
    private async Task RunAsync(string status, Func<Task> action)
    {
        ClearActionError();
        Status = status;
        try { await action(); Status = T("St_Ready"); }
        catch (Exception ex) { ShowActionError(ex); }
        await RefreshAsync(silent: true);
    }
}
