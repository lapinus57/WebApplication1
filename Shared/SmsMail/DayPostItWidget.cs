using System;
using System.Collections.Generic;
using System.Linq;

namespace EyeChat.SmsMail
{
    /// <summary>
    /// Texte du widget du post-it (petite fenêtre posée au-dessus de la barre des tâches, Windows 10 et 11) : le patient du dossier
    /// ouvert, puis une ligne courte par personne (cotation, délai, ordonnance), sans les commentaires.
    /// </summary>
    public static class DayPostItWidget
    {
        public const int MaxLines = 4;
        public const string Empty = "Post-it : aucun dossier ouvert";

        public sealed record Content(string Title, IReadOnlyList<string> Lines, bool HasNote);

        /// <param name="pastDay">Ancienne consultation ouverte : post-it de ce jour-là (lecture), daté dans le titre.</param>
        public static Content Build(DayPostIt? note, DateTime? pastDay = null)
        {
            if (note == null)
                return pastDay is DateTime d ? new Content($"Post-it du {d:dd/MM/yy} : aucun", Array.Empty<string>(), false) : new Content(Empty, Array.Empty<string>(), false);
            var me = note.Members.FirstOrDefault(m => m.PatientId == note.PatientId);
            var mine = note.Lines.FirstOrDefault(l => l.PatientId == note.PatientId);
            var name = (mine?.Name is { Length: > 0 } n ? n : me?.Name ?? "").Trim();
            var title = "📝 " + (name.Length > 0 ? name : "Post-it du jour")
                + (note.Members.Count > 1 ? $" · famille de {note.Members.Count}" : "")
                + (pastDay is DateTime day ? $" · {day:dd/MM/yy}" : "");
            // Le patient du dossier d'abord, puis les autres dans l'ordre de la famille.
            var order = note.Members.Select((m, i) => (m.PatientId, i)).ToDictionary(x => x.PatientId, x => x.i);
            var lines = note.Lines
                .Where(l => !string.IsNullOrWhiteSpace(l.Cotation) || !string.IsNullOrWhiteSpace(l.Delay) || !string.IsNullOrWhiteSpace(l.Ordo))
                .OrderBy(l => l.PatientId == note.PatientId ? -1 : order.TryGetValue(l.PatientId, out var i) ? i : int.MaxValue)
                .Select(l => l.Display().Split('\n')[0].Trim())
                .Where(t => t.Length > 0)
                .ToList();
            var shown = lines.Take(MaxLines).ToList();
            if (lines.Count > MaxLines) shown.Add($"+ {lines.Count - MaxLines} autre(s)…");
            if (shown.Count == 0) shown.Add(note.Text.Trim().Length > 0 ? FirstLine(note.Text) : "Pas encore de cotation");
            return new Content(title, shown, true);
        }

        /// <summary>Post-it complet (clic sur le widget d'une ancienne consultation) : toutes les lignes et la note, en lecture.</summary>
        public static string Full(DayPostIt? note, DateTime? pastDay = null)
        {
            var head = Build(note, pastDay).Title;
            if (note == null) return head;
            var order = note.Members.Select((m, i) => (m.PatientId, i)).ToDictionary(x => x.PatientId, x => x.i);
            var lines = note.Lines
                .OrderBy(l => l.PatientId == note.PatientId ? -1 : order.TryGetValue(l.PatientId, out var i) ? i : int.MaxValue)
                .Select(l => l.Display().Trim()).Where(t => t.Length > 0);
            var parts = new List<string> { head };
            parts.AddRange(lines);
            if (note.Text.Trim().Length > 0) parts.Add(note.Text.Trim());
            return string.Join(Environment.NewLine + Environment.NewLine, parts);
        }

        private static string FirstLine(string text)
        {
            var line = text.Replace("\r", "").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
            return line.Length > 70 ? line[..70] + "…" : line;
        }
    }
}
