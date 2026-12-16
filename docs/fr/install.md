# Installation

## Prérequis

- **Windows 10/11** Pro, Entreprise ou Éducation, ou **Windows Server**.
- La fonctionnalité **Hyper-V**, que l'installeur peut activer pour vous.
- Un compte **administrateur**, car l'application demande l'élévation au démarrage.

Rien d'autre à installer : la version publiée est autonome, avec .NET 10 et le Windows App SDK inclus.

## Installer

1. Téléchargez `HV-LAB-X.Y.Z-win-x64.zip` depuis la [dernière release](https://github.com/JM2K69/HV-LAB/releases/latest) et extrayez-le.
2. Ouvrez PowerShell **en administrateur** dans le dossier extrait et lancez :

    ```powershell
    Unblock-File .\Install.ps1
    .\Install.ps1
    ```

L'application est copiée dans `C:\Program Files\HV-LAB`, avec un raccourci dans le menu Démarrer, ainsi qu'un pour [HV-LAB Relink](guide/relink.md), qui importe des VM récupérées. HV-LAB apparaît aussi dans **Paramètres > Applications**, avec sa version et son éditeur.

!!! tip "Vérifier le téléchargement"
    Chaque release publie aussi un fichier `.sha256`. Comparez-le avec l'empreinte du zip :

    ```powershell
    (Get-FileHash .\HV-LAB-X.Y.Z-win-x64.zip -Algorithm SHA256).Hash
    ```

    Depuis la version 2.1.0, le zip a aussi une attestation de provenance signée : elle prouve qu'il a été construit par le workflow de ce dépôt, à partir du tag de la version. Avec le [CLI GitHub](https://cli.github.com/) :

    ```powershell
    gh attestation verify .\HV-LAB-X.Y.Z-win-x64.zip --repo JM2K69/HV-LAB
    ```

### Options de l'installeur

| Option | Effet |
|---|---|
| `-DesktopShortcut` | Crée aussi un raccourci sur le Bureau public. |
| `-EnableHyperV` | Active la fonctionnalité Hyper-V si elle est absente. Un redémarrage est nécessaire. |
| `-Destination <dossier>` | Installe ailleurs que dans `C:\Program Files\HV-LAB`. |
| `-Source <dossier>` | Dossier qui contient `HVLab.exe`. Par défaut, le dossier du script, ou `HVLab\publish` depuis les sources. |
| `-SelfSign` | Signe `HVLab.exe` avec un certificat auto-signé `CN=JM2K69` approuvé par **cette machine seulement** : l'invite UAC affiche alors *Éditeur vérifié : JM2K69* au lieu de *Éditeur inconnu*. Le certificat est créé une fois (clé privée non exportable, signature de code uniquement, valable 10 ans) puis réutilisé : les installations suivantes signent l'exe sans l'option. |
| `-Uninstall` | Supprime le dossier d'installation, les raccourcis, l'entrée de **Paramètres > Applications** et le certificat créé par `-SelfSign`. |

!!! note "Pourquoi un certificat auto-signé"
    Windows n'affiche un éditeur que pour un exe signé par un certificat auquel la machine fait confiance. Une autorité de certification publique certifie un nom légal, jamais un pseudonyme, et c'est payant. `-SelfSign` ajoute le certificat aux magasins *Autorités de certification racines de confiance* et *Éditeurs approuvés* de l'ordinateur : sur une autre machine, le zip de la release affiche toujours *Éditeur inconnu*.

## Premier démarrage

Au démarrage, l'application :

1. demande l'élévation via l'UAC ;
2. vérifie le module Hyper-V et le service `vmms`.

Si Hyper-V n'est pas disponible, un bandeau rouge en donne la raison. Si le service est seulement arrêté, le bandeau propose un bouton **Démarrer le service**.

Choisissez ensuite vos dossiers dans les [Paramètres](guide/settings.md) :

- le dossier des images de base, `C:\HV-LAB\BaseImages` par défaut ;
- le dossier des VM, `C:\HV-LAB\VMs` par défaut.

## Mettre à jour

Depuis la version 2.4, HV-LAB recherche lui-même une nouvelle version au démarrage. Quand une release plus récente est publiée sur GitHub, une fenêtre la propose :

- **Mettre à jour** télécharge le zip de la release, vérifie son empreinte SHA-256, puis demande une dernière confirmation. HV-LAB se ferme, s'installe et redémarre. Les VM en cours d'exécution continuent de tourner ;
- **Ignorer cette version** ne la propose plus au démarrage ;
- **Plus tard** la propose de nouveau au prochain lancement.

Le téléchargement s'affiche dans un bandeau en haut de la fenêtre, avec un bouton **Annuler**. Vous pouvez aussi lancer la recherche, ou la désactiver, dans [Paramètres > Mises à jour](guide/settings.md#mises-a-jour).

Pour mettre à jour à la main, téléchargez la nouvelle release et lancez son `Install.ps1` de la même façon. La mise à jour automatique fait la même chose :

1. il prépare la nouvelle version dans un dossier à côté, `HV-LAB.new`, sans toucher à la version installée ;
2. il demande à l'application ouverte de se fermer, et l'arrête si elle l'est encore au bout de 10 secondes ;
3. il échange les deux dossiers.

Si la copie échoue, la version installée reste intacte. Vos paramètres sont conservés, car ils sont dans `%ProgramData%\HV-LAB`.

## Désinstaller

Désinstallez HV-LAB depuis **Paramètres > Applications**, comme toute application, ou lancez :

```powershell
& "C:\Program Files\HV-LAB\Install.ps1" -Uninstall
```

Les paramètres et journaux de `%ProgramData%\HV-LAB` sont conservés, ainsi que vos VM et vos images. Le désinstalleur ne supprime jamais d'objet Hyper-V ni de fichier VHDX.
