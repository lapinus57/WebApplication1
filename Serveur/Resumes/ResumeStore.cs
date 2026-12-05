using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace ChatServeur.Resumes;

/// <summary>Post-it de StudioV (table tPostIT) : seuls les champs utiles à EyeChat.</summary>
public sealed record StudioPostIt(int NumPI, int Patient, DateTime? Date, int? Color, string Text);

/// <summary>Post-it importé, tel que la page et le futur post-it résumé le lisent.</summary>
/// <param name="Kind">« utile » : gardé au tri des post-it ; vide : importé comme RSE.</param>
public sealed record ImportedPostIt(int NumPI, DateTime? Date, int? Color, string Text, DateTime ImportedUtc, string Kind = "");

/// <summary>Réglages de l'import : fichier copie de tPostIT, couleur des RSE, suppression dans la copie.</summary>
/// <param name="RseOnly">N'importer (et ne supprimer du fichier copie) que les post-it de la couleur des RSE.</param>
public sealed record ResumeSettings(string FilePath, int RseColor, bool DeleteImported, bool RseOnly = true)
{
    /// <summary>Couleur de fond des post-it RSE dans StudioV (vert clair).</summary>
    public const int DefaultRseColor = 12648392;
}

/// <summary>Résultat d'un import.</summary>
public sealed record ResumeImportResult(int Read, int Added, int Changed, int Unchanged, int Rse, int Formatted, int Skipped, int Deleted, bool DeleteAsked, TimeSpan Duration, int Other = 0)
{
    public string Summary => $"{Read:N0} post-it lus : {Added:N0} nouveaux, {Changed:N0} modifiés, {Unchanged:N0} déjà là ; {Rse:N0} RSE (couleur)"
        + (Other > 0 ? $", {Other:N0} autres post-it (pas RSE) laissés dans le fichier" : "")
        + (Formatted > 0 ? $", {Formatted:N0} avec mise en forme (gardée telle quelle)" : "")
        + (Skipped > 0 ? $", {Skipped:N0} vides ou sans patient laissés dans le fichier" : "")
        + (DeleteAsked ? $" ; {Deleted:N0} supprimés du fichier copie" : "")
        + $" ({Duration.TotalSeconds:0.#} s).";
}

/// <summary>Chiffres de la copie (sans contenu).</summary>
public sealed record ResumeStats(int PostIts, int Patients, int Rse, int RsePatients, long Characters, int MinNumPI, int MaxNumPI,
    DateTime? LastImportUtc, string LastSummary, string LastError, int Useful = 0, int Discarded = 0);

/// <summary>
/// Post-it de StudioV copiés sur le serveur du cabinet (data\resumes.db), un par NumPI : base du futur post-it résumé.
/// Données médicales nominatives : elles restent sur le serveur du cabinet. Un import ajoute ou met à jour, il ne retire
/// jamais rien (les post-it importés sont supprimés du fichier copie, pas d'ici).
/// </summary>
public sealed class ResumeStore
{
    private readonly string _connectionString;
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public ResumeStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            DROP TABLE IF EXISTS resume;
            CREATE TABLE IF NOT EXISTS postit (num_pi INTEGER PRIMARY KEY, patient_id INTEGER NOT NULL, date_pi TEXT, color INTEGER,
                text TEXT NOT NULL, hash TEXT NOT NULL, imported_utc TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS postit_patient ON postit(patient_id);
            CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS discarded (num_pi INTEGER PRIMARY KEY, decided_utc TEXT NOT NULL);
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('postit') WHERE name = 'kind'";
        if (Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
        {
            cmd.CommandText = "ALTER TABLE postit ADD COLUMN kind TEXT";
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Même base (resumes.db) pour le résumé modifiable (<see cref="ResumeBook"/>).</summary>
    internal SqliteConnection OpenConnection() => Open();

    private SqliteConnection Open() { var c = new SqliteConnection(_connectionString); c.Open(); return c; }
    private static string U(DateTime utc) => utc.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
    private static DateTime P(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
    private static string Hash(StudioPostIt p) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{p.Patient}|{p.Date?.ToString("s", CultureInfo.InvariantCulture)}|{p.Color}|{p.Text}")));

    /// <summary>Texte mis en forme (RTF ou texte enrichi Access en HTML).</summary>
    public static bool IsFormatted(string text)
    {
        var t = text.TrimStart();
        return t.StartsWith("{\\rtf", StringComparison.Ordinal) || t.StartsWith("<div", StringComparison.OrdinalIgnoreCase) || t.StartsWith("<font", StringComparison.OrdinalIgnoreCase);
    }

    private static string? Meta(SqliteConnection c, string key)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    private static void SetMeta(SqliteConnection c, SqliteTransaction? t, string key, string value)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = t;
        cmd.CommandText = "INSERT INTO meta(key, value) VALUES($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    public ResumeSettings Settings()
    {
        using var c = Open();
        return new ResumeSettings(Meta(c, "file_path") ?? "",
            int.TryParse(Meta(c, "rse_color"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var color) ? color : ResumeSettings.DefaultRseColor,
            Meta(c, "delete_imported") != "false", Meta(c, "rse_only") != "false");
    }

    public void SaveSettings(ResumeSettings settings)
    {
        using var c = Open();
        using var t = c.BeginTransaction();
        SetMeta(c, t, "file_path", settings.FilePath.Trim());
        SetMeta(c, t, "rse_color", settings.RseColor.ToString(CultureInfo.InvariantCulture));
        SetMeta(c, t, "delete_imported", settings.DeleteImported ? "true" : "false");
        SetMeta(c, t, "rse_only", settings.RseOnly ? "true" : "false");
        t.Commit();
    }

    public void RecordError(string message)
    {
        using var c = Open();
        SetMeta(c, null, "last_error", message);
        SetMeta(c, null, "last_error_utc", U(DateTime.UtcNow));
    }

    public void RecordSummary(string summary)
    {
        using var c = Open();
        SetMeta(c, null, "last_summary", summary);
    }

    /// <summary>
    /// Ajoute ou met à jour les post-it lus (par NumPI). Renvoie le résultat et les NumPI désormais identiques ici,
    /// les seuls qu'on peut retirer du fichier copie.
    /// </summary>
    public async Task<(ResumeImportResult Result, List<int> Stored)> UpsertAsync(IEnumerable<StudioPostIt> rows, int rseColor, bool rseOnly = false, CancellationToken ct = default, string? kind = null)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await Gate.WaitAsync(ct);
        try
        {
            using var c = Open();
            var existing = new Dictionary<int, string>();
            using (var read = c.CreateCommand())
            {
                read.CommandText = "SELECT num_pi, hash FROM postit";
                using var r = read.ExecuteReader();
                while (r.Read()) existing[r.GetInt32(0)] = r.GetString(1);
            }
            using var t = c.BeginTransaction();
            var now = U(DateTime.UtcNow);
            int readCount = 0, added = 0, changed = 0, unchanged = 0, rse = 0, formatted = 0, skipped = 0, other = 0;
            var stored = new List<int>();
            var seen = new HashSet<int>();
            using var upsert = c.CreateCommand();
            upsert.Transaction = t;
            upsert.CommandText = """
                INSERT INTO postit(num_pi, patient_id, date_pi, color, text, hash, imported_utc, kind) VALUES($n, $p, $d, $c, $t, $h, $u, $k)
                ON CONFLICT(num_pi) DO UPDATE SET patient_id = excluded.patient_id, date_pi = excluded.date_pi, color = excluded.color,
                    text = excluded.text, hash = excluded.hash, imported_utc = excluded.imported_utc, kind = COALESCE(excluded.kind, postit.kind)
                """;
            var pN = upsert.Parameters.Add("$n", SqliteType.Integer); var pP = upsert.Parameters.Add("$p", SqliteType.Integer);
            var pD = upsert.Parameters.Add("$d", SqliteType.Text); var pC = upsert.Parameters.Add("$c", SqliteType.Integer);
            var pT = upsert.Parameters.Add("$t", SqliteType.Text); var pH = upsert.Parameters.Add("$h", SqliteType.Text);
            var pU = upsert.Parameters.Add("$u", SqliteType.Text);
            upsert.Parameters.Add("$k", SqliteType.Text).Value = (object?)kind ?? DBNull.Value;
            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                if (rseOnly && row.Color != rseColor) { other++; continue; }
                if (row.NumPI <= 0 || row.Patient <= 0 || string.IsNullOrWhiteSpace(row.Text) || !seen.Add(row.NumPI)) { skipped++; continue; }
                readCount++;
                if (row.Color == rseColor) rse++;
                if (IsFormatted(row.Text)) formatted++;
                var hash = Hash(row);
                stored.Add(row.NumPI);
                if (existing.TryGetValue(row.NumPI, out var old) && old == hash) { unchanged++; continue; }
                if (existing.ContainsKey(row.NumPI)) changed++; else added++;
                pN.Value = row.NumPI; pP.Value = row.Patient; pD.Value = row.Date is DateTime d ? d.ToString("s", CultureInfo.InvariantCulture) : DBNull.Value;
                pC.Value = row.Color is int color ? color : DBNull.Value; pT.Value = row.Text; pH.Value = hash; pU.Value = now;
                upsert.ExecuteNonQuery();
            }
            var result = new ResumeImportResult(readCount, added, changed, unchanged, rse, formatted, skipped, 0, false, clock.Elapsed, other);
            SetMeta(c, t, "last_import_utc", now);
            SetMeta(c, t, "last_summary", result.Summary);
            SetMeta(c, t, "last_error", "");
            t.Commit();
            return (result, stored);
        }
        finally { Gate.Release(); }
    }

    /// <summary>Retire de la copie du serveur les post-it qui n'ont pas la couleur des RSE ; renvoie leur nombre.</summary>
    public async Task<int> RemoveOthersAsync(int rseColor, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "DELETE FROM postit WHERE kind IS NULL AND (color IS NULL OR color <> $c)";
            cmd.Parameters.AddWithValue("$c", rseColor);
            return cmd.ExecuteNonQuery();
        }
        finally { Gate.Release(); }
    }

    /// <summary>Remise à zéro : vide la copie du serveur (les réglages sont gardés) ; renvoie le nombre de post-it effacés.</summary>
    public async Task<int> ResetAsync(CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);
        try
        {
            using var c = Open();
            using var t = c.BeginTransaction();
            using var cmd = c.CreateCommand();
            cmd.Transaction = t;
            cmd.CommandText = "DELETE FROM postit";
            var removed = cmd.ExecuteNonQuery();
            cmd.CommandText = "DELETE FROM discarded";
            cmd.ExecuteNonQuery();
            cmd.CommandText = "DELETE FROM meta WHERE key IN ('last_import_utc', 'last_summary', 'last_error', 'last_error_utc')";
            cmd.ExecuteNonQuery();
            t.Commit();
            return removed;
        }
        finally { Gate.Release(); }
    }

    /// <summary>Tous les post-it gardés, pour l'export.</summary>
    public List<ResumeExportRow> ExportRows()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT num_pi, patient_id, date_pi, color, text, kind FROM postit ORDER BY num_pi";
        using var r = cmd.ExecuteReader();
        var list = new List<ResumeExportRow>();
        while (r.Read())
            list.Add(new ResumeExportRow(r.GetInt32(0), r.GetInt32(1), r.IsDBNull(2) ? null : DateTime.Parse(r.GetString(2), CultureInfo.InvariantCulture),
                r.IsDBNull(3) ? null : r.GetInt32(3), r.GetString(4), r.IsDBNull(5) ? "" : r.GetString(5)));
        return list;
    }

    /// <summary>Post-it d'un patient, du plus récent au plus ancien.</summary>
    public List<ImportedPostIt> For(int patientId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT num_pi, date_pi, color, text, imported_utc, kind FROM postit WHERE patient_id = $p ORDER BY date_pi DESC, num_pi DESC";
        cmd.Parameters.AddWithValue("$p", patientId);
        using var r = cmd.ExecuteReader();
        var list = new List<ImportedPostIt>();
        while (r.Read())
            list.Add(new ImportedPostIt(r.GetInt32(0), r.IsDBNull(1) ? null : DateTime.Parse(r.GetString(1), CultureInfo.InvariantCulture),
                r.IsDBNull(2) ? null : r.GetInt32(2), r.GetString(3), P(r.GetString(4)), r.IsDBNull(5) ? "" : r.GetString(5)));
        return list;
    }

    /// <summary>Post-it jugés inutiles au tri : seul leur NumPI est gardé, pour ne plus les proposer.</summary>
    public async Task<int> DiscardAsync(IEnumerable<int> numPIs, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);
        try
        {
            using var c = Open();
            using var t = c.BeginTransaction();
            using var cmd = c.CreateCommand();
            cmd.Transaction = t;
            cmd.CommandText = "INSERT OR IGNORE INTO discarded(num_pi, decided_utc) VALUES($n, $u)";
            var n = cmd.Parameters.Add("$n", SqliteType.Integer);
            cmd.Parameters.AddWithValue("$u", U(DateTime.UtcNow));
            var added = 0;
            foreach (var numPI in numPIs.Where(x => x > 0).Distinct()) { n.Value = numPI; added += cmd.ExecuteNonQuery(); }
            t.Commit();
            return added;
        }
        finally { Gate.Release(); }
    }

    /// <summary>Les post-it jugés inutiles redeviennent à trier.</summary>
    public int ClearDiscarded()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM discarded";
        return cmd.ExecuteNonQuery();
    }

    /// <summary>NumPI jugés inutiles.</summary>
    public HashSet<int> Discarded()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT num_pi FROM discarded";
        using var r = cmd.ExecuteReader();
        var all = new HashSet<int>();
        while (r.Read()) all.Add(r.GetInt32(0));
        return all;
    }

    /// <summary>NumPI présents ici, avec leur couleur (comparaison avec StudioV).</summary>
    public Dictionary<int, int?> NumPIs()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT num_pi, color FROM postit";
        using var r = cmd.ExecuteReader();
        var all = new Dictionary<int, int?>();
        while (r.Read()) all[r.GetInt32(0)] = r.IsDBNull(1) ? null : r.GetInt32(1);
        return all;
    }

    /// <summary>Patients aux RSE les plus longs (pour essayer les présentations sur des résumés chargés).</summary>
    public List<(int Patient, long Characters, int PostIts)> LongestRse(int rseColor, int count = 12)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT patient_id, SUM(LENGTH(text)) AS n, COUNT(*) FROM postit WHERE color = $c GROUP BY patient_id ORDER BY n DESC LIMIT $k";
        cmd.Parameters.AddWithValue("$c", rseColor);
        cmd.Parameters.AddWithValue("$k", count);
        using var r = cmd.ExecuteReader();
        var list = new List<(int, long, int)>();
        while (r.Read()) list.Add((r.GetInt32(0), r.GetInt64(1), r.GetInt32(2)));
        return list;
    }

    public ResumeStats Stats()
    {
        var rseColor = Settings().RseColor;
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*), COUNT(DISTINCT patient_id), SUM(color = $c), COUNT(DISTINCT CASE WHEN color = $c THEN patient_id END),
                   COALESCE(SUM(LENGTH(text)), 0), COALESCE(MIN(num_pi), 0), COALESCE(MAX(num_pi), 0), SUM(kind = 'utile'),
                   (SELECT COUNT(*) FROM discarded) FROM postit
            """;
        cmd.Parameters.AddWithValue("$c", rseColor);
        using var r = cmd.ExecuteReader();
        r.Read();
        int I(int i) => r.IsDBNull(i) ? 0 : Convert.ToInt32(r.GetValue(i), CultureInfo.InvariantCulture);
        return new ResumeStats(I(0), I(1), I(2), I(3), r.GetInt64(4), I(5), I(6),
            Meta(c, "last_import_utc") is { } last ? P(last) : null, Meta(c, "last_summary") ?? "", Meta(c, "last_error") ?? "", I(7), I(8));
    }
}
