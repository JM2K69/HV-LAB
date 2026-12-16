# Importer des VM récupérées (HVLab-Relink)

HV-LAB n'importe pas de VM dans Hyper-V. Pour un dossier de VM récupéré, copié depuis un autre hôte ou restauré d'une sauvegarde, utilisez **HVLab-Relink**, installé avec HV-LAB :

- la fenêtre **HV-LAB Relink**, dans le menu Démarrer (`C:\Program Files\HV-LAB\HVLab-Relink.exe`) ;
- la même chose en ligne de commande, pour les scripts : `HVLab-Relink-Cli.exe`.

Une VM créée par HV-LAB repose sur un disque différentiel, qui garde le chemin de sa base, par exemple `C:\HV-LAB\BaseImages\BASE_WS2025_10.0.26100_64.vhdx`. Si les bases ne sont pas au même endroit sur le nouvel hôte, la VM ne démarre plus : « la chaîne des disques virtuels est rompue ». HVLab-Relink :

1. repère les disques dont le parent est introuvable ;
2. retrouve chaque base par son nom de fichier, dans les dossiers des bases ;
3. refait le lien avec `Set-VHD -ParentPath`. Hyper-V vérifie que le fichier trouvé est bien la base d'origine, grâce à l'identifiant enregistré dans le disque de la VM. Une autre base du même nom, même construite depuis le même ISO, est refusée ;
4. importe la VM dans Hyper-V, sur place et avec le même identifiant (`Import-VM`).

Comme HV-LAB, il demande les droits administrateur.

## Dans la fenêtre

1. Choisissez **Importer un dossier récupéré**.
2. **Dossier récupéré** : le dossier qui contient les VM (bouton **Parcourir…**). Il est parcouru avec ses sous-dossiers : il peut contenir plusieurs VM. Une configuration de VM est un fichier `.vmcx` dans un dossier `Virtual Machines`.
3. **Dossiers des bases** : le dossier des images de base des [Paramètres](settings.md) est déjà indiqué. **Ajouter…** en ajoute d'autres, séparés par `;`. Le dossier récupéré est fouillé ensuite, au cas où la base a été copiée avec la VM.
4. **Cartes réseau sans commutateur** : le commutateur à donner aux cartes dont le commutateur n'existe pas sur cet hôte, ou **Les déconnecter**.
5. **Analyser** (F5). Rien n'est modifié : une fiche s'affiche pour chaque VM, avec la base manquante, la base trouvée, et ce qui sera changé à l'import (carte réseau, image ISO absente). Une dernière fiche, **Autres disques du dossier**, regroupe les disques qui n'appartiennent à aucune VM.
6. Les fiches prêtes sont cochées. Décochez celles que vous ne voulez pas traiter, puis **Appliquer** et confirmez.

Chaque fiche affiche alors son résultat : **Importée**, le nombre de liens refaits, ou la raison d'un refus d'Hyper-V.

| État d'une fiche | Signification |
|---|---|
| Prête | Les bases sont trouvées : la VM peut être importée. |
| Bloquée | Une base est introuvable, ou plusieurs fichiers portent son nom : le détail dit lequel. Ajoutez le bon dossier aux dossiers des bases, puis analysez de nouveau. |
| Déjà enregistrée dans Hyper-V | Une VM avec le même identifiant existe : elle n'est pas modifiée. |
| Démarrée | Mode réparation : arrêtez la VM, puis analysez de nouveau. |

Changer de dossier ou de mode efface le résultat : analysez de nouveau avant d'appliquer.

## Réparer des VM déjà enregistrées

Si vous avez déplacé le dossier des bases, les VM déjà enregistrées perdent leur base de la même façon. Choisissez **Réparer les VM enregistrées**, indiquez les dossiers des bases, puis **Analyser** : une fiche par VM dont un disque ne trouve plus sa base. Une VM démarrée n'est pas modifiée.

## À l'import

- une carte réseau dont le commutateur manque est reliée au commutateur choisi, ou déconnectée ;
- une image ISO absente est retirée du lecteur DVD ;
- un disque rangé ailleurs dans le dossier récupéré est retrouvé par son nom ;
- un groupe Hyper-V absent de cet hôte, comme le lab HV-LAB de la VM, est recréé avec son identifiant d'origine, et la VM y retourne. Les VM suivantes du même lab le rejoignent. Si un lab du même nom existe déjà sur l'hôte, la VM le rejoint ;
- un point de contrôle pris VM démarrée garde la mémoire de la VM. Si cette mémoire a été enregistrée sur un autre processeur, Hyper-V ne peut pas la reprendre et refuserait l'import : elle est supprimée, ce que la confirmation rappelle. Le point de contrôle et ses disques sont gardés : il se restaure VM arrêtée, comme après une coupure de courant ;
- une VM déjà enregistrée dans Hyper-V, avec le même identifiant, est ignorée ;
- une VM dont un lien ne peut pas être refait n'est pas importée : elle ne démarrerait pas.

Les points de contrôle sont conservés. Les fichiers restent là où ils sont : choisissez l'emplacement du dossier récupéré avant l'import.

## En ligne de commande

`HVLab-Relink-Cli.exe` fait la même chose, dans un **PowerShell administrateur** :

```powershell
& "C:\Program Files\HV-LAB\HVLab-Relink-Cli.exe" import E:\VMs-récupérées
```

Sans `--apply`, rien n'est modifié : le programme affiche ce qu'il ferait pour chaque VM.

```text
VM « SRV-01 » : E:\VMs-récupérées\SRV-01\Virtual Machines\1C99DA8D-….vmcx
  Disque E:\VMs-récupérées\SRV-01\Virtual Hard Disks\SRV-01.vhdx
    parent manquant : C:\HV-LAB\BaseImages\BASE_WS2025_10.0.26100_64.vhdx
    trouvé          : D:\Hyper-V\Bases\BASE_WS2025_10.0.26100_64.vhdx
  Carte réseau : Could not find Ethernet switch 'LAN'.
    elle sera déconnectée (--switch pour la relier à un commutateur).
  -> peut être importée.

Rien n'a été modifié. Relancez avec --apply pour appliquer.
```

Relancez la même commande avec `--apply` pour refaire les liens et importer les VM. Pour réparer les VM enregistrées :

```powershell
& "C:\Program Files\HV-LAB\HVLab-Relink-Cli.exe" repair --bases D:\Hyper-V\Bases
& "C:\Program Files\HV-LAB\HVLab-Relink-Cli.exe" repair --bases D:\Hyper-V\Bases --apply
```

| Option | Rôle |
|---|---|
| `--bases <dossier>` | Dossier où chercher les bases, sous-dossiers compris. Répétable. Par défaut : le dossier des images de base des [Paramètres](settings.md). |
| `--switch <nom>` | `import` : commutateur auquel relier les cartes réseau dont le commutateur n'existe pas sur cet hôte. Sans cette option, ces cartes sont déconnectées. |
| `--vm <nom>` | `repair` : seulement cette VM. Répétable. Par défaut : toutes les VM. |
| `--apply` | Applique les changements. |

| Code de sortie | Signification |
|---|---|
| 0 | Tout est fait, ou il n'y a rien à faire. Sans `--apply`, tout pourra être fait. |
| 1 | Au moins un lien ou une VM n'a pas pu être traité. Le détail est affiché. |
| 2 | Ligne de commande incorrecte, dossier ou commutateur introuvable. |
| 3 | Le PowerShell n'est pas lancé en administrateur. |
