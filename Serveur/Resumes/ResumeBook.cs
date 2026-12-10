using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using EyeChat.Fundus;
using Microsoft.Data.Sqlite;

namespace ChatServeur.Resumes;

/// <summary>Entrée du résumé tenu par EyeChat : une date (facultative), un œil, un texte modifiable.</summary>
public sealed record ResumeBookEntry(long Id, int Patient, DateTime? Date, string DateText, bool Approximate, ResumeEye Eye, string Text,
    string Source, DateTime CreatedUtc, string CreatedBy, DateTime UpdatedUtc, string UpdatedBy, int Version)
{
    public const string FromStudio = "RSE StudioV";
    public const string Typed = "Saisie";
    public const string FromPachymetry = "Pachymétrie";
    public const string FromConsultation = "Consultation";

    /// <summary>Sous la forme lue par les présentations (thèmes et produit déduits du texte).</summary>
    public ResumeEntry ToView() => new((int)Math.Min(Id, int.MaxValue), Date, DateText, Approximate, Eye, ResumeView.EyeLabel(Eye), Text,
        ResumeView.Tags(Text), ResumeView.DrugOf(Text));
}

public sealed record ResumeSyncResult(int Read, int Added, int AlreadyThere, bool Created, int RsePostIts = -1, int OtherPostIts = 0, int Merged = 0)
{
    public string Summary => (RsePostIts == 0
        ? "Aucun RSE de ce patient dans la base d'EyeChat"
          + (OtherPostIts > 0 ? $" ({OtherPostIts} post-it d'une autre couleur que celle des RSE : réglage « couleur des RSE » de la page Résumés)." : ".")
        : Created
        ? $"Résumé EyeChat créé : {Added} ligne(s) reprises des RSE."
        : Added > 0 ? $"{Added} nouvelle(s) ligne(s) reprise(s) des RSE ({AlreadyThere} déjà là, modifiées ou supprimées dans EyeChat comprises)."
        : $"Rien de nouveau dans les RSE ({AlreadyThere} ligne(s) déjà reprises).")
        + (Merged > 0 ? $" {Merged} ligne(s) regroupée(s) avec une autre de la même date ou en double." : "");
}

/// <summary>Deux postes ont modifié la même entrée : la seconde modification est refusée.</summary>
public sealed class ResumeConflictException(string message) : Exception(message);

/// <summary>
/// Résumé du patient tenu par EyeChat, qui devient la référence : une entrée par date, modifiable, ajoutée ou supprimée
/// dans EyeChat. Il est créé à partir des RSE de StudioV (copiés sur le serveur), puis les nouveautés des RSE sont
/// reprises sans jamais écraser ni faire revenir ce qui a été modifié ou supprimé dans EyeChat. StudioV n'est jamais modifié.
/// Une entrée supprimée est gardée (marquée) pour ne pas revenir à la reprise suivante.
/// </summary>
public sealed class ResumeBook
{
    private readonly ResumeStore store;
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public ResumeBook(ResumeStore store)
    {
        this.store = store;
        using var c = store.OpenConnection();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS book (patient_id INTEGER PRIMARY KEY, created_utc TEXT NOT NULL, created_by TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS entry (id INTEGER PRIMARY KEY AUTOINCREMENT, patient_id INTEGER NOT NULL, date TEXT, date_text TEXT NOT NULL,
                approximate INTEGER NOT NULL, eye TEXT NOT NULL, text TEXT NOT NULL, source TEXT NOT NULL, source_key TEXT, original TEXT,
                created_utc TEXT NOT NULL, created_by TEXT NOT NULL, updated_utc TEXT NOT NULL, updated_by TEXT NOT NULL,
                version INTEGER NOT NULL DEFAULT 1, deleted INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX IF NOT EXISTS entry_patient ON entry(patient_id);
            CREATE UNIQUE INDEX IF NOT EXISTS entry_source ON entry(patient_id, source_key) WHERE source_key IS NOT NULL;
            """;
        cmd.ExecuteNonQuery();
    }

    private static string U(DateTime utc) => utc.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
    private static DateTime P(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..32];
    private static string EyeCode(ResumeEye e) => e switch { ResumeEye.Right => "OD", ResumeEye.Left => "OG", ResumeEye.Both => "ODG", _ => "G" };
    public static ResumeEye EyeFrom(string? code) => code switch { "OD" => ResumeEye.Right, "OG" => ResumeEye.Left, "ODG" => ResumeEye.Both, _ => ResumeEye.General };

    /// <summary>Résumé du patient pour les postes.</summary>
    public EyeChat.SmsMail.ResumeSheet Sheet(int patient, string notice = "")
    {
        var rse = store.Settings().RseColor;
        var lines = Entries(patient).Select(e => new EyeChat.SmsMail.ResumeLine(e.Id, e.DateText, e.Approximate, EyeCode(e.Eye), e.Text, e.Source,
            e.UpdatedBy, e.UpdatedUtc, e.Version)).ToList();
        return new EyeChat.SmsMail.ResumeSheet(patient, Exists(patient), store.For(patient).Count(p => p.Color == rse), lines, notice);
    }

    public bool Exists(int patient)
    {
        using var c = store.OpenConnection();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM book WHERE patient_id = $p";
        cmd.Parameters.AddWithValue("$p", patient);
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }

    /// <summary>Entrées actuelles (non supprimées), dans l'ordre chronologique (sans date en tête).</summary>
    public List<ResumeBookEntry> Entries(int patient)
    {
        using var c = store.OpenConnection();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT id, patient_id, date, date_text, approximate, eye, text, source, created_utc, created_by, updated_utc, updated_by, version
            FROM entry WHERE patient_id = $p AND deleted = 0 ORDER BY date IS NOT NULL, date, id
            """;
        cmd.Parameters.AddWithValue("$p", patient);
        using var r = cmd.ExecuteReader();
        var list = new List<ResumeBookEntry>();
        while (r.Read())
            list.Add(new ResumeBookEntry(r.GetInt64(0), r.GetInt32(1), r.IsDBNull(2) ? null : DateTime.Parse(r.GetString(2), CultureInfo.InvariantCulture),
                r.GetString(3), r.GetInt32(4) != 0, EyeFrom(r.GetString(5)), r.GetString(6), r.GetString(7), P(r.GetString(8)), r.GetString(9),
                P(r.GetString(10)), r.GetString(11), r.GetInt32(12)));
        return list;
    }

    /// <summary>
    /// Crée le résumé à partir des RSE de StudioV copiés sur le serveur, ou y ajoute les lignes nouvelles des RSE.
    /// Une ligne déjà reprise (même date, même texte), même modifiée ou supprimée depuis dans EyeChat, n'est jamais reprise à nouveau.
    /// </summary>
    public async Task<ResumeSyncResult> SyncFromStudioAsync(int patient, string user, CancellationToken ct = default)
    {
        var rseColor = store.Settings().RseColor;
        var all = store.For(patient);
        var postIts = all.Where(p => p.Color == rseColor).OrderBy(p => p.Date ?? DateTime.MinValue).ThenBy(p => p.NumPI).ToList();
        var others = all.Count(p => p.Color != rseColor);
        var parsed = ResumeView.ParseMany(postIts.Select(p => p.Text));
        await Gate.WaitAsync(ct);
        try
        {
            using var c = store.OpenConnection();
            using var tx = c.BeginTransaction();
            bool created = false;
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT OR IGNORE INTO book(patient_id, created_utc, created_by) VALUES($p, $u, $by)";
                cmd.Parameters.AddWithValue("$p", patient);
                cmd.Parameters.AddWithValue("$u", U(DateTime.UtcNow));
                cmd.Parameters.AddWithValue("$by", user);
                created = cmd.ExecuteNonQuery() > 0;
            }
            int added = 0, there = 0;
            foreach (var e in parsed.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var key = "rse|" + Hash(ResumeView.Key(e.Date, e.DateText, e.Text));
                if (Insert(c, tx, patient, e.Date, e.DateText, e.Approximate, e.Eye, Lines(e.Text), ResumeBookEntry.FromStudio, key, user)) added++;
                else there++;
            }
            RemoveTitleLines(c, tx, patient, user);
            var merged = MergeByDate(c, tx, patient, user);
            tx.Commit();
            return new ResumeSyncResult(parsed.Entries.Count, added, there, created, postIts.Count, others, (int)merged);
        }
        finally { Gate.Release(); }
    }

    /// <summary>
    /// Lignes « RSE » (ou « Résumé ») sans date reprises des RSE avant que le titre du post-it soit ignoré : retirées, si personne
    /// ne les a modifiées.
    /// </summary>
    private static void RemoveTitleLines(SqliteConnection c, SqliteTransaction tx, int patient, string user)
    {
        var ids = new List<long>();
        using (var read = c.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT id, text FROM entry WHERE patient_id = $p AND deleted = 0 AND date IS NULL AND source = $s AND version = 1";
            read.Parameters.AddWithValue("$p", patient);
            read.Parameters.AddWithValue("$s", ResumeBookEntry.FromStudio);
            using var r = read.ExecuteReader();
            while (r.Read())
                if (System.Text.RegularExpressions.Regex.IsMatch(r.GetString(1).Trim(), @"^(r\.?\s?s\.?\s?e\.?|r[ée]sum[ée])\s*:?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
                    ids.Add(r.GetInt64(0));
        }
        foreach (var id in ids)
        {
            using var del = c.CreateCommand();
            del.Transaction = tx;
            del.CommandText = "UPDATE entry SET deleted = 1, updated_utc = $u, updated_by = $by, version = version + 1 WHERE id = $id";
            del.Parameters.AddWithValue("$u", U(DateTime.UtcNow));
            del.Parameters.AddWithValue("$by", user);
            del.Parameters.AddWithValue("$id", id);
            del.ExecuteNonQuery();
        }
    }

    /// <summary>Ajoute la pachymétrie (et le TO corrigé) lue dans les consultations : une entrée par consultation, jamais deux fois.</summary>
    public async Task<int> AddPachymetryAsync(int patient, IEnumerable<PachymetryReading> readings, string user, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);
        try
        {
            using var c = store.OpenConnection();
            using var tx = c.BeginTransaction();
            EnsureBook(c, tx, patient, user);
            int added = 0;
            foreach (var p in readings.OrderBy(p => p.Date))
                if (Insert(c, tx, patient, p.Date.Date, p.Date.ToString("dd/MM/yy", CultureInfo.InvariantCulture), false, ResumeEye.Both,
                        "Pachymétrie : " + p.Summary[..p.Summary.LastIndexOf(" (le ", StringComparison.Ordinal)], ResumeBookEntry.FromPachymetry, "pachy|" + p.ConsultationId, user))
                    added++;
            MergeByDate(c, tx, patient, user);
            tx.Commit();
            return added;
        }
        finally { Gate.Release(); }
    }

    /// <summary>
    /// Ajoute ce qui est utile de chaque consultation (tonus, traitement, constatations anormales, conclusions : voir
    /// <see cref="ConsultationDigest"/>), une fois par consultation ; une ligne supprimée dans EyeChat ne revient pas.
    /// Renvoie (consultations avec quelque chose d'utile, lignes ajoutées).
    /// </summary>
    public async Task<(int Useful, int Added)> AddConsultationsAsync(int patient, IEnumerable<FoConsultation> consultations, string user, CancellationToken ct = default)
    {
        var digests = consultations.Select(c => (c, text: ConsultationDigest.Of(c))).Where(x => x.text.Length > 0)
            .OrderBy(x => x.c.Date).ThenBy(x => x.c.Id, StringComparer.Ordinal).ToList();
        await Gate.WaitAsync(ct);
        try
        {
            using var c = store.OpenConnection();
            using var tx = c.BeginTransaction();
            EnsureBook(c, tx, patient, user);
            int added = 0;
            foreach (var (consultation, text) in digests)
                if (Insert(c, tx, patient, consultation.Date.Date, consultation.Date.ToString("dd/MM/yy", CultureInfo.InvariantCulture), false, ResumeEye.General,
                        text, ResumeBookEntry.FromConsultation, "consult|" + consultation.Id, user))
                    added++;
            MergeByDate(c, tx, patient, user);
            tx.Commit();
            return (digests.Count, added);
        }
        finally { Gate.Release(); }
    }

    /// <summary>
    /// Import du fichier préparé hors du cabinet par l'outil ResumeTri (consultations déjà triées) : une entrée par consultation,
    /// regroupée par date avec le reste du résumé. Une consultation déjà reprise (ou supprimée du résumé) n'est pas reprise.
    /// </summary>
    public async Task<(int Patients, int Added, int AlreadyThere)> ImportConsultationResumesAsync(IEnumerable<ConsultationResumeItem> items, string user, CancellationToken ct = default)
    {
        int patients = 0, added = 0, already = 0;
        foreach (var group in items.Where(i => i.Patient > 0 && !string.IsNullOrWhiteSpace(i.Id) && !string.IsNullOrWhiteSpace(i.Text))
                     .GroupBy(i => i.Patient).OrderBy(g => g.Key))
        {
            ct.ThrowIfCancellationRequested();
            await Gate.WaitAsync(ct);
            try
            {
                using var c = store.OpenConnection();
                using var tx = c.BeginTransaction();
                EnsureBook(c, tx, group.Key, user);
                foreach (var i in group.OrderBy(i => i.Date).ThenBy(i => i.Id, StringComparer.Ordinal))
                {
                    var text = Lines(i.Text);
                    if (text.Length > 20_000) text = text[..20_000];
                    if (Insert(c, tx, group.Key, i.Date.Date, i.Date.ToString("dd/MM/yy", CultureInfo.InvariantCulture), false, ResumeEye.General,
                            text, ResumeBookEntry.FromConsultation, "consult|" + i.Id.Trim(), user)) added++;
                    else already++;
                }
                MergeByDate(c, tx, group.Key, user);
                tx.Commit();
                patients++;
            }
            finally { Gate.Release(); }
        }
        return (patients, added, already);
    }

    /// <summary>Nouvelle entrée saisie dans EyeChat.</summary>
    public async Task<long> AddAsync(int patient, string? date, ResumeEye eye, string text, string user, CancellationToken ct = default)
    {
        var (d, label, approx) = CheckInput(date, text);
        await Gate.WaitAsync(ct);
        try
        {
            using var c = store.OpenConnection();
            using var tx = c.BeginTransaction();
            EnsureBook(c, tx, patient, user);
            Insert(c, tx, patient, d, label, approx, eye, Lines(text), ResumeBookEntry.Typed, null, user);
            using var id = c.CreateCommand();
            id.Transaction = tx;
            id.CommandText = "SELECT last_insert_rowid()";
            var newId = Convert.ToInt64(id.ExecuteScalar(), CultureInfo.InvariantCulture);
            // Même date qu'une ligne existante : le texte rejoint cette ligne (une ligne par date).
            var kept = MergeByDate(c, tx, patient, user, newId);
            tx.Commit();
            return kept;
        }
        finally { Gate.Release(); }
    }

    /// <summary>Modifie une entrée. Refusé si elle a changé depuis qu'on l'a lue (<paramref name="version"/>) : un autre poste l'a modifiée.</summary>
    public async Task UpdateAsync(int patient, long id, int version, string? date, ResumeEye eye, string text, string user, CancellationToken ct = default)
    {
        var (d, label, approx) = CheckInput(date, text);
        await Change(patient, id, version, """
            UPDATE entry SET date = $d, date_text = $dt, approximate = $a, eye = $e, text = $t, updated_utc = $u, updated_by = $by, version = version + 1
            WHERE id = $id AND patient_id = $p AND version = $v AND deleted = 0
            """, cmd =>
        {
            cmd.Parameters.AddWithValue("$d", d is DateTime x ? x.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : DBNull.Value);
            cmd.Parameters.AddWithValue("$dt", label);
            cmd.Parameters.AddWithValue("$a", approx ? 1 : 0);
            cmd.Parameters.AddWithValue("$e", EyeCode(eye));
            cmd.Parameters.AddWithValue("$t", Lines(text));
        }, user, ct);
    }

    /// <summary>Supprime une entrée (gardée marquée, pour qu'une reprise des RSE ne la fasse pas revenir).</summary>
    public Task DeleteAsync(int patient, long id, int version, string user, CancellationToken ct = default) =>
        Change(patient, id, version, """
            UPDATE entry SET deleted = 1, updated_utc = $u, updated_by = $by, version = version + 1
            WHERE id = $id AND patient_id = $p AND version = $v AND deleted = 0
            """, _ => { }, user, ct);

    private async Task Change(int patient, long id, int version, string sql, Action<SqliteCommand> bind, string user, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            using var c = store.OpenConnection();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$p", patient);
            cmd.Parameters.AddWithValue("$v", version);
            cmd.Parameters.AddWithValue("$u", U(DateTime.UtcNow));
            cmd.Parameters.AddWithValue("$by", user);
            bind(cmd);
            if (cmd.ExecuteNonQuery() == 0)
                throw new ResumeConflictException("Cette ligne a été modifiée ou supprimée entre-temps (sur un autre poste ?). Rechargez le résumé, puis recommencez.");
            // Date changée pour celle d'une autre ligne : les deux n'en font plus qu'une.
            using var tx = c.BeginTransaction();
            MergeByDate(c, tx, patient, user);
            tx.Commit();
        }
        finally { Gate.Release(); }
    }

    /// <summary>
    /// Retours à la ligne toujours en « \n » (les postes Windows envoient « \r » ou « \r\n ») ; les longues suites d'espaces
    /// (colonnes des post-it StudioV : « Dr X      OD = 9/10 ») deviennent un retour à la ligne.
    /// </summary>
    public static string Lines(string text)
    {
        var t = text.Replace("\r\n", "\n").Replace('\r', '\n');
        t = System.Text.RegularExpressions.Regex.Replace(t, @"(?<=\S)[ \t\u00A0]{4,}(?=\S)", "\n");
        t = System.Text.RegularExpressions.Regex.Replace(t, @"[ \t\u00A0]+(?=\n|$)", "");
        t = System.Text.RegularExpressions.Regex.Replace(t, @"\n{3,}", "\n\n");
        return t.Trim();
    }

    private static (DateTime? Date, string Label, bool Approximate) CheckInput(string? date, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("Le texte est vide.");
        if (text.Length > 20000) throw new ArgumentException("Texte trop long (20 000 caractères au plus).");
        if (string.IsNullOrWhiteSpace(date)) return (null, "", false);
        return ResumeView.ParseDate(date) is { } parsed ? (parsed.Date, parsed.Text, parsed.Approximate)
            : throw new ArgumentException($"Date « {date.Trim()} » non comprise. Exemples : 12/03/24, 12/03/2024, oct 2022, printemps 2003, 2019.");
    }

    private static void EnsureBook(SqliteConnection c, SqliteTransaction tx, int patient, string user)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR IGNORE INTO book(patient_id, created_utc, created_by) VALUES($p, $u, $by)";
        cmd.Parameters.AddWithValue("$p", patient);
        cmd.Parameters.AddWithValue("$u", U(DateTime.UtcNow));
        cmd.Parameters.AddWithValue("$by", user);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Auteur affiché des regroupements et remises en forme faits par EyeChat (pas par la personne qui a ouvert le résumé).</summary>
    public const string Automatic = "EyeChat (regroupement automatique)";

    /// <summary>Clé de regroupement : la date exacte, sinon la date approximative telle qu'écrite (« oct 2022 ») ; null sans date.</summary>
    public static string? DateKey(DateTime? date, string dateText, bool approximate) =>
        date is DateTime d && !approximate ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        : dateText.Trim().Length > 0 ? "~" + ResumeView.Normalize(dateText) : null;

    /// <summary>
    /// Une ligne par date : les lignes d'un patient à la même date sont réunies dans la plus ancienne (textes à la suite, œil indiqué
    /// devant chaque texte quand ils diffèrent), les autres sont marquées supprimées (une reprise des RSE ne les fait pas revenir).
    /// Un texte déjà présent (ou contenu dans un autre) n'est gardé qu'une fois ; sans date, seuls les doublons sont retirés.
    /// Renvoie le nombre de lignes retirées, ou, avec <paramref name="follow"/>, l'id de la ligne où celle-ci a abouti.
    /// </summary>
    private static long MergeByDate(SqliteConnection c, SqliteTransaction tx, int patient, string user, long follow = 0)
    {
        var rows = new List<(long Id, string? Key, string Eye, string Text)>();
        using (var read = c.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT id, date, date_text, approximate, eye, text FROM entry WHERE patient_id = $p AND deleted = 0 ORDER BY id";
            read.Parameters.AddWithValue("$p", patient);
            using var r = read.ExecuteReader();
            while (r.Read())
                rows.Add((r.GetInt64(0), DateKey(r.IsDBNull(1) ? null : DateTime.Parse(r.GetString(1), CultureInfo.InvariantCulture), r.GetString(2), r.GetInt32(3) != 0),
                    r.GetString(4), r.GetString(5)));
        }
        var now = U(DateTime.UtcNow);
        // Textes repris avant ce nettoyage (espaces de mise en colonnes de StudioV) : remis en forme une fois.
        for (var i = 0; i < rows.Count; i++)
        {
            var tidy = Lines(rows[i].Text);
            if (tidy == rows[i].Text || tidy.Length == 0) continue;
            using var fix = c.CreateCommand();
            fix.Transaction = tx;
            fix.CommandText = "UPDATE entry SET text = $t, updated_utc = $u, updated_by = $by, version = version + 1 WHERE id = $id";
            fix.Parameters.AddWithValue("$u", now);
            fix.Parameters.AddWithValue("$by", Automatic);
            fix.Parameters.AddWithValue("$t", tidy);
            fix.Parameters.AddWithValue("$id", rows[i].Id);
            fix.ExecuteNonQuery();
            rows[i] = rows[i] with { Text = tidy };
        }
        long removed = 0, landed = follow;
        static string Same(string t) => System.Text.RegularExpressions.Regex.Replace(ResumeView.Normalize(t), @"[\s.,;:!\-–—•*]+", " ").Trim();
        foreach (var group in rows.GroupBy(r => r.Key ?? "#" + Same(r.Text)).Where(g => g.Count() > 1))
        {
            var list = group.ToList();
            var named = list.Select(r => r.Eye).Where(e => e != "G").Distinct().ToList();
            var mixed = list.Select(r => r.Eye).Distinct().Count() > 1;
            var parts = new List<(string Norm, string Text)>();
            foreach (var r in list)
            {
                var norm = Same(r.Text);
                if (norm.Length == 0 || parts.Any(p => p.Norm.Contains(norm, StringComparison.Ordinal))) continue;
                parts.RemoveAll(p => norm.Contains(p.Norm, StringComparison.Ordinal));
                var text = r.Text.Trim();
                if (mixed && r.Eye != "G" && !text.StartsWith(r.Eye + " ", StringComparison.OrdinalIgnoreCase)) text = r.Eye + " : " + text;
                parts.Add((norm, text));
            }
            using (var up = c.CreateCommand())
            {
                up.Transaction = tx;
                up.CommandText = "UPDATE entry SET text = $t, eye = $e, updated_utc = $u, updated_by = $by, version = version + 1 WHERE id = $id";
                up.Parameters.AddWithValue("$t", string.Join("\n", parts.Select(p => p.Text)));
                up.Parameters.AddWithValue("$e", named.Count == 0 ? "G" : named.Count == 1 ? named[0] : "ODG");
                up.Parameters.AddWithValue("$u", now);
                up.Parameters.AddWithValue("$by", Automatic);
                up.Parameters.AddWithValue("$id", list[0].Id);
                up.ExecuteNonQuery();
            }
            foreach (var r in list.Skip(1))
            {
                using var del = c.CreateCommand();
                del.Transaction = tx;
                del.CommandText = "UPDATE entry SET deleted = 1, updated_utc = $u, updated_by = $by, version = version + 1 WHERE id = $id";
                del.Parameters.AddWithValue("$u", now);
                del.Parameters.AddWithValue("$by", Automatic);
                del.Parameters.AddWithValue("$id", r.Id);
                del.ExecuteNonQuery();
                removed++;
                if (r.Id == follow) landed = list[0].Id;
            }
        }
        return follow != 0 ? landed : removed;
    }

    /// <summary>Ajoute une entrée ; false si une entrée de même origine (<paramref name="key"/>) existe déjà, même supprimée.</summary>
    private static bool Insert(SqliteConnection c, SqliteTransaction tx, int patient, DateTime? date, string dateText, bool approximate, ResumeEye eye,
        string text, string source, string? key, string user)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR IGNORE INTO entry(patient_id, date, date_text, approximate, eye, text, source, source_key, original, created_utc, created_by, updated_utc, updated_by)
            VALUES($p, $d, $dt, $a, $e, $t, $s, $k, $o, $u, $by, $u, $by)
            """;
        var now = U(DateTime.UtcNow);
        cmd.Parameters.AddWithValue("$p", patient);
        cmd.Parameters.AddWithValue("$d", date is DateTime d ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : DBNull.Value);
        cmd.Parameters.AddWithValue("$dt", dateText);
        cmd.Parameters.AddWithValue("$a", approximate ? 1 : 0);
        cmd.Parameters.AddWithValue("$e", EyeCode(eye));
        cmd.Parameters.AddWithValue("$t", text);
        cmd.Parameters.AddWithValue("$s", source);
        cmd.Parameters.AddWithValue("$k", (object?)key ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$o", key != null ? text : DBNull.Value);
        cmd.Parameters.AddWithValue("$u", now);
        cmd.Parameters.AddWithValue("$by", user);
        return cmd.ExecuteNonQuery() > 0;
    }
}

/// <summary>Consultations d'un patient (texte REFRACTION et Observation), pour en tirer la pachymétrie.</summary>
public interface IResumeConsultationSource
{
    IReadOnlyList<FoConsultation> Read(int patient, CancellationToken ct);
}
