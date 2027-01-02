using System.IO.Enumeration;
using System.Text.Json;
using System.Text.Json.Serialization;
using HVLab.Models;
using static HVLab.Services.LocalizationService;

namespace HVLab.Services;

/// <summary>
/// A whole lab in one JSON file: its switch (and NAT), and its VMs with their base image, size, static IP, and
/// domain join. Deploying it creates only what is missing, then puts the VMs in a Hyper-V group named after the lab.
/// </summary>
public sealed class LabBlueprint
{
    public string Name { get; set; } = "";
    /// <summary>Switch of every VM: used when it exists, else created as an internal switch.</summary>
    public string Switch { get; set; } = "";
    /// <summary>NAT of the switch (gateway = the host's address on it), created when the switch has none.</summary>
    public LabNat? Nat { get; set; }
    /// <summary>Administrator (Windows) or user (Linux) password of every VM, also used to join the domain.</summary>
    public string Password { get; set; } = "";
    public string Language { get; set; } = "fr-FR";
    public string TimeZone { get; set; } = "Romance Standard Time";
    public LabDomain? Domain { get; set; }
    public List<LabVm> Vms { get; set; } = [];

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
        WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static LabBlueprint Parse(string json)
        => JsonSerializer.Deserialize<LabBlueprint>(json, Json) ?? throw new InvalidDataException(T("LAB_Empty"));

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>
    /// The first problem of the file, localized; null when it can be deployed. A draft may be saved without its
    /// password (<paramref name="requirePassword"/> false): only deploying needs it.
    /// </summary>
    public string? Validate(bool requirePassword = true)
    {
        if (string.IsNullOrWhiteSpace(Name)) return T("LAB_ErrName");
        if (string.IsNullOrWhiteSpace(Switch)) return T("LAB_ErrSwitch");
        if (Vms.Count == 0) return T("LAB_ErrNoVm");
        if (requirePassword && string.IsNullOrEmpty(Password)) return T("Val_PasswordEmpty");
        if (Nat is { } nat && NatService.NormalizeGateway(nat.Gateway, nat.PrefixLength) is null) return T("SW_ErrInvalidGateway");
        if (Domain is { } d && InputValidator.CheckDomainName(d.Name) is { } dn) return T(dn);
        foreach (var vm in Vms)
        {
            if (InputValidator.CheckVmName(vm.Name) is { } key) return $"{T(key)} ({vm.Name})";
            if (string.IsNullOrWhiteSpace(vm.Base)) return T("LAB_ErrBase", vm.Name);
            if (vm.Ip is { Length: > 0 } ip && InputValidator.ParseIpv4(ip) is null) return T("LAB_ErrIp", vm.Name);
            if (vm.Ip is { Length: > 0 } && Gateway is null) return T("LAB_ErrGateway", vm.Name);
            if (InputValidator.ParseDnsServers(vm.Dns) is null) return $"{T("Val_Dns")} ({vm.Name})";
            if (InputValidator.CheckLinuxCommands(vm.Commands) is { } cmd) return $"{T(cmd)} ({vm.Name})";
        }
        if (CheckAddresses() is { } address) return address;
        if (Vms.Count(v => v.DomainController) > 1) return T("LAB_ErrTwoDc");
        if (DomainController is { } dc)
        {
            if (Domain is null) return T("LAB_ErrDcNoDomain", dc.Name);
            if (dc.Ip is not { Length: > 0 }) return T("LAB_ErrDcIp", dc.Name);
            if (dc.Join) return T("LAB_ErrDcJoin", dc.Name);
            if (requirePassword && !IsComplex(Password)) return T("LAB_ErrDcPassword");
        }
        if (Domain is null && Vms.FirstOrDefault(v => v.Join) is { } member) return T("LAB_ErrJoinNoDomain", member.Name);
        var duplicate = Vms.GroupBy(v => v.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        return duplicate is null ? null : T("LAB_ErrDuplicate", duplicate.Key);
    }

    /// <summary>The static IPs against the lab network: inside it, not the gateway, each one used once.</summary>
    private string? CheckAddresses()
    {
        var used = new Dictionary<uint, string>();
        foreach (var vm in Vms)
        {
            if (vm.Ip is not { Length: > 0 } text || InputValidator.ParseIpv4(text) is not { } ip) continue;
            if (ip == InputValidator.ParseIpv4(Gateway)) return T("LAB_ErrIpGateway", vm.Name, text);
            if (InputValidator.CheckStaticIpPlan(text, PrefixLength, Gateway, 1) is not null)
                return T("LAB_ErrIpSubnet", vm.Name, text, NatService.NetworkPrefix(Gateway!, PrefixLength));
            if (!used.TryAdd(ip, vm.Name)) return T("LAB_ErrIpTwice", used[ip], vm.Name, text);
        }
        return null;
    }

    /// <summary>
    /// The Windows rule for the domain administrator and the restore mode passwords: 8 characters or more, from at
    /// least three of uppercase, lowercase, digits and symbols.
    /// </summary>
    internal static bool IsComplex(string password)
        => password.Length >= 8
           && new[] { password.Any(char.IsUpper), password.Any(char.IsLower), password.Any(char.IsDigit),
                      password.Any(c => !char.IsLetterOrDigit(c)) }.Count(b => b) >= 3;

    /// <summary>Gateway of the static IPs: the NAT's.</summary>
    [JsonIgnore] public string? Gateway => Nat?.Gateway;
    [JsonIgnore] public int PrefixLength => Nat?.PrefixLength ?? 24;

    /// <summary>The VM promoted to the first domain controller of <see cref="Domain"/>, if any.</summary>
    [JsonIgnore] public LabVm? DomainController => Vms.FirstOrDefault(v => v.DomainController);

    /// <summary>
    /// DNS servers of a VM: its own, else the domain controller for the other VMs of a lab that has one (they find the
    /// domain), else <paramref name="fallback"/>.
    /// </summary>
    public IReadOnlyList<string> DnsOf(LabVm vm, IReadOnlyList<string> fallback)
        => InputValidator.ParseDnsServers(vm.Dns) is { Count: > 0 } own ? own
         : DomainController is { Ip: { Length: > 0 } dcIp } dc && dc != vm ? [dcIp]
         : fallback;
}

public sealed class LabNat
{
    public string Gateway { get; set; } = "";
    public int PrefixLength { get; set; } = 24;
}

public sealed class LabDomain
{
    public string Name { get; set; } = "";
    /// <summary>Account allowed to join (its password is the lab password).</summary>
    public string User { get; set; } = "Administrator";
    public string? Ou { get; set; }
}

public sealed class LabVm
{
    public string Name { get; set; } = "";
    /// <summary>OS identifier of the base, with * wildcards (WindowsServer2025*): the newest matching BASE_* is used.</summary>
    public string Base { get; set; } = "";
    public long MemoryMB { get; set; } = 2048;
    public int Cpu { get; set; } = 2;
    /// <summary>Static IPv4 on the lab NAT; empty for DHCP.</summary>
    public string? Ip { get; set; }
    /// <summary>DNS servers, comma-separated; default: the lab's domain controller, else a resolver that answers through the lab's gateway.</summary>
    public string? Dns { get; set; }
    /// <summary>Windows: join the lab domain during setup.</summary>
    public bool Join { get; set; }
    /// <summary>
    /// Windows Server: deploying promotes it to the first domain controller of a new forest (AD DS and DNS), before
    /// the members are created.
    /// </summary>
    public bool DomainController { get; set; }
    /// <summary>Linux: the sudo user cloud-init creates.</summary>
    public string? User { get; set; }
    /// <summary>Free tags written into the VM notes (the VM list filters and searches them).</summary>
    public List<string>? Tags { get; set; }
    /// <summary>
    /// Lines of a script run once. Linux: sh, as root, at the end of the first boot (cloud-init runcmd). Windows:
    /// PowerShell, as administrator, by the deployment itself once Windows is installed (on the domain controller:
    /// after its promotion and before the members are created).
    /// </summary>
    public List<string>? Commands { get; set; }
}

/// <summary>One line of a deployment plan: what exists, what will be created, what cannot be.</summary>
public sealed record LabStep(string Kind, string Name, string Action, string Detail);

/// <summary>Plans, deploys and exports <see cref="LabBlueprint"/>s with the existing Hyper-V, NAT and base image services.</summary>
public sealed partial class LabBlueprintService(IHyperVService hv, INatService nat, IVhdxService vhdx)
{
    /// <summary>
    /// Plan actions. <see cref="Conflict"/>: a VM of that name is already on the host, outside the lab (not in its
    /// group); deploying would take it as it is, so the user is asked first. <see cref="Warning"/>: nothing is created or
    /// blocked, but the lab may not work as expected (an existing switch without the NAT the lab describes).
    /// </summary>
    public const string Create = "create", Exists = "exists", Missing = "missing", Conflict = "conflict", Warning = "warning";

    /// <summary>Folders of the base images and of the new VMs (the Settings ones; set by the tests).</summary>
    public Func<string> BaseFolder { get; init; } = () => AppSettings.Current.BaseImagesFolder;
    public Func<string> VmsFolder  { get; init; } = () => AppSettings.Current.VmsFolder;
    /// <summary>DNS servers of this PC (set by the tests).</summary>
    public Func<IReadOnlyList<string>> HostDns { get; init; } = HostNetwork.DnsServers;

    /// <summary>The newest base whose OS identifier matches <paramref name="pattern"/> (wildcards *, case-insensitive).</summary>
    public static BaseVhdx? PickBase(IEnumerable<BaseVhdx> bases, string pattern)
        => bases.Where(b => b.IsBuilt && FileSystemName.MatchesSimpleExpression(pattern, b.OsIdentifier, ignoreCase: true))
                .OrderByDescending(b => Version.TryParse(b.OsVersion, out var v) ? v : new Version())
                .FirstOrDefault();

    public async Task<IReadOnlyList<LabStep>> PlanAsync(LabBlueprint lab)
    {
        var switches = await hv.GetVirtualSwitchesAsync();
        var vms      = await hv.GetVirtualMachinesAsync();
        var bases    = await vhdx.GetBaseVhdxListAsync(BaseFolder());
        var steps    = new List<LabStep>();
        var dc       = lab.DomainController;

        var labSwitch = switches.FirstOrDefault(s => s.Name.Equals(lab.Switch, StringComparison.OrdinalIgnoreCase));
        steps.Add(new("switch", lab.Switch, labSwitch is null ? Create : Exists, labSwitch is null ? T("LAB_InternalSwitch") : ""));
        if (lab.Nat is { } n && await PlanNatAsync(hv, nat, lab.Switch, $"{lab.Name}-NAT", n, labSwitch) is { } natStep) steps.Add(natStep);
        foreach (var vm in lab.Vms)
        {
            var existing = vms.FirstOrDefault(v => v.Name.Equals(vm.Name, StringComparison.OrdinalIgnoreCase));
            var exists = existing is not null;
            if (existing is not null)
                steps.Add(existing.GroupName.Equals(lab.Name, StringComparison.OrdinalIgnoreCase)
                    ? new("vm", vm.Name, Exists, "")
                    // A namesake outside the lab: deploying would take it as it is (its own system, password, network)
                    : new("vm", vm.Name, Conflict, existing.GroupName.Length > 0 ? T("LAB_VmTakenGroup", existing.GroupName)
                                                                                 : T("LAB_VmTaken")));
            else if (PickBase(bases, vm.Base) is not { } b)
                steps.Add(new("vm", vm.Name, Missing, T("LAB_NoBase", vm.Base)));
            else if (vm == dc && !IsServer(b))
                steps.Add(new("vm", vm.Name, Missing, T("LAB_DcNeedsServer", vm.Name)));
            else if (b.IsLinux && vm.User is not null && InputValidator.CheckLinuxUser(vm.User) is { } user)
                steps.Add(new("vm", vm.Name, Missing, T(user)));
            // Two machines of one network under the same name: the second to join the domain takes the account of the first
            else if (lab.Vms.FirstOrDefault(v => v != vm && SameComputer(v, vm)) is { } twin)
                steps.Add(new("vm", vm.Name, Missing, T("LAB_SameComputer", vm.Name, twin.Name, InputValidator.ToComputerName(vm.Name))));
            // The disk of a VM deleted without its files: Hyper-V would refuse to create it again
            else if (DiskOf(vm.Name) is var disk && File.Exists(disk))
                steps.Add(new("vm", vm.Name, Missing, T("LAB_DiskTaken", disk)));
            else
                steps.Add(new("vm", vm.Name, Create, $"{b.Name} · {vm.MemoryMB} MB · {vm.Cpu} vCPU{(vm.Ip is { Length: > 0 } ip ? " · " + ip : "")}"));
            // An existing DC is checked (and promoted if it is not yet) before members that join are created; one whose
            // deployment stopped before the end of its promotion is always finished
            if (vm == dc && lab.Domain is { } d)
            {
                var promoted = existing is not null && !VmNotes.HasPendingPromotion(existing.Notes);
                steps.Add(new("domain", d.Name, promoted ? Exists : Create, T(promoted ? "LAB_DcChecked" : "LAB_DcPromote", vm.Name)));
            }
            // Windows commands: on a new VM, or on one of the lab whose commands never ended
            if (RunsCommands(vm, bases) && (steps.Any(s => s.Kind == "vm" && s.Name == vm.Name && s.Action == Create)
                                            || existing is not null && VmNotes.HasPendingCommands(existing.Notes)))
                steps.Add(new("commands", vm.Name, Create, T(exists ? "LAB_CommandsAgain" : "LAB_CommandsPlan", vm.Commands!.Count)));
        }
        return steps;
    }

    private static bool SameComputer(LabVm a, LabVm b)
        => InputValidator.ToComputerName(a.Name).Equals(InputValidator.ToComputerName(b.Name), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The NAT line of a plan. A new switch gets its NAT, and so does an internal switch where the host has no address
    /// yet (a deployment that stopped between the two). Any other switch is left as it is, with a warning when the
    /// gateway of the lab is not a NAT of this PC; null when that gateway is another machine's business (external or
    /// private switch, connection sharing). Shared with the import of a carried lab (<see cref="LabPackageService"/>).
    /// </summary>
    internal static async Task<LabStep?> PlanNatAsync(IHyperVService hv, INatService nat, string switchName, string name, LabNat n,
                                                      VirtualSwitch? existing)
    {
        if (existing is not null && (existing.SwitchType != "Internal" || existing.IsDefaultSwitch)) return null;
        var prefix = NatService.NetworkPrefix(n.Gateway, n.PrefixLength);
        var hosts  = await hv.GetHostAddressesAsync();
        var nats   = await nat.GetNatNetworksAsync();
        var card   = NatService.HostCard(switchName);
        if (existing is not null && hosts.TryGetValue(card, out var address))
        {
            if (address == TopologyBuilder.IcsHostAddress && address == n.Gateway) return null;
            var current = nats.FirstOrDefault(x => x.SwitchName.Equals(switchName, StringComparison.OrdinalIgnoreCase));
            return address != n.Gateway ? new("nat", current?.Name ?? name, Warning, T("LAB_NatOtherAddress", address, switchName, n.Gateway))
                 : current is null      ? new("nat", name, Warning, T("LAB_NatNone", switchName))
                 :                        new("nat", current.Name, Exists, current.InternalIPInterfaceAddressPrefix);
        }
        // Windows refuses an address or a NAT subnet twice: said before anything is created
        if (hosts.FirstOrDefault(h => h.Value == n.Gateway).Key is { } owner) return new("nat", name, Missing, T("LAB_NatTaken", n.Gateway, owner));
        return nats.FirstOrDefault(x => x.InternalIPInterfaceAddressPrefix == prefix && x.SwitchName.Length > 0) is { } other
            ? new("nat", name, Missing, T("LAB_NatTaken", prefix, other.Name))
            : new("nat", name, Create, prefix);
    }

    /// <summary>
    /// DNS servers of the static IPs that name none. The NAT of Windows answers no DNS query, unlike a router or
    /// connection sharing: behind it, the servers of this PC, then a public one (a laptop changes network).
    /// </summary>
    private async Task<IReadOnlyList<string>> DefaultDnsAsync(LabBlueprint lab, bool newNat)
    {
        if (lab.Gateway is not { } gateway) return [];
        var hosts = await hv.GetHostAddressesAsync();
        return newNat || (gateway != TopologyBuilder.IcsHostAddress && hosts.ContainsValue(gateway))
            ? HostDns().Take(2).Append(HostNetwork.PublicDns).Distinct().ToList()
            : [gateway];
    }

    private static bool IsServer(BaseVhdx b) => !b.IsLinux && b.OsIdentifier.Contains("Server", StringComparison.OrdinalIgnoreCase);

    /// <summary>The differencing disk a new VM gets: &lt;VMs folder&gt;\name\Virtual Hard Disks\name.vhdx.</summary>
    private string DiskOf(string vmName) => Path.Combine(VmsFolder(), vmName, "Virtual Hard Disks", vmName + ".vhdx");

    /// <summary>
    /// Creates what the plan says (switch, NAT, VMs in order), then groups the lab's VMs. A domain controller comes
    /// first: it is started and promoted before the members, which then join its domain during their own setup.
    /// A <see cref="Conflict"/> VM is taken as it is, like an existing one: the page asks the user before.
    /// </summary>
    public async Task DeployAsync(LabBlueprint lab, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var plan = await PlanAsync(lab);
        if (plan.FirstOrDefault(s => s.Action == Missing) is { } missing) throw new InvalidOperationException(missing.Detail);
        var bases = await vhdx.GetBaseVhdxListAsync(BaseFolder());

        if (plan.Any(s => s.Kind == "switch" && s.Action == Create))
        {
            progress?.Report(T("LAB_CreatingSwitch", lab.Switch));
            await hv.CreateInternalSwitchAsync(lab.Switch);
        }
        var newNat = plan.Any(s => s.Kind == "nat" && s.Action == Create);
        if (newNat && lab.Nat is { } n)
        {
            progress?.Report(T("LAB_CreatingNat", n.Gateway));
            await nat.CreateNatNetworkAsync(lab.Switch, $"{lab.Name}-NAT", n.Gateway, n.PrefixLength);
        }
        var dns = await DefaultDnsAsync(lab, newNat);

        var toCreate = lab.Vms.Where(v => plan.Any(s => s.Kind == "vm" && s.Name == v.Name && s.Action == Create)).ToList();
        var toRun    = lab.Vms.Where(v => plan.Any(s => s.Kind == "commands" && s.Name == v.Name)).ToList();
        var created = new List<string>();
        try
        {
            if (lab.DomainController is { } dc && lab.Domain is { } domain)
            {
                if (toCreate.Remove(dc)) { await CreateVmAsync(lab, dc, bases, dns, progress, ct); created.Add(dc.Name); }
                var dcCommands = toRun.Remove(dc);
                // New, or left before the end of its promotion by a deployment that was cancelled or failed
                var promote = plan.Any(s => s.Kind == "domain" && s.Action == Create);
                if (promote || dcCommands || toCreate.Concat(toRun).Any(v => v.Join))
                    await EnsureDomainControllerAsync(lab, dc, domain, promote, progress, ct);
                // Before the members: these commands may create the unit they join
                if (dcCommands)
                    await RunCommandsAsync(lab, dc, $@"{NetBiosName(domain.Name)}\{AnswerFileGenerator.AdministratorAccount}", progress, ct);
            }
            foreach (var vm in toCreate) { await CreateVmAsync(lab, vm, bases, dns, progress, ct); created.Add(vm.Name); }
        }
        catch (Exception) when (created.Count > 0)
        {
            // The VMs created so far join the lab group: deploying again finds them in the lab, not as namesakes
            try { await hv.AddToGroupAsync(lab.Name, created); }
            catch (Exception) { /* the first error is the one to report */ }
            throw;
        }

        progress?.Report(T("VM_Grouping", lab.Name));
        await hv.AddToGroupAsync(lab.Name, lab.Vms.Select(v => v.Name).ToList());
        if (toRun.Count > 0) await RunCommandsAsync(lab, toRun, progress, ct);
    }

    private async Task CreateVmAsync(LabBlueprint lab, LabVm vm, IReadOnlyList<BaseVhdx> bases, IReadOnlyList<string> defaultDns,
                                     IProgress<string>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        progress?.Report(T("LAB_CreatingVm", vm.Name));
        var b = PickBase(bases, vm.Base)!;
        var ip = vm.Ip is { Length: > 0 } ? new StaticIpConfig(vm.Ip, lab.PrefixLength, lab.Gateway!, lab.DnsOf(vm, defaultDns)) : null;
        if (b.IsLinux)
        {
            var user = vm.User ?? "labadmin";
            var seed = CloudInitGenerator.Generate(new CloudInitConfig
            {
                HostName = InputValidator.ToComputerName(vm.Name).ToLowerInvariant(), UserName = user, Password = lab.Password,
                TimeZone = lab.TimeZone, Language = lab.Language, StaticIp = ip,
                RunCommands = vm.Commands ?? [],
            });
            await hv.CreateVMWithDifferencingDiskAsync(vm.Name, b.FilePath, lab.Switch, vm.MemoryMB, vm.Cpu, b.Generation ?? 2,
                VmsFolder(), null, b.SecureBoot, false, VmNotes.Build(DateTime.Now, user, lab.Password, vm.Ip, tags: vm.Tags),
                b.SecureBootTemplate, seed, ct: ct);
            return;
        }

        var notes = VmNotes.Build(DateTime.Now, AnswerFileGenerator.AccountFor(FamilyOf(b)), lab.Password, vm.Ip, tags: vm.Tags);
        if (RunsCommands(vm, bases)) notes = VmNotes.WithPendingCommands(notes, true);
        if (vm.DomainController) notes = VmNotes.WithPendingPromotion(notes, true);
        var mac = ip is null ? null : InputValidator.NewHyperVMac();

        var answer = AnswerFileGenerator.Generate(new AnswerFileConfig
        {
            ComputerName = InputValidator.ToComputerName(vm.Name), AdminPassword = lab.Password,
            ProductKey = KmsKeyCatalog.SuggestForOs(b.OsIdentifier)?.Key ?? "",
            UILanguage = lab.Language, InputLocale = AnswerFileGenerator.GetInputLocale(lab.Language),
            SystemLocale = lab.Language, UserLocale = lab.Language, TimeZone = lab.TimeZone,
            OsFamily = FamilyOf(b),
            StaticIp = ip, MacAddress = mac ?? "",
            JoinDomain = vm.Join && !vm.DomainController && lab.Domain is { } d ? d.Name : "",
            DomainUser = lab.Domain?.User ?? "", DomainPassword = lab.Password, DomainOu = lab.Domain?.Ou ?? "",
        });
        await hv.CreateVMWithDifferencingDiskAsync(vm.Name, b.FilePath, lab.Switch, vm.MemoryMB, vm.Cpu, b.Generation ?? 2,
            VmsFolder(), answer, true, false, notes, ct: ct, staticMac: mac);
    }

    private static OsFamily FamilyOf(BaseVhdx b)
        => b.OsIdentifier.Contains("server", StringComparison.OrdinalIgnoreCase) ? OsFamily.Server : OsFamily.Client;

    // ─── Domain controller ──────────────────────────────────────────────────

    /// <summary>Pause between two tries while a guest boots or its services start (shortened by the tests).</summary>
    public TimeSpan GuestPoll { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>First boot of a Windows base (specialize, OOBE) until the administrator can log on.</summary>
    public TimeSpan GuestSetupTimeout { get; init; } = TimeSpan.FromMinutes(30);
    /// <summary>Same wait for a domain controller that was already there: it only has to start.</summary>
    public TimeSpan ExistingGuestTimeout { get; init; } = TimeSpan.FromMinutes(15);
    /// <summary>Restart after the promotion until the directory answers.</summary>
    public TimeSpan DirectoryTimeout { get; init; } = TimeSpan.FromMinutes(20);

    /// <summary>
    /// Starts the domain controller, waits for its setup, promotes it unless it already is one (a new forest with its
    /// DNS, through PowerShell Direct), then waits until the directory answers after the restart.
    /// </summary>
    private async Task EnsureDomainControllerAsync(LabBlueprint lab, LabVm dc, LabDomain domain, bool isNew,
                                                   IProgress<string>? progress, CancellationToken ct)
    {
        var vm = (await hv.GetVirtualMachinesAsync()).FirstOrDefault(v => v.Name.Equals(dc.Name, StringComparison.OrdinalIgnoreCase))
                 ?? throw new InvalidOperationException(T("LAB_DcMissing", dc.Name));
        await EnsureStartedAsync(vm, progress);

        var admin = AnswerFileGenerator.AdministratorAccount;
        var domainAdmin = $@"{NetBiosName(domain.Name)}\{admin}";
        // Win32_ComputerSystem.DomainRole: 4 and 5 are domain controllers
        var waiting = T(isNew ? "LAB_DcWaiting" : "LAB_DcAnswer", dc.Name);
        progress?.Report(waiting);
        var role = await UntilGuestAsync(dc.Name, vm.Id, [admin, domainAdmin], lab.Password,
            RoleScript, _ => true, isNew ? GuestSetupTimeout : ExistingGuestTimeout, waiting, progress, ct);
        if (!(int.TryParse(role, out var r) && r >= 4))
        {
            // Not cancelled halfway: a promotion cut short leaves a server that is neither one thing nor the other
            progress?.Report(T("LAB_DcPromoting", dc.Name, domain.Name));
            await hv.InvokeInGuestAsync(vm.Id, admin, lab.Password, FeatureScript);
            await hv.InvokeInGuestAsync(vm.Id, admin, lab.Password, PromotionScript(domain.Name, lab.Password));
        }

        waiting = T("LAB_DcWaitingAd", dc.Name, domain.Name);
        progress?.Report(waiting);
        await UntilGuestAsync(dc.Name, vm.Id, [domainAdmin], lab.Password,
            DirectoryScript,
            root => root.Equals(domain.Name, StringComparison.OrdinalIgnoreCase), DirectoryTimeout, waiting, progress, ct);
        var notes = (await FindAsync(dc.Name)).Notes;
        if (VmNotes.HasPendingPromotion(notes)) await hv.SetNotesAsync(vm.Id, VmNotes.WithPendingPromotion(notes, false));
    }

    /// <summary>The DNS name of the domain once its directory answers: up to ten minutes after the promotion.</summary>
    internal const string DirectoryScript = $$"""
        try { (Get-ADDomain -Current LocalComputer -ErrorAction Stop).DNSRoot }
        catch { if ($_.Exception.GetType().Name -eq 'ADServerDownException') { '{{DirectoryStarting}}' } else { throw } }
        """;
    internal const string DirectoryStarting = "directory-starting";

    /// <summary>
    /// The DomainRole of the guest. It only changes at the restart: a server already promoted that is about to restart
    /// (a deployment cancelled during the promotion, then started again at once) must not be promoted a second time.
    /// </summary>
    internal const string RoleScript = """
        $role = (Get-CimInstance Win32_ComputerSystem).DomainRole
        $done = Get-Item (Join-Path $env:ProgramData 'HV-LAB\promoted.txt') -ErrorAction SilentlyContinue
        if ($role -lt 4 -and $done -and $done.LastWriteTime -gt (Get-CimInstance Win32_OperatingSystem).LastBootUpTime) { 5 } else { $role }
        """;

    internal const string FeatureScript = "Install-WindowsFeature AD-Domain-Services -IncludeManagementTools -ErrorAction Stop | Out-Null";

    /// <summary>
    /// A new forest with its DNS server; the restart is left to shutdown.exe a few seconds later, so the PowerShell
    /// Direct session ends cleanly first. The restore mode password is the lab password.
    /// </summary>
    internal static string PromotionScript(string domain, string password) => $$"""
        $safe = ConvertTo-SecureString '{{PowerShellRunner.Esc(password)}}' -AsPlainText -Force
        Install-ADDSForest -DomainName '{{PowerShellRunner.Esc(domain)}}' -DomainNetbiosName '{{PowerShellRunner.Esc(NetBiosName(domain))}}' -SafeModeAdministratorPassword $safe -InstallDns -NoRebootOnCompletion -Force -WarningAction SilentlyContinue -ErrorAction Stop | Out-Null
        $dir = Join-Path $env:ProgramData 'HV-LAB'
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
        Set-Content (Join-Path $dir 'promoted.txt') (Get-Date -Format s)
        shutdown.exe /r /t 15 /c 'HV-LAB' | Out-Null
        """;

    /// <summary>lab.local → LAB: the first label in uppercase, 15 characters at most, as Windows proposes it.</summary>
    internal static string NetBiosName(string domain)
    {
        var label = domain.Split('.')[0].ToUpperInvariant();
        return label.Length > 15 ? label[..15] : label;
    }

    /// <summary>
    /// Runs <paramref name="script"/> in the guest until its output satisfies <paramref name="accept"/>, with each
    /// account in turn; past <paramref name="timeout"/> the last error is reported. Meanwhile <paramref name="waiting"/>
    /// is shown with the time spent and the last answer (a wrong password is seen at once).
    /// </summary>
    private async Task<string> UntilGuestAsync(string name, string vmId, IReadOnlyList<string> accounts, string password,
                                               string script, Func<string, bool> accept, TimeSpan timeout,
                                               string waiting, IProgress<string>? progress, CancellationToken ct)
    {
        var start = DateTime.UtcNow;
        var deadline = start + timeout;
        var last = "";
        while (true)
        {
            foreach (var account in accounts)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var output = (await hv.InvokeInGuestAsync(vmId, account, password, script, ct: ct)).Trim();
                    if (accept(output)) return output;
                    last = output == DirectoryStarting ? T("LAB_DirectoryStarting")
                         : output.StartsWith("IMAGE_STATE_", StringComparison.Ordinal) ? T("CHK_Setup") : output;
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { last = ex.Message; }
            }
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException(T("LAB_GuestTimeout", name, (int)timeout.TotalMinutes, last));
            ReportWaiting(waiting, start, last, progress);
            await Task.Delay(GuestPoll, ct);
        }
    }

    /// <summary>
    /// A blueprint of existing VMs: their base (OS identifier of the parent base), size, switch and the static IP
    /// of their notes. The password is left empty: it is set before deploying it elsewhere.
    /// </summary>
    public async Task<LabBlueprint> ExportAsync(string name, IReadOnlyList<VirtualMachine> vms)
    {
        var bases = await vhdx.GetBaseVhdxListAsync(BaseFolder());
        var users = await vhdx.GetBaseDependentsAsync();
        string BaseOf(VirtualMachine v)
            => bases.FirstOrDefault(b => users.TryGetValue(b.FilePath, out var list) && list.Contains(v.Name)) is { } b
               ? (b.OsIdentifier.Length > 0 ? b.OsIdentifier : b.Name) + "*" : "";
        var gateway = (await nat.GetNatNetworksAsync()).FirstOrDefault(n => n.SwitchName == vms[0].SwitchName);
        var hosts = await hv.GetHostAddressesAsync();
        return new LabBlueprint
        {
            Name = name,
            Switch = vms[0].SwitchName,
            Nat = gateway is null ? null : new LabNat
            {
                Gateway = hosts.GetValueOrDefault(NatService.HostCard(gateway.SwitchName)) ?? HostGateway(gateway.InternalIPInterfaceAddressPrefix),
                PrefixLength = int.TryParse(gateway.InternalIPInterfaceAddressPrefix.Split('/').LastOrDefault(), out var p) ? p : 24,
            },
            Vms = vms.Select(v => new LabVm
            {
                // The startup RAM: a running VM with dynamic memory uses more or less than it was given
                Name = v.Name, Base = BaseOf(v), MemoryMB = v.StartupMemoryMB > 0 ? v.StartupMemoryMB : v.MemoryMB, Cpu = v.ProcessorCount,
                Ip = v.Credentials.IpAddress is { Length: > 0 } ip ? ip : null,
                Tags = v.Tags.Count > 0 ? v.Tags.ToList() : null,
            }).ToList(),
        };
    }

    /// <summary>A blueprint another page wants opened in the Labs editor (an export of the VM list).</summary>
    public string? RequestedFile { get; set; }

    /// <summary>Where blueprints are written (export, new template): &lt;VMs folder&gt;\Blueprints.</summary>
    public string BlueprintsFolder() => Path.Combine(VmsFolder(), "Blueprints");

    /// <summary>A free file name in the blueprints folder: name.json, name-2.json…</summary>
    public string FreePath(string name)
    {
        var folder = BlueprintsFolder();
        Directory.CreateDirectory(folder);
        var safe = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '-' : c));
        var path = Path.Combine(folder, $"{safe}.json");
        for (var i = 2; File.Exists(path); i++) path = Path.Combine(folder, $"{safe}-{i}.json");
        return path;
    }

    /// <summary>Templates offered by "New lab": the AD lab with a Linux web server (the default), and AD with a member server.</summary>
    public const string TemplateAdWeb = "ad-web", TemplateAdMember = "ad-member";

    /// <summary>
    /// A commented starting point in the UI language, with the newest Windows Server and Linux bases of the folder as
    /// patterns: <see cref="TemplateAdWeb"/> (DC, member server, Linux web server on a NAT) or
    /// <see cref="TemplateAdMember"/> (the DC and its member server). Its password is empty: deployment refuses it
    /// until it is filled in.
    /// </summary>
    public async Task<string> NewTemplateAsync(string? template = null)
    {
        var bases = await vhdx.GetBaseVhdxListAsync(BaseFolder());
        var server = bases.Where(b => !b.IsLinux && b.OsIdentifier.Contains("Server", StringComparison.OrdinalIgnoreCase))
                          .OrderByDescending(b => Version.TryParse(b.OsVersion, out var v) ? v : new Version()).FirstOrDefault();
        var linux  = bases.FirstOrDefault(b => b.IsLinux);
        var serverPattern = server is null ? "WindowsServer2025*" : server.OsIdentifier + "*";
        var linuxPattern  = linux  is null ? "LinuxAlma*"         : linux.OsIdentifier + "*";
        var key = template == TemplateAdMember ? "LAB_TemplateAdMember" : "LAB_Template";
        return T(key, serverPattern, linuxPattern).Replace("[[", "{").Replace("]]", "}");
    }

    /// <summary>192.168.100.0/24 → 192.168.100.1, the address HV-LAB gives the host on its NAT switches.</summary>
    internal static string HostGateway(string prefix)
    {
        var network = InputValidator.ParseIpv4(prefix.Split('/')[0]);
        return network is { } n ? InputValidator.FormatIpv4(n + 1) : "";
    }
}
