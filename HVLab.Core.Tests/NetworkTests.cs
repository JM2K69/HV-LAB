using HVLab.Models;
using HVLab.Services;
using HVLab.Services.Wmi;
using HVLab.ViewModels;

namespace HVLab.Core.Tests;

internal sealed class FakeNatService : INatService
{
    public List<NatNetwork> Nats { get; set; } = [];
    public Task<List<NatNetwork>> GetNatNetworksAsync() => Task.FromResult(Nats.ToList());
    public List<string> Created { get; } = [];
    public Task CreateNatNetworkAsync(string switchName, string natName, string gatewayIP, int prefixLength, bool replaceAddress = false)
    { Created.Add($"{natName} {switchName} {gatewayIP}/{prefixLength}{(replaceAddress ? " replace" : "")}"); return Task.CompletedTask; }
    public Task RemoveNatNetworkAsync(string name) => Task.CompletedTask;
}

internal sealed class FakePortForwardService : IPortForwardService
{
    public List<PortForward> Forwards { get; } = [];
    public bool FirewallOpened { get; private set; }
    public Exception? Fails { get; set; }
    public Task<List<PortForward>> GetAllAsync() => Task.FromResult(Forwards.ToList());
    public Task AddAsync(int listenPort, string targetAddress, int targetPort, bool openFirewall)
    {
        if (Fails is not null) throw Fails;
        Forwards.Add(new PortForward("0.0.0.0", listenPort, targetAddress, targetPort));
        FirewallOpened = openFirewall;
        return Task.CompletedTask;
    }
    public Task RemoveAsync(PortForward forward) { Forwards.Remove(forward); return Task.CompletedTask; }
    /// <summary>Ports used by programs, and ports HV-LAB opened in the firewall.</summary>
    public HashSet<int> Busy { get; } = [];
    public HashSet<int> Open { get; } = [];
    public Task<string?> WhyNotAsync(int listenPort)
        => Task.FromResult(Busy.Contains(listenPort) || Forwards.Any(f => f.ListenPort == listenPort) ? $"port {listenPort} is taken" : null);
    public Task<bool> IsOpenAsync(int listenPort) => Task.FromResult(Open.Contains(listenPort));
}

public class TopologyTests
{
    private static VmNetworkAdapter Nic(string vm, string sw, string ip = "", string vlan = "", string id = "", string adapter = "Network Adapter")
        => new(id.Length > 0 ? id : vm, vm, "Running", adapter, "00-15-5D-00-00-01", sw, vlan, ip);

    [Fact]
    public void Each_switch_gets_its_uplink_and_its_vms()
    {
        VirtualSwitch[] switches =
        [
            new() { Name = "LAN", SwitchType = "External", NetAdapterName = "Ethernet", AllowManagementOS = true },
            new() { Name = "LAB", SwitchType = "Internal" },
            new() { Name = "ICS", SwitchType = "Internal" },
            new() { Name = "MGMT", SwitchType = "Internal", VlanId = 10 },
            new() { Name = "ISO", SwitchType = "Private" },
        ];
        NatNetwork[] nats = [new() { Name = "NAT-LAB", InternalIPInterfaceAddressPrefix = "192.168.100.0/24", SwitchName = "LAB" }];
        var hosts = new Dictionary<string, string>
        {
            ["vEthernet (LAN)"] = "192.168.1.20", ["vEthernet (LAB)"] = "192.168.100.1",
            ["vEthernet (ICS)"] = TopologyBuilder.IcsHostAddress, ["vEthernet (MGMT)"] = "10.10.0.1",
        };
        VmNetworkAdapter[] nics = [Nic("SRV-02", "LAB", "192.168.100.11"), Nic("SRV-01", "LAB", "192.168.100.10", "20"), Nic("CLI", "")];

        var topo = TopologyBuilder.Build(switches, nats, nics, hosts);

        Assert.Equal(["LAN", "LAB", "ICS", "MGMT", "ISO", LocalizationService.T("TOPO_NotConnected")], topo.Select(t => t.Name));
        Assert.Equal(UplinkKind.PhysicalAdapter, topo[0].Uplink);
        Assert.Equal("Ethernet", topo[0].UplinkTitle);
        Assert.Equal(UplinkKind.Nat, topo[1].Uplink);
        Assert.Equal("NAT-LAB", topo[1].UplinkTitle);
        Assert.Contains("192.168.100.0/24", topo[1].UplinkDetail);
        Assert.Equal(["SRV-02", "SRV-01"], topo[1].Vms.Select(v => v.VmName));   // adapter order kept
        Assert.Equal("VLAN 20", topo[1].Vms[1].VlanLabel);
        Assert.Equal(UplinkKind.ConnectionSharing, topo[2].Uplink);
        Assert.Equal(UplinkKind.HostOnly, topo[3].Uplink);
        // The type shows in the UI language; "Internal" stays the internal value
        Assert.Equal($"{LocalizationService.Instance.Display("SwType_", "Internal")} · VLAN 10", topo[3].TypeLine);
        Assert.NotEqual("SwType_Internal", LocalizationService.Instance.Display("SwType_", "Internal"));
        Assert.Equal("Bogus", LocalizationService.Instance.Display("SwType_", "Bogus"));   // unknown value: shown as is
        Assert.Equal(UplinkKind.Isolated, topo[4].Uplink);
        Assert.False(topo[4].HasUplink);
        Assert.True(topo[4].HasNoVms);
        Assert.Equal("CLI", Assert.Single(topo[5].Vms).VmName);
    }

    [Fact]
    public void Adapter_names_show_only_for_vms_with_several_adapters()
    {
        VirtualSwitch[] switches = [new() { Name = "A", SwitchType = "Private" }, new() { Name = "B", SwitchType = "Private" }];
        VmNetworkAdapter[] nics = [Nic("R1", "A", id: "1", adapter: "WAN"), Nic("R1", "B", id: "1", adapter: "LAN"), Nic("PC", "B", id: "2")];
        var topo = TopologyBuilder.Build(switches, [], nics, new Dictionary<string, string>());
        Assert.Equal("WAN", topo[0].Vms[0].AdapterName);
        Assert.Equal(["LAN", ""], topo[1].Vms.Select(v => v.AdapterName));
    }

    [Fact]
    public void Ics_status_finds_its_switch()
    {
        Assert.Equal("LAB", new IcsStatus("Wi-Fi", "vEthernet (LAB)").SwitchName);
        Assert.Null(new IcsStatus("Wi-Fi", "Ethernet 2").SwitchName);
    }
}

public class NetworkWmiMapTests
{
    [Fact]
    public void Guids_and_mac_formats()
    {
        Assert.Equal(["1FB0D232-A460-4A47-80B1-D5E9110FC7F8", "D4FEFC6F-A15F-49BD-99C7-12DB673217DB"],
            WmiMap.Guids(@"Microsoft:GuestNetwork\1fb0d232-a460-4a47-80b1-d5e9110fc7f8\D4FEFC6F-A15F-49BD-99C7-12DB673217DB"));
        Assert.Empty(WmiMap.Guids(null));
        Assert.Equal("00-15-5D-01-02-03", WmiMap.FormatMac("00155D010203"));
        Assert.Equal("", WmiMap.FormatMac(""));
    }
}

public class VlanSettingsTests
{
    [Theory]
    [InlineData("10", true)]
    [InlineData("10,20,100-110", true)]
    [InlineData("10, 20", true)]
    [InlineData("0", false)]
    [InlineData("4095", false)]
    [InlineData("20-10", false)]
    [InlineData("10,,20", false)]
    [InlineData("", false)]
    public void Allowed_vlan_lists(string list, bool valid) => Assert.Equal(valid, VmSettings.IsValidVlanList(list));

    [Fact]
    public void Trunk_and_guards_are_applied_on_the_first_adapter()
    {
        var before = new VmSettings();
        var after = before.Clone();
        after.VlanMode = VmSettings.VlanTrunk;
        after.NativeVlanId = 1;
        after.AllowedVlans = "10, 20-30";
        after.DhcpGuard = true;
        after.RouterGuard = true;
        Assert.Null(after.Validate());
        var lines = HyperVService.SettingsScript(before, after);
        Assert.Contains(lines, l => l.Contains("-Trunk -NativeVlanId 1 -AllowedVlanIdList '10,20-30'"));
        Assert.Contains(lines, l => l.Contains("Set-VMNetworkAdapter -DhcpGuard On -RouterGuard On"));

        after.AllowedVlans = "5000";
        Assert.Equal("Val_VmTrunk", after.Validate());
        after.VlanMode = VmSettings.VlanAccess;
        after.VlanId = 0;
        Assert.Equal("Val_VmVlan", after.Validate());
    }

    [Fact]
    public void Nested_virtualization_turns_mac_spoofing_on()
    {
        var s = new VmSettings();
        s.Nested = true;
        Assert.True(s.MacSpoofing);
        Assert.False(s.DynamicMemory);
    }
}

public class SwitchViewModelTests
{
    private static (VirtualSwitchesViewModel Vm, FakeHyperVService Hv, FakeNatService Nat, FakeDialogService Dialogs) Create()
    {
        var hv = new FakeHyperVService
        {
            Switches = [new VirtualSwitch { Name = "LAB", SwitchType = "Internal" }, new VirtualSwitch { Name = "LAN", SwitchType = "External", NetAdapterName = "Ethernet" }],
            PhysicalAdapters = [new NetworkAdapterInfo { Name = "Ethernet" }, new NetworkAdapterInfo { Name = "Wi-Fi" }],
            VmAdapters = [new VmNetworkAdapter("1", "SRV-01", "Running", "Network Adapter", "", "LAB", "", "192.168.100.10")],
            HostAddresses = new() { ["vEthernet (LAB)"] = "192.168.100.1" },
        };
        var nat = new FakeNatService { Nats = [new NatNetwork { Name = "NAT-LAB", InternalIPInterfaceAddressPrefix = "192.168.100.0/24", SwitchName = "LAB" }] };
        var dialogs = new FakeDialogService();
        return (new VirtualSwitchesViewModel(hv, nat, dialogs, new FakePortForwardService()), hv, nat, dialogs);
    }

    // ─── Creating a NAT ─────────────────────────────────────────────────────

    private static async Task<VirtualSwitchesViewModel> NewNatAsync(VirtualSwitchesViewModel vm, string gateway)
    {
        await vm.RefreshAsync();
        (vm.NewNatName, vm.SelectedNatSwitch, vm.NatGatewayIP) = ("NEW", "LAB", gateway);
        await vm.CreateNatCommand.ExecuteAsync(null);
        return vm;
    }

    [Fact]
    public async Task A_switch_that_has_a_nat_is_refused_another_one()
    {
        var (vm, _, nat, _) = Create();
        await NewNatAsync(vm, "192.168.50.1");
        Assert.Equal(LocalizationService.T("ICS_ErrNatOnSwitch", "NAT-LAB"), vm.ErrorMessage);
        Assert.Empty(nat.Created);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_address_a_deleted_nat_left_is_only_replaced_when_the_user_agrees(bool agrees)
    {
        var (vm, _, nat, dialogs) = Create();
        nat.Nats = [];                                            // deleted: the host keeps 192.168.100.1 on LAB
        dialogs.Answer = agrees;
        await NewNatAsync(vm, "192.168.50.1");
        Assert.Equal(LocalizationService.T("SW_NatAddressText", "192.168.100.1", "LAB", "192.168.50.1"), dialogs.LastContent);
        Assert.Equal(agrees ? ["NEW LAB 192.168.50.1/24 replace"] : Array.Empty<string>(), nat.Created);
        Assert.False(vm.IsLoading);
    }

    [Fact]
    public async Task The_same_gateway_or_a_free_switch_asks_nothing()
    {
        var (vm, hv, nat, dialogs) = Create();
        nat.Nats = [];
        await NewNatAsync(vm, "192.168.100.1");
        hv.HostAddresses.Clear();
        await NewNatAsync(vm, "192.168.50.1");
        Assert.Equal(["NEW LAB 192.168.100.1/24", "NEW LAB 192.168.50.1/24"], nat.Created);
        Assert.Equal(0, dialogs.Calls);
    }

    [Fact]
    public async Task A_network_that_windows_runs_itself_is_left_alone()
    {
        var (vm, hv, nat, _) = Create();
        nat.Nats = [];
        hv.HostAddresses["vEthernet (LAB)"] = TopologyBuilder.IcsHostAddress;
        hv.Ics = new IcsStatus("Ethernet", "vEthernet (LAB)");
        await NewNatAsync(vm, "192.168.50.1");
        Assert.Equal(LocalizationService.T("SW_ErrIcsOnSwitch"), vm.ErrorMessage);

        hv.Switches[0].Id = "C08CB7B8-9B3C-408E-8E30-5E16A3AEB444";
        await NewNatAsync(vm, "192.168.50.1");
        Assert.Equal(LocalizationService.T("SW_ErrDefaultSwitch"), vm.ErrorMessage);
        Assert.Empty(nat.Created);
    }

    // ─── Port redirections ──────────────────────────────────────────────────

    [Fact]
    public async Task A_port_of_this_pc_is_redirected_to_the_chosen_vm()
    {
        var (_, hv, nat, dialogs) = Create();
        var forwards = new FakePortForwardService();
        var vm = new VirtualSwitchesViewModel(hv, nat, dialogs, forwards) { HostAddresses = () => ["192.168.1.20"] };
        await vm.RefreshAsync();
        Assert.False(vm.HasPortForwards);
        vm.SelectedForwardTarget = Assert.Single(vm.ForwardTargets);
        Assert.Equal("192.168.100.10", vm.ForwardAddress);
        await vm.AddPortForwardCommand.ExecuteAsync(null);

        var row = Assert.Single(vm.PortForwards);
        Assert.Equal(("192.168.1.20:8080", "192.168.100.10:80 (SRV-01)"), (row.Address, row.Target));   // what to open, where it leads
        Assert.True(forwards.FirewallOpened);
        Assert.Equal(LocalizationService.T("PF_Added", 8080), vm.Status);
        Assert.Equal("192.168.100.10", vm.ForwardAddress);        // ready for another port of the same VM

        await vm.RemovePortForwardCommand.ExecuteAsync(row);
        Assert.Empty(forwards.Forwards);
        Assert.False(vm.HasPortForwards);
    }

    [Fact]
    public async Task A_refused_redirection_says_why()
    {
        var (_, hv, nat, dialogs) = Create();
        var vm = new VirtualSwitchesViewModel(hv, nat, dialogs, new FakePortForwardService { Fails = new InvalidOperationException("taken") });
        await vm.AddPortForwardCommand.ExecuteAsync(null);
        Assert.Equal("taken", vm.ErrorMessage);
        Assert.False(vm.IsLoading);
    }

    [Fact]
    public async Task Refresh_builds_the_topology()
    {
        var (vm, _, _, _) = Create();
        await vm.RefreshAsync();
        Assert.Equal(["LAB", "LAN"], vm.Topology.Select(t => t.Name));
        Assert.Equal(UplinkKind.Nat, vm.Topology[0].Uplink);
        Assert.Equal("SRV-01", Assert.Single(vm.Topology[0].Vms).VmName);
    }

    [Fact]
    public async Task Changing_a_switch_type_is_validated_and_warns_about_its_nat()
    {
        var (vm, hv, _, _) = Create();
        await vm.RefreshAsync();
        vm.BeginChangeType(vm.VirtualSwitches[0]);
        Assert.NotNull(vm.ValidateChangeType());                 // unchanged
        vm.EditSwitchType = "Private";
        Assert.Contains("NAT-LAB", vm.ChangeTypeWarning);
        vm.EditSwitchType = "External";
        vm.EditSwitchAdapter = null;
        Assert.NotNull(vm.ValidateChangeType());                 // no adapter
        vm.EditSwitchAdapter = vm.NetworkAdapters[1];
        Assert.Null(vm.ValidateChangeType());
        await vm.ApplyChangeTypeAsync();
        Assert.Contains("switch-type LAB External Wi-Fi", hv.Calls);
    }

    [Fact]
    public async Task Switches_are_removed_and_changed_by_guid()
    {
        var (vm, hv, _, _) = Create();
        // Two switches with the same name: Hyper-V allows it
        var id = Guid.NewGuid().ToString().ToUpperInvariant();
        hv.Switches = [new VirtualSwitch { Id = id, Name = "LAB", SwitchType = "Internal" },
                       new VirtualSwitch { Id = Guid.NewGuid().ToString().ToUpperInvariant(), Name = "LAB", SwitchType = "Private" }];
        await vm.RefreshAsync();
        var first = vm.VirtualSwitches.Single(s => s.Id == id);
        await vm.RemoveSwitchAsync(first);
        Assert.Contains($"remove-switch {id}", hv.Calls);

        vm.BeginChangeType(first);
        vm.EditSwitchType = "Private";
        await vm.ApplyChangeTypeAsync();
        Assert.Contains($"switch-type {id} Private ", hv.Calls);
    }

    [Fact]
    public void A_switch_is_addressed_by_guid_or_by_an_exact_unique_name()
    {
        var id = Guid.NewGuid();
        Assert.Equal($"(Get-VMSwitch -Id '{id}' -ErrorAction Stop)", HyperVService.SwitchExpr(id.ToString().ToUpperInvariant()));
        var byName = HyperVService.SwitchExpr("LAB[1]");
        Assert.Contains("Where-Object Name -eq 'LAB[1]'", byName);        // literal match: [1] is not a wildcard
        Assert.Contains("Err_SwitchNotUnique", byName);                     // namesakes: nothing is touched
        Assert.DoesNotContain("Get-VMSwitch -Name", byName);
    }

    [Fact]
    public async Task A_switch_name_already_used_is_refused()
    {
        var runner = new FakePowerShellRunner(_ => "");
        var hv = new HyperVService(runner);
        await hv.CreateInternalSwitchAsync("LAB");
        await hv.CreatePrivateSwitchAsync("LAB");
        await hv.CreateExternalSwitchAsync("LAB", "Ethernet");
        Assert.All(runner.Scripts, s => Assert.Contains("##Err_SwitchExists|LAB", s));
        Assert.All(runner.Scripts, s => Assert.True(s.IndexOf("Err_SwitchExists", StringComparison.Ordinal)
                                                   < s.IndexOf("New-VMSwitch", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Connection_sharing_refuses_a_switch_that_has_a_nat()
    {
        var (vm, hv, _, _) = Create();
        await vm.RefreshAsync();
        vm.IcsPublicAdapter = vm.NetworkAdapters[1];
        vm.IcsSwitch = "LAB";
        await vm.EnableIcsCommand.ExecuteAsync(null);
        Assert.DoesNotContain(hv.Calls, c => c.StartsWith("ics-on"));

        hv.Switches.Add(new VirtualSwitch { Name = "DHCP", SwitchType = "Internal" });
        await vm.RefreshAsync();
        vm.IcsSwitch = "DHCP";
        await vm.EnableIcsCommand.ExecuteAsync(null);
        Assert.Contains("ics-on Wi-Fi DHCP", hv.Calls);
        Assert.True(vm.IsIcsOn);
        await vm.DisableIcsCommand.ExecuteAsync(null);
        Assert.False(vm.IsIcsOn);
    }
}

public class PortForwardServiceTests
{
    private static PortForwardService Service(FakePowerShellRunner runner, params int[] listening) => new(runner)
    {
        ReadEntries = () => [new("0.0.0.0/8080", "192.168.100.20/80"), new("*/2222", "192.168.100.20/22"), new("broken", "x")],
        ListeningPorts = () => listening,
    };

    [Fact]
    public async Task Redirections_are_read_as_windows_stores_them()
        => Assert.Equal([new PortForward("*", 2222, "192.168.100.20", 22), new PortForward("0.0.0.0", 8080, "192.168.100.20", 80)],
                        await Service(new(_ => "")).GetAllAsync());

    [Fact]
    public async Task A_port_that_cannot_be_used_is_refused_before_anything_is_changed()
    {
        var runner = new FakePowerShellRunner(_ => "");
        var service = Service(runner, 443);
        async Task<string> Refused(int port, string address = "192.168.100.20", int target = 80)
            => (await Assert.ThrowsAnyAsync<Exception>(() => service.AddAsync(port, address, target, true))).Message;
        Assert.Equal(LocalizationService.T("PF_ErrAddress"), await Refused(9000, "WEB01"));
        Assert.Equal(LocalizationService.T("PF_ErrPort"), await Refused(0));
        Assert.Equal(LocalizationService.T("PF_ErrPort"), await Refused(9000, target: 70000));
        Assert.Equal(LocalizationService.T("PF_ErrExists", 8080, "192.168.100.20:80"), await Refused(8080));
        Assert.Equal(LocalizationService.T("PF_ErrInUse", 443), await Refused(443));
        Assert.Empty(runner.Scripts);
    }

    [Theory]
    [InlineData("v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=6|LPort=8080|Name=HV-LAB|", true)]
    [InlineData("v2.33|Action=Allow|Active=FALSE|Dir=In|Protocol=6|LPort=8080|Name=HV-LAB|", false)]   // turned off by the user
    [InlineData(null, false)]
    public async Task A_port_is_open_to_the_other_pcs_when_its_rule_is_on(string? rule, bool open)
    {
        var service = new PortForwardService(new FakePowerShellRunner(_ => "")) { ReadFirewallRule = name => name == "HVLAB-PORTPROXY-8080" ? rule : null };
        Assert.Equal(open, await service.IsOpenAsync(8080));
        Assert.False(await service.IsOpenAsync(8081));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_firewall_is_opened_only_when_asked_and_closed_with_the_redirection(bool open)
    {
        var runner = new FakePowerShellRunner(_ => "");
        var service = Service(runner);
        await service.AddAsync(9000, "192.168.100.20", 80, open);
        Assert.Contains("listenport=$port connectaddress=192.168.100.20 connectport=80", runner.Scripts[0]);
        Assert.Contains($"if (${(open ? "true" : "false")}) {{", runner.Scripts[0]);
        await service.RemoveAsync(new PortForward("0.0.0.0", 9000, "192.168.100.20", 80));
        Assert.Contains("delete v4tov4 listenaddress='0.0.0.0' listenport=9000", runner.Scripts[1]);
        Assert.Contains("Remove-NetFirewallRule -Name 'HVLAB-PORTPROXY-9000'", runner.Scripts[1]);
    }
}

public class NetworkScriptTests
{
    [Fact]
    public async Task A_nat_is_never_created_without_its_gateway()
    {
        var runner = new FakePowerShellRunner(_ => "");
        await new NatService(runner).CreateNatNetworkAsync("LAB", "NAT", "172.31.254.14", 28);
        var script = runner.Scripts.Single();
        int At(string text) { var i = script.IndexOf(text, StringComparison.Ordinal); Assert.True(i >= 0, text); return i; }
        Assert.True(At("##Err_NatAddress|") < At("New-NetIPAddress -IPAddress $gatewayIP"));   // another address: refused first
        Assert.True(At("##Err_NatExists|") < At("Remove-NetNat"));                            // a NAT in use is never replaced
        Assert.True(At("New-NetIPAddress -IPAddress $gatewayIP") < At("New-NetNat -Name"));
        Assert.True(At("New-NetNat -Name") < At("Remove-NetIPAddress -IPAddress $address"));  // the old address goes last
        Assert.Contains("'172.31.254.0'", script);
        Assert.Contains("'255.255.255.240'", script);
        Assert.Contains("$replace      = $false", script);
    }

    [Fact]
    public async Task Switch_type_change_rolls_back_on_failure()
    {
        var runner = new FakePowerShellRunner(_ => "");
        await new HyperVService(runner).ChangeSwitchTypeAsync("LAB", "External", "Wi-Fi");
        var script = runner.Scripts.Single();
        Assert.Contains("Set-VMSwitch -VMSwitch $sw -NetAdapterName $adapter -AllowManagementOS $true", script);
        Assert.Contains("Restore-HostIps", script);
        Assert.Contains("throw $failure", script);
        await Assert.ThrowsAsync<ArgumentException>(() => new HyperVService(runner).ChangeSwitchTypeAsync("LAB", "Bogus", null));
        await Assert.ThrowsAsync<ArgumentException>(() => new HyperVService(runner).ChangeSwitchTypeAsync("LAB", "External", null));
    }

    [Fact]
    public async Task Connection_sharing_uses_hnetcfg_public_then_private()
    {
        var runner = new FakePowerShellRunner(_ => "");
        await new HyperVService(runner).EnableIcsAsync("Wi-Fi", "LAB");
        var script = runner.Scripts.Single();
        Assert.Contains("HNetCfg.HNetShare", script);
        Assert.Contains("'vEthernet (LAB)'", script);
        Assert.True(script.IndexOf("EnableSharing(0)", StringComparison.Ordinal) < script.IndexOf("EnableSharing(1)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Hostile_names_never_reach_a_double_quoted_string()
    {
        var runner = new FakePowerShellRunner(_ => "");
        await new HyperVService(runner).EnableIcsAsync("Wi-Fi $(calc) 'x'", "LAB\"$(calc)");
        var script = runner.Scripts.Single();
        Assert.Contains("$publicName  = 'Wi-Fi $(calc) ''x'''", script);
        Assert.Contains("$privateName = 'vEthernet (LAB\"$(calc))'", script);
        Assert.DoesNotContain("throw \"##Err_IcsNoConnection|Wi-Fi", script);
        Assert.Contains("throw \"##Err_IcsNoConnection|$publicName\"", script);
    }

    [Fact]
    public void Trunk_vlan_list_is_a_single_quoted_literal()
    {
        var before = new VmSettings();
        var after = before.Clone();
        after.VlanMode = VmSettings.VlanTrunk;
        after.AllowedVlans = "10,20'; calc; '";
        var line = Assert.Single(HyperVService.SettingsScript(before, after), l => l.Contains("-Trunk"));
        // 10,20';calc;'  →  each ' doubled inside the literal: the quote never closes it
        Assert.Contains("-AllowedVlanIdList '10,20'';calc;''' -ErrorAction Stop", line);
    }
}
