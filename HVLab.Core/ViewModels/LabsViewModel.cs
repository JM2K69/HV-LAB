using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HVLab.Models;
using HVLab.Services;
using static HVLab.Services.LocalizationService;

namespace HVLab.ViewModels;

/// <summary>A blueprint file of the Blueprints folder, as listed on the Labs page (<paramref name="LabName"/>: its "name").</summary>
public sealed record LabFile(string Path, string Name, int VmCount, DateTime Modified, bool IsValid, string LabName = "")
{
    public string Detail => IsValid ? T("LABS_FileDetail", VmCount, Modified) : T("LABS_FileInvalid");
}

/// <summary>One VM of the lab being edited (a row of the editor).</summary>
public sealed partial class LabVmRow : ObservableObject
{
    [ObservableProperty] private string name = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsLinux), nameof(IsWindows))] private string @base = "";
    [ObservableProperty] private double memoryMB = 2048;
    [ObservableProperty] private double cpu = 2;
    [ObservableProperty] private string ip = "";
    [ObservableProperty] private string dns = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanJoin))] private bool domainController;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanBeDc))] private bool join;
    [ObservableProperty] private string user = "labadmin";
    /// <summary>Comma-separated, as typed; the blueprint keeps a clean list.</summary>
    [ObservableProperty] private string tags = "";
    /// <summary>The script run once, as typed: sh at the first boot (Linux), PowerShell by the deployment (Windows).</summary>
    [ObservableProperty] private string commands = "";

    /// <summary>Linux base (cloud-init: a sudo user) or Windows (unattend: can join the domain).</summary>
    public bool IsLinux   => Base.StartsWith("Linux", StringComparison.OrdinalIgnoreCase);
    public bool IsWindows => !IsLinux;
    /// <summary>The domain controller creates the domain, a member joins it: never both.</summary>
    public bool CanJoin   => !DomainController;
    public bool CanBeDc   => !Join;

    public static LabVmRow From(LabVm vm) => new()
    {
        Name = vm.Name, Base = vm.Base, MemoryMB = vm.MemoryMB, Cpu = vm.Cpu,
        Ip = vm.Ip ?? "", Dns = vm.Dns ?? "", Join = vm.Join, DomainController = vm.DomainController,
        User = vm.User ?? "labadmin", Tags = string.Join(", ", vm.Tags ?? []),
        Commands = string.Join(Environment.NewLine, vm.Commands ?? []),
    };

    public LabVm ToVm() => new()
    {
        Name = Name.Trim(), Base = Base.Trim(), MemoryMB = (long)MemoryMB, Cpu = (int)Cpu,
        Ip = Ip.Trim() is { Length: > 0 } ip ? ip : null,
        Dns = Dns.Trim() is { Length: > 0 } dns ? dns : null,
        Join = IsWindows && Join,
        DomainController = IsWindows && DomainController,
        User = IsLinux && User.Trim().Length > 0 ? User.Trim() : null,
        Tags = VmNotes.ParseTags(Tags) is { Count: > 0 } list ? list.ToList() : null,
        Commands = CloudInitGenerator.ParseCommands(Commands) is { Count: > 0 } run ? run.ToList() : null,
    };
}

/// <summary>A line of the deployment plan, as shown on the page.</summary>
public sealed record LabPlanRow(string Action, string Kind, string Name, string Detail);

/// <summary>
/// The Labs page: the blueprints of the Blueprints folder, a graphical editor of one lab (switch, NAT, domain, VMs),
/// its deployment plan, and its deployment. The JSON file stays the storage, never something to edit by hand.
/// </summary>
public partial class LabsViewModel(LabBlueprintService labs, IHyperVService hv, IVhdxService vhdx, IDialogService dialogs)
    : PageViewModelBase
{
    public ObservableCollection<LabFile> Files { get; } = [];
    public ObservableCollection<LabVmRow> Vms { get; } = [];
    public ObservableCollection<LabPlanRow> Plan { get; } = [];
    /// <summary>One line per VM after "Start and check".</summary>
    public ObservableCollection<LabPlanRow> Checks { get; } = [];
    public bool HasChecks => Checks.Count > 0;
    public ObservableCollection<string> SwitchNames { get; } = [];
    /// <summary>OS identifiers of the host's bases, as patterns (WindowsServer2025Standard*): newest version wins.</summary>
    public ObservableCollection<string> BasePatterns { get; } = [];

    public IReadOnlyList<string> Languages => LabCatalog.Languages;
    public IReadOnlyList<string> TimeZones => LabCatalog.TimeZones;

    [ObservableProperty] private bool   isLoading;
    [ObservableProperty] private string status = T("St_Ready");
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSuccess))] private string successMessage = "";
    public bool HasSuccess => SuccessMessage.Length > 0;
    /// <summary>Neither done nor failed: the user cancelled.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasNotice))] private string noticeMessage = "";
    public bool HasNotice => NoticeMessage.Length > 0;

    // ── Long work on the lab (deployment, check): one at a time, with a Cancel button
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsIdle)), NotifyCanExecuteChangedFor(nameof(CancelWorkCommand))]
    private bool isWorking;
    public bool IsIdle => !IsWorking;
    private CancellationTokenSource? _work;
    private bool CanCancelWork => IsWorking && _work is { IsCancellationRequested: false };

    /// <summary>
    /// Runs <paramref name="work"/> with the progress banner; <paramref name="cancelled"/> is shown once the user
    /// cancelled it and it has really stopped.
    /// </summary>
    private async Task WorkAsync(Func<IProgress<string>, CancellationToken, Task> work, string cancelled)
    {
        if (IsWorking) return;
        using var cts = new CancellationTokenSource();
        _work = cts;
        IsLoading = IsWorking = true;
        try { await work(new Progress<string>(line => { if (IsWorking && !cts.IsCancellationRequested) Status = line; }), cts.Token); }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { NoticeMessage = cancelled; }
        catch (Exception ex) { ShowActionError(ex); }
        finally
        {
            _work = null;
            IsLoading = IsWorking = false;
            Status = T("St_Ready");
        }
    }

    /// <summary>Stops at the next safe point: a promotion under way ends first.</summary>
    [RelayCommand(CanExecute = nameof(CanCancelWork))]
    private void CancelWork()
    {
        _work?.Cancel();
        Status = T("LABS_Cancelling");
        CancelWorkCommand.NotifyCanExecuteChanged();
    }

    // ── The lab being edited (null path = new, not saved yet)
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasEditor), nameof(HasNoEditor))] private bool editorOpen;
    public bool HasEditor   => EditorOpen;
    public bool HasNoEditor => !EditorOpen;
    private string? _path;

    [ObservableProperty] private LabFile? selectedFile;
    [ObservableProperty] private string labName = "";
    [ObservableProperty] private string switchName = "";
    [ObservableProperty] private bool   useNat = true;
    [ObservableProperty] private string natGateway = "192.168.100.1";
    [ObservableProperty] private double natPrefix = 24;
    [ObservableProperty] private string password = "";
    [ObservableProperty] private string language = "fr-FR";
    [ObservableProperty] private string timeZone = "Romance Standard Time";
    [ObservableProperty] private bool   useDomain;
    [ObservableProperty] private string domainName = "lab.local";
    [ObservableProperty] private string domainUser = "Administrator";
    [ObservableProperty] private string domainOu = "";
    [ObservableProperty] private bool   isDirty;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPlan))] private bool planChecked;
    public bool HasPlan => PlanChecked;

    private bool _loadingEditor;
    private bool _changingSelection;

    private static readonly HashSet<string> EditorFields =
    [
        nameof(LabName), nameof(SwitchName), nameof(UseNat), nameof(NatGateway), nameof(NatPrefix), nameof(Password),
        nameof(Language), nameof(TimeZone), nameof(UseDomain), nameof(DomainName), nameof(DomainUser), nameof(DomainOu),
    ];

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is { } p && EditorFields.Contains(p)) Touch();
    }

    /// <summary>Any edit: the file has unsaved changes, the plan is out of date, the JSON preview follows.</summary>
    private void Touch()
    {
        if (_loadingEditor) return;
        IsDirty = true;
        PlanChecked = false;
        Plan.Clear();
        OnPropertyChanged(nameof(JsonPreview));
        OnPropertyChanged(nameof(DomainHint));
    }

    /// <summary>
    /// What happens to the domain: a new one, created by the lab's controller, or an existing one that the members
    /// join (no controller in the lab).
    /// </summary>
    public string DomainHint => Vms.FirstOrDefault(r => r.IsWindows && r.DomainController) is { } dc
        ? T("LABS_DomainNew", dc.Name.Trim().Length > 0 ? dc.Name.Trim() : "?")
        : T("LABS_DomainExisting");

    /// <summary>The JSON the form generates (what Save writes), the password masked.</summary>
    public string JsonPreview
    {
        get
        {
            if (!EditorOpen) return "";
            var lab = ToBlueprint();
            if (lab.Password.Length > 0) lab.Password = "********";
            return lab.ToJson();
        }
    }

    public bool HasFiles => Files.Count > 0;
    public bool HasPath  => _path is not null;

    private void Row_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // A controller creates the lab domain, a member joins it: its card opens, with its name to check
        if ((e.PropertyName == nameof(LabVmRow.DomainController) && sender is LabVmRow { DomainController: true }
             || e.PropertyName == nameof(LabVmRow.Join) && sender is LabVmRow { Join: true, IsWindows: true }) && !UseDomain)
            UseDomain = true;
        Touch();
    }

    private void AddRow(LabVmRow row)
    {
        row.PropertyChanged += Row_PropertyChanged;
        Vms.Add(row);
    }

    // ─── Loading ────────────────────────────────────────────────────────────

    /// <summary>Lists the blueprints, the switches and the bases; opens the file another page asked for.</summary>
    public async Task LoadAsync()
    {
        IsLoading = true;
        try
        {
            ReadFiles();
            var switches = await hv.GetVirtualSwitchesAsync();
            var bases    = await vhdx.GetBaseVhdxListAsync(labs.BaseFolder());
            Sync(SwitchNames, switches.Select(s => s.Name).Order());
            Sync(BasePatterns, bases.Where(b => b.IsBuilt && b.OsIdentifier.Length > 0)
                                    .Select(b => b.OsIdentifier + "*").Distinct(StringComparer.OrdinalIgnoreCase).Order());
            MarkLoaded();
            if (labs.RequestedFile is { } requested)
            {
                labs.RequestedFile = null;
                if (Files.FirstOrDefault(f => string.Equals(f.Path, requested, StringComparison.OrdinalIgnoreCase)) is { } file)
                    await OpenAsync(file);
            }
        }
        catch (Exception ex) { ShowError(ex); }
        finally { IsLoading = false; }
    }

    private static void Sync(ObservableCollection<string> target, IEnumerable<string> values)
    {
        target.Clear();
        foreach (var v in values) target.Add(v);
    }

    private void ReadFiles()
    {
        var folder = labs.BlueprintsFolder();
        var files = !Directory.Exists(folder) ? [] : Directory.GetFiles(folder, "*.json").Select(path =>
        {
            var modified = File.GetLastWriteTime(path);
            try
            {
                var lab = LabBlueprint.Parse(File.ReadAllText(path));
                return new LabFile(path, Path.GetFileNameWithoutExtension(path), lab.Vms.Count, modified, true, lab.Name);
            }
            catch (Exception) { return new LabFile(path, Path.GetFileNameWithoutExtension(path), 0, modified, false); }
        }).OrderByDescending(f => f.Modified).ToList();

        _changingSelection = true;
        Files.Clear();
        foreach (var f in files) Files.Add(f);
        SelectedFile = _path is null ? null : Files.FirstOrDefault(f => string.Equals(f.Path, _path, StringComparison.OrdinalIgnoreCase));
        _changingSelection = false;
        OnPropertyChanged(nameof(HasFiles));
        OnPropertyChanged(nameof(HasPath));
    }

    partial void OnSelectedFileChanged(LabFile? value)
    {
        if (_changingSelection || value is null || string.Equals(value.Path, _path, StringComparison.OrdinalIgnoreCase)) return;
        _ = OpenAsync(value);
    }

    /// <summary>Unsaved edits are only dropped once the user agreed.</summary>
    private async Task<bool> CanLeaveEditorAsync()
        => !IsDirty || await dialogs.ConfirmAsync(T("LABS_DiscardTitle"), T("LABS_DiscardText", LabName), T("LABS_Discard"));

    public async Task OpenAsync(LabFile file)
    {
        if (!await CanLeaveEditorAsync())
        {
            _changingSelection = true;
            SelectedFile = _path is null ? null : Files.FirstOrDefault(f => f.Path == _path);
            _changingSelection = false;
            return;
        }
        ClearActionError();
        try { Edit(LabBlueprint.Parse(await File.ReadAllTextAsync(file.Path)), file.Path); }
        catch (Exception ex) { ShowActionError(T("LAB_ErrRead", ex.Message)); }
    }

    /// <summary>Puts a blueprint in the editor.</summary>
    private void Edit(LabBlueprint lab, string? path)
    {
        _loadingEditor = true;
        _path = path;
        LabName = lab.Name;
        SwitchName = lab.Switch;
        UseNat = lab.Nat is not null;
        NatGateway = lab.Nat?.Gateway ?? "192.168.100.1";
        NatPrefix = lab.Nat?.PrefixLength ?? 24;
        Password = lab.Password;
        Language = lab.Language;
        TimeZone = lab.TimeZone;
        // A file with a controller or a member but no domain (written by hand, or before controllers existed) opens
        // with the domain card on, on its default name, instead of an error at the first save
        UseDomain = lab.Domain is not null || lab.Vms.Any(v => v.DomainController || v.Join);
        DomainName = lab.Domain?.Name ?? "lab.local";
        DomainUser = lab.Domain?.User ?? "Administrator";
        DomainOu = lab.Domain?.Ou ?? "";
        foreach (var row in Vms) row.PropertyChanged -= Row_PropertyChanged;
        Vms.Clear();
        foreach (var vm in lab.Vms) AddRow(LabVmRow.From(vm));
        ShowChecks([]);
        Plan.Clear();
        PlanChecked = false;
        IsDirty = path is null;
        EditorOpen = true;
        _loadingEditor = false;
        OnPropertyChanged(nameof(JsonPreview));
        OnPropertyChanged(nameof(DomainHint));
        OnPropertyChanged(nameof(HasPath));
        _changingSelection = true;
        SelectedFile = path is null ? null : Files.FirstOrDefault(f => f.Path == path);
        _changingSelection = false;
    }

    /// <summary>The editor as a blueprint (what is saved and deployed).</summary>
    public LabBlueprint ToBlueprint() => new()
    {
        Name = LabName.Trim(),
        Switch = SwitchName.Trim(),
        Nat = UseNat ? new LabNat { Gateway = NatGateway.Trim(), PrefixLength = (int)NatPrefix } : null,
        Password = Password,
        Language = Language,
        TimeZone = TimeZone,
        Domain = UseDomain ? new LabDomain { Name = DomainName.Trim(), User = DomainUser.Trim(), Ou = DomainOu.Trim() is { Length: > 0 } ou ? ou : null } : null,
        Vms = Vms.Select(r => r.ToVm()).ToList(),
    };

    // ─── Commands ───────────────────────────────────────────────────────────

    /// <summary>
    /// A new lab from a commented template (the host's newest bases), not saved yet: <paramref name="template"/> is
    /// <see cref="LabBlueprintService.TemplateAdMember"/>, else the AD lab with a Linux web server.
    /// </summary>
    [RelayCommand]
    private async Task NewLabAsync(string? template)
    {
        if (!await CanLeaveEditorAsync()) return;
        ClearActionError();
        SuccessMessage = "";
        try { Edit(LabBlueprint.Parse(await labs.NewTemplateAsync(template)), null); }
        catch (Exception ex) { ShowActionError(ex); }
    }

    /// <summary>
    /// Adds a blueprint file chosen by the user (shared by someone, kept elsewhere): it is checked like a saved one
    /// (its password may still be empty), copied as is into the Blueprints folder (comments kept), listed and opened.
    /// When a listed blueprint describes a lab of the same name, the user keeps both (the import gets a free file
    /// name) or replaces it. A file already in the folder is only opened.
    /// </summary>
    [RelayCommand]
    public async Task<bool> ImportAsync(string? file)
    {
        if (string.IsNullOrWhiteSpace(file) || !await CanLeaveEditorAsync()) return false;
        ClearActionError();
        SuccessMessage = "";
        var fileName = Path.GetFileName(file);
        string json;
        LabBlueprint lab;
        try
        {
            json = await File.ReadAllTextAsync(file);
            lab = LabBlueprint.Parse(json);
        }
        catch (Exception ex) { ShowActionError(T("LABS_ImportInvalid", fileName, ex.Message)); return false; }
        if (lab.Validate(requirePassword: false) is { } invalid) { ShowActionError(T("LABS_ImportInvalid", fileName, invalid)); return false; }

        try
        {
            ReadFiles();
            var source = Path.GetFullPath(file);
            string target;
            if (Files.Any(f => SamePath(f.Path, source)))
                target = source;
            else if (Files.FirstOrDefault(f => f.IsValid && string.Equals(f.LabName, lab.Name, StringComparison.OrdinalIgnoreCase)) is { } same)
            {
                // Keeping both is the default button: replacing loses the listed file
                var choice = await dialogs.ChooseAsync(T("LABS_ImportDuplicateTitle"), T("LABS_ImportDuplicateText", lab.Name, same.Name),
                                                       T("LABS_ImportKeepBoth"), T("LABS_ImportReplace"), T("Btn_Cancel"));
                if (choice == DialogChoice.None) return false;
                target = choice == DialogChoice.Secondary ? same.Path : labs.FreePath(lab.Name);
            }
            else target = labs.FreePath(lab.Name);

            if (!SamePath(target, source)) await File.WriteAllTextAsync(target, json);
            ReadFiles();
            Edit(lab, Files.FirstOrDefault(f => SamePath(f.Path, target))?.Path ?? target);
            SuccessMessage = T("LABS_Imported", lab.Name, Path.GetFileName(target));
            return true;
        }
        catch (Exception ex) { ShowActionError(ex); return false; }
    }

    private static bool SamePath(string a, string b)
        => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>Rows added or moved also change the JSON (the row edits go through <see cref="Row_PropertyChanged"/>).</summary>
    [RelayCommand]
    private void AddVm()
    {
        var number = Vms.Count + 1;
        var name = $"{(LabName.Trim() is { Length: > 0 } n ? n : "LAB")}-VM{number:D2}";
        AddRow(new LabVmRow { Name = name, Base = Vms.LastOrDefault()?.Base ?? BasePatterns.FirstOrDefault() ?? "" });
        Touch();
    }

    [RelayCommand]
    private void RemoveVm(LabVmRow row)
    {
        row.PropertyChanged -= Row_PropertyChanged;
        Vms.Remove(row);
        Touch();
    }

    /// <summary>VMs are created in this order: the domain controller first.</summary>
    [RelayCommand]
    private void MoveUp(LabVmRow row)
    {
        var i = Vms.IndexOf(row);
        if (i <= 0) return;
        Vms.Move(i, i - 1);
        Touch();
    }

    [RelayCommand]
    private void MoveDown(LabVmRow row)
    {
        var i = Vms.IndexOf(row);
        if (i < 0 || i >= Vms.Count - 1) return;
        Vms.Move(i, i + 1);
        Touch();
    }

    /// <summary>Validates and writes the blueprint (a new lab gets a free file name after its name).</summary>
    [RelayCommand]
    public async Task<bool> SaveAsync()
    {
        ClearActionError();
        var lab = ToBlueprint();
        if (lab.Validate(requirePassword: false) is { } invalid) { ShowActionError(invalid); return false; }
        try
        {
            var path = _path ?? labs.FreePath(lab.Name);
            await File.WriteAllTextAsync(path, lab.ToJson());
            _path = path;
            IsDirty = false;
            Status = T("LABS_Saved", path);
            ReadFiles();
            return true;
        }
        catch (Exception ex) { ShowActionError(ex); return false; }
    }

    /// <summary>What a deployment would do: created, already there, or impossible (no matching base).</summary>
    [RelayCommand]
    private async Task CheckPlanAsync()
    {
        ClearActionError();
        var lab = ToBlueprint();
        if (lab.Validate(requirePassword: false) is { } invalid) { ShowActionError(invalid); return; }
        IsLoading = true;
        try { await ShowPlanAsync(lab); }
        catch (Exception ex) { ShowActionError(ex); }
        finally { IsLoading = false; }
    }

    private async Task<IReadOnlyList<LabStep>> ShowPlanAsync(LabBlueprint lab)
    {
        var steps = await labs.PlanAsync(lab);
        Plan.Clear();
        foreach (var s in steps)
            Plan.Add(new LabPlanRow(s.Action, s.Kind switch
                                    {
                                        "switch" => T("LAB_Kind_switch"), "nat" => T("LAB_Kind_nat"),
                                        "domain" => T("LAB_Kind_domain"), "commands" => T("LAB_Kind_commands"),
                                        _ => T("LAB_Kind_vm"),
                                    },
                                    s.Name, s.Detail));
        PlanChecked = true;
        return steps;
    }

    /// <summary>Saves, shows the plan, and deploys what is missing once confirmed.</summary>
    [RelayCommand]
    private async Task DeployAsync()
    {
        if (IsWorking) return;
        ClearActionError();
        SuccessMessage = "";
        var lab = ToBlueprint();
        if (lab.Validate() is { } invalid) { ShowActionError(invalid); return; }
        if (!await SaveAsync()) return;
        IsLoading = true;
        try
        {
            var steps = await ShowPlanAsync(lab);
            // What blocks, said in full (the plan rows are further down the page)
            if (steps.Where(s => s.Action == LabBlueprintService.Missing).ToList() is { Count: > 0 } missing)
            {
                var why = missing.Select(s => s.Detail.Contains(s.Name, StringComparison.OrdinalIgnoreCase) ? s.Detail
                                                                                                           : T("LAB_StepLine", s.Name, s.Detail));
                ShowActionError($"{T("LAB_CannotDeploy")} {string.Join(" · ", why)}");
                return;
            }
            var taken   = string.Join(", ", steps.Where(s => s.Action == LabBlueprintService.Conflict).Select(s => s.Name));
            var created = steps.Count(s => s.Action == LabBlueprintService.Create);
            if (created == 0 && taken.Length == 0) { SuccessMessage = T("LAB_NothingToDo", lab.Name); return; }
            // What does not block but may surprise (the NAT of an existing switch), said before the user agrees
            var toCreate = string.Join("\n\n", steps.Where(s => s.Action == LabBlueprintService.Warning).Select(s => s.Detail)
                                                    .Prepend(T("LABS_DeployText", created)));
            if (taken.Length > 0)
            {
                // VMs of the same name outside the lab: taken as they are only once the user agreed
                var text = T("LABS_TakenText", taken, lab.Name) + (created > 0 ? "\n\n" + toCreate : "");
                if (!await dialogs.ConfirmAsync(T("LABS_TakenTitle"), text, T("LABS_TakenUse")))
                {
                    ShowActionError(T("LABS_TakenCancelled", taken));
                    return;
                }
            }
            else if (!await dialogs.ConfirmAsync(T("LAB_DeployTitle", lab.Name), toCreate, T("LAB_Deploy"))) return;
            await WorkAsync(async (progress, ct) =>
            {
                await labs.DeployAsync(lab, progress, ct);
                SuccessMessage = T("LAB_Deployed", lab.Name);
            }, T("LABS_DeployCancelled", lab.Name));
            // After a failure or a cancel too: what is left to create (an error here would hide the first one)
            try { await ShowPlanAsync(lab); }
            catch (Exception) when (HasError) { }
        }
        catch (Exception ex) { Status = T("St_Ready"); ShowActionError(ex); }
        finally { IsLoading = false; }
    }

    /// <summary>Starts the lab and shows whether each VM is ready (address, domain, services).</summary>
    [RelayCommand]
    private async Task CheckLabAsync()
    {
        if (IsWorking) return;
        ClearActionError();
        SuccessMessage = "";
        ShowChecks([]);
        var lab = ToBlueprint();
        if (lab.Validate(requirePassword: false) is { } invalid) { ShowActionError(invalid); return; }
        await WorkAsync(async (progress, ct) =>
        {
            var checks = await labs.CheckAsync(lab, progress, ct);
            ShowChecks(checks);
            var bad = checks.Where(c => c.Result != LabBlueprintService.Ready).Select(c => c.Vm).ToList();
            if (bad.Count == 0) SuccessMessage = T("CHK_AllReady", lab.Name, checks.Count);
            else ShowActionError(T("CHK_NotReady", bad.Count, checks.Count, string.Join(", ", bad)));
        }, T("CHK_Cancelled"));
    }

    private void ShowChecks(IReadOnlyList<LabCheck> checks)
    {
        Checks.Clear();
        foreach (var c in checks) Checks.Add(new LabPlanRow(c.Result, T("LAB_Kind_vm"), c.Vm, c.Detail));
        OnPropertyChanged(nameof(HasChecks));
    }

    [RelayCommand]
    private async Task DeleteLabAsync()
    {
        if (_path is null) { EditorOpen = false; IsDirty = false; return; }
        if (!await dialogs.ConfirmAsync(T("LABS_DeleteTitle"), T("LABS_DeleteText", Path.GetFileName(_path)), T("Btn_Delete"))) return;
        try
        {
            File.Delete(_path);
            _path = null;
            IsDirty = false;
            EditorOpen = false;
            ReadFiles();
        }
        catch (Exception ex) { ShowActionError(ex); }
    }

    [RelayCommand]
    private void DismissSuccess() => SuccessMessage = "";

    [RelayCommand]
    private void DismissNotice() => NoticeMessage = "";

    /// <summary>A new action starts: what the last one said no longer applies.</summary>
    private new void ClearActionError()
    {
        base.ClearActionError();
        NoticeMessage = "";
    }

    /// <summary>Folder of the blueprints (the page opens it in Explorer).</summary>
    public string BlueprintsFolder => labs.BlueprintsFolder();
    /// <summary>The file in the editor, for "Open the JSON" (null while a new lab is not saved).</summary>
    public string? CurrentPath => _path;
}
