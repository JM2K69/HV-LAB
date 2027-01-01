# HV-LAB Manager

> 🇬🇧 [English version](README.md)

Application de bureau **WinUI 3 / .NET 10** pour monter et faire tourner des laboratoires Microsoft Hyper-V sous Windows : images de base, VM en disque différentiel avec installation automatisée, commutateurs virtuels et NAT.

📖 **Documentation** : <https://jm2k69.github.io/HV-LAB/fr/>, avec un guide d'utilisation pas à pas.

![Plateforme](https://img.shields.io/badge/plateforme-Windows%2010%2F11%20%7C%20Server-blue)
![.NET](https://img.shields.io/badge/.NET-10.0-purple)
![WinUI](https://img.shields.io/badge/UI-WinUI%203%20(App%20SDK%201.8)-blueviolet)
[![Release](https://img.shields.io/github/v/release/JM2K69/HV-LAB)](https://github.com/JM2K69/HV-LAB/releases/latest)
[![Licence](https://img.shields.io/badge/licence-MIT-green)](LICENSE)

---

## Fonctionnalités

- **Tableau de bord** : VM démarrées et arrêtées, commutateurs et images de base en un coup d'œil, capacité de l'hôte (mémoire et vCPU des VM démarrées, espace disque libre). L'environnement Hyper-V (module, service `vmms`) est vérifié au démarrage.
- **Machines virtuelles**, lues via WMI (quelques dizaines de millisecondes, rafraîchies toutes les 3 s) :
  - recherche (Ctrl+F : nom, IP, OS, groupe, étiquette), filtres par état, par groupe et par étiquette ;
  - étiquettes libres par VM (`web`, `prod`…), gardées dans les notes Hyper-V, modifiables sur une VM ou une sélection ;
  - charge CPU, mémoire, durée de fonctionnement, signal de vie et adresse IP en direct ;
  - démarrage, arrêt propre, extinction, enregistrement, pause/reprise, redémarrage, réinitialisation, `vmconnect` (une fenêtre par VM), depuis la ligne ou son menu du clic droit ;
  - une fenêtre par VM (double-clic) avec l'écran en direct, les identifiants (copie, ou saisie dans la VM avec le bon clavier), SSH et Bureau à distance, un badge de session avancée, et des onglets pour les points de contrôle et les paramètres ; le travail dans la VM passe par la console native d'Hyper-V (`vmconnect`) ;
  - automatisation des VM Windows : exécuter une commande PowerShell (PowerShell Direct, sans réseau) ou copier un fichier dans la VM ;
  - arbre des points de contrôle (créer, appliquer, renommer, supprimer), paramètres après création (CPU, virtualisation imbriquée, mémoire, ISO, commutateur, VLAN) ;
  - sélection multiple, groupes de VM Hyper-V, suppression avec les disques de la VM (jamais l'image de base) ;
  - opérations de lab sur une sélection : démarrage en séquence (par nom, chaque VM attendant le signal de vie de la précédente), un point de contrôle pour tout le lab, et le retour à ce point en un clic ;
  - emporter un lab sur un autre PC : ses VM, leur base et son réseau dans un dossier, que HV-LAB Relink importe ;
  - VM désignées par leur GUID Hyper-V, donc deux VM de même nom ne sont jamais confondues ; une seule action à la fois par VM.
- **Page Labs** : composez un lab entier dans un formulaire (commutateur, NAT, domaine, VM avec leur image de base, taille, IP fixe et jonction au domaine) ; HV-LAB génère le blueprint JSON, montre le plan, puis déploie seulement ce qui manque et regroupe les VM. Une VM cochée contrôleur de domaine est créée en premier et promue (AD DS et DNS) avant que ses membres rejoignent le domaine. Chaque VM peut exécuter vos commandes (IIS, unités d'organisation, utilisateurs…), **Démarrer et vérifier** dit si chaque VM est prête (installation, adresse, domaine, SSH), et un déploiement peut être annulé. Des VM existantes s'exportent en blueprint.
- **Quick VM** : tailles prédéfinies, disque vierge ou différentiel, Gen 1/2, Secure Boot, PXE, création en série (`PREFIXE-01…nn`).
- **Créer une VM** : disque différentiel issu d'une image de base, avec `unattend.xml` injecté :
  - nom d'ordinateur, mot de passe administrateur (obligatoire) et ouverture de session automatique optionnelle ;
  - langue, fuseau horaire et clé KMS suggérée selon l'OS, ou votre propre clé (builds Insider) ajoutée dans les paramètres ;
  - IP fixe (sur une adresse MAC fixe) et jonction à un domaine Active Directory pendant l'installation ;
  - préchargement du cache CBS et désactivation de Windows Update en option ;
  - aperçu en direct du fichier de réponse, avec le mot de passe masqué ;
  - le fichier de réponse est supprimé de la VM à la première ouverture de session ;
  - la date de création, le compte, son mot de passe et l'IP sont écrits dans les notes Hyper-V de la VM ;
  - réglages de labo (aucun point de contrôle automatique, arrêt avec l'hôte, Interface de services d'invité activée), un nom déjà utilisé est refusé, et une création échouée ou annulée est nettoyée.
- **Images de base** : construction de `BASE_*.vhdx` à partir d'un WIM ou ESD, avec choix automatique de l'édition :
  - la construction se fait dans un fichier temporaire, donc une image existante n'est jamais laissée à moitié construite ;
  - remplacer une image existante demande une confirmation ;
  - la progression s'affiche en direct et la construction peut être annulée ;
  - chaque base affiche les VM construites dessus, et une base encore utilisée ne peut pas être supprimée.
- **Importer un fichier VHDX** comme base : un Windows généralisé ou un disque Linux, lu d'abord (génération, version de Windows, état sysprep), puis copié ; l'original n'est jamais modifié.
- **Bases Linux** : une VM Linux préparée (cloud-init) devient une base, et chaque clone reçoit au premier démarrage son nom d'hôte, son utilisateur, son mot de passe et son IP fixe, puis exécute les commandes que vous lui donnez (`runcmd`).
- **Commutateurs & NAT** :
  - une vue **topologie** : chaque commutateur avec sa sortie (carte, NAT, partage de connexion, hôte, isolé) et ses VM avec état, IP et VLAN ;
  - commutateurs externes, internes et privés avec VLAN, et changement de type sur place avec retour arrière ;
  - réseaux NAT avec passerelle IPv4, et NAT avec DHCP via le partage de connexion Windows ;
  - redirection de ports : une adresse de ce PC et un port mènent à un service d'une VM (TCP) ;
  - VLAN access ou trunk par VM, protection DHCP, protection routeur et usurpation d'adresse MAC ;
  - cartes réseau de l'hôte sur un commutateur, une par VLAN (`Add-VMNetworkAdapter -ManagementOS`), avec leur VLAN, leur IPv4 et leur DHCP ; la liste des commutateurs affiche tous les VLAN de l'hôte.
- **Interface Fluent** :
  - fond Mica, thème clair/sombre et volet de navigation adaptatif ;
  - la taille et la position de la fenêtre sont mémorisées ;
  - états vides et bandeaux d'erreur ;
  - noms accessibles sur les boutons, Ctrl+F pour rechercher, F5 pour actualiser, Suppr pour supprimer la sélection.
- **Interface français / anglais**, changement de langue instantané.
- **HV-LAB Relink** (sa propre fenêtre dans le menu Démarrer, installée avec l'application ; `HVLab-Relink-Cli.exe` pour les scripts) : importe dans Hyper-V les VM d'un dossier récupéré, après avoir relié leurs disques différentiels aux bases là où elles sont maintenant (une base du même nom construite séparément est écartée), ou répare les VM enregistrées dont la base a changé de dossier. Rien n'est modifié avant **Appliquer**.
- **Mises à jour** : au démarrage, une release GitHub plus récente est proposée dans une fenêtre ; la mise à jour est téléchargée, son empreinte SHA-256 vérifiée, puis installée, et l'application redémarre (Paramètres > Mises à jour pour rechercher tout de suite ou désactiver).

Toutes les opérations longues sont annulables. Les saisies sont validées avant d'atteindre PowerShell, et aucun script n'est écrit dans `%TEMP%`.

Sécurité dans un labo :
- le mot de passe des notes de la VM peut rester chiffré avec DPAPI (Paramètres > Sécurité, désactivé par défaut) ;
- un mot de passe copié est exclu de l'historique du presse-papiers et effacé au bout de 30 s ;
- le disque cloud-init d'un clone Linux contient une empreinte SHA-512 du mot de passe, pas le mot de passe ;
- SSH et Bureau à distance démarrent avec l'utilisateur connecté, pas en administrateur ;
- seuls les administrateurs peuvent écrire dans le dossier des images de base ;
- de même pour les paramètres et journaux, dans `%ProgramData%\HV-LAB` : un programme lancé sans élévation ne peut pas changer ce que lit l'application élevée.

---

## Installation

**Prérequis** : Windows 10/11 Pro, Entreprise ou Éducation, ou Windows Server, avec Hyper-V. L'application s'exécute en administrateur. Rien d'autre à installer : la version publiée est autonome (.NET 10 et Windows App SDK inclus).

1. Téléchargez `HV-LAB-X.Y.Z-win-x64.zip` depuis la [dernière release](https://github.com/JM2K69/HV-LAB/releases/latest) et extrayez-le.
2. Dans un PowerShell **administrateur**, depuis le dossier extrait :
   ```powershell
   Unblock-File .\Install.ps1
   .\Install.ps1                 # options : -DesktopShortcut  -EnableHyperV
   ```
   L'application est copiée dans `C:\Program Files\HV-LAB`, avec un raccourci dans le menu Démarrer, et apparaît dans Paramètres > Applications. Une mise à jour est préparée dans `HV-LAB.new`, puis échangée : une copie qui échoue laisse la version installée intacte. À partir de la 2.4, l'application installée propose elle-même les nouvelles releases.
3. Pour désinstaller, passez par Paramètres > Applications, ou :
   ```powershell
   & "C:\Program Files\HV-LAB\Install.ps1" -Uninstall
   ```
   Les paramètres et journaux de `%ProgramData%\HV-LAB` sont conservés.

---

## Compiler les sources

Nécessite le **SDK .NET 10**. Visual Studio n'est pas nécessaire.

```powershell
git clone https://github.com/JM2K69/HV-LAB.git
cd HV-LAB

dotnet test HVLab.Core.Tests                                   # tests unitaires
dotnet build HVLab\HVLab.csproj -c Debug -p:Platform=x64       # build de débogage
dotnet publish HVLab\HVLab.csproj -p:PublishProfile=HVLab-Release   # -> HVLab\publish
.\Install.ps1                                                  # en admin : installe HVLab\publish
```

> Dans `HVLab\`, un `dotnet build` sans argument prend la solution `HVLab.slnx`. Avec `-p:Platform=x64`, indiquez explicitement `HVLab.csproj`.

### Publier une release

La version a une source unique : `VersionPrefix` dans `Directory.Build.props`. Les versions d'assembly, de fichier et du manifeste, ainsi que celle affichée dans l'app, en découlent.

1. Modifiez `VersionPrefix`, commitez et poussez.
2. Poussez un tag correspondant :
   ```powershell
   git tag -a v2.6.0 -m "HV-LAB Manager 2.6.0"
   git push origin v2.6.0
   ```
   Un tag du type `v2.6.0-beta.1` publie une pré-version.

Le [workflow Release](.github/workflows/release.yml) se charge ensuite de :
- lancer les tests ;
- publier la version autonome ;
- créer la release GitHub avec `HV-LAB-X.Y.Z-win-x64.zip` et son SHA256.

Il refuse un tag qui ne correspond pas à `VersionPrefix`. Lancé à la main (Actions > Release > Run workflow), il produit seulement le zip en artefact.

---

## Structure du projet

```
HV-LAB/
├── HVLab/                      Application WinUI 3 (vues, fenêtre, services UI)
│   ├── Views/                  Tableau de bord, VM, Quick VM, Créer une VM, images de base, commutateurs & NAT, paramètres
│   ├── Services/               DialogService, ThemeService, LocalizationHelper (côté UI)
│   ├── Helpers/                WindowPlacement (DPI, taille minimale, restauration), AppInfo, A11y, sélecteur de dossier
│   ├── Converters/
│   ├── App.xaml(.cs)           Conteneur DI, démarrage, journalisation des exceptions
│   └── MainWindow.xaml(.cs)    Barre de titre, navigation, bandeau d'état Hyper-V
├── HVLab.Core/                 Code indépendant de l'UI (testé unitairement)
│   ├── Models/                 VirtualMachine, VirtualSwitch, BaseVhdx, NatNetwork, LabCatalog…
│   ├── Services/               PowerShellRunner, HyperVService, VhdxService, NatService,
│   │                           AnswerFileGenerator, InputValidator, LocalizationService (FR/EN)…
│   └── ViewModels/             Un par page + bases communes (PageViewModelBase, VmCreationViewModelBase)
├── HVLab.Relink/               HVLab-Relink.exe : fenêtre d'import de VM récupérées, liens vers les bases
├── HVLab.Relink.Cli/           HVLab-Relink-Cli.exe : la même chose en ligne de commande
├── HVLab.Core.Tests/           Tests xUnit
├── Install.ps1                 Installation / désinstallation (Program Files + raccourcis)
├── Directory.Build.props       Version de l'application
└── .github/workflows/          Workflow de release
```

**Architecture** :
- **MVVM** avec CommunityToolkit.Mvvm (`[ObservableProperty]`, `[RelayCommand]`).
- **Injection de dépendances** avec Microsoft.Extensions.DependencyInjection : `IHyperVService` (fait de `IHostService`, `IVmService`, `IGuestService` et `INetworkService`, une seule instance), `IVhdxService`, `INatService`, `IPowerShellRunner`, `IDialogService` et `IThemeService`.
- **Accès à Hyper-V** :
  - WMI (`System.Management`) pour le travail rapide et fréquent : liste des VM, alimentation, liste des points de contrôle, commutateurs, NAT, aperçu de l'écran, saisie du mot de passe ;
  - Windows PowerShell 5.1 pour les opérations lourdes et rares (création, disques, paramètres, images de base) ;
  - les scripts tournent dans un pool de 3 `powershell.exe` maximum gardés ouverts (module Hyper-V importé une seule fois), via l'entrée standard, avec annulation et délais ;
  - les erreurs sont traduites dans la langue de l'interface ;
  - toutes les valeurs sont échappées par un seul helper (`PowerShellRunner.Esc`).

---

## Résolution de problèmes

| Symptôme | À vérifier |
|---|---|
| Bandeau rouge « Hyper-V indisponible » | Activez Hyper-V (`Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V -All`, ou `.\Install.ps1 -EnableHyperV`), puis redémarrez. Si le service `vmms` est arrêté, utilisez le bouton **Démarrer le service** du bandeau. |
| Bandeau d'erreur sur une page | Le message est l'erreur renvoyée par PowerShell ou Hyper-V (ex. : nom de commutateur déjà utilisé, fichier verrouillé par une VM démarrée). |
| L'application ne démarre pas | Consultez `%ProgramData%\HV-LAB\logs` et le journal Windows *Application*. Réinstallez avec `Install.ps1`. |
| « Accès refusé » | L'application doit tourner en administrateur (elle demande l'élévation au démarrage). |

---

## Auteur & support

- **Auteur** : [JM2K69](https://github.com/JM2K69)
- **Issues** : [GitHub Issues](https://github.com/JM2K69/HV-LAB/issues)

## Licence

HV-LAB Manager est distribué sous [licence MIT](LICENSE). © 2026 JM2K69
