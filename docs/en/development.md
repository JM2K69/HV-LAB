# Development

## Build from source

You need the **.NET 10 SDK**. Visual Studio is not required.

```powershell
git clone https://github.com/JM2K69/HV-LAB.git
cd HV-LAB

dotnet test HVLab.Core.Tests                                        # unit tests
dotnet build HVLab\HVLab.csproj -c Debug -p:Platform=x64            # debug build
dotnet publish HVLab\HVLab.csproj -p:PublishProfile=HVLab-Release   # -> HVLab\publish
.\Install.ps1                                                       # elevated: installs HVLab\publish
```

!!! note
    In `HVLab\`, a bare `dotnet build` picks up `HVLab.slnx`. Pass `HVLab.csproj` explicitly together with `-p:Platform=x64`.

### Tests

| Level | How | What it checks |
|---|---|---|
| Unit | `dotnet test HVLab.Core.Tests` | View models, generators, validation, and every generated PowerShell script parsed by Windows PowerShell 5.1 with hostile values (quotes, `$()`, backticks). |
| Live, read-only | `HVLAB_LIVE=1`, elevated | WMI results compared with the Hyper-V cmdlets on the host. Nothing is changed. |
| Live, changes the host | `HVLAB_LIVE=2`, elevated | The read-only tests, plus round trips on real objects: power, settings, checkpoints and delete by GUID, a refused namesake, a NAT outside a /24, a NAT gateway refused then replaced, a host port redirected then closed, a switch type change, and HVLab-Relink (a "recovered" VM whose base moved is imported and starts, then repaired, and a base of another identity is refused). It creates and deletes only its own `HVLT-*` VMs, switches and NAT, even when a test fails. |
| Live, boots guests | `HVLAB_LIVE=3`, elevated, a `BASE_Windows*` image in the base images folder | Both levels above, plus a lab deployed from your bases: internal switch, NAT, a Windows VM and, when there is a Linux base, a Linux VM, with static IPs. It checks the group, the lab defaults and the static MAC, PowerShell Direct and a file copy into the Windows guest (computer name, IP, gateway, DNS), the SSH port of the Linux guest on its static IP, a lab checkpoint, and the export back to a blueprint. A Linux lab checks that a pasted script runs as typed, that names are resolved behind the NAT, and that a host port leads to its SSH server. Another lab promotes a domain controller, and its member must join the domain. A creation cancelled during the unattend injection must leave nothing behind. About 20 minutes. |
| Live, GitHub | `HVLAB_LIVE_GITHUB=1` | The update: reads the latest release, downloads its zip (about 90 MB), checks its SHA-256 checksum and extracts it into a temporary folder. |

```powershell
# In an elevated PowerShell (3 = all levels; HVLAB_LIVE_BASES = another base images folder)
$env:HVLAB_LIVE = '3'; dotnet test HVLab.Core.Tests --filter "FullyQualifiedName~HyperVLive"
```

### Continuous integration

- **CI** (every push to `master` and every pull request): x64 build with warnings as errors, unit tests, and every `*.ps1` parsed by Windows PowerShell 5.1.
- **Docs**: builds and publishes this site.
- **Release** (tags): see below.

The actions are pinned by commit SHA and kept current by Dependabot (`.github/dependabot.yml`), together with the NuGet packages.

## Project structure

```text
HV-LAB/
├── HVLab/                  WinUI 3 application (views, shell, UI services)
├── HVLab.Core/             UI-independent code (unit-tested)
│   ├── Models/             VirtualMachine, VirtualSwitch, BaseVhdx, NatNetwork, LabCatalog…
│   ├── Services/           PowerShellRunner, HyperVService, VhdxService, NatService,
│   │                       AnswerFileGenerator, InputValidator, LocalizationService (FR/EN)…
│   └── ViewModels/         One per page, plus shared bases
├── HVLab.Relink/           HVLab-Relink.exe (window), published into the same folder as the app
├── HVLab.Relink.Cli/       HVLab-Relink-Cli.exe (command line), same folder
├── HVLab.Core.Tests/       xUnit tests
├── docs/                   This documentation (Zensical, English and French)
├── Install.ps1             Install / uninstall
└── Directory.Build.props   Application version
```

## Architecture

- **MVVM** with CommunityToolkit.Mvvm (`[ObservableProperty]`, `[RelayCommand]`). The view models live in `HVLab.Core`, which has no WinUI reference and is unit-tested.
- **Dependency injection** with Microsoft.Extensions.DependencyInjection: `IHyperVService`, `IVhdxService`, `INatService`, `IPowerShellRunner`, `IDialogService` and `IThemeService`. `IHyperVService` gathers four parts, served by the same instance: `IHostService` (host), `IVmService` (VMs), `IGuestService` (screen, keyboard, PowerShell Direct) and `INetworkService` (switches, adapters, connection sharing). A view model that needs one part only takes that part. A unit test checks that every view model resolves.
- **Frequent Hyper-V operations** go through WMI from C# (`System.Management`, `HyperVWmi`): VM list with live CPU, memory, IP and notes, power actions, screen thumbnail, keyboard, checkpoint list, switches and NAT networks. A query takes a few tens of milliseconds, where `Get-VM` takes over a second.
- **Heavy, rare operations** (base images, VM creation, disks, settings, checkpoint and group changes) go through Windows PowerShell 5.1:
    - scripts run in a pool of up to 3 warm `powershell.exe` workers, with the Hyper-V module imported once;
    - scripts are streamed over stdin and are never written to `%TEMP%`;
    - operations support cancellation and timeouts;
    - every value is escaped by a single helper, `PowerShellRunner.Esc`;
    - errors are translated into the UI language.
- **Localization**: every UI string exists in French and English in `LocalizationService`. A unit test fails when a key is missing in one language.

## Release

The version has a single source: `VersionPrefix` in `Directory.Build.props`.

1. Update `VersionPrefix`, then commit and push.
2. Push a matching tag:

    ```powershell
    git tag -a v2.6.0 -m "HV-LAB Manager 2.6.0"
    git push origin v2.6.0
    ```

    A tag like `v2.6.0-beta.1` publishes a pre-release.

The **Release** workflow then:

- runs the tests;
- publishes the self-contained folder;
- signs a provenance attestation of the zip (`actions/attest-build-provenance`);
- creates the GitHub release with `HV-LAB-X.Y.Z-win-x64.zip` and its SHA256.

It refuses a tag that does not match `VersionPrefix`. The build job may only write the attestation; only the release job may write to the repository.

The release zip is not signed: on another machine the UAC prompt shows *Unknown publisher*. On your own machine, `Install.ps1 -SelfSign` signs the installed exe (see [Installation](install.md)).

## Documentation

This site is built with [Zensical](https://zensical.org). Zensical builds one language per project, so there are two sites side by side:

| Language | Configuration | Pages | Published at |
|---|---|---|---|
| English | `docs/zensical.en.toml` | `docs/en/` | `/HV-LAB/en/` |
| French | `docs/zensical.fr.toml` | `docs/fr/` | `/HV-LAB/fr/` |

`docs/index.html` sends visitors of `/HV-LAB/` to the language of their browser. Both sites use the same file names, so the language selector can switch between translations of the same page. When you add or change a page, update both languages.

Zensical is not installed locally: only the **Docs** workflow (`.github/workflows/docs.yml`) builds the site. It builds both sites in strict mode:

- on every pull request that touches `docs/`;
- on every push to `master` that touches `docs/`, after which it also publishes the sites to GitHub Pages.
