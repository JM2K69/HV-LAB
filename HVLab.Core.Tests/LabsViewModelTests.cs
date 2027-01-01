using HVLab.Models;
using HVLab.Services;
using HVLab.ViewModels;

namespace HVLab.Core.Tests;

/// <summary>The graphical lab editor: pick bases, sizes and network in the form, and it writes the JSON.</summary>
public class LabsViewModelTests
{
    private static (LabsViewModel Vm, FakeHyperVService Hv, FakeDialogService Dialogs, string Folder) Editor(bool answer = true)
    {
        var folder = Directory.CreateTempSubdirectory("hvlab-labs-").FullName;
        foreach (var name in new[] { "BASE_WindowsServer2025Standard_10.0.26100.4652_50", "BASE_LinuxAlma_9.6.0.0_40" })
            File.WriteAllBytes(Path.Combine(folder, name + ".vhdx"), [1]);
        // Created VMs appear, and a promoted DC answers at once (the template has one)
        var hv = new FakeHyperVService
        {
            Switches = [new VirtualSwitch { Name = "LAN", SwitchType = "Internal" }], AddCreatedVms = true,
            Guest = (_, script) => script.Contains("DomainRole") ? "5" : script.Contains("Get-ADDomain") ? "lab.local" : "",
        };
        var labs = new LabBlueprintService(hv, new FakeNatService(), new VhdxService(new FakePowerShellRunner(_ => "[]")))
        {
            BaseFolder = () => folder, VmsFolder = () => folder, GuestPoll = TimeSpan.Zero,
        };
        var dialogs = new FakeDialogService(answer);
        return (new LabsViewModel(labs, hv, new VhdxService(new FakePowerShellRunner(_ => "[]")), dialogs), hv, dialogs, folder);
    }

    [Fact]
    public async Task The_form_offers_the_host_bases_and_switches()
    {
        var (vm, _, _, _) = Editor();
        await vm.LoadAsync();
        Assert.Equal(["LinuxAlma*", "WindowsServer2025Standard*"], vm.BasePatterns);
        Assert.Equal(["LAN"], vm.SwitchNames);
        Assert.True(vm.HasNoEditor);
    }

    [Fact]
    public async Task Filling_the_form_generates_and_saves_the_json()
    {
        var (vm, _, _, folder) = Editor();
        await vm.LoadAsync();
        await vm.NewLabCommand.ExecuteAsync(null);
        Assert.True(vm.HasEditor);
        Assert.Equal(3, vm.Vms.Count);                                   // the template: DC, member, Linux

        vm.LabName = "LAB-WEB";
        vm.SwitchName = "LAN";
        vm.UseNat = false;
        vm.UseDomain = false;
        vm.Password = "Lab#2026";
        while (vm.Vms.Count > 0) vm.RemoveVmCommand.Execute(vm.Vms[0]);
        vm.AddVmCommand.Execute(null);
        var row = vm.Vms.Single();
        row.Name = "WEB01"; row.Base = "LinuxAlma*"; row.MemoryMB = 4096; row.Cpu = 4; row.User = "web";

        Assert.Contains("\"name\": \"WEB01\"", vm.JsonPreview);          // the JSON follows the form
        Assert.DoesNotContain("Lab#2026", vm.JsonPreview);               // password masked in the preview
        Assert.True(vm.IsDirty);

        Assert.True(await vm.SaveAsync());
        Assert.False(vm.IsDirty);
        var saved = LabBlueprint.Parse(File.ReadAllText(Path.Combine(folder, "Blueprints", "LAB-WEB.json")));
        var web = saved.Vms.Single();
        Assert.Equal(("LinuxAlma*", 4096L, 4, "web"), (web.Base, web.MemoryMB, web.Cpu, web.User));
        Assert.Null(saved.Nat);
        Assert.Single(vm.Files);
    }

    [Fact]
    public async Task New_lab_offers_the_ad_member_template()
    {
        var (vm, _, _, _) = Editor();
        await vm.LoadAsync();
        await vm.NewLabCommand.ExecuteAsync(LabBlueprintService.TemplateAdMember);
        Assert.Equal(["DC01", "SRV01"], vm.Vms.Select(r => r.Name));
        Assert.True(vm.Vms[0].DomainController);
        Assert.True(vm.Vms[1].Join);
        Assert.Equal("ad, dc", vm.Vms[0].Tags);
        Assert.True(vm.UseDomain);
    }

    [Fact]
    public async Task Ticking_a_controller_turns_the_lab_domain_on()
    {
        var (vm, _, _, folder) = Editor();
        await vm.LoadAsync();
        // A file with a controller and no domain (as the user had): it opens with the domain on
        var file = Path.Combine(folder, "Blueprints", "AD-Group.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, """
            { "name": "AD-Group", "switch": "LAN", "nat": { "gateway": "172.19.0.1" }, "password": "",
              "vms": [ { "name": "Core", "base": "WindowsServer2025*", "ip": "172.19.0.10", "domainController": true } ] }
            """);
        await vm.LoadAsync();
        vm.SelectedFile = vm.Files.Single(f => f.Name == "AD-Group");
        for (var i = 0; i < 50 && !vm.HasEditor; i++) await Task.Delay(10);
        Assert.True(vm.UseDomain);
        Assert.Equal("lab.local", vm.DomainName);

        Assert.Equal(LocalizationService.T("LABS_DomainNew", "Core"), vm.DomainHint);   // a new domain, created by Core

        // Without a controller the members join an existing domain; ticking one opens the domain card again
        vm.UseDomain = false;
        vm.Vms[0].DomainController = false;
        Assert.Equal(LocalizationService.T("LABS_DomainExisting"), vm.DomainHint);
        vm.Vms[0].DomainController = true;
        Assert.True(vm.UseDomain);
        Assert.Null(vm.ToBlueprint().Validate(requirePassword: false));
    }

    [Fact]
    public async Task Ticking_a_member_turns_the_lab_domain_on()
    {
        var (vm, _, _, _) = Editor();
        await vm.LoadAsync();
        await vm.NewLabCommand.ExecuteAsync(null);
        while (vm.Vms.Count > 0) vm.RemoveVmCommand.Execute(vm.Vms[0]);
        vm.UseDomain = false;
        vm.AddVmCommand.Execute(null);
        vm.Vms.Single().Base = "WindowsServer2025Standard*";
        Assert.False(vm.UseDomain);
        vm.Vms.Single().Join = true;                                     // else the member would silently join nothing
        Assert.True(vm.UseDomain);
    }

    [Fact]
    public async Task The_confirmation_repeats_what_the_plan_flags()
    {
        var (vm, hv, dialogs, _) = Editor(answer: false);
        hv.HostAddresses["vEthernet (LAN)"] = "192.168.100.1";           // the gateway, but no NAT behind it
        await vm.LoadAsync();
        await vm.NewLabCommand.ExecuteAsync(null);
        vm.SwitchName = "LAN";
        vm.Password = "Lab#2026";
        await vm.DeployCommand.ExecuteAsync(null);
        Assert.Contains(vm.Plan, s => s.Action == LabBlueprintService.Warning);
        Assert.EndsWith("\n\n" + LocalizationService.T("LAB_NatNone", "LAN"), dialogs.LastContent);
    }

    [Fact]
    public async Task Rows_keep_the_creation_order_and_drop_what_does_not_apply()
    {
        var (vm, _, _, _) = Editor();
        await vm.LoadAsync();
        await vm.NewLabCommand.ExecuteAsync(null);
        var linux = vm.Vms[2];
        vm.MoveUpCommand.Execute(linux);
        Assert.Same(linux, vm.Vms[1]);
        linux.Join = true;                                               // Linux: never joins the domain
        Assert.False(vm.ToBlueprint().Vms[1].Join);
        Assert.Null(vm.ToBlueprint().Vms[0].User);                       // Windows: no Linux user
    }

    [Fact]
    public async Task An_invalid_form_is_not_saved_and_says_why()
    {
        var (vm, _, _, _) = Editor();
        await vm.LoadAsync();
        await vm.NewLabCommand.ExecuteAsync(null);
        vm.Vms[0].Ip = "192.168.100.999";
        Assert.False(await vm.SaveAsync());
        Assert.Contains("DC01", vm.ErrorMessage);
    }

    [Fact]
    public async Task The_plan_shows_what_would_be_created()
    {
        var (vm, _, _, _) = Editor();
        await vm.LoadAsync();
        await vm.NewLabCommand.ExecuteAsync(null);
        vm.Password = "Lab#2026";
        await vm.CheckPlanCommand.ExecuteAsync(null);
        Assert.True(vm.HasPlan);
        Assert.Equal(3, vm.Plan.Count(p => p.Action == LabBlueprintService.Create && p.Kind == LocalizationService.T("LAB_Kind_vm")));
        vm.LabName = "OTHER";                                            // an edit makes the plan stale
        Assert.False(vm.HasPlan);
    }

    [Fact]
    public async Task Deploying_saves_then_creates_the_vms_after_confirmation()
    {
        var (vm, hv, _, _) = Editor();
        await vm.LoadAsync();
        await vm.NewLabCommand.ExecuteAsync(null);
        vm.Password = "Lab#2026";
        await vm.DeployCommand.ExecuteAsync(null);
        Assert.Equal(["DC01", "SRV01", "WEB01"], hv.CreatedNotes.Keys.Order());
        Assert.Contains("power ID-DC01 Start", hv.Calls);                // the template's DC is started and checked
        Assert.Contains(hv.Calls, c => c.StartsWith("group LAB-AD"));
        Assert.True(vm.HasSuccess);
        Assert.False(vm.IsDirty);
    }

    [Fact]
    public async Task An_exported_blueprint_opens_in_the_editor()
    {
        var (vm, _, _, folder) = Editor();
        var blueprints = Path.Combine(folder, "Blueprints");
        Directory.CreateDirectory(blueprints);
        var file = Path.Combine(blueprints, "EXPORTED.json");
        File.WriteAllText(file, new LabBlueprint { Name = "EXPORTED", Switch = "LAN", Vms = [new LabVm { Name = "A", Base = "LinuxAlma*" }] }.ToJson());
        var labs = (LabBlueprintService)typeof(LabsViewModel).GetField("<labs>P", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                       .GetValue(vm)!;
        labs.RequestedFile = file;
        await vm.LoadAsync();
        Assert.True(vm.HasEditor);
        Assert.Equal("EXPORTED", vm.LabName);
        Assert.Null(labs.RequestedFile);                                 // opened once
    }

    // ─── Import ─────────────────────────────────────────────────────────────

    /// <summary>A blueprint received from someone: commented, its password left empty.</summary>
    private const string Shared = """
        // Shared by a colleague: the comments stay in the copy
        { "name": "SHARED", "switch": "LAN", "password": "", "vms": [ { "name": "S01", "base": "LinuxAlma*" } ] }
        """;

    /// <summary>A file outside the Blueprints folder (Downloads, a share…).</summary>
    private static string Elsewhere(string content, string name = "shared.json")
    {
        var file = Path.Combine(Directory.CreateTempSubdirectory("hvlab-import-").FullName, name);
        File.WriteAllText(file, content);
        return file;
    }

    [Fact]
    public async Task An_imported_blueprint_is_copied_into_the_folder_and_opened()
    {
        var (vm, _, dialogs, folder) = Editor();
        await vm.LoadAsync();
        var file = Elsewhere(Shared);

        Assert.True(await vm.ImportAsync(file));
        var copy = Path.Combine(folder, "Blueprints", "SHARED.json");
        Assert.Equal(Shared, File.ReadAllText(copy));                    // copied as is, comments and all
        Assert.True(File.Exists(file));                                  // the original stays where it was
        Assert.Equal("SHARED", Assert.Single(vm.Files).Name);
        Assert.Equal("SHARED", vm.SelectedFile?.Name);
        Assert.True(vm.HasEditor);
        Assert.Equal(("SHARED", "S01"), (vm.LabName, vm.Vms.Single().Name));
        Assert.False(vm.IsDirty);
        Assert.Equal(LocalizationService.T("LABS_Imported", "SHARED", "SHARED.json"), vm.SuccessMessage);
        Assert.Equal(0, dialogs.Calls);                                  // no namesake: nothing to ask
    }

    [Theory]
    [InlineData("this is not JSON", null)]
    [InlineData("""{ "name": "EMPTY", "switch": "LAN", "vms": [] }""", "LAB_ErrNoVm")]
    [InlineData("""{ "name": "BAD", "switch": "LAN", "vms": [ { "name": "A", "base": "LinuxAlma*", "ip": "10.0.0.999" } ] }""", "LAB_ErrIp")]
    public async Task An_invalid_file_is_not_imported_and_says_why(string content, string? key)
    {
        var (vm, _, _, folder) = Editor();
        await vm.LoadAsync();

        Assert.False(await vm.ImportAsync(Elsewhere(content, "broken.json")));
        Assert.True(vm.HasError);
        Assert.StartsWith(LocalizationService.T("LABS_ImportInvalid", "broken.json", "").TrimEnd(), vm.ErrorMessage);
        if (key is not null) Assert.Contains(LocalizationService.T(key, "A"), vm.ErrorMessage);
        Assert.False(Directory.Exists(Path.Combine(folder, "Blueprints")) && Directory.GetFiles(Path.Combine(folder, "Blueprints")).Length > 0);
        Assert.Empty(vm.Files);
        Assert.True(vm.HasNoEditor);
        Assert.False(vm.HasSuccess);
    }

    [Theory]
    [InlineData(DialogChoice.Primary)]      // keep both: the import gets a free file name
    [InlineData(DialogChoice.Secondary)]    // replace the listed blueprint
    [InlineData(DialogChoice.None)]         // cancel: nothing changes
    public async Task A_lab_of_the_same_name_is_kept_beside_or_replaced(DialogChoice choice)
    {
        var (vm, _, dialogs, folder) = Editor();
        var blueprints = Path.Combine(folder, "Blueprints");
        Directory.CreateDirectory(blueprints);
        var listed = Path.Combine(blueprints, "SHARED.json");
        var before = new LabBlueprint { Name = "shared", Switch = "LAN", Vms = [new LabVm { Name = "OLD", Base = "LinuxAlma*" }] }.ToJson();
        File.WriteAllText(listed, before);
        await vm.LoadAsync();
        dialogs.Choice = choice;

        var imported = await vm.ImportAsync(Elsewhere(Shared));

        Assert.Equal(1, dialogs.Calls);
        Assert.Contains("SHARED", dialogs.LastContent);
        Assert.Equal(LocalizationService.T("LABS_ImportKeepBoth"), dialogs.LastPrimaryButton);   // the safe default
        Assert.Equal(choice != DialogChoice.None, imported);
        var files = Directory.GetFiles(blueprints).Select(Path.GetFileName).Order().ToList();
        switch (choice)
        {
            case DialogChoice.Primary:
                Assert.Equal(["SHARED-2.json", "SHARED.json"], files);
                Assert.Equal(before, File.ReadAllText(listed));
                Assert.Equal(Shared, File.ReadAllText(Path.Combine(blueprints, "SHARED-2.json")));
                Assert.Equal("SHARED-2", vm.SelectedFile?.Name);
                break;
            case DialogChoice.Secondary:
                Assert.Equal(["SHARED.json"], files);
                Assert.Equal(Shared, File.ReadAllText(listed));
                Assert.Equal("S01", vm.Vms.Single().Name);
                break;
            default:
                Assert.Equal(["SHARED.json"], files);
                Assert.Equal(before, File.ReadAllText(listed));
                Assert.True(vm.HasNoEditor);
                Assert.False(vm.HasError);
                break;
        }
    }

    [Fact]
    public async Task Importing_a_file_of_the_folder_only_opens_it()
    {
        var (vm, _, dialogs, folder) = Editor();
        var blueprints = Path.Combine(folder, "Blueprints");
        Directory.CreateDirectory(blueprints);
        var file = Path.Combine(blueprints, "SHARED.json");
        File.WriteAllText(file, Shared);
        await vm.LoadAsync();

        Assert.True(await vm.ImportAsync(file));
        Assert.Equal(0, dialogs.Calls);                                  // not its own namesake
        Assert.Single(Directory.GetFiles(blueprints));
        Assert.Equal("SHARED", vm.LabName);
    }

    // ─── Deploying next to VMs of the same name ─────────────────────────────

    [Fact]
    public async Task Deploying_over_a_namesake_vm_asks_first_and_says_why_when_cancelled()
    {
        var (vm, hv, dialogs, _) = Editor(answer: false);
        hv.Vms.Add(new VirtualMachine { Id = "ID-OLD-DC01", Name = "DC01", State = "Off", GroupName = "OLD-LAB" });
        await vm.LoadAsync();
        await vm.NewLabCommand.ExecuteAsync(null);                       // DC01, SRV01, WEB01
        vm.Password = "Lab#2026";

        await vm.DeployCommand.ExecuteAsync(null);

        Assert.Contains("DC01", dialogs.LastContent);
        Assert.Empty(hv.CreatedNotes);                                   // nothing created
        Assert.Equal(LocalizationService.T("LABS_TakenCancelled", "DC01"), vm.ErrorMessage);
        var dc = vm.Plan.Single(p => p.Name == "DC01");
        Assert.Equal((LabBlueprintService.Conflict, LocalizationService.T("LAB_VmTakenGroup", "OLD-LAB")), (dc.Action, dc.Detail));
    }

    [Fact]
    public async Task A_namesake_vm_the_user_accepts_is_taken_into_the_lab()
    {
        var (vm, hv, dialogs, _) = Editor();
        hv.Vms.Add(new VirtualMachine { Id = "ID-DC01", Name = "DC01", State = "Off" });
        await vm.LoadAsync();
        await vm.NewLabCommand.ExecuteAsync(null);
        vm.Password = "Lab#2026";

        await vm.DeployCommand.ExecuteAsync(null);

        Assert.Equal(1, dialogs.Calls);                                  // one question, with what will be created
        Assert.StartsWith(LocalizationService.T("LABS_TakenText", "DC01", "LAB-AD") + "\n\n", dialogs.LastContent);
        Assert.Equal(["SRV01", "WEB01"], hv.CreatedNotes.Keys.Order());  // DC01 is not created again
        Assert.Contains("group LAB-AD DC01,SRV01,WEB01", hv.Calls);
        Assert.True(vm.HasSuccess);
        Assert.Equal(LabBlueprintService.Exists, vm.Plan.Single(p => p.Name == "DC01").Action);   // now in the lab
    }

    [Fact]
    public async Task A_blocked_deployment_says_which_vm_and_why()
    {
        var (vm, hv, _, _) = Editor();
        await vm.LoadAsync();
        await vm.NewLabCommand.ExecuteAsync(null);
        vm.Password = "Lab#2026";
        vm.Vms[2].Base = "Ubuntu*";

        await vm.DeployCommand.ExecuteAsync(null);

        Assert.Equal($"{LocalizationService.T("LAB_CannotDeploy")} {LocalizationService.T("LAB_StepLine", "WEB01", LocalizationService.T("LAB_NoBase", "Ubuntu*"))}",
                     vm.ErrorMessage);
        Assert.Empty(hv.CreatedNotes);
    }
}
