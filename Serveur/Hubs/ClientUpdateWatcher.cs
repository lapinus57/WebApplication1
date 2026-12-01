using ChatServeur.ClientUpdate;
using EyeChat.ClientUpdate;
using Microsoft.AspNetCore.SignalR;

namespace ChatServeur;

/// <summary>
/// Surveille le dossier des mises à jour des postes (page Postes) : dès qu'un paquet plus récent y est déposé, tous les postes
/// connectés sont prévenus (bandeau « Mettre à jour »), sans attendre leur prochaine connexion. Si le compte du serveur ne voit
/// pas le partage, les postes vérifient eux-mêmes le dossier régulièrement.
/// </summary>
public sealed class ClientUpdateWatcher(ClientVersionRegistry registry, IHubContext<ChatHub> hub, ILogger<ClientUpdateWatcher> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private string _lastPackage = "";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); } catch (OperationCanceledException) { return; }
        // Le paquet déjà présent au démarrage n'est pas annoncé : les postes le voient à leur connexion.
        _lastPackage = await Task.Run(() => ClientVersions.FindLatest(registry.UpdateFolder)?.Version.ToString() ?? "", stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(Interval, stoppingToken); } catch (OperationCanceledException) { return; }
            try
            {
                var latest = await Task.Run(() => ClientVersions.FindLatest(registry.UpdateFolder)?.Version.ToString() ?? "", stoppingToken);
                if (latest.Length > 0 && ClientVersions.IsNewer(latest, _lastPackage.Length > 0 ? _lastPackage : "0.0.0.0"))
                {
                    _lastPackage = latest;
                    logger.LogInformation("Nouveau paquet des postes dans le dossier des mises à jour : {Version}. Postes prévenus.", latest);
                    await hub.Clients.All.SendAsync("ClientUpdateAvailable", registry.Info(DateTime.UtcNow), stoppingToken);
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { logger.LogDebug(ex, "Dossier des mises à jour illisible par le serveur."); }
        }
    }
}
