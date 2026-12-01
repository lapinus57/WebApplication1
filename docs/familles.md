# Familles reconstituées (serveur)

Le serveur EyeChat reconstitue les familles du cabinet à partir de **tout l'historique de l'agenda** (AG_rdv, depuis 2001),
de la **photo de la carte Vitale** (ancienne base AXI_DATABASE, importée une fois) et des **exports « suivi des paiements »**
de CGM e-Vitale (déposés de temps en temps). Le résultat sert à regrouper les rappels SMS et mail d'un même foyer.
Access n'est jamais modifié. Tout est dans `data\families.db` sur le serveur.

## Page « Familles » (administration du serveur)

- **Recalculer maintenant** : relit tout l'agenda (quelques minutes). Les familles en service restent utilisées jusqu'à la fin.
  Un recalcul a lieu aussi **chaque nuit à 3 h** ; autre heure : `"Families": { "NightlyHour": 2 }` dans `appsettings.json`
  (`-1` pour le désactiver).
  Au démarrage du serveur (une minute après), les familles sont aussi recalculées s'il n'y en a pas ou si le serveur a été
  mis à jour depuis le dernier calcul : les nouvelles règles s'appliquent tout de suite, sans attendre la nuit
  (`"Families": { "RebuildAtStartup": false }` pour ne pas le faire).
- **Photo de la carte Vitale** : importer `export-vitale.csv` (même requête DBeaver que pour FamilyScan). Un nouvel import remplace l'ancien.
- **Exports des paiements** : ajouter chaque nouvel export CSV. Le NIR sert seulement à savoir qui est facturé sous la même
  carte : il est transformé en empreinte en mémoire, puis en simple numéro de groupe propre à l'export. **Il n'est jamais
  enregistré.** Un export peut être supprimé.
- **Familles à vérifier** : chaînes (des membres reliés seulement par un autre), plus de 6 personnes, ou lien faible. Pour chacune :
  les membres, la parenté dans un autre foyer, et **pourquoi** ils sont regroupés.
  - **Valider cette famille** : elle n'est plus à vérifier (tant que ses membres ne changent pas).
  - **Retirer du foyer** : la personne sort de cette famille.
  - **Regrouper** deux codes patient : ils seront mis ensemble.
  Les corrections sont gardées et appliquées à chaque calcul (prises en compte au prochain calcul).
- **Famille d'un patient** : saisir son code patient.
- **Questions simples** : pour chaque famille à vérifier, le serveur choisit les liens qui décident (le « pont » qui, s'il est
  faux, coupe la famille en deux ; les liens moyens) et pose la question « A et B vivent-ils ensemble aujourd'hui ? », avec
  leurs coordonnées, ce qui les relie et, pour un pont, les deux morceaux de la famille si la réponse est non.
  **Oui** / **Non** valent tout de suite pour les rappels et à chaque calcul ; **Je ne sais pas** ne change rien et retire la
  question. Une famille dont toutes les questions ont une réponse n'est plus à vérifier.
- **Journal anonymisé** (lien sous les questions) : toutes les questions et réponses, de la page et des postes, avec les
  numéros patients, l'année de dernière venue, toutes les relations de la famille et les colonnes de l'agenda reconnues.
  Aucun nom, téléphone ni adresse : à transmettre pour améliorer le moteur.

Indices pris dans l'agenda : venues communes, RDV pris à la même minute, heure d'arrivée, **heure de passage** en consultation
(colonnes « Passé à », « Heure passage »…), et **remarque** du RDV : une remarque qui cite le prénom d'un autre patient du
jour avec son nom ou un mot de famille (« avec sa fille Léa ») relie les deux.

Options facultatives (`appsettings.json`, section `Families`) : `AgendaTable` (sinon la table des paramètres RDV),
`PatientsTable` (table qui contient la date de naissance, si l'agenda n'en a pas ; sinon `Patients`).

## Onglet SMS et mail (postes)

Avec « Utiliser les familles » coché, le poste demande au serveur la famille des patients du jour :

- **famille sûre** : rappels regroupés, même si les personnes n'ont pas de téléphone en commun ; l'explication du regroupement
  indique « Famille connue du serveur » et les raisons ;
- **famille à vérifier** : une fenêtre montre qui, à quelle heure et pourquoi, et demande « Regrouper » ou « Garder séparés ».
  **La réponse est envoyée au serveur** et gardée : « Regrouper » note ces personnes comme étant ensemble, « Garder séparés »
  comme n'étant pas ensemble. La question n'est plus posée pour ces personnes, sur aucun poste, dès maintenant et après
  chaque recalcul. Si une autre personne de la famille a aussi rendez-vous ce jour-là, la question est reposée pour le groupe.
  Valider la famille entière reste possible sur la page « Familles ».
- le **pourquoi** ne cite que les personnes de la question ; quand elles ne sont reliées que par un autre membre de la
  famille, celui-ci apparaît comme « une autre personne de la famille (absente ce jour) ».

**Journal anonymisé** (Paramètres › Préparation des rappels et familles) : chaque question « Famille à vérifier » est notée
dans `%LocalAppData%\EyeChat\SmsMail\familles-questions.log` avec les **numéros patients au lieu des noms**, les heures, le
pourquoi affiché, tous les membres et toutes les relations de la famille, et la réponse. Aucun nom, téléphone ni mail :
ce fichier peut être transmis pour améliorer les questions.

Si le serveur ne répond pas, l'onglet fonctionne comme avant (la ligne d'état indique « familles du serveur indisponibles »).
Les familles de la base EyeEmail, si elle est utilisée, gardent la priorité.

## Post-it de famille du jour (postes avec StudioV)

Quand StudioV ouvre un dossier, il écrit le numéro du patient et de la consultation dans `C:\Studiov2000\STUDIOV.INI`
(section `[Echange]`). EyeChat lit ce fichier (sans jamais l'écrire) :

- **fiche d'une consultation d'aujourd'hui** (date lue dans le titre des onglets de la fiche : « REFRACTION de Monsieur X ,
  63 Ans - du lundi 13 octobre 2025 » ; la date du titre principal « Fiche PATIENTS - 30/11/2026 - 06:59 » est l'heure du
  moment et n'est pas utilisée ; à défaut, numéro de consultation plus grand que tous ceux vus sur ce poste) : une petite fenêtre
  jaune s'ouvre au-dessus de StudioV, sans lui prendre le clavier, pour saisir les cotations du jour ;
- **fiche d'une autre date** : la fenêtre ne s'ouvre que si la famille a déjà un post-it aujourd'hui ;
- **pas de fiche patient** (titre sans « Fiche PATIENTS », par exemple « [RM] - StudioVision » ; les initiales entre
  crochets sont ignorées) ou StudioV fermé : la fenêtre se cache et ne s'ouvre pas.

Un seul post-it **par famille et par jour**, gardé par le serveur (`data\day-postits.db`) : saisi une fois, il apparaît
dans le dossier de chaque membre de la famille, sur tous les postes, et se met à jour sur les autres postes pendant la
saisie. La croix à côté d'un nom retire la personne de ce post-it (elle aura le sien) : utile si la famille est mal
regroupée ou si elle est séparée dans la journée (la famille du post-it est figée à la première saisie). Texte effacé :
post-it supprimé. Les post-it sont gardés 400 jours (un peu plus d'un an), puis effacés ; réglage `DayPostIt:KeepDays` dans `appsettings.json` (nombre de jours). La base `data\day-postits.db` est dans la sauvegarde quotidienne.
Saisie sur deux postes en même temps : rien n'est écrasé. Le poste qui enregistre en second reçoit le texte de l'autre
et le fusionne ligne par ligne (ses lignes, puis les nouvelles lignes de l'autre poste à la fin), en l'indiquant. Les post-it de StudioV ne sont jamais touchés.

### Une ligne par patient

Chaque patient a sa ligne dans le post-it de la famille (« sous post-it ») :

- **champ 1, le patient ouvert** : nom et prénom préremplis, **cotation** (libre ; raccourcis CS, OR, CV, V3F : un clic
  ajoute, un second retire), **prochain RDV** (libre ; raccourcis
  1, 1,5, 2, 6-1, 4-8-12), case **ok** (RDV fixé), **ordonnance** (libre ; raccourcis LUN, LEN, GOU), puis un **commentaire** libre, affiché sur une deuxième ligne sous
  celle du patient. « 2 » n'est jamais
  suivi de « ok » : ce rendez-vous-là n'est pas fixé. Enregistré pendant la saisie ; deux postes sur deux membres ne se
  gênent pas (chacun n'écrit que sa ligne) ;
- **champ 2, la famille** : les lignes déjà saisies des autres membres, séparées par des étoiles comme sur StudioV
  (« Bernard DUPONT OR 6-1ok GOU »), ceux qui viennent aujourd'hui sans ligne (« À saisir »), puis une note libre.

**RDV fixés ?** : le serveur lit une fois l'agenda à venir pour toute la famille et met « ok » sur chaque ligne dont le
patient a **tous** ses rendez-vous pris (sauf délai « 2 ») : un par délai, donc 2 pour « 6-1 », 3 pour « 4-8-12 » (deux
RDV le même jour comptent pour un). Sinon le statut indique par exemple « 2/3 RDV » avec les dates trouvées ; il n'y a aucune vérification automatique, pour ne pas charger
Access. **Fiche RDV** ouvre ensuite la fiche des rendez-vous de la famille (imprimer ou envoyer par mail).

**Réglage par poste depuis le serveur** : administration → Configuration → Postes → « Post-it du jour » : *Réglé sur le
poste* (par défaut), *Désactivé*, *Saisie* (ligne du patient) ou *Lecture seule* (encaissement). Le poste le reçoit à la
connexion et aussitôt à chaque changement ; ses interrupteurs de Paramètres → Système sont alors grisés (« réglé par le
serveur »).

**Corriger une ligne** : chaque ligne du post-it de la famille a un bouton **Corriger**. Il ouvre la ligne de cette personne
dans le champ du haut (« Correction : Prénom NOM »), modifiable même sur un poste en lecture seule (secrétariat) et sans
ouvrir son dossier ; **Terminer** enregistre et revient au post-it.

**Postes d'encaissement** : Paramètres → Système → « Post-it : saisie de la ligne du patient » sur *Lecture seule*. Le
champ 1 disparaît ; le champ 2 montre toutes les lignes (celle du dossier ouvert en premier), et la fenêtre ne s'ouvre que
si la famille a déjà un post-it aujourd'hui. Le même écran active ou désactive le post-it du jour sur le poste.

**Croix de la fenêtre** : le post-it est enregistré et **réduit dans la barre des tâches** (un clic sur son icône le fait
revenir) ; il revient aussi tout seul au prochain dossier ouvert. Il n'est caché que quand le dossier est fermé dans StudioV.

**Supprimer le post-it** (bas de la fenêtre, après « Êtes-vous sûr ? ») : efface la ligne du jour du patient ouvert et le
retire du post-it de la famille ; les autres membres gardent le leur. Un post-it qui n'a plus personne disparaît.

**+ personne** : propose les patients qui ont rendez-vous aujourd'hui, pour regrouper dans ce post-it des personnes sans
lien de famille (résidents d'un IME ou d'une maison de retraite venus ensemble, accompagnant…). Ceux qui ont déjà un
post-it (consultation déjà ouverte et ligne saisie) sont marqués « a déjà un post-it : regroupé » : ils rejoignent ce
post-it avec leur ligne, et la note libre de leur ancien post-it suit s'il devient vide. Ils ne sont pas ajoutés à la
famille ; la croix ✕ les retire.

Réglages du poste : `DayPostItEnabled` (false pour désactiver), `StudioIniPath` (autre emplacement du fichier).
