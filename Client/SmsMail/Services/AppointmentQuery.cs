using System;
using System.Collections.Generic;
using System.Linq;

namespace Client.SmsMail.Services
{
    /// <summary>
    /// Builds the SMS/mail appointment query from the columns that really exist in the Access file.
    /// Access reports an unknown field as "Aucune valeur donnée pour un ou plusieurs des paramètres requis";
    /// checking the schema first gives a message that names the missing field instead.
    /// </summary>
    public static class AppointmentQuery
    {
        public static readonly string[] PatientKeyNames = { "Code Patient", "CodePatient" };
        public const string FichePrefix = "Fiche_";

        /// <summary>Coordonnées et identité reprises de la fiche patient (à jour) plutôt que de la ligne de l'agenda.</summary>
        public static readonly string[] FicheFields =
        {
            "Titre", "Civilité", "Civilite", "Nom", "Prénom", "Prenom", "Nom jeune fille", "NomJeuneFille",
            "Adresse", "Adr", "Ville", "Commune", "CP Ville", "CPVille", "Code postal", "CP",
            "Tel 1", "Téléphone 1", "Téléphone", "Telephone", "Tel", "Tel 1 Info", "Tel1 Info", "Tel1Info",
            "Tel 2", "Téléphone 2", "Portable", "Mobile", "Tel Bureau", "TelBureau", "Tel2", "Tel 2 Info", "Tel2 Info", "Tel2Info",
            "E-mail", "Email", "Email Info", "EmailInfo",
        };

        public static readonly string[] EmailNames = { "E-mail", "Email", "E mail", "Mail", "Adresse mail", "AdresseMail", "Courriel" };

        /// <param name="tables">Table names of the Access file.</param>
        /// <param name="columns">Returns the column names of one table.</param>
        /// <param name="onlyPatients">Seulement ces patients (fiche RDV, « RDV fixés ? ») : la lecture est bien plus rapide qu'une période
        /// entière de l'agenda. <paramref name="quotedPatients"/> : numéros entre apostrophes (champ texte dans Access).</param>
        public static string BuildDay(string appointmentsTable, string dateColumn, string timeColumn,
            IReadOnlyCollection<string> tables, Func<string, IReadOnlyCollection<string>> columns,
            IReadOnlyCollection<int>? onlyPatients = null, bool quotedPatients = false)
        {
            var table = Find(tables, appointmentsTable)
                ?? throw new InvalidOperationException($"Table des rendez-vous « {appointmentsTable} » introuvable dans la base Access. Vérifiez Paramètres → Recherche RDV.");
            var rdv = columns(table);
            var date = Require(rdv, dateColumn, table, "date");
            var time = Require(rdv, timeColumn, table, "heure");
            var rdvKey = Pick(rdv, PatientKeyNames)
                ?? throw new InvalidOperationException($"Champ « Code Patient » introuvable dans la table « {table} ».");

            var patients = Find(tables, "Patients");
            var patientColumns = patients == null ? Array.Empty<string>() : columns(patients);
            var patientKey = Pick(patientColumns, PatientKeyNames);
            var email = Pick(patientColumns, EmailNames);
            // Without a usable Patients table, contacts still come from the appointment row itself.
            var join = patients != null && patientKey != null;
            // L'agenda garde les coordonnées du jour où le RDV a été fixé ; la fiche patient a les coordonnées à jour.
            // Elles sont lues aussi (« Fiche_… ») et préférées à celles de l'agenda quand elles sont remplies.
            var fiche = join ? patientColumns.Where(c => FicheFields.Any(f => string.Equals(f, c, StringComparison.OrdinalIgnoreCase)))
                .Distinct(StringComparer.OrdinalIgnoreCase).Select(c => $", p.{Q(c)} AS {Q(FichePrefix + c)}") : Enumerable.Empty<string>();
            var select = $"SELECT r.*, r.{Q(rdvKey)} AS Code, r.{Q(date)} AS EyeChatDate, r.{Q(time)} AS EyeChatTime"
                + (join && email != null ? $", p.{Q(email)} AS PatientEmail" : "") + string.Concat(fiche);
            var from = join ? $" FROM {Q(table)} r INNER JOIN {Q(patients!)} p ON r.{Q(rdvKey)} = p.{Q(patientKey!)}" : $" FROM {Q(table)} r";
            var only = onlyPatients is { Count: > 0 }
                ? $" AND r.{Q(rdvKey)} IN ({string.Join(",", onlyPatients.Distinct().Select(p => quotedPatients ? $"'{p.ToString(System.Globalization.CultureInfo.InvariantCulture)}'" : p.ToString(System.Globalization.CultureInfo.InvariantCulture)))})"
                : "";
            return select + from + $" WHERE r.{Q(date)} >= ? AND r.{Q(date)} < ?{only} ORDER BY r.{Q(time)}";
        }

        public static string BuildHistory(string appointmentsTable, string dateColumn,
            IReadOnlyCollection<string> tables, Func<string, IReadOnlyCollection<string>> columns)
        {
            var table = Find(tables, appointmentsTable)
                ?? throw new InvalidOperationException($"Table des rendez-vous « {appointmentsTable} » introuvable dans la base Access. Vérifiez Paramètres → Recherche RDV.");
            var date = Require(columns(table), dateColumn, table, "date");
            return $"SELECT r.* FROM {Q(table)} r WHERE r.{Q(date)} >= ? AND r.{Q(date)} < ?";
        }

        private static string Require(IReadOnlyCollection<string> columns, string name, string table, string role) =>
            Pick(columns, name) ?? throw new InvalidOperationException(
                $"Champ {role} « {name} » introuvable dans la table « {table} ». Champs disponibles : {string.Join(", ", columns.OrderBy(c => c, StringComparer.OrdinalIgnoreCase))}. Vérifiez Paramètres → Recherche RDV.");

        internal static string? Find(IReadOnlyCollection<string> names, string wanted) =>
            names.FirstOrDefault(n => string.Equals(n, wanted?.Trim(), StringComparison.OrdinalIgnoreCase));

        internal static string? Pick(IReadOnlyCollection<string> columns, params string[] wanted) =>
            wanted.Select(w => Find(columns, w)).FirstOrDefault(c => c != null);

        internal static string Q(string value) => "[" + value.Replace("]", "]]") + "]";
    }
}
