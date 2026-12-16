using System.Text.Json;
using HVLab.Models;
using static HVLab.Services.PowerShellRunner;

namespace HVLab.Services;

/// <summary>Disk chains and VM import, for HVLab-Relink (a separate executable: HV-LAB itself imports no VM).</summary>
public interface IVmRelinkService
{
    /// <summary>The disks under <paramref name="folder"/> whose parent file is missing.</summary>
    Task<List<BrokenLink>> FindBrokenLinksInFolderAsync(string folder);

    /// <summary>The disks of the registered VMs (checkpoints included) whose parent file is missing.</summary>
    Task<List<BrokenLink>> FindBrokenLinksOfRegisteredVmsAsync();

    /// <summary>The VM configurations under <paramref name="folder"/>, checked by Compare-VM (nothing is imported).</summary>
    Task<List<RecoveredVm>> ReadRecoveredVmsAsync(string folder);

    /// <summary>True when a virtual switch with this exact name exists.</summary>
    Task<bool> SwitchExistsAsync(string name);

    /// <summary>The names of the virtual switches of the host.</summary>
    Task<List<string>> GetSwitchNamesAsync();

    /// <summary>
    /// Points <paramref name="disk"/> at <paramref name="parent"/> (Set-VHD -ParentPath). Hyper-V refuses a parent that
    /// is not the disk the differencing disk was made from (identifier mismatch): the link is never forced.
    /// </summary>
    Task RelinkAsync(string disk, string parent);

    /// <summary>
    /// Registers the VM in place (Import-VM, same identifier): a network card whose switch is missing is connected to
    /// <paramref name="switchName"/> or disconnected, a missing ISO is ejected, a disk that moved is taken from
    /// <paramref name="folder"/> by its file name. Returns the name of the imported VM.
    /// </summary>
    Task<string> ImportAsync(string configPath, string folder, string? switchName);
}

public sealed class VmRelinkService(IPowerShellRunner ps) : IVmRelinkService
{
    /// <summary>Virtual disk files (checkpoint disks included).</summary>
    public static readonly string[] DiskExtensions = [".vhdx", ".avhdx", ".vhd", ".avhd"];

    private static readonly TimeSpan LongScript = TimeSpan.FromMinutes(10);

    // ─── Planning (no Hyper-V) ────────────────────────────────────────────────

    /// <summary>
    /// Looks for the missing parent by its file name: in each folder of <paramref name="roots"/> in turn (sub-folders
    /// included), the first folder that has it wins. Two files of that name in the same folder are ambiguous: none is
    /// chosen. Hyper-V checks the identity of the chosen file when the link is made.
    /// </summary>
    public static LinkRepair Plan(BrokenLink link, IReadOnlyList<string> roots)
    {
        var name = Path.GetFileName(link.MissingParent);
        foreach (var root in roots)
        {
            var found = FindByName(name, root, link.Disk);
            if (found.Count == 1) return new LinkRepair(link, found[0], found);
            if (found.Count > 1) return new LinkRepair(link, null, found);
        }
        return new LinkRepair(link, null, []);
    }

    /// <summary>The files named <paramref name="fileName"/> under <paramref name="root"/>; links are never followed.</summary>
    internal static List<string> FindByName(string fileName, string root, string? exclude = null)
    {
        if (string.IsNullOrEmpty(fileName) || fileName.IndexOfAny(['*', '?']) >= 0 || !Directory.Exists(root)) return [];
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            MatchCasing = MatchCasing.CaseInsensitive,
            MatchType = MatchType.Simple,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        try
        {
            return Directory.EnumerateFiles(root, fileName, options)
                            .Where(f => exclude is null || !string.Equals(Path.GetFullPath(f), Path.GetFullPath(exclude), StringComparison.OrdinalIgnoreCase))
                            .Order(StringComparer.OrdinalIgnoreCase)
                            .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>
    /// A VM can be imported when it is not registered yet, every link broken under its folder has its parent, every disk
    /// that moved is found once in <paramref name="folder"/>, and Compare-VM reports nothing it cannot fix.
    /// </summary>
    public static bool CanImport(RecoveredVm vm, IEnumerable<LinkRepair> repairs, string folder)
        => !vm.AlreadyRegistered
           && vm.Issues.All(i => i.Kind != VmIssueKind.Other)
           && vm.Issues.Where(i => i.Kind == VmIssueKind.Disk).All(i => MovedDisk(i, folder) is not null)
           && repairs.Where(r => IsUnder(r.Link.Disk, vm.Folder)).All(r => r.Found);

    /// <summary>The file a moved disk of the VM is taken from: the only one of its name in the recovered folder.</summary>
    public static string? MovedDisk(VmIssue issue, string folder)
    {
        if (issue.Kind != VmIssueKind.Disk || string.IsNullOrEmpty(issue.Path)) return null;
        var found = FindByName(Path.GetFileName(issue.Path), folder);
        return found.Count == 1 ? found[0] : null;
    }

    internal static bool IsUnder(string path, string folder)
        => folder.Length > 0
           && Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar,
                                                StringComparison.OrdinalIgnoreCase);

    /// <summary>The broken links of the disks under the VM's folder.</summary>
    public static List<LinkRepair> RepairsOf(RecoveredVm vm, IEnumerable<LinkRepair> repairs)
        => repairs.Where(r => IsUnder(r.Link.Disk, vm.Folder)).ToList();

    /// <summary>A running (or paused) VM holds its disks: its links are not changed.</summary>
    public static bool IsRunning(BrokenLink link) => link.VmState is "Running" or "Paused";

    // ─── Analysis shared by the window and the console ────────────────────────

    /// <summary>
    /// The VMs of a recovered folder and the broken links of its disks; each missing parent is looked for in the base
    /// folders first, then in the recovered folder (a chain copied with the VM). Nothing is changed.
    /// </summary>
    public static async Task<(List<RecoveredVm> Vms, List<LinkRepair> Repairs)> AnalyzeImportAsync(
        IVmRelinkService service, string folder, IReadOnlyList<string> bases)
    {
        var vms = await service.ReadRecoveredVmsAsync(folder);
        var repairs = (await service.FindBrokenLinksInFolderAsync(folder)).Select(l => Plan(l, [.. bases, folder])).ToList();
        return (vms, repairs);
    }

    /// <summary>The broken links of the registered VMs (only <paramref name="onlyVms"/> when given). Nothing is changed.</summary>
    public static async Task<List<LinkRepair>> AnalyzeRepairAsync(IVmRelinkService service, IReadOnlyList<string> bases,
                                                                  IReadOnlyList<string>? onlyVms = null)
        => (await service.FindBrokenLinksOfRegisteredVmsAsync())
            .Where(l => onlyVms is not { Count: > 0 } || onlyVms.Contains(l.VmName ?? "", StringComparer.OrdinalIgnoreCase))
            .Select(l => Plan(l, bases))
            .ToList();

    // ─── Hyper-V ──────────────────────────────────────────────────────────────

    public async Task<List<BrokenLink>> FindBrokenLinksInFolderAsync(string folder)
    {
        var script = $$"""
            Import-Module Hyper-V -ErrorAction Stop
            $out = foreach ($f in @(Get-ChildItem -LiteralPath '{{Esc(folder)}}' -Recurse -File -ErrorAction SilentlyContinue |
                                    Where-Object { @('.vhdx', '.avhdx', '.vhd', '.avhd') -contains $_.Extension.ToLowerInvariant() })) {
                $vhd = Get-VHD -Path $f.FullName -ErrorAction SilentlyContinue
                if ($vhd -and $vhd.ParentPath -and -not (Test-Path -LiteralPath $vhd.ParentPath)) {
                    [PSCustomObject]@{ Disk = $f.FullName; Parent = $vhd.ParentPath }
                }
            }
            ConvertTo-Json -InputObject @($out) -Compress
            """;
        return ParseLinks(await ps.RunAsync(script, timeout: LongScript));
    }

    public async Task<List<BrokenLink>> FindBrokenLinksOfRegisteredVmsAsync()
    {
        const string script = """
            Import-Module Hyper-V -ErrorAction Stop
            $out = foreach ($vm in @(Get-VM)) {
                $disks = @(@(Get-VMHardDiskDrive -VM $vm) + @(Get-VMSnapshot -VM $vm | Get-VMHardDiskDrive) |
                           Where-Object Path | ForEach-Object Path | Select-Object -Unique)
                $seen = @{}
                foreach ($disk in $disks) {
                    $p = $disk
                    while ($p -and -not $seen.ContainsKey($p.ToLowerInvariant())) {
                        $seen[$p.ToLowerInvariant()] = $true
                        if (-not (Test-Path -LiteralPath $p)) { break }
                        $parent = (Get-VHD -Path $p -ErrorAction SilentlyContinue).ParentPath
                        if ($parent -and -not (Test-Path -LiteralPath $parent)) {
                            [PSCustomObject]@{ Disk = $p; Parent = $parent; Vm = $vm.Name; State = "$($vm.State)" }
                            break
                        }
                        $p = $parent
                    }
                }
            }
            ConvertTo-Json -InputObject @($out) -Compress
            """;
        return ParseLinks(await ps.RunAsync(script, timeout: LongScript));
    }

    /// <summary>
    /// PowerShell function shared by the analysis and the import: what an incompatibility of a compatibility report is
    /// about (see <see cref="VmIssueKind"/>). Found by probing Hyper-V:
    /// - 40046: the VM group of the VM is missing, and the import fails until it exists. Its name and ID are only in the
    ///   message; New-VMGroup -Id recreates it, and the VM goes back in it.
    /// - a checkpoint whose memory was saved on another processor is named in the message; Remove-VMSavedState -VMSnapshot
    ///   on the planned VM drops that memory at import (the checkpoint and its disks stay, it restores as a stopped VM).
    /// </summary>
    private const string ClassifyFunction = """
        function Get-RelinkIssue($i, $report) {
            $m = "$($i.Message)"
            $path = if ($i.Source -and $i.Source.PSObject.Properties['Path']) { "$($i.Source.Path)" } else { '' }
            if ($i.Source -is [Microsoft.HyperV.PowerShell.VMNetworkAdapter]) { return [PSCustomObject]@{ Kind = 'Network'; Message = $m; Path = '' } }
            if ($i.Source -is [Microsoft.HyperV.PowerShell.HardDiskDrive]) { return [PSCustomObject]@{ Kind = 'Disk'; Message = $m; Path = $path } }
            if ($i.Source -is [Microsoft.HyperV.PowerShell.DvdDrive]) { return [PSCustomObject]@{ Kind = 'Dvd'; Message = $m; Path = $path } }
            if ($i.MessageId -eq 40046) {
                $guid = [regex]::Match($m, '[0-9A-Fa-f]{8}(-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}').Value
                $name = [regex]::Match($m, "['""‘’“”«]\s*([^'""‘’“”»]+?)\s*['""‘’“”»]").Groups[1].Value
                if ($guid) { return [PSCustomObject]@{ Kind = 'Group'; Message = $(if ($name) { $name } else { $guid }); Path = $guid } }
            }
            $snap = @(Get-VMSnapshot -VM $report.VM -ErrorAction SilentlyContinue |
                      Where-Object { "$($_.State)" -eq 'Saved' -and $_.Name.Length -ge 4 -and $m.Contains($_.Name) } |
                      Sort-Object { $_.Name.Length } -Descending) | Select-Object -First 1
            if ($snap) { return [PSCustomObject]@{ Kind = 'Memory'; Message = $snap.Name; Path = "$($snap.Id)" } }
            [PSCustomObject]@{ Kind = 'Other'; Message = $m; Path = $path }
        }
        """;

    public async Task<List<RecoveredVm>> ReadRecoveredVmsAsync(string folder)
    {
        var script = $$"""
            Import-Module Hyper-V -ErrorAction Stop
            {{ClassifyFunction}}
            $registered = @{}
            foreach ($v in @(Get-VM)) { $registered["$($v.Id)".ToLowerInvariant()] = $true }
            $configs = @(Get-ChildItem -LiteralPath '{{Esc(folder)}}' -Recurse -File -Filter *.vmcx -ErrorAction SilentlyContinue |
                         Where-Object { $_.Directory.Name -eq 'Virtual Machines' })
            $out = foreach ($cfg in $configs) {
                $id = [IO.Path]::GetFileNameWithoutExtension($cfg.Name)
                $isRegistered = $registered.ContainsKey($id.ToLowerInvariant())
                $name = $id
                $issues = [System.Collections.Generic.List[object]]::new()
                if (-not $isRegistered) {
                    try {
                        $report = Compare-VM -Path $cfg.FullName -Register -ErrorAction Stop
                        $name = $report.VM.Name
                        foreach ($i in @($report.Incompatibilities)) { $issues.Add((Get-RelinkIssue $i $report)) }
                    } catch {
                        $issues.Add([PSCustomObject]@{ Kind = 'Other'; Message = $_.Exception.Message; Path = '' })
                    }
                } else {
                    $name = (Get-VM -Id $id).Name
                }
                [PSCustomObject]@{ Name = $name; Id = $id; Config = $cfg.FullName; Registered = $isRegistered; Issues = @($issues) }
            }
            ConvertTo-Json -InputObject @($out) -Depth 4 -Compress
            """;
        var json = HyperVService.ExtractJson(await ps.RunAsync(script, timeout: LongScript));
        var list = new List<RecoveredVm>();
        if (string.IsNullOrWhiteSpace(json)) return list;
        using var doc = JsonDocument.Parse(json);
        foreach (var e in Items(doc.RootElement))
        {
            var issues = Items(e.TryGetProperty("Issues", out var i) ? i : default)
                .Select(x => new VmIssue(Enum.TryParse<VmIssueKind>(Str(x, "Kind"), out var k) ? k : VmIssueKind.Other,
                                         Str(x, "Message"), Str(x, "Path") is { Length: > 0 } p ? p : null))
                .Distinct()   // a card is reported for the VM and again for each of its checkpoints
                .ToList();
            list.Add(new RecoveredVm(Str(e, "Name"), Str(e, "Id"), Str(e, "Config"),
                                     e.TryGetProperty("Registered", out var r) && r.ValueKind == JsonValueKind.True, issues));
        }
        return list;
    }

    public async Task<bool> SwitchExistsAsync(string name)
    {
        var output = await ps.RunAsync($"Import-Module Hyper-V -ErrorAction Stop; @(Get-VMSwitch | Where-Object Name -eq '{Esc(name)}').Count");
        return int.TryParse(output.Trim().Split('\n').LastOrDefault()?.Trim(), out var n) && n == 1;
    }

    public async Task<List<string>> GetSwitchNamesAsync()
    {
        var json = HyperVService.ExtractJson(await ps.RunAsync(
            "Import-Module Hyper-V -ErrorAction Stop; ConvertTo-Json -InputObject @(Get-VMSwitch | ForEach-Object Name | Sort-Object) -Compress"));
        if (string.IsNullOrWhiteSpace(json)) return [];
        using var doc = JsonDocument.Parse(json);
        return Items(doc.RootElement).Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString() ?? "")
                                     .Where(n => n.Length > 0).ToList();
    }

    public async Task RelinkAsync(string disk, string parent)
        => await ps.RunAsync($"Import-Module Hyper-V -ErrorAction Stop; Set-VHD -Path '{Esc(disk)}' -ParentPath '{Esc(parent)}' -ErrorAction Stop");

    public async Task<string> ImportAsync(string configPath, string folder, string? switchName)
    {
        var network = string.IsNullOrEmpty(switchName)
            ? "Disconnect-VMNetworkAdapter -VMNetworkAdapter $i.Source -ErrorAction Stop"
            : $"Connect-VMNetworkAdapter -VMNetworkAdapter $i.Source -SwitchName '{Esc(switchName)}' -ErrorAction Stop";
        var script = $$"""
            Import-Module Hyper-V -ErrorAction Stop
            {{ClassifyFunction}}
            $report  = Compare-VM -Path '{{Esc(configPath)}}' -Register -ErrorAction Stop
            $created = @()   # groups recreated here: removed again if the import fails
            $merge   = @()   # recreated groups to fold into a group of the same name this host already has
            $dropped = @{}
            try {
                foreach ($i in @($report.Incompatibilities)) {
                    $issue = Get-RelinkIssue $i $report
                    switch ($issue.Kind) {
                        'Network' { {{network}} }
                        'Dvd'     { Set-VMDvdDrive -VMDvdDrive $i.Source -Path $null -ErrorAction Stop }
                        'Disk' {
                            if ($i.Source.Path) {
                                $name  = Split-Path -Leaf $i.Source.Path
                                $found = @(Get-ChildItem -LiteralPath '{{Esc(folder)}}' -Recurse -File -ErrorAction SilentlyContinue |
                                           Where-Object { $_.Name -ieq $name })
                                if ($found.Count -ne 1) { throw "##RLK_ErrDiskNotFound|$($i.Source.Path)" }
                                Set-VMHardDiskDrive -VMHardDiskDrive $i.Source -Path $found[0].FullName -ErrorAction Stop
                            }
                        }
                        'Group' {
                            $id = [guid]$issue.Path
                            if (-not @(Get-VMGroup -ErrorAction SilentlyContinue | Where-Object { $_.InstanceId -eq $id }).Count) {
                                $same = @(Get-VMGroup -ErrorAction SilentlyContinue | Where-Object { $_.Name -eq $issue.Message -and "$($_.GroupType)" -eq 'VMCollectionType' })
                                $created += New-VMGroup -Name $issue.Message -GroupType VMCollectionType -Id $id -ErrorAction Stop
                                if ($same.Count -eq 1) { $merge += [PSCustomObject]@{ From = $id; To = $same[0].InstanceId } }
                            }
                        }
                        'Memory' {
                            if (-not $dropped.ContainsKey($issue.Path)) {
                                $snap = @(Get-VMSnapshot -VM $report.VM | Where-Object { "$($_.Id)" -eq $issue.Path })
                                if ($snap.Count -eq 1) { Remove-VMSavedState -VMSnapshot $snap[0] -ErrorAction Stop }
                                $dropped[$issue.Path] = $true
                            }
                        }
                    }
                }
                $report = Compare-VM -CompatibilityReport $report -ErrorAction Stop
                $left = @($report.Incompatibilities | ForEach-Object { "$($_.Message)" } | Select-Object -Unique)
                if ($left.Count) { throw ($left -join ' | ') }
                $vm = Import-VM -CompatibilityReport $report -ErrorAction Stop
            } catch {
                foreach ($g in $created) {
                    $left = @(Get-VMGroup -ErrorAction SilentlyContinue | Where-Object { $_.InstanceId -eq $g.InstanceId })
                    if ($left.Count -and -not @($left[0].VMMembers).Count) { Remove-VMGroup -VMGroup $left[0] -Force -ErrorAction SilentlyContinue }
                }
                throw
            }
            # A lab of the same name already on this host: the VM joins it, the recreated group goes once empty
            foreach ($m in $merge) {
                $from = @(Get-VMGroup | Where-Object { $_.InstanceId -eq $m.From })
                $to   = @(Get-VMGroup | Where-Object { $_.InstanceId -eq $m.To })
                if ($from.Count -and $to.Count) {
                    Remove-VMGroupMember -VMGroup $from[0] -VM $vm -ErrorAction Stop
                    Add-VMGroupMember -VMGroup $to[0] -VM $vm -ErrorAction Stop
                    $from = @(Get-VMGroup | Where-Object { $_.InstanceId -eq $m.From })
                    if (-not @($from[0].VMMembers).Count) { Remove-VMGroup -VMGroup $from[0] -Force }
                }
            }
            Write-Output "##NAME|$($vm.Name)"
            """;
        var output = await ps.RunAsync(script, timeout: LongScript);
        var line = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("##NAME|", StringComparison.Ordinal));
        return line?["##NAME|".Length..] ?? "";
    }

    // ─── JSON ─────────────────────────────────────────────────────────────────

    private static List<BrokenLink> ParseLinks(string output)
    {
        var json = HyperVService.ExtractJson(output);
        if (string.IsNullOrWhiteSpace(json)) return [];
        using var doc = JsonDocument.Parse(json);
        return Items(doc.RootElement)
            .Select(e => new BrokenLink(Str(e, "Disk"), Str(e, "Parent"),
                                        Str(e, "Vm") is { Length: > 0 } vm ? vm : null,
                                        Str(e, "State") is { Length: > 0 } st ? st : null))
            .Where(l => l.Disk.Length > 0 && l.MissingParent.Length > 0)
            .ToList();
    }

    /// <summary>The elements of a JSON array, or the value itself when PowerShell unrolled a one-item array.</summary>
    private static IEnumerable<JsonElement> Items(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Array  => e.EnumerateArray().ToList(),
        JsonValueKind.Object => [e],
        _                    => [],
    };

    private static string Str(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";
}
