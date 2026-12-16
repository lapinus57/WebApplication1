using System.Globalization;
using ChatServeur.Families;
using Client.SmsMail.Models;
using EyeChat.SmsMail;

namespace ChatServeur.SmsMail;

/// <summary>Post-it de famille du jour : la famille vient de la page Familles, les heures du jour de l'agenda (lu par le serveur).</summary>
public sealed class DayPostItService(DayPostItStore store, FamilyStore families, ISmsMailAgenda agenda, IServiceScopeFactory scopes, AgendaSnapshot? snapshot = null)
{
    // L'agenda du jour (heures et noms affichés) : la dernière lecture est servie tout de suite ; au-delà d'une minute, elle
    // est rafraîchie en arrière-plan pour la prochaine ouverture. Seule la première ouverture de la journée attend Access.
    private static readonly object CacheGate = new();
    private static (DateTime Day, DateTime ReadAt, List<RdvInfo> Rows)? _cache;
    private static Task? _refreshing;

    private async Task<List<RdvInfo>> TodayAsync(DateTime day)
    {
        lock (CacheGate)
            if (_cache is { } c && c.Day == day)
            {
                if (DateTime.UtcNow - c.ReadAt >= TimeSpan.FromMinutes(1) && _refreshing == null)
                    _refreshing = Task.Run(async () =>
                    {
                        // Requête terminée : le rafraîchissement a son propre accès à l'agenda.
                        using var scope = scopes.CreateScope();
                        await ReadAsync(scope.ServiceProvider.GetRequiredService<ISmsMailAgenda>(), day, keepOnError: true);
                    });
                return c.Rows;
            }
        return await ReadAsync(agenda, day);
    }

    private static async Task<List<RdvInfo>> ReadAsync(ISmsMailAgenda source, DateTime day, bool keepOnError = false)
    {
        List<RdvInfo>? rows;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            rows = await source.DayAsync(day);
            ChatServeur.Diagnostics.ServerTelemetry.Record(EyeChat.Telemetry.TelemetryKinds.Timing, "access.agenda-du-jour", "", watch.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex)
        {
            rows = null; // Access indisponible : le post-it reste utilisable, sans les heures.
            ChatServeur.Diagnostics.ServerTelemetry.Record(EyeChat.Telemetry.TelemetryKinds.Error, "access.agenda-du-jour", EyeChat.Telemetry.TelemetryScrub.Error(ex));
        }
        lock (CacheGate)
        {
            // Échec d'un rafraîchissement : la lecture précédente reste servie (nouvel essai dans une minute).
            if (rows == null && keepOnError && _cache is { } previous && previous.Day == day) rows = previous.Rows;
            rows ??= new();
            _cache = (day, DateTime.UtcNow, rows);
            _refreshing = null;
        }
        return rows;
    }

    /// <summary>
    /// Noms trouvés dans le registre des patients, sinon dans la base EyeChat · EyeMail (copies des fiches de StudioV sur le serveur), pour ceux qui n'ont pas de
    /// rendez-vous ce jour-là et ne sont dans aucune famille : sans cela, seul leur numéro s'affichait sur le post-it.
    /// </summary>
    private Dictionary<int, string> RegistryNames(IEnumerable<int> ids)
    {
        var keys = ids.Where(i => i > 0).Distinct().Select(i => i.ToString(CultureInfo.InvariantCulture)).ToList();
        var result = new Dictionary<int, string>();
        if (keys.Count == 0) return result;
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetService<ChatServeur.ChatDbContext>();
            if (db == null) return result;
            var rows = db.PatientRegistry.Where(p => keys.Contains(p.AccessPatientId))
                .Select(p => new { p.AccessPatientId, p.FirstName, p.LastName, p.IsActive, p.ImportedUtc }).ToList();
            foreach (var g in rows.GroupBy(p => p.AccessPatientId))
            {
                var best = g.OrderByDescending(p => p.IsActive).ThenByDescending(p => p.ImportedUtc).First();
                var name = $"{best.FirstName} {best.LastName}".Trim();
                if (name.Length > 0 && int.TryParse(g.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)) result[id] = name;
            }
            // Absents du registre : base EyeChat · EyeMail (copie de tous les patients de StudioV, avec leur numéro).
            var missing = keys.Where(k => !int.TryParse(k, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) || !result.ContainsKey(i)).ToList();
            var eyeMail = missing.Count > 0 ? scope.ServiceProvider.GetService<ChatServeur.EyeMail.EyeMailDbContext>() : null;
            if (eyeMail != null)
            {
                var found = eyeMail.Patients.Where(p => missing.Contains(p.AccessPatientId))
                    .Select(p => new { p.AccessPatientId, p.FirstName, p.LastName, p.IsActive, p.UpdatedUtc }).ToList();
                foreach (var g in found.GroupBy(p => p.AccessPatientId))
                {
                    var best = g.OrderByDescending(p => p.IsActive).ThenByDescending(p => p.UpdatedUtc).First();
                    var name = $"{best.FirstName} {best.LastName}".Trim();
                    if (name.Length > 0 && int.TryParse(g.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)) result[id] = name;
                }
            }
        }
        catch (Exception ex)
        {
            ChatServeur.Diagnostics.ServerTelemetry.Record(EyeChat.Telemetry.TelemetryKinds.Error, "postit.noms-registre", EyeChat.Telemetry.TelemetryScrub.Error(ex));
        }
        return result;
    }

    /// <summary>Nom du patient d'après le registre (vide s'il est inconnu).</summary>
    public string NameOf(int patientId) => RegistryNames(new[] { patientId }).TryGetValue(patientId, out var name) ? name : "";

    /// <summary>
    /// Nom du patient pour le titre du résumé : registre, sinon agenda du jour, sinon familles (vide s'il est inconnu partout).
    /// Le registre n'a pas toujours tout le monde (import partiel).
    /// </summary>
    public async Task<string> NameOfAsync(int patientId)
    {
        var name = NameOf(patientId);
        if (name.Length > 0) return name;
        try
        {
            var today = await TodayAsync(DateTime.Today);
            if (today.FirstOrDefault(r => r.Id == patientId) is { } r && $"{r.Prenom} {r.Nom}".Trim() is { Length: > 0 } n) return n;
            var membership = families.Memberships(new[] { patientId }).FirstOrDefault();
            var stored = membership != null ? families.Families(number: membership.FamilyNumber).FirstOrDefault() : null;
            var fromFamily = stored?.NameOf(patientId) ?? "";
            if (!IsNumberOnly(fromFamily, patientId)) return fromFamily;
        }
        catch (Exception ex)
        {
            ChatServeur.Diagnostics.ServerTelemetry.Record(EyeChat.Telemetry.TelemetryKinds.Error, "resume.nom", EyeChat.Telemetry.TelemetryScrub.Error(ex));
        }
        return "";
    }

    private static bool IsNumberOnly(string name, int id) => string.IsNullOrWhiteSpace(name) || name.Trim() == id.ToString(CultureInfo.InvariantCulture);

    /// <summary>Remplace les noms manquants (numéro seul) par ceux du registre.</summary>
    private void FillNames(IEnumerable<DayPostItMember> members)
    {
        var missing = members.Where(m => IsNumberOnly(m.Name, m.PatientId)).ToList();
        if (missing.Count == 0) return;
        var names = RegistryNames(missing.Select(m => m.PatientId));
        foreach (var m in missing) if (names.TryGetValue(m.PatientId, out var n)) m.Name = n;
    }

    /// <summary>Famille du patient (ou le patient seul), avec les noms connus.</summary>
    private List<DayPostItMember> Family(int patientId, IReadOnlyList<RdvInfo> today)
    {
        var membership = families.Memberships(new[] { patientId }).FirstOrDefault();
        var stored = membership != null ? families.Families(number: membership.FamilyNumber).FirstOrDefault() : null;
        var ids = membership?.Members.Count > 0 ? membership.Members : new List<int> { patientId };
        var members = ids.Select(id => new DayPostItMember
        {
            PatientId = id,
            Name = today.FirstOrDefault(r => r.Id == id) is { } r ? $"{r.Prenom} {r.Nom}".Trim() : stored?.NameOf(id) ?? id.ToString(CultureInfo.InvariantCulture),
        }).ToList();
        FillNames(members);
        return members;
    }

    private static void AddTimes(DayPostIt note, IReadOnlyList<RdvInfo> today)
    {
        foreach (var m in note.Members)
        {
            var rdv = today.Where(r => r.Id == m.PatientId && !r.IsCancelled).OrderBy(r => r.HeureRDV).FirstOrDefault();
            m.AppointmentTime = rdv?.HeureRDV;
            if (rdv != null) m.Name = $"{rdv.Prenom} {rdv.Nom}".Trim();
        }
        // Ceux qui viennent aujourd'hui d'abord, dans l'ordre des heures.
        note.Members = note.Members.OrderBy(m => m.AppointmentTime ?? DateTime.MaxValue).ThenBy(m => m.Name).ToList();
    }

    /// <summary>Jours passés où ce patient avait un post-it (fenêtre « Anciens post-it »).</summary>
    public List<DateTime> PastDays(int patientId, DateTime today) => store.DaysFor(patientId, today.Date);

    /// <summary>Post-it d'un jour passé (consultation ancienne ouverte), en lecture : null s'il n'y en a pas eu.</summary>
    public DayPostIt? PastDay(int patientId, DateTime day)
    {
        var note = store.Find(patientId, day.Date);
        if (note == null) return null;
        FillNames(note.Members);
        foreach (var l in note.Lines.Where(l => IsNumberOnly(l.Name, l.PatientId)))
            if (note.Members.FirstOrDefault(m => m.PatientId == l.PatientId && !IsNumberOnly(m.Name, m.PatientId)) is { } known) l.Name = known.Name;
        return note;
    }

    /// <summary>Post-it du jour du patient ouvert : l'existant, sinon un post-it vide pour sa famille.</summary>
    public async Task<DayPostIt> GetAsync(int patientId, DateTime day)
    {
        var today = await TodayAsync(day.Date);
        var note = store.Find(patientId, day.Date) ?? new DayPostIt { PatientId = patientId, Day = day.Date, Members = Family(patientId, today) };
        AddTimes(note, today);
        FillNames(note.Members);
        // Lignes enregistrées avec le numéro seul (avant que le nom soit connu) : affichées avec le nom.
        foreach (var l in note.Lines.Where(l => IsNumberOnly(l.Name, l.PatientId)))
            if (note.Members.FirstOrDefault(m => m.PatientId == l.PatientId && !IsNumberOnly(m.Name, m.PatientId)) is { } known) l.Name = known.Name;
        return note;
    }

    /// <param name="excluded">Membres retirés à la main avant la première saisie : ils ne partagent pas ce post-it.</param>
    public async Task<(DayPostItSaveResult Result, List<int> Patients)> SaveAsync(int patientId, DateTime day, string text, string color, string author,
        IReadOnlyCollection<int>? excluded = null, long baseRevision = 0)
    {
        if ((text ?? "").Length > 4000) throw new InvalidOperationException("Post-it trop long (4000 caractères au plus).");
        var today = await TodayAsync(day.Date);
        var family = Family(patientId, today).Where(m => m.PatientId == patientId || excluded == null || !excluded.Contains(m.PatientId)).ToList();
        return await store.SaveAsync(patientId, day.Date, (text ?? "").TrimEnd(), string.IsNullOrWhiteSpace(color) ? "#FFF8B0" : color, author, family, baseRevision);
    }

    public Task<List<int>> DetachAsync(int patientId, DateTime day) => store.DetachAsync(patientId, day.Date);

    public Task<List<int>> RemovePatientAsync(int patientId, DateTime day) => store.RemovePatientAsync(day.Date, patientId);

    /// <summary>Enregistre la ligne du patient ouvert (cotation, délai, ordonnances) ; le nom vient de l'agenda ou de la famille.</summary>
    public async Task<List<int>> SaveLineAsync(DateTime day, DayPostItLine line, string author, IReadOnlyCollection<int>? excluded = null)
    {
        if (line.PatientId <= 0) throw new InvalidOperationException("Patient inconnu.");
        if ((line.Cotation ?? "").Length > 60 || (line.Delay ?? "").Length > 30 || (line.Ordo ?? "").Length > 60 || (line.Comment ?? "").Length > 300)
            throw new InvalidOperationException("Ligne trop longue.");
        var today = await TodayAsync(day.Date);
        var family = Family(line.PatientId, today).Where(m => m.PatientId == line.PatientId || excluded == null || !excluded.Contains(m.PatientId)).ToList();
        var clean = new DayPostItLine
        {
            PatientId = line.PatientId,
            Name = NameOf(line.PatientId, today, family),
            Cotation = (line.Cotation ?? "").Trim(),
            Delay = (line.Delay ?? "").Trim(),
            Fixed = line.Fixed,
            Ordo = (line.Ordo ?? "").Trim(), // saisie libre
            Comment = (line.Comment ?? "").Trim(),
        };
        return await store.SaveLineAsync(day.Date, clean, author, family);
    }

    /// <summary>Nom et prénom préremplis sur la ligne : ceux de l'agenda du jour, sinon ceux de la famille.</summary>
    private static string NameOf(int patientId, IReadOnlyList<RdvInfo> today, IReadOnlyList<DayPostItMember> family)
    {
        if (today.FirstOrDefault(r => r.Id == patientId) is { } r && $"{r.Prenom} {r.Nom}".Trim() is { Length: > 0 } n) return n;
        return family.FirstOrDefault(m => m.PatientId == patientId)?.Name ?? patientId.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Patients venus ou attendus aujourd'hui (pour « + personne » : IME, accompagnant…). Ceux qui ont déjà un post-it sont
    /// marqués : le choisir le regroupe avec le post-it ouvert.
    /// </summary>
    public async Task<List<DayPostItMember>> TodayPatientsAsync(DateTime day)
    {
        var today = await TodayAsync(day.Date);
        var taken = store.PatientsWithPostIt(day.Date);
        return today.Where(r => r.Id > 0 && !r.IsCancelled)
            .GroupBy(r => r.Id).Select(g => g.OrderBy(r => r.HeureRDV).First())
            .OrderBy(r => r.HeureRDV)
            .Select(r => new DayPostItMember { PatientId = r.Id, Name = $"{r.Prenom} {r.Nom}".Trim(), AppointmentTime = r.HeureRDV, HasPostIt = taken.Contains(r.Id) })
            .ToList();
    }

    public async Task<List<int>> AddPersonAsync(int patientId, int personId, DateTime day, string author)
    {
        if (personId <= 0 || personId == patientId) throw new InvalidOperationException("Personne inconnue.");
        var today = await TodayAsync(day.Date);
        var rdv = today.FirstOrDefault(r => r.Id == personId);
        var name = rdv != null ? $"{rdv.Prenom} {rdv.Nom}".Trim() : "";
        if (name.Length == 0) name = RegistryNames(new[] { personId }).TryGetValue(personId, out var n) ? n : personId.ToString(CultureInfo.InvariantCulture);
        return await store.AddPersonAsync(day.Date, patientId, new DayPostItMember { PatientId = personId, Name = name }, author, Family(patientId, today));
    }

    /// <summary>Prochains RDV affichés par personne (au plus).</summary>
    public const int AppointmentsShown = 3;

    /// <summary>
    /// Prochains rendez-vous des personnes du post-it (une seule lecture de l'agenda pour toutes) : au plus trois chacune, un par
    /// jour, avec « fixé aujourd'hui » quand la date de prise du RDV est le jour du post-it.
    /// </summary>
    public async Task<List<DayPostItAppointment>> AppointmentsAsync(int patientId, DateTime day)
    {
        var note = store.Find(patientId, day.Date);
        var ids = note?.Members.Select(m => m.PatientId).Append(patientId).Where(i => i > 0).Distinct().ToList() ?? new List<int> { patientId };
        var from = day.Date.AddDays(1);
        var to = day.Date.AddDays(FamilyCardService.HorizonDays);
        // Pré-lecture du jour (5 h, rafraîchie toutes les 15 min) : réponse immédiate, sans attendre Access.
        if (snapshot?.ForPatients(from, to, ids, DateTime.Today) is { } cached)
        {
            ChatServeur.Diagnostics.ServerTelemetry.Record(EyeChat.Telemetry.TelemetryKinds.Decision, "agenda.pre-lecture", "prochains RDV");
            return Next(cached, ids, day);
        }
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var future = await agenda.RangeForPatientsAsync(from, to, ids);
        ChatServeur.Diagnostics.ServerTelemetry.Record(EyeChat.Telemetry.TelemetryKinds.Timing, "access.rdv-famille", "", watch.Elapsed.TotalMilliseconds);
        return Next(future, ids, day);
    }

    public static List<DayPostItAppointment> Next(IEnumerable<RdvInfo> future, IReadOnlyCollection<int> ids, DateTime day)
        => future.Where(r => ids.Contains(r.Id) && !r.IsCancelled && r.HeureRDV.Date > day.Date)
            .GroupBy(r => r.Id)
            .SelectMany(p => p.OrderBy(r => r.HeureRDV).GroupBy(r => r.HeureRDV.Date).Select(g => g.First()).Take(AppointmentsShown)
                .Select(r => new DayPostItAppointment { PatientId = r.Id, Start = r.HeureRDV, FixedToday = r.DatePriseRDV.Date == day.Date }))
            .OrderBy(a => a.PatientId).ThenBy(a => a.Start).ToList();

    /// <summary>
    /// « RDV fixés ? » : une seule lecture de l'agenda à venir pour toute la famille. Chaque ligne dont le délai peut être fixé
    /// (pas « 2 ») passe en « ok » quand tous ses rendez-vous sont pris : « 6-1 » en demande 2, « 4-8-12 » 3.
    /// </summary>
    public async Task<(List<DayPostItFixedCheck> Checks, List<int> Patients)> CheckFixedAsync(int patientId, DateTime day)
    {
        var note = store.Find(patientId, day.Date);
        if (note == null) return (new(), new());
        var candidates = note.Lines.Where(l => DayPostItLine.CanBeFixed(l.Delay)).ToList();
        var checks = new List<DayPostItFixedCheck>();
        if (candidates.Count == 0) return (checks, new());
        // Seulement les rendez-vous des patients à vérifier : Access ne lit que leurs lignes.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var checkedIds = candidates.Select(l => l.PatientId).Distinct().ToList();
        var future = await agenda.RangeForPatientsAsync(day.Date.AddDays(1), day.Date.AddDays(FamilyCardService.HorizonDays), checkedIds);
        ChatServeur.Diagnostics.ServerTelemetry.Record(EyeChat.Telemetry.TelemetryKinds.Timing, "access.rdv-famille", "", watch.Elapsed.TotalMilliseconds);
        // Lecture fraîche (RDV pris à l'instant) : la pré-lecture de ces patients est mise à jour pour les « prochains RDV ».
        if (day.Date == DateTime.Today) snapshot?.ReplacePatients(day.Date.AddDays(1), checkedIds, future);
        foreach (var line in candidates)
        {
            // Un rendez-vous par jour au plus (deux examens le même jour comptent pour un).
            var dates = future.Where(r => r.Id == line.PatientId && !r.IsCancelled && r.HeureRDV.Date > day.Date)
                .OrderBy(r => r.HeureRDV).GroupBy(r => r.HeureRDV.Date).Select(g => g.First().HeureRDV).ToList();
            var expected = DayPostItLine.ExpectedAppointments(line.Delay);
            checks.Add(new DayPostItFixedCheck
            {
                PatientId = line.PatientId, Name = line.Name, Delay = line.Delay, NextAppointment = dates.Count > 0 ? dates[0] : null,
                Found = dates.Count, Expected = expected, Appointments = dates.Take(expected).ToList(), Fixed = dates.Count >= expected,
            });
        }
        var found = checks.Where(c => c.Fixed).Select(c => c.PatientId).ToList();
        if (found.Count > 0) await store.SetFixedAsync(day.Date, found);
        return (checks, note.Members.Select(m => m.PatientId).ToList());
    }
}
