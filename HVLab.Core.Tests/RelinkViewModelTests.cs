using HVLab.Models;
using HVLab.Services;
using HVLab.ViewModels;
using static HVLab.Core.Tests.RelinkCommandTests;

namespace HVLab.Core.Tests;

/// <summary>The import page: same analysis as the console, then only the ticked items are applied.</summary>
public class RelinkViewModelTests
{
    private static RelinkViewModel Vm(FakeRelinkService fake, Folders dir, bool confirm = true)
        => new(fake, new FakeDialogService(confirm), dir.Bases) { RecoveredFolder = dir.Recovered };

    [Fact]
    public async Task Analysis_lists_each_vm_with_its_link_and_ticks_only_the_ready_ones()
    {
        var (fake, dir) = Scenario(alsoRegistered: true);
        try
        {
            var vm = Vm(fake, dir);
            await vm.AnalyzeAsync();

            Assert.Empty(vm.ErrorMessage);
            Assert.True(vm.HasAnalyzed);
            var srv = Assert.Single(vm.Items, i => i.Title == "SRV");
            Assert.Equal(RelinkItemStatus.Ready, srv.Status);
            Assert.True(srv.IsSelected);
            Assert.Contains(LocalizationService.T("RLKUI_FoundParent", dir.Base), srv.Details);
            Assert.Contains(srv.Details, d => d.StartsWith(LocalizationService.T("RLKUI_Network", "")));
            var dc = Assert.Single(vm.Items, i => i.Title == "DC");
            Assert.Equal(RelinkItemStatus.Registered, dc.Status);
            Assert.False(dc.IsSelected);
            Assert.False(dc.CanSelect);
            Assert.Empty(fake.Relinked);   // an analysis changes nothing
            Assert.Empty(fake.Imported);
        }
        finally { dir.Dispose(); }
    }

    [Fact]
    public async Task Coming_back_to_the_page_keeps_the_result_and_the_choices()
    {
        var (fake, dir) = Scenario();
        using (dir)
        {
            var vm = Vm(fake, dir);
            await vm.RefreshAsync(dir.Bases);
            vm.SwitchIndex = 2;
            await vm.AnalyzeAsync();

            fake.SwitchNames = ["DMZ", "LAN", "WAN"];   // one was created in the meantime
            await vm.RefreshAsync(dir.Bases);
            Assert.Equal("WAN", vm.Switches[vm.SwitchIndex]);
            Assert.True(vm.HasAnalyzed);
            Assert.Single(vm.Items);
            fake.SwitchNames = ["DMZ"];
            await vm.RefreshAsync(dir.Bases);
            Assert.Equal(0, vm.SwitchIndex);

            // The radio buttons of a page shown again first report no selection
            vm.ModeIndex = 1;
            vm.ModeIndex = -1;
            Assert.True(vm.IsRepairMode);

            // The folder of the settings is followed, unless the user chose others
            await vm.RefreshAsync(@"D:\Bases");
            Assert.Equal(@"D:\Bases", vm.BasesFolder);
            vm.AddBasesFolder(@"E:\Old");
            await vm.RefreshAsync(@"F:\Bases");
            Assert.Equal(@"D:\Bases; E:\Old", vm.BasesFolder);
        }
    }

    [Fact]
    public async Task Apply_relinks_then_imports_the_ticked_vm_on_the_chosen_switch()
    {
        var (fake, dir) = Scenario();
        try
        {
            var vm = Vm(fake, dir);
            await vm.LoadSwitchesAsync();
            Assert.Equal([LocalizationService.T("RLKUI_Disconnect"), "LAN", "WAN"], vm.Switches);
            vm.SwitchIndex = 1;
            await vm.AnalyzeAsync();
            Assert.True(vm.ApplyCommand.CanExecute(null));

            await vm.ApplyAsync();

            Assert.Equal([(dir.Disk, dir.Base)], fake.Relinked);
            Assert.Equal([(dir.Config, (string?)"LAN")], fake.Imported);
            Assert.Equal(RelinkItemStatus.Done, vm.Items[0].Status);
            Assert.Equal(LocalizationService.T("RLKUI_Applied", 1, 0), vm.Status);
            Assert.False(vm.ApplyCommand.CanExecute(null));   // nothing left to apply
        }
        finally { dir.Dispose(); }
    }

    [Fact]
    public async Task A_lab_group_and_a_checkpoint_memory_are_shown_and_the_memory_loss_is_confirmed()
    {
        var (fake, dir) = Scenario();
        try
        {
            fake.Vms[0] = fake.Vms[0] with
            {
                Issues = [new VmIssue(VmIssueKind.Group, "SMADX-EXAMEN", "8ef0b9a3-d46b-4e0a-a7b7-6642b9135b46"),
                          new VmIssue(VmIssueKind.Memory, "SRV - (12/16/2026 - 1:31:06 PM)", "1e6b8d98-e76a-4cc7-bdf7-c82cb72977a6")],
            };
            var dialogs = new FakeDialogService();
            var vm = new RelinkViewModel(fake, dialogs, dir.Bases) { RecoveredFolder = dir.Recovered };
            await vm.AnalyzeAsync();

            var srv = Assert.Single(vm.Items);
            Assert.Equal(RelinkItemStatus.Ready, srv.Status);
            Assert.Contains(LocalizationService.T("RLKUI_Group", "SMADX-EXAMEN"), srv.Details);
            Assert.Contains(LocalizationService.T("RLKUI_Memory", "SRV - (12/16/2026 - 1:31:06 PM)"), srv.Details);

            await vm.ApplyAsync();
            Assert.Contains(LocalizationService.T("RLKUI_ConfirmMemory", "SRV - (12/16/2026 - 1:31:06 PM)"), dialogs.LastContent);
            Assert.Equal([(dir.Config, (string?)null)], fake.Imported);
        }
        finally { dir.Dispose(); }
    }

    [Fact]
    public async Task The_cards_are_disconnected_by_default()
    {
        var (fake, dir) = Scenario();
        try
        {
            var vm = Vm(fake, dir);
            await vm.LoadSwitchesAsync();
            await vm.AnalyzeAsync();
            await vm.ApplyAsync();
            Assert.Equal([(dir.Config, (string?)null)], fake.Imported);
        }
        finally { dir.Dispose(); }
    }

    [Fact]
    public async Task An_unticked_vm_is_left_alone()
    {
        var (fake, dir) = Scenario();
        try
        {
            var vm = Vm(fake, dir);
            await vm.AnalyzeAsync();
            vm.Items[0].IsSelected = false;
            Assert.False(vm.ApplyCommand.CanExecute(null));
            await vm.ApplyAsync();
            Assert.Empty(fake.Relinked);
            Assert.Empty(fake.Imported);
        }
        finally { dir.Dispose(); }
    }

    [Fact]
    public async Task Cancelling_the_confirmation_changes_nothing()
    {
        var (fake, dir) = Scenario();
        try
        {
            var vm = Vm(fake, dir, confirm: false);
            await vm.AnalyzeAsync();
            await vm.ApplyAsync();
            Assert.Empty(fake.Relinked);
            Assert.Empty(fake.Imported);
            Assert.Equal(RelinkItemStatus.Ready, vm.Items[0].Status);
        }
        finally { dir.Dispose(); }
    }

    [Fact]
    public async Task A_link_refused_by_hyper_v_keeps_the_vm_out_and_shows_why()
    {
        var (fake, dir) = Scenario();
        try
        {
            fake.RelinkError = new InvalidOperationException("ID mismatch");
            var vm = Vm(fake, dir);
            await vm.AnalyzeAsync();
            await vm.ApplyAsync();
            Assert.Empty(fake.Imported);
            Assert.Equal(RelinkItemStatus.Failed, vm.Items[0].Status);
            Assert.Equal("ID mismatch", vm.Items[0].StatusText);
            Assert.Equal(LocalizationService.T("RLKUI_Applied", 0, 1), vm.Status);
        }
        finally { dir.Dispose(); }
    }

    [Fact]
    public async Task A_base_not_found_blocks_the_vm()
    {
        var (fake, dir) = Scenario(baseExists: false);
        try
        {
            var vm = Vm(fake, dir);
            await vm.AnalyzeAsync();
            var srv = Assert.Single(vm.Items);
            Assert.Equal(RelinkItemStatus.Blocked, srv.Status);
            Assert.Contains(LocalizationService.T("RLKUI_NotFound"), srv.Details);
            Assert.False(vm.ApplyCommand.CanExecute(null));
        }
        finally { dir.Dispose(); }
    }

    [Fact]
    public async Task A_missing_folder_is_an_error_and_nothing_is_read()
    {
        var (fake, dir) = Scenario();
        try
        {
            var vm = Vm(fake, dir);
            vm.RecoveredFolder = Path.Combine(dir.Root, "nope");
            await vm.AnalyzeAsync();
            Assert.True(vm.HasError);
            Assert.Equal(0, fake.Reads);
            Assert.False(vm.HasAnalyzed);
        }
        finally { dir.Dispose(); }
    }

    [Fact]
    public async Task Changing_the_folder_after_an_analysis_drops_the_result()
    {
        var (fake, dir) = Scenario();
        try
        {
            var vm = Vm(fake, dir);
            await vm.AnalyzeAsync();
            Assert.NotEmpty(vm.Items);
            vm.RecoveredFolder = dir.Bases;
            Assert.Empty(vm.Items);
            Assert.True(vm.IsIntro);
            Assert.False(vm.ApplyCommand.CanExecute(null));
        }
        finally { dir.Dispose(); }
    }

    [Fact]
    public async Task Repair_mode_groups_the_links_by_vm_and_leaves_the_running_ones()
    {
        var (fake, dir) = Scenario();
        try
        {
            fake.Registered =
            [
                new BrokenLink(@"C:\VMs\A\A.vhdx", @"C:\old\BASE_WS2025_1_64.vhdx", "A", "Off"),
                new BrokenLink(@"C:\VMs\A\A-data.vhdx", @"C:\old\BASE_WS2025_1_64.vhdx", "A", "Off"),
                new BrokenLink(@"C:\VMs\B\B.vhdx", @"C:\old\BASE_WS2025_1_64.vhdx", "B", "Running"),
            ];
            var vm = Vm(fake, dir);
            vm.ModeIndex = 1;
            Assert.True(vm.IsRepairMode);
            await vm.AnalyzeAsync();

            Assert.Equal(["A", "B"], vm.Items.Select(i => i.Title));
            Assert.Equal(2, vm.Items[0].Repairs.Count);
            Assert.Equal(RelinkItemStatus.Ready, vm.Items[0].Status);
            Assert.Equal(RelinkItemStatus.Running, vm.Items[1].Status);
            Assert.False(vm.Items[1].IsSelected);

            await vm.ApplyAsync();
            Assert.Equal([(@"C:\VMs\A\A.vhdx", dir.Base), (@"C:\VMs\A\A-data.vhdx", dir.Base)], fake.Relinked);
            Assert.Empty(fake.Imported);
            Assert.Equal(LocalizationService.T("RLKUI_Relinked", 2), vm.Items[0].StatusText);
        }
        finally { dir.Dispose(); }
    }

    [Fact]
    public async Task Repair_with_nothing_broken_shows_the_empty_state()
    {
        var (fake, dir) = Scenario();
        try
        {
            var vm = Vm(fake, dir);
            vm.IsRepairMode = true;
            await vm.AnalyzeAsync();
            Assert.True(vm.IsEmpty);
            Assert.Equal(LocalizationService.T("RLK_NoBrokenLink"), vm.EmptyText);
        }
        finally { dir.Dispose(); }
    }
}
