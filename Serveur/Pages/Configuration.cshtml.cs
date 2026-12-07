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
public sealed class ConfigurationModel(DeploymentConfigurationStore store, DeploymentEditor editor, ILogger<ConfigurationModel> logger) : PageModel
{
    public DeploymentConfiguration? Current { get; private set; }
    /// <summary>Examens du serveur, proposés pour les raccourcis des postes.</summary>
    public List<ExamOption> Exams { get; private set; } = new();
    public string Notice { get; private set; } = "";
    /// <summary>Utilisateurs que les postes affichent (connus du serveur) mais absents de la configuration.</summary>
    public List<string> MissingKnown { get; private set; } = new();
    /// <summary>Comptes dont la colonne « Secrétariat » n'est pas celle qu'utilise le serveur pour envoyer les messages.</summary>
    public List<(string User, bool InConfig)> SecretariatDifferences { get; private set; } = new();
    public string Error { get; private set; } = "";

    /// <summary>Utilisateur en cours de modification (null : formulaire d'ajout).</summary>
    [BindProperty] public DeploymentUserEdit UserForm { get; set; } = new();
    [BindProperty] public string? UserOriginal { get; set; }
    [BindProperty] public DeploymentWorkstationEdit PosteForm { get; set; } = new();
    [BindProperty] public string? PosteOriginal { get; set; }

    public async Task OnGetAsync(string? user, string? poste)
    {
        if (!string.IsNullOrWhiteSpace(user) && await editor.UserAsync(user) is { } u) { UserForm = u; UserOriginal = u.Name; }
        if (!string.IsNullOrWhiteSpace(poste) && await editor.WorkstationAsync(poste) is { } p) { PosteForm = p; PosteOriginal = p.Name; }
        await LoadViewAsync();
    }

    private async Task LoadViewAsync()
    {
        Current = await store.LoadAsync();
        Exams = (await store.ExamsAsync()).OrderBy(e => e.Index).ToList();
        MissingKnown = await editor.MissingKnownUsersAsync();
        SecretariatDifferences = await editor.SecretariatDifferencesAsync();
    }

    public async Task<IActionResult> OnPostApplySecretariatAsync()
    {
        var changed = await editor.ApplySecretariatAsync();
        logger.LogInformation("Configuration des postes : groupe Secrétariat aligné ({Count} comptes) par {User}.", changed, User.Identity?.Name);
        Notice = changed == 0 ? "Le groupe Secrétariat du serveur était déjà celui de la configuration."
            : $"Groupe Secrétariat mis à jour pour {changed} compte(s) : les postes connectés suivent tout de suite.";
        return await ReloadAsync();
    }

    public async Task<IActionResult> OnPostAddKnownUsersAsync()
    {
        var added = await editor.AddKnownUsersAsync();
        logger.LogInformation("Configuration des postes : {Count} utilisateurs connus ajoutés par {User}.", added.Count, User.Identity?.Name);
        Notice = added.Count == 0 ? "Tous les utilisateurs connus sont déjà dans la configuration."
            : $"{added.Count} utilisateur(s) ajouté(s) à la configuration, avec leurs réglages enregistrés sur le serveur : {string.Join(", ", added)}.";
        return await ReloadAsync();
    }

    public async Task<IActionResult> OnPostSaveUserAsync()
    {
        try
        {
            await editor.SaveUserAsync(UserOriginal, UserForm);
            logger.LogInformation("Configuration des postes : utilisateur enregistré par {User}.", User.Identity?.Name);
            Notice = string.IsNullOrWhiteSpace(UserOriginal) ? $"Utilisateur « {UserForm.Name.Trim()} » ajouté." : $"Utilisateur « {UserForm.Name.Trim()} » modifié.";
            UserForm = new(); UserOriginal = null;
        }
        catch (InvalidDataException ex) { Error = ex.Message; }
        return await ReloadAsync();
    }

    public async Task<IActionResult> OnPostDeleteUserAsync(string name)
    {
        await editor.DeleteUserAsync(name ?? "");
        Notice = $"Utilisateur « {name} » supprimé de la configuration.";
        UserForm = new(); UserOriginal = null;
        return await ReloadAsync();
    }

    public async Task<IActionResult> OnPostSavePosteAsync()
    {
        try
        {
            await editor.SaveWorkstationAsync(PosteOriginal, PosteForm);
            logger.LogInformation("Configuration des postes : poste enregistré par {User}.", User.Identity?.Name);
            Notice = string.IsNullOrWhiteSpace(PosteOriginal) ? $"Poste « {PosteForm.Name.Trim()} » ajouté." : $"Poste « {PosteForm.Name.Trim()} » modifié.";
            PosteForm = new(); PosteOriginal = null;
        }
        catch (InvalidDataException ex) { Error = ex.Message; }
        return await ReloadAsync();
    }

    public async Task<IActionResult> OnPostDeletePosteAsync(string name)
    {
        await editor.DeleteWorkstationAsync(name ?? "");
        Notice = $"Poste « {name} » supprimé de la configuration.";
        PosteForm = new(); PosteOriginal = null;
        return await ReloadAsync();
    }

    private async Task<IActionResult> ReloadAsync()
    {
        ModelState.Clear();
        await LoadViewAsync();
        return Page();
    }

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
        await LoadViewAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostExportAsync()
    {
        var json = await store.ExportJsonAsync();
        if (json == null)
        {
            Error = "Aucune configuration complète sur le serveur : importez un fichier .eyechatsetup ou ajoutez utilisateurs et postes.";
            return await ReloadAsync();
        }
        logger.LogInformation("Configuration complète des postes exportée par {User}.", User.Identity?.Name);
        return File(Encoding.UTF8.GetBytes(json), "application/json", $"EyeChat_Configuration_serveur_{DateTime.Now:yyyyMMdd_HHmm}.eyechatsetup");
    }

    /// <summary>Les raccourcis des postes gardent l'identifiant de l'examen : on affiche son nom.</summary>
    public string ExamName(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "";
        var exam = Exams.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase))
            ?? Exams.FirstOrDefault(e => string.Equals(e.Name, id, StringComparison.OrdinalIgnoreCase));
        return exam != null ? exam.Name : "examen supprimé";
    }

    public static string Describe(DeploymentConfiguration c)
        => $"{c.Users.Count} utilisateur(s), {c.Workstations.Count} poste(s), {c.Exams.Count} examen(s), {c.Rooms.Count} salle(s)";
}
