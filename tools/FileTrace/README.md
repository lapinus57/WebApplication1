# FileTrace : savoir quels fichiers une action modifie

Petit logiciel Windows qui répond à la question : « quand je fais telle action dans StudioVision, quels fichiers changent ? ».
Il **ne modifie aucun fichier** : il les lit seulement.

## Deux façons de voir

### En temps réel (pour ce qui ne reste pas)

Certaines modifications ne restent pas : un fichier écrit puis effacé aussitôt, ou un `.ini` modifié puis remis comme
avant. Une comparaison avant/après ne peut pas les voir. L'onglet **En temps réel** affiche chaque fichier touché
**au moment où il l'est** (heure à la milliseconde). Le fichier est relu aussitôt, et on garde :

- le **contenu de cette version** pour un fichier texte, même s'il est supprimé juste après ;
- les **lignes changées** par rapport à la version précédente vue (photo avant, ou écriture précédente) ;
- pour un `.ini`, les **clés changées** : `~ [Echange] NumPat : 39475 → 39476` ;
- pour une suppression, le **dernier contenu vu** ;
- avec **« Garder une copie de chaque version vue »**, une copie de chaque version, y compris les fichiers binaires
  (PDF, images, fichiers d'échange). Les copies vont dans `%LOCALAPPDATA%\FileTrace\Copies\<date>`
  (bouton **Dossier des copies**). Elles peuvent contenir des données patients : supprimez-les après usage.

Windows envoie souvent plusieurs signaux pour une seule écriture : seules les écritures qui changent vraiment
le contenu sont affichées.

**« Écouter sans photo »** démarre le temps réel tout de suite, sans photo avant. Dans ce cas, la première écriture
d'un fichier montre son contenu complet, et non les lignes changées. **« Arrêter »** garde le résultat.

### Avant / après

1. **Photo avant** : FileTrace note pour chaque fichier sa taille, sa date et une empreinte de son contenu (SHA-256).
   Les petits fichiers texte (`.ini`, `.txt`, `.xml`, `.log`, `.par`…) sont aussi gardés en mémoire.
   Le temps réel démarre en même temps.
2. Vous faites **l'action** dans StudioVision (ouvrir une fiche, imprimer, changer d'utilisateur, lire une carte Vitale…).
3. **Comparer après l'action** : FileTrace reprend une photo, et l'onglet **Avant / après** liste :
   - **Ajouté** / **Supprimé** ;
   - **Modifié** : le contenu a changé ;
   - **Modifié (même taille et date)** : le contenu a changé sans que la date bouge ;
   - **Date seulement** : le fichier a été réécrit à l'identique (case « Masquer » pour ne pas les voir) ;
   - **Attributs** : lecture seule, caché…
   - **Temporaire** : fichier créé puis supprimé pendant l'action.
4. Cliquer sur un fichier affiche le détail en bas.

Après chaque comparaison, la photo après devient la photo avant de l'action suivante : on enchaîne les actions sans
reprendre de photo. La liste « Résultat affiché » permet de revenir aux actions précédentes.
**Exporter le rapport…** enregistre toutes les actions (avant/après et temps réel) dans un `.txt`.

## Réglages

- **Dossiers ou fichiers** : un par ligne, par défaut `C:\Studiov2000`. Les variables Windows sont acceptées
  (`%APPDATA%`, `%TEMP%`, `%USERPROFILE%\Documents`). On peut aussi indiquer un fichier seul (`C:\Windows\win.ini`).
- **Exclure** : motifs séparés par `;`. Par défaut les bases Access (`*.mdb; *.ldb; *.mde; *.mdw`…) et le dossier
  `sauvegarde studiovision`. Un motif sans `\` vise un nom de fichier ou de dossier (`*.tmp`, `Photos`) ; avec `\`,
  un chemin relatif au dossier surveillé (`svprog\Backups\*`) ou complet (`C:\Studiov2000\VNC\*`).
  Les dossiers et exclusions sont figés pendant l'enregistrement : cliquez sur « Arrêter » pour les changer.
- **Relire tout le contenu** : par défaut, un fichier dont la taille et la date n'ont pas changé n'est pas relu
  (photo après beaucoup plus rapide). Cochez la case pour tout relire, et voir aussi les modifications qui ne changent
  ni la taille ni la date.

Les fichiers de plus de 50 Mo ne sont pas lus : ils sont signalés si leur taille ou leur date change.
Les fichiers ouverts par StudioVision sont lus en partage ; un fichier verrouillé est comparé par taille et date.
Les réglages sont gardés dans `%LOCALAPPDATA%\FileTrace\settings.json`.

## Limites

- Le registre Windows n'est pas surveillé : seuls les fichiers le sont.
- Le temps réel peut perdre des événements si des milliers de fichiers changent d'un coup ; le rapport le signale.
  La comparaison avant/après reste complète.
- Un fichier écrit et effacé en quelques millisecondes peut disparaître avant d'avoir été lu : l'événement est
  affiché (« disparu avant d'avoir pu être lu »), mais sans contenu.
- Si deux écritures se suivent de très près, la relecture peut ne voir que la seconde.

## Compilation

Sur le PC Windows, avec le SDK .NET 8 installé : double-cliquer sur **`tools\FileTrace\publier.cmd`**.
Il compile et place **`C:\TOOLS\trace\FileTrace.exe`**. Pour un autre dossier : `publier.cmd D:\Outils\trace`.

L'exe est autonome (il contient .NET) : on peut le copier sur un autre poste sans rien installer.

Pour une simple vérification de compilation :

```bash
dotnet build tools/FileTrace/FileTrace.csproj -c Release
```

Les tests (`tests/FileTrace.Tests`) vérifient la photo, la comparaison, les exclusions, l'affichage des différences et le temps réel (modification remise à l'état d'origine, fichier temporaire lu avant sa suppression).
