using System.Diagnostics;
using HVLab.Models;
using HVLab.Services;
using HVLab.ViewModels;
using static HVLab.Services.LocalizationService;

namespace HVLab.Core.Tests;

/// <summary>What a lab does inside its VMs: the Windows commands, "Start and check", and the cancel of both.</summary>
public class LabGuestTests
{
    private const string Json = """
        {
          "name": "LAB-AD", "switch": "LAN", "nat": { "gateway": "192.168.100.1", "prefixLength": 24 },
          "password": "Lab#2026", "domain": { "name": "corp.lab.local" },
          "vms": [
            { "name": "DC01",  "base": "WindowsServer2025*", "ip": "192.168.100.10", "domainController": true, "commands": ["New-ADOrganizationalUnit Lab"] },
            { "name": "SRV01", "base": "WindowsServer2025*", "ip": "192.168.100.11", "join": true, "commands": ["Install-WindowsFeature Web-Server", "  'ok'"] },
            { "name": "WEB01", "base": "LinuxAlma*", "ip": "192.168.100.20", "commands": ["dnf -y install nginx"] }
          ]
        }
        """;

    private static (LabBlueprintService Labs, FakeHyperVService Hv) Service(Func<string, int, CancellationToken, Task<bool>>? reaches = null)
    {
        var bases = Directory.CreateTempSubdirectory("hvlab-guest-").FullName;
        foreach (var name in new[] { "BASE_WindowsServer2025Standard_10.0.26100.1_50", "BASE_LinuxAlma_9.6.0.0_40" })
            File.WriteAllBytes(Path.Combine(bases, name + ".vhdx"), [1]);
        var hv = new FakeHyperVService { AddCreatedVms = true, Guest = (_, script) => Healthy(script) };
        return (new LabBlueprintService(hv, new FakeNatService(), new VhdxService(new FakePowerShellRunner(_ => "[]")))
        {
            BaseFolder = () => bases, VmsFolder = () => bases, HostDns = () => ["10.1.1.53"],
            GuestPoll = TimeSpan.Zero, CheckTimeout = TimeSpan.Zero, ServicesTimeout = TimeSpan.Zero,
            Reaches = reaches ?? ((_, _, _) => Task.FromResult(true)),
        }, hv);
    }

    private static bool IsCommands(string script) => script.Contains("commands.log");

    /// <summary>A promoted DC and an installed Windows whose commands succeed.</summary>
    private static string Healthy(string script)
        => IsCommands(script) ? "exit=0\r\nok"
         : script.Contains("sysvol=") ? ""
         : script.Contains("ImageState") ? "IMAGE_STATE_COMPLETE"
         : script.Contains("DomainRole") ? "5"
         : script.Contains("Get-ADDomain") ? "corp.lab.local" : "";

    // ─── Windows commands ───────────────────────────────────────────────────

    [Fact]
    public async Task Windows_commands_run_on_the_dc_before_the_members_exist_then_on_the_members()
    {
        var (labs, hv) = Service();
        await labs.DeployAsync(LabBlueprint.Parse(Json));

        int At(Func<string, bool> match) => hv.Calls.FindIndex(c => match(c));
        var dc  = At(c => c.StartsWith(@"guest ID-DC01 CORP\Administrator") && IsCommands(c));
        var srv = At(c => c.StartsWith("guest ID-SRV01 Administrator") && IsCommands(c));
        Assert.True(dc > 0 && dc < At(c => c == "create SRV01"));
        Assert.True(srv > At(c => c.StartsWith("group LAB-AD")));
        Assert.True(At(c => c == "power ID-SRV01 Start") < srv);
        // Linux: cloud-init runs them, the VM is not even started
        Assert.DoesNotContain(hv.Calls, c => c.Contains("ID-WEB01"));
        Assert.Contains("dnf -y install nginx", hv.CreatedFirmware["WEB01"].Seed!.UserData);
        // Nothing left to run
        Assert.DoesNotContain(hv.Vms, v => VmNotes.HasPendingCommands(v.Notes));
        Assert.Equal("Lab#2026", hv.Vms[0].Credentials.Password);
    }

    [Fact]
    public async Task Commands_that_fail_are_reported_and_run_again_by_the_next_deployment()
    {
        var (labs, hv) = Service();
        var fails = true;
        hv.Guest = (_, script) => IsCommands(script) && script.Contains("commands") && fails && hv.Calls[^1].Contains("ID-SRV01")
            ? "exit=3\r\nno such feature" : Healthy(script);
        var lab = LabBlueprint.Parse(Json);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => labs.DeployAsync(lab));
        Assert.Equal(T("LAB_CommandsFailed", "SRV01", "3", "no such feature"), error.Message);

        // Everything is there but these commands: the plan says so, and only they run
        var step = Assert.Single(await labs.PlanAsync(lab), s => s.Kind == "commands");
        Assert.Equal(("SRV01", LabBlueprintService.Create, T("LAB_CommandsAgain", 2)), (step.Name, step.Action, step.Detail));
        fails = false;
        hv.Calls.Clear();
        await labs.DeployAsync(lab);
        Assert.Single(hv.Calls, IsCommands);
        Assert.DoesNotContain(hv.Calls, c => c.StartsWith("create"));
        Assert.DoesNotContain(await labs.PlanAsync(lab), s => s.Kind == "commands");
    }

    [Fact]
    public void The_pending_mark_leaves_the_other_notes_alone()
    {
        var notes = VmNotes.Build(new DateTime(2027, 1, 1), "Administrator", "p", "10.0.0.5", protect: false, tags: ["web"]);
        var marked = VmNotes.WithPendingCommands(notes, true);
        Assert.True(VmNotes.HasPendingCommands(marked));
        Assert.Equal(marked, VmNotes.WithPendingCommands(marked, true));
        Assert.Equal(VmNotes.Read(notes), VmNotes.Read(marked));
        Assert.Equal(["web"], VmNotes.ReadTags(marked));
        Assert.Equal(notes, VmNotes.WithPendingCommands(marked, false));
    }

    /// <summary>The guest side for real, in Windows PowerShell 5.1, with ProgramData moved to a temporary folder.</summary>
    [Theory]
    [InlineData("'héé ' + (1 + 1)\n# comment\nif ($true) {\n    'nested'\n}", "exit=0", "héé 2|nested")]
    [InlineData("'before'\nGet-Item C:\\nope-hvlab\n'after'", "exit=1", "before|nope-hvlab")]
    [InlineData("'before'\nexit 7", "exit=7", "before")]
    [InlineData("cmd /c 'echo warn 1>&2'\n'after'", "exit=0", "warn|after")]
    public async Task The_commands_script_stops_at_the_first_error_and_gives_its_output(string commands, string exit, string expected)
    {
        var folder = Directory.CreateTempSubdirectory("hvlab-pd-").FullName;
        var script = "[Console]::OutputEncoding = [Text.Encoding]::UTF8\r\n" + LabBlueprintService.CommandsScript(commands.Split('\n'));
        var start = new ProcessStartInfo("powershell.exe")
        {
            RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8, UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-OutputFormat", "Text", "-EncodedCommand",
                             Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script)) },
        };
        start.Environment["ProgramData"] = folder;
        start.Environment.Remove("PSModulePath");   // a pwsh parent would give its own modules to 5.1
        using var p = Process.Start(start)!;
        var output = await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();

        Assert.StartsWith(exit, output);
        foreach (var text in expected.Split('|')) Assert.Contains(text, output);
        if (exit == "exit=1") Assert.DoesNotContain("after", output.Replace("nope-hvlab", ""));
        // The log stays, the script does not
        Assert.Equal(["commands.log"], Directory.GetFiles(Path.Combine(folder, "HV-LAB")).Select(Path.GetFileName));
        Directory.Delete(folder, true);
    }

    // ─── Start and check ────────────────────────────────────────────────────

    private static string Report(string setup = "IMAGE_STATE_COMPLETE", string domain = "corp.lab.local", int role = 3, string ip = "192.168.100.11",
                                 string rest = "channel=True")
        => $"setup={setup}\r\ndomain={domain}\r\nrole={role}\r\nip=127.0.0.1\r\nip={ip}\r\n{rest}\r\n";

    private const string DcRest = "sysvol=True\r\ndirectory=corp.lab.local";

    private static VirtualMachine Machine(string name, string state = "Off") => new()
    {
        Id = $"ID-{name}", Name = name, State = state, GroupName = "LAB-AD", Heartbeat = "OK",
        Notes = VmNotes.Build(new DateTime(2027, 1, 1), name == "WEB01" ? "labadmin" : "Administrator", "Lab#2026", protect: false),
    };

    [Fact]
    public async Task A_healthy_lab_is_started_the_dc_first_and_every_vm_is_ready()
    {
        var probed = new List<string>();
        var (labs, hv) = Service((ip, port, _) => { probed.Add($"{ip}:{port}"); return Task.FromResult(true); });
        hv.Vms = [Machine("SRV01"), Machine("DC01"), Machine("WEB01")];
        hv.Guest = (account, _) => account == @"CORP\Administrator" ? Report(role: 5, ip: "192.168.100.10", rest: DcRest) : Report();
        var checks = await labs.CheckAsync(LabBlueprint.Parse(Json));

        Assert.Equal(["DC01", "SRV01", "WEB01"], checks.Select(c => c.Vm));
        Assert.All(checks, c => Assert.Equal(LabBlueprintService.Ready, c.Result));
        Assert.Equal($"{T("CHK_IsDc", "corp.lab.local")} · 192.168.100.10", checks[0].Detail);
        Assert.Equal($"{T("CHK_IsMember", "corp.lab.local")} · 192.168.100.11", checks[1].Detail);
        Assert.Equal(["192.168.100.20:22"], probed);
        Assert.Equal("power ID-DC01 Start", hv.Calls[0]);
        Assert.StartsWith("guest ID-DC01", hv.Calls[1]);   // it answers before the others start
        Assert.Equal(3, hv.Calls.Count(c => c.StartsWith("power")));
    }

    [Fact]
    public async Task Each_problem_of_a_lab_is_named()
    {
        var (labs, hv) = Service((_, _, _) => Task.FromResult(false));
        hv.Vms = [Machine("DC01", "Running"), Machine("SRV01", "Running"), Machine("WEB01", "Running")];
        hv.Guest = (_, _) => hv.Calls[^1].Contains("ID-DC01") ? Report(role: 5, ip: "192.168.100.10", rest: "sysvol=False\r\ndirectory=corp.lab.local")
                                                              : Report(ip: "169.254.3.4", rest: "channel=False");
        var checks = await labs.CheckAsync(LabBlueprint.Parse(Json));
        Assert.Equal((LabBlueprintService.Failed, T("CHK_NoSysvol")), (checks[0].Result, checks[0].Detail));
        Assert.Equal((LabBlueprintService.Failed, $"{T("CHK_IpMissing", "192.168.100.11")} · {T("CHK_NoChannel", "corp.lab.local")}"),
                     (checks[1].Result, checks[1].Detail));
        Assert.Equal((LabBlueprintService.Warning, T("CHK_NoSsh", "192.168.100.20")), (checks[2].Result, checks[2].Detail));

        // Not there at all, a password refused, no heartbeat
        hv.Vms = [Machine("DC01", "Running"), Machine("WEB01", "Running")];
        hv.Vms[1].Heartbeat = "";
        hv.Guest = (_, _) => throw new InvalidOperationException("The credential is invalid.");
        checks = await labs.CheckAsync(LabBlueprint.Parse(Json));
        Assert.Contains("The credential is invalid.", checks[0].Detail);
        Assert.Equal(T("CHK_NotDeployed"), checks[1].Detail);
        Assert.Equal((LabBlueprintService.Failed, T("CHK_NoHeartbeat")), (checks[2].Result, checks[2].Detail));
    }

    [Fact]
    public void A_report_is_compared_with_the_blueprint()
    {
        var lab = LabBlueprint.Parse(Json);
        List<string> Problems(LabVm vm, string report)
            => LabBlueprintService.Problems(lab, vm, LabBlueprintService.GuestReport.Parse(report)).Select(p => p.Text).ToList();

        Assert.Equal([T("CHK_Setup")], Problems(lab.Vms[1], Report(setup: "IMAGE_STATE_UNDEPLOYABLE")));
        Assert.Equal([T("CHK_IpOther", "192.168.100.99", "192.168.100.11")], Problems(lab.Vms[1], Report(ip: "192.168.100.99")));
        Assert.Equal([T("CHK_NotMember", "corp.lab.local")], Problems(lab.Vms[1], Report(domain: "", role: 2, rest: "")));
        Assert.Equal([T("CHK_NotDc", "corp.lab.local")], Problems(lab.Vms[0], Report(ip: "192.168.100.10")));
        Assert.Equal([T("CHK_NoDirectory", "corp.lab.local")],
                     Problems(lab.Vms[0], Report(role: 5, ip: "192.168.100.10", rest: "sysvol=True\r\ndirectory=")));

        // Without a fixed address, having none is worth a look, not a failure
        var dhcp = new LabVm { Name = "X", Base = "WindowsServer2025*" };
        var (text, serious) = Assert.Single(LabBlueprintService.Problems(lab, dhcp, LabBlueprintService.GuestReport.Parse(Report(ip: ""))));
        Assert.Equal((T("CHK_NoIp"), false), (text, serious));
    }

    // ─── Cancel ─────────────────────────────────────────────────────────────

    private static async Task<(LabsViewModel Vm, FakeHyperVService Hv)> EditorAsync(FakeHyperVService? hv = null)
    {
        var (labs, fake) = Service();
        var vm = new LabsViewModel(labs, hv ?? fake, new VhdxService(new FakePowerShellRunner(_ => "[]")), new FakeDialogService());
        var file = Path.Combine(Directory.CreateDirectory(labs.BlueprintsFolder()).FullName, "LAB-AD.json");
        await File.WriteAllTextAsync(file, Json);
        await vm.LoadAsync();
        await vm.OpenAsync(vm.Files.Single());
        return (vm, fake);
    }

    [Fact]
    public async Task Cancelling_a_deployment_keeps_what_exists_and_says_so()
    {
        var (vm, hv) = await EditorAsync();
        // The user cancels while the DC installs: it would otherwise be asked for 30 minutes
        hv.Guest = (_, _) =>
        {
            if (vm.CancelWorkCommand.CanExecute(null)) vm.CancelWorkCommand.Execute(null);
            throw new InvalidOperationException("The credential is invalid.");
        };
        Assert.False(vm.CancelWorkCommand.CanExecute(null));
        await vm.DeployCommand.ExecuteAsync(null);

        Assert.Equal(T("LABS_DeployCancelled", "LAB-AD"), vm.NoticeMessage);
        Assert.False(vm.HasError);                               // asked for: not shown as a failure
        Assert.False(vm.HasSuccess);
        Assert.True(vm.IsIdle);
        Assert.False(vm.IsLoading);
        Assert.Contains("group LAB-AD DC01", hv.Calls);          // found in the lab by the next deployment
        Assert.DoesNotContain("create SRV01", hv.Calls);
        Assert.Contains(vm.Plan, r => r.Name == "SRV01" && r.Action == LabBlueprintService.Create);
        Assert.Contains(vm.Plan, r => r.Name == "DC01" && r.Action == LabBlueprintService.Exists);
    }

    [Fact]
    public async Task Cancelling_a_check_says_so_until_the_next_action()
    {
        var (vm, hv) = await EditorAsync();
        await vm.DeployCommand.ExecuteAsync(null);
        await vm.SaveCommand.ExecuteAsync(null);                 // the list of labs is read again
        hv.Guest = (_, _) =>
        {
            if (vm.CancelWorkCommand.CanExecute(null)) vm.CancelWorkCommand.Execute(null);
            throw new InvalidOperationException("The credential is invalid.");
        };
        await vm.CheckLabCommand.ExecuteAsync(null);
        Assert.Equal(T("CHK_Cancelled"), vm.NoticeMessage);
        Assert.False(vm.HasError);
        Assert.False(vm.HasSuccess);
        await vm.LoadAsync();                                    // the user leaves the page and comes back
        Assert.True(vm.HasNotice);

        hv.Guest = null;
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.False(vm.HasNotice);
    }

    [Fact]
    public async Task A_controller_alone_in_its_lab_is_still_promoted_after_a_cancel()
    {
        var (labs, hv) = Service();
        var lab = LabBlueprint.Parse(Json);
        lab.Vms.RemoveRange(1, 2);
        lab.Vms[0].Commands = null;                              // nothing else asks for the controller
        using var cts = new CancellationTokenSource();
        hv.Guest = (_, _) => { cts.Cancel(); throw new InvalidOperationException("The credential is invalid."); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => labs.DeployAsync(lab, null, cts.Token));
        var domain = (await labs.PlanAsync(lab)).Single(s => s.Kind == "domain");
        Assert.Equal((LabBlueprintService.Create, T("LAB_DcPromote", "DC01")), (domain.Action, domain.Detail));

        var promoted = false;
        hv.Guest = (_, script) =>
        {
            if (script.Contains("Install-ADDSForest")) promoted = true;
            return script.Contains("DomainRole") ? "2" : Healthy(script);
        };
        await labs.DeployAsync(lab);
        Assert.True(promoted);
        Assert.Single(hv.Calls, c => c == "create DC01");
        Assert.False(VmNotes.HasPendingPromotion(hv.Vms[0].Notes));
        Assert.Equal("Lab#2026", hv.Vms[0].Credentials.Password);
        Assert.Equal(LabBlueprintService.Exists, (await labs.PlanAsync(lab)).Single(s => s.Kind == "domain").Action);
    }

    [Fact]
    public async Task The_page_shows_the_state_of_each_vm()
    {
        var (vm, hv) = await EditorAsync();
        hv.Vms = [Machine("DC01"), Machine("SRV01")];
        hv.Guest = (account, _) => account.StartsWith("CORP") ? Report(role: 5, ip: "192.168.100.10", rest: DcRest) : Report();
        await vm.CheckLabCommand.ExecuteAsync(null);
        Assert.Equal(["ready", "ready", "failed"], vm.Checks.Select(c => c.Action));
        Assert.Equal(T("CHK_NotReady", 1, 3, "WEB01"), vm.ErrorMessage);

        hv.Vms.Add(Machine("WEB01"));
        await vm.CheckLabCommand.ExecuteAsync(null);
        Assert.Equal(T("CHK_AllReady", "LAB-AD", 3), vm.SuccessMessage);
        Assert.False(vm.HasError);
    }
}
