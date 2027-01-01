namespace HVLab.Models;

/// <summary>
/// A virtual disk whose parent is no longer where the disk says (a base image moved, or a VM folder copied from another
/// host). <paramref name="VmName"/> and <paramref name="VmState"/> are set for the disks of registered VMs.
/// </summary>
/// <param name="WrongParent">
/// A file is at that place, but it is another disk: a base of the same name built separately. Hyper-V would refuse it.
/// </param>
public sealed record BrokenLink(string Disk, string MissingParent, string? VmName = null, string? VmState = null, bool WrongParent = false);

/// <summary>Where the missing parent of a <see cref="BrokenLink"/> was found, or why it was not.</summary>
public sealed record LinkRepair(BrokenLink Link, string? NewParent, IReadOnlyList<string> Candidates)
{
    public bool Found => NewParent is not null;
    public bool Ambiguous => NewParent is null && Candidates.Count > 1;
    /// <summary>Files that have the name of the parent but are another disk (see <see cref="Services.VhdxIdentity"/>).</summary>
    public IReadOnlyList<string> OtherDisks { get; init; } = [];
}

/// <summary>
/// What a Compare-VM incompatibility is about. Network, Dvd, Disk, Group and Memory are fixed at import; Other blocks it.
/// Group: the VM was in a VM group (an HV-LAB lab) that this host does not have. Memory: a checkpoint holds the memory of
/// a VM that ran on another processor.
/// </summary>
public enum VmIssueKind { Network, Disk, Dvd, Other, Group, Memory }

/// <summary>
/// One incompatibility Compare-VM reports for a VM to import. <paramref name="Message"/> is the message of Windows (in
/// its language), except for Group (the group name) and Memory (the checkpoint name); <paramref name="Path"/> is the
/// disk or ISO path, the name of the missing switch, the group ID, or the checkpoint ID.
/// </summary>
public sealed record VmIssue(VmIssueKind Kind, string Message, string? Path = null);

/// <summary>A VM configuration (.vmcx) found in a recovered folder, read by Compare-VM without importing it.</summary>
public sealed record RecoveredVm(string Name, string Id, string ConfigPath, bool AlreadyRegistered, IReadOnlyList<VmIssue> Issues)
{
    /// <summary>The VM folder: the one that holds "Virtual Machines" (its disks are usually under it).</summary>
    public string Folder => Path.GetDirectoryName(Path.GetDirectoryName(ConfigPath)) ?? "";
}
