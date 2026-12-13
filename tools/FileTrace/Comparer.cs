namespace FileTrace;

public enum ChangeKind
{
    Ajoute,
    Supprime,
    Modifie,
    /// <summary>Date changée mais contenu identique (fichier réécrit à l'identique).</summary>
    DateSeulement,
    /// <summary>Taille et date identiques mais contenu différent.</summary>
    ContenuSeulement,
    Attributs,
    /// <summary>Créé puis supprimé pendant l'action (vu seulement par la surveillance en direct).</summary>
    Temporaire,
}

public sealed record FileChange(ChangeKind Kind, string Path, FileEntry? Before, FileEntry? After, string Detail)
{
    public static string Label(ChangeKind kind) => kind switch
    {
        ChangeKind.Ajoute => "Ajouté",
        ChangeKind.Supprime => "Supprimé",
        ChangeKind.Modifie => "Modifié",
        ChangeKind.DateSeulement => "Date seulement",
        ChangeKind.ContenuSeulement => "Modifié (même taille et date)",
        ChangeKind.Attributs => "Attributs",
        ChangeKind.Temporaire => "Temporaire",
        _ => kind.ToString(),
    };
}

/// <summary>Résultat d'une action : photo avant, photo après, différences, événements vus en direct.</summary>
public sealed class ActionResult
{
    public string Name { get; init; } = "";
    public DateTime Started { get; init; }
    public DateTime Finished { get; init; }
    public List<FileChange> Changes { get; init; } = new();
    public List<WatchEvent> Events { get; init; } = new();
    public int FilesBefore { get; init; }
    public int FilesAfter { get; init; }
    public List<string> Errors { get; init; } = new();
}

public static class SnapshotComparer
{
    public static List<FileChange> Compare(Snapshot before, Snapshot after, IReadOnlyCollection<WatchEvent>? events = null)
    {
        var changes = new List<FileChange>();
        foreach (var (path, a) in after.Files)
        {
            if (!before.Files.TryGetValue(path, out var b))
            {
                changes.Add(new FileChange(ChangeKind.Ajoute, path, null, a, Sizes(null, a)));
                continue;
            }
            var change = CompareOne(b, a);
            if (change != null) changes.Add(change);
        }
        foreach (var (path, b) in before.Files)
            if (!after.Files.ContainsKey(path))
                changes.Add(new FileChange(ChangeKind.Supprime, path, b, null, Sizes(b, null)));

        if (events != null)
        {
            // Fichiers créés puis disparus pendant l'action : absents des deux photos.
            var transient = events
                .SelectMany(e => e.OldPath == null ? new[] { e.Path } : new[] { e.Path, e.OldPath })
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(p => !before.Files.ContainsKey(p) && !after.Files.ContainsKey(p))
                .Where(p => events.Any(e => Same(e.Path, p) && e.Kind is "Créé" or "Renommé")
                         || events.Any(e => Same(e.OldPath, p)))
                .Where(p => !Directory.Exists(p));
            foreach (var path in transient)
            {
                var seen = events.Where(e => Same(e.Path, path) || Same(e.OldPath, path)).ToList();
                var detail = string.Join(", ", seen.Select(e => $"{e.Time:HH:mm:ss.fff} {e.Kind}"
                    + (e.Kind == "Renommé" ? (Same(e.Path, path) ? $" depuis {System.IO.Path.GetFileName(e.OldPath)}" : $" en {System.IO.Path.GetFileName(e.Path)}") : "")));
                changes.Add(new FileChange(ChangeKind.Temporaire, path, null, null, detail));
            }
        }

        return changes.OrderBy(c => c.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool Same(string? a, string b) => a != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static FileChange? CompareOne(FileEntry b, FileEntry a)
    {
        var sizeChanged = a.Size != b.Size;
        var dateChanged = a.LastWriteUtc != b.LastWriteUtc;
        // Contenu : comparé par empreinte quand les deux côtés ont pu être lus.
        bool? contentChanged = a.Hash != null && b.Hash != null ? a.Hash != b.Hash : null;

        if (sizeChanged || contentChanged == true)
        {
            var kind = !sizeChanged && !dateChanged ? ChangeKind.ContenuSeulement : ChangeKind.Modifie;
            return new FileChange(kind, a.Path, b, a, Sizes(b, a));
        }
        if (dateChanged)
        {
            if (contentChanged == false)
                return new FileChange(ChangeKind.DateSeulement, a.Path, b, a, "réécrit avec un contenu identique");
            // Fichier trop gros ou illisible : impossible de savoir si le contenu a changé.
            return new FileChange(ChangeKind.Modifie, a.Path, b, a, "date changée (contenu non lu : " + (a.ReadError ?? b.ReadError ?? "fichier volumineux") + ")");
        }
        if (Normalize(a.Attributes) != Normalize(b.Attributes))
            return new FileChange(ChangeKind.Attributs, a.Path, b, a, $"{Normalize(b.Attributes)} → {Normalize(a.Attributes)}");
        return null;
    }

    private static FileAttributes Normalize(FileAttributes a) => a & ~FileAttributes.Normal;

    private static string Sizes(FileEntry? b, FileEntry? a)
    {
        if (b == null && a != null) return Format(a.Size);
        if (a == null && b != null) return Format(b.Size);
        if (a == null || b == null) return "";
        var delta = a.Size - b.Size;
        return delta == 0 ? $"{Format(a.Size)} (taille inchangée)" : $"{Format(b.Size)} → {Format(a.Size)} ({(delta > 0 ? "+" : "")}{delta:N0} o)";
    }

    public static string Format(long size) => size < 0 ? "?" : size switch
    {
        < 1024 => $"{size} o",
        < 1024 * 1024 => $"{size / 1024.0:0.#} Ko",
        < 1024L * 1024 * 1024 => $"{size / (1024.0 * 1024):0.#} Mo",
        _ => $"{size / (1024.0 * 1024 * 1024):0.##} Go",
    };
}
