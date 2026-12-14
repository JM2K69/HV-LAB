# Paramètres

| Paramètre | Par défaut | Rôle |
|---|---|---|
| Images de base VHDX | `C:\HV-LAB\BaseImages` | Dossier contenant les fichiers `BASE_*.vhdx` |
| Machines virtuelles | `C:\HV-LAB\VMs` | Dossier où sont créés les VM et leurs disques différentiels |
| Thème de l'application | Système | **Système** suit le thème de Windows ; **Clair** ou **Sombre** l'impose. |
| Langue de l'interface | Français | Français ou anglais. Le changement est immédiat. |
| Mode session avancée (hôte Hyper-V) | Réglage de l'hôte | Autorise `vmconnect` en session avancée : presse-papiers, son, lecteurs, résolution libre. Lu à l'ouverture de la page, appliqué à l'hôte avec `Set-VMHost -EnableEnhancedSessionMode`. Il n'est pas enregistré dans `settings.json`. |
| Clés produit personnalisées | Aucune | Vos clés pour les bases que le catalogue KMS ne connaît pas, comme les builds Windows Insider. Voir [Clés produit personnalisées](#cles-produit-personnalisees). |
| Protéger le mot de passe dans les notes (DPAPI) | Désactivé | Garde chiffré le mot de passe des nouvelles VM dans leurs notes. Voir [Sécurité](#securite). |
| Rechercher les mises à jour au démarrage | Activé | Propose la nouvelle version publiée sur GitHub. Voir [Mises à jour](#mises-a-jour). |

Les paramètres sont enregistrés dans `%ProgramData%\HV-LAB\settings`, un fichier par compte Windows. Les journaux de l'application sont dans `%ProgramData%\HV-LAB\logs`. Seuls les administrateurs peuvent écrire dans ce dossier : un programme lancé sans élévation ne peut pas changer les dossiers où travaille HV-LAB, qui tourne en administrateur.

Les versions 2.0 et antérieures les gardaient dans `%LocalAppData%\HV-LAB` : au premier démarrage, HV-LAB reprend ces paramètres.

!!! tip "Stockage rapide"
    Placez les deux dossiers sur un SSD : l'image de base est lue par toutes les VM qui en dépendent.

## Clés produit personnalisées

Le catalogue de clés KMS d'HV-LAB ne connaît que les versions publiées de Windows. Une base Windows Insider, comme Windows Server Insider Preview, ne reçoit donc aucune clé. Microsoft publie les clés de ces builds sur leur page de téléchargement : ajoutez-les dans **Clés produit personnalisées**, section **Clés produit**.

| Champ | Rôle |
|---|---|
| Nom | Le nom affiché dans les listes, par exemple `Server Insider Datacenter`. Sans nom, le modèle est affiché. |
| Modèle de l'identifiant | Comparé à l'identifiant de la base, la partie `<identifiant>` de `BASE_<identifiant>_<version>_<Go>.vhdx`. |
| Clé produit | Au format `XXXXX-XXXXX-XXXXX-XXXXX-XXXXX`. |

Le modèle se compare ainsi :

- un mot, comme `Insider`, trouve l'identifiant qui le contient, sans tenir compte des majuscules ;
- un modèle avec `*` ou `?`, comme `WindowsServerInsider*`, doit couvrir tout l'identifiant ;
- si plusieurs modèles correspondent, le plus précis l'emporte : `*Insider*Azure*` passe avant `Insider` pour une base `WindowsServerInsiderDatacenterAzureEdition`.

**Ajouter la clé** l'enregistre aussitôt. Une clé ajoutée avec un modèle déjà présent remplace l'ancienne. Le bouton en forme de corbeille supprime une clé, après confirmation.

Une clé personnalisée passe avant le catalogue KMS :

- à la [création d'une VM](create-vm.md#fichier-de-reponse-unattendxml), elle est proposée pour la base choisie et apparaît en tête de la liste **Clé KMS (GVLK)**, dans le groupe **Clés personnalisées** ;
- au déploiement d'un [lab](labs.md), chaque VM Windows reçoit la clé qui correspond à sa base.

## Sécurité

**Protéger le mot de passe dans les notes (DPAPI)**, dans la section **Sécurité**, est désactivé par défaut. Une fois activé, chaque nouvelle VM garde son mot de passe chiffré avec DPAPI, pour votre compte Windows sur cet hôte. Ses [notes](create-vm.md#notes-de-la-vm) contiennent alors cette ligne à la place du mot de passe :

```text
Mot de passe (DPAPI) : AQAAANCMnd8BFdERjHoAwE…
```

- HV-LAB peut toujours copier le mot de passe et le taper dans la VM.
- Le Gestionnaire Hyper-V et `Get-VM` ne l'affichent plus en clair.
- Un autre compte Windows, ou un autre hôte, ne peut pas le déchiffrer.

Les VM créées avant gardent leurs notes telles quelles.

## Mises à jour

Au démarrage, HV-LAB lit la dernière release de [JM2K69/HV-LAB](https://github.com/JM2K69/HV-LAB/releases) avec l'API GitHub, sans compte. Les préversions ne sont jamais proposées. Si la release est plus récente que la version installée, une fenêtre la propose : voir [Mettre à jour](../install.md#mettre-a-jour).

La section **Mises à jour** contient :

- **Rechercher les mises à jour au démarrage**, activé par défaut, et enregistré aussitôt ;
- **Rechercher une mise à jour**, qui interroge GitHub tout de suite et affiche le résultat. Cette recherche propose aussi une version ignorée au démarrage.

La mise à jour :

1. télécharge le zip de la release dans `%ProgramData%\HV-LAB\updates`, un dossier où seuls les administrateurs peuvent écrire ;
2. compare son empreinte SHA-256 à celle que publie GitHub. Si elles diffèrent, le fichier est supprimé et rien n'est installé ;
3. lance le `Install.ps1` de la release sur le dossier d'installation, puis ferme HV-LAB. L'installeur redémarre HV-LAB à la fin, même s'il a échoué : vous retrouvez alors l'ancienne version.

Le déroulement de l'installation est écrit dans `%ProgramData%\HV-LAB\logs\update.log`. Une copie lancée depuis un dossier de compilation, et non installée par `Install.ps1`, ne se met pas à jour : la fenêtre donne seulement le lien de la release.
