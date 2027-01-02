# Importer des VM

La page **Importer des VM** importe dans Hyper-V un dossier de VM récupéré, copié depuis un autre hôte ou restauré d'une sauvegarde, ou un [lab emporté](#un-lab-emporte) depuis un autre PC. Pour les scripts, `HVLab-Relink-Cli.exe` fait la même chose [en ligne de commande](#en-ligne-de-commande).

!!! info "HV-LAB Relink"
    Jusqu'à la version 2.6, l'import était un programme à part, **HV-LAB Relink**. Il est maintenant dans HV-LAB : la mise à jour retire ce programme et son raccourci.

Une VM créée par HV-LAB repose sur un disque différentiel, qui garde le chemin de sa base, par exemple `C:\HV-LAB\BaseImages\BASE_WS2025_10.0.26100_64.vhdx`. Si les bases ne sont pas au même endroit sur le nouvel hôte, la VM ne démarre plus : « la chaîne des disques virtuels est rompue ». HV-LAB :

1. repère les disques dont le parent est introuvable, ou n'est pas le bon : au même endroit et du même nom, mais construit séparément ;
2. retrouve chaque base par son nom de fichier, dans les dossiers des bases, et vérifie son identifiant. Une base du même nom, même construite depuis le même ISO, est écartée. Une base VHDX renommée est retrouvée par son identifiant ;
3. refait le lien avec `Set-VHD -ParentPath`. Hyper-V vérifie à son tour que c'est bien la base d'origine ;
4. importe la VM dans Hyper-V, sur place et avec le même identifiant (`Import-VM`).

## Dans HV-LAB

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
| Bloquée | Une base est introuvable, ou plusieurs fichiers portent son nom : le détail dit lequel, et nomme les fichiers du même nom qui sont d'autres disques. Ajoutez le bon dossier aux dossiers des bases, puis analysez de nouveau. |
| Déjà enregistrée dans Hyper-V | Une VM avec le même identifiant existe : elle n'est pas modifiée. |
| Démarrée | Mode réparation : arrêtez la VM, puis analysez de nouveau. |

Changer de dossier ou de mode efface le résultat : analysez de nouveau avant d'appliquer.

## Un lab emporté

Un dossier créé par [Emporter sur un autre PC…](labs.md#emporter-un-lab) contient tout ce qu'il faut : les VM, leurs bases et la description du réseau.

1. Copiez-le d'abord à son emplacement définitif, sur un disque de ce PC : les VM y restent après l'import.
2. Choisissez-le comme **Dossier récupéré**, puis **Analyser**.
3. Une première fiche, **Réseau du lab**, liste les commutateurs, le NAT et les redirections de ports : **à créer**, **déjà là** ou **à vérifier**. Cochée, elle est traitée avant les VM, qui retrouvent ainsi leur commutateur. La confirmation rappelle les ports que le pare-feu de ce PC ouvrira aux autres PC.
4. **Appliquer** : le réseau est créé, puis les VM sont importées dans leur groupe Hyper-V. Si le commutateur ou le NAT ne peut pas être créé, aucune VM n'est importée : corrigez la cause, puis recommencez. Une redirection impossible, par exemple un port déjà pris sur ce PC, n'empêche rien : elle est signalée, et vous pouvez la refaire avec un autre port dans [Commutateurs & NAT](networking.md#redirection-de-ports-vers-une-vm).

Quand ce PC a déjà, au même endroit, une base ou un disque du même nom, ceux du dossier sont utilisés quand même. Un commutateur externe n'est pas recréé : créez-le dans [Commutateurs & NAT](networking.md) avant l'import, sous le même nom, ou choisissez un autre commutateur pour ces cartes.

## Réparer des VM déjà enregistrées

Si vous avez déplacé le dossier des bases, les VM déjà enregistrées perdent leur base de la même façon. Choisissez **Réparer les VM enregistrées**, indiquez les dossiers des bases, puis **Analyser** : une fiche par VM dont un disque ne trouve plus sa base. Une VM démarrée n'est pas modifiée.

## À l'import

- une carte réseau dont le commutateur manque est reliée au commutateur créé avec le [réseau du lab](#un-lab-emporte), sinon au commutateur choisi, sinon déconnectée ;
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

Relancez la même commande avec `--apply` pour refaire les liens et importer les VM. Avec un [lab emporté](#un-lab-emporte), le réseau du lab est créé d'abord. Pour réparer les VM enregistrées :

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
| 1 | Au moins un lien, une VM ou le réseau du lab n'a pas pu être traité. Le détail est affiché. |
| 2 | Ligne de commande incorrecte, dossier ou commutateur introuvable. |
| 3 | Le PowerShell n'est pas lancé en administrateur. |
