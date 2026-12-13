using System.Text;

namespace FileTrace;

public static class Report
{
    /// <summary>Détail affichable d'un changement : lignes modifiées pour un fichier texte.</summary>
    public static string Detail(FileChange change)
    {
        var sb = new StringBuilder();
        sb.AppendLine(change.Path);
        sb.AppendLine($"{FileChange.Label(change.Kind)} — {change.Detail}");
        if (change.Before != null) sb.AppendLine($"Avant : {SnapshotComparer.Format(change.Before.Size)}, modifié le {Local(change.Before.LastWriteUtc)}");
        if (change.After != null) sb.AppendLine($"Après : {SnapshotComparer.Format(change.After.Size)}, modifié le {Local(change.After.LastWriteUtc)}");
        sb.AppendLine();

        var before = change.Before?.Text;
        var after = change.After?.Text;
        if (change.Kind == ChangeKind.Ajoute && after != null)
        {
            sb.AppendLine("Contenu du nouveau fichier :");
            sb.AppendLine(Truncate(after));
        }
        else if (change.Kind == ChangeKind.Supprime && before != null)
        {
            sb.AppendLine("Contenu du fichier supprimé :");
            sb.AppendLine(Truncate(before));
        }
        else if (before != null && after != null && before != after)
        {
            if (Path.GetExtension(change.Path).Equals(".ini", StringComparison.OrdinalIgnoreCase))
            {
                var ini = TextDiff.IniChanges(before, after);
                if (ini.Count > 0)
                {
                    sb.AppendLine("Clés modifiées :");
                    foreach (var line in ini) sb.AppendLine("  " + line);
                    sb.AppendLine();
                }
            }
            sb.AppendLine("Lignes changées (- avant, + après) :");
            sb.AppendLine(TextDiff.Format(before, after));
        }
        else if (change.Kind is ChangeKind.Modifie or ChangeKind.ContenuSeulement)
        {
            sb.AppendLine(change.After?.Text == null && change.Before?.Text == null
                ? "Fichier binaire ou trop gros pour afficher les lignes : seule la modification est signalée."
                : "Texte non disponible d'un des deux côtés.");
        }
        return sb.ToString();
    }

    public static string Build(IEnumerable<ActionResult> actions, bool withDetails)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"FileTrace — rapport du {DateTime.Now:dd/MM/yyyy HH:mm}");
        foreach (var action in actions)
        {
            sb.AppendLine();
            sb.AppendLine(new string('=', 78));
            sb.AppendLine($"Action : {action.Name}");
            sb.AppendLine($"De {action.Started:HH:mm:ss} à {action.Finished:HH:mm:ss} — {action.FilesBefore} fichiers avant, {action.FilesAfter} après");
            if (action.Changes.Count == 0) sb.AppendLine("Aucun fichier modifié.");
            foreach (var group in action.Changes.GroupBy(c => c.Kind).OrderBy(g => g.Key))
            {
                sb.AppendLine();
                sb.AppendLine($"{FileChange.Label(group.Key)} ({group.Count()}) :");
                foreach (var c in group) sb.AppendLine($"  {c.Path}   [{c.Detail}]");
            }
            if (withDetails)
            {
                foreach (var c in action.Changes.Where(c => c.Before?.Text != null || c.After?.Text != null))
                {
                    sb.AppendLine();
                    sb.AppendLine(new string('-', 78));
                    sb.Append(Detail(c));
                }
            }
            if (action.Events.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"Événements vus en temps réel ({action.Events.Count}) :");
                foreach (var e in action.Events)
                    sb.AppendLine($"  {e.Time:HH:mm:ss.fff}  {e.Kind,-9} {e.Path}{(e.OldPath != null ? "  (ancien nom : " + e.OldPath + ")" : "")}{(e.Note != null ? "  — " + e.Note : "")}");
                if (withDetails)
                {
                    foreach (var e in action.Events.Where(e => e.Diff != null || e.Text != null))
                    {
                        sb.AppendLine();
                        sb.AppendLine(new string('-', 78));
                        sb.Append(LiveWatcher.Describe(e));
                    }
                }
            }
            foreach (var error in action.Errors) sb.AppendLine("! " + error);
        }
        return sb.ToString();
    }

    private static string Local(DateTime utc) => utc == DateTime.MinValue ? "?" : utc.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss");

    private static string Truncate(string text) => text.Length <= 20_000 ? text : text[..20_000] + "\n… (tronqué)";
}
