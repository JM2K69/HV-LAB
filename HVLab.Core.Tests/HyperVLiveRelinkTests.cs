using HVLab.Services;

namespace HVLab.Core.Tests;

/// <summary>
/// HVLab-Relink-Cli on real Hyper-V objects (HVLAB_LIVE=2, elevated): a VM of a lab (VM group) with a checkpoint taken while
/// it ran, on a differencing disk, is copied to a "recovered" folder, removed from Hyper-V with its group, and its base
/// moves; the tool imports it back into its recreated group, keeps the checkpoint memory (same processor), and the VM
/// starts. Then the base moves again and the repair of the registered VM restores the link. Only HVLT-* objects are touched.
/// </summary>
[Collection("Hyper-V changes")]
public class HyperVLiveRelinkTests
{
    private static readonly PowerShellRunner Ps = new();
    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HV-LAB", "livetests");

    /// <summary>What the tool printed, kept for a look after the run.</summary>
    private static readonly string Transcript = Path.Combine(Folder, "relink.log");

    [LiveChangeFact]
    public Task A_recovered_vm_whose_base_moved_is_imported_then_repaired_and_starts() => RecoverAsync(labExists: false);

    /// <summary>This host already has a lab of that name: the VM joins it, and the group of the other PC does not stay beside.</summary>
    [LiveChangeFact]
    public Task A_recovered_vm_joins_the_lab_of_the_same_name() => RecoverAsync(labExists: true);

    private static async Task RecoverAsync(bool labExists)
    {
        var tag  = Guid.NewGuid().ToString("N")[..6];
        var root = Path.Combine(Folder, $"relink-{tag}");
        var name = $"HVLT-RL-{tag}";
        var sw   = $"HVLT-RLSW-{tag}";
        var lab  = $"HVLT-RLLAB-{tag}";
        var baseName = $"BASE_HVLT_{tag}_1.vhdx";
        string a = Path.Combine(root, "A"), b = Path.Combine(root, "B"), c = Path.Combine(root, "C"),
               v = Path.Combine(root, "V"), r = Path.Combine(root, "Recovered");
        File.WriteAllText(Transcript, "");
        string E(string s) => PowerShellRunner.Esc(s);
        try
        {
            // A lab VM on a base in A, with a checkpoint taken while it ran (memory saved); its folder copied to
            // Recovered; then the VM, its group, its switch and its original folder disappear, and the base moves to B
            await Ps.RunAsync($$"""
                New-Item -ItemType Directory -Force '{{E(a)}}', '{{E(b)}}', '{{E(c)}}', '{{E(v)}}', '{{E(r)}}' | Out-Null
                New-VHD -Path '{{E(Path.Combine(a, baseName))}}' -SizeBytes 1GB -Dynamic -ErrorAction Stop | Out-Null
                New-VMSwitch -Name '{{E(sw)}}' -SwitchType Private -ErrorAction Stop | Out-Null
                $vm = New-VM -Name '{{E(name)}}' -Path '{{E(v)}}' -Generation 2 -MemoryStartupBytes 512MB -NoVHD -SwitchName '{{E(sw)}}' -ErrorAction Stop
                Set-VM -VM $vm -CheckpointType Standard -AutomaticCheckpointsEnabled $false -ErrorAction Stop
                $disks = Join-Path '{{E(v)}}' '{{E(name)}}\Virtual Hard Disks'
                New-Item -ItemType Directory -Force $disks | Out-Null
                New-VHD -Path "$disks\{{E(name)}}.vhdx" -ParentPath '{{E(Path.Combine(a, baseName))}}' -Differencing -ErrorAction Stop | Out-Null
                Add-VMHardDiskDrive -VM $vm -Path "$disks\{{E(name)}}.vhdx" -ErrorAction Stop
                Add-VMGroupMember -VMGroup (New-VMGroup -Name '{{E(lab)}}' -GroupType VMCollectionType -ErrorAction Stop) -VM $vm -ErrorAction Stop
                Start-VM -VM $vm -ErrorAction Stop
                Start-Sleep -Seconds 3
                Checkpoint-VM -VM $vm -SnapshotName cp1 -ErrorAction Stop
                Stop-VM -VM $vm -TurnOff -Force -ErrorAction Stop
                Copy-Item (Join-Path '{{E(v)}}' '{{E(name)}}') '{{E(r)}}' -Recurse -ErrorAction Stop
                Remove-VM -VM $vm -Force -ErrorAction Stop
                Remove-VMGroup -Name '{{E(lab)}}' -Force -ErrorAction Stop
                Remove-VMSwitch -Name '{{E(sw)}}' -Force -ErrorAction Stop
                Remove-Item '{{E(v)}}' -Recurse -Force -ErrorAction Stop
                Move-Item '{{E(Path.Combine(a, baseName))}}' '{{E(b)}}' -ErrorAction Stop
                """, timeout: TimeSpan.FromMinutes(5));

            var service = new VmRelinkService(Ps);

            // Without --apply: the plan, nothing imported
            var (code, text) = await Run(service, ["import", r, "--bases", b], b);
            Assert.Equal(RelinkCommand.ExitOk, code);
            Assert.Contains(Path.Combine(b, baseName), text);
            Assert.Contains(LocalizationService.T("RLK_Ready"), text);
            Assert.Contains(LocalizationService.T("RLK_Group", lab), text);
            Assert.DoesNotContain(LocalizationService.T("RLK_Memory", "cp1"), text);   // same processor: the memory stays
            Assert.Equal("0", await Count($"@(Get-VM | Where-Object Name -eq '{E(name)}').Count"));

            if (labExists)
            {
                var here = await Count($"(New-VMGroup -Name '{E(lab)}' -GroupType VMCollectionType -ErrorAction Stop).InstanceId.Guid");
                (code, text) = await Run(service, ["import", r, "--bases", b, "--apply"], b);
                Assert.True(code == RelinkCommand.ExitOk, text);
                Assert.Equal(here, await Count($"(Get-VM -Name '{E(name)}').Groups.InstanceId.Guid"));
                Assert.Equal("1", await Count($"@(Get-VMGroup | Where-Object Name -eq '{E(lab)}').Count"));
                return;
            }

            // --apply: link restored, VM registered in place, back in its recreated lab group, with its checkpoint and
            // its memory, its card disconnected; it starts
            (code, text) = await Run(service, ["import", r, "--bases", b, "--apply"], b);
            Assert.True(code == RelinkCommand.ExitOk, text);
            Assert.Contains(LocalizationService.T("RLK_Imported", name), text);
            Assert.Equal("Saved", await Count($"\"$((Get-VMSnapshot -VMName '{E(name)}').State)\""));
            Assert.Equal(lab, await Count($"(Get-VM -Name '{E(name)}').Groups.Name"));
            Assert.Equal("Running", await Count($"Start-VM -Name '{E(name)}' -ErrorAction Stop; Start-Sleep 2; \"$((Get-VM -Name '{E(name)}').State)\""));
            await Ps.RunAsync($"Stop-VM -Name '{E(name)}' -TurnOff -Force -ErrorAction Stop");

            // The base moves again: the registered VM is repaired (only this VM: the host's other VMs are never touched)
            await Ps.RunAsync($"Move-Item '{E(Path.Combine(b, baseName))}' '{E(c)}' -ErrorAction Stop");
            (code, text) = await Run(service, ["repair", "--vm", name, "--bases", c, "--apply"], c);
            Assert.True(code == RelinkCommand.ExitOk, text);
            Assert.Contains(LocalizationService.T("RLK_SummaryRepair", 1, 0), text);
            Assert.Equal("Running", await Count($"Start-VM -Name '{E(name)}' -ErrorAction Stop; Start-Sleep 2; \"$((Get-VM -Name '{E(name)}').State)\""));

            // A base of another identity is refused by Hyper-V, never forced
            await Ps.RunAsync($$"""
                Stop-VM -Name '{{E(name)}}' -TurnOff -Force -ErrorAction Stop
                Move-Item '{{E(Path.Combine(c, baseName))}}' '{{E(a)}}' -ErrorAction Stop
                New-VHD -Path '{{E(Path.Combine(b, baseName))}}' -SizeBytes 1GB -Dynamic -ErrorAction Stop | Out-Null
                """);
            (code, text) = await Run(service, ["repair", "--vm", name, "--bases", b, "--apply"], b);
            Assert.Equal(RelinkCommand.ExitFailed, code);
            Assert.Contains(LocalizationService.T("RLK_SummaryRepair", 0, 1), text);
        }
        finally
        {
            await Ps.RunAsync($$"""
                Get-VM | Where-Object Name -eq '{{E(name)}}' | ForEach-Object { Stop-VM -VM $_ -TurnOff -Force -ErrorAction SilentlyContinue; Remove-VM -VM $_ -Force }
                Get-VMSwitch | Where-Object Name -eq '{{E(sw)}}' | Remove-VMSwitch -Force
                Get-VMGroup -ErrorAction SilentlyContinue | Where-Object Name -eq '{{E(lab)}}' | Remove-VMGroup -Force
                Remove-Item -LiteralPath '{{E(root)}}' -Recurse -Force -ErrorAction SilentlyContinue
                """);
        }
    }

    private static async Task<(int Code, string Text)> Run(IVmRelinkService service, string[] args, string defaultBases)
    {
        var (options, error) = RelinkOptions.Parse(args);
        Assert.Null(error);
        var output = new StringWriter();
        var code = await new RelinkCommand(service, output).RunAsync(options!, defaultBases);
        File.AppendAllText(Transcript, $"> HVLab-Relink-Cli {string.Join(' ', args)}{Environment.NewLine}{output}(exit {code}){Environment.NewLine}{Environment.NewLine}");
        return (code, output.ToString());
    }

    private static async Task<string> Count(string script)
        => (await Ps.RunAsync(script)).Trim().Split('\n').Last().Trim();
}
