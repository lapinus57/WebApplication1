using System;
using System.Collections.Generic;
using System.Linq;

namespace EyeChat.SmsMail
{
    /// <summary>Membre de la famille sur le post-it du jour, avec son rendez-vous du jour s'il en a un.</summary>
    public sealed class DayPostItMember
    {
        public int PatientId { get; set; }
        public string Name { get; set; } = string.Empty;
        /// <summary>Heure du rendez-vous ce jour-là, ou null s'il n'en a pas.</summary>
        public DateTime? AppointmentTime { get; set; }
        /// <summary>Pour « + personne » : a déjà un post-it aujourd'hui (il sera regroupé avec celui-ci).</summary>
        public bool HasPostIt { get; set; }
    }

    /// <summary>
    /// Post-it EyeChat d'une famille pour un jour (cotations…) : un seul par famille et par jour, gardé par le serveur,
    /// affiché sur tous les postes à l'ouverture du dossier d'un membre. Il ne touche jamais aux post-it de StudioV.
    /// </summary>
    public sealed class DayPostIt
    {
        public int PatientId { get; set; }
        public DateTime Day { get; set; }
        public string Text { get; set; } = string.Empty;
        public string Color { get; set; } = "#FFF8B0";
        public string UpdatedBy { get; set; } = string.Empty;
        public DateTime? UpdatedAt { get; set; }
        /// <summary>Version du texte : un poste n'écrase jamais une version qu'il n'a pas vue (voir <see cref="DayPostItSaveResult"/>).</summary>
        public long Revision { get; set; }
        /// <summary>Patients qui partagent ce post-it (famille au moment de la première saisie, ou le patient seul).</summary>
        public List<DayPostItMember> Members { get; set; } = new();
        /// <summary>La ligne de chaque patient déjà saisie (« Bernard OR 6-1ok GOU »).</summary>
        public List<DayPostItLine> Lines { get; set; } = new();
    }

    /// <summary>
    /// Ligne d'un patient dans le post-it du jour : cotation (libre), délai du prochain RDV (« 6-1 », « 1,5 »…), RDV fixé
    /// (« ok » après le délai ; jamais après « 2 ») et ordonnances (LUN, LEN, GOU).
    /// </summary>
    public sealed class DayPostItLine
    {
        public int PatientId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Cotation { get; set; } = string.Empty;
        public string Delay { get; set; } = string.Empty;
        public bool Fixed { get; set; }
        /// <summary>Ordonnances, en saisie libre (« LUN GOU »…).</summary>
        public string Ordo { get; set; } = string.Empty;
        /// <summary>Commentaire libre du patient, affiché sur une deuxième ligne.</summary>
        public string Comment { get; set; } = string.Empty;
        public string UpdatedBy { get; set; } = string.Empty;
        public DateTime? UpdatedAt { get; set; }

        /// <summary>Raccourcis proposés ; le délai et l'ordonnance restent en saisie libre.</summary>
        public static readonly string[] CommonCotations = { "CS", "OR", "CV", "V3F", "DE20" };

        /// <summary>
        /// Boutons du prochain RDV, une rangée par unité : (texte du bouton, texte écrit dans la case). « 2an » : contrôle dans
        /// 2 ans, jamais fixé. « 6-1 » = 6 mois puis 1 an ; « 4-8-12 » = 4, 8 puis 12 mois ; « 3+3mois » = deux RDV à 3 mois.
        /// </summary>
        public static readonly (string Unit, (string Label, string Text)[] Values)[] DelayRows =
        {
            ("Jours", new[] { ("1", "1j"), ("2", "2j"), ("3", "3j"), ("4", "4j"), ("lun", "lun"), ("mar", "mar"), ("mer", "mer"), ("jeu", "jeu"), ("ven", "ven") }),
            ("Semaines", new[] { ("1", "1sem"), ("1,5", "1,5sem"), ("2", "2sem"), ("3", "3sem"), ("4", "4sem") }),
            ("Mois", new[] { ("1", "1mois"), ("1,5", "1,5mois"), ("2", "2mois"), ("3", "3mois"), ("4/6", "4/6mois"), ("3+3", "3+3mois"), ("6-1", "6-1"), ("4-8-12", "4-8-12") }),
            ("Ans", new[] { ("1", "1an"), ("1,5", "1,5an"), ("2", "2an") }),
            // Le patient a déjà ses rendez-vous : rien à fixer (pas de « ok », ignoré par « RDV fixés ? »).
            ("Déjà", new[] { ("a les RDV", AlreadyHasAppointments) }),
        };

        public const string AlreadyHasAppointments = "a les rdv";
        public static readonly string[] Ordonnances = { "LUN", "LEN", "GOU" };

        /// <summary>Cotations d'un examen fait par l'orthoptiste : le patient doit être dans la liste des patients d'EyeChat.</summary>
        public static readonly string[] ExamCotations = { "OR", "V3F" };

        /// <summary>Examens de la cotation (« OR », « CS V3F », « OR DE20 », « OR V3F DE20 » → « OR + V3F ») ; null : aucun.</summary>
        public static string? ExamIn(string? cotation)
        {
            var found = (cotation ?? string.Empty).ToUpperInvariant().Split(new[] { ' ', '+', ',', ';', '/', '-' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(code => ExamCotations.Contains(code)).Distinct().ToList();
            return found.Count == 0 ? null : string.Join(" + ", found);
        }

        /// <summary>
        /// Le patient du post-it (« Jean HUMBERT ») est-il dans la liste des patients d'EyeChat (nom et prénom saisis à la main) ?
        /// Comparaison sans accents ni majuscules ; le nom doit correspondre, et le prénom aussi s'il a été saisi.
        /// </summary>
        public static bool InExamList(string? postItName, IEnumerable<(string LastName, string FirstName)> listed)
        {
            var words = Words(postItName);
            if (words.Count == 0) return true; // rien à comparer : pas d'alerte
            foreach (var (last, first) in listed)
            {
                var lastWords = Words(last);
                if (lastWords.Count == 0 || !lastWords.All(words.Contains)) continue;
                var firstWords = Words(first);
                if (firstWords.Count == 0 || firstWords.Any(words.Contains)) return true;
            }
            return false;
        }

        private static List<string> Words(string? text)
        {
            var normalized = (text ?? string.Empty).Normalize(System.Text.NormalizationForm.FormD);
            var letters = new System.Text.StringBuilder();
            foreach (var ch in normalized)
            {
                var category = System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch);
                if (category == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
                letters.Append(char.IsLetter(ch) ? char.ToUpperInvariant(ch) : ' ');
            }
            return letters.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        }

        /// <summary>
        /// « 2 » (ou « 2 ans ») : contrôle dans 2 ans, le rendez-vous n'est pas fixé, il ne peut donc pas être suivi de « ok ».
        /// Tous les autres délais (« 2 sem », « 2 mois », « 1,5 an »…) se fixent.
        /// </summary>
        public static bool CanBeFixed(string? delay)
        {
            var d = (delay ?? string.Empty).Trim();
            if (d.EndsWith("ok", StringComparison.OrdinalIgnoreCase)) d = d[..^2].Trim();
            return d.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(d, @"^2\s*(a|an|ans)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                && !System.Text.RegularExpressions.Regex.IsMatch(d, @"^a\s+(les|ses)\s+rdv", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        /// <summary>Nombre de rendez-vous qu'il faut avoir pris : « 6-1 » → 2, « 4-8-12 » → 3, « 3+3 mois » → 2, « 1,5 » ou « 4/6 mois » → 1.</summary>
        public static int ExpectedAppointments(string? delay)
        {
            var d = (delay ?? string.Empty).Trim();
            if (d.EndsWith("ok", StringComparison.OrdinalIgnoreCase)) d = d[..^2];
            return Math.Max(1, d.Split(new[] { '-', '+' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length);
        }

        public bool IsEmpty => Cotation.Trim().Length == 0 && Delay.Trim().Length == 0 && Ordo.Trim().Length == 0 && Comment.Trim().Length == 0;

        /// <summary>« Bernard DUPONT OR 6-1ok GOU », puis le commentaire éventuel sur une deuxième ligne.</summary>
        public string Display()
        {
            var delay = Delay.Trim();
            if (delay.EndsWith("ok", StringComparison.OrdinalIgnoreCase)) delay = delay[..^2].Trim();
            var parts = new[] { Name, Cotation.Trim(), delay.Length > 0 ? delay + (Fixed && CanBeFixed(delay) ? "ok" : "") : "", Ordo.Trim() };
            var text = string.Join(" ", parts.Where(p => p.Length > 0));
            // Le commentaire va sur une deuxième ligne, sous celle du patient.
            return Comment.Trim().Length > 0 ? (text + "\n" + Comment.Trim()).Trim() : text;
        }

        /// <summary>Le post-it de la famille, comme sur StudioV : une ligne par patient, séparées par des étoiles.</summary>
        public static string FamilyText(IEnumerable<DayPostItLine> lines)
            => string.Join("\n*****************************\n", lines.Where(l => !l.IsEmpty).Select(l => l.Display()));
    }

    /// <summary>Prochain rendez-vous d'une personne du post-it : déjà fixé avant, ou fixé le jour du post-it (date de prise du RDV).</summary>
    public sealed class DayPostItAppointment
    {
        public int PatientId { get; set; }
        public DateTime Start { get; set; }
        public bool FixedToday { get; set; }
    }

    /// <summary>Résultat de « RDV fixés ? » : pour chaque ligne avec un délai, le prochain RDV trouvé dans l'agenda.</summary>
    public sealed class DayPostItFixedCheck
    {
        public int PatientId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Delay { get; set; } = string.Empty;
        public DateTime? NextAppointment { get; set; }
        /// <summary>Rendez-vous à venir trouvés / attendus (« 4-8-12 » : 3).</summary>
        public int Found { get; set; }
        public int Expected { get; set; } = 1;
        public List<DateTime> Appointments { get; set; } = new();
        /// <summary>Tous les rendez-vous attendus sont pris.</summary>
        public bool Fixed { get; set; }
    }

    /// <summary>Résultat d'un enregistrement : refusé si un autre poste a enregistré entre-temps (on renvoie alors son texte).</summary>
    public sealed class DayPostItSaveResult
    {
        public bool Saved { get; set; }
        public long Revision { get; set; }
        /// <summary>En cas de refus : le texte enregistré par l'autre poste, et qui l'a écrit.</summary>
        public string CurrentText { get; set; } = string.Empty;
        public string UpdatedBy { get; set; } = string.Empty;
    }

    public static class DayPostItMerge
    {
        /// <summary>
        /// Deux postes ont modifié le même post-it en même temps : on garde le texte de ce poste et on y ajoute, à la fin, les
        /// lignes de l'autre poste qu'il n'a pas (une cotation saisie ailleurs n'est jamais perdue).
        /// </summary>
        public static string Merge(string mine, string theirs)
        {
            static string[] Lines(string t) => (t ?? string.Empty).Replace("\r\n", "\n").Split('\n');
            var mineLines = Lines(mine).ToList();
            var known = new HashSet<string>(mineLines.Select(l => l.Trim()), StringComparer.OrdinalIgnoreCase);
            var added = Lines(theirs).Where(l => l.Trim().Length > 0 && known.Add(l.Trim())).ToList();
            if (added.Count == 0) return mine ?? string.Empty;
            while (mineLines.Count > 0 && mineLines[^1].Trim().Length == 0) mineLines.RemoveAt(mineLines.Count - 1);
            return string.Join("\n", mineLines.Concat(added));
        }
    }

    /// <summary>Fonctionnement du post-it du jour choisi pour un poste sur le serveur (Configuration → Postes).</summary>
    public static class DayPostItMode
    {
        /// <summary>Réglé sur le poste lui-même (Paramètres → Système).</summary>
        public const string Local = "";
        public const string Off = "off";
        public const string Edit = "edit";
        public const string Read = "read";
        public static readonly string[] All = { Local, Off, Edit, Read };

        public static string Normalize(string? mode) => All.Contains((mode ?? "").Trim().ToLowerInvariant()) ? (mode ?? "").Trim().ToLowerInvariant() : Local;

        public static string Label(string? mode) => Normalize(mode) switch
        {
            Off => "Désactivé",
            Edit => "Saisie (ligne du patient)",
            Read => "Lecture seule (encaissement)",
            _ => "Réglé sur le poste",
        };
    }

    /// <summary>Réglages d'un poste décidés par le serveur, envoyés à la connexion et à chaque changement.</summary>
    public sealed class WorkstationPolicy
    {
        public string DayPostIt { get; set; } = DayPostItMode.Local;
        /// <summary>Raccourcis clavier (F5 à F12, Ctrl+E) : "" réglé sur le poste, "on", "off".</summary>
        public string HotKeys { get; set; } = HotKeysMode.Local;
    }

    /// <summary>
    /// Ce qu'un poste annonce au serveur à chaque connexion, pour compléter la liste des postes de la configuration complète :
    /// son nom de configuration (« Sec 1 », vide s'il n'en a pas), son nom Windows et ses raccourcis d'examens (Maj/Ctrl + F9 à F12,
    /// identifiants d'examen). Rien d'autre : ni mot de passe, ni donnée patient.
    /// </summary>
    public sealed class WorkstationReport
    {
        public string WorkstationName { get; set; } = "";
        public string MachineName { get; set; } = "";
        /// <summary>« ShiftF9Exam » … « CtrlF12Exam » → identifiant d'examen.</summary>
        public System.Collections.Generic.Dictionary<string, string> Exams { get; set; } = new();
    }

    public static class HotKeysMode
    {
        public const string Local = "";
        public const string On = "on";
        public const string Off = "off";
        public static readonly string[] All = { Local, On, Off };

        public static string Normalize(string? mode) => All.Contains((mode ?? "").Trim().ToLowerInvariant()) ? (mode ?? "").Trim().ToLowerInvariant() : Local;

        public static string Label(string? mode) => Normalize(mode) switch
        {
            On => "Activés",
            Off => "Désactivés",
            _ => "Réglés sur le poste",
        };
    }
}
