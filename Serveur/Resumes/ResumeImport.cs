using System.Data;
using System.Data.OleDb;
using System.Globalization;
using EyeChat.Data;

namespace ChatServeur.Resumes;

/// <summary>Accès aux post-it de StudioV (remplaçable dans les tests).</summary>
public interface IResumeSource
{
    /// <summary>Base Access de StudioV (jamais modifiée) : le fichier copie doit être un autre fichier.</summary>
    string StudioDatabasePath();
    /// <summary>Post-it du fichier copie (table tPostIT importée par le cabinet).</summary>
    List<StudioPostIt> ReadFile(string path, CancellationToken ct);
    /// <summary>Retire ces NumPI du fichier copie ; renvoie le nombre de lignes supprimées.</summary>
    int DeleteFromFile(string path, IReadOnlyCollection<int> numPIs, CancellationToken ct);
    /// <summary>NumPI et couleur de tous les post-it de StudioV, lus en lecture seule (sans texte).</summary>
    Dictionary<int, int?> StudioNumPIs(CancellationToken ct);
}

/// <summary>Fichiers Access : la copie (lecture, puis suppression des lignes importées) et StudioV (lecture seule).</summary>
public sealed class AccessResumeSource(ChatServeur.Fundus.FoAccessReader reader) : IResumeSource, IStudioPostItReader
{
    private const string Table = "tPostIT";
    // Le pilote Access supporte mal plusieurs ouvertures simultanées du même fichier : une seule à la fois, et la lecture du
    // fichier copie est gardée en mémoire tant qu'il n'a pas changé (la page de tri le relit à chaque affichage).
    private static readonly object CopyGate = new();
    private static (string Path, DateTime Written, long Length, List<StudioPostIt> Rows)? _cache;
    private static readonly string[] Required = { "NumPI", "CodePat", "MessageText" };

    public string StudioDatabasePath() => reader.DescribeSource().Path;

    /// <summary>Ouvre le fichier copie : d'abord sans sécurité (fichier créé par Access), sinon avec celle de StudioV.</summary>
    private OleDbConnection OpenCopy(string path, bool write)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Fichier introuvable pour le serveur : " + path + " (chemin vu depuis le serveur, droits du compte du service).");
        var studio = reader.AccessOptions();
        // StudioV est souvent lu avec Jet 4.0, qui ne sait pas ouvrir un .accdb : ACE d'abord pour la copie.
        if (Path.GetExtension(path).Equals(".accdb", StringComparison.OrdinalIgnoreCase)) studio = studio with { Provider = "Microsoft.ACE.OLEDB.16.0" };
        Exception? first = null;
        foreach (var options in new[] { studio with { DatabasePath = path, WorkgroupPath = "", UserName = "", Password = "" }, studio with { DatabasePath = path } })
        {
            try
            {
                return write ? OpenWritable(options) : ReadOnlyAccess.Open(options);
            }
            catch (Exception ex) when (ex is OleDbException or InvalidOperationException) { first ??= ex; }
        }
        if (first is OleDbException && first.Message.Contains("Unrecognized database format", StringComparison.OrdinalIgnoreCase)
            || first is InvalidOperationException && first.Message.Contains("fournisseur", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(first.Message + " Le serveur n'a pas le pilote Access pour les .accdb (ACE, de même architecture que le serveur) : "
                + "dans Access, enregistrez la copie au format .mdb (Access 2002-2003) et indiquez ce fichier, ou installez « Microsoft Access Database Engine ».", first);
        throw first!;
    }

    /// <summary>Comme <see cref="ReadOnlyAccess.Open"/>, mais en écriture : réservé au fichier copie.</summary>
    private static OleDbConnection OpenWritable(AccessReadOptions options)
    {
        foreach (var provider in new[] { options.Provider, "Microsoft.ACE.OLEDB.16.0", "Microsoft.ACE.OLEDB.12.0" }
            .Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var builder = new OleDbConnectionStringBuilder { Provider = provider, DataSource = options.DatabasePath };
            builder["Persist Security Info"] = false;
            if (!string.IsNullOrWhiteSpace(options.WorkgroupPath)) builder["Jet OLEDB:System Database"] = options.WorkgroupPath;
            if (!string.IsNullOrWhiteSpace(options.UserName)) builder["User ID"] = options.UserName;
            if (!string.IsNullOrWhiteSpace(options.Password)) builder["Password"] = options.Password;
            var connection = new OleDbConnection(builder.ConnectionString);
            try { connection.Open(); return connection; }
            catch (InvalidOperationException ex) when (ex.Message.Contains("not registered", StringComparison.OrdinalIgnoreCase)) { connection.Dispose(); }
            catch { connection.Dispose(); throw; }
        }
        throw new InvalidOperationException("Aucun fournisseur Access OLE DB compatible pour écrire dans le fichier copie.");
    }

    private static string FindTable(OleDbConnection connection)
    {
        var tables = connection.GetOleDbSchemaTable(OleDbSchemaGuid.Tables, new object?[] { null, null, null, "TABLE" })!.Rows.Cast<DataRow>()
            .Select(r => Convert.ToString(r["TABLE_NAME"]) ?? "").Where(n => n.Length > 0 && !n.StartsWith("MSys", StringComparison.OrdinalIgnoreCase))
            .OrderBy(n => string.Equals(n, Table, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ToList();
        foreach (var table in tables)
        {
            var columns = connection.GetOleDbSchemaTable(OleDbSchemaGuid.Columns, new object?[] { null, null, table, null })!.Rows.Cast<DataRow>()
                .Select(r => Convert.ToString(r["COLUMN_NAME"]) ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (Required.All(columns.Contains)) return table;
        }
        throw new InvalidDataException("Aucune table avec les colonnes NumPI, CodePat et MessageText dans ce fichier.");
    }

    private static int? Int(object value)
    {
        if (value is DBNull) return null;
        try { return Convert.ToInt32(value, CultureInfo.InvariantCulture); } catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException) { return null; }
    }

    public List<StudioPostIt> ReadFile(string path, CancellationToken ct)
    {
        lock (CopyGate)
        {
            var info = new FileInfo(path);
            if (info.Exists && _cache is { } c && c.Path == path && c.Written == info.LastWriteTimeUtc && c.Length == info.Length) return c.Rows.ToList();
            var rows = ReadFileCore(path, ct);
            info.Refresh();
            _cache = (path, info.LastWriteTimeUtc, info.Length, rows);
            return rows.ToList();
        }
    }

    private List<StudioPostIt> ReadFileCore(string path, CancellationToken ct)
    {
        using var connection = OpenCopy(path, write: false);
        var table = FindTable(connection);
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT * FROM [{table}]";
        using var r = command.ExecuteReader()!;
        int Column(string name) { for (var i = 0; i < r.FieldCount; i++) if (string.Equals(r.GetName(i), name, StringComparison.OrdinalIgnoreCase)) return i; return -1; }
        int num = Column("NumPI"), pat = Column("CodePat"), date = Column("DatePI"), color = Column("CouleurFond"), text = Column("MessageText");
        var rows = new List<StudioPostIt>();
        while (r.Read())
        {
            ct.ThrowIfCancellationRequested();
            rows.Add(new StudioPostIt(Int(r.GetValue(num)) ?? 0, Int(r.GetValue(pat)) ?? 0,
                date >= 0 && r.GetValue(date) is DateTime d ? d : null, color >= 0 ? Int(r.GetValue(color)) : null,
                r.IsDBNull(text) ? "" : Convert.ToString(r.GetValue(text), CultureInfo.InvariantCulture) ?? ""));
        }
        return rows;
    }

    public int DeleteFromFile(string path, IReadOnlyCollection<int> numPIs, CancellationToken ct)
    {
        if (numPIs.Count == 0) return 0;
        lock (CopyGate)
        {
            _cache = null;
            return DeleteCore(path, numPIs, ct);
        }
    }

    private int DeleteCore(string path, IReadOnlyCollection<int> numPIs, CancellationToken ct)
    {
        using var connection = OpenCopy(path, write: true);
        var table = FindTable(connection);
        var deleted = 0;
        foreach (var chunk in numPIs.Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            using var command = connection.CreateCommand();
            command.CommandText = $"DELETE FROM [{table}] WHERE [NumPI] IN ({string.Join(",", chunk.Select(n => n.ToString(CultureInfo.InvariantCulture)))})";
            deleted += command.ExecuteNonQuery();
        }
        return deleted;
    }

    /// <summary>Post-it d'un patient dans StudioV, lus en lecture seule (pour reprendre les RSE absents du fichier copie).</summary>
    public IReadOnlyList<StudioPostIt> ForPatient(int patient, CancellationToken ct)
    {
        using var connection = ReadOnlyAccess.Open(reader.AccessOptions());
        try { return ReadPatient(connection, patient, patient, ct); }
        // CodePat en texte dans certaines bases : même requête avec le numéro écrit.
        catch (OleDbException) { return ReadPatient(connection, patient, patient.ToString(CultureInfo.InvariantCulture), ct); }
    }

    private static List<StudioPostIt> ReadPatient(OleDbConnection connection, int patient, object code, CancellationToken ct)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT [NumPI], [DatePI], [CouleurFond], [MessageText] FROM [{Table}] WHERE [CodePat] = ?";
        command.Parameters.Add(new OleDbParameter("@p", code));
        using var r = command.ExecuteReader()!;
        var rows = new List<StudioPostIt>();
        while (r.Read())
        {
            ct.ThrowIfCancellationRequested();
            rows.Add(new StudioPostIt(Int(r.GetValue(0)) ?? 0, patient, r.GetValue(1) is DateTime d ? d : null, Int(r.GetValue(2)),
                r.IsDBNull(3) ? "" : Convert.ToString(r.GetValue(3), CultureInfo.InvariantCulture) ?? ""));
        }
        return rows;
    }

    public Dictionary<int, int?> StudioNumPIs(CancellationToken ct)
    {
        using var connection = ReadOnlyAccess.Open(reader.AccessOptions());
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT [NumPI], [CouleurFond] FROM [{Table}]";
        using var r = command.ExecuteReader()!;
        var all = new Dictionary<int, int?>();
        while (r.Read())
        {
            ct.ThrowIfCancellationRequested();
            if (Int(r.GetValue(0)) is int n) all[n] = Int(r.GetValue(1));
        }
        return all;
    }
}

/// <summary>Comparaison des NumPI entre StudioV et la copie d'EyeChat (nombres seulement).</summary>
public sealed record ResumeComparison(int Studio, int StudioRse, int Both, int OnlyStudio, int OnlyStudioRse, int OnlyEyeChat, List<int> MissingRseSample, int Discarded = 0)
{
    public string Summary => $"StudioV : {Studio:N0} post-it dont {StudioRse:N0} RSE. Dans les deux : {Both:N0}. "
        + (Discarded > 0 ? $"Jugés inutiles au tri : {Discarded:N0}. " : "")
        + $"Pas encore dans EyeChat{(Discarded > 0 ? " ni triés" : "")} : {OnlyStudio:N0} (dont {OnlyStudioRse:N0} RSE). Dans EyeChat mais plus dans StudioV : {OnlyEyeChat:N0}.";
}

public static class ResumeImport
{
    /// <summary>Même fichier ? Chemins identiques, ou même nom, même taille et même date de modification.</summary>
    public static bool SameFile(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        try
        {
            if (string.Equals(Path.GetFullPath(a.Trim()), Path.GetFullPath(b.Trim()), StringComparison.OrdinalIgnoreCase)) return true;
            FileInfo fa = new(a.Trim()), fb = new(b.Trim());
            return fa.Exists && fb.Exists && string.Equals(fa.Name, fb.Name, StringComparison.OrdinalIgnoreCase)
                && fa.Length == fb.Length && fa.LastWriteTimeUtc == fb.LastWriteTimeUtc;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Importe les post-it du fichier copie (seulement les RSE si demandé), puis (si demandé) supprime de ce fichier ceux qui
    /// sont bien enregistrés ; les autres y restent.
    /// Refusé si le fichier est la base de StudioV : on ne touche jamais aux post-it de StudioV.
    /// </summary>
    public static async Task<ResumeImportResult> RunAsync(IResumeSource source, ResumeStore store, ResumeSettings settings, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(settings.FilePath)) throw new InvalidOperationException("Indiquez le chemin du fichier copie (par exemple Tpostit.accdb).");
        if (SameFile(settings.FilePath, source.StudioDatabasePath()))
            throw new InvalidOperationException("Ce fichier est la base de StudioV : import refusé. Indiquez le fichier copie (Tpostit.accdb).");
        try
        {
            var rows = await Task.Run(() => source.ReadFile(settings.FilePath, ct), ct);
            var (result, stored) = await store.UpsertAsync(rows, settings.RseColor, settings.RseOnly, ct);
            if (!settings.DeleteImported) return result;
            var deleted = await Task.Run(() => source.DeleteFromFile(settings.FilePath, stored, ct), ct);
            result = result with { Deleted = deleted, DeleteAsked = true };
            store.RecordSummary(result.Summary);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            store.RecordError(ex.Message);
            throw;
        }
    }

    public static ResumeComparison Compare(Dictionary<int, int?> studio, Dictionary<int, int?> eyeChat, int rseColor, IReadOnlySet<int>? discarded = null)
    {
        discarded ??= new HashSet<int>();
        var missing = studio.Keys.Where(n => !eyeChat.ContainsKey(n) && !discarded.Contains(n)).ToList();
        return new ResumeComparison(studio.Count, studio.Count(s => s.Value == rseColor), studio.Keys.Count(eyeChat.ContainsKey), missing.Count,
            missing.Count(n => studio[n] == rseColor), eyeChat.Keys.Count(n => !studio.ContainsKey(n)),
            missing.Where(n => studio[n] == rseColor).Order().Take(30).ToList(), studio.Keys.Count(discarded.Contains));
    }
}
