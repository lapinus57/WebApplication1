using ChatServeur.ClientUpdate;
using EyeChat.ClientUpdate;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Serveur.Pages;

[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ClientsModel(ClientVersionRegistry registry, IConfiguration configuration, ServerSelfUpdate serverUpdate,
    IHostApplicationLifetime lifetime, ILogger<ClientsModel> logger) : PageModel
{
    /// <summary>Dossier de la nouvelle publication du serveur (mise à jour depuis cette page).</summary>
    [BindProperty] public string ServerFolder { get; set; } = "";
    public ServerSelfUpdate Server => serverUpdate;
    public ServerUpdateCheck? ServerCheck { get; private set; }
    public string ServerError { get; private set; } = "";
    public bool ServerUpdating { get; private set; }

    /// <summary>Vérifie le dossier de publication avant la mise à jour.</summary>
    public IActionResult OnPostCheckServer()
    {
        NoCache();
        ServerCheck = serverUpdate.Check(ServerFolder);
        Load();
        return Page();
    }

    /// <summary>Met à jour le serveur : sauvegarde, arrêt, copie (data, appsettings.json et certificat conservés), redémarrage.</summary>
    public IActionResult OnPostUpdateServer()
    {
        NoCache();
        try
        {
            var stopSelf = serverUpdate.Start(ServerFolder);
            logger.LogWarning("Mise à jour du serveur lancée par {User} depuis {Folder}.", User.Identity?.Name, ServerFolder);
            ServerUpdating = true;
            // Serveur lancé comme application : il se ferme pour que le script copie les fichiers puis le relance.
            if (stopSelf) _ = Task.Run(async () => { await Task.Delay(TimeSpan.FromSeconds(2)); lifetime.StopApplication(); });
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            ServerError = "Mise à jour impossible : " + ex.Message;
        }
        Load();
        return Page();
    }

    [BindProperty] public string UpdateFolder { get; set; } = "";
    public IReadOnlyList<ClientVersionEntry> Entries { get; private set; } = Array.Empty<ClientVersionEntry>();
    public ClientUpdateInfo Info { get; private set; } = new();
    public ClientPackage? Package { get; private set; }
    public bool FolderReadable { get; private set; }
    public string Notice { get; private set; } = "";

    public string Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc),
        TimeZoneInfo.FindSystemTimeZoneById(configuration["FoAccess:TimeZoneId"] ?? "Europe/Paris"))
        .ToString("g", System.Globalization.CultureInfo.GetCultureInfo("fr-FR"));

    public void OnGet() { NoCache(); Load(); }

    public IActionResult OnPost()
    {
        NoCache();
        registry.UpdateFolder = UpdateFolder;
        Notice = UpdateFolder.Trim().Length == 0 ? "Dossier des mises à jour effacé." : "Dossier des mises à jour enregistré. Les postes le reçoivent à leur prochaine connexion.";
        Load();
        return Page();
    }

    private void Load()
    {
        Entries = registry.Entries();
        Info = registry.Info(DateTime.UtcNow);
        UpdateFolder = registry.UpdateFolder;
        try { FolderReadable = UpdateFolder.Length > 0 && Directory.Exists(UpdateFolder); } catch { FolderReadable = false; }
        Package = ClientVersions.FindLatest(UpdateFolder);
    }

    private void NoCache()
    {
        Response.Headers["Cache-Control"] = "no-store, private";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
    }
}
