using System.Text;

namespace FileTrace;

/// <summary>Différences ligne à ligne entre deux textes, et résumé clé par clé pour les fichiers .ini.</summary>
public static class TextDiff
{
    public enum Op { Same, Removed, Added }

    public static List<(Op Op, string Line)> Lines(string before, string after)
    {
        var a = SplitLines(before);
        var b = SplitLines(after);
        // Préfixe et suffixe communs retirés avant le calcul : un .ini change souvent d'une seule ligne.
        var start = 0;
        while (start < a.Length && start < b.Length && a[start] == b[start]) start++;
        var endA = a.Length; var endB = b.Length;
        while (endA > start && endB > start && a[endA - 1] == b[endB - 1]) { endA--; endB--; }

        var result = new List<(Op, string)>();
        for (var i = 0; i < start; i++) result.Add((Op.Same, a[i]));
        var n = endA - start; var m = endB - start;
        if ((long)n * m > 25_000_000)
        {
            // Trop gros pour la plus longue sous-suite commune : bloc retiré puis bloc ajouté.
            for (var i = start; i < endA; i++) result.Add((Op.Removed, a[i]));
            for (var j = start; j < endB; j++) result.Add((Op.Added, b[j]));
        }
        else
        {
            var lcs = new int[n + 1, m + 1];
            for (var i = n - 1; i >= 0; i--)
                for (var j = m - 1; j >= 0; j--)
                    lcs[i, j] = a[start + i] == b[start + j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
            int x = 0, y = 0;
            while (x < n && y < m)
            {
                if (a[start + x] == b[start + y]) { result.Add((Op.Same, a[start + x])); x++; y++; }
                else if (lcs[x + 1, y] >= lcs[x, y + 1]) { result.Add((Op.Removed, a[start + x])); x++; }
                else { result.Add((Op.Added, b[start + y])); y++; }
            }
            for (; x < n; x++) result.Add((Op.Removed, a[start + x]));
            for (; y < m; y++) result.Add((Op.Added, b[start + y]));
        }
        for (var i = endA; i < a.Length; i++) result.Add((Op.Same, a[i]));
        return result;
    }

    /// <summary>Texte lisible : lignes changées précédées de - ou +, avec <paramref name="context"/> lignes autour.</summary>
    public static string Format(string before, string after, int context = 2)
    {
        var diff = Lines(before, after);
        var keep = new bool[diff.Count];
        for (var i = 0; i < diff.Count; i++)
            if (diff[i].Op != Op.Same)
                for (var k = Math.Max(0, i - context); k <= Math.Min(diff.Count - 1, i + context); k++) keep[k] = true;
        var sb = new StringBuilder();
        var skipped = false;
        int lineA = 0, lineB = 0;
        for (var i = 0; i < diff.Count; i++)
        {
            var (op, line) = diff[i];
            if (op != Op.Added) lineA++;
            if (op != Op.Removed) lineB++;
            if (!keep[i]) { skipped = true; continue; }
            if (skipped) { sb.AppendLine("   …"); skipped = false; }
            var prefix = op switch { Op.Removed => "-", Op.Added => "+", _ => " " };
            var number = op == Op.Added ? lineB : lineA;
            sb.Append(prefix).Append(' ').Append(number.ToString().PadLeft(5)).Append(" | ").AppendLine(line);
        }
        if (skipped) sb.AppendLine("   …");
        return sb.ToString();
    }

    /// <summary>Pour un .ini : « [Section] Clé : ancienne → nouvelle ». Vide si le fichier ne ressemble pas à un .ini.</summary>
    public static List<string> IniChanges(string before, string after)
    {
        var a = ParseIni(before);
        var b = ParseIni(after);
        var result = new List<string>();
        foreach (var (key, value) in b)
        {
            if (!a.TryGetValue(key, out var old)) result.Add($"+ {key} = {value}");
            else if (old != value) result.Add($"~ {key} : {old} → {value}");
        }
        foreach (var (key, value) in a)
            if (!b.ContainsKey(key)) result.Add($"- {key} (était {value})");
        return result;
    }

    private static Dictionary<string, string> ParseIni(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var section = "";
        foreach (var raw in SplitLines(text))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is ';' or '#') continue;
            if (line.StartsWith('[') && line.EndsWith(']')) { section = line; continue; }
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = $"{section} {line[..eq].Trim()}".Trim();
            values[key] = line[(eq + 1)..].Trim();
        }
        return values;
    }

    private static string[] SplitLines(string text) =>
        text.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd('\n').Split('\n');
}
