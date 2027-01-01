using HVLab.Models;
using HVLab.Services;

namespace HVLab.Core.Tests;

/// <summary>Returns a canned output for every script and records what was run.</summary>
internal sealed class FakePowerShellRunner(Func<string, string> respond) : IPowerShellRunner
{
    public List<string> Scripts { get; } = [];

    public Task<string> RunAsync(string script, IProgress<string>? progress = null,
                                 TimeSpan? timeout = null, CancellationToken ct = default)
    {
        Scripts.Add(script);
        return Task.FromResult(respond(script));
    }
}

internal sealed class FakeDialogService(bool answer = true) : IDialogService
{
    public int Calls { get; private set; }
    public bool Answer { get; set; } = answer;
    /// <summary>Check box state returned by <see cref="ConfirmWithOptionAsync"/>; null keeps the default.</summary>
    public bool? Option { get; set; }
    public string? PromptAnswer { get; set; }
    public string LastContent { get; private set; } = "";
    public string? LastOptionLabel { get; private set; }

    public string? TextAnswer { get; set; }
    public string LastShownText { get; private set; } = "";
    public Task<string?> PromptTextAsync(string title, string label, string initialValue) => Task.FromResult(TextAnswer);
    public Task ShowTextAsync(string title, string text) { LastShownText = text; return Task.CompletedTask; }

    public Task<bool> ConfirmAsync(string title, string content, string primaryButtonText)
    {
        Calls++;
        LastContent = content;
        return Task.FromResult(Answer);
    }

    public Task<(bool Confirmed, bool Option)> ConfirmWithOptionAsync(string title, string content, string primaryButtonText,
                                                                     string? optionLabel, bool optionDefault)
    {
        Calls++;
        LastContent = content;
        LastOptionLabel = optionLabel;
        return Task.FromResult((Answer, optionLabel is not null && (Option ?? optionDefault)));
    }

    /// <summary>Items offered by the last <see cref="PickAsync"/>, and the one it picks (null: cancelled).</summary>
    public IReadOnlyList<string> LastItems { get; private set; } = [];
    public int? PickIndex { get; set; } = 0;
    public Task<(int Index, bool Option)?> PickAsync(string title, string content, string label, IReadOnlyList<string> items,
                                                     string primaryButtonText, string? optionLabel, bool optionDefault)
    {
        Calls++;
        LastContent = content;
        LastItems = items;
        LastOptionLabel = optionLabel;
        return Task.FromResult<(int, bool)?>(PickIndex is { } i ? (i, optionLabel is not null && (Option ?? optionDefault)) : null);
    }

    public string? LastPromptInitial { get; private set; }
    public Task<string?> PromptAsync(string title, string label, string initialValue, bool allowEmpty = false)
    {
        Calls++;
        LastPromptInitial = initialValue;
        return Task.FromResult(PromptAnswer);
    }

    /// <summary>Button returned by <see cref="ChooseAsync"/>.</summary>
    public DialogChoice Choice { get; set; }
    public string? LastPrimaryButton { get; private set; }
    public Uri? LastLink { get; private set; }
    public Task<DialogChoice> ChooseAsync(string title, string content, string? primaryButtonText, string? secondaryButtonText,
                                          string closeButtonText, string? linkText = null, Uri? link = null)
    {
        Calls++;
        LastContent = content;
        LastPrimaryButton = primaryButtonText;
        LastLink = link;
        return Task.FromResult(Choice);
    }
}

/// <summary>IHyperVService whose VM list can be changed between refreshes.</summary>
internal sealed class FakeHyperVService : IHyperVService
{
    public List<VirtualMachine> Vms { get; set; } = [];
    public Exception? Failure { get; set; }

    public Task<List<VirtualMachine>> GetVirtualMachinesAsync()
        => Failure is not null ? Task.FromException<List<VirtualMachine>>(Failure)
                               : Task.FromResult(Vms.Select(Clone).ToList());

    private static VirtualMachine Clone(VirtualMachine v) => new()
    {
        Id = v.Id, Name = v.Name, State = v.State, MemoryMB = v.MemoryMB, ProcessorCount = v.ProcessorCount,
        Uptime = v.Uptime, SwitchName = v.SwitchName, VlanInfo = v.VlanInfo, Generation = v.Generation,
        GroupName = v.GroupName, Notes = v.Notes, IpAddress = v.IpAddress, Heartbeat = v.Heartbeat,
    };

    /// <summary>Calls made by the view models, e.g. "power SRV-01 Start", "remove SRV-01 2 files".</summary>
    public List<string> Calls { get; } = [];
    public VmDeletePlan Plan { get; set; } = new(@"C:\VMs\X", [@"C:\VMs\X\Virtual Hard Disks\X.vhdx"], [@"C:\Bases\BASE_X.vhdx"]);
    public List<CheckpointRow> CheckpointRows { get; set; } = [];
    /// <summary>Checkpoints of one VM (by GUID), instead of <see cref="CheckpointRows"/>.</summary>
    public Dictionary<string, List<CheckpointRow>> CheckpointsOf { get; } = [];
    /// <summary>Applying a checkpoint to this VM fails, as Hyper-V would.</summary>
    public string? ApplyFailsFor { get; set; }
    public VmSettings Settings { get; set; } = new();

    public Task<HyperVEnvironment> GetEnvironmentStatusAsync() => Task.FromResult(HyperVEnvironment.Ok);
    public HostCapacity Capacity { get; set; } = new(32768, 16384, 16, [new DriveSpace("C:", 200, 1000)]);
    public Task<HostCapacity> GetHostCapacityAsync() => Task.FromResult(Capacity);
    public Task StartHyperVServiceAsync() => Task.CompletedTask;
    /// <summary>When set, power actions fail with it.</summary>
    public Exception? PowerError { get; set; }
    public Task PowerAsync(string vmId, VmPowerAction action)
    {
        Calls.Add($"power {vmId} {action}");
        return PowerError is null ? Task.CompletedTask : Task.FromException(PowerError);
    }
    public Task<VmDeletePlan> GetDeletePlanAsync(string name) => Task.FromResult(Plan);
    public Task RemoveVMAsync(string name, IReadOnlyList<string>? files = null)
    {
        Calls.Add($"remove {name} {files?.Count ?? 0} files");
        Vms.RemoveAll(v => v.Id == name || v.Name == name);   // the view models pass the GUID
        return Task.CompletedTask;
    }
    public void ConnectToVMConsole(string name) { }
    public Task<VmThumbnail?> GetThumbnailAsync(string vmId, int maxWidth, int maxHeight) => Task.FromResult<VmThumbnail?>(null);
    public Task TypeTextAsync(string vmId, string text, string language, bool pressEnter)
    { Calls.Add($"type {vmId} {text} {language} {pressEnter}"); return Task.CompletedTask; }
    public Task SendCtrlAltDelAsync(string vmId) { Calls.Add($"cad {vmId}"); return Task.CompletedTask; }
    public string GuestOutput { get; set; } = "";
    /// <summary>When set, answers PowerShell Direct calls from (account, script), or throws as a guest not ready yet.</summary>
    public Func<string, string, string>? Guest { get; set; }
    public Task<string> InvokeInGuestAsync(string vmId, string account, string password, string script,
                                           TimeSpan? timeout = null, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return Task.FromCanceled<string>(ct);
        Calls.Add($"guest {vmId} {account} {script}");
        try { return Task.FromResult(Guest?.Invoke(account, script) ?? GuestOutput); }
        catch (Exception ex) { return Task.FromException<string>(ex); }
    }
    public Task CopyToGuestAsync(string vmId, string sourcePath, string guestFolder)
    { Calls.Add($"copy {vmId} {sourcePath} {guestFolder}"); return Task.CompletedTask; }
    public bool EnhancedSessionHost { get; set; } = true;
    public Task<bool> GetEnhancedSessionHostAsync() => Task.FromResult(EnhancedSessionHost);
    public Task SetEnhancedSessionHostAsync(bool enabled)
    { Calls.Add($"enhanced {enabled}"); EnhancedSessionHost = enabled; return Task.CompletedTask; }
    public Task<List<CheckpointRow>> GetCheckpointsAsync(string vmId)
        => Task.FromResult((CheckpointsOf.GetValueOrDefault(vmId) ?? CheckpointRows).ToList());
    public Task CreateCheckpointAsync(string vmName, string checkpointName) { Calls.Add($"checkpoint {vmName} {checkpointName}"); return Task.CompletedTask; }
    public Task ApplyCheckpointAsync(string vmName, string checkpointId, bool restart = true)
    {
        Calls.Add($"apply {vmName} {checkpointId}{(restart ? " restart" : "")}");
        return vmName == ApplyFailsFor ? Task.FromException(new InvalidOperationException("apply failed")) : Task.CompletedTask;
    }
    public Task RemoveCheckpointAsync(string vmName, string checkpointId, bool withChildren)
    { Calls.Add($"remove-checkpoint {vmName} {checkpointId} {withChildren}"); return Task.CompletedTask; }
    public Task RenameCheckpointAsync(string vmName, string checkpointId, string newName)
    { Calls.Add($"rename-checkpoint {vmName} {checkpointId} {newName}"); return Task.CompletedTask; }
    public Task<VmSettings> GetVmSettingsAsync(string vmName) => Task.FromResult(Settings.Clone());
    public Task SetNotesAsync(string vmId, string notes)
    {
        var tags = VmNotes.ReadTags(notes);
        Calls.Add($"notes {vmId} {(tags.Count > 0 ? string.Join(",", tags) : "-")}");
        foreach (var v in Vms.Where(v => v.Id == vmId || v.Name == vmId)) v.Notes = notes;
        return Task.CompletedTask;
    }
    public Task SetVmSettingsAsync(string vmName, VmSettings before, VmSettings after)
    { Calls.Add($"settings {vmName} {string.Join(" | ", HyperVService.SettingsScript(before, after))}"); return Task.CompletedTask; }
    public Task AddToGroupAsync(string groupName, IReadOnlyList<string> vmNames)
    {
        Calls.Add($"group {groupName} {string.Join(",", vmNames)}");
        foreach (var v in Vms.Where(v => vmNames.Contains(v.Id) || vmNames.Contains(v.Name))) v.GroupName = groupName;
        return Task.CompletedTask;
    }
    public Task RemoveFromGroupsAsync(IReadOnlyList<string> vmNames) { Calls.Add($"ungroup {string.Join(",", vmNames)}"); return Task.CompletedTask; }

    public List<VirtualSwitch> Switches { get; set; } = [];
    public List<VmNetworkAdapter> VmAdapters { get; set; } = [];
    public Dictionary<string, string> HostAddresses { get; set; } = [];
    public List<NetworkAdapterInfo> PhysicalAdapters { get; set; } = [];
    public IcsStatus? Ics { get; set; }
    public Task<List<VmNetworkAdapter>> GetVmNetworkAdaptersAsync() => Task.FromResult(VmAdapters.ToList());
    public Task<Dictionary<string, string>> GetHostAddressesAsync() => Task.FromResult(new Dictionary<string, string>(HostAddresses));
    public Task ChangeSwitchTypeAsync(string name, string newType, string? netAdapter)
    { Calls.Add($"switch-type {name} {newType} {netAdapter}"); return Task.CompletedTask; }
    public Task<IcsStatus?> GetIcsStatusAsync() => Task.FromResult(Ics);
    public Task EnableIcsAsync(string publicAdapter, string switchName)
    { Calls.Add($"ics-on {publicAdapter} {switchName}"); Ics = new IcsStatus(publicAdapter, $"vEthernet ({switchName})"); return Task.CompletedTask; }
    public Task DisableIcsAsync() { Calls.Add("ics-off"); Ics = null; return Task.CompletedTask; }
    public Task<List<VirtualSwitch>> GetVirtualSwitchesAsync() => Task.FromResult(Switches.ToList());
    public Task CreateExternalSwitchAsync(string name, string netAdapter, int vlanId = 0) => Task.CompletedTask;
    public Task CreateInternalSwitchAsync(string name, int vlanId = 0) { Calls.Add($"internal-switch {name}"); return Task.CompletedTask; }
    public Task CreatePrivateSwitchAsync(string name) => Task.CompletedTask;
    public Task RemoveVSwitchAsync(string name) { Calls.Add($"remove-switch {name}"); return Task.CompletedTask; }
    public List<HostAdapter> HostCards { get; set; } = [];
    public Task<List<HostAdapter>> GetHostAdaptersAsync() => Task.FromResult(HostCards.ToList());
    public Task AddHostAdapterAsync(string switchIdOrName, string name, int vlanId, bool dhcp)
    { Calls.Add($"host-card-add {switchIdOrName} {name} {vlanId} {dhcp}"); return Task.CompletedTask; }
    public Task SetHostAdapterVlanAsync(string adapterId, int vlanId) { Calls.Add($"host-card-vlan {adapterId} {vlanId}"); return Task.CompletedTask; }
    public Task SetHostAdapterDhcpAsync(string adapterId, bool enabled) { Calls.Add($"host-card-dhcp {adapterId} {enabled}"); return Task.CompletedTask; }
    public Task RemoveHostAdapterAsync(string adapterId) { Calls.Add($"host-card-remove {adapterId}"); return Task.CompletedTask; }
    public Task<List<NetworkAdapterInfo>> GetNetworkAdaptersAsync() => Task.FromResult(PhysicalAdapters.ToList());
    /// <summary>Notes passed to each created VM, by VM name.</summary>
    public Dictionary<string, string?> CreatedNotes { get; } = [];
    public Dictionary<string, string?> CreatedAnswers { get; } = [];
    public Dictionary<string, string?> CreatedMacs { get; } = [];
    /// <summary>Secure Boot template and cloud-init seed of each differencing VM, by VM name.</summary>
    public Dictionary<string, (string Template, CloudInitSeed? Seed)> CreatedFirmware { get; } = [];
    /// <summary>Created VMs appear in the list (Off), as on a host.</summary>
    public bool AddCreatedVms { get; set; }
    /// <summary>Creating the differencing VM of this name fails, as Hyper-V would.</summary>
    public string? CreateFailsFor { get; set; }

    public Task CreateBlankVmAsync(string vmName, string switchName, long memoryMB, int cpuCount, int generation,
        string vmFolder, long diskSizeGB, bool secureBoot = true, bool pxeBoot = false, string? notes = null,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        CreatedNotes[vmName] = notes;
        return Task.CompletedTask;
    }

    public Task CreateVMWithDifferencingDiskAsync(string vmName, string parentVhdxPath, string switchName,
        long memoryMB, int cpuCount, int generation, string vmFolder, string? answerFileContent = null,
        bool secureBoot = true, bool pxeBoot = false, string? notes = null,
        string secureBootTemplate = BaseImageInfo.WindowsSecureBootTemplate, CloudInitSeed? cloudInit = null,
        IProgress<string>? progress = null, CancellationToken ct = default, string? staticMac = null)
    {
        if (vmName == CreateFailsFor) throw new InvalidOperationException($"create {vmName} failed");
        CreatedNotes[vmName] = notes;
        CreatedAnswers[vmName] = answerFileContent;
        CreatedMacs[vmName] = staticMac;
        CreatedFirmware[vmName] = (secureBootTemplate, cloudInit);
        Calls.Add($"create {vmName}");
        if (AddCreatedVms) Vms.Add(new VirtualMachine { Id = $"ID-{vmName}", Name = vmName, State = "Off", Notes = notes ?? "" });
        return Task.CompletedTask;
    }
}
