#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Installe (ou désinstalle) HV-LAB Manager sur la machine locale.

.DESCRIPTION
    L'application est publiée en dossier autonome (.NET et Windows App SDK inclus) :
    aucun runtime à télécharger. Ce script :
      1. copie le dossier publié vers C:\Program Files\HV-LAB (dossier modifiable par les seuls administrateurs) ;
      2. crée un raccourci dans le menu Démarrer (et sur le Bureau avec -DesktopShortcut), plus celui de
         « HV-LAB Relink » (import de VM récupérées) dans le menu Démarrer ;
      3. vérifie la présence de Hyper-V (et l'active avec -EnableHyperV).

    Publier l'application avant l'installation :
        dotnet publish HVLab\HVLab.csproj -p:PublishProfile=HVLab-Release

.PARAMETER Source
    Dossier contenant HVLab.exe. Par défaut : HVLab\publish à côté de ce script,
    sinon le dossier du script lui-même (cas d'une archive de distribution).

.PARAMETER Destination
    Dossier d'installation. Par défaut : C:\Program Files\HV-LAB.

.PARAMETER DesktopShortcut
    Crée aussi un raccourci sur le Bureau public.

.PARAMETER EnableHyperV
    Active la fonctionnalité Hyper-V si elle est absente (redémarrage requis).

.PARAMETER Uninstall
    Supprime le dossier d'installation, les raccourcis et le certificat de signature créé par -SelfSign.

.PARAMETER SelfSign
    Signe HVLab.exe et HVLab-Relink.exe avec un certificat auto-signé « CN=JM2K69 » approuvé par CETTE machine seulement :
    l'invite UAC affiche alors « Éditeur vérifié : JM2K69 » au lieu de « Éditeur inconnu ».
    Le certificat est créé une fois (clé privée non exportable, signature de code uniquement, valable 10 ans),
    ajouté aux magasins Racine et Éditeurs approuvés de l'ordinateur, puis réutilisé : les installations suivantes
    signent l'exe automatiquement, sans le paramètre.

.EXAMPLE
    .\Install.ps1
.EXAMPLE
    .\Install.ps1 -DesktopShortcut -EnableHyperV
.EXAMPLE
    .\Install.ps1 -SelfSign
.EXAMPLE
    .\Install.ps1 -Uninstall
#>
[CmdletBinding()]
param(
    [string]$Source,
    [string]$Destination = (Join-Path $env:ProgramFiles 'HV-LAB'),
    [switch]$DesktopShortcut,
    [switch]$EnableHyperV,
    [switch]$SelfSign,
    [switch]$Uninstall
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Write-Step ($msg) { Write-Host "  > $msg" -ForegroundColor Cyan }
function Write-OK   ($msg) { Write-Host "  OK $msg" -ForegroundColor Green }
function Write-Warn ($msg) { Write-Host "  !  $msg" -ForegroundColor Yellow }
function Write-Fail ($msg) { Write-Host "  X  $msg" -ForegroundColor Red }

$AppName       = 'HV-LAB Manager'
$ExeName       = 'HVLab.exe'
$StartMenuLink = Join-Path $env:ProgramData "Microsoft\Windows\Start Menu\Programs\$AppName.lnk"
$DesktopLink   = Join-Path $env:PUBLIC "Desktop\$AppName.lnk"
# HVLab-Relink: the window that imports recovered VMs (installed with the app, its own Start menu entry)
$RelinkName    = 'HVLab-Relink.exe'
$RelinkTitle   = 'HV-LAB Relink'
$RelinkLink    = Join-Path $env:ProgramData "Microsoft\Windows\Start Menu\Programs\$RelinkTitle.lnk"
$MarkerName    = '.hvlab-install'   # written in every installation folder: only such a folder is ever mirrored or deleted

# Folder created by this script: it holds the marker, or HVLab.exe (installations made before the marker existed)
function Test-HvLabFolder ([string]$Path) {
    (Test-Path (Join-Path $Path $MarkerName)) -or (Test-Path (Join-Path $Path $ExeName))
}

# Never mirror into, nor delete, a drive root or a folder that holds something else (robocopy /MIR deletes extra files)
function Assert-SafeDestination {
    $full = [IO.Path]::GetFullPath($Destination).TrimEnd('\')
    if ($full.Length -le 3 -or $full -ieq $env:ProgramFiles.TrimEnd('\') -or $full -ieq $env:SystemRoot.TrimEnd('\') -or
        $full -ieq $env:USERPROFILE.TrimEnd('\')) {
        Write-Fail "Dossier d'installation refusé : $full"
        exit 1
    }
    if ((Test-Path $full) -and (Get-ChildItem $full -Force | Select-Object -First 1) -and -not (Test-HvLabFolder $full)) {
        Write-Fail "$full contient déjà d'autres fichiers et n'est pas une installation de $AppName : choisissez un dossier vide avec -Destination."
        exit 1
    }
}

# ── Signature (option -SelfSign) ────────────────────────────────────────────
# UAC shows a publisher only for a signed exe whose certificate the machine trusts. A public CA certifies a legal
# name, never a pseudonym: "JM2K69" needs a self-signed certificate, trusted by this machine only.
$Publisher       = 'JM2K69'
$CertFriendly    = 'HV-LAB code signing'
$MachineStores   = 'Root', 'TrustedPublisher'

function Get-SigningCertificate {
    Get-ChildItem Cert:\LocalMachine\My -CodeSigningCert |
        Where-Object { $_.Subject -eq "CN=$Publisher" -and $_.FriendlyName -eq $CertFriendly -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date) } |
        Sort-Object NotAfter -Descending | Select-Object -First 1
}

function New-SigningCertificate {
    Write-Step "Création du certificat de signature « CN=$Publisher » (cette machine uniquement)..."
    $cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject "CN=$Publisher" -FriendlyName $CertFriendly `
                -CertStoreLocation Cert:\LocalMachine\My -KeyExportPolicy NonExportable -KeyAlgorithm RSA -KeyLength 3072 `
                -HashAlgorithm SHA256 -NotAfter (Get-Date).AddYears(10)
    # Only the public part is trusted; the private key stays in the machine store, non-exportable, admins only
    $public = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($cert.RawData)
    foreach ($name in $MachineStores) {
        $store = [System.Security.Cryptography.X509Certificates.X509Store]::new($name, 'LocalMachine')
        $store.Open('ReadWrite'); $store.Add($public); $store.Close()
    }
    Write-OK "Certificat créé : $($cert.Thumbprint), valable jusqu'au $($cert.NotAfter.ToString('d'))"
    $cert
}

function Remove-SigningCertificate {
    $found = @(Get-ChildItem Cert:\LocalMachine\My | Where-Object { $_.Subject -eq "CN=$Publisher" -and $_.FriendlyName -eq $CertFriendly })
    foreach ($cert in $found) {
        foreach ($name in $MachineStores) {
            $store = [System.Security.Cryptography.X509Certificates.X509Store]::new($name, 'LocalMachine')
            $store.Open('ReadWrite')
            $store.Certificates.Find('FindByThumbprint', $cert.Thumbprint, $false) | ForEach-Object { $store.Remove($_) }
            $store.Close()
        }
        Remove-Item -LiteralPath $cert.PSPath -DeleteKey -Force
        Write-OK "Certificat de signature supprimé : $($cert.Thumbprint)"
    }
}

function Set-ExeSignature ([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return }
    $cert = Get-SigningCertificate
    if (-not $cert -and $SelfSign) { $cert = New-SigningCertificate }
    if (-not $cert) { return }   # never asked for: the exe stays unsigned ("Unknown publisher")
    $sig = Set-AuthenticodeSignature -FilePath $Path -Certificate $cert -HashAlgorithm SHA256
    if ($sig.Status -eq 'Valid') { Write-OK "$(Split-Path $Path -Leaf) signé : éditeur vérifié « $Publisher »" }
    else { Write-Warn "Signature non valide : $($sig.StatusMessage)" }
}

function Stop-RunningApp {
    $names   = $ExeName, $RelinkName | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) }
    $running = @(Get-Process -Name $names -ErrorAction SilentlyContinue |
               Where-Object { $_.Path -and $_.Path.StartsWith($Destination, [StringComparison]::OrdinalIgnoreCase) })
    if (-not $running) { return }
    Write-Warn "$AppName est en cours d'exécution : fermeture..."
    # Asked to close first (settings saved, PowerShell workers stopped), killed only if it does not within 10 s
    foreach ($p in $running) { [void]$p.CloseMainWindow() }
    foreach ($p in $running) { if (-not $p.WaitForExit(10000)) { $p | Stop-Process -Force } }
    Start-Sleep -Seconds 1
}

# "Installed apps" entry (Settings > Apps): name, version, publisher, and an uninstall that calls this script
$UninstallKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\HV-LAB'

function Register-Uninstall ([string]$Exe) {
    $script  = Join-Path $Destination 'Install.ps1'
    $version = (Get-Item -LiteralPath $Exe).VersionInfo.ProductVersion -replace '\+.*$', ''
    $sizeKB  = [int]((Get-ChildItem $Destination -Recurse -File | Measure-Object Length -Sum).Sum / 1KB)
    New-Item -Path $UninstallKey -Force | Out-Null
    $values = [ordered]@{
        DisplayName     = $AppName
        DisplayVersion  = $version
        Publisher       = $Publisher
        DisplayIcon     = "$Exe,0"
        InstallLocation = $Destination
        UninstallString = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$script`" -Uninstall -Destination `"$Destination`""
        URLInfoAbout    = 'https://jm2k69.github.io/HV-LAB/'
    }
    foreach ($v in $values.GetEnumerator()) { Set-ItemProperty -Path $UninstallKey -Name $v.Key -Value $v.Value }
    foreach ($flag in 'NoModify', 'NoRepair') { New-ItemProperty -Path $UninstallKey -Name $flag -Value 1 -PropertyType DWord -Force | Out-Null }
    New-ItemProperty -Path $UninstallKey -Name EstimatedSize -Value $sizeKB -PropertyType DWord -Force | Out-Null
    Write-OK "Entrée « Applications installées » : $AppName $version"
}

# True when the shortcut targets an exe inside $Destination (so -Uninstall of one copy
# never removes the shortcut of another installation)
function Test-ShortcutOwned ([string]$Path) {
    if (-not (Test-Path $Path)) { return $false }
    $target = (New-Object -ComObject WScript.Shell).CreateShortcut($Path).TargetPath
    return $target -and $target.StartsWith($Destination.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)
}

function New-Shortcut ([string]$Path, [string]$Target, [string]$Description = 'Gestionnaire Hyper-V — VM, vSwitch, NAT, VHDX') {
    $shell = New-Object -ComObject WScript.Shell
    $lnk = $shell.CreateShortcut($Path)
    $lnk.TargetPath       = $Target
    $lnk.WorkingDirectory = Split-Path $Target -Parent
    $lnk.IconLocation     = "$Target,0"
    $lnk.Description      = $Description
    $lnk.Save()
}

Write-Host ''
Write-Host "  === $AppName — $(if ($Uninstall) { 'Désinstallation' } else { 'Installation' }) ===" -ForegroundColor Magenta
Write-Host ''

# ── Désinstallation ──────────────────────────────────────────────────────────
if ($Uninstall) {
    Stop-RunningApp
    foreach ($link in $StartMenuLink, $DesktopLink, $RelinkLink) {
        if (Test-ShortcutOwned $link) { Remove-Item $link -Force; Write-OK "Raccourci supprimé : $link" }
        elseif (Test-Path $link)       { Write-Warn "Raccourci conservé (il pointe vers une autre installation) : $link" }
    }
    if ((Test-Path $Destination) -and (Test-HvLabFolder $Destination)) {
        Set-Location $env:TEMP   # the script may run from the folder it deletes
        Remove-Item $Destination -Recurse -Force
        Write-OK "Dossier supprimé : $Destination"
    } elseif (Test-Path $Destination) {
        Write-Fail "$Destination n'est pas une installation de $AppName (ni $MarkerName ni $ExeName) : rien n'est supprimé."
        exit 1
    } else {
        Write-Warn "Aucune installation trouvée dans $Destination"
    }
    Remove-SigningCertificate
    if (Test-Path $UninstallKey) { Remove-Item $UninstallKey -Recurse -Force; Write-OK 'Entrée « Applications installées » supprimée.' }
    Write-Host ''
    Write-Host '  Les paramètres utilisateur (%ProgramData%\HV-LAB) sont conservés.' -ForegroundColor Gray
    exit 0
}

# ── 1. Dossier source ────────────────────────────────────────────────────────
Write-Step 'Recherche des fichiers de l''application...'
$candidates = if ($Source) { @($Source) } else { @((Join-Path $PSScriptRoot 'HVLab\publish'), $PSScriptRoot) }
$Source = $candidates | Where-Object { Test-Path (Join-Path $_ $ExeName) } | Select-Object -First 1
if (-not $Source) {
    Write-Fail "$ExeName introuvable dans : $($candidates -join ', ')"
    Write-Fail 'Publiez d''abord l''application : dotnet publish HVLab\HVLab.csproj -p:PublishProfile=HVLab-Release'
    exit 1
}
$Source = (Resolve-Path $Source).Path
if ($Source.TrimEnd('\') -ieq $Destination.TrimEnd('\')) {
    Write-Fail 'La source et la destination sont identiques.'
    exit 1
}
Write-OK "Source : $Source"

# ── 2. Hyper-V ───────────────────────────────────────────────────────────────
Write-Step 'Vérification de Hyper-V...'
if (Get-Module -ListAvailable -Name Hyper-V) {
    Write-OK 'Module PowerShell Hyper-V présent.'
} else {
    $feature = Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V -ErrorAction SilentlyContinue
    if ($EnableHyperV -and $feature) {
        Write-Warn 'Activation de Hyper-V...'
        Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V -All -NoRestart | Out-Null
        Write-OK 'Hyper-V activé : redémarrez la machine avant d''utiliser l''application.'
    } elseif ($feature) {
        Write-Warn 'Hyper-V n''est pas activé. Relancez avec -EnableHyperV ou activez-le manuellement.'
    } else {
        Write-Warn 'Hyper-V n''est pas disponible sur cette édition de Windows (Pro, Enterprise, Education ou Server requis).'
    }
}

# ── 3. Ancienne installation MSIX ────────────────────────────────────────────
$legacy = Get-AppxPackage -Name 'HVLab.HyperVLabManager' -AllUsers -ErrorAction SilentlyContinue
if ($legacy) {
    Write-Warn "Ancienne version MSIX détectée ($($legacy.Version)) : suppression..."
    $legacy | Remove-AppxPackage -AllUsers -ErrorAction SilentlyContinue
}

# ── 4. Copie ─────────────────────────────────────────────────────────────────
# The new version is prepared next to the installed one (HV-LAB.new) while the app may still run, then the
# folders are swapped: a failed copy never leaves a half-updated installation behind.
Write-Step "Copie vers $Destination..."
Assert-SafeDestination
$full     = [IO.Path]::GetFullPath($Destination).TrimEnd('\')
$staging  = "$full.new"
$previous = "$full.old"
foreach ($leftover in $staging, $previous) {
    # Left by an interrupted update: only ever an HV-LAB folder (marker or exe), never anything else
    if ((Test-Path $leftover) -and (Test-HvLabFolder $leftover)) { Remove-Item $leftover -Recurse -Force }
}
& robocopy.exe $Source $staging /MIR /NFL /NDL /NJH /NJS /NP /R:2 /W:1 | Out-Null
if ($LASTEXITCODE -ge 8) {
    Write-Fail "La copie a échoué (robocopy code $LASTEXITCODE) : l'installation actuelle n'a pas été modifiée."
    if (Test-Path $staging) { Remove-Item $staging -Recurse -Force -ErrorAction SilentlyContinue }
    exit 1
}
$global:LASTEXITCODE = 0
# Marker of an HV-LAB folder, and the script itself, so that -Uninstall works from the installation folder
Set-Content -Path (Join-Path $staging $MarkerName) -Value $AppName -Encoding UTF8
if ($PSCommandPath -and -not (Test-Path (Join-Path $staging 'Install.ps1'))) {
    Copy-Item $PSCommandPath (Join-Path $staging 'Install.ps1')
}
# Files extracted from a downloaded release zip carry the "from the Internet" mark: clear it
Get-ChildItem $staging -Recurse -File | Unblock-File
# Signed when -SelfSign was given once on this machine (the certificate is then reused); both ask for elevation
Set-ExeSignature (Join-Path $staging $ExeName)
Set-ExeSignature (Join-Path $staging $RelinkName)

Stop-RunningApp
try {
    if (Test-Path $full) { Rename-Item -LiteralPath $full -NewName (Split-Path $previous -Leaf) -ErrorAction Stop }
    Rename-Item -LiteralPath $staging -NewName (Split-Path $full -Leaf) -ErrorAction Stop
    if (Test-Path $previous) { Remove-Item $previous -Recurse -Force -ErrorAction SilentlyContinue }
} catch {
    # A process still holds the folder (an Explorer window, a console in it): mirror in place instead
    Write-Warn "Échange des dossiers impossible ($($_.Exception.Message)) : copie en place."
    if ((Test-Path $previous) -and -not (Test-Path $full)) { Rename-Item -LiteralPath $previous -NewName (Split-Path $full -Leaf) }
    & robocopy.exe $staging $full /MIR /NFL /NDL /NJH /NJS /NP /R:2 /W:1 | Out-Null
    if ($LASTEXITCODE -ge 8) { Write-Fail "La copie a échoué (robocopy code $LASTEXITCODE)."; exit 1 }
    $global:LASTEXITCODE = 0
    Remove-Item $staging -Recurse -Force -ErrorAction SilentlyContinue
}
$exe = Join-Path $Destination $ExeName
Write-OK "$((Get-ChildItem $Destination -Recurse -File).Count) fichiers installés."
Register-Uninstall $exe

# ── 5. Raccourcis ────────────────────────────────────────────────────────────
Write-Step 'Création des raccourcis...'
New-Shortcut -Path $StartMenuLink -Target $exe
Write-OK "Menu Démarrer : $AppName"
if ($DesktopShortcut) {
    New-Shortcut -Path $DesktopLink -Target $exe
    Write-OK "Bureau : $AppName"
}
$relink = Join-Path $Destination $RelinkName
if (Test-Path -LiteralPath $relink) {
    New-Shortcut -Path $RelinkLink -Target $relink -Description 'Importer des VM récupérées et refaire les liens de leurs disques vers les bases'
    Write-OK "Menu Démarrer : $RelinkTitle"
} elseif (Test-ShortcutOwned $RelinkLink) {
    Remove-Item $RelinkLink -Force   # a version without HVLab-Relink replaced one that had it
}

Write-Host ''
Write-Host "  Installation terminée. Lancez « $AppName » depuis le menu Démarrer." -ForegroundColor Green
Write-Host '  (L''application demande les droits administrateur au démarrage.)' -ForegroundColor Gray
Write-Host ''
