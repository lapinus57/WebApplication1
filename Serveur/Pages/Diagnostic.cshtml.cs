using System.Text;
using ChatServeur.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Serveur.Pages;

/// <summary>Vérification complète du serveur et résumé de la télémétrie anonyme des postes et du serveur.</summary>
[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class DiagnosticModel(DiagnosticChecks checks, TelemetryStore telemetry) : PageModel
{
    [BindProperty(SupportsGet = true)] public int Days { get; set; } = 7;
    public List<DiagnosticCheck> Checks { get; private set; } = new();
    public List<TelemetrySummary> Summary { get; private set; } = new();
    public List<TelemetrySource> Sources { get; private set; } = new();
    public List<TelemetryActionSummary> Actions { get; private set; } = new();

    private static readonly Dictionary<string, string> ActionLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["hub.RegisterUser"] = "Connexion d'un compte",
        ["hub.SendMessage"] = "Message envoyé",
        ["hub.SendToRoom"] = "Message à une salle",
        ["hub.DeclarePatient"] = "Patient déclaré",
        ["hub.UpdatePatient"] = "Patient modifié",
        ["hub.RemovePatient"] = "Patient retiré",
        ["hub.DayPostItGet"] = "Post-it : ouverture",
        ["hub.DayPostItSave"] = "Post-it : enregistrement de la note",
        ["hub.DayPostItSaveLine"] = "Post-it : enregistrement d'une ligne",
        ["hub.DayPostItAddPerson"] = "Post-it : + personne",
        ["hub.DayPostItRemovePatient"] = "Post-it : supprimer",
        ["hub.DayPostItDetach"] = "Post-it : détacher",
        ["hub.DayPostItCheckFixed"] = "Post-it : RDV fixés",
        ["hub.DayPostItTodayPatients"] = "Post-it : patients du jour",
        ["hub.FamilyCardSearch"] = "Fiche RDV : recherche",
        ["hub.FamilyCardGet"] = "Fiche RDV : création",
        ["hub.FamilyCardSendMail"] = "Fiche RDV : envoi par mail",
        ["hub.FamilyCardGetWith"] = "Fiche RDV : création avec personnes ajoutées",
        ["hub.FamilyCardSendMailWith"] = "Fiche RDV : envoi par mail avec personnes ajoutées",
        ["hub.FamilyCardRemoveFromFamily"] = "Fiche RDV : personne retirée de sa famille",
        ["hub.FamilyCardSetDeceased"] = "Fiche RDV : patient déclaré décédé",
        ["hub.PatientIdentity"] = "Nom du dossier ouvert (déclaration d'un patient)",
        ["hub.DayPostItPastDays"] = "Post-it : jours passés d'un patient",
        ["hub.CalendarInviteUpdates"] = "Fiche RDV : invitations à mettre à jour",
        ["hub.CalendarInviteIgnore"] = "Fiche RDV : invitation plus suivie",
        ["hub.SmsMailSend"] = "SMS / mail : envoi",
        ["hub.SmsMailAgendaDay"] = "SMS / mail : agenda du jour",
        ["hub.SmsMailAgendaRange"] = "SMS / mail : agenda sur une période",
        ["hub.SaveUserSettings"] = "Réglages du compte enregistrés",
        ["hub.ReportWorkstation"] = "Poste : réglages du serveur",
        ["hub.ReportClientVersion"] = "Poste : version",
        ["hub.UpdateIdleState"] = "Présent / absent",
    };

    /// <summary>Libellé lisible d'une action (nom technique sinon).</summary>
    public static string ActionLabel(string name)
    {
        if (ActionLabels.TryGetValue(name, out var label)) return label;
        return name.StartsWith("hub.", StringComparison.Ordinal) ? "Serveur : " + name[4..] : name;
    }

    public async Task OnGetAsync()
    {
        Days = Math.Clamp(Days, 1, TelemetryStore.KeepDays);
        Checks = await checks.RunAsync();
        Summary = telemetry.Summary(Days);
        Sources = telemetry.Sources(Days);
        Actions = telemetry.Actions(Days);
    }

    /// <summary>Résumé anonyme (CSV) à transmettre pour améliorer le logiciel : ni nom de patient ni nom de poste.</summary>
    public IActionResult OnGetExport(int days = 30)
    {
        var csv = telemetry.ExportCsv(Math.Clamp(days, 1, TelemetryStore.KeepDays));
        return File(new UTF8Encoding(true).GetBytes(csv), "text/csv", $"eyechat-diagnostic-{DateTime.Now:yyyy-MM-dd}.csv");
    }

    public static string Css(CheckLevel level) => level switch
    {
        CheckLevel.Ok => "diag-ok", CheckLevel.Warning => "diag-warn", CheckLevel.Error => "diag-error", _ => "diag-info",
    };

    public static string Label(CheckLevel level) => level switch
    {
        CheckLevel.Ok => "OK", CheckLevel.Warning => "À surveiller", CheckLevel.Error => "À corriger", _ => "Info",
    };

    public static string Ms(double? ms) => ms is not double v ? "" : v >= 1000 ? $"{v / 1000:0.0} s" : $"{v:0} ms";
}
