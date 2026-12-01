using System.Diagnostics;
using ChatServeur.ClientUpdate;
using EyeChat.ClientUpdate;
using ChatServeur.Families;
using ChatServeur.SmsMail;
using EyeChat.Telemetry;
using Microsoft.EntityFrameworkCore;

namespace ChatServeur.Diagnostics;

public enum CheckLevel { Ok, Warning, Error, Info }

/// <summary>Résultat d'une vérification : ce qui va, ce qui est à surveiller, ce qui ne va pas, et quoi faire.</summary>
public sealed record DiagnosticCheck(string Area, string Name, CheckLevel Level, string Detail, string Advice = "");

/// <summary>Ce que le serveur sait de lui-même au démarrage (certificat, mode de fonctionnement).</summary>
public sealed record ServerFacts(DateTime StartedUtc, DateTime? CertificateExpires, bool RunsAsService, bool StationKeySet, bool DefaultApplicationPassword);

/// <summary>
/// Vérification complète du serveur (page Diagnostic) : agenda Access, sauvegardes, sécurité, disque, familles, SMS et mail,
/// postes, erreurs récentes. Lecture seule ; aucune donnée patient dans les résultats.
/// </summary>
public sealed class DiagnosticChecks(IServiceProvider services, ServerFacts facts, TelemetryStore telemetry, ClientVersionRegistry versions,
    FamilyStore families, SmsMailServerSettings smsSettings)
{
    private static string DataFolder => Path.Combine(AppContext.BaseDirectory, "data");

    /// <summary>Date de la publication installée (le numéro de version du serveur n'est pas renseigné).</summary>
    private static DateTime Built()
    {
        var dll = typeof(DiagnosticChecks).Assembly.Location;
        return dll.Length > 0 && File.Exists(dll) ? File.GetLastWriteTime(dll) : DateTime.Now;
    }

    public async Task<List<DiagnosticCheck>> RunAsync()
    {
        var checks = new List<DiagnosticCheck>();
        void Add(string area, string name, CheckLevel level, string detail, string advice = "") => checks.Add(new(area, name, level, detail, advice));

        // Serveur
        var uptime = DateTime.UtcNow - facts.StartedUtc;
        Add("Serveur", "Fonctionnement", CheckLevel.Info,
            $"{(facts.RunsAsService ? "Service Windows" : "Application")} · publication du {Built():dd/MM/yyyy HH:mm} · démarré il y a "
            + (uptime.TotalDays >= 1 ? $"{(int)uptime.TotalDays} j {uptime.Hours} h" : $"{(int)uptime.TotalHours} h {uptime.Minutes} min"));
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(DataFolder))!);
            var freeGb = drive.AvailableFreeSpace / 1024d / 1024 / 1024;
            Add("Serveur", "Espace disque", freeGb < 2 ? CheckLevel.Error : freeGb < 10 ? CheckLevel.Warning : CheckLevel.Ok,
                $"{freeGb:0.#} Go libres sur {drive.Name}", freeGb < 10 ? "Libérer de la place : les bases et sauvegardes grossissent chaque jour." : "");
        }
        catch (Exception ex) { Add("Serveur", "Espace disque", CheckLevel.Warning, TelemetryScrub.Error(ex)); }

        // Sécurité
        Add("Sécurité", "Clé de poste (StationKey)", facts.StationKeySet ? CheckLevel.Ok : CheckLevel.Error,
            facts.StationKeySet ? "Seuls les postes qui ont la clé peuvent se connecter." : "Vide : tout appareil du réseau peut se connecter au serveur et lire des données patients.",
            facts.StationKeySet ? "" : "Régler Administration:StationKey dans appsettings.json du serveur, et la même clé sur les postes.");
        Add("Sécurité", "Mot de passe de l'application", facts.DefaultApplicationPassword ? CheckLevel.Warning : CheckLevel.Ok,
            facts.DefaultApplicationPassword ? "Mot de passe par défaut (connu, écrit dans le programme)." : "Personnalisé.",
            facts.DefaultApplicationPassword ? "Régler Administration:ApplicationPassword dans appsettings.json." : "");
        if (facts.CertificateExpires is { } expires)
        {
            var days = (expires - DateTime.Now).TotalDays;
            Add("Sécurité", "Certificat HTTPS de l'administration", days < 0 ? CheckLevel.Error : days < 30 ? CheckLevel.Warning : CheckLevel.Ok,
                days < 0 ? $"Expiré le {expires:dd/MM/yyyy}." : $"Valable jusqu'au {expires:dd/MM/yyyy}.", days < 30 ? "Renouveler le certificat." : "");
        }

        // Sauvegardes
        var backups = Path.Combine(DataFolder, "sauvegardes");
        foreach (var db in new[] { "chat", "families", "sms-mail-history", "eyemail", "day-postits" })
        {
            if (!File.Exists(Path.Combine(DataFolder, db + ".db"))) continue;
            var last = Directory.Exists(backups) ? Directory.EnumerateFiles(backups, db + "-*.db").Select(File.GetLastWriteTime).DefaultIfEmpty().Max() : default;
            var age = last == default ? (double?)null : (DateTime.Now - last).TotalDays;
            Add("Sauvegardes", db + ".db", age is null ? CheckLevel.Warning : age > 2 ? CheckLevel.Error : CheckLevel.Ok,
                age is null ? "Pas encore de sauvegarde (la première se fait une minute après le démarrage)." : $"Dernière sauvegarde le {last:dd/MM/yyyy HH:mm}.");
        }
        Add("Sauvegardes", "Copie hors du serveur", CheckLevel.Warning,
            "Les sauvegardes sont sur le même disque que le serveur, et le dossier data\\cles (clés de chiffrement) n'est pas sauvegardé.",
            "Copier régulièrement data\\sauvegardes et data\\cles sur un autre support (NAS, disque externe).");

        // Agenda Access
        try
        {
            using var scope = services.CreateScope();
            var agenda = scope.ServiceProvider.GetRequiredService<ISmsMailAgenda>();
            var watch = Stopwatch.StartNew();
            var today = await agenda.DayAsync(DateTime.Today);
            watch.Stop();
            telemetry.Server(TelemetryKinds.Timing, "access.agenda-du-jour", "", watch.Elapsed.TotalMilliseconds);
            Add("Agenda Access", "Lecture de l'agenda du jour", watch.Elapsed.TotalSeconds > 5 ? CheckLevel.Warning : CheckLevel.Ok,
                $"{today.Count} rendez-vous aujourd'hui, lus en {watch.Elapsed.TotalSeconds:0.0} s.", watch.Elapsed.TotalSeconds > 5 ? "Lecture lente : vérifier le réseau ou le partage de la base Access." : "");
        }
        catch (Exception ex)
        {
            Add("Agenda Access", "Lecture de l'agenda du jour", CheckLevel.Error, TelemetryScrub.Error(ex), "Vérifier le chemin de la base (administration → Réglages Access).");
        }

        // Familles
        var count = families.FamilyCount();
        var lastRun = families.Meta("last_run_message") ?? "";
        Add("Familles", "Familles reconstituées", count == 0 || lastRun.StartsWith("Calcul échoué") ? CheckLevel.Error : CheckLevel.Ok,
            $"{count} famille(s), dont {families.FamilyCount(toReviewOnly: true)} à vérifier. {TelemetryScrub.Clean(lastRun, 200)}",
            lastRun.StartsWith("Calcul échoué") ? "Voir la page Familles (nouvel essai automatique toutes les heures)." : "");

        // SMS et mail
        var sms = smsSettings.Load();
        if (sms == null) Add("SMS et mail", "Réglages", CheckLevel.Warning, "Aucun réglage SMS et mail sur le serveur.", "Page SMS et mail : saisir ou importer la configuration.");
        else
        {
            Add("SMS et mail", "SMS (OVH)", sms.Sms.ServiceName.Length > 0 && sms.Sms.ApplicationSecret.Length > 0 && sms.Sms.ConsumerKey.Length > 0 ? CheckLevel.Ok : CheckLevel.Warning,
                sms.Sms.ServiceName.Length > 0 ? "Service et clés renseignés." : "Service OVH non renseigné.");
            Add("SMS et mail", "Mail (SMTP)", sms.Email.SmtpHost.Length > 0 && sms.Email.Password.Length > 0 ? CheckLevel.Ok : CheckLevel.Warning,
                sms.Email.SmtpHost.Length > 0 ? $"Serveur {sms.Email.SmtpHost}:{sms.Email.SmtpPort}." : "Serveur SMTP non renseigné.");
        }

        // Postes
        var info = versions.Info(DateTime.UtcNow);
        var entries = versions.Entries();
        var late = entries.Count(e => ClientVersions.IsNewer(info.LatestVersion, e.Version));
        Add("Postes", "Versions", late > 0 ? CheckLevel.Warning : CheckLevel.Ok,
            entries.Count == 0 ? "Aucun poste ne s'est encore annoncé." : $"{entries.Count} poste(s), {late} à mettre à jour (dernière version {info.LatestVersion}).",
            late > 0 ? "Page Postes : déposer le paquet dans le dossier des mises à jour." : "");
        try
        {
            using var scope = services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ChatDbContext>();
            var config = await db.ServerConfigs.AsNoTracking().SingleOrDefaultAsync();
            Add("Postes", "Configuration complète", string.IsNullOrWhiteSpace(config?.DeploymentConfigurationJson) ? CheckLevel.Warning : CheckLevel.Ok,
                string.IsNullOrWhiteSpace(config?.DeploymentConfigurationJson) ? "Pas de configuration (utilisateurs, postes) sur le serveur." : "Présente.",
                string.IsNullOrWhiteSpace(config?.DeploymentConfigurationJson) ? "Page Configuration : importer le fichier .eyechatsetup d'un poste." : "");
        }
        catch (Exception ex) { Add("Postes", "Configuration complète", CheckLevel.Warning, TelemetryScrub.Error(ex)); }

        // Erreurs récentes (télémétrie des postes et du serveur)
        var errors = telemetry.Summary(1).Where(s => s.Kind == TelemetryKinds.Error).Sum(s => s.Count);
        Add("Utilisation", "Erreurs des dernières 24 h", errors == 0 ? CheckLevel.Ok : errors > 20 ? CheckLevel.Error : CheckLevel.Warning,
            errors == 0 ? "Aucune erreur signalée." : $"{errors} erreur(s) signalée(s) : voir le détail plus bas.");
        return checks;
    }
}
