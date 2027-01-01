using System.Text;
using HVLab.Models;
using static HVLab.Services.LocalizationService;

namespace HVLab.Services;

/// <summary>What <see cref="LabBlueprintService.CheckAsync"/> found on one VM: ready, to check, or failed.</summary>
public sealed record LabCheck(string Vm, string Result, string Detail);

/// <summary>What happens inside the VMs of a lab: the Windows commands of a blueprint, and the check of a whole lab.</summary>
public sealed partial class LabBlueprintService
{
    // ─── Windows commands ───────────────────────────────────────────────────

    /// <summary>How long the commands of one VM may take (roles, downloads…).</summary>
    public TimeSpan CommandsTimeout { get; init; } = TimeSpan.FromHours(1);

    private const string SetupDone = "IMAGE_STATE_COMPLETE";
    private const string SetupStateScript = @"(Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Setup\State').ImageState";

    /// <summary>The commands of a Linux VM go through cloud-init; those of a Windows VM are run by the deployment.</summary>
    private static bool RunsCommands(LabVm vm, IReadOnlyList<BaseVhdx> bases)
        => vm.Commands is { Count: > 0 } && !(PickBase(bases, vm.Base)?.IsLinux ?? vm.Base.StartsWith("Linux", StringComparison.OrdinalIgnoreCase));

    private async Task<VirtualMachine> FindAsync(string name)
        => (await hv.GetVirtualMachinesAsync()).FirstOrDefault(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
           ?? throw new InvalidOperationException(T("LAB_VmGone", name));

    private async Task EnsureStartedAsync(VirtualMachine vm, IProgress<string>? progress)
    {
        if (vm.IsRunning) return;
        progress?.Report(T("LAB_DcStarting", vm.Name));
        await hv.PowerAsync(vm.Id, vm.IsPaused ? VmPowerAction.Resume : VmPowerAction.Start);
    }

    /// <summary>
    /// Runs the commands of the members and other servers: all are started first, then each one is waited for. A failure
    /// does not stop the other VMs; they are reported together.
    /// </summary>
    private async Task RunCommandsAsync(LabBlueprint lab, IReadOnlyList<LabVm> vms, IProgress<string>? progress, CancellationToken ct)
    {
        foreach (var vm in vms)
        {
            ct.ThrowIfCancellationRequested();
            await EnsureStartedAsync(await FindAsync(vm.Name), progress);
        }
        var errors = new List<string>();
        foreach (var vm in vms)
        {
            try { await RunCommandsAsync(lab, vm, null, progress, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { errors.Add(ex.Message); }
        }
        if (errors.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
    }

    /// <summary>
    /// Runs the commands of one Windows VM once its setup is over, then takes the "to run" mark off its notes: a
    /// deployment that stopped before this runs them next time.
    /// </summary>
    /// <param name="account">The account of the session; null for the one of the VM notes.</param>
    private async Task RunCommandsAsync(LabBlueprint lab, LabVm vm, string? account, IProgress<string>? progress, CancellationToken ct)
    {
        var machine = await FindAsync(vm.Name);
        await EnsureStartedAsync(machine, progress);
        // The domain controller comes here with its domain account, already promoted: nothing is left to install
        var waiting = T(account is null ? "LAB_DcWaiting" : "LAB_DcAnswer", vm.Name);
        account ??= machine.Credentials.Account is { Length: > 0 } own ? own : AnswerFileGenerator.AdministratorAccount;
        progress?.Report(waiting);
        await UntilGuestAsync(vm.Name, machine.Id, [account], lab.Password, SetupStateScript, s => s == SetupDone,
                              GuestSetupTimeout, waiting, progress, ct);

        progress?.Report(T("LAB_CommandsRunning", vm.Name));
        var output = await hv.InvokeInGuestAsync(machine.Id, account, lab.Password, CommandsScript(vm.Commands!), CommandsTimeout, ct);
        var lines = output.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).ToList();
        var exit = lines.FirstOrDefault(l => l.StartsWith("exit=", StringComparison.Ordinal))?["exit=".Length..] ?? "?";
        if (exit != "0")
            throw new InvalidOperationException(T("LAB_CommandsFailed", vm.Name, exit,
                string.Join(Environment.NewLine, lines.Where(l => !l.StartsWith("exit=", StringComparison.Ordinal)))));
        await hv.SetNotesAsync(machine.Id, VmNotes.WithPendingCommands((await FindAsync(vm.Name)).Notes, false));
    }

    /// <summary>
    /// Writes the commands to a file of the guest and runs them in their own powershell.exe, stopping at the first
    /// error. Their own process: a native command that writes to stderr (git, curl…) is not an error, as it would be
    /// through PowerShell Direct. Returns "exit=N", then the end of the output, all of it being kept in
    /// C:\ProgramData\HV-LAB\commands.log. The script itself is removed: it may hold a password.
    /// </summary>
    internal static string CommandsScript(IEnumerable<string> commands) => $$"""
        $dir = Join-Path $env:ProgramData 'HV-LAB'
        New-Item -ItemType Directory -Path $dir -Force -ErrorAction Stop | Out-Null
        $file = Join-Path $dir 'commands.ps1'; $run = Join-Path $dir 'commands-run.ps1'
        $log = Join-Path $dir 'commands.log'; $err = Join-Path $dir 'commands-err.log'
        $utf8 = New-Object System.Text.UTF8Encoding $true
        [IO.File]::WriteAllText($file, {{HyperVService.PsLiteral(string.Join("\r\n", commands))}}, $utf8)
        [IO.File]::WriteAllText($run, {{HyperVService.PsLiteral(CommandsLauncher)}}, $utf8)
        try {
            $p = Start-Process powershell.exe -ArgumentList "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$run`" `"$file`"" `
                -WorkingDirectory $dir -RedirectStandardOutput $log -RedirectStandardError $err -PassThru -ErrorAction Stop
            $null = $p.Handle
            $p.WaitForExit()
            $errors = @(Get-Content $err -Encoding UTF8 -ErrorAction SilentlyContinue)
            if ($errors) { Add-Content $log -Value $errors -Encoding UTF8 }
            "exit=$($p.ExitCode)"
            @(Get-Content $log -Encoding UTF8) | Where-Object { $_.Trim() } | Select-Object -Last 15
        }
        finally { Remove-Item $file, $run, $err -Force -ErrorAction SilentlyContinue }
        """;

    /// <summary>Stops at the first PowerShell error (exit 1); "exit N" in the commands gives N.</summary>
    private const string CommandsLauncher = """
        param($file)
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }
        $global:LASTEXITCODE = 0
        & $file
        if (-not $?) { exit $(if ($LASTEXITCODE) { $LASTEXITCODE } else { 1 }) }
        exit 0
        """;

    // ─── Check of a lab ─────────────────────────────────────────────────────

    /// <summary>Results of a <see cref="LabCheck"/> (<see cref="Warning"/> is the third one).</summary>
    public const string Ready = "ready", Failed = "failed";

    /// <summary>How long a VM may take to start and answer (a first boot finishes its setup).</summary>
    public TimeSpan CheckTimeout { get; init; } = TimeSpan.FromMinutes(15);
    /// <summary>Once it answers, how long its network, its directory and its domain link may take to come up.</summary>
    public TimeSpan ServicesTimeout { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>Whether a TCP port answers from this PC (set by the tests).</summary>
    public Func<string, int, CancellationToken, Task<bool>> Reaches { get; init; } = HostNetwork.ReachesAsync;

    /// <summary>
    /// Starts the lab and says whether each VM is ready: Windows installed, the expected address, the domain created or
    /// joined. The domain controller comes first (the members log on through it), then the other VMs all at once.
    /// Linux guests are asked from outside only: heartbeat and SSH. Results are in the order of the blueprint.
    /// </summary>
    public async Task<IReadOnlyList<LabCheck>> CheckAsync(LabBlueprint lab, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var machines = await hv.GetVirtualMachinesAsync();
        // A namesake outside the lab is only a second choice
        VirtualMachine? Of(LabVm vm) => machines.Where(m => m.Name.Equals(vm.Name, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(m => m.GroupName.Equals(lab.Name, StringComparison.OrdinalIgnoreCase)).FirstOrDefault();

        var bases = await vhdx.GetBaseVhdxListAsync(BaseFolder());
        async Task<LabCheck> Check(LabVm vm)
        {
            if (Of(vm) is not { } machine) return new(vm.Name, Failed, T("CHK_NotDeployed"));
            try
            {
                await EnsureStartedAsync(machine, progress);
                return PickBase(bases, vm.Base)?.IsLinux ?? vm.Base.StartsWith("Linux", StringComparison.OrdinalIgnoreCase)
                    ? await CheckLinuxAsync(vm, machine, progress, ct)
                    : await CheckWindowsAsync(lab, vm, machine, progress, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { return new(vm.Name, Failed, ex.Message); }
        }

        var first = lab.DomainController is { } dc ? await Check(dc) : null;
        return await Task.WhenAll(lab.Vms.Select(vm => vm == lab.DomainController ? Task.FromResult(first!) : Check(vm)));
    }

    private async Task<LabCheck> CheckWindowsAsync(LabBlueprint lab, LabVm vm, VirtualMachine machine, IProgress<string>? progress, CancellationToken ct)
    {
        var own = machine.Credentials;
        var password = own.Password.Length > 0 ? own.Password : lab.Password;
        if (password.Length == 0) return new(vm.Name, Failed, T("CHK_NoPassword"));
        var local = own.Account.Length > 0 ? own.Account : AnswerFileGenerator.AdministratorAccount;
        string[] accounts = vm.DomainController && lab.Domain is { } d ? [$@"{NetBiosName(d.Name)}\{local}", local] : [local];

        var start = DateTime.UtcNow;
        DateTime? answered = null;
        var last = "";
        while (true)
        {
            GuestReport? report = null;
            foreach (var account in accounts)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    report = GuestReport.Parse(await hv.InvokeInGuestAsync(machine.Id, account, password, ReportScript, TimeSpan.FromMinutes(3), ct));
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { last = ex.Message; }
            }
            var problems = report is null ? [] : Problems(lab, vm, report);
            if (report is not null && problems.Count == 0) return new(vm.Name, Ready, Describe(lab, vm, report));
            if (report is { SetupDone: true }) answered ??= DateTime.UtcNow;

            var now = DateTime.UtcNow;
            if (now >= (answered + ServicesTimeout ?? start + CheckTimeout))
                return report is null ? new(vm.Name, Failed, T("LAB_GuestTimeout", vm.Name, (int)(now - start).TotalMinutes, last))
                                      : new(vm.Name, problems.Any(p => p.Serious) ? Failed : Warning, string.Join(" · ", problems.Select(p => p.Text)));
            ReportWaiting(T("CHK_Checking", vm.Name), start, problems.Count > 0 ? problems[0].Text : last, progress);
            await Task.Delay(GuestPoll, ct);
        }
    }

    private async Task<LabCheck> CheckLinuxAsync(LabVm vm, VirtualMachine machine, IProgress<string>? progress, CancellationToken ct)
    {
        var start = DateTime.UtcNow;
        DateTime? answered = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var now = (await hv.GetVirtualMachinesAsync()).FirstOrDefault(m => m.Id == machine.Id) ?? machine;
            var ip = vm.Ip is { Length: > 0 } fixedIp ? fixedIp : now.IpAddress;
            var alive = now.Heartbeat == "OK";
            if (alive) answered ??= DateTime.UtcNow;
            if (alive && ip.Length > 0 && await Reaches(ip, 22, ct)) return new(vm.Name, Ready, T("CHK_LinuxReady", ip));

            var problem = !alive ? T("CHK_NoHeartbeat") : ip.Length == 0 ? T("CHK_NoIp") : T("CHK_NoSsh", ip);
            if (DateTime.UtcNow >= (answered + ServicesTimeout ?? start + CheckTimeout)) return new(vm.Name, alive ? Warning : Failed, problem);
            ReportWaiting(T("CHK_Checking", vm.Name), start, problem, progress);
            await Task.Delay(GuestPoll, ct);
        }
    }

    /// <summary>What a Windows guest says of itself, one "key=value" per line (the output is cut at 200 columns).</summary>
    internal const string ReportScript = """
        $cs = Get-CimInstance Win32_ComputerSystem
        "setup=$((Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Setup\State' -ErrorAction SilentlyContinue).ImageState)"
        "domain=$(if ($cs.PartOfDomain) { $cs.Domain })"
        "role=$($cs.DomainRole)"
        Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue | ForEach-Object { "ip=$($_.IPAddress)" }
        if ($cs.DomainRole -ge 4) {
            "sysvol=$([bool](Get-SmbShare -Name SYSVOL -ErrorAction SilentlyContinue))"
            $ad = try { (Get-ADDomain -Current LocalComputer -ErrorAction Stop).DNSRoot } catch { '' }
            "directory=$ad"
        }
        elseif ($cs.PartOfDomain) {
            $channel = try { Test-ComputerSecureChannel -ErrorAction Stop } catch { $false }
            "channel=$channel"
        }
        """;

    internal sealed record GuestReport(bool SetupDone, string Domain, int Role, IReadOnlyList<string> Ips, bool Sysvol, string Directory, bool Channel)
    {
        public static GuestReport Parse(string output)
        {
            var values = output.Split('\n').Select(l => l.Trim().Split('=', 2)).Where(p => p.Length == 2).ToLookup(p => p[0], p => p[1].Trim());
            string One(string key) => values[key].FirstOrDefault() ?? "";
            return new(One("setup") == LabBlueprintService.SetupDone, One("domain"), int.TryParse(One("role"), out var role) ? role : 0,
                       values["ip"].Where(ip => ip.Length > 0 && !ip.StartsWith("127.", StringComparison.Ordinal)
                                                              && !ip.StartsWith("169.254.", StringComparison.Ordinal)).ToList(),
                       One("sysvol") == "True", One("directory"), One("channel") == "True");
        }
    }

    /// <summary>What is not as the blueprint says; an address missing on a VM without a fixed one is the only minor case.</summary>
    internal static List<(string Text, bool Serious)> Problems(LabBlueprint lab, LabVm vm, GuestReport r)
    {
        var problems = new List<(string, bool)>();
        if (!r.SetupDone) problems.Add((T("CHK_Setup"), true));
        if (vm.Ip is { Length: > 0 } ip && !r.Ips.Contains(ip))
            problems.Add((r.Ips.Count == 0 ? T("CHK_IpMissing", ip) : T("CHK_IpOther", string.Join(", ", r.Ips), ip), true));
        else if (r.Ips.Count == 0) problems.Add((T("CHK_NoIp"), false));
        if (lab.Domain is not { } d) return problems;

        bool Same(string name) => name.Equals(d.Name, StringComparison.OrdinalIgnoreCase);
        if (vm.DomainController)
        {
            if (r.Role < 4) problems.Add((T("CHK_NotDc", d.Name), true));
            else
            {
                if (!Same(r.Directory)) problems.Add((T("CHK_NoDirectory", d.Name), true));
                // Without this share the members get neither group policy nor logon scripts
                if (!r.Sysvol) problems.Add((T("CHK_NoSysvol"), true));
            }
        }
        else if (vm.Join)
        {
            if (!Same(r.Domain)) problems.Add((T("CHK_NotMember", d.Name), true));
            else if (!r.Channel) problems.Add((T("CHK_NoChannel", d.Name), true));
        }
        return problems;
    }

    private static string Describe(LabBlueprint lab, LabVm vm, GuestReport r)
    {
        var parts = new List<string>();
        if (lab.Domain is { } d && vm.DomainController) parts.Add(T("CHK_IsDc", d.Name));
        else if (lab.Domain is { } joined && vm.Join) parts.Add(T("CHK_IsMember", joined.Name));
        parts.Add(string.Join(", ", r.Ips));
        return string.Join(" · ", parts.Where(p => p.Length > 0));
    }

    /// <summary>
    /// "Waiting for X… 4 min. Last answer: …". A refused logon is what every VM answers until Windows has created its
    /// account: it is said so, with what to do if it lasts (a wrong password does not stay hidden until the timeout).
    /// </summary>
    private static void ReportWaiting(string waiting, DateTime start, string last, IProgress<string>? progress)
    {
        var line = last.ReplaceLineEndings(" ").Trim();
        var minutes = Math.Max(1, (int)Math.Ceiling((DateTime.UtcNow - start).TotalMinutes));
        if (line == T("Err_GuestLogon")) { progress?.Report(T("LAB_GuestNotYet", waiting, minutes)); return; }
        if (line.Length > 160) line = line[..160] + "…";
        progress?.Report(line.Length == 0 ? waiting : T("LAB_GuestWaiting", waiting, minutes, line));
    }
}
