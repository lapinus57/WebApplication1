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

    /// <summary>Sous la forme lue par les présentations (thèmes et produit déduits du texte).</summary>
    public ResumeEntry ToView() => new((int)Math.Min(Id, int.MaxValue), Date, DateText, Approximate, Eye, ResumeView.EyeLabel(Eye), Text,
        ResumeView.Tags(Text), ResumeView.DrugOf(Text));
}

public sealed record ResumeSyncResult(int Read, int Added, int AlreadyThere, bool Created, int RsePostIts = -1, int OtherPostIts = 0, string StudioError = "")
{
    public string Summary => (RsePostIts == 0
        ? "Aucun RSE pour ce patient (ni dans StudioV, ni dans la copie du serveur)"
          + (OtherPostIts > 0 ? $" : {OtherPostIts} post-it d'une autre couleur que celle des RSE (réglage « couleur des RSE » de la page Résumés)." : ".")
        : Created
        ? $"Résumé EyeChat créé : {Added} ligne(s) reprises des RSE de StudioV."
        : Added > 0 ? $"{Added} nouvelle(s) ligne(s) reprise(s) des RSE de StudioV ({AlreadyThere} déjà là, modifiées ou supprimées dans EyeChat comprises)."
        : $"Rien de nouveau dans les RSE de StudioV ({AlreadyThere} ligne(s) déjà reprises).")
        + (StudioError.Length > 0 ? " StudioV illisible pour l'instant (" + StudioError + ") : seule la copie du serveur a été lue." : "");
}

/// <summary>Post-it d'un patient lus directement dans StudioV, en lecture seule (rien n'y est jamais écrit).</summary>
public interface IStudioPostItReader
{
    IReadOnlyList<StudioPostIt> ForPatient(int patient, CancellationToken ct);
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
    /// <param name="studio">Post-it du patient lus à l'instant dans StudioV (null : StudioV non lu) ; ils complètent ou remplacent
    /// (même NumPI) ceux de la copie du serveur, pour reprendre aussi les RSE écrits ou changés depuis le dernier import.</param>
    public async Task<ResumeSyncResult> SyncFromStudioAsync(int patient, string user, CancellationToken ct = default,
        IReadOnlyList<StudioPostIt>? studio = null, string studioError = "")
    {
        var rseColor = store.Settings().RseColor;
        var all = store.For(patient).ToDictionary(p => p.NumPI, p => new StudioPostIt(p.NumPI, patient, p.Date, p.Color, p.Text));
        foreach (var p in studio ?? Array.Empty<StudioPostIt>())
            if (p.Patient == patient && !string.IsNullOrWhiteSpace(p.Text)) all[p.NumPI] = p;
        var postIts = all.Values.Where(p => p.Color == rseColor).OrderBy(p => p.Date ?? DateTime.MinValue).ThenBy(p => p.NumPI).ToList();
        var others = all.Values.Count(p => p.Color != rseColor);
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
                if (Insert(c, tx, patient, e.Date, e.DateText, e.Approximate, e.Eye, e.Text, ResumeBookEntry.FromStudio, key, user)) added++;
                else there++;
            }
            tx.Commit();
            return new ResumeSyncResult(parsed.Entries.Count, added, there, created, postIts.Count, others, studioError);
        }
        finally { Gate.Release(); }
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
            tx.Commit();
            return added;
        }
        finally { Gate.Release(); }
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
            Insert(c, tx, patient, d, label, approx, eye, text.Trim(), ResumeBookEntry.Typed, null, user);
            using var id = c.CreateCommand();
            id.Transaction = tx;
            id.CommandText = "SELECT last_insert_rowid()";
            var newId = Convert.ToInt64(id.ExecuteScalar(), CultureInfo.InvariantCulture);
            tx.Commit();
            return newId;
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
            cmd.Parameters.AddWithValue("$t", text.Trim());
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
        }
        finally { Gate.Release(); }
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
