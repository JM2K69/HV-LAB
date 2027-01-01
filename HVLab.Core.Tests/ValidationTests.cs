using HVLab.Services;
using HVLab.ViewModels;

namespace HVLab.Core.Tests;

public class PowerShellEscapeTests
{
    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("it's", "it''s")]
    [InlineData("‘a’", "‘‘a’’")]      // U+2018 / U+2019 also close a PowerShell single-quoted string
    [InlineData("‚b‛", "‚‚b‛‛")]      // U+201A / U+201B
    [InlineData("", "")]
    [InlineData(null, "")]
    public void Esc_doubles_every_single_quote_variant(string? input, string expected)
        => Assert.Equal(expected, PowerShellRunner.Esc(input));

    [Fact]
    public void Windows_powershell_gets_its_own_module_path_and_never_the_one_of_powershell_7()
    {
        var path = PowerShellWorker.WindowsPowerShellModulePath().Split(';');
        Assert.Contains(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\Modules"),
                        path, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(path, p => p.Contains(@"\PowerShell\7", StringComparison.OrdinalIgnoreCase)
                                      || p.EndsWith(@"Documents\PowerShell\Modules", StringComparison.OrdinalIgnoreCase));
    }
}

public class InputValidatorTests
{
    [Theory]
    [InlineData("SRV-01")]
    [InlineData("Win 11 Lab")]
    public void Valid_vm_names_pass(string name) => Assert.Null(InputValidator.CheckVmName(name));

    [Theory]
    [InlineData("", "Val_VmNameEmpty")]
    [InlineData("   ", "Val_VmNameEmpty")]
    [InlineData(@"..\evil", "Val_VmNameChars")]
    [InlineData("a/b", "Val_VmNameChars")]
    [InlineData("a:b", "Val_VmNameChars")]
    [InlineData(" lead", "Val_VmNameEdges")]
    [InlineData("dot.", "Val_VmNameEdges")]
    public void Invalid_vm_names_are_rejected(string name, string expectedKey)
        => Assert.Equal(expectedKey, InputValidator.CheckVmName(name));

    [Fact]
    public void Vm_name_longer_than_100_is_rejected()
        => Assert.Equal("Val_VmNameTooLong", InputValidator.CheckVmName(new string('a', 101)));

    [Theory]
    [InlineData("LAB-VM", true)]
    [InlineData("SRV01", true)]
    [InlineData("12345", false)]          // digits only
    [InlineData("-LAB", false)]
    [InlineData("TOO-LONG-NAME-123", false)] // 17 chars
    [InlineData("LAB_VM", false)]
    public void Computer_names_follow_netbios_rules(string name, bool valid)
        => Assert.Equal(valid, InputValidator.CheckComputerName(name) is null);

    [Theory]
    [InlineData("", true)]
    [InlineData("W269N-WFGWX-YVC9B-4J6C9-T83GX", true)]
    [InlineData("W269N-WFGWX-YVC9B-4J6C9", false)]
    [InlineData("W269N WFGWX YVC9B 4J6C9 T83GX", false)]
    public void Product_key_format(string key, bool valid)
        => Assert.Equal(valid, InputValidator.CheckProductKey(key) is null);

    [Theory]
    [InlineData("Insider", true)]
    [InlineData("WindowsServerInsider*", true)]
    [InlineData("*Insider*Azure*", true)]
    [InlineData("WindowsServer2025Standard(DesktopExperience)", true)]
    [InlineData("*", false)]                 // would replace every key of the catalog
    [InlineData("", false)]
    [InlineData("Insider Preview", false)]
    [InlineData("Insider';rm", false)]
    public void Product_key_pattern_of_the_settings(string pattern, bool valid)
        => Assert.Equal(valid, InputValidator.CheckKeyPattern(pattern) is null);

    [Theory]
    [InlineData("Win 11_Lab", "Win-11-Lab")]
    [InlineData("SERVER-WITH-A-LONG-NAME", "SERVER-WITH-A-L")]
    [InlineData("SMADX-EXAMEN-VM01", "SMADX-EXAMEN-01")]      // the number stays: VM01 and VM02 are two computers
    [InlineData("SMADX-EXAMEN-SRV-100", "SMADX-EXAMEN100")]
    [InlineData("WINDOWS-SERVER-2025", "WINDOWS-SER2025")]
    [InlineData("LAB-20250101123456789", "LAB-20250101123")]  // a long number cannot be kept whole
    [InlineData("12345678901234567890-01", "VM-123456789012")]
    [InlineData("2025", "VM-2025")]
    public void ToComputerName_produces_a_valid_name(string vmName, string expected)
    {
        var name = InputValidator.ToComputerName(vmName);
        Assert.Equal(expected, name);
        Assert.Null(InputValidator.CheckComputerName(name));
    }
}

public class NatAndBulkTests
{
    [Theory]
    [InlineData("192.168.100.1", 24, "192.168.100.1")]
    [InlineData(" 10.0.0.1 ", 16, "10.0.0.1")]
    [InlineData("10.0.0.1'; Remove-Item C:\\ -Recurse; '", 24, null)]
    [InlineData("::1", 24, null)]
    [InlineData("10.0.0.1", 31, null)]
    [InlineData("10.0.0.1", 7, null)]
    public void NormalizeGateway_accepts_only_ipv4_and_prefix_8_to_30(string ip, int prefix, string? expected)
        => Assert.Equal(expected, NatService.NormalizeGateway(ip, prefix));

    [Theory]
    [InlineData("192.168.100.1", 24, "192.168.100.0/24")]
    [InlineData("192.168.1.129", 25, "192.168.1.128/25")]
    [InlineData("10.0.5.1", 16, "10.0.0.0/16")]
    [InlineData("172.16.10.1", 28, "172.16.10.0/28")]
    [InlineData("172.16.10.30", 30, "172.16.10.28/30")]
    [InlineData("10.200.3.4", 8, "10.0.0.0/8")]
    public void Nat_prefix_is_the_masked_network(string gateway, int prefix, string expected)
        => Assert.Equal(expected, NatService.NetworkPrefix(gateway, prefix));

    [Fact]
    public void Bulk_names_are_numbered_with_two_digits()
        => Assert.Equal(["SRV-01", "SRV-02", "SRV-03"], VmCreationViewModelBase.BulkNames("SRV", 3));

    [Fact]
    public void Bulk_preview_is_truncated_after_ten_names()
    {
        var preview = VmCreationViewModelBase.FormatBulkPreview("LAB", 12);
        Assert.StartsWith("LAB-01  LAB-02", preview);
        Assert.Contains("LAB-10", preview);
        Assert.DoesNotContain("LAB-11", preview);
        Assert.EndsWith("(+2)", preview);
    }
}

public class WimImageInfoTests
{
    [Theory]
    [InlineData("Windows Server 2019 Standard (Desktop Experience)", "WindowsServer2019")]
    [InlineData("Windows Server 2025 Datacenter", "WindowsServer2025")]
    [InlineData("Windows 11 Enterprise", "Windows11")]
    [InlineData("Windows 10 Pro", "Windows10")]
    [InlineData("Custom image", null)]
    public void OsFamily_IsReadFromTheImageName(string imageName, string? expected) =>
        Assert.Equal(expected, new HVLab.Models.WimImageInfo { ImageName = imageName }.OsFamily);
}

public class BaseVhdxFormTests
{
    private static string Wim(string os, string version) =>
        "[" + string.Join(",", new[] { $"{os} Standard", $"{os} Standard (Desktop Experience)", $"{os} Pro" }
            .Select((n, i) => $"{{\"ImageIndex\":{i + 1},\"ImageName\":\"{n}\",\"Version\":\"{version}\",\"ImageSize\":1}}")) + "]";

    private static async Task<BaseVhdxViewModel> AnalyzeAsync(string json)
    {
        var vm = new BaseVhdxViewModel(new VhdxService(new FakePowerShellRunner(_ => json)), new FakeDialogService(), new FakeHyperVService());
        // Same as the Edition ComboBox: clearing its items pushes a null selection back
        vm.AvailableEditions.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) vm.SelectedEdition = null!;
        };
        var wim = Path.GetTempFileName();
        try
        {
            vm.WimPath = wim;   // starts the analysis
            await vm.AnalyzeWimCommand.ExecutionTask!;
        }
        finally { File.Delete(wim); }
        return vm;
    }

    [Fact]
    public async Task AnalyzingAServerWim_SelectsItsFamilyAndIndex()
    {
        var vm = await AnalyzeAsync(Wim("Windows Server 2022", "10.0.20348.5761"));
        Assert.Equal("WindowsServer2022", vm.SelectedOsFamily);
        Assert.Equal(2, vm.ImageIndex);
        Assert.StartsWith("BASE_WindowsServer2022Standard(DesktopExperience)_10.0.20348.5761", vm.PreviewFileName);
    }

    [Fact]
    public async Task AnalyzingAClientWim_SwitchesToClientEditionsWithoutError()
    {
        var vm = await AnalyzeAsync(Wim("Windows 11", "10.0.26100.1"));
        Assert.Equal("Windows11", vm.SelectedOsFamily);
        Assert.Equal("Pro", vm.SelectedEdition);
        Assert.Equal(3, vm.ImageIndex);
        Assert.True(vm.WimAnalyzed);
    }
}
