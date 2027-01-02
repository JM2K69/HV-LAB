using HVLab.Models;
using HVLab.Services;
using HVLab.Services.Wmi;
using HVLab.ViewModels;

namespace HVLab.Core.Tests;

/// <summary>
/// Whole labs on real Hyper-V objects (HVLAB_LIVE=2, elevated), with blank VMs: back to a lab checkpoint, and a lab
/// carried to a folder then imported as on another PC. Only HVLT-* objects are touched.
/// </summary>
[Collection("Hyper-V changes")]
public class HyperVLiveCarryTests
{
    private static readonly HyperVWmi Wmi = new();
    private static readonly PowerShellRunner Ps = new();
    private static readonly HyperVService Hv = new(Ps, Wmi);
    private static readonly NatService Nat = new(Ps, Wmi);
    private static readonly PortForwardService Ports = new(Ps);

    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HV-LAB", "livetests");

    private static string E(string s) => PowerShellRunner.Esc(s);

    private static async Task<List<VirtualMachine>> FindAsync(params string[] names)
        => (await Hv.GetVirtualMachinesAsync()).Where(v => names.Contains(v.Name)).OrderBy(v => v.Name).ToList();

    private static async Task<string> Ask(string script) => (await Ps.RunAsync(script)).Trim().Split('\n').Last().Trim();

    private static async Task CleanupAsync(string[] vms, string sw, string root, string group = "", string nat = "")
        => await Ps.RunAsync($$"""
            foreach ($name in @({{string.Join(", ", vms.Select(v => $"'{E(v)}'"))}})) {
                Get-VM | Where-Object Name -eq $name | ForEach-Object { Stop-VM -VM $_ -TurnOff -Force -ErrorAction SilentlyContinue; Remove-VM -VM $_ -Force }
            }
            Get-VMGroup -ErrorAction SilentlyContinue | Where-Object Name -eq '{{E(group)}}' | Remove-VMGroup -Force
            Get-NetNat -ErrorAction SilentlyContinue | Where-Object Name -eq '{{E(nat)}}' | Remove-NetNat -Confirm:$false
            Get-VMSwitch | Where-Object Name -eq '{{E(sw)}}' | Remove-VMSwitch -Force
            Remove-Item -LiteralPath '{{E(root)}}' -Recurse -Force -ErrorAction SilentlyContinue
            """, timeout: TimeSpan.FromMinutes(5));

    [LiveChangeFact]
    public async Task A_lab_goes_back_to_its_checkpoint_and_starts_again()
    {
        var tag = Guid.NewGuid().ToString("N")[..6];
        var root = Path.Combine(Folder, $"back-{tag}");
        string a = $"HVLT-BA-{tag}", b = $"HVLT-BB-{tag}", sw = $"HVLT-BSW-{tag}";
        try
        {
            await Hv.CreatePrivateSwitchAsync(sw);
            foreach (var name in new[] { a, b }) await Hv.CreateBlankVmAsync(name, sw, 512, 1, 2, root, 1, secureBoot: false);
            await Hv.PowerAsync((await FindAsync(a))[0].Id, VmPowerAction.Start);   // one runs, the other one does not

            var page = new VirtualMachinesViewModel(Hv, new FakeDialogService { PromptAnswer = "lab cp", Option = true })
            {
                SequenceHeartbeatTimeout = TimeSpan.FromSeconds(1),   // no system in these VMs: no heartbeat
            };
            await page.RefreshAsync();
            page.SetSelection(page.VirtualMachines.Where(v => v.Name == a || v.Name == b));
            await page.CheckpointSelectedCommand.ExecuteAsync(null);
            Assert.False(page.HasError, page.ErrorMessage);
            Assert.Equal("Running", (await FindAsync(a))[0].State);

            // What is changed afterwards goes away
            var id = (await FindAsync(b))[0].Id;
            var before = await Hv.GetVmSettingsAsync(id);
            var after = before.Clone();
            after.ProcessorCount = 2;
            await Hv.SetVmSettingsAsync(id, before, after);

            // The Hyper-V module of a warm shell may still say "Running" just after a VM was turned off (livetests\state.log):
            // going back must not start the VM again on that word
            var target = (await FindAsync(a))[0].Id;
            await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Ps.RunAsync($"(Get-VM -Id '{target}').State; Start-Sleep -Milliseconds 300")));
            await Hv.PowerAsync(target, VmPowerAction.TurnOff);
            var said = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Ask($"(Get-VM -Id '{target}').State; Start-Sleep -Milliseconds 300")));
            File.WriteAllText(Path.Combine(Folder, "state.log"), $"turned off; WMI: {(await FindAsync(a))[0].State}; module: {string.Join(", ", said)}");
            await Hv.ApplyCheckpointAsync(target, (await Hv.GetCheckpointsAsync(target)).Single(c => c.Name == "lab cp").Id);
            Assert.NotEqual("Running", (await FindAsync(a))[0].State);
            await Hv.PowerAsync(target, VmPowerAction.Start);

            await page.RestoreSelectedCommand.ExecuteAsync(null);
            Assert.False(page.HasError, page.ErrorMessage);
            Assert.Equal(1, (await Hv.GetVmSettingsAsync(id)).ProcessorCount);
            Assert.All(await FindAsync(a, b), v => Assert.Equal("Running", v.State));
            Assert.Contains(await Hv.GetCheckpointsAsync(id), c => c.Name == "lab cp");   // it can be used again
        }
        finally { await CleanupAsync([a, b], sw, root); }
    }

    /// <summary>
    /// The worst case of the other PC: at the same places as here, a base of the same name built separately, and disks
    /// of the same names. The VMs must come back on the disks and the base of the folder, with their network, their
    /// group and their checkpoint.
    /// </summary>
    [LiveChangeFact]
    public async Task A_carried_lab_is_imported_with_its_own_base_and_its_network()
    {
        var tag = Guid.NewGuid().ToString("N")[..6];
        var root = Path.Combine(Folder, $"carry-{tag}");
        string a = $"HVLT-CA-{tag}", b = $"HVLT-CB-{tag}", sw = $"HVLT-CSW-{tag}", lab = $"HVLT-CLAB-{tag}", nat = $"HVLT-CNAT-{tag}";
        string bases = Path.Combine(root, "bases"), vms = Path.Combine(root, "vms"), usb = Path.Combine(root, "usb");
        var baseName = $"BASE_HVLT_{tag}_1.vhdx";
        var used = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(e => e.Port).ToHashSet();
        var port = Enumerable.Range(18222, 200).First(p => !used.Contains(p));
        try
        {
            await Hv.CreateInternalSwitchAsync(sw);
            await Nat.CreateNatNetworkAsync(sw, nat, "172.31.250.1", 24);
            await Ports.AddAsync(port, "172.31.250.10", 80, openFirewall: true);
            await Ps.RunAsync($$"""
                New-Item -ItemType Directory -Force '{{E(bases)}}', '{{E(vms)}}', '{{E(usb)}}' | Out-Null
                New-VHD -Path '{{E(Path.Combine(bases, baseName))}}' -SizeBytes 1GB -Dynamic -ErrorAction Stop | Out-Null
                $group = New-VMGroup -Name '{{E(lab)}}' -GroupType VMCollectionType -ErrorAction Stop
                foreach ($name in '{{E(a)}}', '{{E(b)}}') {
                    $vm = New-VM -Name $name -Path '{{E(vms)}}' -Generation 2 -MemoryStartupBytes 512MB -NoVHD -SwitchName '{{E(sw)}}' -ErrorAction Stop
                    Set-VM -VM $vm -CheckpointType Standard -AutomaticCheckpointsEnabled $false -ErrorAction Stop
                    $disk = Join-Path '{{E(vms)}}' "$name\Virtual Hard Disks\$name.vhdx"
                    New-Item -ItemType Directory -Force (Split-Path $disk) | Out-Null
                    New-VHD -Path $disk -ParentPath '{{E(Path.Combine(bases, baseName))}}' -Differencing -ErrorAction Stop | Out-Null
                    Add-VMHardDiskDrive -VM $vm -Path $disk -ErrorAction Stop
                    Add-VMGroupMember -VMGroup $group -VM $vm -ErrorAction Stop
                }
                Start-VM -Name '{{E(a)}}' -ErrorAction Stop
                Start-Sleep -Seconds 3
                Checkpoint-VM -Name '{{E(a)}}' -SnapshotName cp1 -ErrorAction Stop
                Stop-VM -Name '{{E(a)}}' -TurnOff -Force -ErrorAction Stop
                """, timeout: TimeSpan.FromMinutes(5));

            var packages = new LabPackageService(Ps, Hv, Nat, Ports);
            var plan = await packages.PlanAsync(lab, await FindAsync(a, b));
            Assert.Empty(plan.Warnings);
            Assert.Equal([new PackageForward(port, "172.31.250.10", 80, true)], Assert.Single(plan.Lab.Switches).Forwards);
            var folder = await packages.ExportAsync(plan, usb);
            Assert.Equal([Path.Combine(folder, "Bases", baseName)], Directory.GetFiles(folder, "BASE_*", SearchOption.AllDirectories));

            // The other PC: none of these VMs, no such network, another base at the same place; the old disks stay there
            await Ports.RemoveAsync(new PortForward("0.0.0.0", port, "172.31.250.10", 80));
            Assert.False(await Ports.IsOpenAsync(port));
            await Ps.RunAsync($$"""
                Remove-VM -Name '{{E(a)}}', '{{E(b)}}' -Force -ErrorAction Stop
                Remove-VMGroup -Name '{{E(lab)}}' -Force -ErrorAction Stop
                Remove-NetNat -Name '{{E(nat)}}' -Confirm:$false -ErrorAction Stop
                Remove-VMSwitch -Name '{{E(sw)}}' -Force -ErrorAction Stop
                Remove-Item '{{E(Path.Combine(bases, baseName))}}' -Force -ErrorAction Stop
                New-VHD -Path '{{E(Path.Combine(bases, baseName))}}' -SizeBytes 1GB -Dynamic -ErrorAction Stop | Out-Null
                """, timeout: TimeSpan.FromMinutes(5));

            var output = new StringWriter();
            var (options, _) = RelinkOptions.Parse(["import", folder, "--bases", bases, "--apply"]);
            var code = await new RelinkCommand(new VmRelinkService(Ps), output, packages).RunAsync(options!, bases);
            File.WriteAllText(Path.Combine(Folder, "carry.log"), output.ToString());
            Assert.True(code == RelinkCommand.ExitOk, output.ToString());
            Assert.Contains(LocalizationService.T("RLK_WrongParent", Path.Combine(bases, baseName)), output.ToString());

            var back = await FindAsync(a, b);
            Assert.Equal([(a, lab, sw), (b, lab, sw)], back.Select(v => (v.Name, v.GroupName, v.SwitchName)));
            Assert.Equal("172.31.250.1", (await Hv.GetHostAddressesAsync())[NatService.HostCard(sw)]);
            Assert.Contains(await Nat.GetNatNetworksAsync(), n => n.Name == nat && n.SwitchName == sw);
            Assert.Contains(new PortForward("0.0.0.0", port, "172.31.250.10", 80), await Ports.GetAllAsync());
            Assert.True(await Ports.IsOpenAsync(port));
            Assert.Equal("Saved", await Ask($"\"$((Get-VMSnapshot -VMName '{E(a)}').State)\""));
            // Every disk, checkpoints included, and every base come from the folder
            var disks = await Ps.RunAsync($$"""
                foreach ($vm in Get-VM -Name '{{E(a)}}', '{{E(b)}}') {
                    foreach ($p in @(@(Get-VMHardDiskDrive -VM $vm) + @(Get-VMSnapshot -VM $vm | Get-VMHardDiskDrive) | ForEach-Object Path | Select-Object -Unique)) {
                        while ($p) { $p; $p = (Get-VHD -Path $p -ErrorAction Stop).ParentPath }
                    }
                }
                """);
            Assert.All(disks.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0),
                       d => Assert.StartsWith(folder + "\\", d, StringComparison.OrdinalIgnoreCase));
            foreach (var vm in back) await Hv.PowerAsync(vm.Id, VmPowerAction.Start);
            Assert.All(await FindAsync(a, b), v => Assert.Equal("Running", v.State));
        }
        finally
        {
            if ((await Ports.GetAllAsync()).FirstOrDefault(f => f.ListenPort == port && f.TargetAddress == "172.31.250.10") is { } forward) await Ports.RemoveAsync(forward);
            await CleanupAsync([a, b], sw, root, lab, nat);
        }
    }
}
