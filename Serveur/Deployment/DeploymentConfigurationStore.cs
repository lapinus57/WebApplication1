using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace ChatServeur.Deployment;

/// <summary>
/// Configuration complète des postes (.eyechatsetup : utilisateurs, postes et leurs raccourcis d'examens, examens, salles),
/// gardée par le serveur. Les nouveaux postes la récupèrent à l'installation (/api/configuration) ; les examens et les salles
/// deviennent ceux du serveur. Importée depuis l'administration (page Configuration) ou publiée par un poste.
/// </summary>
public sealed class DeploymentConfigurationStore(ChatDbContext db)
{
    public const long MaxFileBytes = 5_000_000;
    private static readonly JsonSerializerOptions Read = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Lit et vérifie un fichier .eyechatsetup (JSON exporté par le générateur de configuration d'un poste).</summary>
    public static DeploymentConfiguration Parse(string json)
    {
        DeploymentConfiguration? deployment;
        try { deployment = JsonSerializer.Deserialize<DeploymentConfiguration>(json, Read); }
        catch (JsonException) { throw new InvalidDataException("Ce fichier n'est pas une configuration complète EyeChat (.eyechatsetup)."); }
        if (deployment == null) throw new InvalidDataException("Configuration complète vide.");
        if (deployment.Users.Count == 0 || deployment.Workstations.Count == 0)
            throw new InvalidDataException("La configuration doit contenir au moins un utilisateur et un poste.");
        return deployment;
    }

    public async Task<DeploymentConfiguration> SaveAsync(string json)
    {
        var deployment = Parse(json);
        var config = await db.ServerConfigs.SingleOrDefaultAsync();
        if (config is null)
        {
            config = new ServerConfig();
            db.ServerConfigs.Add(config);
        }
        config.DeploymentConfigurationJson = json;
        config.ExamOptionsJson = JsonSerializer.Serialize(deployment.Exams);
        config.RoomsJson = JsonSerializer.Serialize(deployment.Rooms);
        await db.SaveChangesAsync();
        return deployment;
    }

    /// <summary>
    /// La configuration du serveur, avec ses examens et ses salles actuels (modifiables ensuite depuis l'accueil ou un poste),
    /// ou null s'il n'en a pas.
    /// </summary>
    public async Task<DeploymentConfiguration?> LoadAsync()
    {
        var config = await db.ServerConfigs.AsNoTracking().SingleOrDefaultAsync();
        if (string.IsNullOrWhiteSpace(config?.DeploymentConfigurationJson)) return null;
        DeploymentConfiguration? deployment;
        try { deployment = JsonSerializer.Deserialize<DeploymentConfiguration>(config.DeploymentConfigurationJson, Read); }
        catch (JsonException) { return null; }
        if (deployment == null) return null;
        try
        {
            if (!string.IsNullOrWhiteSpace(config.ExamOptionsJson))
                deployment.Exams = JsonSerializer.Deserialize<List<ExamOption>>(config.ExamOptionsJson, Read) ?? deployment.Exams;
            if (!string.IsNullOrWhiteSpace(config.RoomsJson))
                deployment.Rooms = JsonSerializer.Deserialize<List<string>>(config.RoomsJson, Read) ?? deployment.Rooms;
        }
        catch (JsonException) { }
        return deployment;
    }
}
