using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace FileTrace;

/// <summary>État d'un fichier au moment de la photo.</summary>
public sealed record FileEntry(
    string Path,
    long Size,
    DateTime LastWriteUtc,
    FileAttributes Attributes,
    string? Hash,
    string? Text,
    string? ReadError);

public sealed class SnapshotOptions
{
    /// <summary>Dossiers (ou fichiers isolés) à photographier.</summary>
    public List<string> Roots { get; set; } = new();
    public bool IncludeSubfolders { get; set; } = true;
    /// <summary>Motifs exclus, ex. <c>*.mdb</c>, <c>*.ldb</c>, <c>Photos\*</c>.</summary>
    public List<string> Exclusions { get; set; } = new();
    /// <summary>Les fichiers plus gros ne sont pas lus : seules taille et date sont comparées.</summary>
    public long HashMaxBytes { get; set; } = 50L * 1024 * 1024;
    /// <summary>Les fichiers texte jusqu'à cette taille sont gardés en mémoire pour afficher les lignes changées.</summary>
    public long TextMaxBytes { get; set; } = 2L * 1024 * 1024;
    /// <summary>Relit tous les fichiers même si taille et date n'ont pas bougé (plus lent).</summary>
    public bool AlwaysRehash { get; set; }

    public static readonly string[] DefaultTextExtensions =
    {
        ".ini", ".txt", ".xml", ".cfg", ".conf", ".log", ".csv", ".json", ".eml", ".htm", ".html",
        ".par", ".bat", ".cmd", ".reg", ".inf", ".map", ".idc", ".bas", ".sql", ".lst", ".dat",
    };
    public HashSet<string> TextExtensions { get; set; } = new(DefaultTextExtensions, StringComparer.OrdinalIgnoreCase);
}

public sealed class Snapshot
{
    public DateTime TakenAt { get; init; }
    public Dictionary<string, FileEntry> Files { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Dossiers inaccessibles rencontrés pendant le parcours.</summary>
    public List<string> Errors { get; init; } = new();

    /// <summary>
    /// Photographie les dossiers. Si <paramref name="previous"/> est fourni, un fichier dont la taille et la date
    /// n'ont pas changé reprend son empreinte et son texte sans être relu (sauf <see cref="SnapshotOptions.AlwaysRehash"/>).
    /// </summary>
    public static Snapshot Take(SnapshotOptions options, Snapshot? previous = null, IProgress<string>? progress = null, CancellationToken cancel = default)
    {
        var filter = new PathFilter(options.Exclusions);
        var result = new Snapshot { TakenAt = DateTime.Now };
        var count = 0;
        foreach (var root in options.Roots.Select(r => r.Trim()).Where(r => r.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(root))
            {
                Add(new FileInfo(root), System.IO.Path.GetDirectoryName(root) ?? root);
                continue;
            }
            if (!Directory.Exists(root))
            {
                result.Errors.Add($"Introuvable : {root}");
                continue;
            }
            var pending = new Stack<DirectoryInfo>();
            pending.Push(new DirectoryInfo(root));
            while (pending.Count > 0)
            {
                cancel.ThrowIfCancellationRequested();
                var dir = pending.Pop();
                FileSystemInfo[] items;
                try { items = dir.GetFileSystemInfos(); }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
                {
                    result.Errors.Add($"{dir.FullName} : {ex.Message}");
                    continue;
                }
                foreach (var item in items)
                {
                    if (filter.IsExcluded(item.FullName, root)) continue;
                    if (item is DirectoryInfo sub)
                    {
                        // Ne pas suivre les jonctions/liens symboliques (boucles possibles).
                        if (options.IncludeSubfolders && !sub.Attributes.HasFlag(FileAttributes.ReparsePoint)) pending.Push(sub);
                    }
                    else if (item is FileInfo file)
                    {
                        Add(file, root);
                    }
                }
            }
        }
        return result;

        void Add(FileInfo file, string root)
        {
            cancel.ThrowIfCancellationRequested();
            FileEntry entry;
            try
            {
                file.Refresh();
                entry = Read(file, options, previous?.Files.GetValueOrDefault(file.FullName));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                entry = new FileEntry(file.FullName, -1, DateTime.MinValue, 0, null, null, ex.Message);
            }
            result.Files[file.FullName] = entry;
            if (++count % 200 == 0) progress?.Report($"{count} fichiers… {file.DirectoryName}");
        }
    }

    private static FileEntry Read(FileInfo file, SnapshotOptions options, FileEntry? previous)
    {
        var size = file.Length;
        var written = file.LastWriteTimeUtc;
        var attributes = file.Attributes;
        if (previous != null && !options.AlwaysRehash && previous.ReadError == null
            && previous.Size == size && previous.LastWriteUtc == written)
            return previous with { Attributes = attributes };

        if (size > options.HashMaxBytes)
            return new FileEntry(file.FullName, size, written, attributes, null, null, null);

        byte[] bytes;
        try
        {
            // Partage maximal : le fichier peut être ouvert par StudioVision pendant la photo.
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new FileEntry(file.FullName, size, written, attributes, null, null, "illisible : " + ex.Message);
        }
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        string? text = null;
        if (bytes.Length <= options.TextMaxBytes && options.TextExtensions.Contains(file.Extension) && !LooksBinary(bytes))
            text = Decode(bytes);
        return new FileEntry(file.FullName, bytes.LongLength, written, attributes, hash, text, null);
    }

    /// <summary>Présence d'octets nuls : probablement pas du texte (sauf UTF-16 avec BOM).</summary>
    internal static bool LooksBinary(byte[] bytes)
    {
        if (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF))) return false;
        var limit = Math.Min(bytes.Length, 8192);
        for (var i = 0; i < limit; i++) if (bytes[i] == 0) return true;
        return false;
    }

    /// <summary>UTF-8/UTF-16 si détectés, sinon Latin-1 (proche de l'ANSI des vieux fichiers .ini Windows).</summary>
    internal static string Decode(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(bytes); }
    }
}

/// <summary>
/// Motifs d'exclusion séparés par <c>;</c> ou retour à la ligne. Un motif sans <c>\</c> s'applique au nom
/// (fichier ou dossier) : <c>*.mdb</c>, <c>Photos</c>. Un motif avec <c>\</c> s'applique au chemin relatif
/// au dossier surveillé ou au chemin complet : <c>sauvegarde studiovision\*</c>, <c>C:\Studiov2000\Photos\*</c>.
/// </summary>
public sealed class PathFilter
{
    private readonly List<Regex> _names = new();
    private readonly List<Regex> _paths = new();

    public PathFilter(IEnumerable<string> patterns)
    {
        foreach (var raw in patterns)
        {
            var p = raw.Trim().Replace('/', '\\').TrimEnd('\\');
            if (p.Length == 0) continue;
            var regex = new Regex("^" + Regex.Escape(p).Replace(@"\*", ".*").Replace(@"\?", ".") + "$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            (p.Contains('\\') ? _paths : _names).Add(regex);
        }
    }

    public static List<string> Split(string text) =>
        text.Split(new[] { ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    public bool IsExcluded(string fullPath, string? root = null)
    {
        var name = System.IO.Path.GetFileName(fullPath.TrimEnd('\\', '/'));
        if (_names.Any(r => r.IsMatch(name))) return true;
        if (_paths.Count == 0) return false;
        var full = fullPath.Replace('/', '\\');
        if (_paths.Any(r => r.IsMatch(full))) return true;
        if (root != null)
        {
            var rel = System.IO.Path.GetRelativePath(root, fullPath).Replace('/', '\\');
            if (_paths.Any(r => r.IsMatch(rel))) return true;
        }
        return false;
    }
}
