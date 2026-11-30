using System;
using System.IO;
using System.Text;

namespace Client.SmsMail.Services
{
    /// <summary>
    /// Fichier STUDIOV.INI de StudioV : à chaque ouverture d'un dossier, StudioV y écrit le numéro du patient
    /// (<c>[Echange] NumPat=…</c>). EyeChat le lit seulement, jamais il ne l'écrit.
    /// </summary>
    public static class StudioIni
    {
        public const string DefaultPath = @"C:\Studiov2000\STUDIOV.INI";

        /// <summary>Numéro du patient ouvert (<c>NumPat</c> de la section <c>[Echange]</c>), ou null.</summary>
        public static int? OpenPatient(string content) => Value(content, "NumPat");

        /// <summary>Numéro de la consultation ouverte (<c>NumConsult</c>), ou null.</summary>
        public static int? OpenConsultation(string content) => Value(content, "NumConsult");

        /// <summary>
        /// Une consultation est « créée » quand son numéro dépasse tous ceux déjà vus sur ce poste : rouvrir un ancien dossier
        /// redonne un numéro plus ancien. Renvoie aussi le plus grand numéro vu, à garder pour la fois suivante.
        /// </summary>
        public static (bool IsNew, long MaxSeen) NewConsultation(int? consultation, long maxSeen)
            => consultation is int c && c > maxSeen ? (maxSeen > 0, c) : (false, maxSeen);

        private static int? Value(string content, string key)
        {
            var inExchange = false;
            foreach (var raw in (content ?? string.Empty).Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("[", StringComparison.Ordinal))
                {
                    inExchange = line.Equals("[Echange]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }
                if (!inExchange) continue;
                var eq = line.IndexOf('=');
                if (eq <= 0 || !line[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
                return int.TryParse(line[(eq + 1)..].Trim(), out var id) && id > 0 ? id : null;
            }
            return null;
        }

        /// <summary>Marque d'une fiche patient ouverte dans le titre de StudioV (les initiales entre crochets sont ignorées).</summary>
        public const string PatientFicheMarker = "Fiche PATIENTS";

        /// <summary>
        /// Titre de la fenêtre StudioV : vrai s'il contient « Fiche PATIENTS » (fiche ouverte), faux pour une autre fenêtre
        /// StudioV (« [RM] - StudioVision », autres écrans), null si ce n'est pas StudioV.
        /// </summary>
        public static bool? DossierOpen(string? windowTitle)
        {
            var title = windowTitle ?? string.Empty;
            if (title.IndexOf("StudioVision", StringComparison.OrdinalIgnoreCase) < 0) return null;
            return title.IndexOf(PatientFicheMarker, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>Date et heure de la fiche ouverte, lues dans le titre « [RM] - StudioVision - [Fiche PATIENTS - 27/11/2026 - 18:11] ».</summary>
        public static DateTime? FicheDate(string? windowTitle)
        {
            var m = System.Text.RegularExpressions.Regex.Match(windowTitle ?? string.Empty, @"(\d{1,2}/\d{1,2}/\d{4})(?:\s*-\s*(\d{1,2}:\d{2}))?");
            if (!m.Success || DossierOpen(windowTitle) != true) return null;
            var text = m.Groups[1].Value + (m.Groups[2].Success ? " " + m.Groups[2].Value : "");
            return DateTime.TryParseExact(text, new[] { "d/M/yyyy H:mm", "d/M/yyyy" }, System.Globalization.CultureInfo.GetCultureInfo("fr-FR"),
                System.Globalization.DateTimeStyles.None, out var date) ? date : null;
        }

        private static readonly System.Text.RegularExpressions.Regex ConsultationDatePattern = new(
            @"\bdu\s+(?:lundi|mardi|mercredi|jeudi|vendredi|samedi|dimanche)\s+(\d{1,2})(?:er)?\s+(janvier|f[ée]vrier|mars|avril|mai|juin|juillet|ao[ûu]t|septembre|octobre|novembre|d[ée]cembre)\s+(\d{4})",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        /// <summary>
        /// Date de la consultation ouverte, lue dans le titre d'un onglet de la fiche : « REFRACTION de Monsieur X , 63 Ans - du
        /// lundi 13 octobre 2025 ». (La date du titre principal « Fiche PATIENTS - 30/11/2026 - 06:59 » est l'heure du moment.)
        /// </summary>
        public static DateTime? ConsultationDate(string? windowTitle)
        {
            var m = ConsultationDatePattern.Match(windowTitle ?? string.Empty);
            if (!m.Success) return null;
            var month = m.Groups[2].Value.ToLowerInvariant().Replace('é', 'e').Replace('û', 'u') switch
            {
                "janvier" => 1, "fevrier" => 2, "mars" => 3, "avril" => 4, "mai" => 5, "juin" => 6, "juillet" => 7,
                "aout" => 8, "septembre" => 9, "octobre" => 10, "novembre" => 11, "decembre" => 12, _ => 0,
            };
            if (month == 0 || !int.TryParse(m.Groups[1].Value, out var day) || !int.TryParse(m.Groups[3].Value, out var year)) return null;
            try { return new DateTime(year, month, day); } catch (ArgumentOutOfRangeException) { return null; }
        }

        /// <summary>Lit le fichier sans gêner StudioV (partage lecture/écriture), en ANSI comme StudioV l'écrit.</summary>
        public static string Read(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.Latin1, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
    }
}
