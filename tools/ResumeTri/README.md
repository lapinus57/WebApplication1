# ResumeTri — créer les résumés de tous les patients à partir des consultations

Petit logiciel Windows, à lancer sur le PC qui a une **copie** de la base StudioV et Ollama. Il lit toutes les consultations
**en lecture seule** (Observation, REFRACTION, Ordonnance, TOD, TOG), trie ce qui doit aller dans le résumé, puis crée un fichier chiffré
à importer au cabinet. Rien n'est envoyé sur Internet : Ollama tourne sur ce PC (127.0.0.1).

## Compiler

```
dotnet build tools/ResumeTri/ResumeTri.csproj -c Release -p:Platform=x64
```

Avec Office 32 bits (pilote Access 32 bits), utilisez `-p:Platform=x86`. L'exécutable se trouve dans `tools/ResumeTri/bin/…/ResumeTri.exe`.

## Utilisation

1. **Lire la base.** Choisissez la copie de StudioV (`.mdb`). Si elle est protégée, indiquez aussi le groupe de travail (`.mdw`), l'utilisateur et le mot de passe.
   Toutes les consultations sont lues, ce qui prend quelques minutes.
   Pour apprendre le tri sans attendre, choisissez « Lire : 1 patient sur 20 » : la lecture est bien plus rapide.
   Vos choix sont enregistrés par sorte de ligne et resservent quand vous relisez toute la base. Le fichier pour le cabinet se fait à la fin, depuis « Toute la base ».
2. **Trier.** Les règles d'EyeChat gardent déjà certaines lignes : le tonus, les traitements, les constatations anormales (FO, LAF, Bio, OCT) et les conclusions « => ».
   Le reste est regroupé par **sorte de ligne**, c'est-à-dire le même texte aux chiffres près. Les sortes les plus fréquentes sont en haut.
   - **G** (Garder) ou **J** (Jeter) : la décision vaut pour toutes les consultations qui contiennent cette ligne. Vous pouvez choisir plusieurs lignes à la fois.
   - À droite, la ligne est montrée dans quelques consultations, pour juger dans son contexte.
   - Le filtre « Lignes que les règles retiennent » permet aussi de jeter ce que les règles gardent à tort.
3. **Apprendre par lots** (conseillé avant de laisser Ollama trier seul).
   - 10 consultations sont tirées au hasard. Ollama propose ce qu'il garde, ligne par ligne ; vous cochez ou décochez pour corriger, puis vous validez.
   - Vos corrections sont données en **exemple** à Ollama pour le lot suivant (vos 80 choix les plus récents). Il imite donc de mieux en mieux vos choix. Le modèle lui-même n'est pas modifié.
   - Le **taux d'accord** de chaque lot s'affiche. Quand il reste haut (par exemple 90 % sur plusieurs lots), laissez Ollama trier le reste.
   - Chaque choix vaut pour la même ligne (aux chiffres près) dans toutes les consultations.
4. **Ollama** (facultatif). « Trier avec Ollama les lignes non décidées » envoie les lignes au modèle local (par défaut `qwen2.5:7b`) par paquets de 25, avec vos choix en exemple.
   - Il commence par les lignes les plus fréquentes. Vous pouvez l'arrêter et le reprendre quand vous voulez.
   - **Vos décisions ne sont jamais remplacées.** Relisez ensuite les filtres « Lignes gardées » et « Lignes jetées ».
5. **Aperçu.** Tapez un code patient, puis « Aperçu du résumé » : vous voyez ce qui partira pour ce patient.
6. **Créer le fichier pour le cabinet.** Il est chiffré par un mot de passe de 10 caractères au moins.
   Les lignes encore « à décider » ne partent pas.

## Essai sur un patient

Le bouton « Essai sur un patient (au hasard)… » marche sans avoir lu toute la base : il suffit d'avoir choisi la copie de StudioV.

- **Patient au hasard** choisit de préférence un patient suivi (3 consultations au moins). Vous pouvez aussi taper un code patient.
- **À gauche** : ses consultations telles quelles. Les lignes que le modèle garde sont en vert.
- **À droite** : ce que le modèle garde, date par date, et dans un second onglet ce que gardent les règles et vos choix, pour comparer.
- Le modèle reçoit tout l'historique (lignes datées et numérotées, par morceaux de 150 pour les gros dossiers). Il donne seulement des numéros de lignes : il ne réécrit rien.
- C'est un essai : rien n'est enregistré.

Les modèles qui « réfléchissent » avant de répondre (MedGemma 2, Gemma 4…) sont appelés avec cette réflexion coupée, pour aller vite.

## Au cabinet

Sur le serveur EyeChat, page **Résumés**, section « Résumés préparés avec l'outil ResumeTri » : choisissez le fichier, tapez le mot de passe, puis cliquez sur **Importer les résumés**.

- Chaque consultation retenue rejoint le résumé de son patient, avec une ligne par date (avec les RSE de la même date).
- Une consultation déjà reprise n'est pas reprise une seconde fois. Une ligne supprimée à la main du résumé ne revient pas. On peut donc réimporter un fichier plus complet plus tard.
- StudioV n'est jamais modifié.

## Fichiers sur ce PC

- Vos décisions sont dans `%LOCALAPPDATA%\EyeChat\ResumeTri\decisions.json`. Elles contiennent des bouts de texte de consultations : ce fichier reste sur ce PC.
- Les réglages (chemins, utilisateur, modèle) sont dans `settings.json`. Le mot de passe de la base n'est jamais enregistré.

## Modèle Ollama dédié (facultatif)

Le fichier `Modelfile` crée un modèle « resumetri » à partir de MedGemma 2 E4B, avec des réponses stables (température 0) et assez de place pour vos exemples :

```
ollama create resumetri -f tools\ResumeTri\Modelfile
```

Puis tapez `resumetri` dans le champ « Modèle ». Si `ollama list` donne un autre nom au modèle, mettez ce nom sur la ligne `FROM` du fichier.
Ce fichier ne ré-entraîne pas le modèle : c'est l'apprentissage par lots (vos choix donnés en exemple) qui l'aligne sur vos décisions.
