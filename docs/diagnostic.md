# Diagnostic et télémétrie

Administration du serveur → **Diagnostic**.

## Vérification du serveur

À chaque affichage de la page, le serveur vérifie (lecture seule) :

| Domaine | Points vérifiés |
|---|---|
| Serveur | mode (service ou application), version, durée de fonctionnement, espace disque |
| Sécurité | clé de poste (`Administration:StationKey`), mot de passe d'application par défaut, expiration du certificat HTTPS |
| Sauvegardes | date de la dernière sauvegarde de chaque base ; rappel de copier `data\sauvegardes` et `data\cles` hors du serveur |
| Agenda Access | lecture de l'agenda du jour (nombre de rendez-vous, durée) |
| Familles | nombre de familles, dernier calcul (échec éventuel) |
| SMS et mail | service OVH et serveur SMTP renseignés |
| Postes | versions à mettre à jour, configuration complète présente |
| Utilisation | erreurs signalées dans les dernières 24 h |

Chaque point est **OK**, **À surveiller** ou **À corriger**, avec ce qu'il faut faire.

## Télémétrie anonyme

Les postes et le serveur notent, pendant l'utilisation :

- **erreurs** : toute erreur journalisée par un poste (`app.log`), erreurs des appels au serveur, échec du calcul des familles,
  aperçu de la fiche qui ne démarre pas ;
- **temps de réponse** : affichage du post-it après l'ouverture d'un dossier, recherche et création de la fiche famille,
  « RDV fixés ? », lectures d'Access (agenda du jour, agenda sur 3 ans), calcul des familles, appels au serveur de plus de 2 s ;
- **décisions automatiques** : pour chaque dossier ouvert dans StudioV, pourquoi le post-it s'est ouvert ou non (date des
  onglets trouvée ou non, nouvelle consultation, dossier déjà ouvert) ;
- **fonctions utilisées** : pages ouvertes, raccourcis F5 à F12, boutons du post-it, démarrage des postes.

**Aucune donnée patient** : pas de nom, téléphone, mail ni numéro ; les textes d'erreur sont nettoyés (mails → `[mail]`,
numéros → `[n°]`, compte Windows → `[compte]`). Les postes envoient leurs événements toutes les minutes ; tout reste sur
le serveur du cabinet (`data\telemetry.db`), 30 jours.

**Exporter (CSV anonyme)** : résumé par type d'événement (nombre, postes concernés, médiane et cas le plus lent), sans nom de
poste, à transmettre pour améliorer le logiciel.

## Actions des postes : réussies et en échec

La page Diagnostic montre, pour chaque action, combien ont réussi, combien ont échoué, le taux d'échec, les postes
concernés et la durée moyenne. Les actions en échec sont en haut (orange : quelques échecs, rouge : 5 % ou plus).

- **Côté serveur**, chaque appel d'un poste est compté automatiquement (`hub.DayPostItSaveLine`, `hub.FamilyCardGet`,
  `hub.SmsMailSend`…), avec le nom du poste.
- **Côté poste**, les actions qui peuvent échouer sans atteindre le serveur : `connexion`, `message.envoi`,
  `postit.lecture`, `postit.affichage`, `postit.enregistrement-ligne`, `postit.enregistrement-note`,
  `postit.rattrapage-ligne`, `fiche.recherche`, `fiche.creation`, `fiche.apercu`, `fiche.impression`, `fiche.mail`,
  `rdv.recherche` (recherche de créneaux dans Access).

Les actions sont comptées, pas enregistrées une à une : une ligne par poste, action et résultat toutes les 5 minutes
(serveur) ou toutes les minutes (poste). Aucun contenu (ni nom, ni texte, ni numéro). L'export CSV contient le total
par action, sans nom de poste.
