using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace EyeChat.Fundus;

/// <summary>Pachymétrie relevée dans une consultation (µm), avec le tonus brut noté à côté s'il y en a un.</summary>
public sealed record PachymetryReading(DateTime Date, string ConsultationId, int? RightMicrons, int? LeftMicrons, int? RightRawPressure, int? LeftRawPressure,
    int? RightCorrectedPressure = null, int? LeftCorrectedPressure = null)
{
    public string Summary =>
        $"OD {Eye(RightMicrons, RightRawPressure, RightCorrectedPressure)} · OG {Eye(LeftMicrons, LeftRawPressure, LeftCorrectedPressure)} (le {Date:dd/MM/yyyy})";

    private static string Eye(int? microns, int? pressure, int? corrected) =>
        (microns is int m ? m + " µm" : "—")
        + (pressure is int p ? $" (TO brute {p}{(corrected is int c ? $" → corrigée {c}" : "")})" : corrected is int k ? $" (TO corrigée {k})" : "");
}

/// <summary>
/// Lit la pachymétrie écrite par StudioV dans le texte REFRACTION (ou Observation) d'une consultation :
/// <code>
/// Pachymétrie :
/// OD = 674 µm (TO Brute = 16)
/// OG = 584 µm (TO Brute = 16) -> 14      (« -> 14 » : TO corrigée, facultatif)
/// </code>
/// Rien n'est écrit dans la base : lecture seule du texte déjà lu.
/// </summary>
public static class Pachymetry
{
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(250);
    private static readonly Regex Header = new(@"pachym[ée]trie|pachy\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Limit);
    // « OD = 674 µm (TO Brute = 16) » ; tolère « OD : 674 », « OD 674 um », sans le tonus.
    private static readonly Regex EyeLine = new(
        @"\b(?<eye>OD|OG)\s*[:=]?\s*(?<um>\d{3})(?:[.,]\d+)?\s*(?:µm|μm|um|microns?)?(?:\s*\(\s*TO\s*brute?\s*[:=]?\s*(?<to>\d{1,2})(?:[.,]\d+)?\s*\))?(?:\s*(?:->|-->|→|=>)\s*(?<cor>\d{1,2})(?:[.,]\d+)?)?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Limit);

    /// <summary>Pachymétrie d'un texte, ou null s'il n'y en a pas. Seules les lignes OD/OG qui suivent le titre « Pachymétrie » comptent.</summary>
    public static (int? Od, int? Og, int? ToOd, int? ToOg, int? CorOd, int? CorOg)? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var header = Header.Match(text);
        if (!header.Success) return null;

        int? od = null, og = null, toOd = null, toOg = null, corOd = null, corOg = null;
        // Le reste de la ligne du titre (« Pachymétrie : OD 545 OG 552 ») puis les quelques lignes suivantes.
        foreach (var line in text[(header.Index + header.Length)..].Split('\n').Select(l => l.Trim().TrimStart(':').Trim()).Where(l => l.Length > 0).Take(4))
        {
            var matches = EyeLine.Matches(line);
            if (matches.Count == 0) break; // une autre rubrique commence (« Tonométrie », « Kérato »…)
            foreach (Match m in matches)
            {
                int um = int.Parse(m.Groups["um"].Value, CultureInfo.InvariantCulture);
                if (um < 300 || um > 900) continue; // pas une épaisseur de cornée plausible
                int? to = m.Groups["to"].Success ? int.Parse(m.Groups["to"].Value, CultureInfo.InvariantCulture) : null;
                int? cor = m.Groups["cor"].Success ? int.Parse(m.Groups["cor"].Value, CultureInfo.InvariantCulture) : null;
                if (m.Groups["eye"].Value.Equals("OD", StringComparison.OrdinalIgnoreCase)) { od ??= um; toOd ??= to; corOd ??= cor; }
                else { og ??= um; toOg ??= to; corOg ??= cor; }
            }
            if (od != null && og != null) break;
        }
        return od == null && og == null ? null : (od, og, toOd, toOg, corOd, corOg);
    }

    /// <summary>Toutes les pachymétries trouvées dans les consultations, de la plus récente à la plus ancienne.</summary>
    public static IReadOnlyList<PachymetryReading> All(IEnumerable<FoConsultation> consultations) => consultations
        .Select(c => (c, p: Parse(c.RefractionText) ?? Parse(c.Text)))
        .Where(x => x.p != null)
        .Select(x => new PachymetryReading(x.c.Date, x.c.Id, x.p!.Value.Od, x.p.Value.Og, x.p.Value.ToOd, x.p.Value.ToOg, x.p.Value.CorOd, x.p.Value.CorOg))
        .OrderByDescending(r => r.Date).ThenByDescending(r => r.ConsultationId, StringComparer.Ordinal)
        .ToList();

    /// <summary>La pachymétrie la plus récente (une recopie dans une consultation suivante donne la même valeur).</summary>
    public static PachymetryReading? Latest(IEnumerable<FoConsultation> consultations) => All(consultations).FirstOrDefault();
}
