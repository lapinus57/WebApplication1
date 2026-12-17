using System.Globalization;
using ChatServeur.EyeMail;
using ChatServeur.Families;
using Client.SmsMail.Models;
using Client.SmsMail.Services;
using EyeChat.SmsMail;
using Microsoft.EntityFrameworkCore;

namespace ChatServeur.SmsMail;

/// <summary>
/// Fiche « RDV de la famille » : le serveur trouve le patient (base patients EyeMail : nom, prénom, date de naissance,
/// sinon les patients qui ont un RDV à venir), sa famille (page Familles) et les RDV à venir de chacun (agenda).
/// </summary>
public sealed class FamilyCardService(EyeMailDbContext patients, FamilyStore families, ISmsMailAgenda agenda,
    SmsMailServerSettings settings, SmsMailHistoryStore history, AgendaSnapshot? snapshot = null, CalendarInviteStore? invites = null)
{
    /// <summary>Jusqu'où chercher les rendez-vous à venir.</summary>
    /// <summary>Rendez-vous à venir cherchés sur 3 ans : un délai « 2 » (ans) ou un RDV pris très à l'avance tombe au-delà d'un an.</summary>
    public const int HorizonDays = 1100;

    public async Task<List<FamilyCardCandidate>> SearchAsync(string query, DateTime today)
    {
        query = (query ?? "").Trim();
        if (query.Length < 2) return new();
        var birth = ParseDate(query);
        var words = birth.HasValue ? Array.Empty<string>() : EyeMailColumns.SearchText(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var found = new List<FamilyCardCandidate>();
        var q = patients.Patients.AsNoTracking().Where(p => p.IsActive);
        if (birth.HasValue) q = q.Where(p => p.BirthDate == birth.Value);
        else foreach (var word in words) q = q.Where(p => p.SearchName.Contains(word));
        foreach (var p in await q.OrderBy(p => p.LastName).ThenBy(p => p.FirstName).Take(40).ToListAsync())
            if (int.TryParse(p.AccessPatientId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
                found.Add(new FamilyCardCandidate
                {
                    PatientId = id, Name = $"{p.FirstName} {p.LastName}".Trim(), BirthDate = p.BirthDate, City = p.City,
                    Phones = PhoneList((p.Phone1, p.Phone1Info), (p.Phone2, p.Phone2Info)),
                });

        // Base patients vide (import pas encore fait) : patients ayant un RDV à venir, par leur nom.
        if (found.Count == 0 && !birth.HasValue && !await patients.Patients.AnyAsync())
            foreach (var r in (await FutureAgenda.RangeAsync(agenda, today))
                         .Where(r => r.Id > 0 && words.All(w => EyeMailColumns.SearchText(r.Nom, r.Prenom, r.NomJeuneFille).Contains(w)))
                         .GroupBy(r => r.Id).Select(g => g.First()).Take(40))
                found.Add(new FamilyCardCandidate
                {
                    PatientId = r.Id, Name = $"{r.Prenom} {r.Nom}".Trim(), City = r.Ville, Phones = PhoneList((r.Tel1, r.Tel1Info), (r.Tel2, r.Tel2Info)),
                });

        var sizes = families.FamilySizes(found.Select(f => f.PatientId));
        foreach (var f in found) f.FamilySize = Math.Max(1, sizes.GetValueOrDefault(f.PatientId, 1));
        return found;
    }

    /// <summary>Téléphones lisibles, portables (06/07) d'abord, avec leur annotation (« portable », « travail »…).</summary>
    public static List<string> PhoneList(params (string? Number, string? Info)[] phones)
        => phones.Where(p => !string.IsNullOrWhiteSpace(p.Number))
            .Select(p => (Digits: new string(p.Number!.Where(char.IsDigit).ToArray()), p.Number, p.Info))
            .Where(p => p.Digits.Length >= 9)
            .OrderBy(p => p.Digits.StartsWith("06") || p.Digits.StartsWith("07") || p.Digits.StartsWith("336") || p.Digits.StartsWith("337") ? 0 : 1)
            .Select(p => p.Number!.Trim() + (string.IsNullOrWhiteSpace(p.Info) ? "" : " · " + p.Info!.Trim()))
            .Distinct().ToList();

    /// <summary>
    /// « Madame NOM Prénom » du dossier ouvert dans StudioV, pour déclarer le patient dans EyeChat sans être sur REF, LEN
    /// ou PATHO : base patients EyeChat · EyeMail, sinon les RDV de l'agenda ; vide s'il est inconnu.
    /// </summary>
    public async Task<string> IdentityAsync(int patientId, DateTime today)
    {
        var code = patientId.ToString(CultureInfo.InvariantCulture);
        var p = await patients.Patients.AsNoTracking().FirstOrDefaultAsync(x => x.AccessPatientId == code);
        if (p != null && (p.LastName + p.FirstName).Trim().Length > 0)
            return string.Join(" ", new[] { p.Civility, p.LastName.ToUpperInvariant(), p.FirstName }.Where(x => !string.IsNullOrWhiteSpace(x))).Trim();
        var rdv = snapshot?.ForPatients(today.Date.AddDays(1), today.Date.AddDays(HorizonDays), new[] { patientId }, today)?.FirstOrDefault()
            ?? (await agenda.RangeForPatientsAsync(today.Date, today.Date, new[] { patientId })).FirstOrDefault();
        return rdv == null ? "" : string.Join(" ", new[] { rdv.Titre, rdv.Nom.ToUpperInvariant(), rdv.Prenom }.Where(x => !string.IsNullOrWhiteSpace(x))).Trim();
    }

    /// <summary>Date de naissance saisie : 05/03/1980, 5/3/80, 05031980 ou 1980-03-05.</summary>
    public static DateTime? ParseDate(string text)
    {
        var t = text.Trim();
        if (DateTime.TryParseExact(t, new[] { "d/M/yyyy", "dd/MM/yyyy", "d/M/yy", "dd/MM/yy", "ddMMyyyy", "ddMMyy", "yyyy-MM-dd", "d.M.yyyy", "d-M-yyyy", "d.M.yy", "d-M-yy" },
                CultureInfo.GetCultureInfo("fr-FR"), DateTimeStyles.None, out var d) && d.Year > 1900)
            return d.Year > DateTime.Today.Year ? d.AddYears(-100) : d.Date;
        return null;
    }

    /// <summary>Plus de personnes ajoutées à une fiche : au-delà, la lecture de l'agenda serait trop longue.</summary>
    public const int MaxAdded = 12;

    /// <param name="added">Personnes ajoutées à la main (hors famille, venues ensemble : post-it « + personne », fiche « + personne »).</param>
    public async Task<FamilyCard> BuildAsync(int patientId, DateTime today, IReadOnlyCollection<int>? added = null)
    {
        var s = settings.Load();
        var membership = families.Memberships(new[] { patientId }).FirstOrDefault();
        var ids = (membership?.Members.Count > 0 ? membership.Members : new List<int> { patientId }).ToList();
        // Personnes retirées de la famille (clic droit sur la fiche, page Familles, « Garder séparés ») : plus sur la fiche.
        if (ids.Count > 1) { var apart = families.SeparatedFrom(patientId); ids.RemoveAll(i => i != patientId && apart.Contains(i)); }
        foreach (var extra in (added ?? Array.Empty<int>()).Where(i => i > 0).Distinct().Take(MaxAdded))
            if (!ids.Contains(extra)) ids.Add(extra);
        var stored = membership != null ? families.Families(number: membership.FamilyNumber).FirstOrDefault() : null;
        var codes = ids.Select(i => i.ToString(CultureInfo.InvariantCulture)).ToList();
        var known = await patients.Patients.AsNoTracking().Where(p => codes.Contains(p.AccessPatientId)).ToListAsync();
        // Seulement les rendez-vous de la famille : Access ne lit que leurs lignes (au lieu de 3 ans de tout l'agenda).
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var rdvs = (await agenda.RangeForPatientsAsync(today.Date.AddDays(1), today.Date.AddDays(HorizonDays), ids))
            .Where(r => ids.Contains(r.Id) && r.HeureRDV.Date > today.Date).ToList();
        ChatServeur.Diagnostics.ServerTelemetry.Record(EyeChat.Telemetry.TelemetryKinds.Timing, "access.rdv-famille", "", watch.Elapsed.TotalMilliseconds);
        // La fiche lit toujours Access (RDV pris à l'instant) ; la pré-lecture de ces patients en profite.
        if (today.Date == DateTime.Today) snapshot?.ReplacePatients(today.Date.AddDays(1), ids, rdvs);
        // Rendez-vous du jour exclus : la fiche annonce les prochains (elle est remise après la consultation du jour).

        string NameOf(int id)
        {
            var p = known.FirstOrDefault(k => k.AccessPatientId == id.ToString(CultureInfo.InvariantCulture));
            if (p != null) return $"{p.FirstName} {p.LastName}".Trim();
            var r = rdvs.FirstOrDefault(x => x.Id == id);
            if (r != null) return $"{r.Prenom} {r.Nom}".Trim();
            return stored?.NameOf(id) ?? id.ToString(CultureInfo.InvariantCulture);
        }

        var card = new FamilyCard
        {
            Layout = (s?.FamilyCardLayout ?? new FamilyCardLayout()).Normalized(),
            Cabinet = s?.Cabinet ?? "", CabinetAddress = s?.CabinetAddress ?? "", Specialty = s?.CabinetSpecialty ?? "",
            Phone = s?.CabinetPhone ?? "", Fax = s?.CabinetFax ?? "", Contact = s?.CabinetContact ?? "", PatientId = patientId, GeneratedAt = DateTime.Now,
            Members = ids.Select(id =>
            {
                var p = known.FirstOrDefault(k => k.AccessPatientId == id.ToString(CultureInfo.InvariantCulture));
                var r = rdvs.FirstOrDefault(x => x.Id == id);
                return new FamilyCardMember
                {
                    PatientId = id, Name = NameOf(id), BirthDate = p?.BirthDate,
                    Title = p?.Civility is { Length: > 0 } c ? c : r?.Titre ?? "",
                    LastName = p?.LastName ?? r?.Nom ?? "", FirstName = p?.FirstName ?? r?.Prenom ?? "",
                };
            // Du plus âgé au plus jeune ; date de naissance inconnue : à la fin.
            }).OrderBy(m => m.BirthDate ?? DateTime.MaxValue).ThenBy(m => m.Name).ToList(),
            Appointments = rdvs.GroupBy(r => (r.Id, r.HeureRDV)).Select(g => g.First())
                .Select(r => new FamilyCardAppointment { PatientId = r.Id, Name = NameOf(r.Id), Start = r.HeureRDV }).OrderBy(a => a.Start).ToList(),
        };
        card.Emails = known.Select(k => k.Email).Concat(rdvs.Select(r => r.Email))
            .SelectMany(e => (e ?? "").Split(new[] { ';', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            .Where(e => System.Net.Mail.MailAddress.TryCreate(e, out _)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return card;
    }

    /// <summary>Envoie la fiche par mail (réglages SMTP du serveur), avec une trace dans l'historique commun.</summary>
    public async Task<string> SendMailAsync(int patientId, string email, DateTime today, IReadOnlyList<int>? excluded = null, IReadOnlyCollection<int>? added = null)
    {
        if (!System.Net.Mail.MailAddress.TryCreate((email ?? "").Trim(), out var address)) throw new InvalidOperationException("Adresse mail invalide.");
        var s = settings.Load() ?? throw new InvalidOperationException(SmsMailDelivery.NotConfigured);
        var card = FamilyCardDocument.Without(await BuildAsync(patientId, today, added), excluded);
        if (card.Members.Count == 0) throw new InvalidOperationException("Toutes les personnes ont été retirées de la fiche.");
        var message = new PreparedMessage
        {
            Key = $"fiche-famille-{patientId}-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}", Channel = "Mail", Contact = address.Address,
            Subject = FamilyCardDocument.MailSubject(card), Body = FamilyCardDocument.Html(card, forMail: true),
            ProviderService = s.Email.SmtpHost, PeopleDisplay = string.Join(", ", card.Members.Select(m => m.Name)),
        };
        // Invitation calendrier : un événement par rendez-vous à venir (fichier .ics joint).
        var duration = TimeSpan.FromMinutes(Math.Clamp(s.AppointmentDurationMinutes, 1, 480));
        var cabinet = string.IsNullOrWhiteSpace(s.Cabinet) ? "le cabinet" : s.Cabinet;
        // Même jour : un seul événement (la famille vient ensemble), comme sur la fiche.
        // Identifiant stable (famille + jour) et version croissante : rouvrir le .ics d'une fiche plus récente met à jour l'agenda.
        var familyKey = card.Members.Min(m => m.PatientId).ToString(CultureInfo.InvariantCulture);
        var sequence = (int)Math.Clamp((DateTime.UtcNow - new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMinutes, 0, int.MaxValue);
        var days = card.Appointments.Where(a => a.Start > DateTime.Now).GroupBy(a => a.Start.Date).OrderBy(g => g.Key).ToList();
        var sent = days.Select(g =>
        {
            var names = FamilyCardDocument.JoinNames(g.OrderBy(a => a.Start).Select(a => a.Name).Distinct().ToList());
            var ev = new CalendarEvent
            {
                Start = g.Min(a => a.Start), End = g.Max(a => a.Start) + duration,
                // Le titre (seul visible dans la vue agenda) dit pour qui est le rendez-vous.
                Subject = $"RDV {names} — {cabinet}", Description = $"Rendez-vous chez {cabinet} pour {names}.",
                Uid = $"fiche-famille-{familyKey}-{g.Key:yyyyMMdd}", Sequence = sequence,
            };
            return (Event: ev, Record: new SentInvite(ev.Uid, familyKey, patientId, address.Address, ev.Start, ev.End,
                card.Members.Select(m => m.PatientId).ToList(), names, ev.Subject, sequence, DateTime.UtcNow,
                g.Select(a => a.PatientId).Distinct().ToList()));
        }).ToList();
        message.CalendarEvents = sent.Select(x => x.Event).ToList();
        // Jours envoyés avant à cette adresse et qui n'ont plus de rendez-vous (déplacé, annulé) : annulés dans l'agenda du patient.
        var cancelled = (invites?.Active(today, familyKey, address.Address) ?? new())
            .Where(old => message.CalendarEvents.All(e => e.Uid != old.Uid)).ToList();
        foreach (var old in cancelled)
            message.CalendarEvents.Add(new CalendarEvent
            {
                Start = old.Start, End = old.End, Uid = old.Uid, Sequence = Math.Max(sequence, old.Sequence + 1), Cancelled = true,
                Subject = "ANNULÉ — " + old.Subject, Description = "Ce rendez-vous a été déplacé ou annulé : voir la fiche des rendez-vous.",
            });
        message.IncludeCalendar = message.CalendarEvents.Count > 0;
        message.CalendarTimeZone = string.IsNullOrWhiteSpace(s.CalendarTimeZone) ? "Europe/Paris" : s.CalendarTimeZone;
        message.CalendarIsBusy = s.CalendarIsBusy;
        message.CalendarLocation = string.Join(", ", new[] { s.Cabinet, s.CabinetAddress }.Where(x => !string.IsNullOrWhiteSpace(x)));
        message.CalendarAlarms = s.SendCalendarAlarms ? s.Alerts.Select(a => new AlertConfiguration { Label = a.Label, OffsetMinutes = a.OffsetMinutes }).ToList() : new();
        var mail = new MailService(s.Email);
        mail.Validate();
        if (!await history.ReserveAsync(new HistoryReservation { Key = message.Key, Channel = "Mail", Contact = message.Contact, Body = message.Body, ProviderService = message.ProviderService }))
            throw new InvalidOperationException("Envoi déjà en cours.");
        string status;
        try
        {
            await mail.SendAsync(message);
            status = "Fiche famille — acceptée par SMTP";
            if (message.CalendarEvents.Count > 0)
                status += $" · invitation : {sent.Count} jour(s)" + (cancelled.Count > 0 ? $", {cancelled.Count} annulé(s)" : "");
            // Invitations gardées seulement si le mail est parti : base des mises à jour et des annulations suivantes.
            if (invites != null) await invites.SaveSentAsync(sent.Select(x => x.Record), cancelled.Select(c => c.Uid), address.Address);
        }
        catch (Exception ex) { status = "Fiche famille — non confirmée : " + ex.Message; }
        await history.UpdateAsync(message.Key, status);
        return status;
    }

    /// <summary>
    /// Invitations envoyées qui ne correspondent plus à l'agenda (pré-lecture, sinon Access) : rien n'est envoyé, le poste
    /// propose de renvoyer la fiche (« Invitations à mettre à jour »).
    /// </summary>
    public async Task<List<CalendarInviteUpdate>> PendingInviteUpdatesAsync(DateTime today)
    {
        if (invites == null) return new();
        var active = invites.Active(today);
        if (active.Count == 0) return new();
        var people = active.SelectMany(i => i.People).Distinct().ToList();
        var from = today.Date.AddDays(1);
        var to = today.Date.AddDays(HorizonDays);
        var rdvs = snapshot?.ForPatients(from, to, people, today) ?? await agenda.RangeForPatientsAsync(from, to, people);
        return CalendarInviteStore.Compare(active, rdvs, today);
    }

    /// <summary>« Ne plus proposer » : invitations de cette famille pour cette adresse plus suivies.</summary>
    public Task<int> IgnoreInviteUpdatesAsync(string familyKey, string contact, DateTime today)
        => invites?.IgnoreAsync(familyKey ?? "", contact ?? "", today) ?? Task.FromResult(0);
}
