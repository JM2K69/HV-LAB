using System.Net.Sockets;
using System.Security.Principal;
using System.Text.Json;
using HVLab.Models;
using HVLab.Services;
using HVLab.Services.Wmi;

namespace HVLab.Core.Tests;

/// <summary>
/// Runs only with HVLAB_LIVE=3, elevated, on a Hyper-V host with a Windows base image in the HV-LAB base folder
/// (never in CI). These tests boot real guests from the bases: they take several minutes.
/// </summary>
public sealed class LiveGuestFactAttribute : FactAttribute
{
    public LiveGuestFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("HVLAB_LIVE") != "3")
            Skip = "Hyper-V live test that boots guests: set HVLAB_LIVE=3 and run elevated (several minutes)";
        else if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
            Skip = "Hyper-V live test: needs elevation";
        else if (!Directory.Exists(HyperVLiveLabTests.BasesFolder)
                 || !Directory.EnumerateFiles(HyperVLiveLabTests.BasesFolder, "BASE_Windows*.vhdx").Any())
            Skip = $"Hyper-V live test: no BASE_Windows*.vhdx in '{HyperVLiveLabTests.BasesFolder}' (set HVLAB_LIVE_BASES)";
    }
}

/// <summary>
/// The lab features end to end on real guests: a blueprint deployed from the bases (switch, NAT, Windows and Linux VMs
/// with static IPs, group, lab defaults), PowerShell Direct and Copy-VMFile in the Windows guest, the Linux guest on
/// its static IP, a lab checkpoint, the export back to a blueprint, and a cancelled creation that leaves nothing
/// behind. Only HVLT-* objects are created, and they are removed even when a test fails.
/// </summary>
[Collection("Hyper-V changes")]
public class HyperVLiveLabTests
{
    private static readonly HyperVWmi Wmi = new();
    private static readonly PowerShellRunner Ps = new();
    private static readonly HyperVService Hv = new(Ps, Wmi);
    private static readonly NatService Nat = new(Ps, Wmi);
    private static readonly VhdxService Vhdx = new(Ps);

    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HV-LAB", "livetests");

    // A /24 no other test uses (the NAT test takes 172.31.254.0/28)
    private const string Gateway = "172.31.253.1", WinIp = "172.31.253.10", LinuxIp = "172.31.253.11",
                         LinuxRunCmdIp = "172.31.253.12";

    /// <summary>What a static IP behind the NAT gets when the blueprint names no DNS server.</summary>
    private static IEnumerable<string> DefaultDns => HostNetwork.DnsServers().Take(2).Append(HostNetwork.PublicDns).Distinct();

    /// <summary>Windows setup from a base (specialize, OOBE) until the administrator can log on.</summary>
    private static readonly TimeSpan GuestReady = TimeSpan.FromMinutes(25);

    /// <summary>The base images folder: HVLAB_LIVE_BASES, else the one of the HV-LAB settings (read, never written).</summary>
    internal static string BasesFolder
    {
        get
        {
            if (Environment.GetEnvironmentVariable("HVLAB_LIVE_BASES") is { Length: > 0 } folder) return folder;
            foreach (var file in new[] { AppData.SettingsFile, AppData.LegacySettingsFile })
            {
                try
                {
                    using var json = JsonDocument.Parse(File.ReadAllText(file));
                    return json.RootElement.GetProperty("BaseImagesFolder").GetString() ?? "";
                }
                catch (Exception) { /* next one */ }
            }
            return "";
        }
    }

    private static string Tag() => Guid.NewGuid().ToString("N")[..6];

    private static async Task<VirtualMachine> GetAsync(string name)
        => (await Hv.GetVirtualMachinesAsync()).SingleOrDefault(v => v.Name == name)
           ?? throw new Xunit.Sdk.XunitException($"VM {name} not found");

    /// <summary>The Windows base that boots fastest: a Server Core, else the smallest Windows Server, else any Windows.</summary>
    private static BaseVhdx PickWindowsBase(IEnumerable<BaseVhdx> bases)
        => bases.Where(b => b.IsBuilt && !b.IsLinux && b.OsIdentifier.StartsWith("Windows", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(b => b.OsIdentifier.Contains("Core", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(b => b.OsIdentifier.Contains("Server", StringComparison.OrdinalIgnoreCase))
                .ThenBy(b => new FileInfo(b.FilePath).Length)
                .First();

    /// <summary>Retries <paramref name="attempt"/> until it succeeds; past <paramref name="timeout"/> its error is reported.</summary>
    private static async Task<T> UntilAsync<T>(Func<Task<T>> attempt, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            try { return await attempt(); }
            catch (Exception) when (DateTime.UtcNow < deadline) { await Task.Delay(TimeSpan.FromSeconds(15)); }
        }
    }

    /// <summary>Removes the HVLT objects of a test, whatever state the test left them in; a failed step never hides the test's error.</summary>
    private static async Task CleanupAsync(IEnumerable<string> vms, string? sw = null, string? nat = null, string? group = null)
    {
        async Task Try(string script)
        {
            try { await Ps.RunAsync(script); }
            catch (Exception) { /* best effort: the next steps still run */ }
        }
        foreach (var vm in vms)
            await Try($"Get-VM | Where-Object Name -eq '{PowerShellRunner.Esc(vm)}' | ForEach-Object {{ " +
                      "Stop-VM -VM $_ -TurnOff -Force -ErrorAction SilentlyContinue; Remove-VM -VM $_ -Force }; " +
                      $"Remove-Item -LiteralPath (Join-Path '{PowerShellRunner.Esc(Folder)}' '{PowerShellRunner.Esc(vm)}') -Recurse -Force -ErrorAction SilentlyContinue");
        if (group is not null) await Try($"Get-VMGroup -Name '{PowerShellRunner.Esc(group)}' -ErrorAction SilentlyContinue | Remove-VMGroup -Force");
        if (nat is not null) await Try($"Remove-NetNat -Name '{PowerShellRunner.Esc(nat)}' -Confirm:$false -ErrorAction SilentlyContinue");
        if (sw is not null) await Try($"Remove-VMSwitch -Name '{PowerShellRunner.Esc(sw)}' -Force -ErrorAction SilentlyContinue");
    }

    private sealed class Callback(Action<string> onLine) : IProgress<string>
    {
        public void Report(string value) => onLine(value);
    }

    [LiveGuestFact]
    public async Task A_windows_vhdx_is_copied_then_read_like_an_import()
    {
        var b = PickWindowsBase(await Vhdx.GetBaseVhdxListAsync(BasesFolder));
        Directory.CreateDirectory(Folder);
        var copy = Path.Combine(Folder, $"HVLT-IMPORT-{Tag()}.vhdx");
        try
        {
            Assert.True(await Vhdx.CopyVhdxFileAsync(b.FilePath, copy) > 0);
            var read = await Vhdx.AnalyzeVhdxAsync(copy);
            Assert.True(read.IsWindows, "no Windows found on the copy");
            Assert.Equal((2, "Dynamic"), (read.Generation, read.VhdType));
            Assert.True(read.IsGeneralized, $"ImageState: '{read.ImageState}'");     // a base never booted is sysprepped
            Assert.StartsWith(string.Join('.', b.OsVersion.Split('.').Take(3)), read.WindowsVersion);
            Assert.Equal("False", (await Ps.RunAsync($"(Get-VHD -Path '{PowerShellRunner.Esc(copy)}').Attached")).Trim());   // dismounted

            // Disks dropped in the bases folder without a BASE_ name (downloaded images): read only, and reported in
            // livetests\import-report.txt, the way the import page would show them
            var report = new List<string>();
            foreach (var file in Directory.EnumerateFiles(BasesFolder, "*.vhd*")
                                          .Where(f => !Path.GetFileName(f).StartsWith("BASE_", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    var a = await Vhdx.AnalyzeVhdxAsync(file);
                    report.Add($"{Path.GetFileName(file)} | gen {a.Generation} | {a.SizeGB} GB | {a.VhdType} | " +
                               $"windows={a.IsWindows} {a.WindowsVersion} | state={a.ImageState} | sysprepped={a.IsGeneralized}");
                }
                catch (Exception ex) { report.Add($"{Path.GetFileName(file)} | ERROR {ex.Message}"); }
            }
            File.WriteAllLines(Path.Combine(Folder, "import-report.txt"), report);
        }
        finally
        {
            await Ps.RunAsync($"Dismount-DiskImage -ImagePath '{PowerShellRunner.Esc(copy)}' -ErrorAction SilentlyContinue | Out-Null; " +
                              $"Remove-Item -LiteralPath '{PowerShellRunner.Esc(copy)}' -Force -ErrorAction SilentlyContinue");
        }
    }

    [LiveGuestFact]
    public async Task A_cancelled_creation_leaves_nothing_behind()
    {
        var tag = Tag(); var sw = $"HVLT-SW-{tag}"; var name = $"HVLT-CXL-{tag}";
        var b = PickWindowsBase(await Vhdx.GetBaseVhdxListAsync(BasesFolder));
        using var cts = new CancellationTokenSource();
        // Cancelled 1 s into the unattend injection, while the differencing disk is mounted in the host
        var progress = new Callback(line => { if (line.Contains("Prg_Inject")) cts.CancelAfter(TimeSpan.FromSeconds(1)); });
        try
        {
            await Hv.CreatePrivateSwitchAsync(sw);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Hv.CreateVMWithDifferencingDiskAsync(
                name, b.FilePath, sw, 1024, 1, b.Generation ?? 2, Folder, "<unattend/>", progress: progress, ct: cts.Token));

            Assert.DoesNotContain(await Hv.GetVirtualMachinesAsync(), v => v.Name == name);
            Assert.False(Directory.Exists(Path.Combine(Folder, name)), "the VM folder is left behind");
            // The differencing disk is no longer attached to the host
            Assert.Equal("0", (await Ps.RunAsync(
                $"@(Get-Disk | Where-Object Location -like '*{PowerShellRunner.Esc(name)}*').Count")).Trim());
        }
        finally { await CleanupAsync([name], sw: sw); }
    }

    /// <summary>
    /// A whole domain, about 20 minutes: the commands of the controller run before its member joins (in the unit they
    /// create), the check finds both ready, and it still does once the lab went back to its checkpoint. A single
    /// controller that goes back has nobody to copy SYSVOL from: the check says whether it still shares it.
    /// Each step goes to livetests\domain.log.
    /// </summary>
    [LiveGuestFact]
    public async Task A_domain_controller_is_promoted_and_its_member_joins()
    {
        var tag = Tag();
        var server = (await Vhdx.GetBaseVhdxListAsync(BasesFolder))
                         .Where(b => b.IsBuilt && !b.IsLinux && b.OsIdentifier.Contains("Server", StringComparison.OrdinalIgnoreCase))
                         .OrderByDescending(b => b.OsIdentifier.Contains("Core", StringComparison.OrdinalIgnoreCase))
                         .ThenBy(b => new FileInfo(b.FilePath).Length)
                         .FirstOrDefault() ?? throw new Xunit.Sdk.XunitException($"no Windows Server base in {BasesFolder}");
        var domain = $"hvlt{tag}.lab";
        var domainAdmin = $@"{LabBlueprintService.NetBiosName(domain)}\Administrator";
        // The member is listed first: the controller is created and promoted before it anyway
        var lab = new LabBlueprint
        {
            Name = $"HVLT-AD-{tag}", Switch = $"HVLT-ADSW-{tag}",
            Nat = new LabNat { Gateway = "172.31.252.1", PrefixLength = 24 },
            Password = $"Hv!{tag}-Lab9",
            Domain = new LabDomain { Name = domain, Ou = $"OU=HVLT,DC=hvlt{tag},DC=lab" },
            Vms =
            [
                new LabVm
                {
                    Name = $"HVLT-M-{tag}", Base = server.OsIdentifier, Ip = "172.31.252.11", Join = true,
                    Commands = ["Install-WindowsFeature Web-Server | Out-Null", "Set-Content C:\\inetpub\\wwwroot\\hvlt.txt 'ready'"],
                },
                new LabVm
                {
                    Name = $"HVLT-DC-{tag}", Base = server.OsIdentifier, Ip = "172.31.252.10", DomainController = true,
                    Commands = ["New-ADOrganizationalUnit -Name HVLT -ProtectedFromAccidentalDeletion $false"],
                },
            ],
        };
        Directory.CreateDirectory(Folder);
        var trace = Path.Combine(Folder, "domain.log");
        File.WriteAllText(trace, "");
        void Trace(string line)
        {
            try { File.AppendAllText(trace, $"{DateTime.Now:HH:mm:ss} {line}{Environment.NewLine}"); }
            catch (IOException) { /* the log is only a help */ }
        }
        var progress = new Callback(Trace);
        var names = lab.Vms.Select(v => v.Name).ToList();
        // Each setup takes one or two minutes on Server Core: a VM that does not answer is known sooner than by default
        var svc = new LabBlueprintService(Hv, Nat, Vhdx)
        {
            BaseFolder = () => BasesFolder, VmsFolder = () => Folder,
            GuestSetupTimeout = TimeSpan.FromMinutes(12), CheckTimeout = TimeSpan.FromMinutes(8),
        };
        try
        {
            Assert.Null(lab.Validate());
            await svc.DeployAsync(lab, progress);
            var dc = await GetAsync(names[1]);
            Assert.Equal("Running", dc.State);

            // The member joins the domain during its first boot (its DNS: the controller), which its commands waited for
            var member = await GetAsync(names[0]);
            Assert.Equal("Running", member.State);
            Assert.All([dc, member], v => Assert.False(VmNotes.HasPendingCommands(v.Notes)));
            await UntilAsync(async () =>
            {
                var joined = await Hv.InvokeInGuestAsync(member.Id, domainAdmin, lab.Password, "(Get-CimInstance Win32_ComputerSystem).Domain");
                return joined.Equals(domain, StringComparison.OrdinalIgnoreCase) ? joined : throw new InvalidOperationException($"domain: {joined}");
            }, GuestReady);

            // The directory lists it, in the unit the commands of the controller created; its own commands ran
            Task<string> OnDc(string script) => Hv.InvokeInGuestAsync(dc.Id, domainAdmin, lab.Password, script);
            var computers = await OnDc($"(Get-ADComputer -Filter * -SearchBase '{lab.Domain.Ou}').Name -join ','");
            Assert.Contains(InputValidator.ToComputerName(names[0]), computers, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("ready", await Hv.InvokeInGuestAsync(member.Id, domainAdmin, lab.Password, "Get-Content C:\\inetpub\\wwwroot\\hvlt.txt"));

            // A refused logon is recognized, whatever the language of Windows
            var refused = await Assert.ThrowsAnyAsync<Exception>(() => Hv.InvokeInGuestAsync(member.Id, "Administrator", "not-the-password", "1"));
            Assert.Equal(LocalizationService.T("Err_GuestLogon"), refused.Message);

            async Task AssertReadyAsync(string when)
            {
                var checks = await svc.CheckAsync(lab, progress);
                foreach (var c in checks) Trace($"{when}: {c.Vm} {c.Result} {c.Detail}");
                Assert.All(checks, c => Assert.True(c.Result == LabBlueprintService.Ready, $"{when}: {c.Vm} {c.Result} {c.Detail}"));
            }
            await AssertReadyAsync("deployed");

            // Back to a checkpoint of the whole lab: what came after is gone, and the domain still works
            var page = new HVLab.ViewModels.VirtualMachinesViewModel(Hv, new FakeDialogService { PromptAnswer = "domain ready", Option = true });
            await page.RefreshAsync();
            page.SetSelection(page.VirtualMachines.Where(v => names.Contains(v.Name)));
            await page.CheckpointSelectedCommand.ExecuteAsync(null);
            Assert.False(page.HasError, page.ErrorMessage);
            await OnDc("New-ADUser -Name hvlt-after");
            await page.RestoreSelectedCommand.ExecuteAsync(null);
            Assert.False(page.HasError, page.ErrorMessage);
            Trace($"went back to the checkpoint: {string.Join(", ", (await Hv.GetVirtualMachinesAsync()).Where(v => names.Contains(v.Name)).Select(v => $"{v.Name} {v.State}"))}");
            try
            {
                await AssertReadyAsync("after going back");
                Assert.Equal("0", await OnDc("@(Get-ADUser -Filter \"Name -eq 'hvlt-after'\").Count"));
                // Windows may only notice later that the controller went back, and then stop sharing SYSVOL
                await Task.Delay(TimeSpan.FromMinutes(5));
                await AssertReadyAsync("five minutes later");
            }
            finally
            {
                // What the controller says of it, before the VMs are removed
                Trace("controller:" + Environment.NewLine + await OnDc("""
                    "now $(Get-Date -Format HH:mm:ss), shares: $((Get-SmbShare).Name -join ', ')"
                    foreach ($log in 'DFS Replication', 'Directory Service') {
                        Get-WinEvent -LogName $log -MaxEvents 14 -ErrorAction SilentlyContinue | ForEach-Object {
                            $text = $_.Message -replace '\s+', ' '
                            "$log $($_.TimeCreated.ToString('HH:mm:ss')) $($_.Id) $($text.Substring(0, [Math]::Min(130, $text.Length)))"
                        }
                    }
                    """));
            }
        }
        finally { await CleanupAsync(names, sw: lab.Switch, nat: $"{lab.Name}-NAT", group: lab.Name); }
    }

    /// <summary>
    /// The Cancel button of the Labs page on a real deployment (about 10 minutes), pressed while the disk of the VM is
    /// prepared, while Windows installs, then during the promotion, which ends first. Each new deployment goes on, and
    /// the last one ends with a domain that answers: the controller is alone and has no commands, so nothing but the
    /// mark in its notes says that it is not promoted yet. Each step goes to livetests\cancel.log.
    /// </summary>
    [LiveGuestFact]
    public async Task A_cancelled_deployment_goes_on_with_the_next_one()
    {
        var tag = Tag();
        var server = (await Vhdx.GetBaseVhdxListAsync(BasesFolder))
                         .Where(b => b.IsBuilt && !b.IsLinux && b.OsIdentifier.Contains("Server", StringComparison.OrdinalIgnoreCase))
                         .OrderByDescending(b => b.OsIdentifier.Contains("Core", StringComparison.OrdinalIgnoreCase))
                         .ThenBy(b => new FileInfo(b.FilePath).Length)
                         .FirstOrDefault() ?? throw new Xunit.Sdk.XunitException($"no Windows Server base in {BasesFolder}");
        var name = $"HVLT-XDC-{tag}";
        var lab = new LabBlueprint
        {
            Name = $"HVLT-XL-{tag}", Switch = $"HVLT-XSW-{tag}",
            Nat = new LabNat { Gateway = "172.31.251.1", PrefixLength = 24 },
            Password = $"Hv!{tag}-Lab9", Domain = new LabDomain { Name = $"hvlx{tag}.lab" },
            Vms = [new LabVm { Name = name, Base = server.OsIdentifier, Ip = "172.31.251.10", DomainController = true }],
        };
        var root = Path.Combine(Folder, $"cancel-{tag}");
        var trace = Path.Combine(Folder, "cancel.log");
        Directory.CreateDirectory(Folder);
        File.WriteAllText(trace, "");
        void Trace(string line)
        {
            lock (lab)
                try { File.AppendAllText(trace, $"{DateTime.Now:HH:mm:ss} {line}{Environment.NewLine}"); }
                catch (IOException) { /* the log is only a help */ }
        }
        var svc = new LabBlueprintService(Hv, Nat, Vhdx)
        {
            BaseFolder = () => BasesFolder, VmsFolder = () => root, GuestSetupTimeout = TimeSpan.FromMinutes(12),
        };
        try
        {
            await File.WriteAllTextAsync(svc.FreePath(lab.Name), lab.ToJson());
            var page = new HVLab.ViewModels.LabsViewModel(svc, Hv, Vhdx, new FakeDialogService());
            page.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(page.Status)) Trace(page.Status); };
            await page.LoadAsync();
            await page.OpenAsync(page.Files.Single());

            // Presses Cancel once the banner says so; returns how long the deployment then takes to stop
            async Task<TimeSpan> CancelWhenAsync(Func<string, bool> status, int delay)
            {
                var pressed = DateTime.MinValue;
                async void Watch(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
                {
                    if (e.PropertyName != nameof(page.Status) || pressed != DateTime.MinValue || !status(page.Status)) return;
                    pressed = DateTime.MaxValue;
                    await Task.Delay(TimeSpan.FromSeconds(delay));
                    if (!page.CancelWorkCommand.CanExecute(null)) return;
                    pressed = DateTime.Now;
                    page.CancelWorkCommand.Execute(null);
                }
                page.PropertyChanged += Watch;
                try { await page.DeployCommand.ExecuteAsync(null); }
                finally { page.PropertyChanged -= Watch; }
                Assert.Equal(LocalizationService.T("LABS_DeployCancelled", lab.Name), page.NoticeMessage);
                Assert.True(page.IsIdle);
                var took = DateTime.Now - pressed;
                Trace($"== cancelled, stopped after {took.TotalSeconds:0} s; plan: {string.Join(", ", page.Plan.Select(p => $"{p.Name} {p.Action}"))}");
                return took;
            }
            string ActionOf(string item) => page.Plan.Single(p => p.Name == item).Action;

            // 1. While the disk is prepared: no VM, no folder, no disk left attached; the switch and its NAT stay
            await CancelWhenAsync(s => s == LocalizationService.T("LAB_CreatingVm", name), 2);
            Assert.DoesNotContain(await Hv.GetVirtualMachinesAsync(), v => v.Name == name);
            Assert.False(Directory.Exists(Path.Combine(root, name)), "the VM folder is left behind");
            Assert.Equal("0", (await Ps.RunAsync($"@(Get-Disk | Where-Object Location -like '*{PowerShellRunner.Esc(name)}*').Count")).Trim());
            Assert.Equal((LabBlueprintService.Exists, LabBlueprintService.Create), (ActionOf(lab.Switch), ActionOf(name)));

            // 2. While Windows installs: the VM stays, in the lab and running
            var waiting = LocalizationService.T("LAB_DcWaiting", name);
            Assert.InRange(await CancelWhenAsync(s => s.StartsWith(waiting, StringComparison.Ordinal), 20), TimeSpan.Zero, TimeSpan.FromMinutes(1));
            var vm = await GetAsync(name);
            Assert.Equal(("Running", lab.Name), (vm.State, vm.GroupName));
            Assert.Equal((LabBlueprintService.Exists, LabBlueprintService.Create), (ActionOf(name), ActionOf(lab.Domain.Name)));

            // 3. During the promotion: it ends before the deployment stops
            await CancelWhenAsync(s => s == LocalizationService.T("LAB_DcPromoting", name, lab.Domain.Name), 5);
            Assert.Equal(LabBlueprintService.Create, ActionOf(lab.Domain.Name));

            // 4. Left to run: the domain answers, and nothing is left to do
            await page.DeployCommand.ExecuteAsync(null);
            Assert.False(page.HasError, page.ErrorMessage);
            Assert.Equal(LocalizationService.T("LAB_Deployed", lab.Name), page.SuccessMessage);
            Assert.All(page.Plan, p => Assert.Equal(LabBlueprintService.Exists, p.Action));
            Assert.False(VmNotes.HasPendingPromotion((await GetAsync(name)).Notes));
            await page.CheckLabCommand.ExecuteAsync(null);
            Trace($"== check: {string.Join(", ", page.Checks.Select(c => $"{c.Name} {c.Action} {c.Detail}"))}");
            Assert.False(page.HasError, page.ErrorMessage);
        }
        finally
        {
            await CleanupAsync([name], sw: lab.Switch, nat: $"{lab.Name}-NAT", group: lab.Name);
            await Ps.RunAsync($"Remove-Item -LiteralPath '{PowerShellRunner.Esc(root)}' -Recurse -Force -ErrorAction SilentlyContinue");
        }
    }

    /// <summary>
    /// Issue #2: Windows 11 stopped in OOBE on its region, keyboard and account pages. Without an address on a NAT
    /// that has no DHCP (the worst case: no network at all), its setup must still run to the end on the answer file,
    /// in the lab language, with the Admins account of the notes only and the KMS key of its edition.
    /// </summary>
    [LiveGuestFact]
    public async Task A_windows_11_client_finishes_its_setup_without_stopping_in_oobe()
    {
        var tag = Tag();
        var client = (await Vhdx.GetBaseVhdxListAsync(BasesFolder))
                         .Where(b => b.IsBuilt && !b.IsLinux && b.OsIdentifier.StartsWith("Windows11", StringComparison.OrdinalIgnoreCase))
                         .OrderByDescending(b => Version.TryParse(b.OsVersion, out var v) ? v : new Version())
                         .FirstOrDefault() ?? throw new Xunit.Sdk.XunitException($"no BASE_Windows11*.vhdx in {BasesFolder}");
        var lab = new LabBlueprint
        {
            Name = $"HVLT-W11-{tag}", Switch = $"HVLT-W11SW-{tag}",
            Nat = new LabNat { Gateway = "172.31.251.1", PrefixLength = 24 },
            Password = $"Hv!{tag}-Lab9",
            Vms = [new LabVm { Name = $"HVLT-C-{tag}", Base = client.OsIdentifier, MemoryMB = 4096 }],
        };
        var name = lab.Vms[0].Name;
        var svc = new LabBlueprintService(Hv, Nat, Vhdx) { BaseFolder = () => BasesFolder, VmsFolder = () => Folder };
        try
        {
            Assert.Null(lab.Validate());
            await svc.DeployAsync(lab);
            var vm = await GetAsync(name);
            await Hv.PowerAsync(vm.Id, VmPowerAction.Start);

            // Each failed attempt goes to livetests\win11-oobe.log, readable while the test waits
            Directory.CreateDirectory(Folder);
            var trace = Path.Combine(Folder, "win11-oobe.log");
            void Trace(string line)
            {
                try { File.AppendAllText(trace, $"{DateTime.Now:HH:mm:ss} {line}{Environment.NewLine}"); }
                catch (IOException) { /* the log is only a help */ }
            }
            var creds = vm.Credentials;
            Task<string> Guest(string script) => Hv.InvokeInGuestAsync(vm.Id, creds.Account, creds.Password, script);

            // Setup is over when the image state is complete; a page waiting in OOBE leaves it at OOBE until the timeout
            // (Windows 11 reaches its desktop in about 5 minutes)
            Trace($"waiting for {name} ({client.Name})");
            await UntilAsync(async () =>
            {
                try
                {
                    var state = await Guest(@"(Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Setup\State').ImageState");
                    Trace($"image state: {state}");
                    return state == "IMAGE_STATE_COMPLETE" ? state : throw new InvalidOperationException($"image state: {state}");
                }
                catch (Exception ex) when (ex is not InvalidOperationException) { Trace(ex.Message); throw; }
            }, TimeSpan.FromMinutes(15));

            // Then each setting once, so that a failing check shows its own error
            Assert.Equal(lab.Language, await Guest("(Get-WinSystemLocale).Name"));
            Assert.Equal(AnswerFileGenerator.GetInputLocale(lab.Language),
                         await Guest("(Get-WinUserLanguageList)[0].InputMethodTips -join ','"), ignoreCase: true);
            // The Admins account of the notes, alone: the built-in Administrator stays disabled
            Assert.Equal(AnswerFileGenerator.ClientAccount, creds.Account);
            Assert.Equal(AnswerFileGenerator.ClientAccount,
                         await Guest("@(Get-LocalUser | Where-Object Enabled | ForEach-Object Name) -join ','"), ignoreCase: true);
            Assert.Equal("True", await Guest("[bool](Get-LocalGroupMember -SID 'S-1-5-32-544' | Where-Object Name -like '*\\Admins')"));
            Assert.Equal(KmsKeyCatalog.SuggestForOs(client.OsIdentifier, [])!.Key[^5..], await Guest("""
                (Get-CimInstance SoftwareLicensingProduct -Filter "PartialProductKey IS NOT NULL AND ApplicationID='55c92734-d682-4d71-983e-d6ec3f16059f'" |
                 Select-Object -First 1).PartialProductKey
                """), ignoreCase: true);
            Trace("all checks passed");
        }
        finally { await CleanupAsync([name], sw: lab.Switch, nat: $"{lab.Name}-NAT", group: lab.Name); }
    }

    /// <summary>
    /// One Linux clone, about two minutes: its pasted script runs as typed (a heredoc, an indented block), names are
    /// resolved behind the NAT without any DNS in the blueprint, and a port of this PC leads to its SSH server.
    /// </summary>
    [LiveGuestFact]
    public async Task A_linux_lab_resolves_names_runs_its_script_and_answers_on_a_redirected_port()
    {
        var tag = Tag();
        var linux = (await Vhdx.GetBaseVhdxListAsync(BasesFolder)).FirstOrDefault(b => b.IsBuilt && b.IsLinux)
                    ?? throw new Xunit.Sdk.XunitException($"no Linux base in {BasesFolder}");
        // SSH on the second address proves both: the script only adds it once a name is resolved
        var script = string.Join('\r', "# HV-LAB live test", "cat > /root/hvlt.sh <<'EOF'", "#!/bin/sh",
            "for i in $(seq 1 30); do", "    if getent hosts example.com; then", $"        ip addr add {LinuxRunCmdIp}/24 dev eth0", "        exit 0", "    fi",
            "", "    sleep 2", "done", "EOF", "sh /root/hvlt.sh");
        var lab = new LabBlueprint
        {
            Name = $"HVLT-LNX-{tag}", Switch = $"HVLT-LNXSW-{tag}", Nat = new LabNat { Gateway = Gateway, PrefixLength = 24 }, Password = $"Hv!{tag}-Lab9",
            Vms = [new LabVm { Name = $"HVLT-L-{tag}", Base = linux.OsIdentifier, Ip = LinuxIp, User = "hvlt", Commands = [.. CloudInitGenerator.ParseCommands(script)] }],
        };
        var svc = new LabBlueprintService(Hv, Nat, Vhdx) { BaseFolder = () => BasesFolder, VmsFolder = () => Folder };
        var ports = new PortForwardService(Ps);
        var used = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(e => e.Port).ToHashSet();
        var port = Enumerable.Range(18022, 200).First(p => !used.Contains(p));
        static async Task<string> SshBanner(string address, int port)
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(address, port).WaitAsync(TimeSpan.FromSeconds(5));
            var banner = new byte[4];
            await tcp.GetStream().ReadExactlyAsync(banner).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            return System.Text.Encoding.ASCII.GetString(banner);
        }
        try
        {
            Assert.Null(lab.Validate());
            await svc.DeployAsync(lab);
            Assert.All(await svc.PlanAsync(lab), s => Assert.Equal(LabBlueprintService.Exists, s.Action));
            await Hv.PowerAsync((await GetAsync(lab.Vms[0].Name)).Id, VmPowerAction.Start);
            Assert.Equal("SSH-", await UntilAsync(() => SshBanner(LinuxIp, 22), TimeSpan.FromMinutes(5)));
            Assert.Equal("SSH-", await UntilAsync(() => SshBanner(LinuxRunCmdIp, 22), TimeSpan.FromMinutes(3)));

            await ports.AddAsync(port, LinuxIp, 22, openFirewall: true);
            Assert.Equal("SSH-", await SshBanner(HostNetwork.Addresses()[0], port));
        }
        finally
        {
            if ((await ports.GetAllAsync()).FirstOrDefault(f => f.ListenPort == port && f.TargetAddress == LinuxIp) is { } forward) await ports.RemoveAsync(forward);
            await CleanupAsync(lab.Vms.Select(v => v.Name).ToList(), sw: lab.Switch, nat: $"{lab.Name}-NAT", group: lab.Name);
        }
    }

    [LiveGuestFact]
    public async Task A_lab_deploys_boots_and_answers_through_powershell_direct()
    {
        var tag = Tag();
        var bases = await Vhdx.GetBaseVhdxListAsync(BasesFolder);
        var win = PickWindowsBase(bases);
        var linux = bases.FirstOrDefault(b => b.IsBuilt && b.IsLinux);
        var lab = new LabBlueprint
        {
            Name = $"HVLT-LAB-{tag}", Switch = $"HVLT-LABSW-{tag}",
            Nat = new LabNat { Gateway = Gateway, PrefixLength = 24 },
            Password = $"Hv!{tag}-Lab9",
            Vms = [new LabVm { Name = $"HVLT-W-{tag}", Base = win.OsIdentifier, Ip = WinIp }],
        };
        // Its first-boot command adds a second address: SSH answering there proves that runcmd ran
        if (linux is not null)
            lab.Vms.Add(new LabVm { Name = $"HVLT-L-{tag}", Base = linux.OsIdentifier, Ip = LinuxIp, User = "hvlt",
                                    Commands = [$"ip addr add {LinuxRunCmdIp}/24 dev eth0"] });
        var names = lab.Vms.Select(v => v.Name).ToList();
        var svc = new LabBlueprintService(Hv, Nat, Vhdx) { BaseFolder = () => BasesFolder, VmsFolder = () => Folder };
        var file = Path.Combine(Folder, $"hvlt-{tag}.txt");
        try
        {
            // Deploy, then a second plan finds everything: deploying again would create nothing
            Assert.Null(lab.Validate());
            Assert.All(await svc.PlanAsync(lab), s => Assert.Equal(LabBlueprintService.Create, s.Action));
            await svc.DeployAsync(lab);
            Assert.All(await svc.PlanAsync(lab), s => Assert.Equal(LabBlueprintService.Exists, s.Action));

            // Group, notes, lab defaults and the static MAC of the static IP
            var w = await GetAsync(names[0]);
            Assert.Equal(lab.Name, w.GroupName);
            Assert.Equal(WinIp, w.Credentials.IpAddress);
            Assert.Equal("False|ShutDown|True|False", (await Ps.RunAsync($$"""
                $vm  = Get-VM -Id '{{w.Id}}'
                $gsi = (Get-VMIntegrationService -VM $vm | Where-Object { $_.Id -match '6C09BB55-D683-4DA0-8931-C9BF705F6480' }).Enabled
                $nic = Get-VMNetworkAdapter -VM $vm | Select-Object -First 1
                "$($vm.AutomaticCheckpointsEnabled)|$($vm.AutomaticStopAction)|$gsi|$($nic.DynamicMacAddressEnabled)"
                """)).Trim());

            foreach (var n in names) await Hv.PowerAsync((await GetAsync(n)).Id, VmPowerAction.Start);

            // Windows: PowerShell Direct with the credentials of the notes, once setup has set the password;
            // the guest has its computer name and the static IP, gateway and DNS of the blueprint
            var creds = w.Credentials;
            var network = await UntilAsync(() => Hv.InvokeInGuestAsync(w.Id, creds.Account, creds.Password, $$"""
                $ip  = Get-NetIPAddress -AddressFamily IPv4 -IPAddress '{{WinIp}}' -ErrorAction Stop
                $gw  = (Get-NetRoute -DestinationPrefix '0.0.0.0/0' -InterfaceIndex $ip.InterfaceIndex -ErrorAction Stop | Select-Object -First 1).NextHop
                $dns = (Get-DnsClientServerAddress -AddressFamily IPv4 -InterfaceIndex $ip.InterfaceIndex).ServerAddresses -join ','
                "$env:COMPUTERNAME|$($ip.PrefixLength)|$gw|$dns"
                """), GuestReady);
            Assert.Equal($"{InputValidator.ToComputerName(names[0])}|24|{Gateway}|{string.Join(",", DefaultDns)}", network, ignoreCase: true);

            // Copy-VMFile into the guest, read back through PowerShell Direct
            Directory.CreateDirectory(Folder);
            await File.WriteAllTextAsync(file, tag);
            await Hv.CopyToGuestAsync(w.Id, file, @"C:\HVLT");
            Assert.Equal(tag, await Hv.InvokeInGuestAsync(w.Id, creds.Account, creds.Password,
                $@"Get-Content -LiteralPath 'C:\HVLT\hvlt-{tag}.txt'"));

            // Linux: cloud-init gave the clone its static IP, and its SSH server answers there, then on the
            // address its first-boot command added
            if (linux is not null)
                foreach (var address in new[] { LinuxIp, LinuxRunCmdIp })
                    await UntilAsync(async () =>
                    {
                        using var tcp = new TcpClient();
                        await tcp.ConnectAsync(address, 22).WaitAsync(TimeSpan.FromSeconds(5));
                        return true;
                    }, TimeSpan.FromMinutes(10));

            // Lab checkpoint, as the VM list takes it: running VMs paused, one checkpoint each, resumed
            var cp = $"HVLT-CP-{tag}";
            var ids = new List<string>();
            foreach (var n in names) ids.Add((await GetAsync(n)).Id);
            foreach (var id in ids) await Hv.PowerAsync(id, VmPowerAction.Pause);
            foreach (var id in ids) await Hv.CreateCheckpointAsync(id, cp);
            foreach (var id in ids) await Hv.PowerAsync(id, VmPowerAction.Resume);
            foreach (var id in ids)
            {
                Assert.Contains(await Hv.GetCheckpointsAsync(id), c => c.Name == cp);
                Assert.Equal("Running", (await Hv.GetVirtualMachinesAsync()).Single(v => v.Id == id).State);
            }

            // Export back to a blueprint: same switch, NAT, bases, sizes and static IPs
            var exported = await svc.ExportAsync(lab.Name, await Task.WhenAll(names.Select(GetAsync)));
            Assert.Equal(lab.Switch, exported.Switch);
            Assert.Equal(Gateway, exported.Nat?.Gateway);
            Assert.Equal(24, exported.Nat?.PrefixLength);
            Assert.Equal(lab.Vms.Count, exported.Vms.Count);
            for (var i = 0; i < lab.Vms.Count; i++)
            {
                var (sent, back) = (lab.Vms[i], exported.Vms[i]);
                Assert.Equal(sent.Name, back.Name);
                Assert.Equal(sent.Base + "*", back.Base);
                Assert.Equal(sent.Ip, back.Ip);
                Assert.Equal(sent.MemoryMB, back.MemoryMB);
                Assert.Equal(sent.Cpu, back.Cpu);
            }
        }
        finally
        {
            await CleanupAsync(names, sw: lab.Switch, nat: $"{lab.Name}-NAT", group: lab.Name);
            File.Delete(file);
        }
    }
}
