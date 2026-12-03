using System.Globalization;
using System.Text;

namespace ChatServeur.Ideas;

/// <summary>Idée envoyée à EyeIdée.</summary>
public sealed record IdeaMessage(int Id, string Author, string Text, DateTime Timestamp);

/// <summary>Idées semblables, proposées par une ou plusieurs personnes.</summary>
public sealed record IdeaGroup(List<IdeaMessage> Ideas)
{
    public int Authors => Ideas.Select(i => i.Author).Distinct(StringComparer.OrdinalIgnoreCase).Count();
    public DateTime First => Ideas.Min(i => i.Timestamp);
    public DateTime Last => Ideas.Max(i => i.Timestamp);
    /// <summary>Identifiant du groupe : la première idée.</summary>
    public int Id => Ideas.OrderBy(i => i.Timestamp).First().Id;
}

/// <summary>
/// Regroupe les idées qui parlent de la même chose : mêmes mots importants (sans accents, pluriels ni petits mots).
/// Une idée proposée par plusieurs personnes est à faire ; proposée une fois, elle est à juger.
/// </summary>
public static class IdeaGrouping
{
    public const double Threshold = 0.5;

    private static readonly HashSet<string> Stop = new(StringComparer.Ordinal)
    {
        "les", "des", "une", "pour", "dans", "avec", "qui", "que", "quoi", "est", "pas", "plus", "sur", "par", "aux", "ces", "cet", "cette",
        "son", "sont", "ses", "leur", "leurs", "nous", "vous", "ils", "elle", "elles", "mais", "donc", "car", "quand", "comme", "tout", "tous",
        "toute", "toutes", "fait", "faire", "serait", "seraient", "bien", "pouvoir", "peut", "peux", "pourrait", "pourrais", "faudrait",
        "idee", "idees", "probleme", "problemes", "merci", "bonjour", "avoir", "etre", "aussi", "encore", "tres", "trop", "deja", "chaque",
        "quand", "lorsque", "alors", "ainsi", "entre", "sans", "sous", "chez", "vers", "rien", "autre", "autres", "meme", "voir", "mettre",
    };

    /// <summary>Mots importants d'un texte : minuscules sans accents, au moins 3 lettres, sans « s » ou « x » final.</summary>
    public static HashSet<string> Words(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : ' ');
        }
        return sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length >= 3 && !Stop.Contains(w))
            .Select(w => w.Length > 4 && (w.EndsWith('s') || w.EndsWith('x')) ? w[..^1] : w)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Ressemblance de 0 à 1 : mots en commun rapportés au plus court des deux textes.</summary>
    public static double Similarity(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0;
        var common = a.Count(b.Contains);
        return (double)common / Math.Min(a.Count, b.Count) * (common >= 2 || Math.Min(a.Count, b.Count) == 1 ? 1 : 0.5);
    }

    /// <summary>Groupes, les plus demandés d'abord (nombre de personnes, puis d'idées, puis la plus récente).</summary>
    public static List<IdeaGroup> Group(IEnumerable<IdeaMessage> ideas)
    {
        var groups = new List<(List<IdeaMessage> Ideas, List<HashSet<string>> Words)>();
        foreach (var idea in ideas.OrderBy(i => i.Timestamp))
        {
            var words = Words(idea.Text);
            var best = groups.Select(g => (Group: g, Score: g.Words.Max(w => Similarity(words, w))))
                .Where(x => x.Score >= Threshold).OrderByDescending(x => x.Score).FirstOrDefault();
            if (best.Group.Ideas != null) { best.Group.Ideas.Add(idea); best.Group.Words.Add(words); }
            else groups.Add((new List<IdeaMessage> { idea }, new List<HashSet<string>> { words }));
        }
        return groups.Select(g => new IdeaGroup(g.Ideas))
            .OrderByDescending(g => g.Authors).ThenByDescending(g => g.Ideas.Count).ThenByDescending(g => g.Last).ToList();
    }
}
