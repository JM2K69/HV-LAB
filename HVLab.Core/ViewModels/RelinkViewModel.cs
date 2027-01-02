using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HVLab.Models;
using HVLab.Services;
using static HVLab.Services.LocalizationService;

namespace HVLab.ViewModels;

public enum RelinkItemStatus { Ready, Blocked, Registered, Running, Done, Failed }

/// <summary>One row of the import page: a VM (or the other disks of the folder) and what applying does to it.</summary>
public partial class RelinkItem : ObservableObject
{
    public required string Title { get; init; }
    public string Subtitle { get; init; } = "";
    public required IReadOnlyList<string> Details { get; init; }
    /// <summary>The VM to import (import mode); null for repaired VMs and for the other disks of the folder.</summary>
    public RecoveredVm? Vm { get; init; }
    /// <summary>The network of a lab carried by HV-LAB (import mode): its switches and NATs, created before the VMs.</summary>
    public LabPackage? Network { get; init; }
    /// <summary>The ports of this PC that creating the network opens to the other PCs.</summary>
    public IReadOnlyList<int> OpenPorts { get; init; } = [];
    public required IReadOnlyList<LinkRepair> Repairs { get; init; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSelect))]
    private RelinkItemStatus status;

    [ObservableProperty] private string statusText = "";
    [ObservableProperty] private bool isSelected;

    /// <summary>Only an item ready to apply can be ticked.</summary>
    public bool CanSelect => Status == RelinkItemStatus.Ready;

    internal void SetStatus(RelinkItemStatus value, string text)
    {
        Status = value;
        StatusText = text;
        if (value != RelinkItemStatus.Ready) IsSelected = false;
    }
}

/// <summary>
/// Import page: analyses a recovered VM folder (or the registered VMs), shows per VM what will be relinked and
/// imported, then applies what is ticked. Uses the same analysis as the console (<see cref="VmRelinkService"/>).
/// </summary>
public partial class RelinkViewModel : ObservableObject
{
    private readonly IVmRelinkService _service;
    private readonly IDialogService? _dialogs;
    private readonly LabPackageService? _packages;

    public RelinkViewModel(IVmRelinkService service, IDialogService? dialogs, string defaultBases, LabPackageService? packages = null)
    {
        _service = service;
        _packages = packages;
        _dialogs = dialogs;
        basesFolder = _defaultBases = defaultBases;
        Items.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(IsIntro));
            ApplyCommand.NotifyCanExecuteChanged();
        };
    }

    /// <summary>The base images folder of the settings, which the box starts with.</summary>
    private string _defaultBases;

    /// <summary>The recovered folder of the last analysis: what is applied, whatever the box holds since.</summary>
    private string _analyzedFolder = "";

    public ObservableCollection<RelinkItem> Items { get; } = [];

    /// <summary>"Disconnect them" first, then the switches of the host.</summary>
    public ObservableCollection<string> Switches { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRepairMode), nameof(ModeIndex), nameof(EmptyText), nameof(IntroText))]
    private bool isImportMode = true;

    public bool IsRepairMode
    {
        get => !IsImportMode;
        set => IsImportMode = !value;
    }

    /// <summary>0: import a recovered folder; 1: repair the registered VMs (the mode radio buttons).</summary>
    public int ModeIndex
    {
        get => IsImportMode ? 0 : 1;
        set
        {
            if (value >= 0) IsImportMode = value != 1;   // -1: the radio buttons lose their selection when they are built again
        }
    }

    [ObservableProperty] private string recoveredFolder = "";
    [ObservableProperty] private string basesFolder;

    /// <summary>0: the cards whose switch is missing are disconnected; otherwise the index of the switch they get.</summary>
    [ObservableProperty] private int switchIndex;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AnalyzeCommand), nameof(ApplyCommand))]
    [NotifyPropertyChangedFor(nameof(IsIntro), nameof(IsIdle))]
    private bool isBusy;

    /// <summary>The inputs are locked while an analysis or an apply runs.</summary>
    public bool IsIdle => !IsBusy;

    /// <summary>Adds a folder (from the picker) to the base folders, once.</summary>
    public void AddBasesFolder(string folder)
    {
        var bases = BasesFolder.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (bases.Contains(folder, StringComparer.OrdinalIgnoreCase)) return;
        bases.Add(folder);
        BasesFolder = string.Join("; ", bases);
    }

    [ObservableProperty] private string status = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string errorMessage = "";

    public bool HasError => ErrorMessage.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty), nameof(IsIntro))]
    private bool hasAnalyzed;

    /// <summary>Shown only after an analysis that found nothing.</summary>
    public bool IsEmpty => HasAnalyzed && Items.Count == 0;
    public string EmptyText => T(IsImportMode ? "RLKUI_EmptyImport" : "RLK_NoBrokenLink");

    /// <summary>Before the first analysis (and after a change of mode or folder): what Analyze does.</summary>
    public bool IsIntro => !HasAnalyzed && !IsBusy && Items.Count == 0;
    public string IntroText => T(IsImportMode ? "RLKUI_IntroImport" : "RLKUI_IntroRepair");

    // A result no longer matches the inputs once they change: analyse again before applying
    partial void OnIsImportModeChanged(bool value) => Reset();
    partial void OnRecoveredFolderChanged(string value) => Reset();
    partial void OnBasesFolderChanged(string value) => Reset();

    private void Reset()
    {
        if (IsBusy) return;
        Items.Clear();
        HasAnalyzed = false;
        Status = "";
        ErrorMessage = "";
    }

    private string? SelectedSwitch => SwitchIndex > 0 && SwitchIndex < Switches.Count ? Switches[SwitchIndex] : null;

    /// <summary>
    /// The page is shown: the switches may have changed, and so may the base images folder of the settings, which the box
    /// follows unless it holds something else. A result stays as it was.
    /// </summary>
    public async Task RefreshAsync(string defaultBases)
    {
        if (IsBusy) return;
        if (BasesFolder == _defaultBases) BasesFolder = defaultBases;
        _defaultBases = defaultBases;
        await LoadSwitchesAsync();
    }

    public async Task LoadSwitchesAsync()
    {
        IReadOnlyList<string> names = [];
        try { names = await _service.GetSwitchNamesAsync(); }
        catch (Exception ex) { ErrorMessage = ex.Message; }
        var chosen = SelectedSwitch;
        Switches.Clear();
        Switches.Add(T("RLKUI_Disconnect"));
        foreach (var name in names) Switches.Add(name);
        SwitchIndex = -1;   // the list lost its selection: told again even when the index stays the same
        SwitchIndex = chosen is null ? 0 : Math.Max(0, Switches.IndexOf(chosen));
    }

    // ─── Analyse ──────────────────────────────────────────────────────────────

    private bool CanAnalyze() => !IsBusy;

    /// <summary>Reads the folder (or the registered VMs) and lists what can be done. Nothing is changed.</summary>
    [RelayCommand(CanExecute = nameof(CanAnalyze))]
    public async Task AnalyzeAsync()
    {
        ErrorMessage = "";
        Items.Clear();
        HasAnalyzed = false;
        IsBusy = true;
        Status = T("RLKUI_Analyzing");
        try
        {
            var bases = Bases();
            if (IsImportMode)
            {
                if (RecoveredFolder.Trim().Trim('"').Length == 0) throw new ArgumentException(T("RLKUI_IntroImport"));
                var folder = Folder();
                if (!Directory.Exists(folder)) throw new DirectoryNotFoundException(T("RLK_ErrFolderMissing", folder));
                _analyzedFolder = folder;
                await BuildImportItemsAsync(folder, bases);
            }
            else await BuildRepairItemsAsync(bases);
            HasAnalyzed = true;
            Status = T("RLKUI_Analyzed", Items.Count(i => i.Status == RelinkItemStatus.Ready),
                       Items.Count(i => i.Status is RelinkItemStatus.Blocked or RelinkItemStatus.Running));
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            Status = "";
        }
        finally { IsBusy = false; }
    }

    private string Folder() => Path.GetFullPath(RecoveredFolder.Trim().Trim('"'));

    private List<string> Bases()
        => BasesFolder.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                      .Select(b => Path.GetFullPath(b.Trim('"')))
                      .Distinct(StringComparer.OrdinalIgnoreCase)
                      .ToList();

    private async Task BuildImportItemsAsync(string folder, List<string> bases)
    {
        var created = await AddNetworksAsync(folder);
        var (vms, repairs) = await VmRelinkService.AnalyzeImportAsync(_service, folder, bases);
        foreach (var vm in vms)
        {
            var own = VmRelinkService.RepairsOf(vm, repairs);
            var item = new RelinkItem
            {
                Title = vm.Name,
                Subtitle = vm.ConfigPath,
                Details = [.. own.SelectMany(RepairLines), .. vm.Issues.Select(i => IssueLine(i, vm, folder, created))],
                Vm = vm,
                Repairs = own,
            };
            if (vm.AlreadyRegistered) item.SetStatus(RelinkItemStatus.Registered, T("RLKUI_Registered"));
            else if (VmRelinkService.CanImport(vm, repairs, folder)) Ready(item);
            else item.SetStatus(RelinkItemStatus.Blocked, T("RLKUI_Blocked"));
            Add(item);
        }

        var others = repairs.Where(r => !vms.Any(vm => VmRelinkService.IsUnder(r.Link.Disk, vm.Folder))).ToList();
        if (others.Count > 0)
        {
            var item = new RelinkItem { Title = T("RLKUI_OtherDisks"), Subtitle = folder, Details = [.. others.SelectMany(RepairLines)], Repairs = others };
            if (others.All(r => r.Found)) Ready(item);
            else item.SetStatus(RelinkItemStatus.Blocked, T("RLKUI_Blocked"));
            Add(item);
        }
    }

    /// <summary>
    /// One item per lab carried by HV-LAB in the folder, before its VMs: the switches and NATs to create. Returns the
    /// names of the switches that will be.
    /// </summary>
    private async Task<HashSet<string>> AddNetworksAsync(string folder)
    {
        var created = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_packages is null) return created;
        foreach (var (file, lab) in LabPackage.FindIn(folder))
        {
            var steps = await _packages.PlanNetworkAsync(lab);
            if (steps.Count == 0) continue;
            var item = new RelinkItem
            {
                Title = T("RLKUI_LabNetwork", lab.Name), Subtitle = file, Details = [.. steps.Select(NetworkLine)], Repairs = [], Network = lab,
                OpenPorts = LabPackageService.PortsToOpen(lab, steps),
            };
            if (steps.Any(s => s.Action == LabBlueprintService.Missing)) item.SetStatus(RelinkItemStatus.Blocked, T("RLKUI_Blocked"));
            else if (steps.Any(s => s.Action == LabBlueprintService.Create))
            {
                Ready(item);
                created.UnionWith(steps.Where(s => s.Kind == "switch" && s.Action == LabBlueprintService.Create).Select(s => s.Name));
            }
            else item.SetStatus(RelinkItemStatus.Registered, T("RLKUI_NetworkThere"));
            Add(item);
        }
        return created;
    }

    /// <summary>"Switch LAB: to create (internal switch)": also printed by the console.</summary>
    internal static string NetworkLine(LabStep step)
    {
        var line = T("RLKUI_NetworkStep", Instance.Display("LAB_Kind_", step.Kind), step.Name, Instance.Display("RLKUI_Network_", step.Action));
        return step.Detail.Length > 0 ? $"{line} ({step.Detail})" : line;
    }

    private async Task BuildRepairItemsAsync(List<string> bases)
    {
        var repairs = await VmRelinkService.AnalyzeRepairAsync(_service, bases);
        foreach (var vm in repairs.GroupBy(r => r.Link.VmName ?? "", StringComparer.OrdinalIgnoreCase))
        {
            var list = vm.ToList();
            var state = list[0].Link.VmState;
            var item = new RelinkItem
            {
                Title = vm.Key,
                Subtitle = string.IsNullOrEmpty(state) ? "" : T("RLKUI_State", Instance.Display("State_", state)),
                Details = [.. list.SelectMany(RepairLines)],
                Repairs = list,
            };
            if (list.Any(r => VmRelinkService.IsRunning(r.Link))) item.SetStatus(RelinkItemStatus.Running, T("RLKUI_Running"));
            else if (list.All(r => r.Found)) Ready(item);
            else item.SetStatus(RelinkItemStatus.Blocked, T("RLKUI_Blocked"));
            Add(item);
        }
    }

    private static void Ready(RelinkItem item)
    {
        item.SetStatus(RelinkItemStatus.Ready, T("RLKUI_Ready"));
        item.IsSelected = true;
    }

    private void Add(RelinkItem item)
    {
        item.PropertyChanged += OnItemChanged;
        Items.Add(item);
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(RelinkItem.IsSelected) or nameof(RelinkItem.Status)) ApplyCommand.NotifyCanExecuteChanged();
    }

    private static IEnumerable<string> RepairLines(LinkRepair r)
    {
        yield return T("RLKUI_Disk", r.Link.Disk);
        yield return T(r.Link.WrongParent ? "RLKUI_WrongParent" : "RLKUI_MissingParent", r.Link.MissingParent);
        yield return r.Found ? T("RLKUI_FoundParent", r.NewParent)
                   : r.Ambiguous ? T("RLKUI_Ambiguous", string.Join(", ", r.Candidates))
                   : T("RLKUI_NotFound");
        if (!r.Found && r.OtherDisks.Count > 0) yield return T("RLKUI_SameName", string.Join(", ", r.OtherDisks));
    }

    private static string IssueLine(VmIssue issue, RecoveredVm vm, string folder, HashSet<string> created) => issue.Kind switch
    {
        VmIssueKind.Network when issue.Path is { } name && created.Contains(name) => T("RLKUI_NetworkLab", name),
        VmIssueKind.Network => T("RLKUI_Network", issue.Message),
        VmIssueKind.Dvd     => T("RLKUI_Dvd", issue.Path ?? issue.Message),
        VmIssueKind.Disk    => VmRelinkService.MovedDisk(issue, vm, folder) is { } moved
                                   ? T("RLKUI_DiskMoved", moved) : T("RLKUI_DiskMissing", issue.Path ?? issue.Message),
        VmIssueKind.Group   => T("RLKUI_Group", issue.Message),
        VmIssueKind.Memory  => T("RLKUI_Memory", issue.Message),
        _                   => T("RLKUI_Problem", issue.Message),
    };

    // ─── Apply ────────────────────────────────────────────────────────────────

    private bool CanApply() => !IsBusy && Items.Any(i => i.IsSelected && i.CanSelect);

    /// <summary>Relinks the disks of every ticked item, then imports its VM (import mode). Confirmed first.</summary>
    [RelayCommand(CanExecute = nameof(CanApply))]
    public async Task ApplyAsync()
    {
        var selected = Items.Where(i => i.IsSelected && i.CanSelect).ToList();
        if (selected.Count == 0) return;
        var links = selected.Sum(i => i.Repairs.Count);
        var text = IsImportMode ? T("RLKUI_ConfirmImport", selected.Count(i => i.Vm is not null), links) : T("RLKUI_ConfirmRepair", links);
        foreach (var item in selected.Where(i => i.Network is not null))
        {
            text += Environment.NewLine + Environment.NewLine + T("RLKUI_ConfirmNetwork", item.Network!.Name);
            if (item.OpenPorts.Count > 0) text += " " + T("RLKUI_ConfirmPorts", string.Join(", ", item.OpenPorts));
        }
        // Dropping the memory of a checkpoint cannot be undone: said again before anything is changed
        var memory = selected.SelectMany(i => i.Vm?.Issues ?? []).Where(i => i.Kind == VmIssueKind.Memory).Select(i => i.Message).Distinct().ToList();
        if (memory.Count > 0) text += Environment.NewLine + Environment.NewLine + T("RLKUI_ConfirmMemory", string.Join(" ; ", memory));
        if (_dialogs is not null && !await _dialogs.ConfirmAsync(T("RLKUI_ConfirmTitle"), text, T("RLKUI_Apply"))) return;

        ErrorMessage = "";
        IsBusy = true;
        int done = 0, failed = 0;
        var folder = _analyzedFolder;
        var switchName = SelectedSwitch;
        try
        {
            foreach (var item in selected)
            {
                item.StatusText = T("RLKUI_Working");
                try
                {
                    foreach (var r in item.Repairs) await _service.RelinkAsync(r.Link.Disk, r.NewParent!);
                    if (item.Network is not null)
                    {
                        var problems = await _packages!.CreateNetworkAsync(item.Network);
                        item.SetStatus(RelinkItemStatus.Done, string.Join(Environment.NewLine, [T("RLKUI_NetworkCreated"), .. problems]));
                        failed += problems.Count;
                    }
                    else if (item.Vm is not null)
                    {
                        await _service.ImportAsync(item.Vm.ConfigPath, folder, switchName);
                        item.SetStatus(RelinkItemStatus.Done, T("RLKUI_Imported"));
                    }
                    else item.SetStatus(RelinkItemStatus.Done, T("RLKUI_Relinked", item.Repairs.Count));
                    done++;
                }
                catch (Exception ex)
                {
                    item.SetStatus(RelinkItemStatus.Failed, ex.Message);
                    failed++;
                    if (item.Network is null) continue;
                    // The VMs would be imported disconnected: they stay ready, for another try or without the network
                    foreach (var rest in selected.Where(i => i.Status == RelinkItemStatus.Ready)) rest.StatusText = T("RLKUI_Ready");
                    break;
                }
            }
        }
        finally { IsBusy = false; }
        Status = T("RLKUI_Applied", done, failed);
    }
}
