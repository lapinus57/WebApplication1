using Microsoft.Extensions.Hosting.WindowsServices;
using System.Windows.Forms;

namespace ChatServeur.Startup;

public static class StartupFailure
{
    /// <summary>Le serveur s'arrête (fermeture depuis l'icône, arrêt du service) : une erreur n'est plus « au démarrage ».</summary>
    public static volatile bool ShuttingDown;

    /// <summary>Où se produit l'erreur (types et méthodes, sans les messages qui peuvent contenir des données).</summary>
    private static string Where(Exception exception)
    {
        var lines = new List<string>();
        for (var e = exception; e != null && lines.Count < 60; e = e.InnerException)
        {
            lines.Add($"{e.GetType().FullName} (0x{e.HResult:X8})");
            lines.AddRange((e.StackTrace ?? "").Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).Take(25));
        }
        return string.Join("\n", lines);
    }

    public static void Report(Exception exception)
    {
        if (ShuttingDown)
        {
            // Erreur pendant l'arrêt : le serveur s'arrêtait déjà normalement ; noté pour le diagnostic, sans fenêtre d'alerte.
            try
            {
                var logs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EyeChat", "Serveur", "Logs");
                Directory.CreateDirectory(logs);
                File.WriteAllText(Path.Combine(logs, "dernier-arret-erreur.txt"), $"EyeChat — erreur pendant l'arrêt\n{DateTimeOffset.Now:O}\n\n{Where(exception)}");
            }
            catch { }
            return;
        }
        // Never write raw exceptions/configuration: providers may include secrets
        // or database contents in their messages. Only controlled text is shown.
        var reason = exception is StartupConfigurationException
            ? exception.Message
            : $"Le serveur n’a pas pu démarrer ({exception.GetType().Name}, code 0x{exception.HResult:X8}). Vérifiez les ports 5000/5443 et les droits sur le dossier data.";
        var report = $"EyeChat — échec du démarrage\n{DateTimeOffset.Now:O}\n\n{reason}\n\n{Where(exception)}";
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EyeChat", "Serveur", "Logs");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "dernier-demarrage-erreur.txt"), report);
        }
        catch { /* Reporting must not mask the original startup failure. */ }
        try { Console.Error.WriteLine(report); } catch { }
        if (OperatingSystem.IsWindows() && Environment.UserInteractive && !WindowsServiceHelpers.IsWindowsService())
        {
            try { MessageBox.Show(reason, "EyeChat — serveur arrêté", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            catch { }
        }
    }
}
