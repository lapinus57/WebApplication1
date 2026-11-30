# SMS et mail — référence EyeEmail

L'onglet est aligné sur [lapinus57/EyeEmail](https://github.com/lapinus57/EyeEmail),
révision `eb49ce0ffe175438150e6baa0fd1f6b719a1e5ae`. Il reprend son mappage des
rendez-vous, la consolidation des doublons, les regroupements de familles,
l'éditeur HTML local et les options calendrier. Le modèle fourni par le cabinet
et le bouton de test sont conservés.

## Le serveur lit l'agenda et envoie

Les paramètres SMS et mail (cabinet, modèles, horaires, OVH, SMTP, IMAP) sont **communs à tous les postes** et gardés
par le serveur (`data\sms-mail-settings.dat`, chiffré avec les clés du serveur). Les mots de passe et clés secrètes
ne sont jamais renvoyés aux postes : leur champ reste vide (« Enregistré sur le serveur — laisser vide pour garder »).
Le premier poste mis à jour envoie ses paramètres locaux au serveur, s'il n'en a pas encore.

C'est le **serveur** qui lit l'agenda (sa base Access et ses paramètres RDV) et qui **envoie** les SMS (OVH) et les
mails (SMTP), lit les statuts OVH et la boîte IMAP. Le serveur doit donc pouvoir joindre `eu.api.ovh.com` et le serveur
mail. Un message n'est envoyé que s'il est réservé dans l'historique commun et n'a encore aucun résultat ; le serveur
écrit lui-même le résultat. Le poste prépare, montre et fait choisir les messages, comme avant.

## Où se règle quoi

- **Administration du serveur → SMS et mail** : cabinet, **modèles** (objet, SMS, mail HTML avec aperçu), préparation
  (familles, seuil SMS, heures annoncées), invitation calendrier et alertes, comptes OVH / SMTP / IMAP, **post-it**
  (exports chiffrés), import et sauvegarde de la configuration.
- **Poste → SMS et mail** : onglets **Envois** (charger, vérifier, envoyer ; les deux options « seuil SMS » et « pas de
  SMS si mail » peuvent être changées pour une préparation), **SMS individuel** et **Historique**. Les onglets Modèles,
  Paramètres, Post-it, Familles et RDV importés ont été retirés du poste.
- **SMS individuel** : le patient est cherché dans la base patients du serveur (nom, prénom ou date de naissance) ; ses
  numéros sont proposés, portables d'abord. Le message individuel part uniquement par SMS.

## Configuration et utilisation

1. Configurer Access dans les réglages Access du serveur et les paramètres RDV.
2. Renseigner le cabinet et les comptes OVH / SMTP dans SMS et mail > Paramètres (depuis n'importe quel poste).
   SMTP utilise STARTTLS, généralement sur 587 ; le TLS implicite 465 n'est pas
   pris en charge par le transport SMTP actuel.
3. Adapter les modèles SMS et HTML, les options calendrier et les alarmes.
   L'éditeur HTML fonctionne localement, sans service externe.
4. Choisir le jour, charger les rendez-vous et préparer les messages.
5. Vérifier les familles, contacts et messages ; sélectionner les envois puis confirmer.

Les lectures Access ne modifient pas les bases. Le mappage accepte les alias
EyeEmail, plusieurs adresses mail et les téléphones annotés. Les rendez-vous
annulés et ABSENCE sont exclus. Les doublons d'un même patient et jour sont
consolidés en conservant le premier horaire et les coordonnées complémentaires.
Un tableau JSON de `RdvInfo` peut aussi être importé.

## Familles EyeEmail

L'option de regroupement est activée par défaut. Les passes reprennent EyeEmail :
téléphone/mail, adresse et ville, adresse, remarques, nom et date de création,
puis historique si demandé. La liste Familles EyeEmail affiche les membres,
contacts et méthodes utilisées. Vérifier les rapprochements avant l'envoi.

Une même adresse ne suffit pas à faire une famille (immeuble, résidence, voisins) :
les passes « adresse » demandent en plus un téléphone ou un mail commun, ou bien un
nom commun (nom ou nom de jeune fille) **et** des rendez-vous pris le même jour, à
moins de 90 minutes d'écart. Quand des personnes regroupées ont des heures
différentes, `[HEURE]` annonce l'heure de chacune (« 13:00 (Henri), 16:30 (Béatrice) »).

Une base familles Access facultative peut être choisie. Elle accepte
`FamilyMembership(FamilyId, PersonId)` ou l'ancien
`Patients(NumeroFamille, CodePatient)`, ainsi que `Person`, `ContactChannel` et
`RefContactType`. Les périodes de validité sont prises en compte. Les familles
connues priment sur les déductions ; une appartenance active contradictoire est
signalée. La base reste en lecture seule.

Le bouton Comparer l'historique RDV lit les huit années précédant l'année
courante. Chaque rapprochement historique proposé requiert une confirmation.
Le regroupement est recalculé à la préparation. Désactiver l'option familles
permet de revenir à la préparation par personne puis contact partagé.

Les messages énumèrent tous les rendez-vous de la famille. L'option SMS seulement
sans mail est évaluée au niveau de la famille, selon la validité syntaxique des
adresses. Les numéros français mobiles sont normalisés en +33. Un contact commun
reçoit un seul message par canal. Le nombre de segments SMS reste une estimation ;
la facturation réelle est celle d'OVH.

## Modèles et calendrier

Variables : `[PRENOMS]`, `[CABINET]`, `[ADRESSE_CABINET]`, `[DATE]`,
`[DATE_LONGUE]`, `[DatejourL]`, `[DatejourC]`, `[HEURE]`, `[LISTE_PERSONNES]`.
La casse des variables est indifférente. DATE est longue dans le HTML et courte
dans le SMS. Les modèles personnalisés existants sont conservés. Le bouton
Appliquer le modèle de rappel du cabinet restaure volontairement le modèle fourni.

L'invitation ICS est facultative. Elle utilise `METHOD:PUBLISH`, comme EyeEmail,
un objet personnalisable, l'état occupé/libre et des alarmes DISPLAY configurables
(en minutes avant le rendez-vous). Les alarmes peuvent être désactivées séparément.
Les heures UTC sont calculées depuis Europe/Paris avec changement été/hiver.
L'événement couvre du premier rendez-vous au dernier, augmenté de la durée
configurée (30 minutes par défaut). Son UID est stable par jour/contact.
Aucune réponse de participation n'est traitée. Le rendu dépend du logiciel mail ;
la pièce jointe rendez-vous.ics reste importable.

## Historique, retours et migration

Les paramètres sont chiffrés par DPAPI pour l'utilisateur Windows dans
`%LOCALAPPDATA%/EyeChat/SmsMail/settings.dat`. Les comptes privés du dépôt de
référence ne sont pas importés. `history.db` contient localement les destinataires
et messages, exportables en CSV. Les postes ne partagent pas ce journal.

Une réservation durable par jour/contact/canal précède chaque appel fournisseur.
Elle protège des renvois après rechargement ou changement de modèle. Une issue
réseau incertaine demande une vérification chez le fournisseur ; aucun nouvel
essai automatique n'est effectué. Une acceptation SMTP/OVH ne prouve pas la réception.

Actualiser les statuts SMS interroge OVH. Retours mail (IMAP) lit les notifications
avec le serveur, port et filtre expéditeur configurés et les identifiants SMTP.
La boîte est ouverte en lecture seule : aucun mail supprimé ou marqué lu.
Les DSN sont rapprochés par identifiant du message, destinataire et compte SMTP ;
les retours non identifiables sont ignorés. Le fournisseur doit proposer IMAP
avec ces identifiants et fournir des notifications exploitables.

Importer historique EyeEmail lit les tables SQLite `MailLog` et `SmsOutgoing`
en lecture seule. L'import est idempotent, étiqueté EyeEmail et conserve la source.
Ces archives restent consultables mais ne bloquent pas les nouveaux rappels :
leur date d'envoi ne permet pas de déduire sûrement le jour du rendez-vous.

L'alignement porte sur l'onglet d'envoi. Les utilitaires autonomes d'import de
patients et de reconstruction destructive de la base familles ne sont pas
intégrés. Les actions de fusion/ajout simulées dans EyeEmail ne sont pas reprises.
Les comptes configurables, le journal durable et la confirmation d'envoi sont
conservés au lieu de copier les constantes et suppressions automatiques de la source.

## Tester

Tester mail / SMS accepte une adresse mail, un numéro ou les deux. Le test utilise
les modèles et paramètres affichés, même non enregistrés, et un rendez-vous fictif
demain à 10 h à Paris pour Utilisateur TEST. Le mail respecte les options ICS et
alarmes. Les deux canaux sont testés même avec SMS seulement sans mail activé.
Les résultats sont journalisés comme TEST ; ils ne bloquent pas les vrais rappels.
Les SMS de test consomment les crédits habituels.

```sh
dotnet run --project tests/SmsMail.Tests
```

Les vérifications couvrent mappage, familles, annulations, modèles, calendrier,
réservations, import SQLite, analyse DSN et API OVH simulée. Aucun message réel
n'est envoyé par les tests. Le workflow Windows compile le client WinUI sur les
pull requests vers master2. Les bases Access réelles, comptes et rendu visuel
restent à vérifier sur le poste Windows de déploiement.

## Affichage et sélection des envois

Dans Envois, choisir Tous les canaux, Mails uniquement ou SMS uniquement, puis
rechercher éventuellement un nom, une famille ou un contact. Le compteur indique
les mails et SMS cochés parmi les résultats visibles. Cocher / décocher les
résultats agit uniquement sur cette liste et ne sélectionne pas les messages déjà
traités. Les choix masqués sont conservés mais ne sont jamais envoyés tant qu'ils
restent masqués.

Envoyer les mails et Envoyer les SMS limitent explicitement l'envoi au canal
indiqué, parmi les messages cochés et visibles. Le menu propose également l'envoi
de toute la sélection visible. La confirmation récapitule les quantités exactes.
Le filtre d'envoi ne change pas la règle de préparation « SMS seulement sans mail » :
pour préparer aussi des SMS aux familles avec mail, désactiver cette option puis
préparer à nouveau.

L'envoi se déroule en arrière-plan, un message après l'autre : la fenêtre reste
fluide et la barre indique « Envoi 12 / 80 : SMS vers … ». Le bouton **Arrêter
l'envoi après le message en cours** n'interrompt jamais un message déjà parti chez
OVH ou au serveur SMTP (son résultat serait inconnu) : l'arrêt prend effet avant le
message suivant, et les messages non commencés restent cochés et sélectionnables.
Quitter l'onglet SMS et mail pendant l'envoi produit le même arrêt. Les onglets de
la page restent indisponibles pendant l'envoi pour éviter une nouvelle préparation
en cours de route.

L'historique des SMS et mails est **sur le serveur** (`data\sms-mail-history.db`, sauvegardé
chaque jour avec les autres bases) : il est le même sur tous les postes. La réservation
anti-doublon y est faite aussi : un rappel envoyé depuis un poste ne peut pas repartir d'un
autre poste. Sans connexion au serveur, l'historique ne s'affiche pas et aucun envoi n'est
possible. À la première ouverture de l'onglet après la mise à jour, l'ancien historique du
poste (`history.db`) est envoyé au serveur, sans écraser ce qui y est déjà, puis renommé
`history.db.envoye-au-serveur`. Il suffit d'ouvrir l'onglet SMS et mail une fois sur chaque
poste qui envoyait des rappels.

L'historique dispose d'un filtre par canal et d'une recherche par destinataire,
date affichée ou statut. Chaque carte présente le contact, le canal, la date et
le résultat. Lire le message envoyé ouvre son contenu complet, avec rendu HTML
pour les mails et texte pour les SMS. Les aperçus ne chargent aucun contenu distant.

## Message individuel et lien « Confirmer / Annuler »

L'onglet **Message individuel** envoie un SMS ou un mail à une seule personne, en dehors des
rappels groupés. On peut choisir le patient parmi les rendez-vous chargés (téléphone, mail, date
et heure sont alors remplis) ou tout saisir à la main. Le message est inscrit dans l'historique
commun ; il n'est jamais bloqué par un rappel groupé déjà envoyé, et ne bloque pas les rappels.

En cochant **Ajouter le lien « Confirmer / Annuler »**, on indique l'adresse mail qui recevra la
réponse (la dernière utilisée est proposée). À l'envoi, `[LIEN]` est remplacé par un lien du type
`https://rdv.mulleroph.workers.dev/Ab3dEf7h` (ajouté à la fin si la balise a été effacée ; le
compteur de caractères tient compte de sa longueur). Le patient choisit « Je confirme » ou
« J'annule » ; il peut changer d'avis jusqu'à 3 heures après le rendez-vous. Le serveur relève les
réponses chaque minute : l'historique de tous les postes affiche, sous le statut d'envoi et sans
l'effacer, « ⏳ … en attente de réponse », « ✅ Confirmé par le patient le … », « ❌ Annulé par le
patient le … » ou « ⌛ … pas de réponse » une fois le lien expiré (recherche possible sur « annulé »,
colonne « Réponse du patient » dans les exports), et un mail (« ❌ ANNULATION — Léa MARTIN — lun. 23/11 09h30 ») part
vers l'adresse choisie. Un mail en échec est retenté à chaque relevé.

Le service de réponse est un Cloudflare Worker (dossier `relay/`, procédure dans
`relay/README.md`) qui ne connaît ni nom, ni téléphone, ni adresse mail. Il se règle dans
l'administration du serveur → **Réponses des patients** (adresse, clé secrète, compte mail).

## Tableau des envois et SMS par famille

La liste Envois est un tableau : sélection, canal, destinataire, personnes,
contenu/longueur et statut. Les colonnes restent alignées, avec défilement horizontal
sur les fenêtres étroites et aperçu du message sous le tableau.

Une famille regroupée produit un seul SMS contenant ses personnes, même avec
plusieurs mobiles. La préparation choisit un Téléphone 1 valide en priorité, puis
Téléphone 2 ; les membres sont ordonnés par identifiant pour stabiliser ce choix.
Le destinataire reste visible avant confirmation. Activer le regroupement des
familles et vérifier les rapprochements pour inclure tous leurs rendez-vous.

Le journal réserve atomiquement, pour le jour du rendez-vous, les numéros connus,
les identifiants patients et l'identifiant de famille EyeEmail disponible. Une
repréparation, un changement de numéro ou le redémarrage du client ne permettent
pas de répéter un envoi déjà réservé pour cette famille identifiable. Un résultat
incertain reste bloqué et doit être vérifié chez OVH. Le lendemain de rendez-vous
est une réservation distincte ; les tests restent indépendants.

Les anciens envois sont reconnus par leurs clés de contact lorsque le numéro
figure encore parmi les coordonnées connues. Les anciens journaux ne contiennent
pas les identifiants familiaux : un lien avec une famille dont toutes les
coordonnées ont changé ne peut pas être reconstitué. La protection reste locale
au journal du poste, et dépend des familles/identifiants disponibles.

## Aperçu des mails et horaires de rappel

L’aperçu conserve sa hauteur compacte pour les SMS et s’agrandit pour les mails.
Agrandir le mail ouvre un lecteur plus large adapté à la fenêtre. Les aperçus
restent locaux, sans scripts ni ressources distantes ; le rendu final dépend du
logiciel mail du destinataire.

Paramètres > Horaires affichés dans les rappels permet de remplacer un créneau
par un autre. Les exemples 11:30 → 11:20 et 18:00 → 17:50 sont proposés, désactivés
par défaut. Activer les remplacements, modifier/ajouter/supprimer les règles,
enregistrer les paramètres puis préparer les messages. Un raccourci Adapter les
horaires des rappels figure dans le menu de chargement des envois.

Ces règles s’appliquent à tous les rendez-vous correspondant à l’heure et à la
minute d’origine, pour les SMS, les mails et les ICS. Le regroupement familial
utilise les données d’origine ; aucune écriture n’est effectuée dans Access.
Vérifier les horaires ajustés détaille les personnes et horaires avant/après pour
la préparation courante. Les règles ne se cumulent pas : 11:30 → 11:20 n’applique
pas ensuite une autre règle 11:20 → 11:10. Deux règles pour le même créneau sont
refusées. Les rendez-vous hors des créneaux restent inchangés.

Les clés anti-doublon ne dépendent pas de l’heure : modifier un horaire n’autorise
pas à renvoyer un rappel déjà traité. Toute modification des règles exige une
nouvelle préparation avant l’envoi.

## Fiche « RDV de la famille »

Page **Fiche famille** (barre latérale) : tapez un nom, un prénom (plusieurs mots possibles) ou une date de naissance (`05/03/1980`),
puis choisissez la personne. Le serveur assemble la fiche : toute la famille de cette personne (page Familles du serveur ;
la personne seule si elle n'est dans aucune famille) et les **rendez-vous à venir** de chacun (3 ans, sans ceux du jour),
du plus proche au plus lointain, sans remarque. Date de naissance aussi en `05/03/80`, `05-03-80`, `050380`. **Imprimer la fiche** ouvre l'impression (A4) ; **Envoyer la fiche par mail** l'envoie
depuis le serveur à l'adresse choisie (les mails connus de la famille sont proposés), avec une trace dans l'historique.
La recherche utilise la base patients du serveur (administration → Base patients → importer) ; sans elle, seuls les
patients ayant un rendez-vous à venir sont trouvés, par leur nom.

**Réglages de la fiche** : administration du serveur → **Fiche RDV**. En-tête du cabinet (nom, spécialité, adresse,
téléphone, fax, contact RDV ; un champ vide n'apparaît pas), textes (introduction pour un ou plusieurs rendez-vous, « aucun
rendez-vous », note du bas, ajout dans le mail, objet du mail avec `{titre}` et `{cabinet}`), mise en page (taille du texte en
%, marges en mm, ligne « Pour Jacques et Lucie »). Un aperçu montre la fiche pour une personne ou une famille fictives.
Les valeurs par défaut reproduisent la fiche imprimée par StudioV (100 %, marges 12,5 mm). Le nom et l'adresse du cabinet
restent aussi sur la page SMS et mail (ils servent dans les rappels).
