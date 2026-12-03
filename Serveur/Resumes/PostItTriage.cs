using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ChatServeur.Resumes;

/// <summary>Comment regrouper les post-it à trier.</summary>
/// <remarks>Sorte : les post-it de cotation (CS, OR, CV, V3F, « 1 ok ») ensemble par cotations, quels que soient les prénoms.</remarks>
public enum TriageGrouping { Sorte, Texte, Debut, Mot }

/// <summary>Groupe de post-it au texte semblable (chiffres et dates confondus).</summary>
public sealed record TriageGroup(string Key, List<StudioPostIt> PostIts)
{
    public int Count => PostIts.Count;
    public string Sample => PostIts[0].Text;
    public DateTime? First => PostIts.Min(p => p.Date);
    public DateTime? Last => PostIts.Max(p => p.Date);
    public Dictionary<int, int> Colors => PostIts.GroupBy(p => p.Color ?? 0).ToDictionary(g => g.Key, g => g.Count());
}

/// <summary>Tri des post-it restés dans le fichier copie : regroupement des textes semblables, pour décider par groupe.</summary>
public static class PostItTriage
{
    /// <summary>Groupe des post-it sans texte.</summary>
    public const string Empty = "(vide)";

    // « OR » en majuscules seulement (« or » est aussi un mot) ; CS, CV et V3F en majuscules ou minuscules.
    private static readonly Regex Codes = new(@"(?<![\p{L}\d])(?:(?i:CS|CV|V3F)|OR)(?![\p{L}\d])", RegexOptions.Compiled);
    private static readonly Regex FollowUp = new(@"(?<![\p{L}\d])\d{1,2}(?:[,.]\d)?(?:\s*-\s*\d{1,2})*\s*ok(?![\p{L}])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly string[] CodeOrder = { "CS", "OR", "CV", "V3F" };

    /// <summary>Sorte d'un post-it de cotation (« [Cotations] CS + OR »), ou null pour un autre post-it.</summary>
    public static string? Kind(string text)
    {
        var codes = Codes.Matches(text).Select(m => m.Value.ToUpperInvariant()).Distinct().OrderBy(c => Array.IndexOf(CodeOrder, c)).ToList();
        if (codes.Count > 0) return "[Cotations] " + string.Join(" + ", codes);
        return FollowUp.IsMatch(text) ? "[Cotations] délai seulement (1 ok…)" : null;
    }

    /// <summary>Texte ramené à l'essentiel : minuscules, sans accents ni ponctuation, chiffres remplacés par #.</summary>
    public static string Key(string text, TriageGrouping grouping = TriageGrouping.Texte)
    {
        var sb = new StringBuilder(text.Length);
        var space = true;
        foreach (var ch in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsDigit(ch))
            {
                if (sb.Length == 0 || sb[^1] != '#') sb.Append('#');
                space = false;
            }
            else if (char.IsLetter(ch)) { sb.Append(char.ToLowerInvariant(ch)); space = false; }
            else if (!space) { sb.Append(' '); space = true; }
        }
        var key = sb.ToString().Trim();
        return grouping switch
        {
            TriageGrouping.Mot => key.Split(' ', 2)[0],
            TriageGrouping.Debut => key.Length > 30 ? key[..30].TrimEnd() : key,
            _ => key,
        };
    }

    /// <summary>
    /// Groupes des post-it pas encore décidés (ni importés ni jugés inutiles), les plus nombreux d'abord ;
    /// filtrés par texte (sans accents) et par couleur si demandé.
    /// </summary>
    public static List<TriageGroup> Groups(IEnumerable<StudioPostIt> rows, IReadOnlySet<int> decided, TriageGrouping grouping,
        string? search = null, int? color = null)
    {
        var needle = string.IsNullOrWhiteSpace(search) ? "" : Key(search);
        return rows.Where(r => r.NumPI > 0 && !decided.Contains(r.NumPI))
            .Where(r => color is not int c || (r.Color ?? 0) == c)
            .Select(r => (Row: r, Key: (grouping == TriageGrouping.Sorte ? Kind(r.Text) : null) ?? (Key(r.Text, grouping) is { Length: > 0 } k ? k : Empty)))
            .Where(x => needle.Length == 0 || Key(x.Row.Text).Contains(needle, StringComparison.Ordinal))
            .GroupBy(x => x.Key)
            .Select(g => new TriageGroup(g.Key, g.Select(x => x.Row).OrderByDescending(r => r.Date).ToList()))
            .OrderByDescending(g => g.Count).ThenBy(g => g.Key, StringComparer.Ordinal).ToList();
    }
}
