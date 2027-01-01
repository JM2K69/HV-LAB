# Lab blueprints

A blueprint describes a whole lab: its switch, its NAT network, its domain and its VMs. You compose it on the **Labs** page with a form, without writing any JSON: HV-LAB generates the file, then deploys the lab in one go.

Open the **Labs** page from the left menu, or with the **Labs** button of the **Virtual Machines** page. Blueprints live in `<VMs folder>\Blueprints`; **Open the folder** shows it in Explorer, and **Import** adds a blueprint kept elsewhere (see [Import a blueprint](#import-a-blueprint)).

## Compose a lab

1. Click **New lab** and pick a template, filled with the newest base images of the host:
    - **AD: controller and member server**: `DC01`, promoted to controller of the `lab.local` domain, and `SRV01`, which joins it;
    - **AD, member server and Linux web server**: the same, plus `WEB01` on a Linux base.
2. **Lab** card: lab name (it becomes the Hyper-V group name), password, language and time zone.
3. **Network** card: the switch, picked from the list or typed (an unknown name is created as an internal switch), and the NAT created with it, with its gateway and prefix.
4. **Active Directory domain** card: **Use a domain** shows the **domain DNS name** (free, `lab.local` by default), the account allowed to join and the organizational unit. Ticking **Controller** on a VM turns this card on. The text under the card says what will happen:
    - **New domain** when a VM is **Controller**: it creates the domain when deploying, then the VMs ticked **Member** join it;
    - **Existing domain** otherwise: the VMs ticked **Member** join a domain that already exists, found through their DNS.

    The NetBIOS name is the first part of the DNS name, in uppercase.
5. **Virtual machines** card, one row per VM:
    - **Name** and **Base image**, picked from the images of the host; `*` matches anything and the newest version is used;
    - **RAM (MB)**, **vCPU**, **Static IP** and **DNS**;
    - **Controller** and **Member** for a Windows VM, **User** for a Linux VM;
    - **Tags**, comma-separated, written into the VM notes;
    - for a Linux VM, the **commands at first boot**, an `sh` script kept as you write it;
    - the arrows change the creation order, the bin removes the VM;
    - **Add a VM** adds a row.
6. Click **Save**. An unsaved lab shows **Unsaved changes**, and HV-LAB asks before discarding them.

The **Generated JSON** panel shows live the file the form produces, password masked. **Open the JSON** opens it in Notepad, if you prefer the text.

A draft can be saved without a password; only deploying needs it.

## Check and deploy

**Check the plan** compares the lab with the host:

- **will be created**: the item does not exist yet;
- **already exists**: it is left unchanged; for a VM, it is already in the Hyper-V group of the lab;
- **name taken**: a VM with this name exists on the host, but outside the lab (no group, or the group of another lab);
- **to check**: nothing blocks, but the lab may not work as expected, for example a switch that already exists without a NAT network; the confirmation repeats these points;
- **impossible**: for example when no base image matches, when two VMs would get the same computer name (15 characters at most), when the lab gateway is already used by another switch of the host, or when the disk of a deleted VM was left in the VMs folder (`<VMs folder>\<name>\Virtual Hard Disks\<name>.vhdx`).

**Deploy** saves the lab, shows the plan, then asks for confirmation. HV-LAB creates only what is missing: the switch and its NAT, the [domain controller](#the-domain-controller) if there is one, then the other VMs in row order. It then puts the VMs in a Hyper-V group named after the lab.

When an item is **impossible**, nothing is deployed: the error banner names each VM involved and the reason. Deploying the same lab again only creates what is missing, for example a VM you deleted. If a deployment stops halfway, the VMs already created are put in the lab group: the next deployment recognizes them.

### A VM with the same name already exists

When an item is **name taken**, **Deploy** says so before creating anything. HV-LAB does not create a VM that exists again: it would take it as it is, with its system, password and network. If it is another machine, the controller promotion or the domain join then fails.

- **Cancel** (the default): nothing is created, and the error banner lists the VMs involved. Rename the VM in the lab, or rename or delete the existing VM, then deploy again.
- **Use these VMs**: when it really is the same machine, for example a lab deployed before HV-LAB put its VMs in a group. The VMs taken join the lab group.

!!! note "The VMs are not started"
    Only the domain controller is left running after the deployment. Select the VMs of the lab (the **Group** filter shows them), then use **Start in sequence**: they start one by one, in name order. See [Several VMs at once](virtual-machines.md#several-vms-at-once).

## Export VMs as a blueprint

**Export as blueprint** is in two places on the **Virtual Machines** page:

- in the bar shown when several VMs are selected: it exports the selection;
- in the **⋯** menu of a row, or its right-click menu: it exports that VM, or the selected VMs when the row is part of a multi-selection.

HV-LAB writes `<VMs folder>\Blueprints\<name>.json`, named after the group of the VMs, or else after the common start of their names; an existing file is never overwritten (`<name>-2.json`…). The **Labs** page then opens on that lab: its switch, its NAT and, for each VM, its base image, memory, processors, static IP and tags. Fill in the password before you deploy it.

## Import a blueprint

**Import**, at the top of the **Labs** page or on the empty page, adds to the list a blueprint kept elsewhere: a file received from a colleague, exported from another host or stored on a share.

1. Click **Import** and pick the `.json` file.
2. HV-LAB reads it and checks it like a saved blueprint. A file that is not JSON, or that describes an incomplete lab (no VM, invalid IP…), is refused: the error banner gives the reason, and nothing is copied.
3. The file is copied as it is, comments included, to `<VMs folder>\Blueprints\<lab name>.json`. The original stays where it was. The lab opens in the editor.

When a blueprint of the list already describes a lab with the same name, HV-LAB asks what to do:

- **Keep both** (the default): the import gets another file name (`<name>-2.json`…);
- **Replace**: the import overwrites the existing blueprint;
- **Cancel**: nothing changes.

An imported file may have an empty password, like an export: fill it in before deploying. Then click **Check the plan**: the base images and VMs of this host are not necessarily those of the file's author.

## File format

Comments (`//`) and trailing commas are allowed.

```json
// A domain controller, a member server and a Linux web server on a NAT
{
  "name": "LAB-AD",
  "switch": "LAB-NAT",
  "nat": { "gateway": "192.168.100.1", "prefixLength": 24 },
  "password": "Lab#2026",
  "domain": { "name": "lab.local", "user": "Administrator" },
  "vms": [
    { "name": "DC01",  "base": "WindowsServer2025*", "memoryMB": 4096, "ip": "192.168.100.10", "domainController": true },
    { "name": "SRV01", "base": "WindowsServer2025*", "ip": "192.168.100.11", "join": true },
    { "name": "WEB01", "base": "LinuxAlma*", "ip": "192.168.100.20", "user": "web" }
  ]
}
```

### The lab

| Field | Content | Default |
|---|---|---|
| `name` | Name of the lab, and of its Hyper-V group | Required |
| `switch` | Switch of every VM: used if it exists, else created as an internal switch | Required |
| `nat` | `gateway` and `prefixLength`: NAT network of the switch. Its gateway is also the gateway of the static IPs. | None |
| `password` | Password of the account of the Windows VMs (`Administrator`, or `Admins` on Windows 10/11), user password of the Linux VMs, and password of the domain join account | Required |
| `language` | Language and keyboard of the VMs | `fr-FR` |
| `timeZone` | Time zone of the VMs | `Romance Standard Time` |
| `domain` | `name`, `user` (the account allowed to join, `Administrator` by default) and `ou` (optional): the domain joined by the VMs that have `join` | None |
| `vms` | The VMs, described below | Required |

HV-LAB creates the NAT with the switch, or on an internal switch where the host has no address yet. Any other switch is used as it is: when its NAT is missing, or the host has another address than `gateway` there, the plan shows it as **to check**. Create the NAT in [Switches & NAT](networking.md#nat-networks) then.

### Each VM

| Field | Content | Default |
|---|---|---|
| `name` | Name of the VM | Required |
| `base` | Pattern of the base's OS identifier, with `*`: the newest matching `BASE_*` image is used. For example `"WindowsServer2025*"` or `"LinuxAlma*"`. | Required |
| `memoryMB` | Memory, in MB | `2048` |
| `cpu` | Processors | `2` |
| `ip` | Static IPv4 address, in the `nat` subnet and different for each VM. It needs `nat`. | DHCP |
| `dns` | DNS servers, comma-separated | The lab's domain controller if there is one, else the DNS servers of the host, then `1.1.1.1` (Windows NAT does not answer DNS queries); on an external or private switch, the gateway |
| `domainController` | Windows Server: created first and promoted to domain controller of `domain` (one per lab) | `false` |
| `join` | Windows: join the domain of `domain` during setup | `false` |
| `user` | Linux: the sudo user | `labadmin` |
| `tags` | [Tags](virtual-machines.md#several-vms-at-once) of the VM, for example `["web", "prod"]` | None |
| `commands` | Linux: [commands at first boot](linux.md), for example `["dnf -y install nginx"]`; each item is one line of the script | None |

The OS identifier is the part of the file name that follows `BASE_`, for example `WindowsServer2025Standard(DesktopExperience)` or `LinuxAlmaLinux`. A Windows VM is created as with [Create a VM](create-vm.md), a Linux VM as a [Linux clone](linux.md).

## The domain controller

Tick **Controller** on a Windows Server VM with a static IP (`"domainController": true` in the file). When deploying, HV-LAB:

1. creates this VM before the others, whatever its row;
2. starts it and waits for Windows setup to finish;
3. installs AD DS and creates a new forest with its DNS server, through [PowerShell Direct](virtual-machines.md#automation-windows-guests);
4. restarts it and waits until the domain answers;
5. then creates the other VMs: the ones ticked **Member** join the domain on their first boot.

Allow 10 to 15 minutes for a controller and its members. The other VMs of the lab use the controller as DNS server, unless their **DNS** field is filled in.

| Item | Value |
|---|---|
| NetBIOS name | The first part of the domain in uppercase: `lab.local` gives `LAB` |
| Domain administrator account | `LAB\Administrator`, with the lab password |
| Restore mode (DSRM) password | The lab password |

With a controller, the lab password must follow the Windows rule: 8 characters or more, from 3 of these 4 kinds: uppercase, lowercase, digits, symbols.

When the controller already exists, a new deployment that creates members checks its role first: it starts it if needed, promotes it if it is not one yet, then waits for the domain. A member already created without joining is left unchanged: delete it first, or join it by hand.
