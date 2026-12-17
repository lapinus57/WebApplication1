using ChatServeur.Startup;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using static ChatServeur.PasswordHelper;
using Microsoft.AspNetCore.Hosting;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System;
using Microsoft.Extensions.Logging;

namespace ChatServeur
{
    public class ChatHub : Hub
    {
        private sealed class PendingLoginRequest
        {
            public string RequestId { get; init; } = string.Empty;
            public string Username { get; init; } = string.Empty;
            public string Avatar { get; init; } = string.Empty;
            public string Room { get; init; } = string.Empty;
            public string Color { get; init; } = string.Empty;
            public string MachineName { get; init; } = string.Empty;
            public string RequestingConnectionId { get; init; } = string.Empty;
            public List<string> ExistingConnectionIds { get; } = new();
            public string ExistingMachineName { get; init; } = string.Empty;
            public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
            public bool ApprovedByExisting { get; set; }
        }

        private static readonly Dictionary<string, UserInfo> ConnectedUsers = new();
        private static readonly Dictionary<string, HashSet<string>> _userToConnectionId = new();
        private static readonly Dictionary<string, UserInfo> AllUsers = new();
        private static readonly Dictionary<string, HashSet<string>> GroupMembers = new();
        /// <summary>Nom de configuration du poste (« Sec 1 ») annoncé par chaque connexion, pour le Secrétariat par poste.</summary>
        private static readonly Dictionary<string, string> ConnectionWorkstations = new();
        private const string SecretariatGroup = "Secrétariat";
        private static readonly Dictionary<string, PendingLoginRequest> PendingLoginRequests = new();
        private static bool _usersLoaded;
        private const int LoginConflictDelaySeconds = 10;

        private static readonly List<UserInfo> BaseUsers = new()
        {
            new UserInfo
            {
                ConnectionId = string.Empty,
                Username = "A Tous",
                Avatar = "ms-appx:///Assets/earth.png",
                Rooms = new List<string>(),
                DisplayName = "A Tous",
                ColorUserName = "Red",
                IsOnline = true,
                Status = string.Empty,
                Note = string.Empty
            },
            new UserInfo
            {
                ConnectionId = string.Empty,
                Username = "Secrétariat",
                Avatar = "ms-appx:///Assets/secretaria.png",
                Rooms = new List<string>(),
                DisplayName = "Secrétariat",
                ColorUserName = "Blue",
                IsOnline = true,
                Status = string.Empty,
                Note = string.Empty
            },
            new UserInfo
            {
                ConnectionId = string.Empty,
                Username = IdeasUser,
                Avatar = IdeasAvatar,
                Rooms = new List<string>(),
                DisplayName = IdeasUser,
                ColorUserName = "DarkOrange",
                IsOnline = true,
                Status = string.Empty,
                Note = string.Empty
            }
        };

        /// <summary>
        /// Boîte à idées : améliorations, problèmes, remarques. Chacun écrit à EyeIdée en privé (les autres ne voient pas ses
        /// idées : une idée proposée par plusieurs personnes est un vrai besoin) ; fil gardé <see cref="IdeasDays"/> jours, pas
        /// remis à zéro chaque jour. Suivi et réponses sur la page Idées du serveur.
        /// </summary>
        public const string IdeasUser = "EyeIdée";

        /// <summary>Connexions ouvertes d'un utilisateur (réponses privées d'EyeIdée).</summary>
        internal static List<string> ConnectionsOf(string username)
        {
            lock (_userToConnectionId)
                return _userToConnectionId.FirstOrDefault(p => string.Equals(p.Key, username, StringComparison.OrdinalIgnoreCase)).Value?.ToList() ?? new List<string>();
        }
        public const string IdeasAvatar = "ms-appx:///Assets/EyeChat.png";
        public const int IdeasDays = 365;

        private static bool IsProtectedUser(string username)
            => BaseUsers.Any(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));

        private static bool TryGetUserEntry(string username, out string actualKey, out UserInfo user)
        {
            foreach (var pair in AllUsers)
            {
                if (string.Equals(pair.Key, username, StringComparison.OrdinalIgnoreCase))
                {
                    actualKey = pair.Key;
                    user = pair.Value;
                    return true;
                }
            }

            actualKey = string.Empty;
            user = null!;
            return false;
        }

        private static bool TryGetConnectionEntry(string username, out string actualKey, out HashSet<string> connections)
        {
            foreach (var pair in _userToConnectionId)
            {
                if (string.Equals(pair.Key, username, StringComparison.OrdinalIgnoreCase))
                {
                    actualKey = pair.Key;
                    connections = pair.Value;
                    return true;
                }
            }

            actualKey = string.Empty;
            connections = null!;
            return false;
        }

        private static string? FindMember(HashSet<string> members, string username)
        {
            foreach (var member in members)
            {
                if (string.Equals(member, username, StringComparison.OrdinalIgnoreCase))
                    return member;
            }

            return null;
        }

        private void EnsureUsersLoaded()
        {
            if (_usersLoaded)
                return;

            foreach (var u in _db.KnownUsers)
            {
                AllUsers[u.Username] = new UserInfo
                {
                    ConnectionId = u.ConnectionId,
                    Username = u.Username,
                    Avatar = ToRelativeAvatar(u.Avatar),
                    Rooms = ParseRooms(u.Room),
                    DisplayName = u.DisplayName,
                    ColorUserName = u.ColorUserName,
                    IsOnline = u.IsOnline,
                    Status = string.Empty,
                    Note = u.Note
                };
            }

            foreach (var membership in _db.GroupMemberships)
            {
                if (!GroupMembers.TryGetValue(membership.GroupName, out var members))
                {
                    members = new HashSet<string>();
                    GroupMembers[membership.GroupName] = members;
                }
                members.Add(membership.Username);
            }

            if (!GroupMembers.TryGetValue("A Tous", out var allMembers))
            {
                allMembers = new HashSet<string>();
                GroupMembers["A Tous"] = allMembers;
            }
            foreach (var username in AllUsers.Keys)
                allMembers.Add(username);

            _usersLoaded = true;
        }

        private readonly ChatDbContext _db;
        private readonly IWebHostEnvironment _env;
        private readonly ILogger<ChatHub> _logger;

        private readonly StationAccess _access;
        private readonly EyeChat.SmsMail.SmsMailHistoryStore _smsMailHistory;
        private readonly ChatServeur.Replies.ReplyLinkServiceFactory _replies;
        private readonly ChatServeur.Families.FamilyStore _families;
        private readonly ChatServeur.SmsMail.SmsMailServerSettings _smsMailSettings;
        private readonly ChatServeur.SmsMail.SmsMailDelivery _smsMailDelivery;
        private readonly ChatServeur.SmsMail.ISmsMailAgenda _smsMailAgenda;
        private readonly ChatServeur.ClientUpdate.ClientVersionRegistry _clientVersions;

        public ChatHub(ChatDbContext db, IWebHostEnvironment env, ILogger<ChatHub> logger, StationAccess access,
            EyeChat.SmsMail.SmsMailHistoryStore smsMailHistory, ChatServeur.Replies.ReplyLinkServiceFactory replies,
            ChatServeur.Families.FamilyStore families, ChatServeur.SmsMail.SmsMailServerSettings smsMailSettings,
            ChatServeur.SmsMail.SmsMailDelivery smsMailDelivery, ChatServeur.SmsMail.ISmsMailAgenda smsMailAgenda,
            ChatServeur.ClientUpdate.ClientVersionRegistry clientVersions)
        {
            _clientVersions = clientVersions;
            _smsMailSettings = smsMailSettings;
            _smsMailDelivery = smsMailDelivery;
            _smsMailAgenda = smsMailAgenda;
            _families = families;
            _replies = replies;
            _db = db;
            _env = env;
            _logger = logger;
            _access = access;
            _smsMailHistory = smsMailHistory;
        }

        // Historique des SMS et mails, commun à tous les postes (data\sms-mail-history.db).
        // La réservation est faite ici, en un seul endroit : deux postes ne peuvent pas envoyer le même rappel.
        public Task<bool> SmsMailReserve(EyeChat.SmsMail.HistoryReservation reservation) => _smsMailHistory.ReserveAsync(reservation);
        public Task SmsMailUpdate(string key, string status, long? providerId) => _smsMailHistory.UpdateAsync(key, status, providerId);
        public Task<List<string>> SmsMailReservedKeys() => _smsMailHistory.LoadReservedKeysAsync();
        public Task<int> SmsMailApplyReport(string messageKey, string recipient, string status, string smtpHost)
            => _smsMailHistory.ApplyReportAsync(messageKey, recipient, status, smtpHost);
        public Task<DateTimeOffset?> SmsMailEarliestMail(string smtpHost) => _smsMailHistory.EarliestMailAsync(smtpHost);
        public Task<List<EyeChat.SmsMail.HistoryRecord>> SmsMailLoad() => _smsMailHistory.LoadAsync();

        // ---------- Versions des postes ----------

        /// <summary>
        /// Le poste annonce sa version à chaque connexion. Le serveur répond avec la version la plus avancée connue et le dossier
        /// des mises à jour ; si ce poste est le premier à avoir cette version, les autres postes sont avertis.
        /// </summary>
        public async Task<EyeChat.ClientUpdate.ClientUpdateInfo> ReportClientVersion(string version, string machineName)
        {
            if (EyeChat.ClientUpdate.ClientVersions.Parse(version) == null) throw new HubException("Version invalide.");
            var user = TryGetCaller(out var caller) ? caller.Username : "";
            var before = _clientVersions.Record(machineName, user, version, DateTime.UtcNow);
            var info = _clientVersions.Info(DateTime.UtcNow);
            if (EyeChat.ClientUpdate.ClientVersions.IsNewer(version, before.Length > 0 ? before : "0.0.0.0") && before.Length > 0)
            {
                _logger.LogInformation("Nouvelle version d'EyeChat sur {Machine} : {Version} (avant : {Before}).", machineName, version, before);
                await Clients.Others.SendAsync("ClientUpdateAvailable", info);
            }
            return info;
        }

        // ---------- Rappels SMS et mail : réglages communs, agenda et envoi par le serveur ----------

        /// <summary>Réglages communs, sans mots de passe ni clés secrètes (seulement s'ils sont enregistrés).</summary>
        public Client.SmsMail.Models.SmsMailStationSettings SmsMailSettingsGet() => SmsMailGuard(() => _smsMailSettings.ForStation());

        /// <summary>Enregistre les réglages pour tous les postes ; un secret laissé vide garde la valeur du serveur.</summary>
        public async Task SmsMailSettingsSave(Client.SmsMail.Configuration.SmsMailSettings settings)
        {
            if (!TryGetCaller(out var caller)) throw new HubException("Poste non identifié : reconnectez-vous.");
            await SmsMailGuardAsync(() => _smsMailSettings.SaveAsync(settings));
            _logger.LogInformation("Réglages SMS et mail enregistrés sur le serveur par {User}.", caller.Username);
        }

        /// <summary>Premier poste mis à jour : envoie ses réglages locaux, seulement si le serveur n'en a pas encore.</summary>
        public Task<bool> SmsMailSettingsImport(Client.SmsMail.Configuration.SmsMailSettings local)
            => SmsMailGuardAsync(() => _smsMailSettings.ImportIfEmptyAsync(local));

        public Task<List<Client.SmsMail.Models.RdvInfo>> SmsMailAgendaDay(DateTime day) => SmsMailGuardAsync(() => _smsMailAgenda.DayAsync(day.Date));
        public Task<List<Client.SmsMail.Models.RdvInfo>> SmsMailAgendaRange(DateTime from, DateTime to)
        {
            if (to < from || (to - from).TotalDays > 400) throw new HubException("Période invalide (au plus 13 mois).");
            return SmsMailGuardAsync(() => _smsMailAgenda.RangeAsync(from.Date, to.Date));
        }
        public Task<List<Client.SmsMail.Services.AgendaVisit>> SmsMailAgendaHistory(DateTime today) => SmsMailGuardAsync(() => _smsMailAgenda.HistoryAsync(today.Date));
        public Task<Client.SmsMail.Models.SmsMailPostIts> SmsMailAgendaPostIts(DateTime from, DateTime to) => SmsMailGuardAsync(() => _smsMailAgenda.PostItsAsync(from.Date, to.Date));

        /// <summary>Vérifie les réglages du serveur avant un envoi ; l'erreur dit ce qui manque.</summary>
        public Task SmsMailValidate(List<Client.SmsMail.Services.PreparedMessage> messages) => SmsMailGuardAsync(async () => { await _smsMailDelivery.ValidateAsync(messages); return true; });

        /// <summary>Service OVH et hôte SMTP du serveur (pour les clés de l'historique), sans secret.</summary>
        public string[] SmsMailServices() => SmsMailGuard(() => { var (sms, smtp) = _smsMailDelivery.Services(); return new[] { sms, smtp }; });

        /// <summary>Envoie un message déjà réservé dans l'historique commun (sinon : « déjà traité »).</summary>
        public Task<Client.SmsMail.Models.SmsMailSendResult> SmsMailSend(Client.SmsMail.Services.PreparedMessage message, bool test)
        {
            if (!TryGetCaller(out _)) throw new HubException("Poste non identifié : reconnectez-vous.");
            return SmsMailGuardAsync(() => _smsMailDelivery.SendAsync(message, test));
        }

        public Task<decimal> SmsMailBalance() => SmsMailGuardAsync(() => _smsMailDelivery.BalanceAsync());

        public async Task<int[]> SmsMailRefreshSmsStatuses()
        {
            var (updated, errors) = await SmsMailGuardAsync(() => _smsMailDelivery.RefreshSmsStatusesAsync());
            return new[] { updated, errors };
        }

        public Task<int> SmsMailApplyMailReports() => SmsMailGuardAsync(() => _smsMailDelivery.ApplyMailReportsAsync());

        // ---------- Fiche « RDV de la famille » ----------

        private ChatServeur.SmsMail.FamilyCardService FamilyCards()
            => Context.GetHttpContext()!.RequestServices.GetRequiredService<ChatServeur.SmsMail.FamilyCardService>();

        /// <summary>Patients par nom, prénom (plusieurs mots) ou date de naissance (05/03/1980).</summary>
        public Task<List<Client.SmsMail.Services.FamilyCardCandidate>> FamilyCardSearch(string query)
        {
            if ((query ?? "").Length > 80) throw new HubException("Recherche trop longue.");
            return SmsMailGuardAsync(() => FamilyCards().SearchAsync(query ?? "", DateTime.Today));
        }

        /// <summary>Fiche des RDV à venir de la famille du patient choisi.</summary>
        public Task<Client.SmsMail.Services.FamilyCard> FamilyCardGet(int patientId)
            => SmsMailGuardAsync(() => FamilyCards().BuildAsync(patientId, DateTime.Today));

        /// <summary>Fiche de la famille et des personnes ajoutées à la main (venues ensemble sans être de la même famille).</summary>
        public Task<Client.SmsMail.Services.FamilyCard> FamilyCardGetWith(int patientId, List<int>? added)
            => SmsMailGuardAsync(() => FamilyCards().BuildAsync(patientId, DateTime.Today, added));

        /// <summary>Envoi par mail de la fiche avec les personnes ajoutées à la main.</summary>
        public Task<string> FamilyCardSendMailWith(int patientId, string email, List<int>? excluded, List<int>? added)
        {
            if (!TryGetCaller(out var caller)) throw new HubException("Poste non identifié : reconnectez-vous.");
            _logger.LogInformation("Fiche RDV envoyée par mail par {User}.", caller.Username);
            return SmsMailGuardAsync(() => FamilyCards().SendMailAsync(patientId, email, DateTime.Today, excluded, added));
        }

        /// <summary>Envoie la fiche par mail depuis le serveur ; renvoie le résultat (aussi écrit dans l'historique).</summary>
        public Task<string> FamilyCardSendMail(int patientId, string email, List<int>? excluded)
        {
            if (!TryGetCaller(out var caller)) throw new HubException("Poste non identifié : reconnectez-vous.");
            _logger.LogInformation("Fiche RDV de famille envoyée par mail par {User}.", caller.Username);
            return SmsMailGuardAsync(() => FamilyCards().SendMailAsync(patientId, email, DateTime.Today, excluded));
        }

        /// <summary>Nom du dossier ouvert dans StudioV (« Madame NOM Prénom ») pour la déclaration d'un patient ; vide s'il est inconnu.</summary>
        public Task<string> PatientIdentity(int patientId)
        {
            if (patientId <= 0) return Task.FromResult("");
            return SmsMailGuardAsync(() => FamilyCards().IdentityAsync(patientId, DateTime.Today));
        }

        /// <summary>Invitations calendrier envoyées qui ne correspondent plus à l'agenda (RDV déplacé, annulé ou ajouté).</summary>
        public Task<List<Client.SmsMail.Services.CalendarInviteUpdate>> CalendarInviteUpdates()
            => SmsMailGuardAsync(() => FamilyCards().PendingInviteUpdatesAsync(DateTime.Today));

        /// <summary>« Ne plus proposer » la mise à jour des invitations de cette famille pour cette adresse.</summary>
        public Task<int> CalendarInviteIgnore(string familyKey, string contact)
        {
            if (!TryGetCaller(out _)) throw new HubException("Poste non identifié : reconnectez-vous.");
            return SmsMailGuardAsync(() => FamilyCards().IgnoreInviteUpdatesAsync(familyKey, contact, DateTime.Today));
        }

        /// <summary>Clic droit « Décédé(e) » sur la fiche famille : plus dans la famille (fiche, post-it, rappels). StudioV n'est pas modifié.</summary>
        public async Task<bool> FamilyCardSetDeceased(int patientId, bool deceased)
        {
            if (!TryGetCaller(out var caller)) throw new HubException("Poste non identifié : reconnectez-vous.");
            if (patientId <= 0) throw new HubException("Patient invalide.");
            _logger.LogInformation("Décès {State} depuis la fiche par {User}.", deceased ? "déclaré" : "annulé", caller.Username);
            return await _families.SetDeceasedAsync(patientId, deceased, "poste " + caller.Username);
        }

        /// <summary>Clic droit « Retirer de la famille » sur la fiche : la personne n'est plus regroupée avec sa famille (fiche et rappels).</summary>
        public Task<int> FamilyCardRemoveFromFamily(int patientId)
        {
            if (!TryGetCaller(out var caller)) throw new HubException("Poste non identifié : reconnectez-vous.");
            if (patientId <= 0) throw new HubException("Patient invalide.");
            _logger.LogInformation("Patient retiré de sa famille depuis la fiche par {User}.", caller.Username);
            return _families.RemoveFromFamilyAsync(patientId, "poste " + caller.Username);
        }

        // ---------- Post-it de famille du jour (ouvert à l'ouverture d'un dossier StudioV) ----------

        /// <summary>
        /// Date de la consultation ouverte dans StudioV d'après son numéro (table Consultation d'Access), ou null (pas encore
        /// enregistrée, Access indisponible) : le poste lit alors les onglets de StudioV.
        /// </summary>
        public async Task<DateTime?> StudioConsultationDate(int patientId, int consultation)
        {
            var source = Context.GetHttpContext()!.RequestServices.GetService<ChatServeur.Fundus.IConsultationDateSource>();
            if (source == null) return null;
            try { return await Task.Run(() => source.Find(consultation, patientId)); }
            catch (Exception ex)
            {
                ChatServeur.Diagnostics.ServerTelemetry.Record(EyeChat.Telemetry.TelemetryKinds.Error, "access.date-consultation", EyeChat.Telemetry.TelemetryScrub.Error(ex));
                return null;
            }
        }

        private ChatServeur.SmsMail.DayPostItService DayPostIts()
            => Context.GetHttpContext()!.RequestServices.GetRequiredService<ChatServeur.SmsMail.DayPostItService>();

        private ChatServeur.Resumes.ResumeBook ResumeBook()
            => Context.GetHttpContext()!.RequestServices.GetRequiredService<ChatServeur.Resumes.ResumeBook>();

        private string ResumeUser() => TryGetCaller(out var caller) ? caller.Username : throw new HubException("Poste non identifié : reconnectez-vous.");

        /// <summary>Résumé tenu par EyeChat pour un patient (une ligne par date).</summary>
        public Task<EyeChat.SmsMail.ResumeSheet> ResumeGet(int patientId)
        {
            if (patientId <= 0) throw new HubException("Patient inconnu.");
            // Nom (registre, agenda du jour ou familles) : la fenêtre ouverte depuis un dossier n'a souvent que le numéro du patient.
            return SmsMailGuardAsync(async () => ResumeBook().Sheet(patientId) with { PatientName = await DayPostIts().NameOfAsync(patientId) });
        }

        /// <summary>Crée le résumé depuis les RSE de StudioV copiés sur le serveur, ou reprend leurs nouveautés.</summary>
        public async Task<EyeChat.SmsMail.ResumeSheet> ResumeSyncStudio(int patientId)
        {
            if (patientId <= 0) throw new HubException("Patient inconnu.");
            var user = ResumeUser();
            var result = await SmsMailGuardAsync(() => ResumeBook().SyncFromStudioAsync(patientId, user));
            if (result.Added > 0) await Clients.Others.SendAsync("ResumeChanged", patientId);
            return ResumeBook().Sheet(patientId, result.Summary);
        }

        /// <summary>Ajoute la pachymétrie (et le TO corrigé) lue dans les consultations de StudioV (lecture seule).</summary>
        public async Task<EyeChat.SmsMail.ResumeSheet> ResumeAddPachymetry(int patientId)
        {
            if (patientId <= 0) throw new HubException("Patient inconnu.");
            var user = ResumeUser();
            var services = Context.GetHttpContext()!.RequestServices;
            var (found, added) = await SmsMailGuardAsync(async () =>
            {
                var source = services.GetRequiredService<ChatServeur.Resumes.IResumeConsultationSource>();
                var readings = EyeChat.Fundus.Pachymetry.All(await Task.Run(() => source.Read(patientId, CancellationToken.None)));
                return (readings.Count, await ResumeBook().AddPachymetryAsync(patientId, readings, user));
            });
            if (added > 0) await Clients.Others.SendAsync("ResumeChanged", patientId);
            return ResumeBook().Sheet(patientId, found == 0 ? "Aucune pachymétrie dans les consultations de StudioV."
                : $"{found} pachymétrie(s) trouvée(s), {added} ajoutée(s) ({found - added} déjà là).");
        }

        /// <summary>
        /// Reprend les consultations de StudioV (lecture seule) : pachymétrie, et ce qui est utile de chaque consultation (tonus,
        /// traitement, constatations anormales, conclusions). Une fois par consultation.
        /// </summary>
        public async Task<EyeChat.SmsMail.ResumeSheet> ResumeAddConsultations(int patientId)
        {
            if (patientId <= 0) throw new HubException("Patient inconnu.");
            var user = ResumeUser();
            var services = Context.GetHttpContext()!.RequestServices;
            var (count, pachy, pachyAdded, useful, added) = await SmsMailGuardAsync(async () =>
            {
                var source = services.GetRequiredService<ChatServeur.Resumes.IResumeConsultationSource>();
                var consultations = await Task.Run(() => source.Read(patientId, CancellationToken.None));
                var readings = EyeChat.Fundus.Pachymetry.All(consultations);
                var p = await ResumeBook().AddPachymetryAsync(patientId, readings, user);
                var (u, a) = await ResumeBook().AddConsultationsAsync(patientId, consultations, user);
                return (consultations.Count, readings.Count, p, u, a);
            });
            if (pachyAdded + added > 0) await Clients.Others.SendAsync("ResumeChanged", patientId);
            return ResumeBook().Sheet(patientId, count == 0 ? "Aucune consultation trouvée dans StudioV pour ce patient."
                : $"{count} consultation(s) lue(s) : {useful} avec des informations utiles, {added} ligne(s) ajoutée(s) ; "
                  + $"{pachy} pachymétrie(s), {pachyAdded} ajoutée(s). Déjà repris ou supprimé ici : jamais ajouté deux fois.");
        }

        /// <summary>Ajoute une ligne (date facultative : « 12/03/24 », « oct 2022 »…).</summary>
        public async Task<EyeChat.SmsMail.ResumeSheet> ResumeAdd(int patientId, string? date, string eye, string text)
        {
            if (patientId <= 0) throw new HubException("Patient inconnu.");
            var user = ResumeUser();
            await SmsMailGuardAsync(() => ResumeBook().AddAsync(patientId, date, ChatServeur.Resumes.ResumeBook.EyeFrom(eye), text ?? "", user));
            await Clients.Others.SendAsync("ResumeChanged", patientId);
            return ResumeBook().Sheet(patientId);
        }

        /// <summary>Modifie une ligne ; refusé si un autre poste l'a changée depuis (<paramref name="version"/>).</summary>
        public async Task<EyeChat.SmsMail.ResumeSheet> ResumeUpdate(int patientId, long id, int version, string? date, string eye, string text)
        {
            if (patientId <= 0) throw new HubException("Patient inconnu.");
            var user = ResumeUser();
            await SmsMailGuardAsync(() => ResumeBook().UpdateAsync(patientId, id, version, date, ChatServeur.Resumes.ResumeBook.EyeFrom(eye), text ?? "", user));
            await Clients.Others.SendAsync("ResumeChanged", patientId);
            return ResumeBook().Sheet(patientId);
        }

        /// <summary>Supprime une ligne (gardée marquée : une reprise des RSE ne la fait pas revenir).</summary>
        public async Task<EyeChat.SmsMail.ResumeSheet> ResumeDelete(int patientId, long id, int version)
        {
            if (patientId <= 0) throw new HubException("Patient inconnu.");
            var user = ResumeUser();
            await SmsMailGuardAsync(() => ResumeBook().DeleteAsync(patientId, id, version, user));
            await Clients.Others.SendAsync("ResumeChanged", patientId);
            return ResumeBook().Sheet(patientId);
        }

        /// <summary>Post-it du jour du patient ouvert sur un poste, avec sa famille et leurs heures de rendez-vous du jour.</summary>
        public Task<EyeChat.SmsMail.DayPostIt> DayPostItGet(int patientId)
        {
            if (patientId <= 0) throw new HubException("Patient inconnu.");
            return SmsMailGuardAsync(() => DayPostIts().GetAsync(patientId, DateTime.Today));
        }

        /// <summary>Post-it d'un jour passé (ancienne consultation ouverte dans StudioV), en lecture seule ; null s'il n'y en a pas.</summary>
        public Task<EyeChat.SmsMail.DayPostIt?> DayPostItGetDay(int patientId, DateTime day)
        {
            if (patientId <= 0) throw new HubException("Patient inconnu.");
            if (day.Date >= DateTime.Today) return DayPostItGet(patientId)!;
            return SmsMailGuardAsync(() => Task.FromResult(DayPostIts().PastDay(patientId, day.Date)));
        }

        /// <summary>Jours passés où ce patient avait un post-it (plus récent d'abord) : fenêtre « Anciens post-it » du poste.</summary>
        public Task<List<DateTime>> DayPostItPastDays(int patientId)
        {
            if (patientId <= 0) throw new HubException("Patient inconnu.");
            return SmsMailGuardAsync(() => Task.FromResult(DayPostIts().PastDays(patientId, DateTime.Today)));
        }

        /// <summary>Enregistre le post-it du jour (texte vide : supprimé) et prévient les autres postes.</summary>
        /// <param name="baseRevision">Version sur laquelle ce poste a écrit : si un autre poste a enregistré depuis, rien n'est écrasé
        /// et son texte est renvoyé pour être fusionné.</param>
        public async Task<EyeChat.SmsMail.DayPostItSaveResult> DayPostItSave(int patientId, string text, string color, List<int>? excluded, long baseRevision)
        {
            if (!TryGetCaller(out var caller)) throw new HubException("Poste non identifié : reconnectez-vous.");
            var (result, patients) = await SmsMailGuardAsync(() => DayPostIts().SaveAsync(patientId, DateTime.Today, text ?? "", color ?? "", caller.Username, excluded, baseRevision));
            if (result.Saved) await Clients.Others.SendAsync("DayPostItChanged", patients);
            return result;
        }

        /// <summary>Retire un patient du post-it du jour qu'il partage (il aura le sien) et prévient les postes.</summary>
        public async Task DayPostItDetach(int patientId)
        {
            if (!TryGetCaller(out _)) throw new HubException("Poste non identifié : reconnectez-vous.");
            var patients = await SmsMailGuardAsync(() => DayPostIts().DetachAsync(patientId, DateTime.Today));
            if (patients.Count > 0) await Clients.All.SendAsync("DayPostItChanged", patients);
        }

        /// <summary>Enregistre la ligne du patient ouvert (cotation, délai, ok, ordonnances) et prévient les autres postes.</summary>
        public async Task DayPostItSaveLine(EyeChat.SmsMail.DayPostItLine line, List<int>? excluded)
        {
            if (!TryGetCaller(out var caller)) throw new HubException("Poste non identifié : reconnectez-vous.");
            if (line == null) throw new HubException("Ligne vide.");
            var patients = await SmsMailGuardAsync(() => DayPostIts().SaveLineAsync(DateTime.Today, line, caller.Username, excluded));
            await Clients.Others.SendAsync("DayPostItChanged", patients);
        }

        /// <summary>Télémétrie anonyme du poste (erreurs, temps, décisions, usage), gardée 30 jours pour le diagnostic.</summary>
        public async Task ReportTelemetry(string version, List<EyeChat.Telemetry.TelemetryEvent> events)
        {
            var store = Context.GetHttpContext()?.RequestServices.GetService<ChatServeur.Diagnostics.TelemetryStore>();
            if (store == null || events is not { Count: > 0 }) return;
            var machine = TryGetCaller(out var caller) && caller.MachineName.Length > 0 ? caller.MachineName : "(poste non identifié)";
            await store.RecordAsync(machine, version ?? "", events.Take(500));
        }

        /// <summary>Supprime le post-it du jour de ce patient seulement (sa ligne ; il quitte le post-it de la famille).</summary>
        public async Task DayPostItRemovePatient(int patientId)
        {
            if (!TryGetCaller(out _)) throw new HubException("Poste non identifié : reconnectez-vous.");
            if (patientId <= 0) throw new HubException("Patient inconnu.");
            var patients = await SmsMailGuardAsync(() => DayPostIts().RemovePatientAsync(patientId, DateTime.Today));
            await Clients.All.SendAsync("DayPostItChanged", patients);
        }

        /// <summary>Patients du jour sans post-it, pour en ajouter un au post-it ouvert (IME, consultation sans règlement…).</summary>
        public Task<List<EyeChat.SmsMail.DayPostItMember>> DayPostItTodayPatients()
            => SmsMailGuardAsync(() => DayPostIts().TodayPatientsAsync(DateTime.Today));

        public async Task DayPostItAddPerson(int patientId, int personId)
        {
            if (!TryGetCaller(out var caller)) throw new HubException("Poste non identifié : reconnectez-vous.");
            var patients = await SmsMailGuardAsync(() => DayPostIts().AddPersonAsync(patientId, personId, DateTime.Today, caller.Username));
            await Clients.All.SendAsync("DayPostItChanged", patients);
        }

        /// <summary>« RDV fixés ? » : le serveur cherche le prochain RDV de chaque membre et met « ok » quand il est trouvé.</summary>
        /// <summary>Prochains RDV des personnes du post-it du jour (déjà fixés ou fixés aujourd'hui).</summary>
        public async Task<List<EyeChat.SmsMail.DayPostItAppointment>> DayPostItAppointments(int patientId)
        {
            if (!TryGetCaller(out _)) throw new HubException("Poste non identifié : reconnectez-vous.");
            return await SmsMailGuardAsync(() => DayPostIts().AppointmentsAsync(patientId, DateTime.Today));
        }

        public async Task<List<EyeChat.SmsMail.DayPostItFixedCheck>> DayPostItCheckFixed(int patientId)
        {
            if (!TryGetCaller(out _)) throw new HubException("Poste non identifié : reconnectez-vous.");
            var (checks, patients) = await SmsMailGuardAsync(() => DayPostIts().CheckFixedAsync(patientId, DateTime.Today));
            if (checks.Any(c => c.Fixed)) await Clients.All.SendAsync("DayPostItChanged", patients);
            return checks;
        }

        // Les erreurs d'Access, d'OVH ou du serveur mail ne contiennent pas de données patient : elles sont transmises au poste.
        private T SmsMailGuard<T>(Func<T> action)
        {
            try { return action(); }
            catch (Exception ex) when (ex is not HubException) { throw SmsMailError(ex); }
        }

        private async Task<T> SmsMailGuardAsync<T>(Func<Task<T>> action)
        {
            try { return await action(); }
            catch (Exception ex) when (ex is not HubException) { throw SmsMailError(ex); }
        }

        private async Task SmsMailGuardAsync(Func<Task> action)
        {
            try { await action(); }
            catch (Exception ex) when (ex is not HubException) { throw SmsMailError(ex); }
        }

        private HubException SmsMailError(Exception ex)
        {
            _logger.LogWarning("SER32: SMS et mail ({Type}) : {Message}", ex.GetType().Name, ex.Message);
            return new HubException(ex switch
            {
                System.Security.Cryptography.CryptographicException => "Réglages SMS et mail du serveur illisibles (clés du serveur changées) : enregistrez-les à nouveau depuis un poste.",
                System.Data.Common.DbException => "Access a refusé la lecture de l'agenda : " + ex.Message.Trim(),
                _ => ex.Message
            });
        }

        /// <summary>Familles calculées par le serveur pour les patients d'un jour de rappels (vide si aucun calcul).</summary>
        public Task<List<EyeChat.SmsMail.FamilyMembershipDto>> SmsMailFamilies(List<int> patientIds)
        {
            if (patientIds is not { Count: > 0 } || patientIds.Count > 5000) return Task.FromResult(new List<EyeChat.SmsMail.FamilyMembershipDto>());
            return Task.Run(() => _families.Memberships(patientIds));
        }

        /// <summary>Réponse du poste à « Famille à vérifier » : gardée par le serveur, la question n'est plus posée.</summary>
        public Task<int> SmsMailFamilyAnswer(List<int> patientIds, bool together, string station)
        {
            if (patientIds is not { Count: >= 2 } || patientIds.Count > 50) return Task.FromResult(0);
            var author = "poste " + (string.IsNullOrWhiteSpace(station) ? "inconnu" : station.Trim()[..Math.Min(station.Trim().Length, 64)]);
            return _families.RecordAnswerAsync(patientIds, together, author);
        }

        /// <summary>Adresse du service de réponse « Confirmer / Annuler », ou vide s'il n'est pas configuré.</summary>
        public string SmsMailReplyLinkBase()
        {
            var config = _replies.Configuration();
            return config.RelayConfigured ? config.RelayUrl : string.Empty;
        }

        /// <summary>Crée le lien de réponse d'un rappel juste avant son envoi.</summary>
        public async Task<string> SmsMailCreateReplyLink(EyeChat.SmsMail.ReplyLinkRequest request)
        {
            try { return await _replies.Create().CreateAsync(request, Context.ConnectionAborted); }
            catch (InvalidOperationException ex) { throw new HubException(ex.Message); }
            catch (HttpRequestException ex)
            {
                _logger.LogWarning(ex, "SER34: service de réponse injoignable lors de la création d'un lien.");
                throw new HubException("Service de réponse injoignable : vérifiez son adresse dans l'administration et la connexion Internet du serveur.");
            }
        }
        public async Task<int> SmsMailImport(List<EyeChat.SmsMail.HistoryRecord> records, List<EyeChat.SmsMail.HistoryReservationKey> reservations)
        {
            var count = await _smsMailHistory.ImportAsync(records, reservations);
            if (records.Count > 0 || reservations.Count > 0)
                _logger.LogInformation("Historique SMS/mail importé depuis {Machine} : {Count} message(s) ajouté(s) sur {Records}, {Reservations} réservation(s).",
                    Context.GetHttpContext()?.Connection.RemoteIpAddress, count, records.Count, reservations.Count);
            return count;
        }

        /// <summary>Permet au poste de vérifier le mot de passe applicatif saisi (configurable côté serveur).</summary>
        public async Task<bool> VerifyApplicationPassword(string password)
        {
            if (_access.IsApplicationPasswordValid(password))
                return true;
            _logger.LogWarning("Mot de passe applicatif incorrect (connexion {ConnectionId}).", Context.ConnectionId);
            // Ralentit les essais en série.
            await Task.Delay(TimeSpan.FromSeconds(1));
            return false;
        }

        private string ToRelativeAvatar(string avatar)
        {
            if (string.IsNullOrWhiteSpace(avatar))
                return avatar;
            try
            {
                var uri = new Uri(avatar, UriKind.RelativeOrAbsolute);
                if (uri.IsAbsoluteUri)
                {
                    if (string.Equals(uri.Scheme, "ms-appx", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(uri.Scheme, "ms-appdata", StringComparison.OrdinalIgnoreCase))
                        return avatar;

                    return uri.PathAndQuery;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "SER10: Failed to normalize avatar path {Avatar}.", avatar);
            }
            return avatar;
        }

        private static List<string> ParseRooms(string rooms)
        {
            return string.IsNullOrWhiteSpace(rooms)
                ? new List<string>()
                : rooms.Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(r => r.Trim()).ToList();
        }

        // Appelées depuis les pages d'administration : même verrou que les appels du hub.
        internal static IReadOnlyList<UserInfo>? ApplyAdministrativeUserUpdate(KnownUser updated)
        {
            ChatHubStateFilter.Gate.Wait();
            try
            {
                if (!_usersLoaded)
                    return null;

                if (TryGetUserEntry(updated.Username, out var key, out var user))
                {
                    user.DisplayName = updated.DisplayName;
                    user.ColorUserName = updated.ColorUserName;
                    user.Rooms = ParseRooms(updated.Room);
                    user.Note = updated.Note;
                    user.Avatar = updated.Avatar;
                    user.IsOnline = updated.IsOnline;
                    AllUsers[key] = user;
                }

                foreach (var connectionId in ConnectedUsers.Keys.ToList())
                {
                    var connected = ConnectedUsers[connectionId];
                    if (!string.Equals(connected.Username, updated.Username, StringComparison.OrdinalIgnoreCase))
                        continue;
                    connected.DisplayName = updated.DisplayName;
                    connected.ColorUserName = updated.ColorUserName;
                    connected.Rooms = ParseRooms(updated.Room);
                    connected.Note = updated.Note;
                    connected.Avatar = updated.Avatar;
                    ConnectedUsers[connectionId] = connected;
                }

                return BaseUsers.Concat(AllUsers.Values).ToList();
            }
            finally
            {
                ChatHubStateFilter.Gate.Release();
            }
        }

        /// <summary>
        /// Utilisateurs de la configuration complète enregistrés depuis l'administration : ajoutés aux listes du hub (hors
        /// ligne s'ils ne sont pas connectés), avec le groupe Secrétariat. Renvoie la liste à diffuser aux postes.
        /// </summary>
        internal static IReadOnlyList<UserInfo>? ApplyImportedUsers(IReadOnlyList<KnownUser> users, IReadOnlyCollection<string> secretariat)
        {
            ChatHubStateFilter.Gate.Wait();
            try
            {
                if (!_usersLoaded)
                    return null;
                if (!GroupMembers.TryGetValue("A Tous", out var everyone)) GroupMembers["A Tous"] = everyone = new HashSet<string>();
                if (!GroupMembers.TryGetValue(SecretariatGroup, out var sec)) GroupMembers[SecretariatGroup] = sec = new HashSet<string>();
                foreach (var known in users)
                {
                    var isSec = secretariat.Contains(known.Username, StringComparer.OrdinalIgnoreCase);
                    if (TryGetUserEntry(known.Username, out var key, out var user))
                    {
                        user.DisplayName = known.DisplayName;
                        user.IsSecretariat = isSec;
                        AllUsers[key] = user;
                    }
                    else
                    {
                        AllUsers[known.Username] = new UserInfo
                        {
                            Username = known.Username, DisplayName = known.DisplayName, Avatar = known.Avatar, ColorUserName = known.ColorUserName,
                            Note = known.Note, IsOnline = false, IsSecretariat = isSec, Rooms = ParseRooms(known.Room),
                        };
                    }
                    everyone.Add(known.Username);
                    // Secrétariat par poste : l'appartenance du compte ne compte pas (recalculée d'après les postes).
                    if (!ChatServeur.Deployment.SecretariatPostes.Configured)
                    {
                        if (isSec) sec.Add(known.Username);
                        else if (FindMember(sec, known.Username) is { } member) sec.Remove(member);
                    }
                }
                return BaseUsers.Concat(AllUsers.Values).ToList();
            }
            finally
            {
                ChatHubStateFilter.Gate.Release();
            }
        }

        /// <summary>Le compte est-il connecté sur un poste ? (on ne supprime pas un compte en ligne)</summary>
        internal static bool IsUserConnected(string username)
        {
            ChatHubStateFilter.Gate.Wait();
            try { return TryGetConnectionEntry(username, out _, out var connections) && connections.Count > 0; }
            finally { ChatHubStateFilter.Gate.Release(); }
        }

        /// <summary>Compte supprimé depuis l'administration : retiré des listes du hub. Renvoie la liste à diffuser.</summary>
        internal static IReadOnlyList<UserInfo>? ApplyAdministrativeUserRemoval(string username)
        {
            ChatHubStateFilter.Gate.Wait();
            try
            {
                if (!_usersLoaded)
                    return null;
                if (TryGetUserEntry(username, out var key, out _))
                {
                    AllUsers.Remove(key);
                    _userToConnectionId.Remove(key);
                    foreach (var members in GroupMembers.Values)
                        if (FindMember(members, key) is { } member) members.Remove(member);
                }
                return BaseUsers.Concat(AllUsers.Values).ToList();
            }
            finally
            {
                ChatHubStateFilter.Gate.Release();
            }
        }

        internal static IReadOnlyList<UserInfo>? GetAuthoritativeUsers()
        {
            ChatHubStateFilter.Gate.Wait();
            try
            {
                return _usersLoaded ? BaseUsers.Concat(AllUsers.Values).ToList() : null;
            }
            finally
            {
                ChatHubStateFilter.Gate.Release();
            }
        }

        private string GetUsername()
        {
            return ConnectedUsers.TryGetValue(Context.ConnectionId, out var user)
                ? user.Username
                : "Unknown";
        }

        private void AddPatientLog(string patientId, string action, string details)
        {
            _db.PatientLogs.Add(new PatientLog
            {
                PatientId = patientId,
                Username = GetUsername(),
                Action = action,
                Details = details,
                Timestamp = DateTime.Now
            });
        }

        public override Task OnConnectedAsync()
        {
            return base.OnConnectedAsync();
        }

        public override async Task OnDisconnectedAsync(Exception? ex)
        {
            EnsureUsersLoaded();
            if (ConnectedUsers.Remove(Context.ConnectionId, out var user))
            {
                if (_userToConnectionId.TryGetValue(user.Username, out var connections))
                {
                    connections.Remove(Context.ConnectionId);
                    if (connections.Count == 0)
                    {
                        _userToConnectionId.Remove(user.Username);

                        user.IsOnline = false;
                        user.Rooms.Clear();
                        user.Status = string.Empty;
                        AllUsers[user.Username] = user;

                        var dbUser = await _db.KnownUsers.FirstOrDefaultAsync(u => u.Username == user.Username);
                        if (dbUser != null)
                        {
                            dbUser.ConnectionId = string.Empty;
                            dbUser.Room = "Hors ligne";
                            dbUser.IsOnline = false;
                            _db.KnownUsers.Update(dbUser);
                            await _db.SaveChangesAsync();
                        }

                        await Clients.All.SendAsync("UserDisconnected", user.Username);

                        var userList = BaseUsers.Concat(AllUsers.Values).ToList();
                        await Clients.All.SendAsync("UserListUpdated", userList);

                    }
                }
            }

            ConnectionWorkstations.Remove(Context.ConnectionId);
            RecomputeSecretariatMembers();
            await HandlePendingLoginDisconnectAsync(Context.ConnectionId);
            await base.OnDisconnectedAsync(ex);
        }

        // ---------- Secrétariat par poste ----------

        /// <summary>Le poste annonce son nom de configuration (« Sec 1 ») : le Secrétariat peut le suivre.</summary>
        /// <returns>Les réglages du poste décidés par le serveur (post-it du jour).</returns>
        public async Task<EyeChat.SmsMail.WorkstationPolicy> ReportWorkstation(string workstationName)
        {
            ConnectionWorkstations[Context.ConnectionId] = (workstationName ?? string.Empty).Trim();
            await ApplySecretariatAsync(Groups, Context.ConnectionId);
            return PolicyOf(Context.ConnectionId);
        }

        /// <summary>
        /// Le poste annonce sa configuration (nom, raccourcis d'examens) : la liste des postes de la page Configuration se complète
        /// ou se met à jour toute seule. Les réglages décidés sur le serveur ne sont pas touchés.
        /// </summary>
        public async Task ReportWorkstationSetup(EyeChat.SmsMail.WorkstationReport report)
        {
            if (report == null) return;
            if (ConnectedUsers.TryGetValue(Context.ConnectionId, out var user) && string.IsNullOrWhiteSpace(report.MachineName))
                report.MachineName = user.MachineName ?? "";
            var result = await new ChatServeur.Deployment.DeploymentEditor(_db).ReportWorkstationAsync(report);
            if (result.Length > 0) _logger.LogInformation("Configuration : poste {Poste} {Result} (annoncé à la connexion).",
                string.IsNullOrWhiteSpace(report.WorkstationName) ? report.MachineName : report.WorkstationName, result);
        }

        private static EyeChat.SmsMail.WorkstationPolicy PolicyOf(string connectionId)
            => ChatServeur.Deployment.SecretariatPostes.PolicyFor(ConnectionWorkstations.GetValueOrDefault(connectionId),
                ConnectedUsers.TryGetValue(connectionId, out var user) ? user.MachineName : null);

        /// <summary>Réglages des postes changés dans l'administration : chaque poste connecté reçoit les siens.</summary>
        internal static async Task PushPoliciesAsync(IHubClients clients)
        {
            foreach (var connectionId in ConnectedUsers.Keys.ToList())
                await clients.Client(connectionId).SendAsync("WorkstationPolicyChanged", PolicyOf(connectionId));
        }

        private static bool OnSecretariatPoste(string connectionId)
            => ConnectedUsers.TryGetValue(connectionId, out var user)
               && ChatServeur.Deployment.SecretariatPostes.Matches(ConnectionWorkstations.GetValueOrDefault(connectionId), user.MachineName);

        /// <summary>
        /// Connexions qui reçoivent les messages du Secrétariat : les postes cochés « Secrétariat » s'il y en a, sinon les postes
        /// où est connecté un membre du groupe Secrétariat.
        /// </summary>
        internal static HashSet<string> SecretariatConnections()
        {
            if (ChatServeur.Deployment.SecretariatPostes.Configured)
                return ConnectedUsers.Keys.Where(OnSecretariatPoste).ToHashSet(StringComparer.Ordinal);
            var members = GroupMembers.TryGetValue(SecretariatGroup, out var m) ? m : new HashSet<string>();
            return ConnectedUsers.Where(c => members.Contains(c.Value.Username, StringComparer.OrdinalIgnoreCase))
                .Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        }

        /// <summary>Membres du Secrétariat = utilisateurs connectés sur un poste coché (quand des postes sont cochés).</summary>
        private static void RecomputeSecretariatMembers()
        {
            if (!ChatServeur.Deployment.SecretariatPostes.Configured) return;
            GroupMembers[SecretariatGroup] = ConnectedUsers.Where(c => OnSecretariatPoste(c.Key)).Select(c => c.Value.Username)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        private static async Task ApplySecretariatAsync(IGroupManager groups, string connectionId)
        {
            if (!ChatServeur.Deployment.SecretariatPostes.Configured) return;
            if (OnSecretariatPoste(connectionId)) await groups.AddToGroupAsync(connectionId, SecretariatGroup);
            else await groups.RemoveFromGroupAsync(connectionId, SecretariatGroup);
            RecomputeSecretariatMembers();
        }

        /// <summary>Postes cochés changés dans l'administration : chaque poste connecté entre ou sort du Secrétariat.</summary>
        internal static async Task ReapplySecretariatAsync(IGroupManager groups)
        {
            foreach (var connectionId in ConnectedUsers.Keys.ToList())
                await ApplySecretariatAsync(groups, connectionId);
        }

        private async Task HandlePendingLoginDisconnectAsync(string connectionId)
        {
            var requesterMatches = PendingLoginRequests.Values
                .Where(r => string.Equals(r.RequestingConnectionId, connectionId, StringComparison.Ordinal))
                .ToList();

            foreach (var request in requesterMatches)
            {
                PendingLoginRequests.Remove(request.RequestId);
                if (request.ExistingConnectionIds.Count > 0)
                {
                    await Clients.Clients(request.ExistingConnectionIds)
                        .SendAsync("LoginConflictResolved", request.RequestId, request.Username, "canceled");
                }
            }

            var existingMatches = PendingLoginRequests.Values
                .Where(r => r.ExistingConnectionIds.Contains(connectionId))
                .ToList();

            foreach (var request in existingMatches)
            {
                request.ExistingConnectionIds.Remove(connectionId);
                if (request.ExistingConnectionIds.Count == 0 && !request.ApprovedByExisting)
                {
                    request.ApprovedByExisting = true;
                    await Clients.Client(request.RequestingConnectionId)
                        .SendAsync("LoginConflictApproved", request.RequestId, request.Username);
                }
            }
        }

        private async Task RegisterUserCoreAsync(string username, string avatar, string room, string color, string machineName)
        {
            avatar = ToRelativeAvatar(avatar);
            if (string.IsNullOrWhiteSpace(avatar))
                avatar = "/Assets/utilisateur.png";
            EnsureUsersLoaded();
            _logger.LogInformation("RegisterUser invoked for {Username}.", username);

            // La salle affichée est celle du poste qui vient de se connecter, et elle remplace l'ancienne.
            // Avant, elle s'ajoutait aux précédentes : après un changement de poste, la personne
            // apparaissait dans « Salle 1, Salle 3 », ou encore « 👻👻👻 » si l'ancien poste était en veille.
            // Un poste sans salle configurée affiche son nom de poste plutôt qu'un libellé vide.
            var location = !string.IsNullOrWhiteSpace(room) ? room.Trim() : machineName;
            var rooms = new List<string> { location };

            var dbUser = await _db.KnownUsers.FirstOrDefaultAsync(u => u.Username == username);
            var isNewUser = dbUser == null;
            if (isNewUser)
            {
                dbUser = new KnownUser { Username = username };
                _db.KnownUsers.Add(dbUser);
            }
            var persistedUser = dbUser!;

            var displayName = isNewUser || string.IsNullOrWhiteSpace(persistedUser.DisplayName)
                ? username
                : persistedUser.DisplayName;
            var userColor = isNewUser || string.IsNullOrWhiteSpace(persistedUser.ColorUserName)
                ? color
                : persistedUser.ColorUserName;
            var note = isNewUser ? string.Empty : persistedUser.Note ?? string.Empty;

            var user = new UserInfo
            {
                ConnectionId = Context.ConnectionId,
                Username = username,
                Avatar = avatar,
                Rooms = rooms,
                DisplayName = displayName,
                ColorUserName = userColor,
                MachineName = machineName,
                IsOnline = true,
                Status = string.Empty,
                Note = note
            };

            ConnectedUsers[Context.ConnectionId] = user;
            Context.Items[IdentityItem] = user;
            if (!_userToConnectionId.TryGetValue(username, out var set))
            {
                set = new HashSet<string>();
                _userToConnectionId[username] = set;
            }
            set.Add(Context.ConnectionId);
            AllUsers[username] = user;

            persistedUser.ConnectionId = Context.ConnectionId;
            persistedUser.Avatar = avatar;
            persistedUser.Room = string.Join(",", user.Rooms);
            persistedUser.DisplayName = displayName;
            persistedUser.ColorUserName = userColor;
            persistedUser.IsOnline = true;
            persistedUser.Note = note;
            await _db.SaveChangesAsync();

            await Groups.AddToGroupAsync(Context.ConnectionId, "A Tous");
            if (!GroupMembers.ContainsKey("A Tous"))
                GroupMembers["A Tous"] = new HashSet<string>();
            GroupMembers["A Tous"].Add(username);

            var groups = await _db.GroupMemberships
                .Where(g => g.Username == username)
                .Select(g => g.GroupName)
                .ToListAsync();

            foreach (var group in groups)
            {
                // Secrétariat par poste : l'appartenance du compte ne compte plus.
                if (ChatServeur.Deployment.SecretariatPostes.Configured && string.Equals(group, SecretariatGroup, StringComparison.OrdinalIgnoreCase))
                    continue;
                await Groups.AddToGroupAsync(Context.ConnectionId, group);
                if (!GroupMembers.ContainsKey(group))
                    GroupMembers[group] = new HashSet<string>();
                GroupMembers[group].Add(username);
            }
            await ApplySecretariatAsync(Groups, Context.ConnectionId);

            await Clients.All.SendAsync("UserConnected", user);

            var userList = BaseUsers.Concat(AllUsers.Values).ToList();

            await Clients.All.SendAsync("UserListUpdated", userList);
        }

        public async Task RegisterUser(string username, string avatar, string room, string color, string machineName)
        {
            username = username?.Trim() ?? string.Empty;
            var hasMachineName = !string.IsNullOrWhiteSpace(machineName);
            machineName = hasMachineName ? machineName!.Trim() : "ce poste";

            if (string.IsNullOrWhiteSpace(username))
            {
                _logger.LogWarning("SER14: Attempt to register user with empty username.");
                return;
            }

            try
            {
                EnsureUsersLoaded();

                // « marie » et « Marie » désignent le même compte : on garde l'orthographe connue,
                // sinon une prise de relais créerait un doublon dans la liste et dans la base.
                if (TryGetUserEntry(username, out var knownKey, out _))
                    username = knownKey;

                if (TryGetConnectionEntry(username, out var existingKey, out var existingConnections))
                {
                    var otherConnections = existingConnections.Where(id => id != Context.ConnectionId).ToList();

                    // Après une coupure réseau, le poste se reconnecte avec une nouvelle connexion alors que
                    // le serveur garde l'ancienne jusqu'à 30 s. Ce n'est pas un autre poste : pas de demande.
                    var sameMachineConnections = otherConnections
                        .Where(id => hasMachineName &&
                                     ConnectedUsers.TryGetValue(id, out var info) &&
                                     string.Equals(info.MachineName, machineName, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    if (sameMachineConnections.Count > 0)
                    {
                        _logger.LogInformation("Reconnexion de {Username} depuis {Machine} : ancienne connexion remplacée.", username, machineName);
                        DetachConnections(username, sameMachineConnections);
                        otherConnections = otherConnections.Except(sameMachineConnections).ToList();
                        // Connexion morte : le message se perd. Deuxième fenêtre EyeChat ouverte : elle se déconnecte.
                        await Clients.Clients(sameMachineConnections)
                            .SendAsync("ForceLogout", "Compte ouvert dans une autre fenêtre de ce poste.");
                    }

                    if (otherConnections.Count > 0)
                    {
                        var existingMachineName = otherConnections
                            .Select(id => ConnectedUsers.TryGetValue(id, out var info) ? info.MachineName : string.Empty)
                            .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? "un autre poste";

                        var requestId = Guid.NewGuid().ToString("N");
                        var request = new PendingLoginRequest
                        {
                            RequestId = requestId,
                            Username = username,
                            Avatar = avatar,
                            Room = room,
                            Color = color,
                            MachineName = machineName,
                            RequestingConnectionId = Context.ConnectionId,
                            ExistingMachineName = existingMachineName
                        };
                        request.ExistingConnectionIds.AddRange(otherConnections);
                        PendingLoginRequests[requestId] = request;

                        await Clients.Client(Context.ConnectionId)
                            .SendAsync("LoginConflictPending", requestId, username, existingMachineName, LoginConflictDelaySeconds);
                        await Clients.Clients(otherConnections)
                            .SendAsync("LoginConflictRequested", requestId, username, machineName, LoginConflictDelaySeconds);
                        return;
                    }

                    _userToConnectionId[existingKey] = new HashSet<string>();
                }

                await RegisterUserCoreAsync(username, avatar, room, color, machineName);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "SER11: Failed to register user {Username}.", username);
                throw;
            }
        }

        public async Task RespondToLoginConflict(string requestId, bool approve)
        {
            if (!PendingLoginRequests.TryGetValue(requestId, out var request))
                return;

            var elapsed = DateTime.UtcNow - request.CreatedAtUtc;
            var isRequester = string.Equals(Context.ConnectionId, request.RequestingConnectionId, StringComparison.Ordinal);
            var isExisting = request.ExistingConnectionIds.Contains(Context.ConnectionId);

            if (!isRequester && !isExisting)
                return;

            if (isExisting)
            {
                if (elapsed > TimeSpan.FromSeconds(LoginConflictDelaySeconds))
                {
                    await Clients.Client(Context.ConnectionId)
                        .SendAsync("LoginConflictTimedOut", request.RequestId, request.Username);
                    return;
                }

                if (approve)
                {
                    request.ApprovedByExisting = true;
                    await Clients.Client(request.RequestingConnectionId)
                        .SendAsync("LoginConflictApproved", request.RequestId, request.Username);
                    await Clients.Clients(request.ExistingConnectionIds)
                        .SendAsync("LoginConflictResolved", request.RequestId, request.Username, "approved");
                    return;
                }

                PendingLoginRequests.Remove(request.RequestId);
                await Clients.Client(request.RequestingConnectionId)
                    .SendAsync("LoginConflictDenied", request.RequestId, request.Username);
                await Clients.Clients(request.ExistingConnectionIds)
                    .SendAsync("LoginConflictResolved", request.RequestId, request.Username, "denied");
                return;
            }

            if (elapsed < TimeSpan.FromSeconds(LoginConflictDelaySeconds))
            {
                await Clients.Client(request.RequestingConnectionId)
                    .SendAsync("LoginConflictTooEarly", request.RequestId, LoginConflictDelaySeconds);
                return;
            }

            if (approve)
            {
                PendingLoginRequests.Remove(request.RequestId);
                await TakeOverAccountAsync(request);
                await Clients.Clients(request.ExistingConnectionIds)
                    .SendAsync("LoginConflictResolved", request.RequestId, request.Username, "approved");
                await Clients.Client(request.RequestingConnectionId)
                    .SendAsync("LoginConflictApproved", request.RequestId, request.Username);
                return;
            }

            PendingLoginRequests.Remove(request.RequestId);
            await Clients.Client(request.RequestingConnectionId)
                .SendAsync("LoginConflictDenied", request.RequestId, request.Username);
            await Clients.Clients(request.ExistingConnectionIds)
                .SendAsync("LoginConflictResolved", request.RequestId, request.Username, "denied");
        }

        public async Task CompleteLoginAfterApproval(string requestId)
        {
            if (!PendingLoginRequests.TryGetValue(requestId, out var request))
                return;

            if (!request.ApprovedByExisting)
                return;

            if (!string.Equals(request.RequestingConnectionId, Context.ConnectionId, StringComparison.Ordinal))
                return;

            PendingLoginRequests.Remove(request.RequestId);
            await TakeOverAccountAsync(request);
            await Clients.Clients(request.ExistingConnectionIds)
                .SendAsync("LoginConflictResolved", request.RequestId, request.Username, "approved");
        }

        // Le nouveau poste est enregistré AVANT que l'ancien soit déconnecté : sinon la déconnexion
        // de l'ancien poste pouvait passer le compte « hors ligne » pendant que le nouveau s'enregistrait.
        // L'ancien poste est retiré tout de suite du compte : il ne reçoit plus les messages privés,
        // même s'il tarde à traiter la demande de déconnexion (veille, réseau lent).
        private async Task TakeOverAccountAsync(PendingLoginRequest request)
        {
            await RegisterUserCoreAsync(request.Username, request.Avatar, request.Room, request.Color, request.MachineName);
            DetachConnections(request.Username, request.ExistingConnectionIds);

            if (request.ExistingConnectionIds.Count == 0)
                return;

            var reason = $"Connexion ouverte sur {request.MachineName}.";
            await Clients.Clients(request.ExistingConnectionIds).SendAsync("ForceLogout", reason);
        }

        // Retire des connexions du compte sans le marquer hors ligne. Leur déconnexion ultérieure
        // (OnDisconnectedAsync) ne les retrouvera plus et ne touchera donc pas au nouveau poste.
        private static void DetachConnections(string username, IEnumerable<string> connectionIds)
        {
            foreach (var connectionId in connectionIds.ToList())
            {
                ConnectedUsers.Remove(connectionId);
                if (TryGetConnectionEntry(username, out _, out var connections))
                    connections.Remove(connectionId);
            }
        }

        public async Task UpdateUserStatus(string username, string status)
        {
            EnsureUsersLoaded();

            if (!ConnectedUsers.TryGetValue(Context.ConnectionId, out var user))
            {
                _logger.LogWarning("SER15: Status update ignored - connection not registered.");
                return;
            }

            if (!string.Equals(user.Username, username, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("SER16: Status update ignored for mismatched user {Username}.", username);
                return;
            }

            user.Status = status?.Trim() ?? string.Empty;
            AllUsers[user.Username] = user;

            var userList = BaseUsers.Concat(AllUsers.Values).ToList();
            await Clients.All.SendAsync("UserListUpdated", userList);
        }

        public async Task<int> GetIdleRoomTimeoutSeconds()
        {
            var timeout = await _db.ServerConfigs.AsNoTracking()
                .Select(config => (int?)config.IdleRoomTimeoutSeconds)
                .SingleOrDefaultAsync();
            return Math.Clamp(timeout ?? 180, 1, 86400);
        }

        public async Task UpdateIdleState(string username, bool isAway, string activeRoom)
        {
            EnsureUsersLoaded();
            if (!ConnectedUsers.TryGetValue(Context.ConnectionId, out var user) ||
                !string.Equals(user.Username, username, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("SER19: Idle update ignored for unregistered or mismatched user {Username}.", username);
                return;
            }

            user.Status = isAway ? "Absent 👻" : string.Empty;
            user.Rooms = new List<string> { isAway ? "👻👻👻" : activeRoom?.Trim() ?? string.Empty };
            AllUsers[user.Username] = user;
            await Clients.All.SendAsync("UserListUpdated", BaseUsers.Concat(AllUsers.Values).ToList());
        }


        // L'expéditeur est celui de la connexion : un poste ne peut plus écrire au nom d'un collègue.
        public async Task SendMessage(string sender, string room, string destinataire, string content, string avatar, DateTime timestamp)
        {
            if (!TryGetCaller(out var caller))
            {
                _logger.LogWarning("Message ignoré : la connexion {ConnectionId} n'est pas enregistrée.", Context.ConnectionId);
                return;
            }
            if (!string.Equals(sender, caller.Username, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("Expéditeur « {Claimed} » remplacé par « {Actual} ».", sender, caller.Username);
                sender = caller.Username;
            }
            await SendMessageCoreAsync(sender, room, destinataire, content, avatar);
        }

        private const string CallerItem = "EyeChat.Caller";

        /// <summary>
        /// Compte enregistré sur cette connexion, gardé même si la connexion est retirée du compte (reconnexion du même poste
        /// après un verrouillage de Windows, prise de relais) : le poste reste identifié pour le post-it au lieu de
        /// « Poste non identifié » en boucle.
        /// </summary>
        private const string IdentityItem = "EyeChat.Identity";

        /// <summary>Nom du poste de la connexion (télémétrie des actions), ou « (poste non identifié) ».</summary>
        internal static string CallerMachine(HubCallerContext context)
        {
            if (context.Items.TryGetValue(IdentityItem, out var identity) && identity is UserInfo user && !string.IsNullOrWhiteSpace(user.MachineName))
                return user.MachineName;
            return ConnectedUsers.TryGetValue(context.ConnectionId, out var connected) && !string.IsNullOrWhiteSpace(connected.MachineName)
                ? connected.MachineName : "(poste non identifié)";
        }

        /// <summary>Lectures longues hors du verrou commun : le poste appelant est noté (sous le verrou) avant l'appel.</summary>
        internal static void RememberCaller(HubCallerContext context)
            => context.Items[CallerItem] = ConnectedUsers.TryGetValue(context.ConnectionId, out var user) ? user : null;

        internal static void ForgetCaller(HubCallerContext context) => context.Items.Remove(CallerItem);

        private bool TryGetCaller(out UserInfo caller)
        {
            if (Context.Items.TryGetValue(CallerItem, out var remembered))
            {
                Context.Items.Remove(CallerItem);
                if (remembered is UserInfo known) { caller = known; return true; }
            }
            if (ConnectedUsers.TryGetValue(Context.ConnectionId, out caller!)) return true;
            if (Context.Items.TryGetValue(IdentityItem, out var identity) && identity is UserInfo registered) { caller = registered; return true; }
            return false;
        }

        private async Task SendMessageCoreAsync(string sender, string room, string destinataire, string content, string avatar)
        {
            avatar = ToRelativeAvatar(avatar);
            var timestamp = DateTime.Now;
            var message = new ChatMessage
            {
                Sender = sender,
                Destinataire = destinataire,
                Room = room,
                Content = content,
                Avatar = avatar,
                Timestamp = timestamp,
                IsDeleted = false
            };

            _db.Messages.Add(message);
            await _db.SaveChangesAsync();

            if (destinataire == IdeasUser)
            {
                // Privé : seulement les postes de l'auteur.
                ChatServeur.Diagnostics.ServerTelemetry.Record(EyeChat.Telemetry.TelemetryKinds.Usage, "idee.message");
                var mine = ConnectionsOf(sender);
                if (!mine.Contains(Context.ConnectionId)) mine.Add(Context.ConnectionId);
                await Clients.Clients(mine).SendAsync("ReceiveMessage", message.Id, sender, room, destinataire, content, avatar, timestamp);
            }
            else if (destinataire == "A Tous")
            {
                await Clients.All.SendAsync("ReceiveMessage", message.Id, sender, room, destinataire, content, avatar, timestamp);
            }
            else if (destinataire == "Secrétariat")
            {
                // Destinataires calculés à chaque message d'après l'état du serveur (postes cochés, ou membres du groupe), et non
                // d'après le groupe SignalR : celui-ci n'était pas mis à jour pour les postes déjà connectés quand on cochait
                // « Secrétariat » dans Configuration (rien reçu), ni quand on le décochait (message reçu en double).
                var targets = SecretariatConnections();
                targets.Add(Context.ConnectionId); // l'auteur voit son message, une seule fois
                await Clients.Clients(targets.ToList()).SendAsync("ReceiveMessage", message.Id, sender, room, destinataire, content, avatar, timestamp);
            }
            else if (_userToConnectionId.TryGetValue(destinataire, out var targetConnectionIds))
            {
                await Clients.Clients(targetConnectionIds).SendAsync("ReceiveMessage", message.Id, sender, room, destinataire, content, avatar, timestamp);
                await Clients.Caller.SendAsync("ReceiveMessage", message.Id, sender, room, destinataire, content, avatar, timestamp);
            }
            else
            {
                await Clients.Group(destinataire).SendAsync("ReceiveMessage", message.Id, sender, room, destinataire, content, avatar, timestamp);
                await Clients.Caller.SendAsync("ReceiveMessage", message.Id, sender, room, destinataire, content, avatar, timestamp);
            }
            _logger.LogInformation("Message sent from {Sender} to {Recipient} in room {Room}.", sender, destinataire, room);
        }

        public async Task GenerateSampleMessages()
        {
            EnsureUsersLoaded();

            var username = GetUsername();
            if (string.Equals(username, "Unknown", StringComparison.OrdinalIgnoreCase))
                return;

            var userAvatar = "ms-appx:///Assets/utilisateur.png";
            var userRoom = "A Tous";

            if (ConnectedUsers.TryGetValue(Context.ConnectionId, out var caller))
            {
                if (!string.IsNullOrWhiteSpace(caller.Avatar))
                    userAvatar = caller.Avatar;

                var firstRoom = caller.Rooms.FirstOrDefault(r => !string.Equals(r, "Hors ligne", StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(firstRoom))
                    userRoom = firstRoom;
            }
            else if (AllUsers.TryGetValue(username, out var known))
            {
                if (!string.IsNullOrWhiteSpace(known.Avatar))
                    userAvatar = known.Avatar;

                var firstRoom = known.Rooms.FirstOrDefault(r => !string.Equals(r, "Hors ligne", StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(firstRoom))
                    userRoom = firstRoom;
            }

            userAvatar = ToRelativeAvatar(userAvatar);
            var secretariatAvatar = ToRelativeAvatar(BaseUsers.FirstOrDefault(u => u.Username == "Secrétariat")?.Avatar ?? "ms-appx:///Assets/secretaria.png");

            var messages = new List<(string Sender, string Room, string Dest, string Content, string Avatar)>
            {
                (username, userRoom, "A Tous", "Bonjour à tous, ceci est un message de démonstration.", userAvatar),
                (username, userRoom, "A Tous", "Utilisez l'icône « + » pour ajouter un patient au planning.", userAvatar),
                (username, userRoom, "A Tous", "Pour mettre votre en-tête, appuyez sur la touche [[F5]].", userAvatar),
                ("Secrétariat", "Secrétariat", "A Tous", "Pensez à prévenir l'équipe lorsqu'un examen est terminé.", secretariatAvatar),
                (username, userRoom, "A Tous", "Sélectionnez un destinataire pour envoyer un message privé.", userAvatar),
                ("Secrétariat", "Secrétariat", "A Tous", "Tapez /clearallmessageday pour remettre le fil à zéro.", secretariatAvatar)
            };

            foreach (var (sender, room, destinataire, content, avatar) in messages)
            {
                await SendMessageCoreAsync(sender, room, destinataire, content, avatar);
            }
        }

        public async Task CallUser(string caller, string room, string destinataire)
        {
            if (_userToConnectionId.TryGetValue(destinataire, out var targetConnectionIds))
            {
                await Clients.Clients(targetConnectionIds).SendAsync("ReceiveCall", caller, room);
            }
        }

        public async Task JoinRoom(string roomName)
        {
            if (string.IsNullOrWhiteSpace(roomName) ||
                !ConnectedUsers.TryGetValue(Context.ConnectionId, out var caller))
                return;
            var username = caller.Username;

            if (!GroupMembers.ContainsKey(roomName))
                GroupMembers[roomName] = new HashSet<string>();

            GroupMembers[roomName].Add(username);

            await Groups.AddToGroupAsync(Context.ConnectionId, roomName);

            if (ConnectedUsers.TryGetValue(Context.ConnectionId, out var user))
            {
                if (!user.Rooms.Contains(roomName))
                    user.Rooms.Add(roomName);
                AllUsers[user.Username] = user;
                var userList = BaseUsers.Concat(AllUsers.Values).ToList();
                await Clients.All.SendAsync("UserListUpdated", userList);
            }
        }

        public async Task<string> JoinProtectedGroup(string groupName, string password)
        {
            if (!ConnectedUsers.TryGetValue(Context.ConnectionId, out var caller))
                return "not-registered";
            var username = caller.Username;

            var group = await _db.SecureGroups.FirstOrDefaultAsync(g => g.Name == groupName);

            if (group == null)
            {
                return "not-found";
            }
            else
            {
                if (group.IsPublic)
                    return "use-joingroup-command";
                if (VerifyPassword(password, group.PasswordHash))
                {
                    var alreadyIn = await _db.GroupMemberships.AnyAsync(g => g.Username == username && g.GroupName == groupName);
                    if (!alreadyIn)
                        _db.GroupMemberships.Add(new GroupMembership { Username = username, GroupName = groupName });

                    await _db.SaveChangesAsync();
                    await Groups.AddToGroupAsync(Context.ConnectionId, groupName);
                    if (!GroupMembers.ContainsKey(groupName))
                        GroupMembers[groupName] = new HashSet<string>();
                    GroupMembers[groupName].Add(username);
                    if (ConnectedUsers.TryGetValue(Context.ConnectionId, out var user))
                    {
                        if (!user.Rooms.Contains(groupName))
                            user.Rooms.Add(groupName);
                        AllUsers[user.Username] = user;
                        var userList = BaseUsers.Concat(AllUsers.Values).ToList();
                        await Clients.All.SendAsync("UserListUpdated", userList);
                    }
                    return "joined";
                }
                else
                {
                    return "wrong_password";
                }
            }
        }

        public async Task SendToRoom(string roomName, string username, string message)
        {
            await Clients.Group(roomName).SendAsync("ReceiveMessage", username, message);
        }

        private List<string> GetGroupMembers(string groupName)
        {
            if (GroupMembers.TryGetValue(groupName, out var members))
            {
                return members.ToList();
            }
            return new List<string>();
        }

        public async Task<List<ChatMessage>> GetTodayMessages(string username)
        {
            var today = DateTime.Today;
            var tomorrow = today.AddDays(1);
            var ideasSince = today.AddDays(-IdeasDays);

            // Messages du jour, plus le fil EyeIdée des derniers mois (il n'est pas remis à zéro chaque jour).
            return await _db.Messages
                .Where(m => !m.IsDeleted &&
                            (((m.Sender == username || m.Destinataire == username || m.Destinataire == "A Tous") &&
                              m.Timestamp >= today && m.Timestamp < tomorrow)
                             || (((m.Destinataire == IdeasUser && m.Sender == username) || (m.Sender == IdeasUser && m.Destinataire == username))
                                 && m.Timestamp >= ideasSince && m.Timestamp < tomorrow)))
                .OrderBy(m => m.Timestamp)
                .ToListAsync();
        }

        public async Task<List<ChatMessage>> GetMessagesForDate(string username, DateTime date)
        {
            var day = date.Date;
            var nextDay = day.AddDays(1);

            return await _db.Messages
                .Where(m => !m.IsDeleted &&
                            (m.Sender == username || m.Destinataire == username || m.Destinataire == "A Tous") &&
                            m.Timestamp >= day && m.Timestamp < nextDay)
                .OrderBy(m => m.Timestamp)
                .ToListAsync();
        }

        public async Task DeleteMessage(int id)
        {
            if (!TryGetCaller(out var caller))
                return;
            _logger.LogInformation("Message {Id} supprimé par {User}.", id, caller.Username);
            var message = await _db.Messages.FindAsync(id);
            if (message != null)
            {
                message.IsDeleted = true;
                _db.Messages.Update(message);
                await _db.SaveChangesAsync();
                await Clients.All.SendAsync("MessageDeleted", id);
            }
        }

        public async Task ClearTodayMessages()
        {
            if (!TryGetCaller(out var caller))
                return;
            _logger.LogInformation("Messages du jour effacés par {User}.", caller.Username);
            var today = DateTime.Today;
            var tomorrow = today.AddDays(1);
            var messages = await _db.Messages
                .Where(m => !m.IsDeleted && m.Timestamp >= today && m.Timestamp < tomorrow && m.Destinataire != IdeasUser && m.Sender != IdeasUser)
                .ToListAsync();

            if (!messages.Any())
                return;

            foreach (var message in messages)
            {
                message.IsDeleted = true;
            }

            _db.Messages.UpdateRange(messages);
            await _db.SaveChangesAsync();

            foreach (var message in messages)
            {
                await Clients.All.SendAsync("MessageDeleted", message.Id);
            }
        }

        public async Task SetRoomName(string roomName)
        {
            EnsureUsersLoaded();
            if (ConnectedUsers.TryGetValue(Context.ConnectionId, out var user))
            {
                user.Rooms = new List<string> { roomName };
                AllUsers[user.Username] = user;

                var dbUser = await _db.KnownUsers.FirstOrDefaultAsync(u => u.Username == user.Username);
                if (dbUser != null)
                {
                    dbUser.Room = string.Join(",", user.Rooms);
                    _db.KnownUsers.Update(dbUser);
                    await _db.SaveChangesAsync();
                }

                var userList = BaseUsers.Concat(AllUsers.Values).ToList();
                await Clients.All.SendAsync("UserListUpdated", userList);
            }
        }

        public async Task SetColorUserName(string color)
        {
            EnsureUsersLoaded();
            if (ConnectedUsers.TryGetValue(Context.ConnectionId, out var user))
            {
                user.ColorUserName = color;
                AllUsers[user.Username] = user;

                var dbUser = await _db.KnownUsers.FirstOrDefaultAsync(u => u.Username == user.Username);
                if (dbUser != null)
                {
                    dbUser.ColorUserName = color;
                    _db.KnownUsers.Update(dbUser);
                    await _db.SaveChangesAsync();
                }

                var userList = BaseUsers.Concat(AllUsers.Values).ToList();
                await Clients.All.SendAsync("UserListUpdated", userList);
            }
        }

        public async Task SetAvatar(string avatar)
        {
            avatar = ToRelativeAvatar(avatar);
            EnsureUsersLoaded();
            if (ConnectedUsers.TryGetValue(Context.ConnectionId, out var user))
            {
                user.Avatar = avatar;
                AllUsers[user.Username] = user;

                var dbUser = await _db.KnownUsers.FirstOrDefaultAsync(u => u.Username == user.Username);
                if (dbUser != null)
                {
                    dbUser.Avatar = avatar;
                    _db.KnownUsers.Update(dbUser);
                    await _db.SaveChangesAsync();
                }

                await _db.Messages
                    .Where(m => m.Sender == user.Username)
                    .ExecuteUpdateAsync(s => s.SetProperty(m => m.Avatar, avatar));

                var userList = BaseUsers.Concat(AllUsers.Values).ToList();
                await Clients.All.SendAsync("UserListUpdated", userList);
            }
        }

        public async Task<string> UploadAvatar(string fileName, string base64)
        {
            if (!AvatarUpload.TryDecode(base64, out var bytes, out var extension, out var error))
            {
                _logger.LogWarning("Avatar refusé pour {User} ({FileName}) : {Reason}", GetUsername(), fileName, error);
                throw new HubException(error);
            }

            var path = await AvatarStorage.SaveAsync(AvatarStorage.Folder(AppContext.BaseDirectory), bytes, extension);
            _logger.LogInformation("Avatar importé par {User} : {Path} ({Size} octets).", GetUsername(), path, bytes.Length);
            return path;
        }

        public Task<List<string>> GetAvailableAvatars()
            => Task.FromResult(AvatarStorage.List(AvatarStorage.Folder(AppContext.BaseDirectory), _env.WebRootPath));

        public async Task SaveUserSettings(string username, string json)
        {
            var setting = await _db.UserSettings.FirstOrDefaultAsync(s => s.Username == username);
            if (setting == null)
            {
                setting = new UserSetting { Username = username };
                _db.UserSettings.Add(setting);
            }

            setting.SettingsJson = json;
            await _db.SaveChangesAsync();

            await Clients.Others.SendAsync("UserSettingsUpdated", username, json);
        }

        public async Task<string?> GetUserSettings(string username)
        {
            var setting = await _db.UserSettings.FirstOrDefaultAsync(s => s.Username == username);
            return setting?.SettingsJson;
        }

        public async Task<Dictionary<string, string>> GetMissingUserSettings(IEnumerable<string> knownUsers)
        {
            return await _db.UserSettings
                .Where(s => !knownUsers.Contains(s.Username))
                .ToDictionaryAsync(s => s.Username, s => s.SettingsJson);
        }

        public Task<List<UserInfo>> GetAllUsers()
        {
            EnsureUsersLoaded();
            var userList = BaseUsers.Concat(AllUsers.Values).ToList();
            return Task.FromResult(userList);
        }

        public async Task ImportConfiguredUsers(IEnumerable<UserInfo> users, string applicationPassword)
        {
            if (!_access.IsApplicationPasswordValid(applicationPassword))
                throw new HubException("Mot de passe de l’application incorrect.");

            EnsureUsersLoaded();
            var imported = users
                .Where(user => !string.IsNullOrWhiteSpace(user.Username) && !IsProtectedUser(user.Username))
                .GroupBy(user => user.Username.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToList();

            foreach (var user in imported)
            {
                var requestedUsername = user.Username.Trim();
                var dbUser = await _db.KnownUsers
                    .FirstOrDefaultAsync(item => item.Username.ToLower() == requestedUsername.ToLower());
                if (dbUser == null)
                {
                    dbUser = new KnownUser { Username = requestedUsername };
                    _db.KnownUsers.Add(dbUser);
                }

                var username = dbUser.Username;

                dbUser.DisplayName = string.IsNullOrWhiteSpace(user.DisplayName) ? username : user.DisplayName;
                dbUser.Avatar = ToRelativeAvatar(user.Avatar);
                dbUser.ColorUserName = user.ColorUserName ?? string.Empty;
                dbUser.Note = user.Note ?? string.Empty;

                if (TryGetUserEntry(username, out var actualKey, out var existingUser))
                {
                    existingUser.DisplayName = dbUser.DisplayName;
                    existingUser.Avatar = dbUser.Avatar;
                    existingUser.ColorUserName = dbUser.ColorUserName;
                    existingUser.Note = dbUser.Note;
                    existingUser.IsSecretariat = user.IsSecretariat;
                    AllUsers[actualKey] = existingUser;
                    username = actualKey;
                }
                else
                {
                    AllUsers[username] = new UserInfo
                    {
                        Username = username,
                        DisplayName = dbUser.DisplayName,
                        Avatar = dbUser.Avatar,
                        ColorUserName = dbUser.ColorUserName,
                        Note = dbUser.Note,
                        IsOnline = false,
                        IsSecretariat = user.IsSecretariat
                    };
                }

                await SetImportedMembershipAsync(username, "A Tous", true);
                await SetImportedMembershipAsync(username, "Secrétariat", user.IsSecretariat);
            }

            await _db.SaveChangesAsync();
            await Clients.All.SendAsync("UserListUpdated", BaseUsers.Concat(AllUsers.Values).ToList());
        }

        public async Task SaveDeploymentConfiguration(string configurationJson, string applicationPassword)
        {
            if (!_access.IsApplicationPasswordValid(applicationPassword))
                throw new HubException("Mot de passe de l’application incorrect.");

            try { await new ChatServeur.Deployment.DeploymentConfigurationStore(_db).SaveAsync(configurationJson ?? ""); }
            catch (InvalidDataException ex) { throw new HubException(ex.Message); }
        }

        private async Task SetImportedMembershipAsync(string username, string groupName, bool isMember)
        {
            var membership = await _db.GroupMemberships.FirstOrDefaultAsync(item =>
                item.Username == username && item.GroupName == groupName);
            if (isMember && membership == null)
                _db.GroupMemberships.Add(new GroupMembership { Username = username, GroupName = groupName });
            else if (!isMember && membership != null)
                _db.GroupMemberships.Remove(membership);

            if (!GroupMembers.TryGetValue(groupName, out var members))
            {
                members = new HashSet<string>();
                GroupMembers[groupName] = members;
            }

            var existing = FindMember(members, username);
            if (isMember && existing == null)
                members.Add(username);
            else if (!isMember && existing != null)
                members.Remove(existing);

            if (TryGetConnectionEntry(username, out _, out var connections))
            {
                foreach (var connectionId in connections)
                {
                    if (isMember)
                        await Groups.AddToGroupAsync(connectionId, groupName);
                    else
                        await Groups.RemoveFromGroupAsync(connectionId, groupName);
                }
            }
            if (string.Equals(groupName, SecretariatGroup, StringComparison.OrdinalIgnoreCase)) await ReapplySecretariatAsync(Groups);
        }

        public async Task<bool> RenameKnownUser(string oldName, string newName)
        {
            EnsureUsersLoaded();

            if (string.IsNullOrWhiteSpace(oldName) || string.IsNullOrWhiteSpace(newName))
                return false;

            oldName = oldName.Trim();
            newName = newName.Trim();

            if (string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase))
                return false;

            if (IsProtectedUser(oldName) || IsProtectedUser(newName))
                return false;

            if (!TryGetUserEntry(oldName, out var actualOldKey, out var user))
                return false;

            if (TryGetUserEntry(newName, out _, out _))
                return false;

            var originalDisplay = user.DisplayName;

            if (TryGetConnectionEntry(actualOldKey, out var connectionKey, out var connections) && connections.Count > 0)
            {
                _userToConnectionId.Remove(connectionKey);
                _userToConnectionId[newName] = connections;

                foreach (var conn in connections)
                {
                    if (ConnectedUsers.TryGetValue(conn, out var connectedUser))
                    {
                        connectedUser.Username = newName;
                        if (string.IsNullOrWhiteSpace(connectedUser.DisplayName) || string.Equals(connectedUser.DisplayName, actualOldKey, StringComparison.OrdinalIgnoreCase))
                            connectedUser.DisplayName = newName;
                        ConnectedUsers[conn] = connectedUser;
                    }
                }
            }

            AllUsers.Remove(actualOldKey);
            user.Username = newName;
            if (string.IsNullOrWhiteSpace(originalDisplay) || string.Equals(originalDisplay, actualOldKey, StringComparison.OrdinalIgnoreCase))
                user.DisplayName = newName;
            AllUsers[newName] = user;

            foreach (var key in GroupMembers.Keys.ToList())
            {
                var members = GroupMembers[key];
                var existing = FindMember(members, actualOldKey);
                if (existing != null)
                {
                    members.Remove(existing);
                    members.Add(newName);
                }
            }

            var dbUser = await _db.KnownUsers.FirstOrDefaultAsync(u => u.Username == actualOldKey);
            if (dbUser != null)
            {
                dbUser.Username = newName;
                if (string.IsNullOrWhiteSpace(dbUser.DisplayName) || string.Equals(dbUser.DisplayName, actualOldKey, StringComparison.OrdinalIgnoreCase))
                    dbUser.DisplayName = newName;
                _db.KnownUsers.Update(dbUser);
            }

            var memberships = await _db.GroupMemberships.Where(m => m.Username == actualOldKey).ToListAsync();
            if (memberships.Count > 0)
            {
                foreach (var membership in memberships)
                    membership.Username = newName;
                _db.GroupMemberships.UpdateRange(memberships);
            }

            var settings = await _db.UserSettings.FirstOrDefaultAsync(s => s.Username == actualOldKey);
            if (settings != null)
            {
                settings.Username = newName;
                _db.UserSettings.Update(settings);
            }

            await _db.SaveChangesAsync();

            var userList = BaseUsers.Concat(AllUsers.Values).ToList();
            await Clients.All.SendAsync("UserListUpdated", userList);

            return true;
        }

        public async Task<bool> DeleteKnownUser(string username)
        {
            EnsureUsersLoaded();

            username = username?.Trim() ?? string.Empty;

            if (IsProtectedUser(username))
                return false;

            if (!TryGetUserEntry(username, out var actualKey, out _))
                return false;

            if (TryGetConnectionEntry(actualKey, out _, out var connections) && connections.Count > 0)
                return false;

            AllUsers.Remove(actualKey);
            _userToConnectionId.Remove(actualKey);

            foreach (var key in GroupMembers.Keys.ToList())
            {
                var members = GroupMembers[key];
                var existing = FindMember(members, actualKey);
                if (existing != null)
                    members.Remove(existing);
            }

            var dbUser = await _db.KnownUsers.FirstOrDefaultAsync(u => u.Username == actualKey);
            if (dbUser != null)
                _db.KnownUsers.Remove(dbUser);

            var memberships = await _db.GroupMemberships.Where(m => m.Username == actualKey).ToListAsync();
            if (memberships.Count > 0)
                _db.GroupMemberships.RemoveRange(memberships);

            var settings = await _db.UserSettings.FirstOrDefaultAsync(s => s.Username == actualKey);
            if (settings != null)
                _db.UserSettings.Remove(settings);

            await _db.SaveChangesAsync();

            var userList = BaseUsers.Concat(AllUsers.Values).ToList();
            await Clients.All.SendAsync("UserListUpdated", userList);

            return true;
        }

        public async Task SaveExamOptions(IEnumerable<ExamOption> options)
        {
            var json = JsonSerializer.Serialize(options);
            var config = await _db.ServerConfigs.SingleOrDefaultAsync();
            if (config == null)
            {
                config = new ServerConfig();
                _db.ServerConfigs.Add(config);
            }

            config.ExamOptionsJson = json;
            await _db.SaveChangesAsync();

            // Update patients colors according to new exam options
            var opts = options.ToList();
            var patients = await _db.Patients.ToListAsync();
            var changed = new List<Patient>();
            foreach (var p in patients)
            {
                var opt = opts.FirstOrDefault(o => string.Equals(o.Name, p.Exams, StringComparison.OrdinalIgnoreCase));
                if (opt != null && p.Colors != opt.Color)
                {
                    p.Colors = opt.Color;
                    changed.Add(p);
                }
            }

            if (changed.Any())
            {
                _db.Patients.UpdateRange(changed);
                await _db.SaveChangesAsync();
                foreach (var c in changed.Where(c => c.HoldTime.Date == DateTime.Today)) // les postes n'affichent que le jour
                    await Clients.All.SendAsync("PatientUpdated", c);
            }
            //await Clients.All.SendAsync("ExamOptionsUpdated", options);
        }

        public async Task SaveExamOptionsSilent(IEnumerable<ExamOption> options)
        {
            var json = JsonSerializer.Serialize(options);
            var config = await _db.ServerConfigs.SingleOrDefaultAsync();
            if (config == null)
            {
                config = new ServerConfig();
                _db.ServerConfigs.Add(config);
            }

            config.ExamOptionsJson = json;
            await _db.SaveChangesAsync();
            // Apply new colors to existing patients without notification
            var opts = options.ToList();
            var patients = await _db.Patients.ToListAsync();
            var changed = new List<Patient>();
            foreach (var p in patients)
            {
                var opt = opts.FirstOrDefault(o => string.Equals(o.Name, p.Exams, StringComparison.OrdinalIgnoreCase));
                if (opt != null && p.Colors != opt.Color)
                {
                    p.Colors = opt.Color;
                    changed.Add(p);
                }
            }

            if (changed.Any())
            {
                _db.Patients.UpdateRange(changed);
                await _db.SaveChangesAsync();
                foreach (var c in changed.Where(c => c.HoldTime.Date == DateTime.Today)) // les postes n'affichent que le jour
                    await Clients.All.SendAsync("PatientUpdated", c);
                // No broadcast in silent mode
            }
        }

        public async Task SaveRooms(IEnumerable<string> rooms)
        {
            var json = JsonSerializer.Serialize(rooms);
            var config = await _db.ServerConfigs.SingleOrDefaultAsync();
            if (config == null)
            {
                config = new ServerConfig();
                _db.ServerConfigs.Add(config);
            }
            config.RoomsJson = json;
            await _db.SaveChangesAsync();
            //await Clients.All.SendAsync("RoomsUpdated", rooms);
        }

        public async Task SaveRoomsSilent(IEnumerable<string> rooms)
        {
            var json = JsonSerializer.Serialize(rooms);
            var config = await _db.ServerConfigs.SingleOrDefaultAsync();
            if (config == null)
            {
                config = new ServerConfig();
                _db.ServerConfigs.Add(config);
            }
            config.RoomsJson = json;
            await _db.SaveChangesAsync();
        }

        public async Task<List<ExamOption>> GetExamOptions()
        {
            var config = await _db.ServerConfigs.SingleOrDefaultAsync();
            if (config == null || string.IsNullOrEmpty(config.ExamOptionsJson))
                return new List<ExamOption>();
            try
            {
                return JsonSerializer.Deserialize<List<ExamOption>>(config.ExamOptionsJson) ?? new List<ExamOption>();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "SER12: Failed to deserialize exam options configuration.");
                return new List<ExamOption>();
            }
        }

        public async Task<List<string>> GetRooms()
        {
            var config = await _db.ServerConfigs.SingleOrDefaultAsync();
            if (config == null || string.IsNullOrEmpty(config.RoomsJson))
                return new List<string>();
            try
            {
                return JsonSerializer.Deserialize<List<string>>(config.RoomsJson) ?? new List<string>();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "SER13: Failed to deserialize rooms configuration.");
                return new List<string>();
            }
        }

        public async Task SaveReminder(ReminderConfig config)
        {
            var json = JsonSerializer.Serialize(config);
            var cfg = await _db.ServerConfigs.SingleOrDefaultAsync();
            if (cfg == null)
            {
                cfg = new ServerConfig();
                _db.ServerConfigs.Add(cfg);
            }
            cfg.ReminderJson = json;
            await _db.SaveChangesAsync();
        }

        public async Task<ReminderConfig?> GetReminder()
        {
            var cfg = await _db.ServerConfigs.SingleOrDefaultAsync();
            if (cfg == null || string.IsNullOrEmpty(cfg.ReminderJson))
                return new ReminderConfig();
            try
            {
                return JsonSerializer.Deserialize<ReminderConfig>(cfg.ReminderJson) ?? new ReminderConfig();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "SER14: Failed to deserialize reminder configuration.");
                return new ReminderConfig();
            }
        }

        public async Task SaveAppointmentSearchConfig(AppointmentSearchConfig config)
        {
            var json = JsonSerializer.Serialize(config);
            var cfg = await _db.ServerConfigs.SingleOrDefaultAsync();
            if (cfg == null)
            {
                cfg = new ServerConfig();
                _db.ServerConfigs.Add(cfg);
            }
            cfg.AppointmentSearchJson = json;
            await _db.SaveChangesAsync();
        }

        public async Task<AppointmentSearchConfig> GetAppointmentSearchConfig()
        {
            var cfg = await _db.ServerConfigs.SingleOrDefaultAsync();
            if (cfg == null || string.IsNullOrEmpty(cfg.AppointmentSearchJson))
                return new AppointmentSearchConfig();
            try
            {
                return JsonSerializer.Deserialize<AppointmentSearchConfig>(cfg.AppointmentSearchJson)
                    ?? new AppointmentSearchConfig();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "SER16: Failed to deserialize appointment search configuration.");
                return new AppointmentSearchConfig();
            }
        }

        public async Task DeclarePatient(Patient patient)
        {
            patient.IsArchived = false;
            _db.Patients.Add(patient);
            AddPatientLog(patient.Id, "Create", "Patient créé");
            await _db.SaveChangesAsync();
            await Clients.All.SendAsync("NewPatient", patient);
        }

        public async Task RemovePatient(string id)
        {
            var patient = await _db.Patients.FindAsync(id);
            if (patient != null)
            {
                _db.Patients.Remove(patient);
                AddPatientLog(patient.Id, "Delete", "Patient supprimé");
                await _db.SaveChangesAsync();
                await Clients.All.SendAsync("PatientRemoved", id);
            }
        }

        public async Task ClearTodayPatients()
        {
            if (!TryGetCaller(out var caller))
                return;
            _logger.LogInformation("File des patients du jour vidée par {User}.", caller.Username);
            var today = DateTime.Today;
            var tomorrow = today.AddDays(1);
            var patients = await _db.Patients
                .Where(p => p.HoldTime >= today && p.HoldTime < tomorrow && !p.IsArchived)
                .ToListAsync();

            if (!patients.Any())
                return;

            foreach (var patient in patients)
            {
                AddPatientLog(patient.Id, "DeleteDay", "Suppression via clearallpatientday");
            }

            _db.Patients.RemoveRange(patients);
            await _db.SaveChangesAsync();

            foreach (var patient in patients)
            {
                await Clients.All.SendAsync("PatientRemoved", patient.Id);
            }
        }

        public async Task UpdatePatientIsTaken(string id, bool isTaken)
        {
            var patient = await _db.Patients.FindAsync(id);
            if (patient != null)
            {
                var oldValue = patient.IsTaken;
                patient.IsTaken = isTaken;
                patient.PickUpTime = isTaken ? DateTime.Now : null;
                AddPatientLog(patient.Id, "IsTaken", $"IsTaken: {oldValue} -> {isTaken}");
                _db.Patients.Update(patient);
                await _db.SaveChangesAsync();
                await Clients.All.SendAsync("PatientUpdated", patient);
            }
        }

        public async Task UpdatePatientHoldTime(string id, DateTime newTime)
        {
            var patient = await _db.Patients.FindAsync(id);
            if (patient != null)
            {
                var oldTime = patient.HoldTime;
                patient.HoldTime = newTime;
                AddPatientLog(patient.Id, "HoldTime", $"HoldTime: {oldTime:HH:mm} -> {newTime:HH:mm}");
                _db.Patients.Update(patient);
                await _db.SaveChangesAsync();
                await Clients.All.SendAsync("PatientUpdated", patient);
            }
        }

        public async Task UpdatePatient(Patient updated)
        {
            var patient = await _db.Patients.FindAsync(updated.Id);
            if (patient != null)
            {
                var changes = new List<string>();
                if (patient.Title != updated.Title) { changes.Add($"Titre: {patient.Title} -> {updated.Title}"); patient.Title = updated.Title; }
                if (patient.LastName != updated.LastName) { changes.Add($"Nom: {patient.LastName} -> {updated.LastName}"); patient.LastName = updated.LastName; }
                if (patient.FirstName != updated.FirstName) { changes.Add($"Prénom: {patient.FirstName} -> {updated.FirstName}"); patient.FirstName = updated.FirstName; }
                if (patient.Exams != updated.Exams) { changes.Add($"Examen: {patient.Exams} -> {updated.Exams}"); patient.Exams = updated.Exams; }
                if (patient.Eye != updated.Eye) { changes.Add($"Œil: {patient.Eye} -> {updated.Eye}"); patient.Eye = updated.Eye; }
                if (patient.Annotation != updated.Annotation) { changes.Add($"Commentaire: {patient.Annotation} -> {updated.Annotation}"); patient.Annotation = updated.Annotation; }
                if (patient.Position != updated.Position) { changes.Add($"Salle: {patient.Position} -> {updated.Position}"); patient.Position = updated.Position; }
                if (patient.Colors != updated.Colors) { changes.Add("Couleurs modifiées"); patient.Colors = updated.Colors; }
                if (patient.HoldTime != updated.HoldTime) { changes.Add($"Heure: {patient.HoldTime:HH:mm} -> {updated.HoldTime:HH:mm}"); patient.HoldTime = updated.HoldTime; }
                if (changes.Count > 0)
                {
                    _db.Patients.Update(patient);
                    AddPatientLog(patient.Id, "Update", string.Join(", ", changes));
                    await _db.SaveChangesAsync();
                    await Clients.All.SendAsync("PatientUpdated", patient);
                }
            }
        }

        public async Task<List<Patient>> GetPatients()
        {
            var today = DateTime.Today;
            var tomorrow = today.AddDays(1);
            return await _db.Patients
                .Where(p => p.HoldTime >= today && p.HoldTime < tomorrow && !p.IsArchived)
                .OrderBy(p => p.HoldTime)
                .ToListAsync();
        }

        public async Task<List<Patient>> GetArchivedPatients()
        {
            var today = DateTime.Today;
            var tomorrow = today.AddDays(1);
            return await _db.Patients
                .Where(p => p.IsArchived && p.HoldTime >= today && p.HoldTime < tomorrow)
                .OrderBy(p => p.HoldTime)
                .ToListAsync();
        }

        public async Task ArchiveTakenPatients()
        {
            // Seulement les patients du jour : ceux des jours passés ne doivent jamais revenir dans les listes.
            var today = DateTime.Today;
            var tomorrow = today.AddDays(1);
            var patients = await _db.Patients.Where(p => p.IsTaken && !p.IsArchived && p.HoldTime >= today && p.HoldTime < tomorrow).ToListAsync();
            if (patients.Any())
            {
                foreach (var p in patients)
                {
                    p.IsArchived = true;
                    AddPatientLog(p.Id, "Archive", "Archivé");
                }
                _db.Patients.UpdateRange(patients);
                await _db.SaveChangesAsync();
                foreach (var p in patients)
                    await Clients.All.SendAsync("PatientUpdated", p);
            }
        }

        public async Task UnarchiveAllPatients()
        {
            // Seulement les patients du jour : « Désarchiver tout » faisait revenir les patients des jours passés.
            var today = DateTime.Today;
            var tomorrow = today.AddDays(1);
            var patients = await _db.Patients.Where(p => p.IsArchived && p.HoldTime >= today && p.HoldTime < tomorrow).ToListAsync();
            if (patients.Any())
            {
                foreach (var p in patients)
                {
                    p.IsArchived = false;
                    AddPatientLog(p.Id, "UnarchiveAll", "Désarchivé");
                }
                _db.Patients.UpdateRange(patients);
                await _db.SaveChangesAsync();
                foreach (var p in patients)
                    await Clients.All.SendAsync("PatientUpdated", p);
            }
        }

        public async Task UnarchivePatient(string id)
        {
            var patient = await _db.Patients.FindAsync(id);
            if (patient != null)
            {
                patient.IsArchived = false;
                AddPatientLog(patient.Id, "Unarchive", "Désarchivé");
                _db.Patients.Update(patient);
                await _db.SaveChangesAsync();
                await Clients.All.SendAsync("PatientUpdated", patient);
            }
        }

        public async Task<List<PatientLog>> GetPatientLogs(string patientId)
        {
            return await _db.PatientLogs
                .Where(l => l.PatientId == patientId)
                .OrderBy(l => l.Timestamp)
                .ToListAsync();
        }

        public async Task<Dictionary<string, List<string>>> GetAllGroupMembers()
        {
            EnsureUsersLoaded();
            var username = GetUsername();
            var publicGroups = await _db.SecureGroups
                .Where(group => group.IsPublic)
                .Select(group => group.Name)
                .ToListAsync();
            publicGroups.Add("A Tous");
            publicGroups.Add("Secrétariat");

            return GroupMembers
                .Where(group => publicGroups.Contains(group.Key, StringComparer.OrdinalIgnoreCase) ||
                                FindMember(group.Value, username) != null)
                .ToDictionary(group => group.Key, group => group.Value.ToList());
        }

        public async Task<string> CreateGroup(string groupName, bool isPublic, string password, string applicationPassword)
        {
            if (!_access.IsApplicationPasswordValid(applicationPassword))
                return "Mot de passe de l’application incorrect.";

            groupName = groupName?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(groupName))
                return "Le nom du groupe est obligatoire.";
            if (string.Equals(groupName, "A Tous", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(groupName, "Secrétariat", StringComparison.OrdinalIgnoreCase))
                return "Ce groupe spécial existe déjà.";
            if (!isPublic && string.IsNullOrWhiteSpace(password))
                return "Un mot de passe est obligatoire pour un groupe privé.";
            if (await _db.SecureGroups.AnyAsync(group => group.Name == groupName))
                return "Ce groupe existe déjà.";

            _db.SecureGroups.Add(new SecureGroup
            {
                Name = groupName,
                IsPublic = isPublic,
                PasswordHash = isPublic ? string.Empty : HashPassword(password)
            });

            var creator = GetUsername();
            if (!string.Equals(creator, "Unknown", StringComparison.OrdinalIgnoreCase))
                _db.GroupMemberships.Add(new GroupMembership { Username = creator, GroupName = groupName });
            await _db.SaveChangesAsync();

            GroupMembers[groupName] = new HashSet<string>();
            if (!string.Equals(creator, "Unknown", StringComparison.OrdinalIgnoreCase))
            {
                GroupMembers[groupName].Add(creator);
                await Groups.AddToGroupAsync(Context.ConnectionId, groupName);
            }
            await Clients.All.SendAsync("GroupsUpdated");
            return $"Le groupe {(isPublic ? "public" : "privé")} « {groupName} » a été créé.";
        }

        public async Task<string> AddUserToGroup(string username, string groupName, string password, string applicationPassword)
        {
            if (!_access.IsApplicationPasswordValid(applicationPassword))
                return "Mot de passe de l’application incorrect.";

            username = username?.Trim() ?? string.Empty;
            groupName = groupName?.Trim() ?? string.Empty;
            EnsureUsersLoaded();
            if (!TryGetUserEntry(username, out var canonicalUsername, out _))
                return $"L’utilisateur « {username} » est inconnu.";
            username = canonicalUsername;

            var group = await _db.SecureGroups.FirstOrDefaultAsync(item => item.Name == groupName);
            var isSpecialPublicGroup = string.Equals(groupName, "A Tous", StringComparison.OrdinalIgnoreCase) ||
                                       string.Equals(groupName, "Secrétariat", StringComparison.OrdinalIgnoreCase);
            if (group == null && !isSpecialPublicGroup)
                return $"Le groupe « {groupName} » est inconnu.";
            if (group != null && !group.IsPublic && !VerifyPassword(password, group.PasswordHash))
                return "Le mot de passe du groupe privé est incorrect.";

            var exists = await _db.GroupMemberships.AnyAsync(item => item.Username == username && item.GroupName == groupName);
            if (!exists)
            {
                _db.GroupMemberships.Add(new GroupMembership { Username = username, GroupName = groupName });
                await _db.SaveChangesAsync();
            }
            if (!GroupMembers.TryGetValue(groupName, out var members))
            {
                members = new HashSet<string>();
                GroupMembers[groupName] = members;
            }
            members.Add(username);

            if (TryGetConnectionEntry(username, out _, out var connections))
            {
                foreach (var connection in connections)
                    await Groups.AddToGroupAsync(connection, groupName);
            }
            if (string.Equals(groupName, SecretariatGroup, StringComparison.OrdinalIgnoreCase)) await ReapplySecretariatAsync(Groups);
            await Clients.All.SendAsync("GroupsUpdated");
            return exists
                ? $"« {username} » fait déjà partie de « {groupName} »."
                : $"« {username} » a été ajouté à « {groupName} ».";
        }

        public async Task RenameGroup(string oldName, string newName)
        {
            if (!TryGetCaller(out var caller) || string.IsNullOrWhiteSpace(newName))
                return;
            newName = newName.Trim();
            _logger.LogInformation("Groupe {Old} renommé en {New} par {User}.", oldName, newName, caller.Username);
            var secure = await _db.SecureGroups.FirstOrDefaultAsync(g => g.Name == oldName);
            if (secure != null)
            {
                secure.Name = newName;
                _db.SecureGroups.Update(secure);
            }

            var memberships = await _db.GroupMemberships.Where(m => m.GroupName == oldName).ToListAsync();
            foreach (var m in memberships)
                m.GroupName = newName;
            if (memberships.Count > 0)
                _db.GroupMemberships.UpdateRange(memberships);

            await _db.SaveChangesAsync();

            if (GroupMembers.TryGetValue(oldName, out var members))
            {
                GroupMembers.Remove(oldName);
                GroupMembers[newName] = members;

                foreach (var user in members)
                {
                    if (_userToConnectionId.TryGetValue(user, out var conns))
                    {
                        foreach (var conn in conns)
                        {
                            await Groups.RemoveFromGroupAsync(conn, oldName);
                            await Groups.AddToGroupAsync(conn, newName);
                        }
                    }
                    if (AllUsers.TryGetValue(user, out var info))
                    {
                        if (info.Rooms.Remove(oldName))
                            info.Rooms.Add(newName);
                    }
                }

                var userList = BaseUsers.Concat(AllUsers.Values).ToList();
                await Clients.All.SendAsync("UserListUpdated", userList);
            }
        }

        // Seul un membre du groupe peut changer son mot de passe : sinon n'importe quel poste
        // pouvait le remplacer puis entrer dans un groupe protégé.
        public async Task ChangeGroupPassword(string groupName, string password)
        {
            if (!TryGetCaller(out var caller))
                throw new HubException("Connectez-vous avant de modifier un groupe.");
            var memberships = await _db.GroupMemberships.Where(m => m.GroupName == groupName).Select(m => m.Username).ToListAsync();
            if (memberships.Count > 0 && !memberships.Any(m => string.Equals(m, caller.Username, StringComparison.OrdinalIgnoreCase)))
            {
                _logger.LogWarning("{User} a tenté de changer le mot de passe du groupe {Group} sans en être membre.", caller.Username, groupName);
                throw new HubException($"Seuls les membres de « {groupName} » peuvent changer son mot de passe.");
            }
            _logger.LogInformation("Mot de passe du groupe {Group} changé par {User}.", groupName, caller.Username);

            var group = await _db.SecureGroups.FirstOrDefaultAsync(g => g.Name == groupName);
            if (group == null)
            {
                group = new SecureGroup { Name = groupName, PasswordHash = HashPassword(password) };
                _db.SecureGroups.Add(group);
            }
            else
            {
                group.PasswordHash = HashPassword(password);
                _db.SecureGroups.Update(group);
            }

            await _db.SaveChangesAsync();
        }

        public async Task RemoveUserFromGroup(string groupName, string username)
        {
            if (!TryGetCaller(out var caller))
                return;
            _logger.LogInformation("{Member} retiré du groupe {Group} par {User}.", username, groupName, caller.Username);
            var member = await _db.GroupMemberships.FirstOrDefaultAsync(m => m.GroupName == groupName && m.Username == username);
            if (member != null)
            {
                _db.GroupMemberships.Remove(member);
                await _db.SaveChangesAsync();
            }

            if (GroupMembers.TryGetValue(groupName, out var list))
                list.Remove(username);

            if (_userToConnectionId.TryGetValue(username, out var conns))
            {
                foreach (var conn in conns)
                    await Groups.RemoveFromGroupAsync(conn, groupName);
            }

            if (AllUsers.TryGetValue(username, out var user))
            {
                user.Rooms.Remove(groupName);
                AllUsers[username] = user;
                var userList = BaseUsers.Concat(AllUsers.Values).ToList();
                await Clients.All.SendAsync("UserListUpdated", userList);
            }
        }
    }
}
