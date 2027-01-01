using System.Security.Principal;
using HVLab.Models;
using HVLab.Services;
using HVLab.Services.Wmi;

namespace HVLab.Core.Tests;

/// <summary>
/// Runs only with HVLAB_LIVE=2 or 3, elevated, on a Hyper-V host (never in CI). These tests CHANGE the host: they
/// create and delete their own HVLT-* VMs, switches and NAT, nothing else, and clean up even when they fail.
/// </summary>
public sealed class LiveChangeFactAttribute : FactAttribute
{
    public LiveChangeFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("HVLAB_LIVE") is not ("2" or "3"))
            Skip = "Hyper-V live test that changes the host: set HVLAB_LIVE=2 and run elevated";
        else if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
            Skip = "Hyper-V live test: needs elevation";
    }
}

[CollectionDefinition("Hyper-V changes", DisableParallelization = true)]
public sealed class HyperVChangesCollection;

/// <summary>Round trips on real Hyper-V objects: power, settings, checkpoints, delete, NAT, switch type, namesakes.</summary>
[Collection("Hyper-V changes")]
public class HyperVLiveChangeTests
{
    private static readonly HyperVWmi Wmi = new();
    private static readonly PowerShellRunner Ps = new();
    private static readonly HyperVService Hv = new(Ps, Wmi);
    private static readonly NatService Nat = new(Ps, Wmi);

    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HV-LAB", "livetests");

    private static string Unique(string prefix) => $"{prefix}-{Guid.NewGuid().ToString("N")[..6]}";

    private static async Task<VirtualMachine?> FindAsync(string name)
        => (await Hv.GetVirtualMachinesAsync()).SingleOrDefault(v => v.Name == name);

    /// <summary>Removes the HVLT objects of a test, whatever state the test left them in.</summary>
    private static async Task CleanupAsync(string? vm = null, string? sw = null, string? nat = null)
    {
        if (vm is not null)
            await Ps.RunAsync($"Get-VM | Where-Object Name -eq '{PowerShellRunner.Esc(vm)}' | ForEach-Object {{ " +
                              "Stop-VM -VM $_ -TurnOff -Force -ErrorAction SilentlyContinue; Remove-VM -VM $_ -Force }; " +
                              $"Remove-Item -LiteralPath (Join-Path '{PowerShellRunner.Esc(Folder)}' '{PowerShellRunner.Esc(vm)}') -Recurse -Force -ErrorAction SilentlyContinue");
        if (nat is not null) await Ps.RunAsync($"Remove-NetNat -Name '{nat}' -Confirm:$false -ErrorAction SilentlyContinue");
        if (sw is not null) await Ps.RunAsync($"Remove-VMSwitch -Name '{sw}' -Force -ErrorAction SilentlyContinue");
    }

    [LiveChangeFact]
    public async Task A_vm_goes_through_power_settings_checkpoints_and_delete()
    {
        var sw = Unique("HVLT-SW"); var name = Unique("HVLT-VM");
        try
        {
            await Hv.CreatePrivateSwitchAsync(sw);
            await Hv.CreateBlankVmAsync(name, sw, 512, 1, 2, Folder, 1, secureBoot: false);
            var vm = await FindAsync(name) ?? throw new Xunit.Sdk.XunitException("VM not created");
            Assert.Equal("Off", vm.State);

            // Settings round trip, by GUID
            var before = await Hv.GetVmSettingsAsync(vm.Id);
            var after = before.Clone();
            after.ProcessorCount = 2;
            await Hv.SetVmSettingsAsync(vm.Id, before, after);
            Assert.Equal(2, (await Hv.GetVmSettingsAsync(vm.Id)).ProcessorCount);

            // Tags: written into the notes by GUID, read back through WMI
            await Hv.SetNotesAsync(vm.Id, VmNotes.WithTags(vm.Notes, ["web", "prod'1"]));
            Assert.Equal(["web", "prod'1"], (await FindAsync(name))!.Tags);

            // Checkpoints: create, rename, apply, remove
            await Hv.CreateCheckpointAsync(vm.Id, "cp1");
            var cp = Assert.Single(await Hv.GetCheckpointsAsync(vm.Id), c => !c.IsNow);
            await Hv.RenameCheckpointAsync(vm.Id, cp.Id, "cp1-renamed");
            await Hv.ApplyCheckpointAsync(vm.Id, cp.Id);
            Assert.Contains(await Hv.GetCheckpointsAsync(vm.Id), c => c.Name == "cp1-renamed");
            await Hv.RemoveCheckpointAsync(vm.Id, cp.Id, false);
            Assert.DoesNotContain(await Hv.GetCheckpointsAsync(vm.Id), c => !c.IsNow);

            // Power through WMI: start, save, start again (restore), turn off
            await Hv.PowerAsync(vm.Id, VmPowerAction.Start);
            Assert.Equal("Running", (await FindAsync(name))!.State);
            await Hv.PowerAsync(vm.Id, VmPowerAction.Save);
            Assert.Equal("Saved", (await FindAsync(name))!.State);
            await Hv.PowerAsync(vm.Id, VmPowerAction.Start);
            await Hv.PowerAsync(vm.Id, VmPowerAction.TurnOff);
            Assert.Equal("Off", (await FindAsync(name))!.State);

            // Delete with its disk
            var plan = await Hv.GetDeletePlanAsync(vm.Id);
            Assert.Contains(plan.Files, f => f.EndsWith($"{name}.vhdx", StringComparison.OrdinalIgnoreCase));
            await Hv.RemoveVMAsync(vm.Id, plan.Files);
            Assert.Null(await FindAsync(name));
            Assert.All(plan.Files, f => Assert.False(File.Exists(f)));
        }
        finally { await CleanupAsync(vm: name, sw: sw); }
    }

    [LiveChangeFact]
    public async Task A_namesake_is_refused_and_the_existing_vm_is_kept()
    {
        var sw = Unique("HVLT-SW"); var name = Unique("HVLT-VM");
        try
        {
            await Hv.CreatePrivateSwitchAsync(sw);
            await Hv.CreateBlankVmAsync(name, sw, 512, 1, 2, Folder, 1, secureBoot: false);
            var first = await FindAsync(name) ?? throw new Xunit.Sdk.XunitException("VM not created");

            var error = await Assert.ThrowsAsync<PowerShellException>(() => Hv.CreateBlankVmAsync(name, sw, 512, 1, 2, Folder, 1));
            Assert.Contains(name, error.Message);
            // The cleanup of the failed creation never touches the VM that existed before
            Assert.Equal(first.Id, (await FindAsync(name))?.Id);
        }
        finally { await CleanupAsync(vm: name, sw: sw); }
    }

    [LiveChangeFact]
    public async Task A_nat_network_outside_a_24_gets_its_masked_prefix()
    {
        var sw = Unique("HVLT-IN"); var nat = Unique("HVLT-NAT");
        try
        {
            await Hv.CreateInternalSwitchAsync(sw);
            await Nat.CreateNatNetworkAsync(sw, nat, "172.31.254.14", 28);
            var created = Assert.Single(await Nat.GetNatNetworksAsync(), n => n.Name == nat);
            Assert.Equal("172.31.254.0/28", created.InternalIPInterfaceAddressPrefix);
            await Nat.RemoveNatNetworkAsync(nat);
            Assert.DoesNotContain(await Nat.GetNatNetworksAsync(), n => n.Name == nat);
        }
        finally { await CleanupAsync(sw: sw, nat: nat); }
    }

    [LiveChangeFact]
    public async Task A_group_goes_with_its_last_vm()
    {
        var sw = Unique("HVLT-SW"); var group = Unique("HVLT-GRP"); string a = Unique("HVLT-GA"), b = Unique("HVLT-GB");
        async Task<string> Members() => string.Join(",", (await Hv.GetVirtualMachinesAsync()).Where(v => v.GroupName == group).Select(v => v.Name).Order());
        async Task<string> Groups() => (await Ps.RunAsync($"@(Get-VMGroup | Where-Object Name -eq '{group}').Count")).Trim();
        try
        {
            await Hv.CreatePrivateSwitchAsync(sw);
            foreach (var name in new[] { a, b }) await Hv.CreateBlankVmAsync(name, sw, 512, 1, 2, Folder, 1, secureBoot: false);

            // One VM leaves and comes back, then both leave: the same PowerShell session still sees the old members
            await Hv.AddToGroupAsync(group, [a, b]);
            await Hv.RemoveFromGroupsAsync([a]);
            Assert.Equal((b, "1"), (await Members(), await Groups()));
            await Hv.AddToGroupAsync(group, [a, b]);
            Assert.Equal(($"{a},{b}", "1"), (await Members(), await Groups()));
            await Hv.RemoveFromGroupsAsync([a, b]);
            Assert.Equal(("", "0"), (await Members(), await Groups()));

            // Deleted VMs: the group stays for the one that is left, and goes with it
            await Hv.AddToGroupAsync(group, [a, b]);
            await Hv.RemoveVMAsync(a, (await Hv.GetDeletePlanAsync(a)).Files);
            Assert.Equal((b, "1"), (await Members(), await Groups()));
            await Hv.RemoveVMAsync(b, (await Hv.GetDeletePlanAsync(b)).Files);
            Assert.Equal("0", await Groups());
        }
        finally
        {
            await CleanupAsync(vm: a); await CleanupAsync(vm: b, sw: sw);
            await Ps.RunAsync($"Get-VMGroup | Where-Object Name -eq '{group}' | Remove-VMGroup -Force -ErrorAction SilentlyContinue");
        }
    }

    private static async Task<string> HostAddressesOf(string sw) => (await Ps.RunAsync(
        $"(Get-NetIPAddress -InterfaceAlias 'vEthernet ({sw})' -AddressFamily IPv4 | Where-Object IPAddress -notlike '169.254.*' | Sort-Object IPAddress).IPAddress -join ','")).Trim();

    /// <summary>"yes" once the host has its route to the subnet: Windows adds it a few seconds after the address.</summary>
    private static async Task<string> ReachesAsync(string prefix, string sw) => (await Ps.RunAsync(
        $"for ($i = 0; $i -lt 30; $i++) {{ if (Get-NetRoute -InterfaceAlias 'vEthernet ({sw})' -DestinationPrefix '{prefix}' -ErrorAction SilentlyContinue) " +
        "{ 'yes'; break }; Start-Sleep -Milliseconds 500 }")).Trim();

    [LiveChangeFact]
    public async Task A_nat_always_has_its_gateway_on_the_host()
    {
        var sw = Unique("HVLT-IN"); var other = Unique("HVLT-IN2"); var nat = Unique("HVLT-NAT");
        try
        {
            await Hv.CreateInternalSwitchAsync(sw);
            await Nat.CreateNatNetworkAsync(sw, nat, "172.31.254.17", 28);
            Assert.Equal(sw, Assert.Single(await Nat.GetNatNetworksAsync(), n => n.Name == nat).SwitchName);

            // The same subnet on another switch: the NAT in use is kept, and the other card gets no address
            await Hv.CreateInternalSwitchAsync(other);
            var taken = await Assert.ThrowsAsync<PowerShellException>(() => Nat.CreateNatNetworkAsync(other, nat + "-2", "172.31.254.18", 28));
            Assert.Contains(nat, taken.Message);
            Assert.Equal("", await HostAddressesOf(other));

            // The deleted NAT leaves its address: refused, then replaced on demand, in the same subnet and out of it
            await Nat.RemoveNatNetworkAsync(nat);
            var refused = await Assert.ThrowsAsync<PowerShellException>(() => Nat.CreateNatNetworkAsync(sw, nat, "172.31.254.30", 28));
            Assert.Contains("172.31.254.17", refused.Message);
            Assert.DoesNotContain(await Nat.GetNatNetworksAsync(), n => n.Name == nat);
            foreach (var (gateway, prefix) in new[] { ("172.31.254.30", "172.31.254.16/28"), ("172.31.254.33", "172.31.254.32/28") })
            {
                await Nat.CreateNatNetworkAsync(sw, nat, gateway, 28, replaceAddress: true);
                Assert.Equal(gateway, await HostAddressesOf(sw));
                Assert.Equal(sw, Assert.Single(await Nat.GetNatNetworksAsync(), n => n.Name == nat).SwitchName);
                Assert.Equal("yes", await ReachesAsync(prefix, sw));
                Assert.Equal(gateway, await HostAddressesOf(sw));    // still there once Windows has checked it
                await Nat.RemoveNatNetworkAsync(nat);
            }

            // A NAT Windows refuses (its name is taken) leaves the card as it was
            await Nat.CreateNatNetworkAsync(sw, nat, "172.31.254.33", 28);
            await Assert.ThrowsAsync<PowerShellException>(() => Nat.CreateNatNetworkAsync(other, nat, "172.31.254.65", 28));
            Assert.Equal("", await HostAddressesOf(other));

            // Same failure while replacing: the card keeps the address it had, and its route
            await Ps.RunAsync($"New-NetIPAddress -InterfaceAlias 'vEthernet ({other})' -IPAddress 172.31.254.66 -PrefixLength 28 | Out-Null");
            await Assert.ThrowsAsync<PowerShellException>(() => Nat.CreateNatNetworkAsync(other, nat, "172.31.254.65", 28, replaceAddress: true));
            Assert.Equal("172.31.254.66", await HostAddressesOf(other));
            Assert.Equal("yes", await ReachesAsync("172.31.254.64/28", other));
        }
        finally { await CleanupAsync(sw: sw, nat: nat); await CleanupAsync(sw: other, nat: nat + "-2"); }
    }

    [LiveChangeFact]
    public async Task A_redirected_port_answers_then_closes()
    {
        // The target is a server of the test itself, on loopback: no guest needed
        using var server = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        server.Start();
        var target = ((System.Net.IPEndPoint)server.LocalEndpoint).Port;
        var ports = new PortForwardService(Ps);
        var used = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(e => e.Port).ToHashSet();
        var port = Enumerable.Range(18080, 200).First(p => !used.Contains(p));
        var rule = $"@(Get-NetFirewallRule -Name '{PortForwardService.RuleName(port)}' -ErrorAction SilentlyContinue).Count";
        try
        {
            await ports.AddAsync(port, "127.0.0.1", target, openFirewall: true);
            var added = Assert.Single(await ports.GetAllAsync(), f => f.ListenPort == port);
            Assert.Equal(("127.0.0.1", target), (added.TargetAddress, added.TargetPort));
            Assert.Equal("1", (await Ps.RunAsync(rule)).Trim());

            var accept = server.AcceptTcpClientAsync();
            using (var client = new System.Net.Sockets.TcpClient())
            {
                await client.ConnectAsync(HostNetwork.Addresses()[0], port).WaitAsync(TimeSpan.FromSeconds(5));
                using var accepted = await accept.WaitAsync(TimeSpan.FromSeconds(5));
                await accepted.GetStream().WriteAsync("lab"u8.ToArray());
                var answer = new byte[3];
                await client.GetStream().ReadExactlyAsync(answer).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal("lab"u8.ToArray(), answer);
            }
            Assert.Equal(LocalizationService.T("PF_ErrExists", port, $"127.0.0.1:{target}"),
                         (await Assert.ThrowsAsync<InvalidOperationException>(() => ports.AddAsync(port, "127.0.0.1", 80, false))).Message);
        }
        finally { await ports.RemoveAsync(new PortForward("0.0.0.0", port, "127.0.0.1", target)); }
        Assert.DoesNotContain(await ports.GetAllAsync(), f => f.ListenPort == port);
        Assert.Equal("0", (await Ps.RunAsync(rule)).Trim());
    }

    [LiveChangeFact]
    public async Task Switch_namesakes_are_never_touched_by_name()
    {
        var name = Unique("HVLT-DUP");
        try
        {
            await Hv.CreatePrivateSwitchAsync(name);
            var refused = await Assert.ThrowsAsync<PowerShellException>(() => Hv.CreatePrivateSwitchAsync(name));
            Assert.Contains(name, refused.Message);

            // A namesake made outside HV-LAB: Hyper-V allows it
            await Ps.RunAsync($"New-VMSwitch -Name '{name}' -SwitchType Private -ErrorAction Stop | Out-Null");
            var twins = (await Hv.GetVirtualSwitchesAsync()).Where(s => s.Name == name).ToList();
            Assert.Equal(2, twins.Count);
            await Assert.ThrowsAsync<PowerShellException>(() => Hv.RemoveVSwitchAsync(name));
            Assert.Equal(2, (await Hv.GetVirtualSwitchesAsync()).Count(s => s.Name == name));

            // By GUID: that switch and no other
            await Hv.ChangeSwitchTypeAsync(twins[0].Id, "Internal", null);
            Assert.Equal("Internal", (await Hv.GetVirtualSwitchesAsync()).Single(s => s.Id == twins[0].Id).SwitchType);
            await Hv.RemoveVSwitchAsync(twins[0].Id);
            Assert.Equal(twins[1].Id, Assert.Single(await Hv.GetVirtualSwitchesAsync(), s => s.Name == name).Id);
        }
        finally { await CleanupAsync(sw: name); }   // by name on purpose: removes every HVLT namesake left
    }

    [LiveChangeFact]
    public async Task Host_cards_go_on_vlans_and_show_on_their_switch()
    {
        var sw = Unique("HVLT-HOST"); var card = Unique("HVLT-NIC");
        try
        {
            await Hv.CreateInternalSwitchAsync(sw);                  // with its own host card, untagged
            var swId = Assert.Single(await Hv.GetVirtualSwitchesAsync(), s => s.Name == sw).Id;
            await Hv.AddHostAdapterAsync(swId, card, 42, dhcp: false);
            var added = Assert.Single(await Hv.GetHostAdaptersAsync(), c => c.Name == card);
            Assert.Equal((sw, 42, "Access", false), (added.SwitchName, added.VlanId, added.VlanMode, added.Dhcp));
            Assert.Equal($"vEthernet ({card})", added.Alias);
            Assert.Equal([0, 42], Assert.Single(await Hv.GetVirtualSwitchesAsync(), s => s.Name == sw).HostVlans);   // WMI
            var refused = await Assert.ThrowsAsync<PowerShellException>(() => Hv.AddHostAdapterAsync(swId, card, 43, dhcp: true));
            Assert.Contains(card, refused.Message);

            await Hv.SetHostAdapterVlanAsync(added.Id, 0);
            await Hv.SetHostAdapterDhcpAsync(added.Id, true);
            var changed = Assert.Single(await Hv.GetHostAdaptersAsync(), c => c.Name == card);
            Assert.Equal((0, "Untagged", true), (changed.VlanId, changed.VlanMode, changed.Dhcp));

            await Hv.RemoveHostAdapterAsync(added.Id);
            Assert.DoesNotContain(await Hv.GetHostAdaptersAsync(), c => c.Name == card);
        }
        finally
        {
            await Ps.RunAsync($"Get-VMNetworkAdapter -ManagementOS | Where-Object Name -eq '{card}' | " +
                              "Remove-VMNetworkAdapter -Confirm:$false -ErrorAction SilentlyContinue");
            await CleanupAsync(sw: sw);
        }
    }

    [LiveChangeFact]
    public void A_data_folder_prepared_by_someone_else_is_hardened_and_cleaned()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), Unique("HVLT-DATA"));
        var target = Directory.CreateTempSubdirectory("hvlt-target-").FullName;
        try
        {
            // As a standard user could leave it: ProgramData's inherited permissions, a settings file, logs as a link
            Directory.CreateDirectory(Path.Combine(folder, "settings"));
            File.WriteAllText(Path.Combine(folder, "settings", "planted.json"), "{}");
            File.WriteAllText(Path.Combine(target, "keep.txt"), "x");
            Directory.CreateSymbolicLink(Path.Combine(folder, "logs"), target);

            AppData.Secure(folder);
            Assert.True(FolderSecurity.IsHardened(folder));
            Assert.False(Directory.Exists(Path.Combine(folder, "settings")));
            Assert.False(Directory.Exists(Path.Combine(folder, "logs")));
            Assert.True(File.Exists(Path.Combine(target, "keep.txt")));          // the link was removed, its target never entered

            // Once hardened, it is trusted: what the app wrote stays
            Directory.CreateDirectory(Path.Combine(folder, "logs"));
            AppData.Secure(folder);
            Assert.True(Directory.Exists(Path.Combine(folder, "logs")));
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            Directory.Delete(target, recursive: true);
        }
    }

    [LiveChangeFact]
    public async Task A_switch_changes_type_and_back()
    {
        var sw = Unique("HVLT-TYPE");
        try
        {
            await Hv.CreatePrivateSwitchAsync(sw);
            await Hv.ChangeSwitchTypeAsync(sw, "Internal", null);
            Assert.Equal("Internal", Assert.Single(await Hv.GetVirtualSwitchesAsync(), s => s.Name == sw).SwitchType);
            await Hv.ChangeSwitchTypeAsync(sw, "Private", null);
            Assert.Equal("Private", Assert.Single(await Hv.GetVirtualSwitchesAsync(), s => s.Name == sw).SwitchType);
        }
        finally { await CleanupAsync(sw: sw); }
    }
}
