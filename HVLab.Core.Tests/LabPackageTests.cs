using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Text.Json;
using HVLab.Models;
using HVLab.Services;
using HVLab.ViewModels;

namespace HVLab.Core.Tests;

/// <summary>A minimal VHDX file ([MS-VHDX]): headers, region table and parent locator, no data.</summary>
internal static class TestVhdx
{
    public static string Write(string path, Guid data, Guid? parent = null, string parentPath = "", bool tornHeader = false)
    {
        var file = new byte[1024 * 1024 + 128 * 1024];
        "vhdxfile"u8.CopyTo(file);
        Header(file.AsSpan(64 * 1024, 4096), sequence: 5, data);
        // The second header: older, or newer but torn by a crash. Neither is the current one
        Header(file.AsSpan(128 * 1024, 4096), sequence: tornHeader ? 9ul : 4ul, Guid.NewGuid());
        if (tornHeader) file[128 * 1024 + 100] ^= 0xFF;

        var region = file.AsSpan(192 * 1024);
        "regi"u8.CopyTo(region);
        BinaryPrimitives.WriteUInt32LittleEndian(region[8..], 1);
        new Guid("8B7CA206-4790-4B9A-B8FE-575F050F886E").TryWriteBytes(region[16..]);
        BinaryPrimitives.WriteInt64LittleEndian(region[32..], 1024 * 1024);

        var metadata = file.AsSpan(1024 * 1024);
        "metadata"u8.CopyTo(metadata);
        if (parent is { } linkage)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(metadata[10..], 1);
            new Guid("A8D35F2D-B30B-454D-ABF7-D3D84834AB0C").TryWriteBytes(metadata[32..]);
            BinaryPrimitives.WriteUInt32LittleEndian(metadata[48..], 64 * 1024);
            BinaryPrimitives.WriteInt32LittleEndian(metadata[52..], Locator(metadata[(64 * 1024)..], linkage, parentPath));
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, file);
        return path;
    }

    private static void Header(Span<byte> h, ulong sequence, Guid data)
    {
        "head"u8.CopyTo(h);
        BinaryPrimitives.WriteUInt64LittleEndian(h[8..], sequence);
        data.TryWriteBytes(h[32..]);
        var crc = uint.MaxValue;
        foreach (var b in h) crc = BitOperations.Crc32C(crc, b);
        BinaryPrimitives.WriteUInt32LittleEndian(h[4..], ~crc);
    }

    private static int Locator(Span<byte> locator, Guid linkage, string path)
    {
        var pairs = new[] { ("parent_linkage", linkage.ToString("B")), ("absolute_win32_path", path) };
        BinaryPrimitives.WriteUInt16LittleEndian(locator[18..], (ushort)pairs.Length);
        var offset = 20 + pairs.Length * 12;
        for (var i = 0; i < pairs.Length; i++)
        {
            var entry = locator[(20 + i * 12)..];
            var (key, value) = pairs[i];
            BinaryPrimitives.WriteInt32LittleEndian(entry, offset);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[8..], (ushort)(key.Length * 2));
            offset += Encoding.Unicode.GetBytes(key, locator[offset..]);
            BinaryPrimitives.WriteInt32LittleEndian(entry[4..], offset);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[10..], (ushort)(value.Length * 2));
            offset += Encoding.Unicode.GetBytes(value, locator[offset..]);
        }
        return offset;
    }
}

/// <summary>A folder deleted after the test.</summary>
public abstract class TempFolderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "HVLab.PackageTests", Guid.NewGuid().ToString("N"));
    protected TempFolderTests() => Directory.CreateDirectory(_root);
    protected string At(string relative) => Path.Combine(_root, relative);
    protected string Text(string relative, string content = "x")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(relative))!);
        File.WriteAllText(At(relative), content);
        return At(relative);
    }
    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
        GC.SuppressFinalize(this);
    }
}

/// <summary>The import tells the base of a disk from another one of the same name.</summary>
public class VhdxIdentityTests : TempFolderTests
{
    private static readonly Guid Right = Guid.NewGuid(), Wrong = Guid.NewGuid();
    private const string Name = "BASE_WS2025_1_64.vhdx";

    private string Disk(string parentPath) => TestVhdx.Write(At(@"lab\SRV\Virtual Hard Disks\SRV.vhdx"), Guid.NewGuid(), Right, parentPath);

    [Fact]
    public void The_identity_and_the_parent_are_read_from_the_file()
    {
        var disk = Disk(@"D:\Bases\" + Name);
        Assert.Equal((Right, @"D:\Bases\" + Name), (VhdxIdentity.Read(disk)!.Parent, VhdxIdentity.Read(disk)!.ParentPath));
        var right = TestVhdx.Write(At(Name), Right);
        Assert.Equal(new VhdxIdentity(Right, null), VhdxIdentity.Read(right));
        Assert.True(VhdxIdentity.IsParentOf(right, disk));
        Assert.False(VhdxIdentity.IsParentOf(TestVhdx.Write(At("other.vhdx"), Wrong), disk));
    }

    [Fact]
    public void A_header_torn_by_a_crash_is_not_the_current_one()
        => Assert.Equal(Right, VhdxIdentity.Read(TestVhdx.Write(At(Name), Right, tornHeader: true))!.Data);

    [Theory]
    [InlineData("")]
    [InlineData("conectix")]
    [InlineData("vhdxfile, then nothing")]
    public void Another_file_has_no_identity_and_decides_nothing(string content)
    {
        var file = Text("old.vhd", content);
        Assert.Null(VhdxIdentity.Read(file));
        Assert.Null(VhdxIdentity.IsParentOf(file, Disk(@"D:\old.vhd")));
        Assert.Null(VhdxIdentity.Read(At("missing.vhdx")));
    }

    [Fact]
    public void A_base_of_the_same_name_at_the_same_place_is_a_broken_link_when_it_is_another_disk()
    {
        var there = TestVhdx.Write(At($@"bases\{Name}"), Wrong);
        var disk  = Disk(there);
        var link  = Assert.Single(VmRelinkService.Broken([new BrokenLink(disk, there)]));
        Assert.True(link.WrongParent);
        // The link Hyper-V could not read at all is completed from the disk
        Assert.Equal(link, Assert.Single(VmRelinkService.Broken([new BrokenLink(disk, "")])));

        // The right one is in the folder of the lab: it is chosen, though the bases folder comes first
        var right = TestVhdx.Write(At($@"lab\Bases\{Name}"), Right);
        Assert.Equal(right, VmRelinkService.Plan(link, [At("bases"), At("lab")]).NewParent);

        TestVhdx.Write(there, Right);
        Assert.Empty(VmRelinkService.Broken([new BrokenLink(disk, there)]));
    }

    [Fact]
    public void A_missing_base_is_not_replaced_by_another_one_of_its_name()
    {
        var other = TestVhdx.Write(At($@"bases\{Name}"), Wrong);
        var link  = Assert.Single(VmRelinkService.Broken([new BrokenLink(Disk(@"Q:\gone\" + Name), @"Q:\gone\" + Name)]));
        Assert.False(link.WrongParent);
        var plan = VmRelinkService.Plan(link, [At("bases")]);
        Assert.False(plan.Found);
        Assert.Equal([other], plan.OtherDisks);
    }

    [Fact]
    public void A_renamed_base_is_found_by_its_identity_and_a_disk_made_from_it_is_not_taken_for_it()
    {
        // A differencing disk nobody wrote to yet has the identifier of its base
        TestVhdx.Write(At(@"bases\A.vhdx"), Right, Right, @"D:\x.vhdx");
        var renamed = TestVhdx.Write(At(@"bases\Windows Server.vhdx"), Right);
        Assert.Equal(renamed, VmRelinkService.Plan(new BrokenLink(Disk(@"Q:\" + Name), @"Q:\" + Name), [At("bases")]).NewParent);
    }

    [Fact]
    public void Two_copies_of_the_right_base_are_not_ambiguous()
    {
        var first = TestVhdx.Write(At($@"bases\1\{Name}"), Right);
        TestVhdx.Write(At($@"bases\2\{Name}"), Right);
        Assert.Equal(first, VmRelinkService.Plan(new BrokenLink(Disk(@"Q:\" + Name), @"Q:\" + Name), [At("bases")]).NewParent);
    }

    [Fact]
    public void A_disk_comes_from_the_folder_of_its_vm_when_two_vms_have_one_of_that_name()
    {
        var mine = Text(@"lab\SRV\Virtual Hard Disks\data.vhdx");
        Text(@"lab\DC\Virtual Hard Disks\data.vhdx");
        var vm = new RecoveredVm("SRV", "1", At(@"lab\SRV\Virtual Machines\1.vmcx"), false, []);
        Assert.Equal(mine, VmRelinkService.MovedDisk(new VmIssue(VmIssueKind.Disk, "", @"D:\VMs\data.vhdx"), vm, At("lab")));
    }
}

/// <summary>"Carry to another PC": what is copied, and the network the import creates from it.</summary>
public class LabPackageTests : TempFolderTests
{
    private const string Dc = "AAAAAAAA-0000-0000-0000-000000000001", Srv = "BBBBBBBB-0000-0000-0000-000000000002", Cp = "CCCCCCCC-0000-0000-0000-000000000003";

    private readonly FakeNatService _nat = new();
    private readonly FakePortForwardService _ports = new();
    private readonly FakeHyperVService _hv = new()
    {
        Switches = [new VirtualSwitch { Name = "LAB", SwitchType = "Internal" },
                    new VirtualSwitch { Name = "Default Switch", Id = "C08CB7B8-9B3C-408E-8E30-5E16A3AEB444", SwitchType = "Internal" }],
        HostAddresses = new() { ["vEthernet (LAB)"] = "172.16.0.1" },
    };

    private static readonly IReadOnlyList<VirtualMachine> Vms =
        [new() { Id = Dc, Name = "DC", State = "Off", GroupName = "AD" }, new() { Id = Srv, Name = "SRV", State = "Off", GroupName = "AD" }];

    /// <summary>A DC with a checkpoint and a member, on one base; the script of the plan answers with their files.</summary>
    private LabPackageService Service(string state = "Off", string? extraDisk = null)
    {
        _nat.Nats = [new NatNetwork { Name = "AD-NAT", SwitchName = "LAB", InternalIPInterfaceAddressPrefix = "172.16.0.0/24" }];
        var b = Text(@"src\Bases\BASE.vhdx", "the base");
        string dc = Text(@"src\DC\Virtual Hard Disks\DC.vhdx", "dc"), cp = Text(@"src\DC\Virtual Hard Disks\DC_1.avhdx", "checkpoint"),
               srv = Text(@"src\SRV\Virtual Hard Disks\SRV.vhdx", "srv");
        foreach (var f in new[] { $@"DC\Virtual Machines\{Dc}.vmcx", $@"DC\Virtual Machines\{Dc}.vmrs", $@"DC\Snapshots\{Cp}.vmcx", $@"SRV\Virtual Machines\{Srv}.vmcx" })
            Text(@"src\" + f, f);
        object Vm(string id, string name, string[] snapshots, string[] disks, string[] chain) => new
        {
            Id = id, Name = name, State = state, Config = At($@"src\{name}"), SnapshotConfig = At($@"src\{name}"),
            Snapshots = snapshots, Disks = disks, Chain = chain, Switches = new[] { "LAB", "Default Switch" }, Tpm = name == "SRV",
        };
        var json = JsonSerializer.Serialize(new[]
        {
            Vm(Dc, "DC", [Cp], [cp, dc], [cp, dc, b]),
            Vm(Srv, "SRV", [], extraDisk is null ? [srv] : [srv, extraDisk], extraDisk is null ? [srv, b] : [srv, b, extraDisk]),
        });
        return new LabPackageService(new FakePowerShellRunner(_ => json), _hv, _nat, _ports);
    }

    private string Destination => Directory.CreateDirectory(At("usb")).FullName;

    [Fact]
    public async Task The_folder_holds_each_vm_the_base_once_and_the_network()
    {
        var service = Service();
        var plan = await service.PlanAsync("AD", Vms);
        Assert.Equal(LocalizationService.T("PKG_WarnTpm", "SRV"), Assert.Single(plan.Warnings));

        var folder = await service.ExportAsync(plan, Destination);
        Assert.Equal(Path.Combine(Destination, "AD"), folder);
        Assert.Equal(new[]
        {
            @"Bases\BASE.vhdx", $@"DC\Snapshots\{Cp}.vmcx", @"DC\Virtual Hard Disks\DC.vhdx", @"DC\Virtual Hard Disks\DC_1.avhdx",
            $@"DC\Virtual Machines\{Dc}.vmcx", $@"DC\Virtual Machines\{Dc}.vmrs", "hvlab-lab.json",
            @"SRV\Virtual Hard Disks\SRV.vhdx", $@"SRV\Virtual Machines\{Srv}.vmcx",
        }.Order(StringComparer.Ordinal), Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f)).Order(StringComparer.Ordinal));
        Assert.Equal("the base", File.ReadAllText(Path.Combine(folder, @"Bases\BASE.vhdx")));

        var (_, lab) = Assert.Single(LabPackage.FindIn(Destination));
        Assert.Equal(("AD", "DC,SRV", "BASE.vhdx"), (lab.Name, string.Join(",", lab.Vms), string.Join(",", lab.Bases)));
        var sw = Assert.Single(lab.Switches);   // the Default Switch is on every PC
        Assert.Equal(("LAB", "Internal", "AD-NAT", "172.16.0.1", 24), (sw.Name, sw.Type, sw.NatName, sw.Gateway, sw.PrefixLength));

        // Never over another one
        Assert.Equal(Path.Combine(Destination, "AD-2"), await service.ExportAsync(plan, Destination));
    }

    [Fact]
    public async Task The_redirections_of_the_lab_go_with_its_nat_and_the_others_stay()
    {
        var service = Service();
        VirtualMachine[] vms = [Vms[0], new() { Id = Srv, Name = "SRV", State = "Off", GroupName = "AD", Notes = "IP : 192.168.50.9" }];
        // WEB is on the same NAT but stays here; its address is only known by its notes
        _hv.Vms = [.. vms, new() { Id = "web", Name = "WEB", State = "Off", Notes = "IP: 172.16.0.30" }];
        _ports.Forwards.AddRange([
            new("0.0.0.0", 8080, "172.16.0.10", 80), new("*", 2222, "172.16.0.10", 22),
            new("0.0.0.0", 8030, "172.16.0.30", 80),        // WEB
            new("0.0.0.0", 9000, "10.0.0.5", 80),           // not this lab
            new("127.0.0.1", 3390, "172.16.0.10", 3389),    // would be wider on the other PC
            new("0.0.0.0", 8050, "192.168.50.9", 80),       // SRV, outside the NAT of the lab
        ]);
        _ports.Open.Add(8080);

        var plan = await service.PlanAsync("AD", vms);
        Assert.Equal([new PackageForward(8080, "172.16.0.10", 80, true), new PackageForward(2222, "172.16.0.10", 22, false)], Assert.Single(plan.Lab.Switches).Forwards);
        Assert.Equal(LocalizationService.T("PKG_WarnForwards", "3390 → 172.16.0.10:3389, 8050 → 192.168.50.9:80"), plan.Warnings[0]);

        await service.ExportAsync(plan, Destination);
        Assert.Equal(plan.Lab.Switches[0].Forwards, Assert.Single(LabPackage.FindIn(Destination)).Lab.Switches[0].Forwards);

        var dialogs = new FakeDialogService(answer: false);
        await new LabCarryViewModel(service, dialogs).CarryAsync("AD", vms, () => Destination);
        Assert.Contains(LocalizationService.T("PKG_ConfirmForwards", "8080 → 172.16.0.10:80, 2222 → 172.16.0.10:22"), dialogs.LastContent);
    }

    [Fact]
    public async Task A_cancelled_copy_leaves_nothing_and_touches_nothing_else()
    {
        var service = Service();
        var plan = await service.PlanAsync("AD", Vms);
        Text(@"usb\mine.txt");
        using var cancelled = new CancellationTokenSource();
        var progress = new CancelAtFirst(cancelled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ExportAsync(plan, Destination, progress, cancelled.Token));
        Assert.Equal([At(@"usb\mine.txt")], Directory.GetFileSystemEntries(Destination));
        Assert.Equal("srv", File.ReadAllText(At(@"src\SRV\Virtual Hard Disks\SRV.vhdx")));
    }

    private sealed class CancelAtFirst(CancellationTokenSource source) : IProgress<string>
    {
        public void Report(string value) => source.Cancel();
    }

    [Fact]
    public async Task A_vm_that_uses_its_disk_is_not_copied()
    {
        var service = Service();
        var plan = await service.PlanAsync("AD", Vms);
        using (new FileStream(At(@"src\SRV\Virtual Hard Disks\SRV.vhdx"), FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            await Assert.ThrowsAsync<IOException>(() => service.ExportAsync(plan, Destination));
        Assert.Empty(Directory.GetFileSystemEntries(Destination));
    }

    [Fact]
    public async Task What_cannot_be_carried_is_said_before_anything_is_copied()
    {
        Assert.Equal(LocalizationService.T("PKG_ErrOn", "DC, SRV"),
            (await Assert.ThrowsAsync<InvalidOperationException>(() => Service(state: "Saved").PlanAsync("AD", Vms))).Message);
        Assert.Equal(LocalizationService.T("PKG_ErrDisk", "SRV", "Disk 2 1.00 TB Bus 0"),
            (await Assert.ThrowsAsync<InvalidOperationException>(() => Service(extraDisk: "Disk 2 1.00 TB Bus 0").PlanAsync("AD", Vms))).Message);
        Assert.Equal(LocalizationService.T("PKG_ErrDiskMissing", "SRV", At("gone.vhdx")),
            (await Assert.ThrowsAsync<FileNotFoundException>(() => Service(extraDisk: At("gone.vhdx")).PlanAsync("AD", Vms))).Message);
        var twin = Text(@"elsewhere\SRV.vhdx");
        Assert.Equal(LocalizationService.T("PKG_ErrSameName", "SRV", At(@"src\SRV\Virtual Hard Disks\SRV.vhdx"), twin),
            (await Assert.ThrowsAsync<InvalidOperationException>(() => Service(extraDisk: twin).PlanAsync("AD", Vms))).Message);
    }

    // ─── The view model: what the user is asked ───────────────────────────────

    [Fact]
    public async Task The_folder_is_asked_only_when_the_vms_are_off_and_the_copy_is_confirmed()
    {
        var asked = 0;
        string? Pick() { asked++; return Destination; }
        var dialogs = new FakeDialogService(answer: false);
        var carry = new LabCarryViewModel(Service(), dialogs);

        await carry.CarryAsync("AD", [new VirtualMachine { Id = Dc, Name = "DC", State = "Running" }], Pick);
        Assert.Equal((LocalizationService.T("PKG_ErrOn", "DC"), 0), (carry.Error, asked));

        await carry.CarryAsync("AD", Vms, Pick);
        Assert.Equal((false, false, 1, 1), (carry.HasError, carry.HasResult, asked, dialogs.Calls));
        Assert.Empty(Directory.GetFileSystemEntries(Destination));

        dialogs.Answer = true;
        await carry.CarryAsync("AD", Vms, Pick);
        Assert.Equal((LocalizationService.T("PKG_Done", Path.Combine(Destination, "AD")), false), (carry.Result, carry.IsRunning));
    }

    // ─── Import: the network on the other PC ────────────────────────────

    private static LabPackage Lab(string type = "Internal", string? gateway = "172.16.0.1")
        => new() { Name = "AD", Switches = [new PackageSwitch { Name = "LAB", Type = type, NatName = "AD-NAT", Gateway = gateway }] };

    private (LabPackageService Service, FakeHyperVService Hv, FakeNatService Nat) OtherPc(FakePortForwardService? ports = null)
    {
        var (hv, nat) = (new FakeHyperVService(), new FakeNatService());
        return (new LabPackageService(new FakePowerShellRunner(_ => "[]"), hv, nat, ports ?? new()), hv, nat);
    }

    [Fact]
    public async Task The_switch_and_its_nat_are_created_when_they_are_missing()
    {
        var (service, hv, nat) = OtherPc();
        Assert.Equal([("switch", "create"), ("nat", "create")], (await service.PlanNetworkAsync(Lab())).Select(s => (s.Kind, s.Action)));
        Assert.Empty(hv.Calls);
        await service.CreateNetworkAsync(Lab());
        Assert.Equal(["internal-switch LAB"], hv.Calls);
        Assert.Equal(["AD-NAT LAB 172.16.0.1/24"], nat.Created);
    }

    [Fact]
    public async Task A_subnet_taken_here_or_an_address_that_is_not_one_creates_nothing()
    {
        var (service, hv, nat) = OtherPc();
        hv.HostAddresses["vEthernet (Other)"] = "172.16.0.1";
        Assert.Contains("vEthernet (Other)", (await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateNetworkAsync(Lab()))).Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateNetworkAsync(Lab(gateway: "1'; Remove-VM *")));
        Assert.Empty(hv.Calls);
        Assert.Empty(nat.Created);
        // An external switch depends on a network card: it is announced, never created
        Assert.Equal(LabBlueprintService.Warning, Assert.Single(await service.PlanNetworkAsync(Lab("External"))).Action);
    }

    private static LabPackage LabWith(params PackageForward[] forwards)
    {
        var lab = Lab();
        lab.Switches[0].Forwards = [.. forwards];
        return lab;
    }

    [Fact]
    public async Task A_redirection_that_cannot_be_created_never_stops_the_network()
    {
        var ports = new FakePortForwardService();
        var (service, _, nat) = OtherPc(ports);
        ports.Busy.Add(80);
        ports.Forwards.Add(new("0.0.0.0", 2222, "172.16.0.10", 22));
        var lab = LabWith(new(8080, "172.16.0.10", 80, true), new(80, "172.16.0.10", 80, true), new(2222, "172.16.0.10", 22, false),
                          new(8081, "192.168.1.1", 80, true), new(0, "172.16.0.10", 80, true), new(8082, "172.16.0.10; x", 80, true));
        var plan = await service.PlanNetworkAsync(lab);
        // Taken here, already there, then a file edited by hand: out of the NAT of the lab, no such port, no such address
        Assert.Equal([("8080", "create"), ("80", "warning"), ("2222", "exists"), ("8081", "warning"), ("0", "warning"), ("8082", "warning")],
                     plan.Where(s => s.Kind == "forward").Select(s => (s.Name, s.Action)));
        Assert.Equal([8080], LabPackageService.PortsToOpen(lab, plan));

        Assert.Empty(await service.CreateNetworkAsync(lab));
        Assert.Single(nat.Created);
        Assert.Equal([2222, 8080], ports.Forwards.Select(f => f.ListenPort));
        Assert.True(ports.FirewallOpened);

        // Windows refuses the port at the last moment: said, the rest is there
        ports.Forwards.Clear();
        ports.Fails = new InvalidOperationException("reserved");
        Assert.Equal(LocalizationService.T("PKG_ForwardFailed", 8080, "reserved"), Assert.Single(await service.CreateNetworkAsync(LabWith(new PackageForward(8080, "172.16.0.10", 80, true)))));
    }

    [Fact]
    public async Task A_redirection_needs_the_nat_of_the_lab()
    {
        var (service, hv, _) = OtherPc();
        // The switch is there with another address: the VMs are not reached through this PC
        hv.Switches = [new VirtualSwitch { Name = "LAB", SwitchType = "Internal" }];
        hv.HostAddresses["vEthernet (LAB)"] = "10.1.1.1";
        var step = (await service.PlanNetworkAsync(LabWith(new PackageForward(8080, "172.16.0.10", 80, false)))).Single(s => s.Kind == "forward");
        Assert.Equal((LabBlueprintService.Warning, LocalizationService.T("PKG_ForwardNoNat", "172.16.0.10:80")), (step.Action, step.Detail));
        // A file without the list, or written by hand with an empty one
        var lab = JsonSerializer.Deserialize<LabPackage>("""{"Switches":[{"Name":"NEW","Gateway":"172.16.9.1","Forwards":null}]}""")!;
        Assert.DoesNotContain(await service.PlanNetworkAsync(lab), s => s.Kind == "forward");
    }

    [Fact]
    public async Task The_window_says_which_ports_it_opens_and_imports_the_vms_without_a_failed_redirection()
    {
        var (fake, dir) = RelinkCommandTests.Scenario();
        using (dir)
        {
            File.WriteAllText(Path.Combine(dir.Recovered, LabPackage.FileName), LabWith(new(8080, "172.16.0.10", 80, true), new(2222, "172.16.0.10", 22, false)).ToJson());
            var ports = new FakePortForwardService { Fails = new InvalidOperationException("reserved") };
            var dialogs = new FakeDialogService();
            var vm = new RelinkViewModel(fake, dialogs, dir.Bases, OtherPc(ports).Service) { RecoveredFolder = dir.Recovered };
            await vm.AnalyzeAsync();
            await vm.ApplyAsync();
            Assert.Contains(LocalizationService.T("RLKUI_ConfirmPorts", "8080"), dialogs.LastContent);
            Assert.Equal([RelinkItemStatus.Done, RelinkItemStatus.Done], vm.Items.Select(i => i.Status));
            Assert.Contains(LocalizationService.T("PKG_ForwardFailed", 8080, "reserved"), vm.Items[0].StatusText);
            Assert.Equal(LocalizationService.T("RLKUI_Applied", 2, 2), vm.Status);
            Assert.Single(fake.Imported);
        }
    }

    [Fact]
    public async Task The_window_creates_the_network_before_it_imports_the_vms()
    {
        var (fake, dir) = RelinkCommandTests.Scenario();
        using (dir)
        {
            fake.Vms[0] = fake.Vms[0] with { Issues = [new VmIssue(VmIssueKind.Network, "Could not find Ethernet switch 'LAB'.", "LAB")] };
            File.WriteAllText(Path.Combine(dir.Recovered, LabPackage.FileName), Lab().ToJson());
            var (service, hv, nat) = OtherPc();
            var vm = new RelinkViewModel(fake, new FakeDialogService(), dir.Bases, service) { RecoveredFolder = dir.Recovered };
            await vm.AnalyzeAsync();
            Assert.Equal([LocalizationService.T("RLKUI_LabNetwork", "AD"), "SRV"], vm.Items.Select(i => i.Title));
            Assert.Contains(LocalizationService.T("RLKUI_NetworkLab", "LAB"), vm.Items[1].Details);
            Assert.Empty(hv.Calls);

            // The network fails: the VM is not imported disconnected, it stays ready
            hv.HostAddresses["vEthernet (Other)"] = "172.16.0.1";
            await vm.ApplyAsync();
            Assert.Equal([RelinkItemStatus.Failed, RelinkItemStatus.Ready], vm.Items.Select(i => i.Status));
            Assert.Empty(fake.Imported);

            hv.HostAddresses.Clear();
            await vm.AnalyzeAsync();
            await vm.ApplyAsync();
            Assert.Equal(["internal-switch LAB"], hv.Calls);
            Assert.Single(nat.Created);
            Assert.Single(fake.Imported);
        }
    }

    [Fact]
    public async Task The_console_creates_the_network_only_with_apply()
    {
        var (fake, dir) = RelinkCommandTests.Scenario();
        using (dir)
        {
            File.WriteAllText(Path.Combine(dir.Recovered, LabPackage.FileName), Lab().ToJson());
            var (service, hv, _) = OtherPc();
            async Task<(int, string)> Run(params string[] more)
            {
                var output = new StringWriter();
                var (options, _) = RelinkOptions.Parse(["import", dir.Recovered, "--bases", dir.Bases, .. more]);
                return (await new RelinkCommand(fake, output, service).RunAsync(options!, dir.Bases), output.ToString());
            }
            var (code, text) = await Run();
            Assert.Equal(RelinkCommand.ExitOk, code);
            Assert.Contains(LocalizationService.T("RLKUI_LabNetwork", "AD"), text);
            Assert.Empty(hv.Calls);

            (code, text) = await Run("--apply");
            Assert.Equal(RelinkCommand.ExitOk, code);
            Assert.Contains(LocalizationService.T("RLK_NetworkReady", "AD"), text);
            Assert.Equal(["internal-switch LAB"], hv.Calls);
            Assert.Single(fake.Imported);
        }
    }

    [Fact]
    public void A_damaged_file_is_left_out()
    {
        Text($@"usb\{LabPackage.FileName}", "{ not json");
        Assert.Empty(LabPackage.FindIn(Destination));
    }
}
