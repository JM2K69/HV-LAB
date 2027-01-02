# Blueprints de lab

Un blueprint décrit un lab entier : son commutateur, son réseau NAT, son domaine et ses VM. Vous le composez dans la page **Labs** avec un formulaire, sans écrire de JSON : HV-LAB génère le fichier, puis déploie le lab d'un coup.

Ouvrez la page **Labs** dans le menu de gauche, ou avec le bouton **Labs** de la page **Machines Virtuelles**. Les blueprints sont rangés dans `<dossier des VM>\Blueprints` ; **Ouvrir le dossier** l'affiche dans l'Explorateur, et **Importer** y ajoute un blueprint gardé ailleurs (voir [Importer un blueprint](#importer-un-blueprint)).

## Composer un lab

1. Cliquez sur **Nouveau lab** et choisissez un modèle, rempli avec les images de base les plus récentes de l'hôte :
    - **AD : contrôleur et serveur membre** : `DC01`, promu contrôleur du domaine `lab.local`, et `SRV01`, qui le rejoint ;
    - **AD, serveur membre et serveur web Linux** : les mêmes, plus `WEB01` sur une base Linux.
2. Carte **Lab** : nom du lab (il devient le nom du groupe Hyper-V), mot de passe, langue et fuseau horaire.
3. Carte **Réseau** : le commutateur, à choisir dans la liste ou à saisir (un nom inconnu est créé en commutateur interne), et le NAT créé avec lui, avec sa passerelle et son préfixe.
4. Carte **Domaine Active Directory** : **Utiliser un domaine** affiche le **nom DNS du domaine** (libre, `lab.local` par défaut), le compte autorisé à joindre et l'unité d'organisation. Cocher **Contrôleur** sur une VM active cette carte. Le texte sous la carte dit ce qui se passera :
    - **Nouveau domaine** quand une VM est **Contrôleur** : elle le crée au déploiement, puis les VM cochées **Membre** le rejoignent ;
    - **Domaine existant** sinon : les VM cochées **Membre** rejoignent un domaine qui existe déjà, qu'elles trouvent par leur DNS.

    Le nom NetBIOS est la première partie du nom DNS, en majuscules.
5. Carte **Machines virtuelles**, une ligne par VM :
    - **Nom** et **Image de base**, choisie parmi les images de l'hôte ; `*` remplace n'importe quoi et la version la plus récente est prise ;
    - **RAM (Mo)**, **vCPU**, **IP fixe** et **DNS** ;
    - **Contrôleur** et **Membre** pour une VM Windows, **Utilisateur** pour une VM Linux ;
    - **Étiquettes**, séparées par des virgules, écrites dans les notes de la VM ;
    - pour une VM Linux, les **commandes au premier démarrage**, un script `sh` gardé tel que vous l'écrivez ;
    - pour une VM Windows, les **commandes après l'installation**, un script PowerShell (voir [Commandes Windows](#commandes-windows)) ;
    - les flèches changent l'ordre de création, la corbeille retire la VM ;
    - **Ajouter une VM** ajoute une ligne.
6. Cliquez sur **Enregistrer**. Un lab non enregistré est signalé par **Modifications non enregistrées**, et HV-LAB demande avant de les abandonner.

Le panneau **JSON généré** montre en direct le fichier que le formulaire produit, mot de passe masqué. **Ouvrir le JSON** l'ouvre dans le Bloc-notes, si vous préférez le texte.

Un brouillon peut être enregistré sans mot de passe ; seul le déploiement l'exige.

## Vérifier et déployer

**Vérifier le plan** compare le lab à l'hôte :

- **sera créé** : la ligne n'existe pas encore ;
- **existe déjà** : elle reste inchangée ; pour une VM, elle est déjà dans le groupe Hyper-V du lab ;
- **nom déjà pris** : une VM de ce nom existe sur l'hôte, mais en dehors du lab (sans groupe, ou dans le groupe d'un autre lab) ;
- **à vérifier** : rien ne bloque, mais le lab risque de ne pas marcher comme prévu, par exemple un commutateur qui existe déjà sans réseau NAT ; la confirmation rappelle ces points ;
- **impossible** : par exemple quand aucune image de base ne correspond, quand deux VM auraient le même nom d'ordinateur (15 caractères au plus), quand la passerelle du lab est déjà utilisée par un autre commutateur de l'hôte, ou quand le disque d'une VM supprimée est resté dans le dossier des VM (`<dossier des VM>\<nom>\Virtual Hard Disks\<nom>.vhdx`).

**Déployer** enregistre le lab, affiche le plan, puis demande confirmation. HV-LAB crée seulement ce qui manque : le commutateur et son NAT, le [contrôleur de domaine](#le-controleur-de-domaine) s'il y en a un, puis les autres VM dans l'ordre des lignes. Il place ensuite les VM dans un groupe Hyper-V nommé d'après le lab.

Quand une ligne est **impossible**, rien n'est déployé : le bandeau d'erreur nomme chaque VM en cause et la raison. Déployer à nouveau le même lab crée seulement ce qui manque, par exemple une VM que vous avez supprimée. Si un déploiement s'arrête en cours de route, les VM déjà créées sont placées dans le groupe du lab : le déploiement suivant les reconnaît.

Pendant le déploiement, un bandeau montre l'étape en cours, et la dernière réponse de la VM attendue. Tant que Windows s'installe, la VM n'accepte pas la connexion, et le bandeau le dit ; si cela dure plus de 10 minutes, vérifiez le mot de passe. **Annuler** arrête le déploiement dès que l'étape en cours est terminée ; l'installation et la promotion du contrôleur de domaine ne sont jamais coupées au milieu. Les VM déjà créées restent dans le lab : déployez à nouveau pour continuer, ou supprimez-les.

### Une VM du même nom existe déjà

Quand une ligne est **nom déjà pris**, **Déployer** le signale avant de rien créer. HV-LAB ne recrée pas une VM qui existe : il la reprendrait telle quelle, avec son système, son mot de passe et son réseau. Si c'est une autre machine, la promotion du contrôleur ou la jonction au domaine échoue ensuite.

- **Annuler** (le choix par défaut) : rien n'est créé, et le bandeau d'erreur rappelle les VM en cause. Renommez la VM dans le lab, ou renommez ou supprimez la VM existante, puis déployez à nouveau.
- **Reprendre ces VM** : quand c'est bien la même machine, par exemple un lab déployé avant que HV-LAB ne range ses VM dans un groupe. Les VM reprises rejoignent le groupe du lab.

!!! note "Les VM ne sont pas démarrées"
    Seuls le contrôleur de domaine et les VM Windows qui ont des commandes restent démarrés après le déploiement. Utilisez ensuite **Démarrer et vérifier**, ou **Démarrer en séquence** dans la page **Machines Virtuelles** (voir [Plusieurs VM à la fois](virtual-machines.md#plusieurs-vm-a-la-fois)).

## Démarrer et vérifier

La carte **État du lab** dit si le lab est utilisable. **Démarrer et vérifier** démarre ses VM, le contrôleur de domaine d'abord, puis affiche une ligne par VM :

| VM | Ce qui est vérifié |
|---|---|
| Windows | L'installation est terminée, et la VM a l'adresse IP du blueprint |
| Contrôleur de domaine | En plus : l'annuaire répond, et le partage SYSVOL est actif (sans lui, pas de stratégies de groupe) |
| Membre du domaine | En plus : la VM a rejoint le domaine, et la relation d'approbation fonctionne |
| Linux | Le signal de vie, et SSH qui répond depuis ce PC |

Une VM qui vient d'être créée finit d'abord son installation : comptez jusqu'à 15 minutes. La vérification des VM Windows passe par [PowerShell Direct](virtual-machines.md#automatisation-invites-windows), avec le compte de leurs notes ou le mot de passe du lab : elle fonctionne même quand le réseau de la VM est en cause. **Annuler** arrête la vérification ; les VM démarrées restent allumées.

## Exporter des VM en blueprint

**Exporter en blueprint** se trouve à deux endroits de la page **Machines Virtuelles** :

- dans la barre qui s'affiche quand plusieurs VM sont sélectionnées : il exporte la sélection ;
- dans le menu **⋯** d'une ligne, ou son menu du clic droit : il exporte cette VM, ou les VM sélectionnées quand la ligne fait partie d'une sélection multiple.

HV-LAB écrit `<dossier des VM>\Blueprints\<nom>.json`, nommé d'après le groupe des VM, sinon d'après le début commun de leurs noms ; un fichier existant n'est jamais écrasé (`<nom>-2.json`…). La page **Labs** s'ouvre ensuite sur ce lab : son commutateur, son NAT et, pour chaque VM, son image de base, sa mémoire, ses processeurs, son IP fixe et ses étiquettes. Renseignez le mot de passe avant de le déployer.

## Emporter un lab

**Emporter sur un autre PC…** copie un lab entier dans un dossier, à importer sur un autre PC avec la page [Importer des VM](relink.md#un-lab-emporte). Un blueprint ne fait que décrire le lab, et le recrée de zéro ; ici, les VM partent telles qu'elles sont, avec leurs points de contrôle.

1. Éteignez les VM du lab (**Arrêter**). Une VM en pause ou enregistrée est refusée.
2. Page **Machines Virtuelles** : sélectionnez-les, puis menu **⋯** de la barre de sélection **> Emporter sur un autre PC…**, et choisissez où copier : un disque externe ou un partage réseau. Un disque FAT32, limité à 4 Go par fichier, est refusé.
3. Vérifiez la taille, puis **Copier**. Un bandeau montre la progression, et **Annuler** supprime le dossier commencé. Les VM ne peuvent pas démarrer pendant la copie, et le lab reste en place sur ce PC.

| Dans le dossier `<nom du lab>` | Contenu |
|---|---|
| Un dossier par VM | Sa configuration, ses disques et ses points de contrôle |
| `Bases` | Chaque image de base, copiée une seule fois |
| `hvlab-lab.json` | La description du réseau : commutateurs, NAT et [redirections de ports](networking.md#redirection-de-ports-vers-une-vm) |

!!! warning "Le dossier contient les mots de passe"
    Les notes des VM partent avec elles, mots de passe compris : gardez le dossier comme le lab lui-même. Des mots de passe chiffrés avec DPAPI (**Paramètres > Sécurité**) ne sont pas lisibles sur un autre PC.

La confirmation signale ce qui ne suivra pas :

- un **commutateur externe** dépend d'une carte réseau de ce PC : il n'est pas recréé sur l'autre ;
- une VM avec un **TPM virtuel** ne démarre pas sur l'autre PC sans les certificats de celui-ci ;
- une **redirection de port** vers une VM hors d'un NAT du lab, ou limitée à une adresse de ce PC, n'est pas recréée. Celles d'une autre VM du même NAT, qui n'est pas emportée, restent ici sans avertissement.

## Importer un blueprint

**Importer**, en haut de la page **Labs** ou sur la page vide, ajoute à la liste un blueprint gardé ailleurs : un fichier reçu d'un collègue, exporté depuis un autre hôte ou rangé sur un partage.

1. Cliquez sur **Importer** et choisissez le fichier `.json`.
2. HV-LAB le lit et le vérifie comme un blueprint enregistré. Un fichier qui n'est pas du JSON, ou qui décrit un lab incomplet (sans VM, IP invalide…), est refusé : le bandeau d'erreur donne la raison, et rien n'est copié.
3. Le fichier est copié tel quel, commentaires compris, dans `<dossier des VM>\Blueprints\<nom du lab>.json`. L'original reste où il était. Le lab s'ouvre dans l'éditeur.

Quand un blueprint de la liste décrit déjà un lab du même nom, HV-LAB demande quoi faire :

- **Garder les deux** (le choix par défaut) : l'import reçoit un autre nom de fichier (`<nom>-2.json`…) ;
- **Remplacer** : l'import écrase le blueprint existant ;
- **Annuler** : rien ne change.

Un fichier importé peut avoir un mot de passe vide, comme un export : renseignez-le avant de déployer. Cliquez ensuite sur **Vérifier le plan** : les images de base et les VM de cet hôte ne sont pas forcément celles de l'auteur du fichier.

## Format du fichier

Les commentaires (`//`) et les virgules finales sont acceptés.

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

### Le lab

| Champ | Contenu | Par défaut |
|---|---|---|
| `name` | Nom du lab, et de son groupe Hyper-V | Obligatoire |
| `switch` | Commutateur de toutes les VM : utilisé s'il existe, sinon créé en commutateur interne | Obligatoire |
| `nat` | `gateway` et `prefixLength` : réseau NAT du commutateur. Sa passerelle est aussi celle des IP fixes. | Aucun |
| `password` | Mot de passe du compte des VM Windows (`Administrator`, ou `Admins` sous Windows 10/11), mot de passe de l'utilisateur des VM Linux, et mot de passe du compte qui joint le domaine | Obligatoire |
| `language` | Langue et clavier des VM | `fr-FR` |
| `timeZone` | Fuseau horaire des VM | `Romance Standard Time` |
| `domain` | `name`, `user` (le compte autorisé à joindre, `Administrator` par défaut) et `ou` (facultatif) : le domaine que rejoignent les VM qui ont `join` | Aucun |
| `vms` | Les VM, décrites ci-dessous | Obligatoire |

HV-LAB crée le NAT avec le commutateur, ou sur un commutateur interne où l'hôte n'a pas encore d'adresse. Tout autre commutateur est utilisé tel quel : quand son NAT manque, ou que l'hôte y a une autre adresse que `gateway`, le plan l'indique **à vérifier**. Le NAT se crée alors dans [Commutateurs & NAT](networking.md#reseaux-nat).

### Chaque VM

| Champ | Contenu | Par défaut |
|---|---|---|
| `name` | Nom de la VM | Obligatoire |
| `base` | Motif de l'identifiant d'OS de la base, avec `*` : l'image `BASE_*` la plus récente qui correspond est utilisée. Par exemple `"WindowsServer2025*"` ou `"LinuxAlma*"`. | Obligatoire |
| `memoryMB` | Mémoire, en Mo | `2048` |
| `cpu` | Processeurs | `2` |
| `ip` | Adresse IPv4 fixe, dans le sous-réseau de `nat` et différente pour chaque VM. Elle nécessite `nat`. | DHCP |
| `dns` | Serveurs DNS, séparés par des virgules | Le contrôleur de domaine du lab s'il y en a un, sinon les serveurs DNS de l'hôte puis `1.1.1.1` (le NAT de Windows ne répond pas aux requêtes DNS) ; sur un commutateur externe ou privé, la passerelle |
| `domainController` | Windows Server : créé en premier et promu contrôleur du domaine de `domain` (un seul par lab) | `false` |
| `join` | Windows : rejoindre le domaine de `domain` pendant l'installation | `false` |
| `user` | Linux : l'utilisateur sudo | `labadmin` |
| `tags` | [Étiquettes](virtual-machines.md#plusieurs-vm-a-la-fois) de la VM, par exemple `["web", "prod"]` | Aucune |
| `commands` | Linux : [commandes au premier démarrage](linux.md), par exemple `["dnf -y install nginx"]`. Windows : [commandes après l'installation](#commandes-windows), par exemple `["Install-WindowsFeature Web-Server"]`. Chaque élément est une ligne du script. | Aucune |

L'identifiant d'OS est la partie du nom de fichier qui suit `BASE_`, par exemple `WindowsServer2025Standard(DesktopExperience)` ou `LinuxAlmaLinux`. Une VM Windows est créée comme avec [Créer une VM](create-vm.md), une VM Linux comme un [clone Linux](linux.md).

## Le contrôleur de domaine

Cochez **Contrôleur** sur une VM Windows Server en IP fixe (`"domainController": true` dans le fichier). Au déploiement, HV-LAB :

1. crée cette VM avant les autres, quelle que soit sa ligne ;
2. la démarre et attend la fin de l'installation de Windows ;
3. installe AD DS et crée une nouvelle forêt avec son serveur DNS, par [PowerShell Direct](virtual-machines.md#automatisation-invites-windows) ;
4. la redémarre et attend que le domaine réponde ;
5. exécute ses [commandes](#commandes-windows), s'il en a ;
6. crée ensuite les autres VM : celles cochées **Membre** rejoignent le domaine à leur premier démarrage.

Comptez 10 à 15 minutes pour un contrôleur et ses membres. Les autres VM du lab utilisent le contrôleur comme serveur DNS, sauf si leur champ **DNS** est rempli.

| Élément | Valeur |
|---|---|
| Nom NetBIOS | La première partie du domaine en majuscules : `lab.local` donne `LAB` |
| Compte administrateur du domaine | `LAB\Administrator`, avec le mot de passe du lab |
| Mot de passe du mode restauration (DSRM) | Le mot de passe du lab |

Avec un contrôleur, le mot de passe du lab doit respecter la règle de Windows : 8 caractères ou plus, avec 3 de ces 4 types : majuscules, minuscules, chiffres, symboles.

Quand le contrôleur existe déjà, un nouveau déploiement qui crée des membres vérifie d'abord son rôle : il le démarre au besoin, le promeut s'il ne l'est pas encore, puis attend le domaine. Un membre déjà créé sans avoir joint le domaine reste inchangé : supprimez-le d'abord, ou joignez-le à la main.

## Commandes Windows

Les **commandes après l'installation** d'une VM Windows sont un script PowerShell que le déploiement exécute une fois, en administrateur, quand Windows est installé. Par exemple, un serveur web :

```powershell
Install-WindowsFeature Web-Server -IncludeManagementTools
Set-Content C:\inetpub\wwwroot\index.html 'Bonjour'
```

Sur le contrôleur de domaine, elles passent après la promotion et avant la création des membres : c'est là que se créent les unités d'organisation et les utilisateurs, y compris l'unité où les membres sont rangés.

```powershell
New-ADOrganizationalUnit -Name Ventes
$mdp = ConvertTo-SecureString 'Lab#2026' -AsPlainText -Force
New-ADUser -Name alice -Path 'OU=Ventes,DC=lab,DC=local' -AccountPassword $mdp -Enabled $true
```

- Elles passent par [PowerShell Direct](virtual-machines.md#automatisation-invites-windows) : la VM n'a pas besoin de réseau, sauf pour ce que le script télécharge.
- La première erreur arrête le script, et le bandeau d'erreur en donne la raison. Les autres VM du lab continuent ; sur le contrôleur de domaine, elle arrête aussi le déploiement, avant la création des membres.
- Corrigez les commandes puis déployez à nouveau : le plan affiche la ligne **Commandes** de cette VM, et elles repartent du début. Une fois terminées, elles ne sont plus exécutées.
- Un script peut durer jusqu'à une heure. Il ne doit pas redémarrer la VM.
- Toute la sortie reste dans la VM : `C:\ProgramData\HV-LAB\commands.log`. Le script, lui, est effacé.

!!! warning "Enregistrées en clair"
    Les commandes sont écrites en clair dans le blueprint : un mot de passe qu'elles contiennent se lit dans le fichier.
