using EyeChat.Fundus;

// Pachymétrie écrite par StudioV dans le texte de la consultation (valeurs fictives).
internal static class PachymetryChecks
{
    public static void Run(Action<bool, string> check, DateTime day)
    {
        var studio = "AV : 10/10\r\nPachymétrie :\r\nOD = 612 µm (TO Brute = 15)\r\nOG = 598 µm (TO Brute = 17)\r\nTonométrie : 14/15";
        var p = Pachymetry.Parse(studio);
        check(p is { Od: 612, Og: 598, ToOd: 15, ToOg: 17 }, "Pachymétrie au format StudioV, tonus brut compris");
        var corrected = Pachymetry.Parse("Pachymétrie :\nOD = 612 µm (TO Brute = 16) -> 14\nOG = 590 µm (TO Brute = 16) -> 15");
        check(corrected is { Od: 612, Og: 590, ToOd: 16, ToOg: 16, CorOd: 14, CorOg: 15 }, "TO corrigée « -> 14 » lue après le TO brut");
        check(p is { CorOd: null, CorOg: null }, "Sans « -> » : pas de TO corrigée");
        check(Pachymetry.Parse("Pachymétrie :\nOD = 612 µm (TO Brute = 16) → 14,5\nOG = 590 µm") is { CorOd: 14, CorOg: null }, "Flèche → et décimale acceptées");
        var withCor = Pachymetry.Latest(new[] { new FoConsultation("2", day, "", "Pachymétrie :\nOD = 612 µm (TO Brute = 16) -> 14\nOG = 590 µm (TO Brute = 16) -> 15") })!;
        check(withCor.RightCorrectedPressure == 14 && withCor.Summary.Contains("TO brute 16 → corrigée 14"), "TO corrigée dans le résumé");
        check(Pachymetry.Parse("PACHYMETRIE : OD 540 um OG 551") is { Od: 540, Og: 551, ToOd: null }, "Pachymétrie sur une ligne, sans accent ni tonus");
        check(Pachymetry.Parse("Pachy\nOD : 530\n\nOG : 533") is { Od: 530, Og: 533 }, "Pachy abrégé, ligne vide entre les yeux");
        check(Pachymetry.Parse("Réfraction OD -1.25 OG -1.00\nTO OD 16 OG 17") == null, "Sans titre Pachymétrie : rien");
        check(Pachymetry.Parse("Pachymétrie :\nTonométrie : OD 16 OG 17") == null, "Le bloc suivant n'est pas lu comme une pachymétrie");
        check(Pachymetry.Parse("Pachymétrie : à faire\nOD = 545 µm") == null, "Pachymétrie demandée mais non mesurée : rien");
        check(Pachymetry.Parse("Pachymétrie :\nOD = 1200 µm\nOG = 560 µm") is { Od: null, Og: 560 }, "Valeur impossible ignorée");

        var visits = new[]
        {
            new FoConsultation("10", day.AddYears(-2), "", studio),
            new FoConsultation("11", day.AddYears(-1), "Contrôle", "Pachymétrie :\nOD = 610 µm\nOG = 596 µm"),
            new FoConsultation("12", day.AddDays(-3), "RAS", "AV 10/10"),
        };
        var latest = Pachymetry.Latest(visits);
        check(latest is { ConsultationId: "11", RightMicrons: 610, LeftMicrons: 596 } && Pachymetry.All(visits).Count == 2, "La pachymétrie la plus récente est retenue");
        check(latest!.Summary.Contains("OD 610 µm") && latest.Summary.Contains("OG 596 µm"), "Résumé lisible");
        check(Pachymetry.Latest(new[] { new FoConsultation("1", day, "Pachymétrie :\nOD = 575 µm (TO Brute = 18)\nOG = 580 µm (TO Brute = 18)") }) is { RightRawPressure: 18 }, "Pachymétrie aussi lue dans Observation");
    }
}
