using System.Globalization;
using Client.SmsMail.Models;
using Client.SmsMail.Services;
using Microsoft.Data.Sqlite;

namespace ChatServeur.SmsMail;

/// <summary>Une invitation calendrier envoyée : un jour de rendez-vous d'une famille, pour une adresse mail.</summary>
/// <param name="People">Personnes de la fiche (un nouveau RDV de l'une d'elles est repéré).</param>
/// <param name="DayPeople">Personnes qui avaient un RDV ce jour-là (une seule qui annule : le jour reste, avec l'invitation à corriger).</param>
public sealed record SentInvite(string Uid, string FamilyKey, int CardPatientId, string Contact, DateTime Start, DateTime End,
    IReadOnlyList<int> People, string Names, string Subject, int Sequence, DateTime SentUtc, IReadOnlyList<int>? DayPeople = null);

/// <summary>
/// Invitations calendrier envoyées avec la fiche famille (base du serveur « invitations-calendrier.db »). Elles servent à :
/// annuler dans l'agenda du patient un jour qui n'a plus de rendez-vous au prochain envoi, et repérer les rendez-vous
/// déplacés, annulés ou ajoutés depuis l'envoi (« Invitations à mettre à jour » sur la fiche famille, renvoi validé à la main).
/// </summary>
public sealed class CalendarInviteStore
{
    private readonly string _connectionString;
    private static readonly SemaphoreSlim WriteGate = new(1, 1);

    public CalendarInviteStore(string path)
    {
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        using var c = Open();
        using var cmd = c.CreateCommand();
        // closed = 1 : jour annulé dans l'agenda du patient (ou plus suivi : « Ne plus proposer »).
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS invite (uid TEXT NOT NULL, contact TEXT NOT NULL, family_key TEXT NOT NULL, card_patient INTEGER NOT NULL,
                start TEXT NOT NULL, end TEXT NOT NULL, people TEXT NOT NULL, names TEXT NOT NULL, subject TEXT NOT NULL,
                sequence INTEGER NOT NULL, sent_utc TEXT NOT NULL, closed INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (uid, contact));
            CREATE INDEX IF NOT EXISTS invite_family ON invite(family_key, contact);
            """;
        cmd.ExecuteNonQuery();
        using var columns = c.CreateCommand();
        columns.CommandText = "SELECT COUNT(*) FROM pragma_table_info('invite') WHERE name = 'day_people'";
        if (Convert.ToInt32(columns.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
        {
            using var alter = c.CreateCommand();
            alter.CommandText = "ALTER TABLE invite ADD COLUMN day_people TEXT NOT NULL DEFAULT ''";
            alter.ExecuteNonQuery();
        }
    }

    private static List<int> Ids(string text) => text.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => int.Parse(x, CultureInfo.InvariantCulture)).ToList();
    private static string Ids(IEnumerable<int> ids) => string.Join(",", ids.Distinct().Select(x => x.ToString(CultureInfo.InvariantCulture)));

    private SqliteConnection Open() { var c = new SqliteConnection(_connectionString); c.Open(); return c; }

    private static string Iso(DateTime d) => d.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>Invitations suivies (non annulées) dont le jour est après <paramref name="today"/> ; famille et adresse facultatives.</summary>
    public List<SentInvite> Active(DateTime today, string? familyKey = null, string? contact = null)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT uid, family_key, card_patient, contact, start, end, people, names, subject, sequence, sent_utc, day_people FROM invite "
            + "WHERE closed = 0 AND start >= $from" + (familyKey != null ? " AND family_key = $f" : "") + (contact != null ? " AND contact = $c COLLATE NOCASE" : "")
            + " ORDER BY start";
        cmd.Parameters.AddWithValue("$from", Iso(today.Date.AddDays(1)));
        if (familyKey != null) cmd.Parameters.AddWithValue("$f", familyKey);
        if (contact != null) cmd.Parameters.AddWithValue("$c", contact);
        using var r = cmd.ExecuteReader();
        var result = new List<SentInvite>();
        while (r.Read())
            result.Add(new SentInvite(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetString(3),
                DateTime.Parse(r.GetString(4), CultureInfo.InvariantCulture), DateTime.Parse(r.GetString(5), CultureInfo.InvariantCulture),
                Ids(r.GetString(6)), r.GetString(7), r.GetString(8), r.GetInt32(9),
                DateTime.Parse(r.GetString(10), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind), Ids(r.GetString(11))));
        return result;
    }

    /// <summary>Après un envoi accepté : jours envoyés enregistrés (ou mis à jour), jours annulés fermés.</summary>
    public async Task SaveSentAsync(IEnumerable<SentInvite> sent, IEnumerable<string> cancelledUids, string contact)
    {
        await WriteGate.WaitAsync();
        try
        {
            using var c = Open();
            using var t = c.BeginTransaction();
            foreach (var i in sent)
            {
                using var cmd = c.CreateCommand();
                cmd.Transaction = t;
                cmd.CommandText = """
                    INSERT INTO invite(uid, contact, family_key, card_patient, start, end, people, names, subject, sequence, sent_utc, closed, day_people)
                    VALUES($u, $c, $f, $p, $s, $e, $people, $n, $subject, $seq, $sent, 0, $day)
                    ON CONFLICT(uid, contact) DO UPDATE SET family_key=excluded.family_key, card_patient=excluded.card_patient, start=excluded.start,
                        end=excluded.end, people=excluded.people, names=excluded.names, subject=excluded.subject, sequence=excluded.sequence,
                        sent_utc=excluded.sent_utc, closed=0, day_people=excluded.day_people
                    """;
                cmd.Parameters.AddWithValue("$u", i.Uid);
                cmd.Parameters.AddWithValue("$c", i.Contact.ToLowerInvariant());
                cmd.Parameters.AddWithValue("$f", i.FamilyKey);
                cmd.Parameters.AddWithValue("$p", i.CardPatientId);
                cmd.Parameters.AddWithValue("$s", Iso(i.Start));
                cmd.Parameters.AddWithValue("$e", Iso(i.End));
                cmd.Parameters.AddWithValue("$people", Ids(i.People));
                cmd.Parameters.AddWithValue("$day", Ids(i.DayPeople ?? Array.Empty<int>()));
                cmd.Parameters.AddWithValue("$n", i.Names);
                cmd.Parameters.AddWithValue("$subject", i.Subject);
                cmd.Parameters.AddWithValue("$seq", i.Sequence);
                cmd.Parameters.AddWithValue("$sent", i.SentUtc.ToString("O", CultureInfo.InvariantCulture));
                cmd.ExecuteNonQuery();
            }
            foreach (var uid in cancelledUids) Close(c, t, uid, contact);
            t.Commit();
        }
        finally { WriteGate.Release(); }
    }

    /// <summary>« Ne plus proposer » : les invitations de cette famille pour cette adresse ne sont plus suivies.</summary>
    public async Task<int> IgnoreAsync(string familyKey, string contact, DateTime today)
    {
        var uids = Active(today, familyKey, contact).Select(i => i.Uid).ToList();
        await WriteGate.WaitAsync();
        try
        {
            using var c = Open();
            using var t = c.BeginTransaction();
            foreach (var uid in uids) Close(c, t, uid, contact);
            t.Commit();
        }
        finally { WriteGate.Release(); }
        return uids.Count;
    }

    private static void Close(SqliteConnection c, SqliteTransaction t, string uid, string contact)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = t;
        cmd.CommandText = "UPDATE invite SET closed = 1 WHERE uid = $u AND contact = $c COLLATE NOCASE";
        cmd.Parameters.AddWithValue("$u", uid);
        cmd.Parameters.AddWithValue("$c", contact);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Invitations qui ne correspondent plus à l'agenda : jour sans rendez-vous (déplacé ou annulé), heure changée, ou nouveau
    /// rendez-vous des mêmes personnes absent de l'invitation. Une ligne par famille et adresse, avec la raison.
    /// </summary>
    public static List<CalendarInviteUpdate> Compare(IReadOnlyList<SentInvite> invites, IReadOnlyList<RdvInfo> agenda, DateTime today)
    {
        var fr = CultureInfo.GetCultureInfo("fr-FR");
        var result = new List<CalendarInviteUpdate>();
        foreach (var group in invites.GroupBy(i => (i.FamilyKey, Contact: i.Contact.ToLowerInvariant())))
        {
            var people = group.SelectMany(i => i.People).ToHashSet();
            // Jours de rendez-vous actuels de ces personnes : première heure du jour (la famille vient ensemble).
            var rows = agenda.Where(r => people.Contains(r.Id) && r.HeureRDV.Date > today.Date).ToList();
            var now = rows.GroupBy(r => r.HeureRDV.Date).ToDictionary(g => g.Key, g => g.Min(r => r.HeureRDV));
            var names = rows.GroupBy(r => r.Id).ToDictionary(g => g.Key, g => $"{g.First().Prenom} {g.First().Nom}".Trim());
            var reasons = new List<string>();
            foreach (var sent in group)
            {
                if (!now.TryGetValue(sent.Start.Date, out var start)) reasons.Add($"RDV du {sent.Start.ToString("ddd dd/MM", fr)} déplacé ou annulé");
                else
                {
                    if (start.TimeOfDay != sent.Start.TimeOfDay) reasons.Add($"heure changée le {sent.Start:dd/MM} ({sent.Start:HH:mm} → {start:HH:mm})");
                    // Plusieurs personnes ce jour-là : une qui n'y est plus (déplacée, annulée), une qui s'ajoute.
                    var there = rows.Where(r => r.HeureRDV.Date == sent.Start.Date).Select(r => r.Id).ToHashSet();
                    if (sent.DayPeople is { Count: > 0 } before)
                    {
                        var gone = before.Where(id => !there.Contains(id)).ToList();
                        var come = there.Where(id => !before.Contains(id)).ToList();
                        if (gone.Count > 0) reasons.Add($"le {sent.Start:dd/MM}, plus de RDV pour {gone.Count} personne(s) de l'invitation");
                        if (come.Count > 0) reasons.Add($"le {sent.Start:dd/MM}, RDV ajouté pour {string.Join(", ", come.Select(id => names.TryGetValue(id, out var n) ? n : "une personne"))}");
                    }
                }
            }
            var sentDays = group.Select(i => i.Start.Date).ToHashSet();
            foreach (var day in now.Keys.Where(d => !sentDays.Contains(d)).OrderBy(d => d))
                reasons.Add($"nouveau RDV le {now[day].ToString("ddd dd/MM à HH:mm", fr)}");
            if (reasons.Count == 0) continue;
            var last = group.OrderByDescending(i => i.SentUtc).First();
            result.Add(new CalendarInviteUpdate
            {
                PatientId = last.CardPatientId, FamilyKey = group.Key.FamilyKey, Contact = last.Contact,
                Names = string.Join(", ", group.Select(i => i.Names).Distinct()), Reason = string.Join(" ; ", reasons),
                SentAt = last.SentUtc.ToLocalTime(),
            });
        }
        return result.OrderBy(u => u.SentAt).ToList();
    }
}
