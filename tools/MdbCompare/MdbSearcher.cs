using System.Globalization;
using System.Text.RegularExpressions;

namespace MdbCompare;

/// <summary>
/// Ce qu'on cherche : des valeurs connues (par ex. les deux pachymétries 545 et 552), une date facultative
/// (le jour de la mesure) et des mots qui pourraient figurer dans le nom des colonnes.
/// </summary>
public sealed record SearchOptions(IReadOnlyList<string> Values, DateTime? Date = null, string NameKeywords = SearchOptions.DefaultKeywords)
{
    public const string DefaultKeywords = "pach, cct, epais, épais, cornee, cornée, µm, micron";
    public int MaxSamplesPerColumn { get; init; } = 3;
}

/// <summary>Colonne dont le nom ressemble à ce qu'on cherche (sans lire les données).</summary>
public sealed record NameHit(string Table, string Column, string Type, string Keyword);

/// <summary>Colonne où une des valeurs a été trouvée.</summary>
public sealed class ValueHit
{
    public required string Table { get; init; }
    public required string Column { get; init; }
    public required string Type { get; init; }
    /// <summary>Lignes où la colonne contient une des valeurs.</summary>
    public int Rows { get; set; }
    /// <summary>… dont la même ligne contient aussi la date.</summary>
    public int RowsWithDate { get; set; }
    /// <summary>… dont la même ligne contient toutes les valeurs cherchées (OD et OG par exemple).</summary>
    public int RowsWithAllValues { get; set; }
    /// <summary>Quelques extraits du contenu (affichés à l'écran seulement, jamais dans le rapport copié).</summary>
    public List<string> Samples { get; } = new();
    public int Score => RowsWithDate > 0 && RowsWithAllValues > 0 ? 3 : RowsWithDate > 0 ? 2 : RowsWithAllValues > 0 ? 1 : 0;
}

public sealed class SearchResult
{
    public List<NameHit> Names { get; } = new();
    public List<ValueHit> Values { get; } = new();
    public int TablesRead { get; set; }
    public List<string> Errors { get; } = new();

    /// <summary>Les colonnes les plus probables d'abord : même ligne que la date et toutes les valeurs, puis la date, etc.</summary>
    public IEnumerable<ValueHit> Ranked() => Values
        .OrderByDescending(v => v.Score)
        .ThenByDescending(v => Names.Any(n => n.Table == v.Table && n.Column == v.Column))
        .ThenBy(v => v.Rows)
        .ThenBy(v => v.Table, StringComparer.OrdinalIgnoreCase);

    /// <summary>Rapport sans aucune donnée patient (noms de tables et de colonnes, nombres de lignes) : il peut être transmis.</summary>
    public string ToText(SearchOptions options)
    {
        var w = new System.Text.StringBuilder();
        w.AppendLine($"Recherche : {options.Values.Count} valeur(s){(options.Date is null ? "" : ", avec une date")} — {TablesRead} tables lues.");
        w.AppendLine("(Les valeurs et la date cherchées ne figurent pas dans ce rapport.)");
        w.AppendLine();
        w.AppendLine("Colonnes où les valeurs ont été trouvées (les plus probables d'abord) :");
        if (Values.Count == 0) w.AppendLine("  aucune");
        foreach (var v in Ranked())
            w.AppendLine($"  {v.Table} . {v.Column} [{v.Type}] — {v.Rows} ligne(s), dont {v.RowsWithDate} avec la date, {v.RowsWithAllValues} avec toutes les valeurs");
        w.AppendLine();
        w.AppendLine("Colonnes dont le nom ressemble à une pachymétrie :");
        if (Names.Count == 0) w.AppendLine("  aucune");
        foreach (var n in Names) w.AppendLine($"  {n.Table} . {n.Column} [{n.Type}] (« {n.Keyword} »)");
        foreach (var e in Errors) w.AppendLine("Table non lue : " + e);
        return w.ToString();
    }
}

/// <summary>
/// Cherche dans toute une base (lecture seule, en flux, table par table) où sont rangées des valeurs connues :
/// sert à trouver le champ d'une mesure (pachymétrie…) quand on connaît la mesure d'un patient et sa date.
/// </summary>
public static class MdbSearcher
{
    public static SearchResult Search(IDatabase db, SearchOptions options, Action<string>? progress = null, CancellationToken ct = default)
    {
        var result = new SearchResult();
        var keywords = options.NameKeywords.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(k => k.Length > 0).ToList();
        var matchers = options.Values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => new ValueMatcher(v.Trim())).ToList();

        foreach (var table in db.Tables)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var column in table.Columns)
            {
                var keyword = keywords.FirstOrDefault(k => Fold(column.Name).Contains(Fold(k), StringComparison.Ordinal)
                                                        || Fold(table.Name).Contains(Fold(k), StringComparison.Ordinal));
                if (keyword != null) result.Names.Add(new NameHit(table.Name, column.Name, column.Type, keyword));
            }
            if (matchers.Count == 0) continue;

            var columns = table.Columns.Where(c => !IsBinary(c.Type)).ToList();
            if (columns.Count == 0) continue;
            progress?.Invoke(table.Name);
            var hits = new ValueHit?[columns.Count];
            try
            {
                foreach (var row in db.ReadRows(table, columns.Select(c => c.Name).ToList(), ct))
                {
                    var found = new bool[matchers.Count];
                    var columnHit = new int[columns.Count]; // bit i = valeur i trouvée dans cette colonne
                    bool hasDate = options.Date is null;
                    bool any = false;
                    for (int c = 0; c < row.Length; c++)
                    {
                        var value = row[c];
                        if (value is null) continue;
                        if (!hasDate && MatchesDate(value, options.Date!.Value)) hasDate = true;
                        for (int m = 0; m < matchers.Count; m++)
                            if (matchers[m].Matches(value))
                            {
                                found[m] = true;
                                columnHit[c] |= 1 << Math.Min(m, 30);
                                any = true;
                            }
                    }
                    if (!any) continue;
                    bool all = found.All(f => f);
                    for (int c = 0; c < columns.Count; c++)
                    {
                        if (columnHit[c] == 0) continue;
                        var hit = hits[c] ??= new ValueHit { Table = table.Name, Column = columns[c].Name, Type = columns[c].Type };
                        hit.Rows++;
                        if (options.Date is not null && hasDate) hit.RowsWithDate++;
                        if (all && matchers.Count > 1) hit.RowsWithAllValues++;
                        bool good = (options.Date is null || hasDate) && (matchers.Count == 1 || all);
                        if (good && hit.Samples.Count < options.MaxSamplesPerColumn)
                            hit.Samples.Add(Sample(row[c]!, matchers));
                    }
                }
                result.TablesRead++;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { result.Errors.Add($"{table.Name} : {ex.Message}"); }
            result.Values.AddRange(hits.Where(h => h != null)!);
        }
        return result;
    }

    private static bool IsBinary(string type) =>
        type.Contains("Binary", StringComparison.OrdinalIgnoreCase) || type.Contains("Image", StringComparison.OrdinalIgnoreCase);

    internal static bool MatchesDate(object value, DateTime date)
    {
        if (value is DateTime d) return d.Date == date.Date;
        if (value is not string s || s.Length < 6) return false;
        foreach (var format in new[] { "dd/MM/yyyy", "d/M/yyyy", "dd/MM/yy", "dd.MM.yyyy", "dd-MM-yyyy", "yyyy-MM-dd", "yyyyMMdd" })
            if (s.Contains(date.ToString(format, CultureInfo.InvariantCulture), StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>Extrait d'environ 60 caractères autour de la valeur trouvée.</summary>
    private static string Sample(object value, List<ValueMatcher> matchers)
    {
        var text = ValueMatcher.AsText(value).Replace('\r', ' ').Replace('\n', ' ');
        int at = matchers.Select(m => m.IndexIn(text)).Where(i => i >= 0).DefaultIfEmpty(0).Min();
        int start = Math.Max(0, at - 30);
        int length = Math.Min(text.Length - start, 60);
        return (start > 0 ? "…" : "") + text.Substring(start, length) + (start + length < text.Length ? "…" : "");
    }

    internal static string Fold(string s)
    {
        var normalized = s.Normalize(System.Text.NormalizationForm.FormD);
        var chars = normalized.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray();
        return new string(chars).ToLowerInvariant();
    }
}

/// <summary>
/// Reconnaît une valeur cherchée dans une cellule : nombre égal (545 = 545,0), même mesure en millimètres
/// (545 µm = 0,545 mm), ou le nombre isolé dans un texte (« Pachy OD 545 / OG 552 »).
/// </summary>
internal sealed class ValueMatcher
{
    private readonly decimal? number;
    private readonly Regex pattern;

    public ValueMatcher(string value)
    {
        var normalized = value.Replace(',', '.');
        if (decimal.TryParse(normalized, NumberStyles.Number, CultureInfo.InvariantCulture, out var n)) number = n;
        var alternatives = new List<string> { Regex.Escape(value) };
        if (number is decimal x)
        {
            alternatives.Add(Regex.Escape(x.ToString(CultureInfo.InvariantCulture)));
            alternatives.Add(Regex.Escape(x.ToString(CultureInfo.InvariantCulture).Replace('.', ',')));
            if (x >= 100 && x == Math.Floor(x))
            {
                var mm = (x / 1000m).ToString("0.###", CultureInfo.InvariantCulture);
                alternatives.Add(Regex.Escape(mm));
                alternatives.Add(Regex.Escape(mm.Replace('.', ',')));
            }
        }
        // Le nombre doit être isolé : 545 ne doit pas être trouvé dans 15452 ni dans 545,8.
        pattern = new Regex(@"(?<![\d.,])(?:" + string.Join("|", alternatives.Distinct()) + @")(?![\d]|[.,]\d)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    public bool Matches(object value)
    {
        if (number is decimal n)
        {
            decimal? cell = value switch
            {
                byte b => b, short s => s, int i => i, long l => l, decimal d => d,
                float f when !float.IsNaN(f) && !float.IsInfinity(f) => (decimal)Math.Round(f, 4),
                double d when !double.IsNaN(d) && !double.IsInfinity(d) && Math.Abs(d) < 1e15 => (decimal)Math.Round(d, 6),
                _ => null,
            };
            if (cell is decimal c) return c == n || (n >= 100 && n == Math.Floor(n) && c == n / 1000m);
        }
        return value is string text && pattern.IsMatch(text);
    }

    public int IndexIn(string text)
    {
        var m = pattern.Match(text);
        return m.Success ? m.Index : -1;
    }

    public static string AsText(object value) => value switch
    {
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };
}
