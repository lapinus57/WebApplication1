using System;
using System.Text.RegularExpressions;

namespace EyeChat.Telemetry
{
    /// <summary>
    /// Événement de télémétrie anonyme (diagnostic) : jamais de nom, téléphone, mail ni numéro de patient. Gardé 30 jours par le
    /// serveur du cabinet (data\telemetry.db), résumé dans l'administration (page Diagnostic).
    /// </summary>
    public sealed class TelemetryEvent
    {
        /// <summary><see cref="TelemetryKinds"/>.</summary>
        public string Kind { get; set; } = TelemetryKinds.Usage;
        /// <summary>Ce qui s'est passé, nom court et stable : « postit.ouverture », « fiche.creation », « hub.FamilyCardGet ».</summary>
        public string Name { get; set; } = "";
        /// <summary>Précision anonyme (type d'erreur, raison d'une décision…), nettoyée par <see cref="TelemetryScrub"/>.</summary>
        public string Detail { get; set; } = "";
        /// <summary>Durée en millisecondes pour une mesure de temps.</summary>
        public double? DurationMs { get; set; }
        /// <summary>Nombre d'occurrences regroupées (actions : comptées sur quelques minutes, <see cref="DurationMs"/> = durée moyenne).</summary>
        public int Count { get; set; } = 1;
        public DateTime Utc { get; set; } = DateTime.UtcNow;
    }

    public static class TelemetryKinds
    {
        public const string Usage = "usage";
        public const string Error = "error";
        public const string Timing = "timing";
        public const string Decision = "decision";
        /// <summary>Action d'un poste avec son résultat (précision « ok » ou « erreur »), comptée et chronométrée.</summary>
        public const string Action = "action";
        public const string Ok = "ok";
        public const string Failed = "erreur";
        public static bool IsKnown(string? kind) => kind is Usage or Error or Timing or Decision or Action;
    }

    /// <summary>Retire d'un texte ce qui pourrait désigner une personne : mails, numéros (téléphone, patient, NIR), chemins.</summary>
    public static class TelemetryScrub
    {
        private static readonly Regex Mail = new(@"[\w.+-]+@[\w-]+(\.[\w-]+)+", RegexOptions.Compiled);
        private static readonly Regex Digits = new(@"\d[\d .-]{3,}\d", RegexOptions.Compiled);
        private static readonly Regex UserPath = new(@"(?i)(\\Users\\|/home/)[^\\/\s]+", RegexOptions.Compiled);

        public static string Clean(string? text, int max = 160)
        {
            var t = (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
            t = Mail.Replace(t, "[mail]");
            t = UserPath.Replace(t, "$1[compte]");
            t = Digits.Replace(t, "[n°]");
            return t.Length > max ? t[..max] : t;
        }

        /// <summary>Résumé anonyme d'une erreur : type, code, début du message nettoyé.</summary>
        public static string Error(Exception ex)
            => Clean($"{ex.GetType().Name} (0x{ex.HResult:X8}) {ex.Message}");
    }
}
