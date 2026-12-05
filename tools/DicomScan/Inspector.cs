using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using FellowOakDicom;

namespace DicomScan;

/// <summary>Structure d'un fichier DICOM, sans aucune valeur patient ni mesure.</summary>
public sealed class FileSummary
{
    public string SopClass { get; set; } = "";
    public string Modality { get; set; } = "";
    public string Manufacturer { get; set; } = "";
    public string Model { get; set; } = "";
    public string Software { get; set; } = "";
    public string SeriesDescription { get; set; } = "";
    public string DocumentTitle { get; set; } = "";
    public string ImageType { get; set; } = "";
    public string Laterality { get; set; } = "";
    public int Frames { get; set; }
    public string PixelSize { get; set; } = "";
    public bool HasPixels { get; set; }
    public string EncapsulatedMime { get; set; } = "";
    public long EncapsulatedBytes { get; set; }
    public PdfSummary? Pdf { get; set; }
    /// <summary>Noms des mesures d'un compte rendu structuré (SR) et leur unité — jamais la valeur.</summary>
    public SortedSet<string> Measurements { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Créateur privé → nombre de champs et taille (données propres au fabricant).</summary>
    public SortedDictionary<string, (int Count, long Bytes, SortedSet<string> Vrs)> Private { get; } = new(StringComparer.OrdinalIgnoreCase);
    public SortedSet<string> Keywords { get; } = new(StringComparer.Ordinal);

    public string GroupKey => string.Join("|", SopClass, Modality, Manufacturer, Model, Software, SeriesDescription, DocumentTitle, ImageType);
}

/// <summary>Ce qu'on sait d'un PDF encapsulé sans en extraire le texte (qui contient le nom du patient).</summary>
public sealed record PdfSummary(int Pages, bool HasText, IReadOnlyList<string> ReadableLabels);

public static class Inspector
{
    static Inspector()
    {
        // Les exports d'appareils ont souvent des valeurs hors norme (texte trop long, nombre mal formé) :
        // on lit quand même au lieu de rejeter le fichier.
        new DicomSetupBuilder().SkipValidation().Build();
    }

    /// <summary>Raison de chaque fichier illisible (sans nom de fichier) → nombre de fichiers.</summary>
    public static SortedDictionary<string, int> LastUnreadable { get; } = new(StringComparer.Ordinal);

    /// <summary>Libellés des rapports Topcon : leur présence en clair dit si les chiffres pourront être lus dans le PDF.</summary>
    public static readonly string[] KnownLabels =
    {
        "Average Thickness", "Total Thickness", "Retinal thickness", "ETDRS", "RNFL", "Superior", "Inferior",
        "Cup Area", "Disc Area", "Rim Area", "C/D", "Cup Volume", "Image Quality", "Central", "Symmetry",
    };

    private static readonly DicomTag[] PatientTags =
    {
        DicomTag.PatientName, DicomTag.PatientID, DicomTag.OtherPatientIDsRETIRED, DicomTag.PatientBirthDate,
        DicomTag.AccessionNumber, DicomTag.ReferringPhysicianName, DicomTag.OperatorsName, DicomTag.PerformingPhysicianName,
        DicomTag.InstitutionName, DicomTag.InstitutionAddress, DicomTag.StudyID,
    };

    /// <summary>Lit tous les fichiers d'un dossier (sous-dossiers compris), en lecture seule.</summary>
    public static (List<FileSummary> Files, int NotDicom, int Unreadable) ScanFolder(string folder, Action<int>? progress = null, int max = 20000) =>
        Scan(new[] { folder }, progress, max);

    /// <summary>Lit des dossiers et/ou des fichiers (ce qu'on a glissé dans la fenêtre), en lecture seule.</summary>
    public static (List<FileSummary> Files, int NotDicom, int Unreadable) Scan(IEnumerable<string> paths, Action<int>? progress = null, int max = 20000)
    {
        var files = new List<FileSummary>();
        int notDicom = 0, unreadable = 0, seen = 0;
        LastUnreadable.Clear();
        var all = paths.SelectMany(p => Directory.Exists(p)
            ? Directory.EnumerateFiles(p, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
            : File.Exists(p) ? new[] { p } : Array.Empty<string>());
        foreach (var path in all.Take(max))
        {
            if (++seen % 50 == 0) progress?.Invoke(seen);
            if (!LooksLikeDicom(path)) { notDicom++; continue; }
            if (Path.GetFileName(path).Equals("DICOMDIR", StringComparison.OrdinalIgnoreCase)) { notDicom++; continue; }
            Exception? error = null;
            // Lecture normale, puis sans les gros champs (images), puis sans l'image : un champ mal formé ne doit pas tout bloquer.
            foreach (var option in new[] { FileReadOption.ReadLargeOnDemand, FileReadOption.SkipLargeTags })
            {
                try
                {
                    var file = DicomFile.Open(path, option);
                    files.Add(Inspect(file.Dataset));
                    error = null;
                    break;
                }
                catch (Exception ex) { error ??= ex; }
            }
            if (error != null)
            {
                unreadable++;
                var reason = Describe(error, path);
                LastUnreadable[reason] = LastUnreadable.TryGetValue(reason, out var n) ? n + 1 : 1;
            }
        }
        return (files, notDicom, unreadable);
    }

    /// <summary>
    /// Chemins tapés ou glissés dans la console : un ou plusieurs, entre guillemets ou non
    /// (« "E:\a b\x.dcm" "E:\a b\y.dcm" »). Un chemin sans guillemets peut contenir des espaces.
    /// </summary>
    public static List<string> SplitPaths(string line)
    {
        line = line.Trim();
        if (line.Length == 0) return new();
        if (!line.Contains('"')) return new() { line };
        return System.Text.RegularExpressions.Regex.Matches(line, "\"([^\"]+)\"|(\\S+)")
            .Select(m => (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Trim()).Where(p => p.Length > 0).ToList();
    }

    /// <summary>
    /// Raison d'un échec de lecture, sans le nom ni le chemin du fichier (ils contiennent le nom du patient) :
    /// type d'erreur, message nettoyé, signature du fichier (« DICM » présent ou non, premiers octets) et taille.
    /// </summary>
    internal static string Describe(Exception error, string path)
    {
        var words = new HashSet<string>(Regex.Split(Path.GetFileNameWithoutExtension(path), @"[\s_.,;-]+").Where(w => w.Length >= 2), StringComparer.OrdinalIgnoreCase);
        var message = (error.InnerException ?? error).Message.Replace(path, "<fichier>").Replace(Path.GetFileName(path), "<fichier>");
        message = Regex.Replace(message, @"[A-Za-z]:\\[^\s'""]+|/[^\s'""]+/[^\s'""]+", "<chemin>");
        message = Clean(message, words, numbers: false);
        message = Regex.Replace(message, @"\d{5,}", "#");
        // Les valeurs citées dans un message (« Content "DUPONT" does not validate… ») peuvent être des données patient.
        message = Regex.Replace(message, @"""[^""]*""|'[^']*'|«[^»]*»|\[[^\]]*\]", "«…»");
        if (message.Length > 160) message = message[..160] + "…";
        string signature;
        long size = 0;
        try
        {
            using var stream = File.OpenRead(path);
            size = stream.Length;
            var head = new byte[132];
            int read = stream.Read(head, 0, head.Length);
            signature = read == 132 && Encoding.ASCII.GetString(head, 128, 4) == "DICM" ? "« DICM » présent"
                : "début " + string.Concat(head.Take(Math.Min(read, 8)).Select(b => b is >= 0x20 and < 0x7F ? ((char)b).ToString() : "."));
        }
        catch (Exception) { signature = "fichier non lisible"; }
        var bucket = size switch { < 1024 * 1024 => "< 1 Mo", < 10 * 1024 * 1024 => "1 à 10 Mo", < 100 * 1024 * 1024 => "10 à 100 Mo", _ => "> 100 Mo" };
        return $"{(error.InnerException ?? error).GetType().Name} : {message} ({signature}, {bucket})";
    }

    /// <summary>Fichier DICOM : « DICM » à l'octet 128, ou extension .dcm (anciens fichiers sans préambule).</summary>
    private static bool LooksLikeDicom(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var buffer = new byte[132];
            if (stream.Read(buffer, 0, 132) == 132 && Encoding.ASCII.GetString(buffer, 128, 4) == "DICM") return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        return Path.GetExtension(path).Equals(".dcm", StringComparison.OrdinalIgnoreCase);
    }

    public static FileSummary Inspect(DicomDataset ds)
    {
        var sensitive = SensitiveWords(ds);
        var s = new FileSummary
        {
            SopClass = SopName(ds),
            Modality = Text(ds, DicomTag.Modality),
            Manufacturer = Clean(Text(ds, DicomTag.Manufacturer), sensitive),
            Model = Clean(Text(ds, DicomTag.ManufacturerModelName), sensitive),
            Software = Clean(Text(ds, DicomTag.SoftwareVersions), sensitive),
            SeriesDescription = Clean(Text(ds, DicomTag.SeriesDescription), sensitive, numbers: true),
            DocumentTitle = Clean(Text(ds, DicomTag.DocumentTitle), sensitive, numbers: true),
            ImageType = Clean(Text(ds, DicomTag.ImageType), sensitive),
            Laterality = FirstNonEmpty(Text(ds, DicomTag.ImageLaterality), Text(ds, DicomTag.Laterality)) is var l && l is "R" or "L" or "B" or "U" ? l : (l.Length > 0 ? "?" : ""),
            Frames = ds.TryGetSingleValue(DicomTag.NumberOfFrames, out int frames) ? frames : ds.Contains(DicomTag.PixelData) ? 1 : 0,
            HasPixels = ds.Contains(DicomTag.PixelData),
        };
        if (ds.TryGetSingleValue(DicomTag.Rows, out ushort rows) && ds.TryGetSingleValue(DicomTag.Columns, out ushort cols)) s.PixelSize = $"{cols}×{rows}";

        if (ds.Contains(DicomTag.EncapsulatedDocument))
        {
            s.EncapsulatedMime = Text(ds, DicomTag.MIMETypeOfEncapsulatedDocument);
            var bytes = ds.GetDicomItem<DicomElement>(DicomTag.EncapsulatedDocument)?.Buffer?.Data ?? Array.Empty<byte>();
            s.EncapsulatedBytes = bytes.Length;
            if (s.EncapsulatedMime.Contains("pdf", StringComparison.OrdinalIgnoreCase) || StartsWith(bytes, "%PDF")) s.Pdf = InspectPdf(bytes);
        }

        Walk(ds, s, 0);
        return s;
    }

    private static void Walk(DicomDataset ds, FileSummary s, int depth)
    {
        if (depth > 12) return;
        // Mesure d'un compte rendu structuré : nom de la mesure (CodeMeaning) et unité, jamais la valeur.
        if (Text(ds, DicomTag.ValueType) is "NUM" && ds.TryGetSequence(DicomTag.ConceptNameCodeSequence, out var concept) && concept.Items.Count > 0)
        {
            var name = Text(concept.Items[0], DicomTag.CodeMeaning);
            var unit = "";
            if (ds.TryGetSequence(DicomTag.MeasuredValueSequence, out var measured) && measured.Items.Count > 0
                && measured.Items[0].TryGetSequence(DicomTag.MeasurementUnitsCodeSequence, out var units) && units.Items.Count > 0)
                unit = Text(units.Items[0], DicomTag.CodeValue);
            if (name.Length > 0) s.Measurements.Add(unit.Length > 0 ? $"{name} [{unit}]" : name);
        }

        var creators = new Dictionary<(ushort Group, byte Block), string>();
        foreach (var item in ds)
        {
            var tag = item.Tag;
            if (tag.IsPrivate)
            {
                if (tag.Element is >= 0x10 and <= 0xFF)
                {
                    creators[(tag.Group, (byte)tag.Element)] = (item as DicomElement)?.Count > 0 ? Clean(ds.GetSingleValueOrDefault(tag, ""), new()) : "";
                    continue;
                }
                var block = (byte)(tag.Element >> 8);
                var creator = creators.TryGetValue((tag.Group, block), out var c) && c.Length > 0 ? c : $"(groupe {tag.Group:X4}, sans nom)";
                if (!s.Private.TryGetValue(creator, out var info)) s.Private[creator] = info = (0, 0, new SortedSet<string>());
                long size = item is DicomElement e ? e.Buffer?.Size ?? 0 : 0;
                info.Vrs.Add(item.ValueRepresentation.Code);
                s.Private[creator] = (info.Count + 1, info.Bytes + size, info.Vrs);
                if (item is DicomSequence privateSeq) foreach (var child in privateSeq.Items) Walk(child, s, depth + 1);
                continue;
            }
            var keyword = tag.DictionaryEntry?.Keyword;
            if (!string.IsNullOrEmpty(keyword)) s.Keywords.Add(depth == 0 ? keyword : "  " + keyword);
            if (item is DicomSequence seq) foreach (var child in seq.Items) Walk(child, s, depth + 1);
        }
    }

    internal static PdfSummary InspectPdf(byte[] pdf)
    {
        var raw = Encoding.Latin1.GetString(pdf);
        var content = new StringBuilder(raw);
        foreach (Match m in Regex.Matches(raw, @"stream\r?\n"))
        {
            int start = m.Index + m.Length;
            int end = raw.IndexOf("endstream", start, StringComparison.Ordinal);
            if (end <= start) continue;
            try
            {
                using var input = new MemoryStream(pdf, start, end - start);
                using var z = new ZLibStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream();
                z.CopyTo(output);
                content.Append('\n').Append(Encoding.Latin1.GetString(output.ToArray()));
            }
            catch (InvalidDataException) { /* flux non compressé ou image */ }
        }
        var text = content.ToString();
        int pages = Regex.Matches(raw, @"/Type\s*/Page(?![s\w])").Count;
        bool hasText = Regex.IsMatch(text, @"\bBT\b") && Regex.IsMatch(text, @"T[jJ]\b");
        // Libellés en clair : « (Average Thickness) Tj ». Texte réuni sans les opérateurs, pour les libellés coupés.
        var literal = string.Concat(Regex.Matches(text, @"\(((?:\\.|[^\\)])*)\)").Select(m => m.Groups[1].Value + " "));
        var labels = KnownLabels.Where(l => text.Contains(l, StringComparison.OrdinalIgnoreCase) || literal.Contains(l, StringComparison.OrdinalIgnoreCase)).ToList();
        return new PdfSummary(pages, hasText, labels);
    }

    /// <summary>Rapport regroupé par type d'objet : aucune valeur patient, aucune date, aucune mesure.</summary>
    public static string Report(IReadOnlyList<FileSummary> files, int notDicom, int unreadable, string source)
    {
        var w = new StringBuilder();
        w.AppendLine("DicomScan — structure des fichiers DICOM (aucun nom, identifiant, date ou valeur de mesure)");
        w.AppendLine($"Source : {source}");
        w.AppendLine($"{files.Count} fichier(s) DICOM, {notDicom} autre(s) fichier(s), {unreadable} illisible(s).");
        if (unreadable > 0 && LastUnreadable.Count > 0)
        {
            w.AppendLine("Fichiers illisibles :");
            foreach (var (reason, count) in LastUnreadable) w.AppendLine($"  ×{count} {reason}");
        }
        int n = 0;
        foreach (var group in files.GroupBy(f => f.GroupKey).OrderByDescending(g => g.Count()))
        {
            var f = group.First();
            w.AppendLine();
            w.AppendLine($"=== Type {++n} : {group.Count()} fichier(s) ===");
            Line(w, "Objet", f.SopClass);
            Line(w, "Modalité", f.Modality);
            Line(w, "Appareil", string.Join(" · ", new[] { f.Manufacturer, f.Model, f.Software }.Where(x => x.Length > 0)));
            Line(w, "Série", f.SeriesDescription);
            Line(w, "Titre du document", f.DocumentTitle);
            Line(w, "Type d'image", f.ImageType);
            var sides = group.Where(x => x.Laterality.Length > 0).GroupBy(x => x.Laterality).Select(g => $"{g.Key} ×{g.Count()}");
            Line(w, "Œil", string.Join(", ", sides));
            if (group.Any(x => x.HasPixels))
                Line(w, "Images", $"{string.Join(", ", group.Select(x => x.PixelSize).Where(x => x.Length > 0).Distinct())} — {group.Min(x => x.Frames)} à {group.Max(x => x.Frames)} image(s) par fichier");
            if (f.EncapsulatedMime.Length > 0)
                Line(w, "Document encapsulé", $"{f.EncapsulatedMime}, {group.Max(x => x.EncapsulatedBytes) / 1024} Ko max");
            foreach (var pdf in group.Select(x => x.Pdf).Where(p => p != null).Take(1))
            {
                Line(w, "PDF", $"{pdf!.Pages} page(s), texte {(pdf.HasText ? "présent" : "absent (image scannée)")}");
                Line(w, "Libellés lisibles", pdf.ReadableLabels.Count > 0 ? string.Join(", ", pdf.ReadableLabels)
                    : pdf.HasText ? "aucun en clair (police codée) : lecture des chiffres plus difficile" : "aucun");
            }
            var measures = group.SelectMany(x => x.Measurements).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();
            if (measures.Count > 0)
            {
                w.AppendLine($"  Mesures structurées ({measures.Count}) :");
                foreach (var m in measures) w.AppendLine("    - " + m);
            }
            var privates = group.SelectMany(x => x.Private).GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase);
            foreach (var p in privates)
                w.AppendLine($"  Données privées « {p.Key} » : {p.Max(x => x.Value.Count)} champ(s), {p.Max(x => x.Value.Bytes) / 1024} Ko max, types {string.Join("/", p.SelectMany(x => x.Value.Vrs).Distinct())}");
            var keywords = group.SelectMany(x => x.Keywords).Distinct().Where(k => !k.StartsWith(' ')).OrderBy(k => k).ToList();
            w.AppendLine($"  Champs DICOM présents ({keywords.Count}) : {string.Join(", ", keywords)}");
            var nested = group.SelectMany(x => x.Keywords).Where(k => k.StartsWith(' ')).Select(k => k.Trim()).Distinct().OrderBy(k => k).ToList();
            if (nested.Count > 0) w.AppendLine($"  Champs dans les séquences ({nested.Count}) : {string.Join(", ", nested)}");
        }
        return w.ToString();
    }

    private static void Line(StringBuilder w, string label, string value)
    {
        if (!string.IsNullOrWhiteSpace(value)) w.AppendLine($"  {label} : {value}");
    }

    private static string SopName(DicomDataset ds)
    {
        var uid = ds.GetSingleValueOrDefault(DicomTag.SOPClassUID, "");
        if (uid.Length == 0) return "(classe inconnue)";
        try
        {
            var known = DicomUID.Parse(uid);
            return string.IsNullOrEmpty(known.Name) || known.Name == "Unknown" ? uid : $"{known.Name} ({uid})";
        }
        catch { return uid; }
    }

    private static string Text(DicomDataset ds, DicomTag tag)
    {
        try { return ds.Contains(tag) ? string.Join("\\", ds.GetValues<string>(tag)).Trim() : ""; }
        catch { return ""; }
    }

    private static string FirstNonEmpty(params string[] values) => values.FirstOrDefault(v => v.Length > 0) ?? "";

    private static bool StartsWith(byte[] bytes, string prefix) =>
        bytes.Length >= prefix.Length && Encoding.ASCII.GetString(bytes, 0, prefix.Length) == prefix;

    private static HashSet<string> SensitiveWords(DicomDataset ds)
    {
        var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in PatientTags)
            foreach (var w in Regex.Split(Text(ds, tag), @"[\s^=,;\\/._-]+"))
                if (w.Length >= 2) words.Add(w);
        return words;
    }

    /// <summary>Retire d'un texte les mots du nom ou de l'identifiant du patient ; pour un texte libre (<paramref name="numbers"/>), aussi tout nombre de 3 chiffres ou plus (dates, numéros).</summary>
    internal static string Clean(string text, HashSet<string> sensitive, bool numbers = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var cleaned = Regex.Replace(text, @"[\p{L}\p{N}]+", m => sensitive.Contains(m.Value) ? "***" : m.Value);
        if (numbers) cleaned = Regex.Replace(cleaned, @"\d[\d/.:-]{2,}\d|\d{3,}", "#");
        cleaned = Regex.Replace(cleaned, @"[\x00-\x1F]", " ");
        return cleaned.Length > 80 ? cleaned[..80] + "…" : cleaned.Trim();
    }
}
