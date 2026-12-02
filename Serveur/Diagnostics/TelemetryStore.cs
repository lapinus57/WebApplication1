using System.Globalization;
using EyeChat.Telemetry;
using Microsoft.Data.Sqlite;

namespace ChatServeur.Diagnostics;

/// <summary>Résumé d'un type d'événement sur la période.</summary>
public sealed record TelemetrySummary(string Kind, string Name, string Detail, int Count, int Postes, DateTime LastUtc,
    double? MedianMs, double? SlowestMs);

/// <summary>Bilan d'une action sur la période : réussites, échecs, postes concernés, durée moyenne.</summary>
public sealed record TelemetryActionSummary(string Name, int Ok, int Failed, int Postes, DateTime LastUtc, double? AverageMs, string FailedPostes)
{
    public int Total => Ok + Failed;
    public double FailureRate => Total == 0 ? 0 : (double)Failed / Total;
}

/// <summary>Dernier signe de vie d'un poste (ou du serveur) dans la télémétrie.</summary>
public sealed record TelemetrySource(string Machine, string Version, DateTime LastUtc, int Errors);

/// <summary>
/// Télémétrie anonyme des postes et du serveur (data\telemetry.db) : erreurs, opérations lentes, décisions (post-it…),
/// usage des fonctions. Aucune donnée patient (voir <see cref="TelemetryScrub"/>). Gardée <see cref="KeepDays"/> jours.
/// </summary>
public sealed class TelemetryStore
{
    public const int KeepDays = 30;
    public const string ServerMachine = "(serveur)";
    private readonly string _connectionString;
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public TelemetryStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS event (utc TEXT NOT NULL, machine TEXT NOT NULL, version TEXT NOT NULL, kind TEXT NOT NULL,
                name TEXT NOT NULL, detail TEXT NOT NULL, duration_ms REAL);
            CREATE INDEX IF NOT EXISTS event_utc ON event(utc);
            """;
        cmd.ExecuteNonQuery();
        // Base d'une version précédente : colonne du nombre d'occurrences (actions regroupées) ajoutée.
        using var columns = c.CreateCommand();
        columns.CommandText = "SELECT COUNT(*) FROM pragma_table_info('event') WHERE name = 'count'";
        if (Convert.ToInt32(columns.ExecuteScalar()) == 0)
        {
            using var alter = c.CreateCommand();
            alter.CommandText = "ALTER TABLE event ADD COLUMN count INTEGER NOT NULL DEFAULT 1";
            alter.ExecuteNonQuery();
        }
        _flush = new System.Threading.Timer(_ => _ = FlushActionsAsync(), null, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));
    }

    // Actions comptées en mémoire (une ligne par poste, action et résultat toutes les 5 minutes, pas une par appel).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Machine, string Name, string Result), ActionCounter> _actions = new();
    private readonly System.Threading.Timer _flush;

    private sealed class ActionCounter { public int Count; public double TotalMs; }

    /// <summary>Compte une action (appel d'un poste au serveur…) avec son résultat ; enregistrée par lots toutes les 5 minutes.</summary>
    public void CountAction(string machine, string name, bool ok, double durationMs)
    {
        try
        {
            var counter = _actions.GetOrAdd((Bounded(machine, 60), TelemetryScrub.Clean(name, 80), ok ? TelemetryKinds.Ok : TelemetryKinds.Failed), _ => new ActionCounter());
            lock (counter) { counter.Count++; counter.TotalMs += Math.Max(0, durationMs); }
        }
        catch (Exception) { } // le diagnostic ne doit jamais gêner le serveur
    }

    /// <summary>Écrit les actions comptées (aussi appelé à l'arrêt du serveur).</summary>
    public async Task FlushActionsAsync()
    {
        try
        {
            foreach (var group in _actions.Keys.GroupBy(k => k.Machine).ToList())
            {
                var events = new List<TelemetryEvent>();
                foreach (var key in group)
                {
                    if (!_actions.TryRemove(key, out var counter)) continue;
                    int count; double total;
                    lock (counter) { count = counter.Count; total = counter.TotalMs; }
                    if (count > 0)
                        events.Add(new TelemetryEvent { Kind = TelemetryKinds.Action, Name = key.Name, Detail = key.Result, Count = count, DurationMs = total / count });
                }
                await RecordAsync(group.Key, "", events);
            }
        }
        catch (Exception) { }
    }

    private static string Bounded(string? text, int max)
    {
        var t = new string((text ?? "").Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        return t.Length > max ? t[..max] : t;
    }

    private SqliteConnection Open() { var c = new SqliteConnection(_connectionString); c.Open(); return c; }
    private static string U(DateTime utc) => utc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    /// <summary>Enregistre des événements (nettoyés et bornés) ; purge ce qui a plus de 30 jours.</summary>
    public async Task RecordAsync(string machine, string version, IEnumerable<TelemetryEvent> events)
    {
        var list = events.Where(e => e != null && TelemetryKinds.IsKnown(e.Kind) && !string.IsNullOrWhiteSpace(e.Name)).Take(500).ToList();
        if (list.Count == 0) return;
        await Gate.WaitAsync();
        try
        {
            using var c = Open();
            using var t = c.BeginTransaction();
            foreach (var e in list)
            {
                using var cmd = c.CreateCommand();
                cmd.Transaction = t;
                cmd.CommandText = "INSERT INTO event (utc, machine, version, kind, name, detail, duration_ms, count) VALUES($u, $m, $v, $k, $n, $d, $ms, $c)";
                cmd.Parameters.AddWithValue("$c", Math.Clamp(e.Count, 1, 1_000_000));
                var when = e.Utc == default || e.Utc > DateTime.UtcNow.AddMinutes(5) || e.Utc < DateTime.UtcNow.AddDays(-KeepDays) ? DateTime.UtcNow : e.Utc;
                cmd.Parameters.AddWithValue("$u", U(when));
                // Nom du poste et version : pas des données patient, gardés tels quels (longueur et caractères bornés).
                cmd.Parameters.AddWithValue("$m", Bounded(machine, 60));
                cmd.Parameters.AddWithValue("$v", new string((version ?? "").Where(ch => char.IsDigit(ch) || ch == '.').Take(30).ToArray()));
                cmd.Parameters.AddWithValue("$k", e.Kind);
                cmd.Parameters.AddWithValue("$n", TelemetryScrub.Clean(e.Name, 80));
                cmd.Parameters.AddWithValue("$d", TelemetryScrub.Clean(e.Detail));
                cmd.Parameters.AddWithValue("$ms", e.DurationMs is double ms && ms >= 0 && ms < 3_600_000 ? ms : DBNull.Value);
                cmd.ExecuteNonQuery();
            }
            using (var purge = c.CreateCommand())
            {
                purge.Transaction = t;
                purge.CommandText = "DELETE FROM event WHERE utc < $old";
                purge.Parameters.AddWithValue("$old", U(DateTime.UtcNow.AddDays(-KeepDays)));
                purge.ExecuteNonQuery();
            }
            t.Commit();
        }
        finally { Gate.Release(); }
    }

    /// <summary>Raccourci pour les événements du serveur lui-même (sans attendre).</summary>
    public void Server(string kind, string name, string detail = "", double? durationMs = null)
        => _ = Task.Run(async () =>
        {
            try
            {
                await RecordAsync(ServerMachine, typeof(TelemetryStore).Assembly.GetName().Version?.ToString() ?? "",
                    new[] { new TelemetryEvent { Kind = kind, Name = name, Detail = detail, DurationMs = durationMs } });
            }
            catch (Exception) { } // le diagnostic ne doit jamais gêner le serveur
        });

    private List<(DateTime Utc, string Machine, string Version, string Kind, string Name, string Detail, double? Ms, int Count)> Read(DateTime sinceUtc)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT utc, machine, version, kind, name, detail, duration_ms, count FROM event WHERE utc >= $s";
        cmd.Parameters.AddWithValue("$s", U(sinceUtc));
        using var r = cmd.ExecuteReader();
        var rows = new List<(DateTime, string, string, string, string, string, double?, int)>();
        while (r.Read())
            rows.Add((DateTime.Parse(r.GetString(0), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal),
                r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetDouble(6), r.GetInt32(7)));
        return rows;
    }

    /// <summary>Actions des postes et du serveur : réussites et échecs par action, les plus en échec d'abord.</summary>
    public List<TelemetryActionSummary> Actions(int days)
        => Read(DateTime.UtcNow.AddDays(-days)).Where(e => e.Kind == TelemetryKinds.Action)
            .GroupBy(e => e.Name)
            .Select(g =>
            {
                var ok = g.Where(e => e.Detail == TelemetryKinds.Ok).Sum(e => e.Count);
                var failed = g.Where(e => e.Detail != TelemetryKinds.Ok).Sum(e => e.Count);
                var timed = g.Where(e => e.Ms.HasValue).ToList();
                var weight = timed.Sum(e => e.Count);
                var failedPostes = string.Join(", ", g.Where(e => e.Detail != TelemetryKinds.Ok).Select(e => e.Machine).Distinct().OrderBy(m => m));
                return new TelemetryActionSummary(g.Key, ok, failed, g.Select(e => e.Machine).Distinct().Count(), g.Max(e => e.Utc),
                    weight > 0 ? timed.Sum(e => e.Ms!.Value * e.Count) / weight : null, failedPostes);
            })
            .OrderByDescending(a => a.Failed > 0).ThenByDescending(a => a.FailureRate).ThenByDescending(a => a.Total).ToList();

    /// <summary>Événements regroupés (type, nom, précision) sur les <paramref name="days"/> derniers jours.</summary>
    public List<TelemetrySummary> Summary(int days)
        => Read(DateTime.UtcNow.AddDays(-days))
            .Where(e => e.Kind != TelemetryKinds.Action)
            .GroupBy(e => (e.Kind, e.Name, Detail: e.Kind == TelemetryKinds.Timing ? "" : e.Detail))
            .Select(g =>
            {
                var times = g.Where(e => e.Ms.HasValue).Select(e => e.Ms!.Value).OrderBy(x => x).ToList();
                return new TelemetrySummary(g.Key.Kind, g.Key.Name, g.Key.Detail, g.Sum(e => e.Count), g.Select(e => e.Machine).Distinct().Count(), g.Max(e => e.Utc),
                    times.Count > 0 ? times[times.Count / 2] : null, times.Count > 0 ? times[^1] : null);
            })
            .OrderByDescending(s => s.Count).ToList();

    public List<TelemetrySource> Sources(int days)
        => Read(DateTime.UtcNow.AddDays(-days)).GroupBy(e => e.Machine)
            .Select(g => new TelemetrySource(g.Key, g.Where(e => e.Version.Length > 0).OrderByDescending(e => e.Utc).FirstOrDefault().Version ?? "", g.Max(e => e.Utc),
                g.Where(e => e.Kind == TelemetryKinds.Error || (e.Kind == TelemetryKinds.Action && e.Detail != TelemetryKinds.Ok)).Sum(e => e.Count)))
            .OrderBy(s => s.Machine == ServerMachine ? 0 : 1).ThenBy(s => s.Machine).ToList();

    /// <summary>Export anonyme (CSV) des résumés, à transmettre pour améliorer le logiciel.</summary>
    public string ExportCsv(int days)
    {
        var sb = new System.Text.StringBuilder("type;nom;precision;nombre;postes;dernier;mediane_ms;plus_lent_ms\n");
        static string F(string s) => "\"" + s.Replace("\"", "'") + "\"";
        foreach (var s in Summary(days))
            sb.Append(F(s.Kind)).Append(';').Append(F(s.Name)).Append(';').Append(F(s.Detail)).Append(';').Append(s.Count).Append(';').Append(s.Postes)
              .Append(';').Append(U(s.LastUtc)).Append(';').Append(s.MedianMs?.ToString("0", CultureInfo.InvariantCulture)).Append(';')
              .Append(s.SlowestMs?.ToString("0", CultureInfo.InvariantCulture)).Append('\n');
        // Actions : une ligne par action et résultat (sans nom de poste).
        foreach (var a in Actions(days))
        {
            sb.Append(F(TelemetryKinds.Action)).Append(';').Append(F(a.Name)).Append(';').Append(F(TelemetryKinds.Ok)).Append(';').Append(a.Ok).Append(';').Append(a.Postes)
              .Append(';').Append(U(a.LastUtc)).Append(';').Append(a.AverageMs?.ToString("0", CultureInfo.InvariantCulture)).Append(";\n");
            if (a.Failed > 0)
                sb.Append(F(TelemetryKinds.Action)).Append(';').Append(F(a.Name)).Append(';').Append(F(TelemetryKinds.Failed)).Append(';').Append(a.Failed).Append(';')
                  .Append(a.FailedPostes.Split(", ").Length).Append(';').Append(U(a.LastUtc)).Append(";;\n");
        }
        return sb.ToString();
    }
}
