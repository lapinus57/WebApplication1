using System.Text.Json;
using ChatServeur.Fundus;
using EyeChat.Data;
using EyeChat.Families;
using Microsoft.EntityFrameworkCore;

namespace ChatServeur.Families;

public sealed record FamilyRebuildStatus(bool Running, string Message, bool Failed, DateTime? StartedUtc);

/// <summary>
/// Recalcul complet des familles (tout l'historique de l'agenda, en lecture seule), un seul à la fois, en arrière-plan :
/// chaque nuit et à la demande depuis la page d'administration. Le résultat précédent reste en service jusqu'à la fin.
/// </summary>
public sealed class FamilyRebuild(IServiceScopeFactory scopes, FamilyStore store, IConfiguration configuration,
    IHostApplicationLifetime lifetime, ILogger<FamilyRebuild> logger) : BackgroundService
{
    private readonly object _gate = new();
    private CancellationTokenSource? _cancellation;
    private FamilyRebuildStatus _status = new(false, "Aucun calcul en cours.", false, null);

    public FamilyRebuildStatus Status { get { lock (_gate) return _status; } }

    /// <summary>Heure locale du recalcul nocturne (Families:NightlyHour, 3 h par défaut ; -1 pour le désactiver).</summary>
    private int NightlyHour => int.TryParse(configuration["Families:NightlyHour"], out var h) ? h : 3;

    public bool Start()
    {
        lock (_gate)
        {
            if (_status.Running) return false;
            _cancellation?.Dispose();
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
            _status = new(true, "Lecture de l'agenda…", false, DateTime.UtcNow);
            var token = _cancellation.Token;
            _ = Task.Run(() => RunAsync(token));
            return true;
        }
    }

    public void Cancel() { lock (_gate) _cancellation?.Cancel(); }

    /// <summary>Identifiant du moteur installé : change à chaque mise à jour du serveur.</summary>
    public static string EngineVersion => typeof(FamilyScanner).Assembly.ManifestModule.ModuleVersionId.ToString("N");

    /// <summary>
    /// Au démarrage : pas de familles (première installation, ou résultat effacé parce que sa forme a changé), ou moteur mis à
    /// jour depuis le dernier calcul : on recalcule tout de suite, sans attendre la nuit. Les familles en service le restent
    /// pendant le calcul ; les décisions, réponses, photo Vitale et paiements sont toujours conservés.
    /// </summary>
    public bool NeedsRebuildAtStartup()
        => store.FamilyCount() == 0 || store.Meta("engine_version") != EngineVersion;

    /// <summary>Après un calcul échoué, nouvel essai au bout de ce délai (au lieu d'attendre la nuit).</summary>
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // Laisse le serveur finir de démarrer (et Access se libérer) avant de relire tout l'agenda.
            await Task.Delay(TimeSpan.FromSeconds(configuration.GetValue("Families:StartupDelaySeconds", 60)), stoppingToken);
            if (configuration.GetValue("Families:RebuildAtStartup", true) && NeedsRebuildAtStartup() && Start())
                logger.LogInformation("Familles : calcul lancé au démarrage (aucune famille ou serveur mis à jour).");
        }
        catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            var hour = NightlyHour;
            if (hour < 0 || hour > 23) { await Task.Delay(TimeSpan.FromHours(1), stoppingToken); continue; }
            var now = DateTime.Now;
            var next = now.Date.AddHours(hour);
            if (next <= now) next = next.AddDays(1);
            // Réveil au moins toutes les heures : un calcul échoué (Access pas encore réglé, fichier indisponible…) est relancé
            // sans attendre la nuit, même s'il était encore en cours au moment de s'endormir (calcul du démarrage).
            var wait = next - now > RetryAfterFailure ? RetryAfterFailure : next - now;
            await Task.Delay(wait, stoppingToken);
            if (DateTime.Now >= next)
            {
                if (Start()) logger.LogInformation("Recalcul nocturne des familles démarré.");
            }
            else
            {
                bool failed;
                lock (_gate) failed = _status.Failed && !_status.Running;
                if (failed && Start()) logger.LogInformation("Familles : nouvel essai du calcul après un échec.");
            }
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var access = scope.ServiceProvider.GetRequiredService<FoAccessReader>();
            var options = new FamilyPipelineOptions
            {
                Table = configuration["Families:AgendaTable"] is { Length: > 0 } t ? t : await AgendaTableAsync(scope, ct),
                PatientsTable = configuration["Families:PatientsTable"] is { Length: > 0 } p ? p : null,
                Vitale = store.LoadVitale(),
                Payments = store.LoadPayments(),
                Decisions = store.LoadDecisions(),
            };
            var columns = new List<string>();
            var result = await Task.Run(() =>
            {
                using var connection = ReadOnlyAccess.Open(access.AccessOptions());
                return FamilyPipeline.Run(connection, options, line =>
                {
                    if (line.Contains('→')) columns.Add(string.Join(" ", line.Split(' ', StringSplitOptions.RemoveEmptyEntries)));
                    lock (_gate) _status = _status with { Message = line.Trim() };
                }, ct);
            }, ct);
            store.SetMeta("agenda_columns", string.Join(" ; ", columns));
            lock (_gate) _status = _status with { Message = "Enregistrement des familles…" };
            await store.SaveResultAsync(result, FamilyScanReport.Anonymous(result));
            var message = $"Calcul terminé : {result.Families.Count} familles ({result.Families.Sum(f => f.Members.Count)} patients), "
                + $"{result.Families.Count(f => f.ToReview)} à vérifier.";
            store.SetMeta("last_run_message", message);
            store.SetMeta("engine_version", EngineVersion);
            logger.LogInformation("Familles : {Message}", message);
            ChatServeur.Diagnostics.ServerTelemetry.Record(EyeChat.Telemetry.TelemetryKinds.Timing, "familles.calcul",
                $"{result.Families.Count} familles", (DateTime.UtcNow - (_status.StartedUtc ?? DateTime.UtcNow)).TotalMilliseconds);
            lock (_gate) _status = new(false, message, false, _status.StartedUtc);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            lock (_gate) _status = _status with { Running = false, Message = "Calcul interrompu. Les familles précédentes sont conservées." };
        }
        catch (Exception ex)
        {
            // Les erreurs d'Access (fichier, droits, pilote, colonne) ne contiennent pas de données patient.
            var hint = ex.Message.Contains("cannot find the input table", StringComparison.OrdinalIgnoreCase)
                ? " La table de l'agenda est introuvable dans la base Access réglée : vérifiez le fichier (administration → Réglages Access)."
                : ex.Message.Contains("could not find file", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("introuvable", StringComparison.OrdinalIgnoreCase)
                    ? " Vérifiez le chemin de la base Access (administration → Réglages Access)." : "";
            var message = $"Calcul échoué : {ex.Message.Trim()}{hint} Les familles précédentes sont conservées ; nouvel essai dans l'heure.";
            logger.LogError("SER30: Recalcul des familles échoué ({Type}) : {Message}", ex.GetType().Name, ex.Message);
            // Étape où le calcul a échoué (dernier message de progression : table, colonnes, année lue…), sans données patient.
            string step;
            lock (_gate) step = _status.Message;
            ChatServeur.Diagnostics.ServerTelemetry.Record(EyeChat.Telemetry.TelemetryKinds.Error, "familles.calcul",
                "étape « " + EyeChat.Telemetry.TelemetryScrub.Clean(step, 60) + " » : " + EyeChat.Telemetry.TelemetryScrub.Error(ex));
            store.SetMeta("last_run_message", message);
            lock (_gate) _status = _status with { Running = false, Failed = true, Message = message };
        }
    }

    /// <summary>Table de l'agenda choisie dans les paramètres RDV, sinon AG_rdv.</summary>
    private static async Task<string> AgendaTableAsync(IServiceScope scope, CancellationToken ct)
    {
        var db = scope.ServiceProvider.GetRequiredService<ChatDbContext>();
        var json = await db.ServerConfigs.Select(c => c.AppointmentSearchJson).FirstOrDefaultAsync(ct);
        try
        {
            if (!string.IsNullOrEmpty(json) && JsonSerializer.Deserialize<AppointmentSearchConfig>(json) is { TableName.Length: > 0 } config)
                return config.TableName;
        }
        catch (JsonException) { }
        return "AG_rdv";
    }

    public override void Dispose()
    {
        lock (_gate) { _cancellation?.Cancel(); _cancellation?.Dispose(); }
        base.Dispose();
    }
}
