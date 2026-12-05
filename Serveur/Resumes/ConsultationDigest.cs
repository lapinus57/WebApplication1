using System.Text;
using System.Text.RegularExpressions;
using EyeChat.Fundus;

namespace ChatServeur.Resumes;

/// <summary>
/// Ce qui est utile au résumé dans le texte d'une consultation de StudioV (lecture seule). On ne garde que ce qu'on sait
/// reconnaître : tonus (avec ou sans traitement, corrigé), changement de traitement, constatations anormales (FO, LAF, Bio, OCT
/// d'un œil : « Papille normale », « Cristallin clair », « ras » sont retirés), conclusions « => ». Le reste (posologie,
/// « 1 Flacon », « QSP », intitulés d'examen seuls, examens normaux) est laissé de côté.
/// </summary>
public static class ConsultationDigest
{
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(200);
    private const RegexOptions I = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private static readonly Regex Tonus = new(@"\b(avec|sans)\s+traitement\b.*?\bTOD\s*-?\s*TOG\s*[:=]?\s*(\d{1,2})\s+(\d{1,2})\b", I, Limit);
    private static readonly Regex TonusBare = new(@"^\s*TOD\s*-?\s*TOG\s*[:=]?\s*(\d{1,2})\s+(\d{1,2})\b", I, Limit);
    private static readonly Regex Corrected = new(@"\brectifi\w*\s+[-+]?\d{1,2}\s+[-+]?\d{1,2}\s+(\d{1,2})\s+(\d{1,2})\b", I, Limit);
    private static readonly Regex Air = new(@"\b(par\s+air|tonom[eè]tre\s+[àa]\s+air|air)\b", I, Limit);
    private static readonly Regex Finding = new(
        @"^(FOD|FOG|FO\s+ODG?|FO\s+OG|LAF\s*(?:ODG|OD|OG)?|BIO\s*(?:ODG|OD|OG)?|OCT\s+(?:ODG|OD|OG))\s*[:=]\s*(.*)$", I, Limit);
    private static readonly Regex Normal = new(
        @"\b(papilles?|macula|champ\s+r[ée]tinien|p[ée]riph[ée]rie|r[ée]tine|vitr[ée]|cristallins?|corn[ée]e|chambre\s+ant[ée]rieure|segment\s+ant[ée]rieur|"
        + @"conjonctive|fond\s+d'?\s*(?:oeil|œil)|nerfs?\s+optiques?|vaisseaux|iris|angle)\s+(?:est\s+)?(normale?s?|ras|clairs?|saine?s?|transparente?s?|calme|ouvert)\b"
        + @"|\br\.?a\.?s\.?\b|\bnormale?s?\b", I, Limit);
    private static readonly Regex TreatmentVerb = new(@"\b(met|mettre|mis|arr[eê]t\w*|stop\w*|continue\w*|poursui\w*|remplac\w*|change\w*|ajout\w*|passe\w*|reprend\w*|sous)\b", I, Limit);
    private static readonly Regex Posology = new(@"\b(goutte|flacon|qsp|renouveler|au\s+coucher|le\s+matin|le\s+soir|pendant\s+\d+|bo[iî]te)\b", I, Limit);
    private static readonly Regex PachyHead = new(@"\bpachym[ée]trie\b|\bpachy\b", I, Limit);
    private static readonly Regex PachyLine = new(@"^\s*(OD|OG)\s*=.*(µm|microns?|TO\s+brute)", I, Limit);

    private static IEnumerable<string> DrugNames => ResumeView.Drugs.Concat(ResumeView.Drops);

    /// <summary>Texte retenu pour une consultation (vide : rien d'utile).</summary>
    /// <remarks>Textes Observation, REFRACTION et Ordonnance ; si le texte ne donne pas le tonus, les champs TOD et TOG.</remarks>
    public static string Of(FoConsultation c) => string.Join("\n", Candidates(c).Lines);

    /// <summary>
    /// Lignes retenues par les règles, et lignes restantes qu'elles n'ont su classer (ni retenues, ni écartées comme posologie,
    /// intitulé d'examen seul, réfraction…) : un modèle de langage local peut choisir parmi ces dernières, recopiées telles quelles.
    /// </summary>
    public static (List<string> Lines, List<string> Other) Candidates(FoConsultation c)
    {
        var (lines, other) = Analyze(string.Join("\n", new[] { c.Text, c.RefractionText, c.PrescriptionText }.Where(t => !string.IsNullOrWhiteSpace(t))));
        if (lines.Any(l => l.StartsWith("TO ", StringComparison.Ordinal))) return (lines, other);
        var tod = Pressure(c.Tod);
        var tog = Pressure(c.Tog);
        if (tod.Length > 0 || tog.Length > 0) lines.Insert(0, $"TO {(tod.Length > 0 ? tod : "?")} / {(tog.Length > 0 ? tog : "?")}");
        return (lines, other);
    }

    /// <summary>Valeur d'un champ TOD/TOG : un tonus plausible (5 à 70), sinon rien.</summary>
    private static string Pressure(string value)
    {
        var m = Regex.Match(value ?? "", @"^\s*(\d{1,2}(?:[.,]\d)?)\s*(?:mm\s*hg)?\s*$", I, Limit);
        return m.Success && double.TryParse(m.Groups[1].Value.Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v)
            && v is >= 5 and <= 70 ? m.Groups[1].Value : "";
    }

    public static string Of(string? text) => string.Join("\n", Analyze(text).Lines);

    private static (List<string> Lines, List<string> Other) Analyze(string? text)
    {
        var lines = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var output = new List<string>();
        var leftover = new List<string>();
        var prescribed = new List<string>();
        var treatment = new List<string>();
        var airMeasure = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            var line = Squeeze(raw);
            if (line.Length == 0) continue;
            if (Air.IsMatch(line) && Regex.IsMatch(line, @"\b(tonus|mesur|tonom)", I, Limit)) airMeasure = true;

            // Pachymétrie : déjà reprise à part (une ligne par consultation).
            if (PachyHead.IsMatch(line))
            {
                while (i + 1 < lines.Length && PachyLine.IsMatch(lines[i + 1])) i++;
                continue;
            }

            var tonus = Tonus.Match(line);
            var bare = tonus.Success ? Match.Empty : TonusBare.Match(line);
            if (tonus.Success || bare.Success)
            {
                var (od, og) = tonus.Success ? (tonus.Groups[2].Value, tonus.Groups[3].Value) : (bare.Groups[1].Value, bare.Groups[2].Value);
                var to = $"TO {od} / {og}" + (tonus.Success ? (tonus.Groups[1].Value.Equals("avec", StringComparison.OrdinalIgnoreCase) ? " sous traitement" : " sans traitement") : "");
                if (i + 1 < lines.Length && Corrected.Match(lines[i + 1]) is { Success: true } cor)
                {
                    to += $", corrigé {cor.Groups[1].Value} / {cor.Groups[2].Value}";
                    i++;
                }
                if (airMeasure) to += " (air)";
                output.Add(to);
                continue;
            }
            if (Corrected.Match(line) is { Success: true } alone) { output.Add($"TO corrigé {alone.Groups[1].Value} / {alone.Groups[2].Value}"); continue; }

            var drugs = DrugNames.Where(d => Regex.IsMatch(line, @"\b" + Regex.Escape(d) + @"\b", I, Limit)).ToList();
            if (drugs.Count > 0)
            {
                if (TreatmentVerb.IsMatch(line) && !Posology.IsMatch(line)) treatment.Add(line);
                else if (!Posology.IsMatch(line) || line.Length < 30) prescribed.AddRange(drugs);
                continue;
            }

            var finding = Finding.Match(line);
            if (finding.Success)
            {
                var parts = new List<string>();
                Keep(parts, finding.Groups[2].Value);
                // Lignes suivantes en retrait (ou entre parenthèses) : même examen.
                while (i + 1 < lines.Length && Continues(lines[i + 1])) Keep(parts, lines[++i]);
                if (parts.Count > 0) output.Add(Label(finding.Groups[1].Value) + " : " + Join(parts));
                continue;
            }

            if (line.StartsWith("=>", StringComparison.Ordinal) || line.StartsWith("→", StringComparison.Ordinal))
            {
                var body = new StringBuilder(line.TrimStart('=', '>', '→', ' '));
                while (i + 1 < lines.Length && Continues(lines[i + 1]))
                {
                    var next = Squeeze(lines[++i]);
                    if (!IsNormalOnly(next)) body.Append(", ").Append(next);
                }
                if (body.Length > 0) output.Add("=> " + body);
                continue;
            }
            if (!Noise(line)) leftover.Add(line);
        }
        var head = new List<string>();
        if (treatment.Count > 0) head.Add("Traitement : " + string.Join(" ; ", treatment.Distinct(StringComparer.OrdinalIgnoreCase)));
        var others = prescribed.Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(d => !treatment.Any(t => t.Contains(d, StringComparison.OrdinalIgnoreCase))).ToList();
        if (others.Count > 0) head.Add("Ordonnance : " + string.Join(", ", others));
        // Tonus en tête, puis traitement, constatations et conclusions dans l'ordre du texte.
        var tonusLines = output.Where(o => o.StartsWith("TO ", StringComparison.Ordinal)).ToList();
        return (tonusLines.Concat(head).Concat(output.Except(tonusLines)).Distinct().ToList(), leftover.Distinct().ToList());
    }

    private static readonly Regex ExamLabel = new(
        @"^(OCT|MDT|FO|LAF|BIO|CV|CHAMP\s+VISUEL|ANGIO\w*|R[ÉE]TINO\w*|BIOM[ÉE]TRIE|TOPO\w*|CONTR[ÔO]LE(\s+\w+)?|TONUS(\s+MESUR\w*)?(\s+PAR\s+\w+)?|MESURE\s+PAR\s+.*|"
        + @"OCT\s+[A-Z+ ,]*|SANS\s+DILAT\w*|DILATATION|A\s+RENOUVELER.*|QSP.*)$", I, Limit);
    private static readonly Regex Refraction = new(
        @"^((OD|OG|ODG)\s*[:=]?\s*)?[+-]?\d{1,2}[.,]\d{2}\b|\b(VL|VP|ADD|AV|lunettes?|verres?|progressifs?|lentilles?)\b.*\d", I, Limit);

    /// <summary>Ligne sans intérêt pour le résumé, sans avoir besoin du modèle : posologie, intitulé d'examen seul, réfraction.</summary>
    private static bool Noise(string line) =>
        line.Length < 3 || Posology.IsMatch(line) || ExamLabel.IsMatch(line) || Refraction.IsMatch(line) || !line.Any(char.IsLetter);

    private static string Squeeze(string s) => Regex.Replace(s, @"[ \t ]+", " ", RegexOptions.None, Limit).Trim();

    private static bool Continues(string next) =>
        next.Length > 0 && (char.IsWhiteSpace(next[0]) || next.TrimStart().StartsWith("(", StringComparison.Ordinal))
        && Squeeze(next).Length > 0 && !Finding.IsMatch(Squeeze(next)) && !Squeeze(next).StartsWith("=>", StringComparison.Ordinal);

    /// <summary>Retire les mentions normales ; garde le reste s'il dit encore quelque chose.</summary>
    private static void Keep(List<string> parts, string text)
    {
        var rest = Squeeze(Normal.Replace(text, " "));
        rest = Regex.Replace(rest, @"^[\s,;.:\-]+|[\s,;.\-]+$", "", RegexOptions.None, Limit);
        rest = Regex.Replace(rest, @"\(\s*", "(", RegexOptions.None, Limit);
        rest = Regex.Replace(rest, @"\s*\)", ")", RegexOptions.None, Limit);
        if (rest.Any(char.IsLetterOrDigit) && !Regex.IsMatch(rest, @"^(et|ou|avec|sans|en)$", I, Limit)) parts.Add(rest);
    }

    private static bool IsNormalOnly(string text)
    {
        var parts = new List<string>();
        Keep(parts, text);
        return parts.Count == 0;
    }

    private static string Join(List<string> parts)
    {
        var b = new StringBuilder(parts[0]);
        foreach (var p in parts.Skip(1))
            b.Append(p.StartsWith("(", StringComparison.Ordinal) || Regex.IsMatch(p, @"^(et|ou)\b", I, Limit) ? " " : ", ").Append(p);
        return b.ToString();
    }

    private static string Label(string header)
    {
        var h = Squeeze(header).ToUpperInvariant();
        return h.StartsWith("BIO", StringComparison.Ordinal) ? "Bio" + h[3..] : h;
    }
}
