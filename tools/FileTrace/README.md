# FileTrace : savoir quels fichiers une action modifie

Petit logiciel Windows qui répond à la question : « quand je fais telle action dans StudioVision, quels fichiers changent ? ».
Il **ne modifie aucun fichier** : il les lit seulement.

## Principe

1. **Photo avant** : FileTrace note pour chaque fichier sa taille, sa date et une empreinte de son contenu (SHA-256).
   Les petits fichiers texte (`.ini`, `.txt`, `.xml`, `.log`, `.par`…) sont aussi gardés en mémoire.
2. Vous faites **l'action** dans StudioVision (ouvrir une fiche, imprimer, changer d'utilisateur, lire une carte Vitale…).
3. **Comparer après l'action** : FileTrace reprend une photo et liste :
   - **Ajouté** / **Supprimé** ;
   - **Modifié** : le contenu a changé ;
   - **Modifié (même taille et date)** : le contenu a changé sans que la date bouge ;
   - **Date seulement** : le fichier a été réécrit à l'identique (case « Masquer » pour ne pas les voir) ;
   - **Attributs** : lecture seule, caché…
   - **Temporaire** : fichier créé puis supprimé pendant l'action. Seule la *surveillance en direct* peut le voir.
4. Cliquer sur un fichier texte modifié affiche **les lignes changées** (`-` avant, `+` après) et, pour un `.ini`,
   les clés changées : `~ [Echange] NumPat : 39475 → 39476`.

Après chaque comparaison, la photo après devient la photo avant de l'action suivante : on enchaîne les actions sans
reprendre de photo. La liste « Résultat affiché » permet de revenir aux actions précédentes.
**Exporter le rapport…** enregistre toutes les actions dans un `.txt`.

## Réglages

- **Dossiers ou fichiers** : un par ligne, par défaut `C:\Studiov2000`. Les variables Windows sont acceptées
  (`%APPDATA%`, `%TEMP%`, `%USERPROFILE%\Documents`). On peut aussi indiquer un fichier seul (`C:\Windows\win.ini`).
- **Exclure** : motifs séparés par `;`. Par défaut les bases Access (`*.mdb; *.ldb; *.mde; *.mdw`…) et le dossier
  `sauvegarde studiovision`. Un motif sans `\` vise un nom de fichier ou de dossier (`*.tmp`, `Photos`) ; avec `\`,
  un chemin relatif au dossier surveillé (`svprog\Backups\*`) ou complet (`C:\Studiov2000\VNC\*`).
  Les dossiers et exclusions sont figés à la photo avant : changez-les, puis reprenez une photo avant.
- **Relire tout le contenu** : par défaut, un fichier dont la taille et la date n'ont pas changé n'est pas relu
  (photo après beaucoup plus rapide). Cochez la case pour tout relire, et voir aussi les modifications qui ne changent
  ni la taille ni la date.

Les fichiers de plus de 50 Mo ne sont pas lus : ils sont signalés si leur taille ou leur date change.
Les fichiers ouverts par StudioVision sont lus en partage ; un fichier verrouillé est comparé par taille et date.
Les réglages sont gardés dans `%LOCALAPPDATA%\FileTrace\settings.json`.

## Limites

- Le registre Windows n'est pas surveillé : seuls les fichiers le sont.
- La surveillance en direct peut perdre des événements si des milliers de fichiers changent d'un coup ;
  le rapport le signale. La comparaison avant/après reste complète.
- Un fichier modifié puis remis exactement dans son état d'origine pendant l'action n'apparaît que dans
  l'onglet « Événements vus en direct ».

## Compilation

```bash
dotnet build tools/FileTrace/FileTrace.csproj -c Release
```

Les tests (`tests/FileTrace.Tests`) vérifient la photo, la comparaison, les exclusions et l'affichage des différences.
