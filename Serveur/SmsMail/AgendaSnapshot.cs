using System.Globalization;
using System.Text.Json;
using Client.SmsMail.Models;
using Microsoft.Data.Sqlite;

namespace ChatServeur.SmsMail;

/// <summary>État de la pré-lecture de l'agenda (sans donnée patient).</summary>
public sealed record AgendaSnapshotStatus(DateTime? BuiltLocal, DateTime From, DateTime To, int Count, double Seconds, string Error);

/// <summary>
/// Pré-lecture de l'agenda à venir (3 ans) dans une base locale du serveur : faite à 5 h, puis rafraîchie en arrière-plan
/// pendant la journée. Les « prochains RDV » du post-it y sont lus sans attendre Access. La vérification « RDV fixés ? »
/// et la fiche RDV lisent toujours Access (RDV pris à l'instant) et mettent à jour la pré-lecture de ces patients.
/// </summary>
public sealed class AgendaSnapshot
{
    private readonly string _connectionString;
    private readonly object _gate = new();

    public AgendaSnapshot(string path)
    {
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "CREATE TABLE IF NOT EXISTS rdv (patient_id INTEGER NOT NULL, day TEXT NOT NULL, json TEXT NOT NULL);"
            + "CREATE INDEX IF NOT EXISTS rdv_patient ON rdv(patient_id, day);"
            + "CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);";
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection Open() { var c = new SqliteConnection(_connectionString); c.Open(); return c; }

    private static string Day(DateTime d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Remplace toute la pré-lecture (lecture complète d'Access de <paramref name="from"/> à <paramref name="to"/>).</summary>
    public void ReplaceAll(DateTime from, DateTime to, IEnumerable<RdvInfo> rows, TimeSpan duration, DateTime builtLocal)
    {
        lock (_gate)
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            using (var del = c.CreateCommand()) { del.Transaction = tx; del.CommandText = "DELETE FROM rdv"; del.ExecuteNonQuery(); }
            var count = Insert(c, tx, rows);
            SetMeta(c, tx, new()
            {
                ["built"] = builtLocal.ToString("O", CultureInfo.InvariantCulture), ["from"] = Day(from), ["to"] = Day(to),
                ["count"] = count.ToString(CultureInfo.InvariantCulture), ["seconds"] = duration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture), ["error"] = "",
            });
            tx.Commit();
        }
    }

    /// <summary>Relecture fraîche de quelques patients (« RDV fixés ? », fiche RDV) : leurs RDV à partir de <paramref name="from"/> sont remplacés.</summary>
    public void ReplacePatients(DateTime from, IReadOnlyCollection<int> patients, IEnumerable<RdvInfo> rows)
    {
        if (patients.Count == 0 || Status().BuiltLocal == null) return;
        lock (_gate)
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            foreach (var id in patients)
            {
                using var del = c.CreateCommand();
                del.Transaction = tx;
                del.CommandText = "DELETE FROM rdv WHERE patient_id=$id AND day>=$from";
                del.Parameters.AddWithValue("$id", id);
                del.Parameters.AddWithValue("$from", Day(from));
                del.ExecuteNonQuery();
            }
            Insert(c, tx, rows.Where(r => patients.Contains(r.Id) && r.HeureRDV.Date >= from.Date));
            tx.Commit();
        }
    }

    public void RecordError(string error)
    {
        lock (_gate)
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            SetMeta(c, tx, new() { ["error"] = error, ["error_at"] = DateTime.Now.ToString("O", CultureInfo.InvariantCulture) });
            tx.Commit();
        }
    }

    /// <summary>
    /// RDV de ces patients entre deux dates, ou null si la pré-lecture ne couvre pas la demande (pas faite aujourd'hui,
    /// ou période hors de celle pré-lue) : il faut alors lire Access.
    /// </summary>
    public List<RdvInfo>? ForPatients(DateTime from, DateTime to, IReadOnlyCollection<int> patients, DateTime today)
    {
        if (!Covers(from, to, today)) return null;
        var result = new List<RdvInfo>();
        if (patients.Count == 0) return result;
        using var c = Open();
        foreach (var id in patients.Distinct())
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT json FROM rdv WHERE patient_id=$id AND day>=$from AND day<=$to";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$from", Day(from));
            cmd.Parameters.AddWithValue("$to", Day(to));
            using var r = cmd.ExecuteReader();
            while (r.Read()) if (JsonSerializer.Deserialize<RdvInfo>(r.GetString(0)) is { } rdv) result.Add(rdv);
        }
        return result;
    }

    /// <summary>Tous les RDV entre deux dates, ou null si la pré-lecture ne couvre pas la demande.</summary>
    public List<RdvInfo>? Range(DateTime from, DateTime to, DateTime today)
    {
        if (!Covers(from, to, today)) return null;
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT json FROM rdv WHERE day>=$from AND day<=$to";
        cmd.Parameters.AddWithValue("$from", Day(from));
        cmd.Parameters.AddWithValue("$to", Day(to));
        using var r = cmd.ExecuteReader();
        var result = new List<RdvInfo>();
        while (r.Read()) if (JsonSerializer.Deserialize<RdvInfo>(r.GetString(0)) is { } rdv) result.Add(rdv);
        return result;
    }

    private bool Covers(DateTime from, DateTime to, DateTime today)
    {
        var s = Status();
        return s.BuiltLocal is { } built && built.Date == today.Date && from.Date >= s.From && to.Date <= s.To;
    }

    public AgendaSnapshotStatus Status()
    {
        var meta = new Dictionary<string, string>();
        using (var c = Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT key, value FROM meta";
            using var r = cmd.ExecuteReader();
            while (r.Read()) meta[r.GetString(0)] = r.GetString(1);
        }
        DateTime? built = meta.TryGetValue("built", out var b) && DateTime.TryParse(b, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var bd) ? bd : null;
        static DateTime D(Dictionary<string, string> m, string k) => m.TryGetValue(k, out var v) && DateTime.TryParseExact(v, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : DateTime.MinValue;
        return new AgendaSnapshotStatus(built, D(meta, "from"), D(meta, "to"),
            meta.TryGetValue("count", out var n) && int.TryParse(n, out var count) ? count : 0,
            meta.TryGetValue("seconds", out var sec) && double.TryParse(sec, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ? seconds : 0,
            meta.GetValueOrDefault("error", ""));
    }

    private static int Insert(SqliteConnection c, SqliteTransaction tx, IEnumerable<RdvInfo> rows)
    {
        using var ins = c.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT INTO rdv (patient_id, day, json) VALUES ($id, $day, $json)";
        var id = ins.Parameters.Add("$id", SqliteType.Integer);
        var day = ins.Parameters.Add("$day", SqliteType.Text);
        var json = ins.Parameters.Add("$json", SqliteType.Text);
        var count = 0;
        foreach (var r in rows)
        {
            id.Value = r.Id; day.Value = Day(r.HeureRDV.Date); json.Value = JsonSerializer.Serialize(r);
            ins.ExecuteNonQuery();
            count++;
        }
        return count;
    }

    private static void SetMeta(SqliteConnection c, SqliteTransaction tx, Dictionary<string, string> values)
    {
        foreach (var (k, v) in values)
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO meta (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
            cmd.Parameters.AddWithValue("$k", k);
            cmd.Parameters.AddWithValue("$v", v);
            cmd.ExecuteNonQuery();
        }
    }
}

/// <summary>
/// Pré-lecture de l'agenda : complète à 5 h chaque jour (et au démarrage si elle n'est pas du jour), puis rafraîchie en
/// arrière-plan toutes les <see cref="DayRefresh"/> de 7 h à 20 h pour les RDV pris dans la journée. Personne n'attend ces lectures.
/// </summary>
public sealed class AgendaSnapshotService(AgendaSnapshot snapshot, IServiceScopeFactory scopes, ILogger<AgendaSnapshotService> logger) : BackgroundService
{
    /// <summary>Même horizon que la fiche RDV et le post-it (FamilyCardService.HorizonDays).</summary>
    public const int HorizonDays = 1100;
    public static readonly TimeSpan NightlyAt = TimeSpan.FromHours(5);
    public static readonly TimeSpan DayRefresh = TimeSpan.FromMinutes(15);
    private static readonly SemaphoreSlim Running = new(1, 1);

    /// <summary>Prochaine lecture après <paramref name="now"/> : 5 h, puis toutes les 15 min de 7 h à 20 h.</summary>
    public static DateTime NextRun(DateTime now)
    {
        var fiveAm = now.Date + NightlyAt;
        if (now < fiveAm) return fiveAm;
        var dayStart = now.Date.AddHours(7);
        var dayEnd = now.Date.AddHours(20);
        if (now < dayStart) return dayStart;
        if (now < dayEnd)
        {
            var next = dayStart + TimeSpan.FromTicks(((now - dayStart).Ticks / DayRefresh.Ticks + 1) * DayRefresh.Ticks);
            return next <= dayEnd ? next : now.Date.AddDays(1) + NightlyAt;
        }
        return now.Date.AddDays(1) + NightlyAt;
    }

    /// <summary>Lit tout l'agenda à venir et remplace la pré-lecture. Faux si une lecture est déjà en cours.</summary>
    public async Task<bool> RebuildAsync(CancellationToken ct = default)
    {
        if (!await Running.WaitAsync(0, ct)) return false;
        try
        {
            var today = DateTime.Today;
            var from = today.AddDays(1);
            var to = today.AddDays(HorizonDays);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                using var scope = scopes.CreateScope();
                var rows = await scope.ServiceProvider.GetRequiredService<ISmsMailAgenda>().RangeAsync(from, to);
                snapshot.ReplaceAll(from, to, rows, watch.Elapsed, DateTime.Now);
                ChatServeur.Diagnostics.ServerTelemetry.Record(EyeChat.Telemetry.TelemetryKinds.Timing, "access.pre-lecture-agenda", "", watch.Elapsed.TotalMilliseconds);
                logger.LogInformation("Pré-lecture de l'agenda : {Count} RDV en {Seconds:0.0} s.", rows.Count, watch.Elapsed.TotalSeconds);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                snapshot.RecordError(ex.GetType().Name + " : " + ex.Message);
                ChatServeur.Diagnostics.ServerTelemetry.Record(EyeChat.Telemetry.TelemetryKinds.Error, "access.pre-lecture-agenda", EyeChat.Telemetry.TelemetryScrub.Error(ex));
                logger.LogWarning("Pré-lecture de l'agenda impossible ({Type}) : {Message}", ex.GetType().Name, ex.Message);
            }
            return true;
        }
        finally { Running.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); // démarrage du serveur d'abord
            if (snapshot.Status().BuiltLocal?.Date != DateTime.Today) await RebuildAsync(stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                var wait = NextRun(DateTime.Now) - DateTime.Now;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, stoppingToken);
                await RebuildAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) { }
    }
}
