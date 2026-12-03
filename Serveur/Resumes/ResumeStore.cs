using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ChatServeur.Resumes;

/// <summary>Où lire les résumés dans la base Access de StudioV : table, colonne du numéro de patient, colonnes de texte.</summary>
public sealed class ResumeMapping
{
    public string Table { get; set; } = "";
    public string PatientColumn { get; set; } = "";
    public List<string> Fields { get; set; } = new();
    /// <summary>Nouvel import chaque nuit (après 3 h), pour suivre ce qui est écrit dans StudioV.</summary>
    public bool Nightly { get; set; } = true;
    public bool IsComplete => Table.Length > 0 && PatientColumn.Length > 0 && Fields.Count > 0;
}

/// <summary>Résultat d'un import.</summary>
public sealed record ResumeImportResult(int Read, int Added, int Changed, int Unchanged, int Removed, int Rtf, int Skipped, TimeSpan Duration)
{
    public string Summary => $"{Read:N0} textes lus : {Added:N0} nouveaux, {Changed:N0} modifiés, {Unchanged:N0} identiques, {Removed:N0} retirés"
        + (Skipped > 0 ? $", {Skipped:N0} lignes sans numéro de patient ignorées" : "")
        + (Rtf > 0 ? $", dont {Rtf:N0} en RTF (mise en forme Word, gardée telle quelle)" : "")
        + $" ({Duration.TotalSeconds:0.#} s).";
}

public sealed record ResumeText(string Field, string Text, DateTime ImportedUtc);

/// <summary>Chiffres de la base des résumés (sans contenu).</summary>
public sealed record ResumeStats(int Patients, int Texts, long Characters, Dictionary<string, int> PerField, DateTime? LastImportUtc, string LastSummary, string LastError);

/// <summary>
/// Copie des résumés de StudioV sur le serveur du cabinet (data\resumes.db), lue dans Access en lecture seule. Données
/// médicales nominatives : elles restent sur le serveur du cabinet. Les futures modifications faites dans EyeChat iront
/// dans une table à part, jamais écrasées par l'import.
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
            CREATE TABLE IF NOT EXISTS resume (patient_id INTEGER NOT NULL, field TEXT NOT NULL, text TEXT NOT NULL, hash TEXT NOT NULL,
                imported_utc TEXT NOT NULL, PRIMARY KEY (patient_id, field));
            CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            """;
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection Open() { var c = new SqliteConnection(_connectionString); c.Open(); return c; }
    private static string U(DateTime utc) => utc.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
    private static DateTime P(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private string? Meta(SqliteConnection c, string key)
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

    public ResumeMapping? Mapping()
    {
        using var c = Open();
        return Meta(c, "mapping") is { } json ? JsonSerializer.Deserialize<ResumeMapping>(json) : null;
    }

    public void SaveMapping(ResumeMapping mapping)
    {
        using var c = Open();
        SetMeta(c, null, "mapping", JsonSerializer.Serialize(mapping));
    }

    public void RecordError(string message)
    {
        using var c = Open();
        SetMeta(c, null, "last_error", message);
        SetMeta(c, null, "last_error_utc", U(DateTime.UtcNow));
    }

    /// <summary>
    /// Remplace la copie par ce qui vient d'être lu : textes nouveaux ou modifiés enregistrés, textes disparus de StudioV retirés.
    /// </summary>
    public async Task<ResumeImportResult> ReplaceAsync(IEnumerable<(int Patient, string Field, string Text)> rows, int skipped, CancellationToken ct = default)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await Gate.WaitAsync(ct);
        try
        {
            using var c = Open();
            var existing = new Dictionary<(int, string), string>();
            using (var read = c.CreateCommand())
            {
                read.CommandText = "SELECT patient_id, field, hash FROM resume";
                using var r = read.ExecuteReader();
                while (r.Read()) existing[(r.GetInt32(0), r.GetString(1))] = r.GetString(2);
            }
            using var t = c.BeginTransaction();
            var now = U(DateTime.UtcNow);
            int readCount = 0, added = 0, changed = 0, unchanged = 0, rtf = 0;
            var seen = new HashSet<(int, string)>();
            using var upsert = c.CreateCommand();
            upsert.Transaction = t;
            upsert.CommandText = """
                INSERT INTO resume(patient_id, field, text, hash, imported_utc) VALUES($p, $f, $t, $h, $u)
                ON CONFLICT(patient_id, field) DO UPDATE SET text = excluded.text, hash = excluded.hash, imported_utc = excluded.imported_utc
                """;
            var pP = upsert.Parameters.Add("$p", SqliteType.Integer); var pF = upsert.Parameters.Add("$f", SqliteType.Text);
            var pT = upsert.Parameters.Add("$t", SqliteType.Text); var pH = upsert.Parameters.Add("$h", SqliteType.Text);
            var pU = upsert.Parameters.Add("$u", SqliteType.Text);
            foreach (var (patient, field, text) in rows)
            {
                ct.ThrowIfCancellationRequested();
                if (patient <= 0 || string.IsNullOrWhiteSpace(text)) continue;
                var key = (patient, field);
                if (!seen.Add(key)) continue; // doublon dans Access : la première ligne compte
                readCount++;
                if (text.TrimStart().StartsWith("{\\rtf", StringComparison.Ordinal)) rtf++;
                var hash = Hash(text);
                if (existing.TryGetValue(key, out var old) && old == hash) { unchanged++; continue; }
                if (existing.ContainsKey(key)) changed++; else added++;
                pP.Value = patient; pF.Value = field; pT.Value = text; pH.Value = hash; pU.Value = now;
                upsert.ExecuteNonQuery();
            }
            var removed = 0;
            using (var delete = c.CreateCommand())
            {
                delete.Transaction = t;
                delete.CommandText = "DELETE FROM resume WHERE patient_id = $p AND field = $f";
                var dP = delete.Parameters.Add("$p", SqliteType.Integer); var dF = delete.Parameters.Add("$f", SqliteType.Text);
                foreach (var key in existing.Keys.Where(k => !seen.Contains(k)))
                {
                    dP.Value = key.Item1; dF.Value = key.Item2;
                    removed += delete.ExecuteNonQuery();
                }
            }
            var result = new ResumeImportResult(readCount, added, changed, unchanged, removed, rtf, skipped, clock.Elapsed);
            SetMeta(c, t, "last_import_utc", now);
            SetMeta(c, t, "last_summary", result.Summary);
            SetMeta(c, t, "last_error", "");
            t.Commit();
            return result;
        }
        finally { Gate.Release(); }
    }

    /// <summary>Résumé d'un patient (toutes ses colonnes).</summary>
    public List<ResumeText> For(int patientId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT field, text, imported_utc FROM resume WHERE patient_id = $p ORDER BY field";
        cmd.Parameters.AddWithValue("$p", patientId);
        using var r = cmd.ExecuteReader();
        var list = new List<ResumeText>();
        while (r.Read()) list.Add(new ResumeText(r.GetString(0), r.GetString(1), P(r.GetString(2))));
        return list;
    }

    public ResumeStats Stats()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT field, COUNT(*), COUNT(DISTINCT patient_id), SUM(LENGTH(text)) FROM resume GROUP BY field";
        var perField = new Dictionary<string, int>();
        long characters = 0; int texts = 0;
        using (var r = cmd.ExecuteReader())
            while (r.Read()) { perField[r.GetString(0)] = r.GetInt32(1); texts += r.GetInt32(1); characters += r.IsDBNull(3) ? 0 : r.GetInt64(3); }
        using var patients = c.CreateCommand();
        patients.CommandText = "SELECT COUNT(DISTINCT patient_id) FROM resume";
        var count = Convert.ToInt32(patients.ExecuteScalar(), CultureInfo.InvariantCulture);
        return new ResumeStats(count, texts, characters, perField, Meta(c, "last_import_utc") is { } last ? P(last) : null,
            Meta(c, "last_summary") ?? "", Meta(c, "last_error") ?? "");
    }
}
