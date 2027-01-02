using System.Text.Json;
using HVLab.Models;
using static HVLab.Services.LocalizationService;

namespace HVLab.Services;

/// <summary>
/// A lab carried to another PC: one folder with its VMs (configuration, disks, checkpoints), each base once, and this
/// file, which says which network the VMs need. The import page of the other PC imports the VMs and creates the network. The file is
/// written last: a folder without it is not complete.
/// </summary>
public sealed class LabPackage
{
    public const string FileName = "hvlab-lab.json", BasesFolder = "Bases";

    public string Name { get; set; } = "";
    public List<PackageSwitch> Switches { get; set; } = [];
    public List<string> Vms { get; set; } = [];
    public List<string> Bases { get; set; } = [];

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true, WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>The carried labs under <paramref name="folder"/>, by the path of their file; an unreadable one is left out.</summary>
    public static List<(string File, LabPackage Lab)> FindIn(string folder)
    {
        var found = new List<(string, LabPackage)>();
        foreach (var file in VmRelinkService.FindByName(FileName, folder))
            try
            {
                if (JsonSerializer.Deserialize<LabPackage>(File.ReadAllText(file), Json) is { } lab) found.Add((file, lab));
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { CrashLogger.Log(file, ex); }
        return found;
    }
}

/// <summary>A switch of a carried lab, with its NAT when HV-LAB (or the user) gave it one.</summary>
public sealed class PackageSwitch
{
    public string Name { get; set; } = "";
    /// <summary>Internal, Private or External (the last one depends on a network card of the PC: it is not created).</summary>
    public string Type { get; set; } = "Internal";
    public string? NatName { get; set; }
    public string? Gateway { get; set; }
    public int PrefixLength { get; set; } = 24;
    /// <summary>The ports of the PC redirected into this NAT.</summary>
    public List<PackageForward> Forwards { get; set; } = [];
}

/// <summary>A TCP port of the PC that leads to a VM of the lab.</summary>
/// <param name="Firewall">The other PCs are let in: a rule of the Windows Firewall for that port.</param>
public sealed record PackageForward(int Port, string Address, int TargetPort, bool Firewall);

/// <summary>One file to copy; <paramref name="Target"/> is relative to the folder of the lab.</summary>
/// <param name="Owned">A disk of a VM of the lab: nothing may write to it during the copy (a base has other readers).</param>
public sealed record PackageFile(string Source, string Target, long Bytes, bool Owned);

public sealed record LabPackagePlan(LabPackage Lab, IReadOnlyList<PackageFile> Files, IReadOnlyList<string> Warnings)
{
    public long Bytes => Files.Sum(f => f.Bytes);
}

/// <summary>Writes a lab to a folder, and creates its network on the other PC (import page, or HVLab-Relink-Cli).</summary>
public sealed class LabPackageService(IPowerShellRunner ps, IHyperVService hv, INatService nat, IPortForwardService ports)
{
    // ─── HV-LAB: to a folder ──────────────────────────────────────────────────

    /// <summary>
    /// The files of <paramref name="vms"/>, and what the other PC needs to know. Nothing is written. Fails when a file
    /// is missing, or when a VM cannot be carried (physical disk, two disks of the same name).
    /// </summary>
    public async Task<LabPackagePlan> PlanAsync(string name, IReadOnlyList<VirtualMachine> vms)
    {
        var script = $$"""
            Import-Module Hyper-V -ErrorAction Stop
            $out = foreach ($id in @({{string.Join(", ", vms.Select(v => $"'{PowerShellRunner.Esc(v.Id)}'"))}})) {
                $vm     = Get-VM -Id $id -ErrorAction Stop
                $snaps  = @(Get-VMSnapshot -VM $vm)
                $disks  = @(@(Get-VMHardDiskDrive -VM $vm) + @($snaps | Get-VMHardDiskDrive) | Where-Object Path | ForEach-Object Path | Select-Object -Unique)
                $seen   = @{}
                $chain  = foreach ($disk in $disks) {
                    $p = $disk
                    while ($p -and -not $seen.ContainsKey($p.ToLowerInvariant())) {
                        $seen[$p.ToLowerInvariant()] = $true
                        $p
                        $p = "$((Get-VHD -Path $p -ErrorAction SilentlyContinue).ParentPath)"
                    }
                }
                [PSCustomObject]@{
                    Id = "$($vm.Id)"; Name = $vm.Name; State = "$($vm.State)"
                    Config = $vm.ConfigurationLocation; SnapshotConfig = $vm.SnapshotFileLocation
                    Snapshots = @($snaps | ForEach-Object { "$($_.Id)" }); Disks = @($disks); Chain = @($chain)
                    Switches = @(Get-VMNetworkAdapter -VM $vm | Where-Object SwitchName | ForEach-Object SwitchName | Select-Object -Unique)
                    Tpm = [bool](Get-VMSecurity -VM $vm -ErrorAction SilentlyContinue).TpmEnabled
                }
            }
            ConvertTo-Json -InputObject @($out) -Depth 4 -Compress
            """;
        var found = JsonSerializer.Deserialize<List<VmFiles>>(HyperVService.ExtractJson(await ps.RunAsync(script, timeout: TimeSpan.FromMinutes(5)))) ?? [];
        if (found.Where(v => v.State != "Off").Select(v => v.Name).ToList() is { Count: > 0 } on)
            throw new InvalidOperationException(T("PKG_ErrOn", string.Join(", ", on)));

        var files   = new Dictionary<string, PackageFile>(StringComparer.OrdinalIgnoreCase);
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { LabPackage.BasesFolder };
        foreach (var vm in found)
        {
            var folder = SafeName(vm.Name);
            if (!folders.Add(folder)) folders.Add(folder = $"{folder}-{vm.Id[..8]}");   // Hyper-V allows namesakes
            if (!AddConfiguration(files, Path.Combine(vm.Config, "Virtual Machines"), vm.Id, Path.Combine(folder, "Virtual Machines")))
                throw new FileNotFoundException(T("PKG_ErrConfig", vm.Name, vm.Config));
            foreach (var snapshot in vm.Snapshots)
                if (!AddConfiguration(files, Path.Combine(vm.SnapshotConfig, "Snapshots"), snapshot, Path.Combine(folder, "Snapshots")))
                    throw new FileNotFoundException(T("PKG_ErrConfig", vm.Name, vm.SnapshotConfig));
            foreach (var disk in vm.Disks) AddDisk(files, vm.Name, disk, Path.Combine(folder, "Virtual Hard Disks"), owned: true);
        }
        // What is left of the chains is shared: each base once
        var own = files.Count;
        foreach (var vm in found)
            foreach (var disk in vm.Chain) AddDisk(files, vm.Name, disk, LabPackage.BasesFolder, owned: false);

        var lab = new LabPackage
        {
            Name = name, Vms = found.Select(v => v.Name).ToList(),
            Bases = files.Values.Skip(own).Select(f => Path.GetFileName(f.Target)).ToList(),
            Switches = await SwitchesAsync(found.SelectMany(v => v.Switches).Distinct(StringComparer.OrdinalIgnoreCase)),
        };
        var left = await AddForwardsAsync(lab, vms);
        var warnings = new List<string>();
        if (left.Count > 0) warnings.Add(T("PKG_WarnForwards", string.Join(", ", left.Select(f => $"{f.ListenPort} → {f.TargetAddress}:{f.TargetPort}"))));
        if (found.Where(v => v.Tpm).Select(v => v.Name).ToList() is { Count: > 0 } tpm) warnings.Add(T("PKG_WarnTpm", string.Join(", ", tpm)));
        if (lab.Switches.Where(s => s.Type == "External").Select(s => s.Name).ToList() is { Count: > 0 } external)
            warnings.Add(T("PKG_WarnExternal", string.Join(", ", external)));
        return new(lab, files.Values.ToList(), warnings);
    }

    /// <summary>What the script says of a VM (the property names are the ones of its JSON).</summary>
    private sealed class VmFiles
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string State { get; set; } = "";
        public string Config { get; set; } = "";
        public string SnapshotConfig { get; set; } = "";
        public List<string> Snapshots { get; set; } = [];
        public List<string> Disks { get; set; } = [];
        public List<string> Chain { get; set; } = [];
        public List<string> Switches { get; set; } = [];
        public bool Tpm { get; set; }
    }

    private static string SafeName(string name)
        => string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '-' : c)).TrimEnd('.', ' ') is { Length: > 0 } safe ? safe : "VM";

    /// <summary>The files of a configuration (id.vmcx, .vmrs, .vmgs) and its folder of that name, if any; false without a .vmcx.</summary>
    private static bool AddConfiguration(Dictionary<string, PackageFile> files, string source, string id, string target)
    {
        if (!Directory.Exists(source)) return false;
        var found = Directory.GetFiles(source, id + ".*").ToList();
        if (!found.Any(f => Path.GetExtension(f).Equals(".vmcx", StringComparison.OrdinalIgnoreCase))) return false;
        if (Path.Combine(source, id) is var folder && Directory.Exists(folder))
            found.AddRange(Directory.GetFiles(folder, "*", SearchOption.AllDirectories));
        foreach (var file in found)
            files[file] = new(file, Path.Combine(target, Path.GetRelativePath(source, file)), new FileInfo(file).Length, Owned: false);
        return true;
    }

    private static void AddDisk(Dictionary<string, PackageFile> files, string vm, string disk, string folder, bool owned)
    {
        if (files.ContainsKey(disk)) return;
        if (!VmRelinkService.DiskExtensions.Contains(Path.GetExtension(disk), StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException(T("PKG_ErrDisk", vm, disk));
        if (!File.Exists(disk)) throw new FileNotFoundException(T("PKG_ErrDiskMissing", vm, disk));
        var target = Path.Combine(folder, Path.GetFileName(disk));
        // The import finds the disks by their name: two of the same name in one folder could not be told apart
        if (files.Values.FirstOrDefault(f => f.Target.Equals(target, StringComparison.OrdinalIgnoreCase)) is { } twin)
            throw new InvalidOperationException(T("PKG_ErrSameName", vm, twin.Source, disk));
        files[disk] = new(disk, target, new FileInfo(disk).Length, owned);
    }

    /// <summary>The switches of the VMs, but the Default Switch of Windows, which every PC has.</summary>
    private async Task<List<PackageSwitch>> SwitchesAsync(IEnumerable<string> names)
    {
        var wanted = names.ToList();
        var nats   = await nat.GetNatNetworksAsync();
        var hosts  = await hv.GetHostAddressesAsync();
        return (await hv.GetVirtualSwitchesAsync()).Where(s => !s.IsDefaultSwitch && wanted.Contains(s.Name, StringComparer.OrdinalIgnoreCase)).Select(s =>
        {
            var network = nats.FirstOrDefault(n => n.SwitchName.Equals(s.Name, StringComparison.OrdinalIgnoreCase));
            var gateway = network is null ? null : hosts.GetValueOrDefault(NatService.HostCard(s.Name));
            return new PackageSwitch
            {
                Name = s.Name, Type = s.SwitchType, Gateway = gateway, NatName = gateway is null ? null : network!.Name,
                PrefixLength = int.TryParse(network?.InternalIPInterfaceAddressPrefix.Split('/').LastOrDefault(), out var p) ? p : 24,
            };
        }).ToList();
    }

    /// <summary>
    /// Gives each NAT of the lab the redirections of this PC that lead into it, but the ones of a VM that stays here.
    /// Returns those of the lab that cannot be created again elsewhere: outside a NAT of the lab, or on one address of
    /// this PC only (on the other PC, it would listen on all of them).
    /// </summary>
    private async Task<List<PortForward>> AddForwardsAsync(LabPackage lab, IReadOnlyList<VirtualMachine> carried)
    {
        var left = new List<PortForward>();
        var all  = await ports.GetAllAsync();
        if (all.Count == 0) return left;
        // A VM that is off has no address but the one of its notes
        static uint? AddressOf(VirtualMachine vm) => InputValidator.ParseIpv4(vm.HasIp ? vm.IpAddress : vm.Credentials.IpAddress.Trim());
        var ids    = carried.Select(v => v.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var mine   = carried.Select(AddressOf).OfType<uint>().ToHashSet();
        var others = (await hv.GetVirtualMachinesAsync()).Where(v => !ids.Contains(v.Id)).Select(AddressOf).OfType<uint>().ToHashSet();
        foreach (var f in all)
        {
            if (InputValidator.ParseIpv4(f.TargetAddress) is not { } target || others.Contains(target) && !mine.Contains(target)) continue;
            var network = lab.Switches.FirstOrDefault(s => NatOf(s) is { } n && IsIn(n, f.TargetAddress));
            if (network is not null && f.ListensEverywhere)
                network.Forwards.Add(new(f.ListenPort, InputValidator.FormatIpv4(target), f.TargetPort, await ports.IsOpenAsync(f.ListenPort)));
            else if (network is not null || mine.Contains(target)) left.Add(f);
        }
        return left;
    }

    private static bool IsIn(LabNat n, string? address)
        => InputValidator.ParseIpv4(address) is { } ip
           && NatService.NetworkPrefix(InputValidator.FormatIpv4(ip), n.PrefixLength) == NatService.NetworkPrefix(n.Gateway, n.PrefixLength);

    /// <summary>
    /// Copies the files of <paramref name="plan"/> to a new folder named after the lab, under
    /// <paramref name="destination"/>; returns its path. The disks of the VMs are held until the end, so none of them
    /// starts meanwhile. Nothing of the lab changes; a copy that fails or is cancelled leaves nothing behind.
    /// </summary>
    public async Task<string> ExportAsync(LabPackagePlan plan, string destination, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        CheckSpace(plan, destination);
        var root = FreeFolder(destination, SafeName(plan.Lab.Name));
        var held = new List<FileStream>();
        try
        {
            foreach (var f in plan.Files.Where(f => f.Owned))
                held.Add(new FileStream(f.Source, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan));
            Directory.CreateDirectory(root);
            long done = 0;
            var shown = -1;
            foreach (var f in plan.Files)
            {
                var source = held.FirstOrDefault(h => h.Name.Equals(f.Source, StringComparison.OrdinalIgnoreCase));
                await CopyAsync(f, source, Path.Combine(root, f.Target), bytes =>
                {
                    done += bytes;
                    var percent = plan.Bytes == 0 ? 100 : (int)(done * 100 / plan.Bytes);
                    if (percent == shown) return;
                    shown = percent;
                    progress?.Report(T("PKG_Copying", percent, Size(plan.Bytes), Path.GetFileName(f.Source)));
                }, ct);
            }
            await File.WriteAllTextAsync(Path.Combine(root, LabPackage.FileName), plan.Lab.ToJson(), ct);
            return root;
        }
        catch
        {
            // Only this folder, which did not exist before
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { CrashLogger.Log(root, ex); }
            throw;
        }
        finally { foreach (var h in held) h.Dispose(); }
    }

    /// <summary>1536 MB → "1.5 GB", in the number format of the language.</summary>
    public static string Size(long bytes) => T("PKG_Size", Math.Round(bytes / 1024d / 1024 / 1024, 1));

    private static async Task CopyAsync(PackageFile file, FileStream? held, string target, Action<int> copied, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var source = held ?? new FileStream(file.Source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096,
                                            FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            // The room is taken first: a full drive says so at once, not at the end
            await using var output = new FileStream(target, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, BufferSize = 0,
                Options = FileOptions.Asynchronous, PreallocationSize = source.Length,
            });
            var buffer = new byte[4 * 1024 * 1024];
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
                copied(read);
            }
            output.Flush(flushToDisk: true);   // the drive may be unplugged right after
        }
        finally { if (held is null) await source.DisposeAsync(); }
    }

    private static void CheckSpace(LabPackagePlan plan, string destination)
    {
        if (!Directory.Exists(destination)) throw new DirectoryNotFoundException(T("RLK_ErrFolderMissing", destination));
        if (Path.GetPathRoot(Path.GetFullPath(destination)) is not { Length: > 0 } root || root.StartsWith(@"\\", StringComparison.Ordinal)) return;
        var drive = new DriveInfo(root);
        if (drive.AvailableFreeSpace < plan.Bytes) throw new IOException(T("PKG_ErrSpace", root, Size(plan.Bytes), Size(drive.AvailableFreeSpace)));
        if (drive.DriveFormat.StartsWith("FAT", StringComparison.OrdinalIgnoreCase) && plan.Files.Any(f => f.Bytes > uint.MaxValue))
            throw new IOException(T("PKG_ErrFat", root, drive.DriveFormat));
    }

    private static string FreeFolder(string destination, string name)
    {
        var folder = Path.Combine(destination, name);
        for (var i = 2; Path.Exists(folder); i++) folder = Path.Combine(destination, $"{name}-{i}");
        return folder;
    }

    // ─── Import: the network on the other PC ──────────────────────────────────

    /// <summary>
    /// The switches, NATs and port redirections of a carried lab against this host, with the actions of a lab plan
    /// (<see cref="LabBlueprintService.Create"/>, Exists, Warning, Missing). Nothing is created.
    /// </summary>
    public async Task<List<LabStep>> PlanNetworkAsync(LabPackage lab)
    {
        var steps = new List<LabStep>();
        var here  = await hv.GetVirtualSwitchesAsync();
        foreach (var s in lab.Switches.Where(s => !string.IsNullOrWhiteSpace(s.Name)))
        {
            var existing = here.FirstOrDefault(h => h.Name.Equals(s.Name, StringComparison.OrdinalIgnoreCase));
            steps.Add(existing is not null ? new("switch", s.Name, LabBlueprintService.Exists, "")
                    : s.Type == "External"  ? new("switch", s.Name, LabBlueprintService.Warning, T("PKG_External"))
                    :                         new("switch", s.Name, LabBlueprintService.Create, T(s.Type == "Private" ? "PKG_Private" : "LAB_InternalSwitch")));
            if (s.Gateway is null || s.Type != "Internal") continue;
            if (NatOf(s) is not { } n)
            {
                steps.Add(new("nat", NatNameOf(s), LabBlueprintService.Missing, T("SW_ErrInvalidGateway")));
                continue;
            }
            var step = await LabBlueprintService.PlanNatAsync(hv, nat, s.Name, NatNameOf(s), n, existing);
            if (step is not null) steps.Add(step);
            if (step?.Action == LabBlueprintService.Missing) continue;
            foreach (var f in ForwardsOf(s)) steps.Add(await PlanForwardAsync(f, n, step is { Action: LabBlueprintService.Create or LabBlueprintService.Exists }));
        }
        return steps;
    }

    private const string ForwardKind = "forward";

    /// <summary>
    /// The line of one redirection. Never "missing": a port already taken here must not keep the VMs out. The file could
    /// have been edited by anyone: a redirection that leaves the NAT of the lab is refused.
    /// </summary>
    private async Task<LabStep> PlanForwardAsync(PackageForward f, LabNat n, bool natHere)
    {
        var target = $"{f.Address}:{f.TargetPort}";
        LabStep Step(string action, string detail) => new(ForwardKind, $"{f.Port}", action, detail);
        if (f.Port is < 1 or > 65535 || f.TargetPort is < 1 or > 65535 || !IsIn(n, f.Address)) return Step(LabBlueprintService.Warning, T("PKG_ForwardInvalid", target));
        if ((await ports.GetAllAsync()).Any(x => x.ListenPort == f.Port && x.ListensEverywhere && x.TargetPort == f.TargetPort
                                                 && InputValidator.ParseIpv4(x.TargetAddress) == InputValidator.ParseIpv4(f.Address)))
            return Step(LabBlueprintService.Exists, target);
        if (!natHere) return Step(LabBlueprintService.Warning, T("PKG_ForwardNoNat", target));
        return await ports.WhyNotAsync(f.Port) is { } why
            ? Step(LabBlueprintService.Warning, why)
            : Step(LabBlueprintService.Create, T(f.Firewall ? "PKG_ForwardOpen" : "PKG_ForwardLocal", target));
    }

    private static IEnumerable<PackageForward> ForwardsOf(PackageSwitch s) => (s.Forwards ?? []).Where(f => f is not null);

    private static bool Creates(IReadOnlyList<LabStep> plan, PackageForward f)
        => plan.Any(p => p.Kind == ForwardKind && p.Name == $"{f.Port}" && p.Action == LabBlueprintService.Create);

    /// <summary>The ports that creating the network opens to the other PCs: said again before anything is created.</summary>
    public static IReadOnlyList<int> PortsToOpen(LabPackage lab, IReadOnlyList<LabStep> plan)
        => lab.Switches.SelectMany(ForwardsOf).Where(f => f.Firewall && Creates(plan, f)).Select(f => f.Port).Distinct().Order().ToList();

    /// <summary>
    /// Creates what <see cref="PlanNetworkAsync"/> says; refuses when a switch or a NAT cannot be created. Returns what
    /// went wrong with the redirections: the VMs work without them.
    /// </summary>
    public async Task<IReadOnlyList<string>> CreateNetworkAsync(LabPackage lab)
    {
        var problems = new List<string>();
        var plan = await PlanNetworkAsync(lab);
        if (plan.FirstOrDefault(s => s.Action == LabBlueprintService.Missing) is { } missing) throw new InvalidOperationException(missing.Detail);
        foreach (var s in lab.Switches)
        {
            if (plan.Any(p => p.Kind == "switch" && p.Name == s.Name && p.Action == LabBlueprintService.Create))
                await (s.Type == "Private" ? hv.CreatePrivateSwitchAsync(s.Name) : hv.CreateInternalSwitchAsync(s.Name));
            if (NatOf(s) is { } n && plan.Any(p => p.Kind == "nat" && p.Name == NatNameOf(s) && p.Action == LabBlueprintService.Create))
                await nat.CreateNatNetworkAsync(s.Name, NatNameOf(s), n.Gateway, n.PrefixLength);
            foreach (var f in ForwardsOf(s).Where(f => Creates(plan, f)))
                try { await ports.AddAsync(f.Port, f.Address, f.TargetPort, f.Firewall); }
                catch (Exception ex) { problems.Add(T("PKG_ForwardFailed", f.Port, ex.Message)); }
        }
        return problems;
    }

    private static string NatNameOf(PackageSwitch s) => s.NatName is { Length: > 0 } name ? name : $"{s.Name}-NAT";

    /// <summary>The NAT of the file, which anyone could have edited: null when its gateway is not an address.</summary>
    private static LabNat? NatOf(PackageSwitch s)
        => NatService.NormalizeGateway(s.Gateway, s.PrefixLength) is { } gateway ? new LabNat { Gateway = gateway, PrefixLength = s.PrefixLength } : null;
}
