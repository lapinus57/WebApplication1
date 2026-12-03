using System.Globalization;
using Microsoft.Data.Sqlite;

namespace ChatServeur.Ideas;

/// <summary>Suivi d'une idée du fil EyeIdée.</summary>
public static class IdeaStatus
{
    public const string New = "nouvelle";
    public const string Doing = "en cours";
    public const string Done = "faite";
    public const string Refused = "refusée";
    public static readonly string[] All = { New, Doing, Done, Refused };
    public static string Normalize(string? s) => All.FirstOrDefault(a => a == (s ?? "").Trim()) ?? New;
}

public sealed record IdeaState(int MessageId, string Status, string Note, DateTime UpdatedUtc);

/// <summary>
/// État des idées du fil EyeIdée (data\ideas.db) : le message reste dans la base du chat, seul son suivi est ici
/// (nouvelle, en cours, faite, refusée, et une note pour l'administrateur).
/// </summary>
public sealed class IdeaStore
{
    private readonly string _connectionString;

    public IdeaStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "CREATE TABLE IF NOT EXISTS idea (message_id INTEGER PRIMARY KEY, status TEXT NOT NULL, note TEXT NOT NULL, updated_utc TEXT NOT NULL)";
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection Open() { var c = new SqliteConnection(_connectionString); c.Open(); return c; }

    public Dictionary<int, IdeaState> All()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT message_id, status, note, updated_utc FROM idea";
        using var r = cmd.ExecuteReader();
        var all = new Dictionary<int, IdeaState>();
        while (r.Read())
            all[r.GetInt32(0)] = new IdeaState(r.GetInt32(0), r.GetString(1), r.GetString(2),
                DateTime.Parse(r.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal));
        return all;
    }

    public void Set(int messageId, string status, string? note)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO idea(message_id, status, note, updated_utc) VALUES($m, $s, $n, $u)
            ON CONFLICT(message_id) DO UPDATE SET status = excluded.status, note = excluded.note, updated_utc = excluded.updated_utc
            """;
        cmd.Parameters.AddWithValue("$m", messageId);
        cmd.Parameters.AddWithValue("$s", IdeaStatus.Normalize(status));
        cmd.Parameters.AddWithValue("$n", (note ?? "").Trim());
        cmd.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
        cmd.ExecuteNonQuery();
    }
}
