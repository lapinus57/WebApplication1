using System.Globalization;
using EyeChat.SmsMail;
using Microsoft.Data.Sqlite;

namespace ChatServeur.Families;

/// <summary>
/// Post-it EyeChat du jour, un par famille (data\day-postits.db). La famille est figée à la première saisie : un recalcul des
/// familles dans la journée ne déplace pas le post-it. Gardés KeepDays jours (400 par défaut, réglage « DayPostIt:KeepDays »), puis effacés à un enregistrement.
/// </summary>
public sealed class DayPostItStore
{
    /// <summary>Durée de conservation par défaut (un peu plus d'un an : phase de test) ; réglage « DayPostIt:KeepDays ».</summary>
    public const int DefaultKeepDays = 400;
    public int KeepDays { get; }
    private readonly string _connectionString;
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public DayPostItStore(string path, int keepDays = DefaultKeepDays)
    {
        KeepDays = Math.Max(1, keepDays);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS day_postit (id INTEGER PRIMARY KEY AUTOINCREMENT, day TEXT NOT NULL, text TEXT NOT NULL, color TEXT NOT NULL,
                updated_by TEXT NOT NULL, updated_utc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS day_postit_member (postit INTEGER NOT NULL, patient_id INTEGER NOT NULL, day TEXT NOT NULL, name TEXT NOT NULL,
                PRIMARY KEY (day, patient_id));
            CREATE TABLE IF NOT EXISTS day_postit_line (day TEXT NOT NULL, patient_id INTEGER NOT NULL, name TEXT NOT NULL, cotation TEXT NOT NULL,
                delay TEXT NOT NULL, fixed INTEGER NOT NULL, ordo TEXT NOT NULL, updated_by TEXT NOT NULL, updated_utc TEXT NOT NULL,
                PRIMARY KEY (day, patient_id));
            """;
        cmd.ExecuteNonQuery();
        using var columns = c.CreateCommand();
        columns.CommandText = "SELECT COUNT(*) FROM pragma_table_info('day_postit') WHERE name = 'revision'";
        if (Convert.ToInt32(columns.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
        {
            using var add = c.CreateCommand();
            add.CommandText = "ALTER TABLE day_postit ADD COLUMN revision INTEGER NOT NULL DEFAULT 1";
            add.ExecuteNonQuery();
        }
        using var comment = c.CreateCommand();
        comment.CommandText = "SELECT COUNT(*) FROM pragma_table_info('day_postit_line') WHERE name = 'comment'";
        if (Convert.ToInt32(comment.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
        {
            using var add = c.CreateCommand();
            add.CommandText = "ALTER TABLE day_postit_line ADD COLUMN comment TEXT NOT NULL DEFAULT ''";
            add.ExecuteNonQuery();
        }
    }

    private SqliteConnection Open() { var c = new SqliteConnection(_connectionString); c.Open(); return c; }
    private static string D(DateTime d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Jours où ce patient était sur un post-it, du plus récent au plus ancien (avant <paramref name="before"/>).</summary>
    public List<DateTime> DaysFor(int patientId, DateTime before, int limit = 200)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT day FROM day_postit_member WHERE patient_id = $p AND day < $b ORDER BY day DESC LIMIT $n";
        cmd.Parameters.AddWithValue("$p", patientId);
        cmd.Parameters.AddWithValue("$b", D(before));
        cmd.Parameters.AddWithValue("$n", limit);
        using var r = cmd.ExecuteReader();
        var days = new List<DateTime>();
        while (r.Read()) days.Add(DateTime.ParseExact(r.GetString(0), "yyyy-MM-dd", CultureInfo.InvariantCulture));
        return days;
    }

    /// <summary>Le post-it du jour qui contient ce patient, ou null.</summary>
    public DayPostIt? Find(int patientId, DateTime day)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT p.id, p.text, p.color, p.updated_by, p.updated_utc, p.revision FROM day_postit_member m JOIN day_postit p ON p.id = m.postit
            WHERE m.day = $d AND m.patient_id = $p
            """;
        cmd.Parameters.AddWithValue("$d", D(day));
        cmd.Parameters.AddWithValue("$p", patientId);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var id = r.GetInt64(0);
        var note = new DayPostIt
        {
            PatientId = patientId, Day = day.Date, Text = r.GetString(1), Color = r.GetString(2), UpdatedBy = r.GetString(3),
            UpdatedAt = DateTime.TryParse(r.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var u) ? u.ToLocalTime() : null,
            Revision = r.GetInt64(5),
        };
        r.Close();
        using var m = c.CreateCommand();
        m.CommandText = "SELECT patient_id, name FROM day_postit_member WHERE postit = $id ORDER BY patient_id";
        m.Parameters.AddWithValue("$id", id);
        using (var mr = m.ExecuteReader())
            while (mr.Read()) note.Members.Add(new DayPostItMember { PatientId = mr.GetInt32(0), Name = mr.GetString(1) });
        note.Lines = Lines(c, day, note.Members.Select(x => x.PatientId));
        return note;
    }

    private static List<DayPostItLine> Lines(SqliteConnection c, DateTime day, IEnumerable<int> patients)
    {
        var ids = patients.Distinct().ToList();
        var lines = new List<DayPostItLine>();
        if (ids.Count == 0) return lines;
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT patient_id, name, cotation, delay, fixed, ordo, updated_by, updated_utc, comment FROM day_postit_line WHERE day = $d AND patient_id IN ({string.Join(",", ids)})";
        cmd.Parameters.AddWithValue("$d", D(day));
        using var r = cmd.ExecuteReader();
        while (r.Read())
            lines.Add(new DayPostItLine
            {
                PatientId = r.GetInt32(0), Name = r.GetString(1), Cotation = r.GetString(2), Delay = r.GetString(3), Fixed = r.GetInt32(4) == 1,
                Ordo = r.GetString(5), UpdatedBy = r.GetString(6), Comment = r.GetString(8),
                UpdatedAt = DateTime.TryParse(r.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var u) ? u.ToLocalTime() : null,
            });
        return lines;
    }

    /// <summary>Patients déjà dans un post-it ce jour-là (pour « + personne »).</summary>
    public HashSet<int> PatientsWithPostIt(DateTime day)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT patient_id FROM day_postit_member WHERE day = $d";
        cmd.Parameters.AddWithValue("$d", D(day));
        using var r = cmd.ExecuteReader();
        var ids = new HashSet<int>();
        while (r.Read()) ids.Add(r.GetInt32(0));
        return ids;
    }

    /// <summary>Crée le post-it du jour du patient s'il n'en a pas (avec sa famille), et renvoie son identifiant.</summary>
    private static long EnsureGroup(SqliteConnection c, SqliteTransaction t, int patientId, DateTime day, string author, IReadOnlyList<DayPostItMember> family)
    {
        using (var find = c.CreateCommand())
        {
            find.Transaction = t;
            find.CommandText = "SELECT postit FROM day_postit_member WHERE day = $d AND patient_id = $p";
            find.Parameters.AddWithValue("$d", D(day)); find.Parameters.AddWithValue("$p", patientId);
            if (find.ExecuteScalar() is long found) return found;
        }
        long id;
        using (var ins = c.CreateCommand())
        {
            ins.Transaction = t;
            ins.CommandText = "INSERT INTO day_postit(day, text, color, updated_by, updated_utc, revision) VALUES($d, '', '#FFF8B0', $by, $u, 1); SELECT last_insert_rowid();";
            ins.Parameters.AddWithValue("$d", D(day)); ins.Parameters.AddWithValue("$by", author);
            ins.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            id = (long)ins.ExecuteScalar()!;
        }
        var people = family.Where(f => f.PatientId > 0).GroupBy(f => f.PatientId).Select(g => g.First()).ToList();
        if (people.All(p => p.PatientId != patientId)) people.Insert(0, new DayPostItMember { PatientId = patientId, Name = patientId.ToString(CultureInfo.InvariantCulture) });
        foreach (var person in people)
        {
            using var add = c.CreateCommand();
            add.Transaction = t;
            add.CommandText = "INSERT OR IGNORE INTO day_postit_member(postit, patient_id, day, name) VALUES($id, $p, $d, $n)";
            add.Parameters.AddWithValue("$id", id); add.Parameters.AddWithValue("$p", person.PatientId);
            add.Parameters.AddWithValue("$d", D(day)); add.Parameters.AddWithValue("$n", person.Name);
            add.ExecuteNonQuery();
        }
        return id;
    }

    private static List<int> GroupMembers(SqliteConnection c, SqliteTransaction t, long group)
    {
        using var list = c.CreateCommand();
        list.Transaction = t;
        list.CommandText = "SELECT patient_id FROM day_postit_member WHERE postit = $id";
        list.Parameters.AddWithValue("$id", group);
        using var r = list.ExecuteReader();
        var ids = new List<int>();
        while (r.Read()) ids.Add(r.GetInt32(0));
        return ids;
    }

    /// <summary>
    /// Enregistre la ligne d'un patient (crée le post-it de sa famille s'il n'existe pas) ; ligne vide : supprimée.
    /// Chaque poste n'écrit que la ligne du patient ouvert : deux postes sur deux membres ne se gênent pas.
    /// Renvoie les patients du post-it (pour prévenir les autres postes).
    /// </summary>
    public async Task<List<int>> SaveLineAsync(DateTime day, DayPostItLine line, string author, IReadOnlyList<DayPostItMember> family)
    {
        await Gate.WaitAsync();
        try
        {
            using var c = Open();
            using var t = c.BeginTransaction();
            var group = EnsureGroup(c, t, line.PatientId, day, author, family);
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = t;
                if (line.IsEmpty)
                    cmd.CommandText = "DELETE FROM day_postit_line WHERE day = $d AND patient_id = $p";
                else
                {
                    cmd.CommandText = """
                        INSERT INTO day_postit_line(day, patient_id, name, cotation, delay, fixed, ordo, updated_by, updated_utc, comment)
                            VALUES($d, $p, $n, $c, $delay, $fixed, $o, $by, $u, $comment)
                        ON CONFLICT(day, patient_id) DO UPDATE SET name = excluded.name, cotation = excluded.cotation, delay = excluded.delay,
                            fixed = excluded.fixed, ordo = excluded.ordo, updated_by = excluded.updated_by, updated_utc = excluded.updated_utc,
                            comment = excluded.comment
                        """;
                    cmd.Parameters.AddWithValue("$n", line.Name); cmd.Parameters.AddWithValue("$c", line.Cotation.Trim());
                    cmd.Parameters.AddWithValue("$delay", line.Delay.Trim()); cmd.Parameters.AddWithValue("$fixed", line.Fixed && DayPostItLine.CanBeFixed(line.Delay) ? 1 : 0);
                    cmd.Parameters.AddWithValue("$o", line.Ordo.Trim()); cmd.Parameters.AddWithValue("$by", author);
                    cmd.Parameters.AddWithValue("$comment", line.Comment.Trim());
                    cmd.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                }
                cmd.Parameters.AddWithValue("$d", D(day)); cmd.Parameters.AddWithValue("$p", line.PatientId);
                cmd.ExecuteNonQuery();
            }
            var members = GroupMembers(c, t, group);
            t.Commit();
            return members;
        }
        finally { Gate.Release(); }
    }

    /// <summary>
    /// Ajoute une personne hors famille (IME…) au post-it du patient ouvert, même si elle a déjà le sien : elle le quitte avec
    /// sa ligne ; si l'ancien post-it devient vide, sa note libre est recopiée dans le post-it commun. Renvoie les patients à
    /// prévenir (post-it commun et ancien post-it).
    /// </summary>
    public async Task<List<int>> AddPersonAsync(DateTime day, int patientId, DayPostItMember person, string author, IReadOnlyList<DayPostItMember> family)
    {
        await Gate.WaitAsync();
        try
        {
            using var c = Open();
            using var t = c.BeginTransaction();
            var group = EnsureGroup(c, t, patientId, day, author, family);
            long? previous = null;
            using (var find = c.CreateCommand())
            {
                find.Transaction = t;
                find.CommandText = "SELECT postit FROM day_postit_member WHERE day = $d AND patient_id = $p";
                find.Parameters.AddWithValue("$d", D(day)); find.Parameters.AddWithValue("$p", person.PatientId);
                if (find.ExecuteScalar() is long found) previous = found;
            }
            if (previous == group) return GroupMembers(c, t, group);
            var notify = previous is long old ? GroupMembers(c, t, old) : new List<int>();
            if (previous is long before && notify.Count == 1)
            {
                // L'ancien post-it n'avait que cette personne : sa note libre suit dans le post-it commun.
                using var move = c.CreateCommand();
                move.Transaction = t;
                move.CommandText = """
                    UPDATE day_postit SET
                        text = CASE WHEN trim(text) = '' THEN (SELECT text FROM day_postit WHERE id = $old)
                                    WHEN trim((SELECT text FROM day_postit WHERE id = $old)) = '' THEN text
                                    ELSE text || char(10) || (SELECT text FROM day_postit WHERE id = $old) END,
                        revision = revision + 1
                    WHERE id = $id AND trim((SELECT text FROM day_postit WHERE id = $old)) <> ''
                    """;
                move.Parameters.AddWithValue("$old", before); move.Parameters.AddWithValue("$id", group);
                move.ExecuteNonQuery();
            }
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = t;
                cmd.CommandText = """
                    DELETE FROM day_postit_member WHERE day = $d AND patient_id = $p;
                    INSERT INTO day_postit_member(postit, patient_id, day, name) VALUES($id, $p, $d, $n);
                    DELETE FROM day_postit WHERE day = $d AND id NOT IN (SELECT postit FROM day_postit_member WHERE day = $d);
                    """;
                cmd.Parameters.AddWithValue("$d", D(day)); cmd.Parameters.AddWithValue("$p", person.PatientId);
                cmd.Parameters.AddWithValue("$id", group); cmd.Parameters.AddWithValue("$n", person.Name);
                cmd.ExecuteNonQuery();
            }
            var members = GroupMembers(c, t, group);
            t.Commit();
            return members.Concat(notify).Distinct().ToList();
        }
        finally { Gate.Release(); }
    }

    /// <summary>
    /// Supprime le post-it du jour d'un seul patient : sa ligne, et il quitte le post-it de sa famille (les autres membres
    /// gardent le leur ; un post-it qui n'a plus personne disparaît, avec sa note). Renvoie les patients à prévenir.
    /// </summary>
    public async Task<List<int>> RemovePatientAsync(DateTime day, int patientId)
    {
        await Gate.WaitAsync();
        try
        {
            using var c = Open();
            using var t = c.BeginTransaction();
            var notify = new List<int> { patientId };
            using (var find = c.CreateCommand())
            {
                find.Transaction = t;
                find.CommandText = "SELECT postit FROM day_postit_member WHERE day = $d AND patient_id = $p";
                find.Parameters.AddWithValue("$d", D(day)); find.Parameters.AddWithValue("$p", patientId);
                if (find.ExecuteScalar() is long group) notify.AddRange(GroupMembers(c, t, group));
            }
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = t;
                cmd.CommandText = """
                    DELETE FROM day_postit_line WHERE day = $d AND patient_id = $p;
                    DELETE FROM day_postit_member WHERE day = $d AND patient_id = $p;
                    DELETE FROM day_postit WHERE day = $d AND id NOT IN (SELECT postit FROM day_postit_member WHERE day = $d);
                    """;
                cmd.Parameters.AddWithValue("$d", D(day)); cmd.Parameters.AddWithValue("$p", patientId);
                cmd.ExecuteNonQuery();
            }
            t.Commit();
            return notify.Distinct().ToList();
        }
        finally { Gate.Release(); }
    }

    /// <summary>« RDV fixés » : marque « ok » les lignes de ces patients (sauf délai « 2 »).</summary>
    public async Task SetFixedAsync(DateTime day, IEnumerable<int> patients)
    {
        await Gate.WaitAsync();
        try
        {
            using var c = Open();
            foreach (var id in patients.Distinct())
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = "UPDATE day_postit_line SET fixed = 1 WHERE day = $d AND patient_id = $p AND trim(delay) <> '' AND trim(delay) <> '2'";
                cmd.Parameters.AddWithValue("$d", D(day)); cmd.Parameters.AddWithValue("$p", id);
                cmd.ExecuteNonQuery();
            }
        }
        finally { Gate.Release(); }
    }

    /// <summary>
    /// Retire un patient du post-it du jour (famille mal regroupée, ou séparée dans la journée) : il aura le sien, vide.
    /// Renvoie les patients qui partageaient ce post-it (pour prévenir les postes), vide s'il n'y en avait pas.
    /// </summary>
    public async Task<List<int>> DetachAsync(int patientId, DateTime day)
    {
        await Gate.WaitAsync();
        try
        {
            using var c = Open();
            using var t = c.BeginTransaction();
            var members = new List<int>();
            using (var list = c.CreateCommand())
            {
                list.Transaction = t;
                list.CommandText = "SELECT patient_id FROM day_postit_member WHERE postit = (SELECT postit FROM day_postit_member WHERE day = $d AND patient_id = $p)";
                list.Parameters.AddWithValue("$d", D(day)); list.Parameters.AddWithValue("$p", patientId);
                using var r = list.ExecuteReader();
                while (r.Read()) members.Add(r.GetInt32(0));
            }
            using (var del = c.CreateCommand())
            {
                del.Transaction = t;
                del.CommandText = """
                    DELETE FROM day_postit_member WHERE day = $d AND patient_id = $p;
                    DELETE FROM day_postit WHERE day = $d AND id NOT IN (SELECT postit FROM day_postit_member WHERE day = $d);
                    """;
                del.Parameters.AddWithValue("$d", D(day)); del.Parameters.AddWithValue("$p", patientId);
                del.ExecuteNonQuery();
            }
            t.Commit();
            return members;
        }
        finally { Gate.Release(); }
    }

    /// <summary>
    /// Enregistre le texte du post-it du jour de ce patient : met à jour celui qui le contient déjà, sinon en crée un pour
    /// <paramref name="family"/> (les membres déjà dans un autre post-it ce jour-là n'y sont pas ajoutés). Texte vide : supprimé.
    /// Renvoie les patients concernés (pour prévenir les autres postes).
    /// </summary>
    public async Task<(DayPostItSaveResult Result, List<int> Patients)> SaveAsync(int patientId, DateTime day, string text, string color, string author,
        IReadOnlyList<DayPostItMember> family, long baseRevision)
    {
        await Gate.WaitAsync();
        try
        {
            using var c = Open();
            using var t = c.BeginTransaction();
            long? id = null;
            long revision = 0;
            string currentText = "", currentBy = "";
            using (var find = c.CreateCommand())
            {
                find.Transaction = t;
                find.CommandText = "SELECT p.id, p.revision, p.text, p.updated_by FROM day_postit_member m JOIN day_postit p ON p.id = m.postit WHERE m.day = $d AND m.patient_id = $p";
                find.Parameters.AddWithValue("$d", D(day)); find.Parameters.AddWithValue("$p", patientId);
                using var r = find.ExecuteReader();
                if (r.Read()) { id = r.GetInt64(0); revision = r.GetInt64(1); currentText = r.GetString(2); currentBy = r.GetString(3); }
            }
            // Un autre poste a enregistré une version que ce poste n'a pas vue : on ne l'écrase pas.
            if (revision != baseRevision)
                return (new DayPostItSaveResult { Saved = false, Revision = revision, CurrentText = currentText, UpdatedBy = currentBy }, new List<int>());
            var members = new List<int>();
            if (id is { } existing)
            {
                using var list = c.CreateCommand();
                list.Transaction = t;
                list.CommandText = "SELECT patient_id FROM day_postit_member WHERE postit = $id";
                list.Parameters.AddWithValue("$id", existing);
                using (var r = list.ExecuteReader()) while (r.Read()) members.Add(r.GetInt32(0));
                using var cmd = c.CreateCommand();
                cmd.Transaction = t;
                // Note vidée : le post-it n'est supprimé que s'il n'a plus rien d'autre (aucune ligne de patient). Avec des lignes,
                // une note vide est normale : on vide seulement la note.
                bool hasLines;
                using (var lines = c.CreateCommand())
                {
                    lines.Transaction = t;
                    lines.CommandText = "SELECT COUNT(*) FROM day_postit_line l JOIN day_postit_member m ON m.day = l.day AND m.patient_id = l.patient_id WHERE m.postit = $id";
                    lines.Parameters.AddWithValue("$id", existing);
                    hasLines = Convert.ToInt32(lines.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
                }
                if (string.IsNullOrWhiteSpace(text) && !hasLines)
                    cmd.CommandText = "DELETE FROM day_postit_member WHERE postit = $id; DELETE FROM day_postit WHERE id = $id;";
                else
                {
                    cmd.CommandText = "UPDATE day_postit SET text = $text, color = $color, updated_by = $by, updated_utc = $u, revision = revision + 1 WHERE id = $id";
                    cmd.Parameters.AddWithValue("$text", text); cmd.Parameters.AddWithValue("$color", color);
                    cmd.Parameters.AddWithValue("$by", author); cmd.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                }
                cmd.Parameters.AddWithValue("$id", existing);
                cmd.ExecuteNonQuery();
            }
            else if (!string.IsNullOrWhiteSpace(text))
            {
                using (var ins = c.CreateCommand())
                {
                    ins.Transaction = t;
                    ins.CommandText = "INSERT INTO day_postit(day, text, color, updated_by, updated_utc, revision) VALUES($d, $text, $color, $by, $u, 1); SELECT last_insert_rowid();";
                    ins.Parameters.AddWithValue("$d", D(day)); ins.Parameters.AddWithValue("$text", text); ins.Parameters.AddWithValue("$color", color);
                    ins.Parameters.AddWithValue("$by", author); ins.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                    id = (long)ins.ExecuteScalar()!;
                }
                var people = family.Where(f => f.PatientId > 0).GroupBy(f => f.PatientId).Select(g => g.First()).ToList();
                if (people.All(p => p.PatientId != patientId)) people.Insert(0, new DayPostItMember { PatientId = patientId, Name = patientId.ToString(CultureInfo.InvariantCulture) });
                foreach (var person in people)
                {
                    using var add = c.CreateCommand();
                    add.Transaction = t;
                    add.CommandText = "INSERT OR IGNORE INTO day_postit_member(postit, patient_id, day, name) VALUES($id, $p, $d, $n)";
                    add.Parameters.AddWithValue("$id", id); add.Parameters.AddWithValue("$p", person.PatientId);
                    add.Parameters.AddWithValue("$d", D(day)); add.Parameters.AddWithValue("$n", person.Name);
                    if (add.ExecuteNonQuery() == 1) members.Add(person.PatientId);
                }
            }
            using (var purge = c.CreateCommand())
            {
                purge.Transaction = t;
                purge.CommandText = "DELETE FROM day_postit_member WHERE day < $old; DELETE FROM day_postit WHERE day < $old; DELETE FROM day_postit_line WHERE day < $old;";
                purge.Parameters.AddWithValue("$old", D(DateTime.Today.AddDays(-KeepDays)));
                purge.ExecuteNonQuery();
            }
            t.Commit();
            var newRevision = string.IsNullOrWhiteSpace(text) ? 0 : revision + 1;
            return (new DayPostItSaveResult { Saved = true, Revision = newRevision }, members);
        }
        finally { Gate.Release(); }
    }
}
