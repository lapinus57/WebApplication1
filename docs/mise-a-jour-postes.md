# Mise à jour des postes

Chaque poste annonce sa version au serveur à la connexion. Le serveur garde la liste (`data\client-versions.json`) et
compare : dès qu'un poste a une version plus récente, les postes plus anciens affichent en haut de la fenêtre le bandeau
**« Nouvelle version d'EyeChat »**.

## Dossier des mises à jour (disque réseau)

1. Dans Visual Studio, créez le paquet (Publier → Créer des packages d'application). Vous obtenez un dossier comme
   `Client_0.1.38.0_Test` (avec le `.msixbundle`, `Install.ps1` et le certificat).
2. Copiez ce dossier tel quel dans le dossier partagé, par exemple `\\SERVEUR\Partage\uptEye\Client_0.1.38.0_Test`.
3. Dans l'administration du serveur, page **Postes**, indiquez le chemin réseau complet du dossier `uptEye`
   (un chemin `\\serveur\partage\…` plutôt qu'une lettre de lecteur, qui change d'un poste à l'autre).

Les postes lisent eux-mêmes ce dossier : ils trouvent la version la plus récente (d'après le nom `Client_x.y.z.w_…`),
même si aucun poste ne l'a encore installée. Le bouton **Mettre à jour** ouvre le `.msixbundle` (installeur Windows) ;
s'il n'y en a pas, il ouvre le dossier. Pour un premier poste, ou si le certificat n'est pas encore installé, lancez
plutôt `Install.ps1` du dossier.

La page **Postes** liste chaque poste, son utilisateur, sa version, sa dernière connexion et « à jour » ou
« à mettre à jour ». Un poste qui ne s'est pas connecté depuis 90 jours ne compte plus pour la version la plus récente.

## Configuration complète des postes (.eyechatsetup)

Administration du serveur → **Configuration** : importer le fichier `.eyechatsetup` exporté depuis un poste (Paramètres →
Système → « Générateur de fichiers de configuration » → export complet : utilisateurs, postes et leurs raccourcis
d'examens, examens, salles). Le fichier remplace la configuration du serveur ; les examens et les salles deviennent ceux du
serveur aussitôt, et les nouveaux postes récupèrent la configuration à l'installation. La page résume ce que le serveur
garde (postes et raccourcis, utilisateurs, examens, salles) et permet de l'exporter en `.eyechatsetup` (sauvegarde, avec les
examens et salles actuels). Un fichier invalide ou sans utilisateur ni poste est refusé et la configuration reste inchangée.

**Modifier sur le serveur** (même page, comme le générateur du poste) :

- **Utilisateurs** : ajouter, modifier (renommer compris) ou supprimer ; initiales, groupe Secrétariat, raccourcis d'en-tête
  F5 à F8 pour Réfraction, Lentilles, Pathologies et Orthoptie ;
- **Postes** : ajouter, modifier ou supprimer ; examen de chaque raccourci Maj/Ctrl + F9 à F12, choisi dans la liste des
  examens du serveur (un raccourci vers un examen supprimé est signalé) ;
- **Examens et salles** : page Accueil du serveur ; la configuration reprend toujours ceux du serveur.

Les utilisateurs importés ou ajoutés deviennent des comptes du serveur (État du serveur → Gestion des utilisateurs, liste
des postes), avec les groupes A Tous et Secrétariat ; un compte existant garde son état, sa salle, sa couleur et sa note.
Les réglages du fichier que la page ne montre pas (thème, avatar… d'un utilisateur) sont gardés. Tant qu'il manque un
utilisateur ou un poste, la configuration n'est pas proposée aux nouveaux postes.

### Secrétariat par poste

Dans Configuration → Postes, cochez **« Reçoit les messages du Secrétariat »** sur les postes du secrétariat. Dès qu'un poste
est coché, le Secrétariat suit les postes et non plus les comptes : la personne connectée sur un poste coché reçoit les
messages adressés au Secrétariat, quel que soit son compte (une secrétaire est absente, quelqu'un d'autre se connecte sur
son poste et devient secrétaire). Un compte du groupe Secrétariat connecté sur un autre poste ne les reçoit plus. Le
changement s'applique aussitôt aux postes connectés. Le poste est reconnu par son nom de configuration (« Sec 1 », annoncé
par les postes à jour) ou par le nom Windows de l'ordinateur. Aucun poste coché : comme avant, d'après le groupe
Secrétariat des utilisateurs.

### Raccourcis clavier

Paramètres → Système → « Raccourcis clavier (F5 à F12, Ctrl+E) » sur le poste, ou Configuration → Postes → « Raccourcis
clavier » sur le serveur (*Réglés sur le poste*, *Activés*, *Désactivés* ; le réglage du serveur l'emporte et grise
l'interrupteur du poste). Désactivés, EyeChat n'intercepte plus ces touches : elles gardent leur rôle dans StudioV et les
autres logiciels. Appliqué aussitôt, sans redémarrer.

## Mettre à jour le serveur depuis l'administration

Page **Postes** → « Mettre à jour le serveur » : indiquez le dossier de la nouvelle publication (par exemple `publishserveur`,
chemin complet), **Vérifier** (bonne application, version, date), puis **Mettre à jour maintenant**. Le serveur :

1. sauvegarde l'installation actuelle dans `data\sauvegardes\serveur-AAAAMMJJ-HHMMSS` (les 3 dernières sont gardées) ;
2. s'arrête (service Windows : une tâche planifiée à usage unique, compte SYSTEM, l'arrête et le relance ; serveur lancé
   comme application : un script attend sa fermeture puis le relance) ;
3. copie la publication en **conservant le dossier `data`, `appsettings*.json` et le certificat (`*.pfx`)** ;
4. redémarre ; si la copie échoue, l'ancienne version est remise.

Le serveur est indisponible une à deux minutes ; les postes se reconnectent seuls. Le compte rendu (`data\maj\maj-serveur.log`)
s'affiche sur la page Postes. Le compte du serveur doit pouvoir lire le dossier de publication et écrire dans l'installation.

## Avatars

État du serveur → Gestion des utilisateurs → **Réinitialiser les avatars** : avatar par défaut pour tous les utilisateurs (pas
« A Tous » ni « Secrétariat »), sur le serveur, dans les messages déjà envoyés et dans les réglages de chaque utilisateur. Les
postes connectés l'affichent tout de suite, les autres à leur prochaine connexion.

## Quand les postes voient-ils une nouvelle version ?

- à leur connexion au serveur ;
- dès qu'un poste a installé une version plus récente (les autres sont prévenus) ;
- **dans les 5 minutes** qui suivent le dépôt d'un paquet plus récent dans le dossier des mises à jour, si le compte du
  serveur voit ce dossier ;
- sinon, au plus tard **30 minutes** après le dépôt : chaque poste revérifie lui-même le dossier.

Le bandeau n'est affiché qu'une fois par nouvelle version.
