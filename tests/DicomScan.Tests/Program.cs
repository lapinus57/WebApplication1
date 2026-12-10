// Vérifie l'outil tools/DicomScan sur des fichiers DICOM fictifs : la structure est décrite,
// et le rapport ne contient ni nom, ni identifiant, ni date, ni valeur de mesure.
using System.IO.Compression;
using System.Text;
using DicomScan;
using FellowOakDicom;

int checks = 0;
void Check(bool condition, string message)
{
    if (!condition) throw new Exception("ÉCHEC : " + message);
    checks++;
}

// Nom de dossier sans chiffres : il figure dans le rapport, et un GUID pouvait contenir « 141 » ou « 2026 » (échec au hasard).
var folder = Path.Combine(Path.GetTempPath(), "dicomscan-tests-" + new string(Guid.NewGuid().ToString("N").Select(c => (char)(char.IsDigit(c) ? 'g' + (c - '0') : c)).ToArray()));
Directory.CreateDirectory(Path.Combine(folder, "sous-dossier"));
try
{
    DicomDataset Patient(DicomUID sop, string modality) => new()
    {
        { DicomTag.SOPClassUID, sop },
        { DicomTag.SOPInstanceUID, DicomUID.Generate() },
        { DicomTag.StudyInstanceUID, DicomUID.Generate() },
        { DicomTag.SeriesInstanceUID, DicomUID.Generate() },
        { DicomTag.PatientName, "ZORGLUB^Hortense" },
        { DicomTag.PatientID, "987654" },
        { DicomTag.PatientBirthDate, "19410612" },
        { DicomTag.StudyDate, "20261204" },
        { DicomTag.Modality, modality },
        { DicomTag.Manufacturer, "TOPCON" },
        { DicomTag.ManufacturerModelName, "Maestro2" },
        { DicomTag.SoftwareVersions, "2.0.7" },
        { DicomTag.InstitutionName, "Cabinet Quelconque" },
    };

    // 1. Rapport PDF encapsulé : un libellé en clair, un autre dans un flux compressé, le nom du patient dans le texte.
    byte[] Flate(string text)
    {
        using var output = new MemoryStream();
        using (var z = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true)) z.Write(Encoding.Latin1.GetBytes(text));
        return output.ToArray();
    }
    var pdf = new MemoryStream();
    void Write(string s) => pdf.Write(Encoding.Latin1.GetBytes(s));
    Write("%PDF-1.4\n1 0 obj << /Type /Pages /Count 1 >> endobj\n2 0 obj << /Type /Page >> endobj\n");
    Write("3 0 obj << /Length 60 >>\nstream\nBT (Name: ZORGLUB Hortense) Tj (Average Thickness) Tj (208.9) Tj ET\nendstream\nendobj\n");
    var compressed = Flate("BT (RNFL) Tj (Superior) Tj (141) Tj (Cup Area) Tj ET");
    Write($"4 0 obj << /Length {compressed.Length} /Filter /FlateDecode >>\nstream\n");
    pdf.Write(compressed);
    Write("\nendstream\nendobj\n%%EOF");
    var report = Patient(DicomUID.EncapsulatedPDFStorage, "DOC");
    report.Add(DicomTag.MIMETypeOfEncapsulatedDocument, "application/pdf");
    report.Add(DicomTag.DocumentTitle, "Radial Report ZORGLUB 04/12/2026");
    report.Add(DicomTag.EncapsulatedDocument, pdf.ToArray());
    new DicomFile(report).Save(Path.Combine(folder, "rapport.dcm"));

    // 2. Compte rendu structuré : une mesure d'épaisseur avec sa valeur.
    DicomDataset Code(string value, string meaning) => new() { { DicomTag.CodeValue, value }, { DicomTag.CodingSchemeDesignator, "99TEST" }, { DicomTag.CodeMeaning, meaning } };
    var num = new DicomDataset
    {
        { DicomTag.ValueType, "NUM" },
        new DicomSequence(DicomTag.ConceptNameCodeSequence, Code("CST", "Central subfield thickness")),
        new DicomSequence(DicomTag.MeasuredValueSequence, new DicomDataset
        {
            { DicomTag.NumericValue, "263" },
            new DicomSequence(DicomTag.MeasurementUnitsCodeSequence, new DicomDataset { { DicomTag.CodeValue, "um" }, { DicomTag.CodingSchemeDesignator, "UCUM" }, { DicomTag.CodeMeaning, "micrometer" } }),
        }),
    };
    var sr = Patient(DicomUID.ComprehensiveSRStorage, "SR");
    sr.Add(DicomTag.ValueType, "CONTAINER");
    sr.Add(new DicomSequence(DicomTag.ContentSequence, num));
    sr.Add(DicomTag.SeriesDescription, "Macula 3D ZORGLUB 987654");
    new DicomFile(sr).Save(Path.Combine(folder, "sous-dossier", "mesures"));

    // 3. Coupes OCT avec données privées du fabricant (valeurs d'épaisseur dedans), œil gauche, deux fichiers.
    for (int i = 0; i < 2; i++)
    {
        var oct = Patient(DicomUID.OphthalmicTomographyImageStorage, "OPT");
        oct.Add(DicomTag.ImageLaterality, "L");
        oct.Add(DicomTag.Rows, (ushort)4);
        oct.Add(DicomTag.Columns, (ushort)8);
        oct.Add(DicomTag.NumberOfFrames, "12");
        oct.Add(DicomTag.ImageType, "ORIGINAL", "PRIMARY");
        oct.Add(DicomTag.PixelData, new byte[32 * 12]);
        var tag = oct.GetPrivateTag(new DicomTag(0x0029, 0x0001, "TOPCON_OCT_TEST"));
        oct.Add(new DicomFloatingPointSingle(tag, 263.5f, 241.0f, 198.25f));
        new DicomFile(oct).Save(Path.Combine(folder, $"oct{i}.dcm"));
    }
    File.WriteAllText(Path.Combine(folder, "lisezmoi.txt"), "pas du DICOM");

    var (files, notDicom, unreadable) = Inspector.ScanFolder(folder);
    Check(files.Count == 4 && notDicom == 1 && unreadable == 0, $"4 fichiers DICOM (dont un sans extension), 1 autre : {files.Count}/{notDicom}/{unreadable}");
    var text = Inspector.Report(files, notDicom, unreadable, Path.GetFileName(folder));
    Console.WriteLine(text);

    Check(text.Contains("Encapsulated PDF Storage") && text.Contains("Ophthalmic Tomography Image Storage") && text.Contains("Comprehensive SR Storage"), "Types d'objets nommés");
    Check(text.Contains("TOPCON · Maestro2 · 2.0.7"), "Appareil et version");
    Check(text.Contains("=== Type 1 : 2 fichier(s) ===") && text.Contains("L ×2") && text.Contains("8×4") && text.Contains("12 à 12 image(s)"), "Coupes OCT regroupées, œil et taille");
    Check(text.Contains("1 page(s), texte présent") && text.Contains("Average Thickness") && text.Contains("RNFL") && text.Contains("Cup Area"), "PDF : libellés lus en clair et dans le flux compressé");
    Check(text.Contains("Central subfield thickness [um]"), "SR : nom et unité de la mesure");
    Check(text.Contains("Données privées « TOPCON_OCT_TEST »") && text.Contains("FL"), "Données privées du fabricant signalées");
    Check(text.Contains("Radial Report *** #") && text.Contains("Macula 3D *** ***"), "Titres libres : nom et numéros masqués");
    Check(text.Contains("PatientName") && text.Contains("NumericValue"), "Noms des champs présents (sans leur valeur)");

    foreach (var secret in new[] { "ZORGLUB", "Hortense", "987654", "1941", "19410612", "20261204", "2026", "04/12", "263", "208.9", "141", "241", "198", "Quelconque" })
        Check(!text.Contains(secret, StringComparison.OrdinalIgnoreCase), "Le rapport ne contient pas « " + secret + " »");

    // Un fichier glissé seul (le nom du fichier contient le nom du patient : il ne doit pas apparaître).
    var named = Path.Combine(folder, "1162_ZORGLUB_Hortense_L_04122026_163854_001.dcm");
    File.Copy(Path.Combine(folder, "oct0.dcm"), named);
    var one = Inspector.Scan(new[] { named });
    var oneText = Inspector.Report(one.Files, one.NotDicom, one.Unreadable, "1 fichier(s) choisi(s)");
    Check(one.Files.Count == 1 && oneText.Contains("Ophthalmic Tomography") && !oneText.Contains("ZORGLUB") && !oneText.Contains("1162"), "Fichier seul accepté, nom du fichier absent du rapport");
    Check(Inspector.SplitPaths("\"E:\\a b\\x.dcm\" \"E:\\a b\\y.dcm\"").SequenceEqual(new[] { "E:\\a b\\x.dcm", "E:\\a b\\y.dcm" })
        && Inspector.SplitPaths("E:\\test\\new 2").Single() == "E:\\test\\new 2", "Chemins glissés : guillemets, plusieurs fichiers, espaces");

    // Fichier abîmé (préambule DICOM puis un champ tronqué) au nom du patient : raison donnée, sans le nom.
    var broken = Path.Combine(folder, "1162_ZORGLUB_Hortense_R_04122026_001.dcm");
    var bytes = File.ReadAllBytes(Path.Combine(folder, "oct0.dcm"));
    File.WriteAllBytes(broken, bytes.Take(132).Concat(new byte[] { 0x02, 0x00, 0x10, 0x00, 0x55, 0x49, 0xFF, 0x7F, 0x31 }).ToArray());
    var withBroken = Inspector.Scan(new[] { broken, named });
    var brokenText = Inspector.Report(withBroken.Files, withBroken.NotDicom, withBroken.Unreadable, "2 fichier(s) choisi(s)");
    Console.WriteLine(brokenText.Split('\n').Take(6).Aggregate((a, b) => a + "\n" + b));
    Check(withBroken.Unreadable == 1 && brokenText.Contains("Fichiers illisibles :") && brokenText.Contains("« DICM » présent") && brokenText.Contains("< 1 Mo"),
        "Fichier illisible : raison, signature et taille");
    Check(!brokenText.Contains("ZORGLUB") && !brokenText.Contains("Hortense") && !brokenText.Contains("1162") && !brokenText.Contains("04122026"), "Raison sans nom de fichier");

    Check(Inspector.Clean("OCT ZORGLUB 12/03/2024 n°4567", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "zorglub" }, numbers: true) == "OCT *** # n°#", "Nettoyage d'un texte libre");
}
finally
{
    Directory.Delete(folder, recursive: true);
}

Console.WriteLine($"{checks} vérifications réussies.");
