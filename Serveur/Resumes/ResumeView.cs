using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using EyeChat.Fundus;

namespace ChatServeur.Resumes;

public enum ResumeEye { General, Right, Left, Both }

/// <summary>Une ligne datée (ou un paragraphe) du résumé, avec les lignes de suite qui la complètent.</summary>
public sealed record ResumeEntry(int Line, DateTime? Date, string DateText, bool Approximate, ResumeEye Eye, string Section, string Text,
    IReadOnlySet<string> Tags, string Drug)
{
    public bool Is(string tag) => Tags.Contains(tag);
}

/// <summary>Série d'injections du même produit dans le même œil, regroupée pour l'affichage.</summary>
public sealed record ResumeSeries(ResumeEye Eye, string Drug, IReadOnlyList<ResumeEntry> Entries)
{
    public DateTime? First => Entries.Select(e => e.Date).FirstOrDefault(d => d != null);
    public DateTime? Last => Entries.Select(e => e.Date).LastOrDefault(d => d != null);
}

/// <summary>Élément affiché : une ligne seule ou une série regroupée.</summary>
public sealed record ResumeItem(ResumeEntry? Entry, ResumeSeries? Series);

public sealed record ResumeCard(string Title, IReadOnlyList<string> Lines, int Total, string Hint = "");

/// <summary>Titre du plan (présentation D) : section ou année, et la ligne du texte où il commence.</summary>
public sealed record ResumeOutline(string Title, int Line, int Level);

public sealed class ParsedResume
{
    public required IReadOnlyList<string> Lines { get; init; }
    public required IReadOnlyList<ResumeEntry> Entries { get; init; }
    public required IReadOnlyList<ResumeOutline> Outline { get; init; }
    /// <summary>Ligne du texte → œil de sa section (pour colorer le texte brut).</summary>
    public required IReadOnlyList<ResumeEye> LineEyes { get; init; }
    /// <summary>Lignes identiques (même date, même texte) masquées : souvent deux post-it RSE qui se recopient.</summary>
    public int Duplicates { get; init; }
}

/// <summary>
/// Lecture d'un résumé RSE (texte libre de StudioV) pour l'afficher de quatre façons : onglets par œil (A),
/// chronologie (B), synthèse en cartes (C), texte avec plan (D). Rien n'est modifié : c'est une lecture du texte.
/// Les classements (œil, thème) sont devinés à partir des mots : une ligne écrite autrement peut être mal rangée.
/// </summary>
public static class ResumeView
{
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(200);
    private static readonly string[] Months = { "janv", "fev", "mars", "avr", "mai", "juin", "juil", "aout", "sept", "oct", "nov", "dec" };
    private static readonly Dictionary<string, int> Seasons = new() { ["hiver"] = 1, ["printemps"] = 4, ["ete"] = 7, ["automne"] = 10, ["debut"] = 1, ["fin"] = 11, ["mi"] = 6 };
    public static readonly string[] Drugs = { "LUCENTIS", "EYLEA", "VABYSMO", "AVASTIN", "BEOVU", "OZURDEX", "BYOOVIZ", "RANIBIZUMAB", "AFLIBERCEPT", "ILUVIEN", "MACUGEN" };
    public static readonly string[] Drops =
    {
        "TRUSOPT", "GANFORT", "XALATAN", "TRAVATAN", "LUMIGAN", "COSOPT", "AZOPT", "COMBIGAN", "ALPHAGAN", "SIMBRINZA", "TIMOPTOL",
        "MONOPROST", "XALACOM", "DUOTRAV", "TAPTIQOM", "SAFLUTAN", "LATANOPROST", "TIMOLOL", "DORZOLAMIDE", "BRIMONIDINE", "DIAMOX", "IOPIDINE",
    };

    public static ParsedResume Parse(string? text)
    {
        var lines = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var entries = new List<(int Line, DateTime? Date, string DateText, bool Approx, ResumeEye SectionEye, string Section, StringBuilder Text)>();
        var outline = new List<ResumeOutline>();
        var lineEyes = new ResumeEye[lines.Length];
        var section = "Général";
        var sectionEye = ResumeEye.General;
        int? lastYear = null;
        bool blank = false; // une ligne vide (ou de séparation) termine la ligne datée précédente

        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (SectionHeader(line) is { } header)
            {
                (section, sectionEye) = header;
                outline.Add(new ResumeOutline(section, i, 0));
                lastYear = null;
                lineEyes[i] = sectionEye;
                continue;
            }
            lineEyes[i] = sectionEye;
            if (line.Length == 0 || Regex.IsMatch(line, @"^[\*=_\-–—~#.\s]+$", RegexOptions.None, Limit)) { blank = true; continue; }
            // Titre seul du post-it (« RSE », « R.S.E : », « Résumé ») : pas une ligne du résumé.
            if (Regex.IsMatch(line, @"^(r\.?\s?s\.?\s?e\.?|r[ée]sum[ée])\s*:?$", RegexOptions.IgnoreCase, Limit)) { blank = true; continue; }

            var (date, dateText, approx, rest) = ReadDate(line);
            if (date is DateTime d && d.Year != lastYear)
            {
                outline.Add(new ResumeOutline(d.Year.ToString(CultureInfo.InvariantCulture), i, 1));
                lastYear = d.Year;
            }
            // Ligne de suite : après une ligne datée, après « Pachymétrie : », ou commençant par une minuscule.
            // Sinon (texte sans date du général, par exemple), chaque ligne est une entrée.
            // Une ligne en retrait (« ··· OCT FOD : … », « ··· => NERF OPTIQUE NORMAL ») reste sous la date, même après une ligne vide.
            bool indented = lines[i].Length > 0 && char.IsWhiteSpace(lines[i][0]);
            bool continuation = entries.Count > 0 && entries[^1].Section == section && !SubHeader(line)
                && (entries[^1].Text.ToString().TrimEnd().EndsWith(':') || (indented && date == null)
                    || (!blank && (entries[^1].Date != null || char.IsLower(line[0]) || line.StartsWith("=>"))));
            blank = false;
            bool newEntry = date != null || !continuation;
            if (newEntry) entries.Add((i, date, dateText, approx, sectionEye, section, new StringBuilder(rest)));
            else entries[^1].Text.Append('\n').Append(line);
        }

        var parsed = entries.Select(e =>
        {
            var body = e.Text.ToString().Trim();
            var tags = Tags(body);
            return new ResumeEntry(e.Line, e.Date, e.DateText, e.Approx, EyeOf(body, e.SectionEye), e.Section, body, tags, DrugOf(body));
        }).Where(e => e.Text.Length > 0 || e.Date != null).ToList();
        // Même date et même texte (aux espaces, accents et majuscules près) : on ne garde que la première.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unique = parsed.Where(e => seen.Add(Key(e.Date, e.DateText, e.Text))).ToList();
        return new ParsedResume { Lines = lines, Entries = unique, Outline = outline, LineEyes = lineEyes, Duplicates = parsed.Count - unique.Count };
    }

    /// <summary>
    /// Plusieurs post-it RSE d'un patient : chacun est lu séparément (sa section « ŒIL GAUCHE » ne déborde pas sur le suivant),
    /// puis les lignes sont réunies, sans les doublons d'un post-it à l'autre.
    /// </summary>
    public static ParsedResume ParseMany(IEnumerable<string> texts)
    {
        var lines = new List<string>();
        var eyes = new List<ResumeEye>();
        var outline = new List<ResumeOutline>();
        var entries = new List<ResumeEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int duplicates = 0;
        foreach (var text in texts)
        {
            if (lines.Count > 0) { lines.Add(""); eyes.Add(ResumeEye.General); }
            int offset = lines.Count;
            var one = Parse(text);
            lines.AddRange(one.Lines);
            eyes.AddRange(one.LineEyes);
            outline.AddRange(one.Outline.Select(o => o with { Line = o.Line + offset }));
            duplicates += one.Duplicates;
            foreach (var e in one.Entries)
                if (seen.Add(Key(e.Date, e.DateText, e.Text))) entries.Add(e with { Line = e.Line + offset });
                else duplicates++;
        }
        return new ParsedResume { Lines = lines, Entries = entries, Outline = outline, LineEyes = eyes, Duplicates = duplicates };
    }

    /// <summary>Identité d'une ligne : même date et même texte, aux espaces, accents, majuscules et ponctuation près.</summary>
    public static string Key(DateTime? date, string dateText, string text) =>
        $"{date:yyyy-MM-dd}|{Normalize(dateText)}|{Regex.Replace(Normalize(text), @"[\s.,;:]+", " ").Trim()}";

    /// <summary>Date saisie seule (« 12/03/24 », « oct 2022 », « printemps 2003 ») ; null si vide ou illisible.</summary>
    public static (DateTime? Date, string Text, bool Approximate)? ParseDate(string? text)
    {
        var t = (text ?? "").Trim();
        if (t.Length == 0) return null;
        var (date, label, approx, rest) = ReadDate(t + " :");
        return date == null || rest.Trim().Length > 0 ? null : (date, label, approx);
    }

    /// <summary>
    /// Résumé rangé (entrées enregistrées) mis sous la même forme qu'un texte lu : sections Général, Œil droit,
    /// Œil gauche, Les deux yeux, une ligne par entrée « date : texte ». Sert aux quatre présentations.
    /// </summary>
    public static ParsedResume FromEntries(IEnumerable<ResumeEntry> entries)
    {
        var ordered = entries.ToList();
        var lines = new List<string>();
        var eyes = new List<ResumeEye>();
        var outline = new List<ResumeOutline>();
        var placed = new List<ResumeEntry>();
        foreach (var (eye, title) in new[] { (ResumeEye.General, "Général"), (ResumeEye.Both, "Les deux yeux"), (ResumeEye.Right, "Œil droit"), (ResumeEye.Left, "Œil gauche") })
        {
            var part = ordered.Where(e => e.Eye == eye).OrderBy(e => e.Date ?? DateTime.MinValue).ThenBy(e => e.Line).ToList();
            if (part.Count == 0) continue;
            outline.Add(new ResumeOutline(title, lines.Count, 0));
            lines.Add(title.ToUpperInvariant()); eyes.Add(eye);
            int? year = null;
            foreach (var e in part)
            {
                if (e.Date is DateTime d && d.Year != year) { outline.Add(new ResumeOutline(d.Year.ToString(CultureInfo.InvariantCulture), lines.Count, 1)); year = d.Year; }
                placed.Add(e with { Section = title });
                var body = e.Text.Split('\n');
                lines.Add((e.DateText.Length > 0 ? e.DateText + " : " : "") + body[0]); eyes.Add(eye);
                foreach (var more in body.Skip(1)) { lines.Add("        " + more); eyes.Add(eye); }
            }
            lines.Add(""); eyes.Add(eye);
        }
        return new ParsedResume { Lines = lines, Entries = placed, Outline = outline, LineEyes = eyes };
    }

    /// <summary>« ŒIL DROIT », « OEIL GAUCHE : », « OD », « GÉNÉRAL », « GLAUCOME » seuls sur leur ligne.</summary>
    private static (string, ResumeEye)? SectionHeader(string line)
    {
        var n = Normalize(line).Trim(' ', ':', '*', '-', '=', '_', '.');
        if (n.Length == 0 || n.Length > 40) return null;
        if (Regex.IsMatch(n, @"^(oeil|oe?il)\s+droit$|^od$", RegexOptions.None, Limit)) return ("Œil droit", ResumeEye.Right);
        if (Regex.IsMatch(n, @"^(oeil|oe?il)\s+gauche$|^og$", RegexOptions.None, Limit)) return ("Œil gauche", ResumeEye.Left);
        if (Regex.IsMatch(n, @"^(les\s+)?deux\s+yeux$|^odg$|^ao$", RegexOptions.None, Limit)) return ("Les deux yeux", ResumeEye.Both);
        if (Regex.IsMatch(n, @"^(general|generalites|antecedents?( generaux| medicaux)?|atcd( generaux)?|terrain)$", RegexOptions.None, Limit)) return ("Général", ResumeEye.General);
        if (Regex.IsMatch(n, @"^(glaucome|suivi glaucome)$", RegexOptions.None, Limit)) return ("Glaucome", ResumeEye.Both);
        return null;
    }

    /// <summary>Petit titre en majuscules (« TRAITEMENT : ») : commence une nouvelle ligne sans changer de section.</summary>
    private static bool SubHeader(string line) =>
        line.Length is > 2 and < 40 && line.TrimEnd().EndsWith(':') && line.Count(char.IsLetter) > 2 && line.Where(char.IsLetter).All(char.IsUpper);

    /// <summary>Date en début de ligne : « 12/03/14 : », « 12/03/2014 », « oct 2022 », « printemps 2003 », « 2019 : ».</summary>
    public static (DateTime? Date, string Text, bool Approximate, string Remainder) ReadDate(string line)
    {
        var m = Regex.Match(line, @"^(?:le\s+)?(\d{1,2})[/.\-](\d{1,2})[/.\-](\d{2,4})\b\s*[:\-–—,]?\s*", RegexOptions.IgnoreCase, Limit);
        if (m.Success && int.TryParse(m.Groups[1].Value, out var day) && int.TryParse(m.Groups[2].Value, out var month) && int.TryParse(m.Groups[3].Value, out var year))
        {
            year = FullYear(year, m.Groups[3].Value.Length);
            if (month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month))
                return (new DateTime(year, month, day), m.Value.Trim().TrimEnd(':', '-', '–', '—', ',').Trim(), false, line[m.Length..]);
        }
        var n = Normalize(line);
        m = Regex.Match(n, @"^(?:en\s+|le\s+)?(?:(?<s>hiver|printemps|ete|automne|debut|fin|mi)[\s\-]+)?(?<m>[a-z]{3,9}\.?\s+)?(?<y>(?:19|20)\d{2})\b\s*[:\-–—,]?\s*", RegexOptions.None, Limit);
        if (m.Success && int.TryParse(m.Groups["y"].Value, out var y) && y <= DateTime.Today.Year + 1)
        {
            int month1 = 1;
            if (m.Groups["m"].Success)
            {
                var word = m.Groups["m"].Value.Trim().TrimEnd('.');
                int idx = Array.FindIndex(Months, w => word.StartsWith(w, StringComparison.Ordinal) || (word.Length >= 3 && w.StartsWith(word, StringComparison.Ordinal)));
                if (idx < 0) return (null, "", false, line); // « en 2019 il a… » sans mois connu : pas une date de ligne
                month1 = idx + 1;
            }
            else if (m.Groups["s"].Success) month1 = Seasons[m.Groups["s"].Value];
            var length = Math.Min(m.Length, line.Length);
            return (new DateTime(y, month1, 1), line[..length].Trim().TrimEnd(':', '-', '–', '—', ',').Trim(), true, line[length..]);
        }
        return (null, "", false, line);
    }

    private static int FullYear(int year, int digits)
    {
        if (digits > 2) return year;
        int pivot = DateTime.Today.Year % 100 + 1;
        return year <= pivot ? 2000 + year : 1900 + year;
    }

    public static ResumeEye EyeOf(string text, ResumeEye sectionEye)
    {
        var n = Normalize(text);
        bool both = Regex.IsMatch(n, @"\b(odg|ao|deux yeux|bilateral\w*)\b", RegexOptions.None, Limit);
        if (sectionEye is ResumeEye.Right or ResumeEye.Left) return both ? ResumeEye.Both : sectionEye;
        if (both) return ResumeEye.Both;
        bool right = Regex.IsMatch(n, @"\b(od|oeil droit|vod)\b", RegexOptions.None, Limit);
        bool left = Regex.IsMatch(n, @"\b(og|oeil gauche|vog)\b", RegexOptions.None, Limit);
        return right && left ? ResumeEye.Both : right ? ResumeEye.Right : left ? ResumeEye.Left : sectionEye;
    }

    public static IReadOnlySet<string> Tags(string text)
    {
        var n = Normalize(text);
        var u = text.ToUpperInvariant();
        var tags = new HashSet<string>(StringComparer.Ordinal);
        if (Regex.IsMatch(n, @"\binjection|\bivt\b", RegexOptions.None, Limit) || (Drugs.Any(u.Contains) && Regex.IsMatch(n, @"\b\d+\s*(e|eme|ere|er)\b", RegexOptions.None, Limit))) tags.Add("Injection");
        if (Regex.IsMatch(n, @"\boct\b|\bangio|\brnfl\b", RegexOptions.None, Limit)) tags.Add("OCT");
        if (Regex.IsMatch(n, @"\bto\b|\btonus\b|\bpio\b|\bmmhg\b|\btension oculaire\b|\bpachy", RegexOptions.None, Limit)) tags.Add("Tonus");
        if (Regex.IsMatch(n, @"\bopere|\bchirurg|\bintervention\b|\byag\b|\btrabe|\bvitrect|\bgreffe\b|\blaser\b|\bslt\b|\biridotomie|\bphaco|\bectropion|\bentropion", RegexOptions.None, Limit)) tags.Add("Chirurgie");
        if (Drops.Any(u.Contains) || Regex.IsMatch(n, @"\bcollyre", RegexOptions.None, Limit)) tags.Add("Traitement");
        if (Regex.IsMatch(n, @"ne supporte pas|\bintoleran|\ballergi|\bcontre[\s-]indiqu", RegexOptions.None, Limit)) tags.Add("À savoir");
        if (Regex.IsMatch(n, @"\bavis\b|\badresse\b|\bcourrier\b", RegexOptions.None, Limit)) tags.Add("Avis");
        return tags;
    }

    public static string DrugOf(string text)
    {
        var u = text.ToUpperInvariant();
        return Drugs.FirstOrDefault(u.Contains) ?? "";
    }

    /// <summary>Regroupe les injections consécutives du même produit dans le même œil (3 ou plus).</summary>
    public static List<ResumeItem> Group(IEnumerable<ResumeEntry> entries, int min = 3)
    {
        var items = new List<ResumeItem>();
        var run = new List<ResumeEntry>();
        void Flush()
        {
            if (run.Count >= min) items.Add(new ResumeItem(null, new ResumeSeries(run[0].Eye, run[0].Drug, run.ToList())));
            else items.AddRange(run.Select(e => new ResumeItem(e, null)));
            run.Clear();
        }
        foreach (var e in entries)
        {
            bool injection = e.Is("Injection") && e.Drug.Length > 0;
            if (injection && run.Count > 0 && run[0].Drug == e.Drug && run[0].Eye == e.Eye) { run.Add(e); continue; }
            Flush();
            if (injection) run.Add(e); else items.Add(new ResumeItem(e, null));
        }
        Flush();
        return items;
    }

    /// <summary>Ordre chronologique : lignes datées par date, lignes sans date à leur place dans le texte (après la précédente datée).</summary>
    public static List<ResumeEntry> Chronology(ParsedResume r)
    {
        DateTime? previous = null;
        return r.Entries.Select(e => (e, key: previous = e.Date ?? previous))
            .OrderBy(x => x.key ?? DateTime.MinValue).ThenBy(x => x.e.Line).Select(x => x.e).ToList();
    }

    public static bool Matches(ResumeEntry e, ResumeEye eye) => eye switch
    {
        ResumeEye.Right => e.Eye is ResumeEye.Right or ResumeEye.Both,
        ResumeEye.Left => e.Eye is ResumeEye.Left or ResumeEye.Both,
        ResumeEye.Both => e.Eye == ResumeEye.Both,
        _ => e.Eye == ResumeEye.General,
    };

    /// <summary>Cartes de la présentation C, calculées à partir du texte.</summary>
    public static List<ResumeCard> Synthesis(ParsedResume r, string fullText)
    {
        var cards = new List<ResumeCard>();
        string Line(ResumeEntry e, int max = 110) =>
            (e.DateText.Length > 0 ? e.DateText + " · " : "") + (e.Eye switch { ResumeEye.Right => "OD · ", ResumeEye.Left => "OG · ", ResumeEye.Both => "ODG · ", _ => "" })
            + Clip(e.Text.Split('\n')[0], max);
        var latestFirst = Chronology(r).AsEnumerable().Reverse().ToList();

        var know = r.Entries.Where(e => e.Is("À savoir")).Concat(r.Entries.Where(e => e.Eye == ResumeEye.General && !e.Is("À savoir"))).Distinct().ToList();
        cards.Add(new ResumeCard("À savoir", know.Take(5).Select(e => Line(e)).ToList(), know.Count, "intolérances d'abord, puis le général"));
        var drops = latestFirst.Where(e => e.Is("Traitement")).ToList();
        cards.Add(new ResumeCard("Traitement (dernières mentions)", drops.Take(3).Select(e => Line(e)).ToList(), drops.Count));
        var surgery = latestFirst.Where(e => e.Is("Chirurgie")).ToList();
        cards.Add(new ResumeCard("Chirurgies et lasers", surgery.Take(6).Select(e => Line(e, 80)).ToList(), surgery.Count));
        var oct = latestFirst.Where(e => e.Is("OCT")).ToList();
        var octLines = new[] { ResumeEye.Right, ResumeEye.Left }.SelectMany(eye => oct.Where(e => Matches(e, eye)).Take(2)).Distinct().Select(e => Line(e, 90)).ToList();
        cards.Add(new ResumeCard("OCT (2 derniers par œil)", octLines, oct.Count));
        var pressure = latestFirst.Where(e => e.Is("Tonus")).ToList();
        var pressureLines = pressure.Take(3).Select(e => Line(e, 90)).ToList();
        if (Pachymetry.Parse(fullText) is { } p)
            pressureLines.Insert(0, $"Pachymétrie : OD {(p.Od is int od ? od + " µm" : "—")} · OG {(p.Og is int og ? og + " µm" : "—")}"
                + (p.CorOd is int c1 && p.CorOg is int c2 ? $" (TO corrigé {c1} / {c2})" : ""));
        cards.Add(new ResumeCard("Tonus et pachymétrie", pressureLines, pressure.Count));
        var injections = r.Entries.Where(e => e.Is("Injection") && e.Drug.Length > 0).ToList();
        var injectionLines = injections.GroupBy(e => e.Eye).OrderBy(g => g.Key)
            .Select(g => $"{EyeLabel(g.Key)} : " + string.Join(" · ", g.GroupBy(e => e.Drug).Select(d => $"{d.Key} {d.Count()}"))
                + (g.Select(e => e.Date).Where(d => d != null).Max() is DateTime last ? $" (dernière {last:dd/MM/yy})" : ""))
            .ToList();
        cards.Add(new ResumeCard("Injections", injectionLines, injections.Count));
        return cards;
    }

    public static string EyeLabel(ResumeEye eye) => eye switch { ResumeEye.Right => "OD", ResumeEye.Left => "OG", ResumeEye.Both => "ODG", _ => "Général" };

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max].TrimEnd() + "…";

    internal static string Normalize(string s)
    {
        var d = s.Replace("œ", "oe").Replace("Œ", "OE").Normalize(NormalizationForm.FormD);
        var b = new StringBuilder(d.Length);
        foreach (var c in d) if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) b.Append(char.ToLowerInvariant(c));
        return b.ToString();
    }
}
