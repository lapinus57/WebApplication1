// Lit la STRUCTURE de fichiers DICOM (export Topcon Maestro2 / IMAGEnet…) en lecture seule.
// Le rapport ne contient ni nom, ni identifiant, ni date, ni valeur de mesure : il peut être transmis.
using System.Text;
using DicomScan;

Console.OutputEncoding = Encoding.UTF8;
try
{
    var folder = args.FirstOrDefault(a => !a.StartsWith("--"));
    if (string.IsNullOrWhiteSpace(folder))
    {
        Console.WriteLine("Dossier contenant les fichiers DICOM exportés (glisser le dossier ici puis Entrée) :");
        folder = (Console.ReadLine() ?? "").Trim().Trim('"');
    }
    if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("Dossier introuvable : " + folder);

    Console.WriteLine($"Lecture de {folder}…");
    var (files, notDicom, unreadable) = Inspector.ScanFolder(folder, n => Console.Write($"\r{n} fichiers lus…"));
    Console.WriteLine();
    var report = Inspector.Report(files, notDicom, unreadable, Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)));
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
