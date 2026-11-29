using System.Text;
using System.Text.Json;
using ChatServeur;
using ChatServeur.Deployment;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Serveur.Pages;

/// <summary>Configuration complète des postes (.eyechatsetup) : import, résumé et export depuis l'administration.</summary>
[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ConfigurationModel(DeploymentConfigurationStore store, ILogger<ConfigurationModel> logger) : PageModel
{
    public DeploymentConfiguration? Current { get; private set; }
    public string Notice { get; private set; } = "";
    public string Error { get; private set; } = "";

    public async Task OnGetAsync() => Current = await store.LoadAsync();

    public async Task<IActionResult> OnPostImportAsync(IFormFile? file)
    {
        try
        {
            if (file is not { Length: > 0 }) throw new InvalidDataException("Choisissez le fichier de configuration complète (.eyechatsetup).");
            if (file.Length > DeploymentConfigurationStore.MaxFileBytes) throw new InvalidDataException("Fichier trop gros pour une configuration EyeChat.");
            using var reader = new StreamReader(file.OpenReadStream(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var imported = await store.SaveAsync(await reader.ReadToEndAsync());
            logger.LogInformation("Configuration complète des postes importée par {User}.", User.Identity?.Name);
            Notice = $"Configuration importée : {Describe(imported)}. Les nouveaux postes la récupèrent à l'installation ; "
                + "examens et salles sont ceux du serveur dès maintenant.";
        }
        catch (InvalidDataException ex) { Error = ex.Message; }
        Current = await store.LoadAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostExportAsync()
    {
        var current = await store.LoadAsync();
        if (current == null)
        {
            Error = "Aucune configuration complète sur le serveur : importez d'abord un fichier .eyechatsetup.";
            return Page();
        }
        var json = JsonSerializer.Serialize(current, new JsonSerializerOptions { WriteIndented = true });
        logger.LogInformation("Configuration complète des postes exportée par {User}.", User.Identity?.Name);
        return File(Encoding.UTF8.GetBytes(json), "application/json", $"EyeChat_Configuration_serveur_{DateTime.Now:yyyyMMdd_HHmm}.eyechatsetup");
    }

    /// <summary>Les raccourcis des postes gardent l'identifiant de l'examen : on affiche son nom.</summary>
    public string ExamName(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "";
        var exam = Current?.Exams.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase))
            ?? Current?.Exams.FirstOrDefault(e => string.Equals(e.Name, id, StringComparison.OrdinalIgnoreCase));
        return exam != null ? exam.Name : "examen supprimé";
    }

    public static string Describe(DeploymentConfiguration c)
        => $"{c.Users.Count} utilisateur(s), {c.Workstations.Count} poste(s), {c.Exams.Count} examen(s), {c.Rooms.Count} salle(s)";
}
