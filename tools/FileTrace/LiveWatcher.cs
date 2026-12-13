namespace FileTrace;

public sealed record WatchEvent(DateTime Time, string Kind, string Path, string? OldPath);

/// <summary>
/// Surveillance en direct pendant l'action : voit aussi les fichiers créés puis supprimés aussitôt
/// (fichiers temporaires), que la comparaison avant/après ne peut pas voir.
/// </summary>
public sealed class LiveWatcher : IDisposable
{
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly List<WatchEvent> _events = new();
    private readonly PathFilter _filter;
    private readonly object _lock = new();

    public int Overflows { get; private set; }
    public int Count { get { lock (_lock) return _events.Count; } }
    public List<string> Errors { get; } = new();

    public LiveWatcher(SnapshotOptions options)
    {
        _filter = new PathFilter(options.Exclusions);
        foreach (var root in options.Roots.Select(r => r.Trim()).Where(r => r.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var isFile = File.Exists(root);
                var dir = isFile ? System.IO.Path.GetDirectoryName(root)! : root;
                if (!Directory.Exists(dir)) continue;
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
                watcher.Error += (_, e) => { lock (_lock) { Overflows++; } };
                watcher.EnableRaisingEvents = true;
                _watchers.Add(watcher);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                Errors.Add($"Surveillance impossible de {root} : {ex.Message}");
            }
        }
    }

    private void Add(string kind, string path, string? oldPath, string root)
    {
        if (_filter.IsExcluded(path, root) && (oldPath == null || _filter.IsExcluded(oldPath, root))) return;
        if (IsInExcludedFolder(path, root)) return;
        lock (_lock) _events.Add(new WatchEvent(DateTime.Now, kind, path, oldPath));
    }

    /// <summary>Un événement dans un sous-dossier exclu (ex. <c>sauvegarde studiovision</c>) est ignoré.</summary>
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

    public List<WatchEvent> Stop()
    {
        foreach (var w in _watchers) { w.EnableRaisingEvents = false; w.Dispose(); }
        _watchers.Clear();
        lock (_lock) return _events.ToList();
    }

    public void Dispose() => Stop();
}
