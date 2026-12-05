# DicomScan — structure des fichiers DICOM (OCT, rétinographies)

Lit un dossier de fichiers **DICOM** exportés par l'appareil (Topcon Maestro2, IMAGEnet…) en **lecture seule** et
décrit **uniquement leur structure** : type d'objet (coupes OCT, photo, rapport PDF, mesures), appareil et version,
œil, nombre d'images, champs présents, nom des mesures disponibles, données propres au fabricant.

**Aucune donnée patient dans le rapport** : ni nom, ni identifiant, ni date, ni valeur de mesure. Les titres libres
(série, document) sont nettoyés : mots du nom ou de l'identifiant du patient remplacés par `***`, nombres par `#`.
Le rapport `structure-dicom-….txt` peut donc être transmis ; le relire avant, par précaution.

Il sert à savoir **comment EyeChat pourra lire les mesures** (épaisseur maculaire, RNFL, C/D…) :

| Le rapport montre | Ce que ça veut dire |
|---|---|
| `Mesures structurées` avec des noms de mesures | Le mieux : les chiffres sont lisibles directement |
| `PDF : texte présent` et des `Libellés lisibles` | Les chiffres pourront être lus dans le rapport PDF encapsulé |
| `PDF : texte présent`, aucun libellé en clair | PDF à police codée : lecture plus difficile |
| Seulement des images et des `Données privées` | Mesures dans un format propre au fabricant : à étudier |

## Exporter quelques examens

Dans Maestro2 / IMAGEnet : **Export → DICOM** (selon la version : « DICOM output », « Export DICOM »). Exporter un ou
deux examens **macula** et **papille** dans un dossier vide. Ne pas lancer l'outil sur le dossier de stockage de l'appareil.

## Compiler

```bash
dotnet publish tools/DicomScan/DicomScan.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish/DicomScan
```

## Lancer

Double-cliquer sur `DicomScan.exe`, glisser le dossier d’export **ou un ou plusieurs fichiers `.dcm`** dans la fenêtre, Entrée.
Les noms de fichiers (qui contiennent souvent le nom du patient) ne sont jamais écrits dans le rapport. Ou :

```bash
DicomScan.exe "D:\Export DICOM" --sortie structure.txt
```

## Tests

```bash
dotnet run --project tests/DicomScan.Tests
```
