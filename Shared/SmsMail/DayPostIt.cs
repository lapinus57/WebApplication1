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
}
