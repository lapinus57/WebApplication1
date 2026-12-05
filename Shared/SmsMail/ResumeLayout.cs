using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace EyeChat.SmsMail;

/// <summary>Sorte de ligne, pour la mise en forme du résumé sur les postes.</summary>
public enum ResumeLineKind { Normal, Treatment, FollowUp }

/// <summary>Une partie d'une ligne du résumé : un œil (« OD », « OG », « ODG » ou vide), son titre et ses lignes.</summary>
public sealed record ResumePart(string Eye, string Title, List<(string Text, ResumeLineKind Kind)> Lines);

/// <summary>
/// Découpe le texte d'une ligne du résumé pour l'afficher lisiblement : une partie par œil (« OD : … », « OG : … »), retraits
/// et « / » de début de ligne retirés, suivis (« Sera revue… ») et traitements (IVT, anti-VEGF, laser…) repérés.
/// Le texte enregistré n'est pas modifié.
/// </summary>
public static class ResumeLayout
{
    private static readonly Regex EyeHead = new(@"^(ODG|OD|OG)\s*[:=]\s*(.*)$", RegexOptions.Compiled);
    private static readonly Regex FollowUp = new(
        @"^(=>\s*)?(sera\s+revu|a\s+revoir|à\s+revoir|merci\s+de\s+revoir|revoir|refaire|rdv|prochain\s+(rdv|contr[ôo]le)|contr[ôo]le\s+(dans|à|ds)|revue?\s+(dans|à|ds))",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Treatment = new(
        @"\b(IVT|injection|inj\.?|EYLEA|LUCENTIS|VABYSMO|BEOVU|AVASTIN|OZURDEX|ILUVIEN|aflibercept|ranibizumab|faricimab|laser|PPR|photocoagulation|SLT|YAG|iridotomie|chirurgie|opér[ée]e?|phaco|vitrectomie|trab[ée]culectomie|traitée?s?\s+ce\s+jour|traitement\s*:|TRUSOPT|MONOPROST|XALATAN|LUMIGAN|TRAVATAN|GANFORT|COSOPT|AZOPT|COMBIGAN|ALPHAGAN|SIMBRINZA|TIMOPTOL|DUOTRAV|XALACOM|TAPTIQOM|SAFLUTAN|DIAMOX)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static List<ResumePart> Parts(string text)
    {
        var parts = new List<ResumePart>();
        ResumePart? current = null;
        foreach (var raw in (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = Clean(raw);
            if (line.Length == 0) continue;
            var head = EyeHead.Match(line);
            if (head.Success)
            {
                current = new ResumePart(head.Groups[1].Value, head.Groups[2].Value.Trim(), new());
                parts.Add(current);
                continue;
            }
            if (current == null) { current = new ResumePart("", "", new()); parts.Add(current); }
            current.Lines.Add((line, KindOf(line)));
        }
        return parts;
    }

    public static ResumeLineKind KindOf(string line) =>
        FollowUp.IsMatch(line) ? ResumeLineKind.FollowUp : Treatment.IsMatch(line) ? ResumeLineKind.Treatment : ResumeLineKind.Normal;

    /// <summary>Retraits, espaces multiples et « / » de début de ligne (séparateurs de StudioV) retirés.</summary>
    public static string Clean(string line)
    {
        var t = Regex.Replace(line, @"[ \t ]+", " ").Trim();
        while (t.StartsWith("/", StringComparison.Ordinal)) t = t[1..].TrimStart();
        return t;
    }
}
