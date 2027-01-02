# Import VMs

The **Import VMs** page imports into Hyper-V a recovered VM folder, copied from another host or restored from a backup, or a [lab carried](#a-carried-lab) from another PC. For scripts, `HVLab-Relink-Cli.exe` does the same [on the command line](#on-the-command-line).

!!! info "HV-LAB Relink"
    Until version 2.6, the import was a separate program, **HV-LAB Relink**. It is now in HV-LAB: the update removes that program and its shortcut.

A VM created by HV-LAB runs on a differencing disk, which keeps the path of its base, for example `C:\HV-LAB\BaseImages\BASE_WS2025_10.0.26100_64.vhdx`. When the bases are not in the same place on the new host, the VM no longer starts: "the chain of virtual hard disks is broken". HV-LAB:

1. finds the disks whose parent is missing, or is not the right one: at the same place and with the same name, but built separately;
2. finds each base by its file name, in the base image folders, and checks its identifier. A base with the same name, even one built from the same ISO, is left out. A renamed VHDX base is found by its identifier;
3. restores the link with `Set-VHD -ParentPath`. Hyper-V checks in turn that it is the original base;
4. imports the VM into Hyper-V, in place and with the same identifier (`Import-VM`).

## In HV-LAB

1. Choose **Import a recovered folder**.
2. **Recovered folder**: the folder that holds the VMs (**Browse…** button). It is searched with its sub-folders: it can hold several VMs. A VM configuration is a `.vmcx` file in a `Virtual Machines` folder.
3. **Base image folders**: the base images folder of the [Settings](settings.md) is already there. **Add…** adds others, separated by `;`. The recovered folder is searched next, in case the base was copied with the VM.
4. **Network adapters without a switch**: the switch for the adapters whose switch does not exist on this host, or **Disconnect them**.
5. **Analyze** (F5). Nothing is changed: a card shows for each VM, with the missing base, the base found, and what the import will change (network adapter, missing ISO image). A last card, **Other disks of the folder**, groups the disks that belong to no VM.
6. The ready cards are ticked. Untick the ones you do not want, then **Apply** and confirm.

Each card then shows its result: **Imported**, the number of links restored, or why Hyper-V refused.

| Card state | Meaning |
|---|---|
| Ready | The bases are found: the VM can be imported. |
| Blocked | A base is not found, or several files have its name: the details say which, and name the files of the same name that are other disks. Add the right folder to the base image folders, then analyze again. |
| Already registered in Hyper-V | A VM with the same identifier exists: it is not changed. |
| Running | Repair mode: stop the VM, then analyze again. |

Changing the folder or the mode clears the result: analyze again before you apply.

## A carried lab

A folder made by [Carry to another PC…](labs.md#carry-a-lab) holds all that is needed: the VMs, their bases and the description of the network.

1. First copy it to where it will stay, on a drive of this PC: the VMs stay there after the import.
2. Choose it as the **Recovered folder**, then **Analyze**.
3. A first card, **Network of the lab**, lists the switches, the NAT and the port redirections: **to create**, **already there** or **to check**. When ticked, it is done before the VMs, which then find their switch. The confirmation repeats the ports that the firewall of this PC will open to the other PCs.
4. **Apply**: the network is created, then the VMs are imported into their Hyper-V group. If the switch or the NAT cannot be created, no VM is imported: fix the cause, then try again. A redirection that is not possible, for example a port already taken on this PC, stops nothing: it is reported, and you can make it again with another port in [Switches & NAT](networking.md#port-redirection-to-a-vm).

When this PC already has, at the same place, a base or a disk of the same name, those of the folder are used anyway. An external switch is not created again: create it in [Switches & NAT](networking.md) before the import, with the same name, or choose another switch for these adapters.

## Repair registered VMs

When you move the base images folder, the registered VMs lose their base the same way. Choose **Repair registered VMs**, give the base image folders, then **Analyze**: one card per VM whose disk no longer finds its base. A running VM is not changed.

## When a VM is imported

- a network adapter whose switch is missing is connected to the switch created with the [lab network](#a-carried-lab), else to the chosen switch, else disconnected;
- a missing ISO image is ejected from the DVD drive;
- a disk stored elsewhere in the recovered folder is found by its name;
- a Hyper-V group missing on this host, such as the HV-LAB lab of the VM, is recreated with its original identifier, and the VM goes back in it. The next VMs of the same lab join it. When a lab of the same name already exists on the host, the VM joins it;
- a checkpoint taken while the VM ran keeps the memory of the VM. When that memory was saved on another processor, Hyper-V cannot resume it and would refuse the import: it is deleted, as the confirmation reminds you. The checkpoint and its disks are kept: it restores as a stopped VM, as after a power cut;
- a VM already registered in Hyper-V, with the same identifier, is skipped;
- a VM with a link that cannot be restored is not imported: it would not start.

Checkpoints are kept. The files stay where they are: choose where the recovered folder lives before the import.

## On the command line

`HVLab-Relink-Cli.exe` does the same, from an **elevated PowerShell**:

```powershell
& "C:\Program Files\HV-LAB\HVLab-Relink-Cli.exe" import E:\Recovered-VMs
```

Without `--apply`, nothing is changed: the program shows what it would do for each VM.

```text
VM "SRV-01": E:\Recovered-VMs\SRV-01\Virtual Machines\1C99DA8D-….vmcx
  Disk E:\Recovered-VMs\SRV-01\Virtual Hard Disks\SRV-01.vhdx
    missing parent: C:\HV-LAB\BaseImages\BASE_WS2025_10.0.26100_64.vhdx
    found         : D:\Hyper-V\Bases\BASE_WS2025_10.0.26100_64.vhdx
  Network card: Could not find Ethernet switch 'LAN'.
    it will be disconnected (--switch to connect it to a switch).
  -> can be imported.

Nothing was changed. Run again with --apply to apply.
```

Run the same command again with `--apply` to restore the links and import the VMs. With a [carried lab](#a-carried-lab), the lab network is created first. To repair the registered VMs:

```powershell
& "C:\Program Files\HV-LAB\HVLab-Relink-Cli.exe" repair --bases D:\Hyper-V\Bases
& "C:\Program Files\HV-LAB\HVLab-Relink-Cli.exe" repair --bases D:\Hyper-V\Bases --apply
```

| Option | Role |
|---|---|
| `--bases <folder>` | Folder to look for the bases in, sub-folders included. Repeatable. Default: the base images folder of the [Settings](settings.md). |
| `--switch <name>` | `import`: switch for the network cards whose switch does not exist on this host. Without this option, those cards are disconnected. |
| `--vm <name>` | `repair`: only this VM. Repeatable. Default: every VM. |
| `--apply` | Applies the changes. |

| Exit code | Meaning |
|---|---|
| 0 | Everything is done, or there is nothing to do. Without `--apply`, everything can be done. |
| 1 | At least one link, VM or the lab network could not be handled. The details are shown. |
| 2 | Wrong command line, folder or switch not found. |
| 3 | PowerShell is not elevated. |
