// Lit la STRUCTURE de fichiers DICOM (export Topcon Maestro2 / IMAGEnet…) en lecture seule.
// Le rapport ne contient ni nom, ni identifiant, ni date, ni valeur de mesure : il peut être transmis.
using System.Text;
using DicomScan;

Console.OutputEncoding = Encoding.UTF8;
try
{
    // Dossier(s) ou fichier(s) : en argument, ou glissés dans la fenêtre.
    var paths = new List<string>();
    for (int i = 0; i < args.Length; i++)
    {
        if (args[i] == "--sortie") { i++; continue; }
        if (!args[i].StartsWith("--")) paths.Add(args[i]);
    }
    if (paths.Count == 0)
    {
        Console.WriteLine("Glissez ici le dossier d'export DICOM (ou un ou plusieurs fichiers .dcm), puis Entrée :");
        paths = Inspector.SplitPaths(Console.ReadLine() ?? "");
    }
    var missing = paths.Where(p => !Directory.Exists(p) && !File.Exists(p)).ToList();
    if (paths.Count == 0 || missing.Count == paths.Count) throw new FileNotFoundException("Dossier ou fichier introuvable.");
    if (missing.Count > 0) Console.WriteLine($"{missing.Count} chemin(s) introuvable(s), ignoré(s).");

    int folders = paths.Count(Directory.Exists), single = paths.Count(File.Exists);
    // Les noms de fichiers d'export contiennent souvent le nom du patient : ils ne sont jamais écrits dans le rapport.
    var source = string.Join(" et ", new[] { folders > 0 ? $"{folders} dossier(s)" : "", single > 0 ? $"{single} fichier(s) choisi(s)" : "" }.Where(x => x.Length > 0));
    Console.WriteLine($"Lecture de {source}…");
    var (files, notDicom, unreadable) = Inspector.Scan(paths, n => Console.Write($"\r{n} fichiers lus…"));
    Console.WriteLine();
    var report = Inspector.Report(files, notDicom, unreadable, source);
    var outputIndex = Array.IndexOf(args, "--sortie");
    var output = outputIndex >= 0 && outputIndex + 1 < args.Length ? args[outputIndex + 1]
        : Path.Combine(AppContext.BaseDirectory, $"structure-dicom-{DateTime.Now:yyyy-MM-dd-HHmm}.txt");
    File.WriteAllText(output, report, new UTF8Encoding(true));
    Console.WriteLine(report);
    Console.WriteLine($"Rapport (structure seulement, transmissible) : {output}");
    Console.WriteLine("Les fichiers n'ont pas été modifiés.");
}
catch (Exception ex)
{
    Console.Error.WriteLine("Erreur : " + ex.Message);
    Environment.ExitCode = 1;
}
if (args.Length == 0) { Console.WriteLine("Appuyez sur Entrée pour fermer."); Console.ReadLine(); }
