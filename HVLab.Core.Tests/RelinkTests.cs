using HVLab.Models;
using HVLab.Services;

namespace HVLab.Core.Tests;

public class RelinkOptionsTests
{
    [Theory]
    [InlineData()]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("/?")]
    [InlineData("help")]
    public void No_argument_or_a_help_flag_shows_the_help(params string[] args)
        => Assert.Equal(RelinkMode.Help, RelinkOptions.Parse(args).Options?.Mode);

    [Fact]
    public void Import_takes_its_folder_the_bases_the_switch_and_apply()
    {
        var (o, error) = RelinkOptions.Parse(["import", @"E:\Récup VMs", "--bases", @"D:\Bases", "--bases", @"E:\Autres", "--switch", "LAN 1", "--apply"]);
        Assert.Null(error);
        Assert.Equal(RelinkMode.Import, o!.Mode);
        Assert.Equal(@"E:\Récup VMs", o.Folder);
        Assert.Equal([@"D:\Bases", @"E:\Autres"], o.Bases);
        Assert.Equal("LAN 1", o.Switch);
        Assert.True(o.Apply);
    }

    [Fact]
    public void Repair_can_be_limited_to_some_vms()
    {
        var (o, error) = RelinkOptions.Parse(["repair", "--vm", "SRV-01", "--vm", "DC 01", "--apply"]);
        Assert.Null(error);
        Assert.Equal(["SRV-01", "DC 01"], o!.Vms);
        var (import, importError) = RelinkOptions.Parse(["import", @"E:\VMs", "--vm", "SRV"]);
        Assert.Null(import);
        Assert.Equal(LocalizationService.T("RLK_ErrArgument", "--vm"), importError);   // import takes the whole folder
    }

    [Fact]
    public void Nothing_is_applied_without_apply()
    {
        var (o, _) = RelinkOptions.Parse(["repair"]);
        Assert.Equal(RelinkMode.Repair, o!.Mode);
        Assert.False(o.Apply);
        Assert.Empty(o.Bases);
    }

    [Theory]
    [InlineData("RLK_ErrCommand", "frobnicate")]
    [InlineData("RLK_ErrFolder", "import")]
    [InlineData("RLK_ErrFolder", "import", "--apply")]
    [InlineData("RLK_ErrValue", "import", @"E:\VMs", "--bases")]
    [InlineData("RLK_ErrValue", "import", @"E:\VMs", "--switch", "--apply")]
    [InlineData("RLK_ErrArgument", "import", @"E:\VMs", @"F:\Other")]
    [InlineData("RLK_ErrArgument", "repair", @"E:\VMs")]
    [InlineData("RLK_ErrArgument", "repair", "--switch", "LAN")]
    [InlineData("RLK_ErrArgument", "import", @"E:\VMs", "--force")]
    public void A_wrong_command_line_is_refused(string errorKey, params string[] args)
    {
        var (o, error) = RelinkOptions.Parse(args);
        Assert.Null(o);
        Assert.StartsWith(LocalizationService.T(errorKey, "§").Split('§')[0], error);
    }
}

public sealed class RelinkPlanTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "HVLab.RelinkTests", Guid.NewGuid().ToString("N"));

    public RelinkPlanTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string File(string relative)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, "");
        return path;
    }

    private string Dir(string relative) => Path.Combine(_root, relative);

    private static BrokenLink Link(string disk, string parent = @"C:\HV-LAB\BaseImages\BASE_WS2025_10.0.26100_64.vhdx") => new(disk, parent);

    [Fact]
    public void The_base_is_found_by_its_file_name_whatever_the_case_and_the_sub_folder()
    {
        var found = File(@"bases\2025\base_ws2025_10.0.26100_64.VHDX");
        var plan = VmRelinkService.Plan(Link(@"E:\R\SRV\SRV.vhdx"), [Dir("bases")]);
        Assert.True(plan.Found);
        Assert.Equal(found, plan.NewParent);
    }

    [Fact]
    public void The_base_folders_come_first_then_the_others_in_their_order()
    {
        var inBases = File(@"bases\BASE_WS2025_10.0.26100_64.vhdx");
        File(@"recovered\copy\BASE_WS2025_10.0.26100_64.vhdx");
        Assert.Equal(inBases, VmRelinkService.Plan(Link(@"E:\R\SRV.vhdx"), [Dir("bases"), Dir("recovered")]).NewParent);

        var onlyRecovered = VmRelinkService.Plan(Link(@"E:\R\SRV.vhdx", @"C:\old\Other.vhdx"), [Dir("bases"), Dir("recovered")]);
        Assert.False(onlyRecovered.Found);
        Assert.Empty(onlyRecovered.Candidates);
    }

    [Fact]
    public void Two_files_with_the_same_name_in_one_folder_are_ambiguous_and_none_is_chosen()
    {
        File(@"bases\a\BASE_WS2025_10.0.26100_64.vhdx");
        File(@"bases\b\BASE_WS2025_10.0.26100_64.vhdx");
        var plan = VmRelinkService.Plan(Link(@"E:\R\SRV.vhdx"), [Dir("bases")]);
        Assert.False(plan.Found);
        Assert.True(plan.Ambiguous);
        Assert.Equal(2, plan.Candidates.Count);
    }

    [Fact]
    public void A_disk_is_never_its_own_parent()
    {
        var disk = File(@"recovered\SRV\SRV.vhdx");
        var plan = VmRelinkService.Plan(Link(disk, @"C:\old\SRV.vhdx"), [Dir("recovered")]);
        Assert.False(plan.Found);
    }

    [Fact]
    public void A_missing_folder_is_skipped()
        => Assert.False(VmRelinkService.Plan(Link(@"E:\R\SRV.vhdx"), [Dir("nowhere")]).Found);

    [Fact]
    public void A_vm_is_imported_only_when_everything_it_needs_is_resolved()
    {
        var config = File(@"recovered\SRV\Virtual Machines\1234.vmcx");
        var disk = Path.Combine(Dir(@"recovered\SRV"), @"Virtual Hard Disks\SRV.vhdx");
        File(@"recovered\SRV\Virtual Hard Disks\SRV.vhdx");
        var folder = Dir("recovered");
        RecoveredVm Vm(bool registered = false, params VmIssue[] issues) => new("SRV", "1234", config, registered, issues);
        var found   = new LinkRepair(new BrokenLink(disk, @"C:\old\BASE.vhdx"), @"D:\Bases\BASE.vhdx", [@"D:\Bases\BASE.vhdx"]);
        var missing = new LinkRepair(new BrokenLink(disk, @"C:\old\BASE.vhdx"), null, []);
        var elsewhere = new LinkRepair(new BrokenLink(@"F:\other\X.vhdx", @"C:\old\BASE.vhdx"), null, []);

        Assert.True(VmRelinkService.CanImport(Vm(), [found, elsewhere], folder));
        Assert.True(VmRelinkService.CanImport(Vm(false, new VmIssue(VmIssueKind.Network, "switch"), new VmIssue(VmIssueKind.Dvd, "iso", @"C:\iso\a.iso")), [found], folder));
        Assert.True(VmRelinkService.CanImport(Vm(false, new VmIssue(VmIssueKind.Disk, "moved", @"C:\old\VMs\SRV\Virtual Hard Disks\SRV.vhdx")), [], folder));
        // A missing lab group is recreated, the memory of a checkpoint from another processor is dropped
        Assert.True(VmRelinkService.CanImport(Vm(false, new VmIssue(VmIssueKind.Group, "LAB", "8ef0b9a3-d46b-4e0a-a7b7-6642b9135b46"),
                                                 new VmIssue(VmIssueKind.Memory, "SRV - (12/16/2026)", "1e6b8d98-e76a-4cc7-bdf7-c82cb72977a6")), [], folder));

        Assert.False(VmRelinkService.CanImport(Vm(registered: true), [], folder));
        Assert.False(VmRelinkService.CanImport(Vm(), [missing], folder));
        Assert.False(VmRelinkService.CanImport(Vm(false, new VmIssue(VmIssueKind.Other, "version")), [], folder));
        Assert.False(VmRelinkService.CanImport(Vm(false, new VmIssue(VmIssueKind.Disk, "gone", @"C:\old\Gone.vhdx")), [], folder));
    }
}

public class RelinkCommandTests
{
    private const string Bases = @"D:\Bases";

    [Fact]
    public async Task Without_apply_nothing_is_changed()
    {
        var (fake, dir) = Scenario();
        try
        {
            var (code, text) = await Run(fake, ["import", dir.Recovered, "--bases", dir.Bases]);
            Assert.Equal(RelinkCommand.ExitOk, code);
            Assert.Empty(fake.Relinked);
            Assert.Empty(fake.Imported);
            Assert.Contains(LocalizationService.T("RLK_DryRun"), text);
            Assert.Contains(LocalizationService.T("RLK_Ready"), text);
        }
        finally { dir.Dispose(); }
    }

    [Fact]
    public async Task Apply_relinks_the_disks_then_imports_the_vms_not_registered_yet()
    {
        var (fake, dir) = Scenario(alsoRegistered: true);
        try
        {
            var (code, text) = await Run(fake, ["import", dir.Recovered, "--bases", dir.Bases, "--switch", "LAN", "--apply"]);
            Assert.Equal(RelinkCommand.ExitOk, code);
            Assert.Equal([(dir.Disk, dir.Base)], fake.Relinked);
            Assert.Equal([(dir.Config, "LAN")], fake.Imported.Select(i => (i.Config, i.Switch)));
            Assert.Contains(LocalizationService.T("RLK_Registered"), text);
            Assert.Contains(LocalizationService.T("RLK_SummaryImport", 1, 1, 0), text);
        }
        finally { dir.Dispose(); }
    }

    [Fact]
    public async Task A_missing_lab_group_and_a_checkpoint_from_another_processor_are_announced_and_do_not_block()
    {
        var (fake, dir) = Scenario();
        try
        {
            fake.Vms[0] = fake.Vms[0] with
            {
                Issues = [new VmIssue(VmIssueKind.Group, "SMADX-EXAMEN", "8ef0b9a3-d46b-4e0a-a7b7-6642b9135b46"),
                          new VmIssue(VmIssueKind.Memory, "SRV - (12/16/2026 - 1:31:06 PM)", "1e6b8d98-e76a-4cc7-bdf7-c82cb72977a6")],
            };
            var (code, text) = await Run(fake, ["import", dir.Recovered, "--bases", dir.Bases]);
            Assert.Equal(RelinkCommand.ExitOk, code);
            Assert.Contains(LocalizationService.T("RLK_Group", "SMADX-EXAMEN"), text);
            Assert.Contains(LocalizationService.T("RLK_Memory", "SRV - (12/16/2026 - 1:31:06 PM)"), text);
            Assert.Contains(LocalizationService.T("RLK_Ready"), text);
        }
        finally { dir.Dispose(); }
    }

    [Fact]
    public async Task A_refused_link_keeps_its_vm_out_of_hyper_v()
    {
        var (fake, dir) = Scenario();
        try
        {
            fake.RelinkError = new InvalidOperationException("ID mismatch");
            var (code, text) = await Run(fake, ["import", dir.Recovered, "--bases", dir.Bases, "--apply"]);
            Assert.Equal(RelinkCommand.ExitFailed, code);
            Assert.Empty(fake.Imported);
            Assert.Contains(LocalizationService.T("RLK_RelinkFailed", "SRV.vhdx", "ID mismatch"), text);
            Assert.Contains(LocalizationService.T("RLK_Skipped", "SRV"), text);
        }
        finally { dir.Dispose(); }
    }

    [Fact]
    public async Task A_base_not_found_is_reported_and_nothing_is_imported()
    {
        var (fake, dir) = Scenario(baseExists: false);
        try
        {
            var (code, text) = await Run(fake, ["import", dir.Recovered, "--bases", dir.Bases, "--apply"]);
            Assert.Equal(RelinkCommand.ExitFailed, code);
            Assert.Empty(fake.Relinked);
            Assert.Empty(fake.Imported);
            Assert.Contains(LocalizationService.T("RLK_NotFound"), text);
        }
        finally { dir.Dispose(); }
    }

    [Fact]
    public async Task An_unknown_switch_stops_before_anything_is_read()
    {
        var (fake, dir) = Scenario();
        try
        {
            var (code, text) = await Run(fake, ["import", dir.Recovered, "--switch", "Nope", "--apply"]);
            Assert.Equal(RelinkCommand.ExitUsage, code);
            Assert.Equal(0, fake.Reads);
            Assert.Contains(LocalizationService.T("RLK_ErrSwitch", "Nope"), text);
        }
        finally { dir.Dispose(); }
    }

    [Fact]
    public async Task Repair_relinks_the_stopped_vms_and_leaves_the_running_ones()
    {
        var (fake, dir) = Scenario();
        try
        {
            fake.Registered =
            [
                new BrokenLink(@"C:\VMs\A\A.vhdx", @"C:\old\BASE_WS2025_1_64.vhdx", "A", "Off"),
                new BrokenLink(@"C:\VMs\B\B.vhdx", @"C:\old\BASE_WS2025_1_64.vhdx", "B", "Running"),
            ];
            var (code, text) = await Run(fake, ["repair", "--bases", dir.Bases, "--apply"]);
            Assert.Equal(RelinkCommand.ExitFailed, code);   // B still needs to be stopped
            Assert.Equal([(@"C:\VMs\A\A.vhdx", dir.Base)], fake.Relinked);
            Assert.Contains(LocalizationService.T("RLK_Running"), text);
            Assert.Contains(LocalizationService.T("RLK_SummaryRepair", 1, 1), text);
        }
        finally { dir.Dispose(); }
    }

    [Fact]
    public async Task Repair_of_one_vm_never_touches_the_others()
    {
        var (fake, dir) = Scenario();
        try
        {
            fake.Registered =
            [
                new BrokenLink(@"C:\VMs\A\A.vhdx", @"C:\old\BASE_WS2025_1_64.vhdx", "A", "Off"),
                new BrokenLink(@"C:\VMs\B\B.vhdx", @"C:\old\BASE_WS2025_1_64.vhdx", "B", "Off"),
            ];
            var (code, _) = await Run(fake, ["repair", "--vm", "b", "--bases", dir.Bases, "--apply"]);
            Assert.Equal(RelinkCommand.ExitOk, code);
            Assert.Equal([(@"C:\VMs\B\B.vhdx", dir.Base)], fake.Relinked);
        }
        finally { dir.Dispose(); }
    }

    [Fact]
    public async Task Repair_with_nothing_broken_says_so()
    {
        var (fake, dir) = Scenario();
        try
        {
            var (code, text) = await Run(fake, ["repair"]);
            Assert.Equal(RelinkCommand.ExitOk, code);
            Assert.Contains(LocalizationService.T("RLK_NoBrokenLink"), text);
        }
        finally { dir.Dispose(); }
    }

    // ─── Helpers ──────────────────────────────────────────────────────────────

    private static async Task<(int Code, string Text)> Run(FakeRelinkService fake, string[] args)
    {
        var (options, error) = RelinkOptions.Parse(args);
        Assert.Null(error);
        var output = new StringWriter();
        var code = await new RelinkCommand(fake, output).RunAsync(options!, Bases);
        return (code, output.ToString());
    }

    internal sealed record Folders(string Root, string Recovered, string Bases, string Config, string Disk, string Base) : IDisposable
    {
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    /// <summary>A recovered SRV folder whose disk lost its base, and the base in the bases folder.</summary>
    internal static (FakeRelinkService, Folders) Scenario(bool baseExists = true, bool alsoRegistered = false)
    {
        var root = Path.Combine(Path.GetTempPath(), "HVLab.RelinkTests", Guid.NewGuid().ToString("N"));
        var recovered = Path.Combine(root, "recovered");
        var bases = Path.Combine(root, "bases");
        var config = Path.Combine(recovered, @"SRV\Virtual Machines\1234.vmcx");
        var disk = Path.Combine(recovered, @"SRV\Virtual Hard Disks\SRV.vhdx");
        var baseFile = Path.Combine(bases, "BASE_WS2025_1_64.vhdx");
        foreach (var f in new[] { config, disk }.Concat(baseExists ? [baseFile] : []))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(f)!);
            File.WriteAllText(f, "");
        }
        Directory.CreateDirectory(bases);
        var fake = new FakeRelinkService
        {
            Vms = [new RecoveredVm("SRV", "1234", config, false, [new VmIssue(VmIssueKind.Network, "Could not find Ethernet switch 'LAN-old'.")])],
            Links = [new BrokenLink(disk, @"C:\HV-LAB\BaseImages\BASE_WS2025_1_64.vhdx")],
        };
        if (alsoRegistered)
            fake.Vms.Add(new RecoveredVm("DC", "5678", Path.Combine(recovered, @"DC\Virtual Machines\5678.vmcx"), true, []));
        return (fake, new Folders(root, recovered, bases, config, disk, baseFile));
    }

    internal sealed class FakeRelinkService : IVmRelinkService
    {
        public List<RecoveredVm> Vms { get; set; } = [];
        public List<BrokenLink> Links { get; set; } = [];
        public List<BrokenLink> Registered { get; set; } = [];
        public Exception? RelinkError { get; set; }
        public int Reads { get; private set; }
        public List<(string Disk, string Parent)> Relinked { get; } = [];
        public List<(string Config, string? Switch)> Imported { get; } = [];

        public Task<List<BrokenLink>> FindBrokenLinksInFolderAsync(string folder) { Reads++; return Task.FromResult(Links); }
        public Task<List<BrokenLink>> FindBrokenLinksOfRegisteredVmsAsync() { Reads++; return Task.FromResult(Registered); }
        public Task<List<RecoveredVm>> ReadRecoveredVmsAsync(string folder) { Reads++; return Task.FromResult(Vms); }
        public Task<bool> SwitchExistsAsync(string name) => Task.FromResult(name == "LAN");
        public List<string> SwitchNames { get; set; } = ["LAN", "WAN"];
        public Task<List<string>> GetSwitchNamesAsync() => Task.FromResult(SwitchNames.ToList());

        public Task RelinkAsync(string disk, string parent)
        {
            if (RelinkError is not null) return Task.FromException(RelinkError);
            Relinked.Add((disk, parent));
            return Task.CompletedTask;
        }

        public Task<string> ImportAsync(string configPath, string folder, string? switchName)
        {
            Imported.Add((configPath, switchName));
            return Task.FromResult("SRV");
        }
    }
}
