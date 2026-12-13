using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace FileTrace;

/// <summary>Un événement vu en temps réel, avec le contenu lu à cet instant.</summary>
public sealed record WatchEvent(DateTime Time, string Kind, string Path, string? OldPath)
{
    public bool IsDirectory { get; init; }
    public long? Size { get; init; }
    public string? Hash { get; init; }
    /// <summary>Contenu texte lu juste après l'événement (ou dernier contenu connu pour une suppression).</summary>
    public string? Text { get; init; }
    /// <summary>Lignes changées par rapport à la version précédente vue (photo avant ou événement précédent).</summary>
    public string? Diff { get; init; }
    /// <summary>Clés .ini changées par rapport à la version précédente.</summary>
    public List<string>? IniChanges { get; init; }
    public string? Note { get; init; }
    /// <summary>Copie de cette version, si la capture est activée.</summary>
    public string? CopyPath { get; init; }
}

/// <summary>
/// Surveillance en temps réel : chaque fichier est relu dès qu'il change, pour garder ce qui y a été écrit
/// même s'il est effacé ou remis dans son état d'origine juste après. Voit aussi les fichiers temporaires.
/// </summary>
public sealed class LiveWatcher : IDisposable
{
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly List<WatchEvent> _events = new();
    private readonly BlockingCollection<WatchEvent> _queue = new();
    private readonly Dictionary<string, (string? Hash, string? Text)> _known = new(StringComparer.OrdinalIgnoreCase);
    private readonly PathFilter _filter;
    private readonly SnapshotOptions _options;
    private readonly Snapshot? _baseline;
    private readonly string? _captureFolder;
    private readonly Task _worker;
    private readonly object _lock = new();
    private bool _stopped;

    public int Overflows { get; private set; }
    /// <summary>Événements « Modifié » ignorés car le contenu n'avait pas changé (Windows en envoie plusieurs par écriture).</summary>
    public int Duplicates { get; private set; }
    public int Count { get { lock (_lock) return _events.Count; } }
    public List<string> Errors { get; } = new();

    /// <param name="baseline">Photo avant : sert de version précédente pour la première modification d'un fichier.</param>
    /// <param name="captureFolder">Si renseigné, chaque nouvelle version d'un fichier y est copiée.</param>
    public LiveWatcher(SnapshotOptions options, Snapshot? baseline = null, string? captureFolder = null)
    {
        _options = options;
        _baseline = baseline;
        _captureFolder = captureFolder;
        _filter = new PathFilter(options.Exclusions);
        if (_captureFolder != null) Directory.CreateDirectory(_captureFolder);
        _worker = Task.Run(Process);

        foreach (var root in options.Roots.Select(r => r.Trim()).Where(r => r.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var isFile = File.Exists(root);
                var dir = isFile ? System.IO.Path.GetDirectoryName(root)! : root;
                if (!Directory.Exists(dir)) { Errors.Add($"Introuvable : {root}"); continue; }
                var watcher = new FileSystemWatcher(dir)
                {
                    IncludeSubdirectories = !isFile && options.IncludeSubfolders,
                    InternalBufferSize = 64 * 1024,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
                                 | NotifyFilters.Size | NotifyFilters.Attributes | NotifyFilters.CreationTime,
                };
                if (isFile) watcher.Filter = System.IO.Path.GetFileName(root);
                watcher.Created += (_, e) => Add("Créé", e.FullPath, null, dir);
                watcher.Changed += (_, e) => Add("Modifié", e.FullPath, null, dir);
                watcher.Deleted += (_, e) => Add("Supprimé", e.FullPath, null, dir);
                watcher.Renamed += (_, e) => Add("Renommé", e.FullPath, e.OldFullPath, dir);
                watcher.Error += (_, _) => { lock (_lock) Overflows++; };
                watcher.EnableRaisingEvents = true;
                _watchers.Add(watcher);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                Errors.Add($"Surveillance impossible de {root} : {ex.Message}");
            }
        }
    }

    /// <summary>Appelé par Windows : le moins de travail possible ici, la lecture se fait dans <see cref="Process"/>.</summary>
    private void Add(string kind, string path, string? oldPath, string root)
    {
        if (_filter.IsExcluded(path, root) && (oldPath == null || _filter.IsExcluded(oldPath, root))) return;
        if (IsInExcludedFolder(path, root)) return;
        try { _queue.Add(new WatchEvent(DateTime.Now, kind, path, oldPath)); }
        catch (InvalidOperationException) { /* arrêt en cours */ }
    }

    private bool IsInExcludedFolder(string path, string root)
    {
        var dir = System.IO.Path.GetDirectoryName(path);
        while (dir != null && dir.Length > root.TrimEnd('\\', '/').Length)
        {
            if (_filter.IsExcluded(dir, root)) return true;
            dir = System.IO.Path.GetDirectoryName(dir);
        }
        return false;
    }

    private void Process()
    {
        foreach (var raw in _queue.GetConsumingEnumerable())
        {
            WatchEvent? done;
            try { done = Enrich(raw); }
            catch (Exception ex) { done = raw with { Note = "erreur de lecture : " + ex.Message }; }
            if (done != null) lock (_lock) _events.Add(done);
        }
    }

    private WatchEvent? Enrich(WatchEvent e)
    {
        if (e.Kind == "Supprimé")
        {
            var last = Previous(e.Path);
            _known.Remove(e.Path);
            if (Directory.Exists(e.Path)) return e with { IsDirectory = true };
            return e with
            {
                Text = last?.Text,
                Note = last?.Text != null ? "dernier contenu vu avant la suppression" : null,
            };
        }
        if (Directory.Exists(e.Path)) return e with { IsDirectory = true };

        var previous = e.Kind == "Renommé" && e.OldPath != null ? Previous(e.OldPath) : Previous(e.Path);
        if (e.Kind == "Renommé" && e.OldPath != null) _known.Remove(e.OldPath);

        var (bytes, size, error) = ReadNow(e.Path);
        if (bytes == null)
        {
            if (size < 0 && e.Kind == "Modifié" && !File.Exists(e.Path)) error = "disparu avant d'avoir pu être lu";
            return e with { Size = size >= 0 ? size : null, Note = error };
        }

        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        // Windows envoie souvent plusieurs « Modifié » pour une seule écriture : on ne garde que les vrais changements.
        if (e.Kind == "Modifié" && previous?.Hash == hash) { Duplicates++; return null; }

        string? text = null;
        if (bytes.Length <= _options.TextMaxBytes && _options.TextExtensions.Contains(System.IO.Path.GetExtension(e.Path)) && !Snapshot.LooksBinary(bytes))
            text = Snapshot.Decode(bytes);
        _known[e.Path] = (hash, text);

        string? diff = null; List<string>? ini = null; string? note = null;
        if (previous?.Text != null && text != null)
        {
            if (previous.Value.Text == text) note = "contenu identique à la version précédente";
            else
            {
                diff = TextDiff.Format(previous.Value.Text, text);
                if (System.IO.Path.GetExtension(e.Path).Equals(".ini", StringComparison.OrdinalIgnoreCase))
                    ini = TextDiff.IniChanges(previous.Value.Text, text);
            }
        }
        else if (previous == null && e.Kind == "Modifié") note = "pas de version précédente connue (prenez une photo avant pour voir les lignes changées)";
        else if (previous?.Hash != null && previous.Value.Hash == hash) note = "contenu identique à la version précédente";

        return e with { Size = bytes.LongLength, Hash = hash, Text = text, Diff = diff, IniChanges = ini, Note = note, CopyPath = Capture(e, bytes) };
    }

    private (string? Hash, string? Text)? Previous(string path)
    {
        if (_known.TryGetValue(path, out var v)) return v;
        if (_baseline?.Files.TryGetValue(path, out var f) == true && f.ReadError == null) return (f.Hash, f.Text);
        return null;
    }

    /// <summary>Lecture immédiate, en partage, avec quelques essais si le fichier est encore verrouillé.</summary>
    private (byte[]? Bytes, long Size, string? Error) ReadNow(string path)
    {
        string? error = null;
        for (var attempt = 0; attempt < 6; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var length = stream.Length;
                if (length > _options.HashMaxBytes) return (null, length, "fichier volumineux : contenu non lu");
                var bytes = new byte[length];
                var read = 0;
                while (read < bytes.Length)
                {
                    var n = stream.Read(bytes, read, bytes.Length - read);
                    if (n == 0) break;
                    read += n;
                }
                if (read < bytes.Length) Array.Resize(ref bytes, read);
                return (bytes, bytes.LongLength, null);
            }
            catch (FileNotFoundException) { return (null, -1, "disparu avant d'avoir pu être lu"); }
            catch (DirectoryNotFoundException) { return (null, -1, "disparu avant d'avoir pu être lu"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = "illisible (verrouillé) : " + ex.Message;
                Thread.Sleep(25);
            }
        }
        return (null, -1, error);
    }

    private string? Capture(WatchEvent e, byte[] bytes)
    {
        if (_captureFolder == null) return null;
        try
        {
            var name = $"{e.Time:HHmmss_fff}_{System.IO.Path.GetFileName(e.Path)}";
            var target = System.IO.Path.Combine(_captureFolder, name);
            for (var i = 2; File.Exists(target); i++) target = System.IO.Path.Combine(_captureFolder, $"{e.Time:HHmmss_fff}_{i}_{System.IO.Path.GetFileName(e.Path)}");
            File.WriteAllBytes(target, bytes);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Événements traités depuis la position <paramref name="from"/> (pour l'affichage en temps réel).</summary>
    public List<WatchEvent> Since(int from)
    {
        lock (_lock) return from >= _events.Count ? new List<WatchEvent>() : _events.GetRange(from, _events.Count - from);
    }

    public List<WatchEvent> Stop()
    {
        if (!_stopped)
        {
            _stopped = true;
            foreach (var w in _watchers) { w.EnableRaisingEvents = false; w.Dispose(); }
            _watchers.Clear();
            _queue.CompleteAdding();
            _worker.Wait(TimeSpan.FromSeconds(10));
        }
        lock (_lock) return _events.ToList();
    }

    public void Dispose() => Stop();

    /// <summary>Détail affichable d'un événement.</summary>
    public static string Describe(WatchEvent e)
    {
        var sb = new StringBuilder();
        sb.AppendLine(e.Path);
        sb.Append($"{e.Time:HH:mm:ss.fff}  {e.Kind}");
        if (e.OldPath != null) sb.Append($"  (ancien nom : {e.OldPath})");
        if (e.IsDirectory) sb.Append("  [dossier]");
        if (e.Size != null) sb.Append($"  —  {SnapshotComparer.Format(e.Size.Value)}");
        sb.AppendLine();
        if (e.Note != null) sb.AppendLine(e.Note);
        if (e.CopyPath != null) sb.AppendLine("Copie de cette version : " + e.CopyPath);
        sb.AppendLine();
        if (e.IniChanges is { Count: > 0 })
        {
            sb.AppendLine("Clés modifiées :");
            foreach (var line in e.IniChanges) sb.AppendLine("  " + line);
            sb.AppendLine();
        }
        if (e.Diff != null)
        {
            sb.AppendLine("Lignes changées à ce moment (- avant, + après) :");
            sb.AppendLine(e.Diff);
        }
        else if (e.Text != null)
        {
            sb.AppendLine(e.Kind == "Supprimé" ? "Dernier contenu vu :" : "Contenu à ce moment :");
            sb.AppendLine(e.Text.Length <= 20_000 ? e.Text : e.Text[..20_000] + "\n… (tronqué)");
        }
        else if (!e.IsDirectory && e.Hash != null)
        {
            sb.AppendLine("Fichier binaire : contenu non affiché" + (e.CopyPath == null ? " (cochez « Garder une copie » pour le conserver)." : "."));
        }
        return sb.ToString();
    }
}
