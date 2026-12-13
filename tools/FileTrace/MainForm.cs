using System.Diagnostics;
using System.Text.Json;

namespace FileTrace;

public sealed class MainForm : Form
{
    private const string DefaultExclusions = "*.mdb; *.ldb; *.mde; *.mdw; *.sva; *.laccdb; *.accdb; sauvegarde studiovision";
    private const string LiveLabel = "● En cours (temps réel)";

    private readonly TextBox _roots = new() { Multiline = true, ScrollBars = ScrollBars.Vertical, Height = 54, Dock = DockStyle.Fill, Text = @"C:\Studiov2000" };
    private readonly TextBox _exclusions = new() { Dock = DockStyle.Fill, Text = DefaultExclusions };
    private readonly TextBox _actionName = new() { Dock = DockStyle.Fill, PlaceholderText = "ex. : ouverture d'une fiche patient, impression d'une ordonnance…" };
    private readonly CheckBox _subfolders = new() { Text = "Sous-dossiers", Checked = true, AutoSize = true };
    private readonly CheckBox _live = new() { Text = "Temps réel (lit chaque fichier dès qu'il change)", Checked = true, AutoSize = true };
    private readonly CheckBox _capture = new() { Text = "Garder une copie de chaque version vue", AutoSize = true };
    private readonly CheckBox _rehash = new() { Text = "Relire tout le contenu à la photo après", AutoSize = true };
    private readonly CheckBox _hideDateOnly = new() { Text = "Masquer « date seulement »", AutoSize = true };
    private readonly CheckBox _autoScroll = new() { Text = "Défilement automatique", Checked = true, AutoSize = true };
    private readonly Button _before = new() { Text = "1. Photo avant", AutoSize = true, Font = new Font(SystemFonts.DefaultFont, FontStyle.Bold) };
    private readonly Button _after = new() { Text = "2. Comparer après l'action", AutoSize = true, Enabled = false, Font = new Font(SystemFonts.DefaultFont, FontStyle.Bold) };
    private readonly Button _listen = new() { Text = "Écouter sans photo", AutoSize = true };
    private readonly Button _stop = new() { Text = "Arrêter", AutoSize = true, Enabled = false };
    private readonly Button _cancel = new() { Text = "Annuler la photo", AutoSize = true, Enabled = false };
    private readonly Button _export = new() { Text = "Exporter le rapport…", AutoSize = true, Enabled = false };
    private readonly Button _copy = new() { Text = "Copier le rapport", AutoSize = true, Enabled = false };
    private readonly Button _openCopies = new() { Text = "Dossier des copies", AutoSize = true, Enabled = false };
    private readonly Button _browse = new() { Text = "Ajouter un dossier…", AutoSize = true };
    private readonly Button _resetExclusions = new() { Text = "Par défaut", AutoSize = true };
    private readonly Label _status = new() { Dock = DockStyle.Fill, AutoSize = false, Height = 40, ForeColor = Color.DarkBlue,
        Text = "Cliquez sur « 1. Photo avant », puis faites l'action : les fichiers touchés s'affichent en temps réel." };
    private readonly ComboBox _actionList = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
    private readonly TabControl _lists = new() { Dock = DockStyle.Fill };
    private readonly TabPage _liveTab = new("En temps réel");
    private readonly TabPage _changesTab = new("Avant / après");
    private readonly ListView _events = new() { View = View.Details, FullRowSelect = true, Dock = DockStyle.Fill, HideSelection = false };
    private readonly ListView _changes = new() { View = View.Details, FullRowSelect = true, Dock = DockStyle.Fill, HideSelection = false };
    private readonly TextBox _detail = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill, Font = new Font(FontFamily.GenericMonospace, 9f), BackColor = SystemColors.Window };
    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 300 };

    private readonly List<ActionResult> _actions = new();
    private readonly List<WatchEvent> _liveEvents = new();
    private Snapshot? _snapshot;
    private SnapshotOptions? _options;
    private LiveWatcher? _watcher;
    private DateTime _actionStart;
    private CancellationTokenSource? _cts;
    private List<string> _watchNotes = new();
    private string? _captureFolder;
    private bool _busy;

    private static string AppFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FileTrace");
    private static string SettingsPath => Path.Combine(AppFolder, "settings.json");

    public MainForm()
    {
        Text = "FileTrace — quels fichiers change une action ?";
        Width = 1250; Height = 860; StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(850, 600);

        var top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, Padding = new Padding(8) };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.Controls.Add(Caption("Dossiers ou fichiers\n(un par ligne) :"), 0, 0);
        top.Controls.Add(_roots, 1, 0);
        top.Controls.Add(_browse, 2, 0);
        top.Controls.Add(Caption("Exclure :"), 0, 1);
        top.Controls.Add(_exclusions, 1, 1);
        top.Controls.Add(_resetExclusions, 2, 1);
        var options = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true };
        options.Controls.AddRange(new Control[] { _subfolders, _live, _capture, _rehash });
        top.Controls.Add(options, 1, 2);
        top.Controls.Add(Caption("Action testée :"), 0, 3);
        top.Controls.Add(_actionName, 1, 3);
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        buttons.Controls.AddRange(new Control[] { _before, _after, _listen, _stop, _cancel, new Label { Width = 24 }, _export, _copy, _openCopies });
        top.Controls.Add(buttons, 1, 4);
        top.Controls.Add(_status, 0, 5);
        top.SetColumnSpan(_status, 3);
        var pick = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 4 };
        pick.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        pick.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        pick.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        pick.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        pick.Controls.Add(Caption("Résultat affiché :"), 0, 0);
        pick.Controls.Add(_actionList, 1, 0);
        pick.Controls.Add(_autoScroll, 2, 0);
        pick.Controls.Add(_hideDateOnly, 3, 0);
        top.Controls.Add(pick, 0, 6);
        top.SetColumnSpan(pick, 3);

        _events.Columns.Add("Heure", 95);
        _events.Columns.Add("Événement", 80);
        _events.Columns.Add("Fichier", 560);
        _events.Columns.Add("Ce qui a changé", 420);
        _changes.Columns.Add("Changement", 150);
        _changes.Columns.Add("Fichier", 560);
        _changes.Columns.Add("Détail", 320);
        _changes.Columns.Add("Écrit à", 90);
        _liveTab.Controls.Add(_events);
        _changesTab.Controls.Add(_changes);
        _lists.TabPages.Add(_liveTab);
        _lists.TabPages.Add(_changesTab);

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 330 };
        split.Panel1.Controls.Add(_lists);
        split.Panel2.Controls.Add(_detail);
        Controls.Add(split);
        Controls.Add(top);

        _browse.Click += (_, _) => Browse();
        _resetExclusions.Click += (_, _) => _exclusions.Text = DefaultExclusions;
        _before.Click += async (_, _) => await TakeBefore();
        _after.Click += async (_, _) => await CompareAfter();
        _listen.Click += (_, _) => ListenOnly();
        _stop.Click += (_, _) => StopSession();
        _cancel.Click += (_, _) => _cts?.Cancel();
        _export.Click += (_, _) => Export();
        _copy.Click += (_, _) => { Clipboard.SetText(Report.Build(_actions, withDetails: true)); _status.Text = "Rapport copié dans le presse-papiers."; };
        _openCopies.Click += (_, _) => { if (_captureFolder != null && Directory.Exists(_captureFolder)) Process.Start("explorer.exe", _captureFolder); };
        _actionList.SelectedIndexChanged += (_, _) => ShowSelected();
        _hideDateOnly.CheckedChanged += (_, _) => ShowSelected();
        _changes.SelectedIndexChanged += (_, _) => { if (_changes.SelectedItems.Count > 0 && _changes.SelectedItems[0].Tag is FileChange c) _detail.Text = Crlf(Report.Detail(c)); };
        _events.SelectedIndexChanged += (_, _) => { if (_events.SelectedItems.Count > 0 && _events.SelectedItems[0].Tag is WatchEvent e) _detail.Text = Crlf(LiveWatcher.Describe(e)); };
        _tick.Tick += (_, _) => PullLiveEvents();
        FormClosing += (_, _) => { SaveSettings(); _watcher?.Dispose(); };
        LoadSettings();
        UpdateButtons();
    }

    private static Label Caption(string text) => new() { Text = text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 6, 3, 3) };
    private static string Crlf(string s) => s.Replace("\r\n", "\n").Replace("\n", "\r\n");

    private bool InSession => _snapshot != null || _watcher != null;

    private void UpdateButtons()
    {
        _before.Enabled = !_busy && !InSession;
        _listen.Enabled = !_busy && !InSession;
        _after.Enabled = !_busy && _snapshot != null;
        _stop.Enabled = !_busy && InSession;
        _cancel.Enabled = _busy;
        _roots.Enabled = _exclusions.Enabled = _subfolders.Enabled = _browse.Enabled = _resetExclusions.Enabled
            = _live.Enabled = _capture.Enabled = !_busy && !InSession;
        _export.Enabled = _copy.Enabled = _actions.Count > 0;
        _openCopies.Enabled = _captureFolder != null;
        UseWaitCursor = _busy;
    }

    private void Browse()
    {
        using var dialog = new FolderBrowserDialog { Description = "Dossier à surveiller" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        _roots.Text = (_roots.Text.TrimEnd() + Environment.NewLine + dialog.SelectedPath).Trim();
    }

    private SnapshotOptions ReadOptions() => new()
    {
        Roots = _roots.Lines.Select(l => Environment.ExpandEnvironmentVariables(l.Trim())).Where(l => l.Length > 0).ToList(),
        Exclusions = PathFilter.Split(_exclusions.Text),
        IncludeSubfolders = _subfolders.Checked,
        AlwaysRehash = _rehash.Checked,
    };

    // ---- Déroulement --------------------------------------------------------------------------

    private async Task TakeBefore()
    {
        _options = ReadOptions();
        if (_options.Roots.Count == 0) { _status.Text = "Indiquez au moins un dossier."; return; }
        PrepareCaptureFolder();
        var snapshot = await Run(_options, null, "Photo avant");
        if (snapshot != null)
        {
            _snapshot = snapshot;
            StartWatching();
        }
        UpdateButtons();
    }

    private void ListenOnly()
    {
        _options = ReadOptions();
        if (_options.Roots.Count == 0) { _status.Text = "Indiquez au moins un dossier."; return; }
        PrepareCaptureFolder();
        StartWatching(force: true);
        UpdateButtons();
    }

    private void PrepareCaptureFolder() =>
        _captureFolder = _capture.Checked ? Path.Combine(AppFolder, "Copies", DateTime.Now.ToString("yyyyMMdd_HHmmss")) : null;

    private void StartWatching(bool force = false)
    {
        _actionStart = DateTime.Now;
        _liveEvents.Clear();
        if ((_live.Checked || force) && _options != null)
        {
            try { _watcher = new LiveWatcher(_options, _snapshot, _captureFolder); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _status.Text = "Temps réel impossible : " + ex.Message; }
        }
        RefreshActionList(selectLive: true);
        _lists.SelectedTab = _watcher != null ? _liveTab : _changesTab;
        _tick.Start();
        UpdateStatus();
    }

    private void PullLiveEvents()
    {
        if (_watcher != null)
        {
            var fresh = _watcher.Since(_liveEvents.Count);
            if (fresh.Count > 0)
            {
                _liveEvents.AddRange(fresh);
                if (IsViewingLive) AppendEvents(fresh);
            }
        }
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        if (_busy) return;
        var live = _watcher != null ? $"Temps réel : {_liveEvents.Count} événement(s)." : "";
        if (_snapshot != null)
            _status.Text = $"Photo avant prise à {_snapshot.TakenAt:HH:mm:ss} ({_snapshot.Files.Count} fichiers). {live}\n"
                         + "Faites l'action dans StudioVision, puis « 2. Comparer après l'action » (ou « Arrêter »).";
        else if (_watcher != null)
            _status.Text = $"Écoute sans photo depuis {_actionStart:HH:mm:ss}. {live}\n"
                         + "Faites l'action dans StudioVision, puis « Arrêter » pour garder le résultat.";
    }

    private async Task CompareAfter()
    {
        if (_snapshot == null || _options == null) return;
        var events = StopWatcher();
        _options.AlwaysRehash = _rehash.Checked;
        var after = await Run(_options, _snapshot, "Photo après");
        if (after == null) { StartWatching(); UpdateButtons(); return; }

        var result = new ActionResult
        {
            Name = ActionName(),
            Started = _actionStart,
            Finished = DateTime.Now,
            Changes = SnapshotComparer.Compare(_snapshot, after, events),
            Events = events,
            FilesBefore = _snapshot.Files.Count,
            FilesAfter = after.Files.Count,
            Errors = after.Errors.Concat(_watchNotes).Distinct().ToList(),
        };
        _actions.Add(result);

        // La photo après devient la photo avant de l'action suivante.
        _snapshot = after;
        _actionName.Text = "";
        StartWatching();
        RefreshActionList(selectLive: false);
        _lists.SelectedTab = result.Changes.Count > 0 || result.Events.Count == 0 ? _changesTab : _liveTab;
        UpdateButtons();
        _status.Text = $"« {result.Name} » : {result.Changes.Count} changement(s) avant/après, {result.Events.Count} événement(s) en temps réel.\n"
                     + "Prêt pour l'action suivante : la photo après sert de nouvelle photo avant.";
    }

    private void StopSession()
    {
        var events = StopWatcher();
        if (events.Count > 0 || _snapshot == null)
        {
            var result = new ActionResult
            {
                Name = ActionName(),
                Started = _actionStart,
                Finished = DateTime.Now,
                Events = events,
                FilesBefore = _snapshot?.Files.Count ?? 0,
                FilesAfter = _snapshot?.Files.Count ?? 0,
                Errors = _watchNotes,
            };
            _actions.Add(result);
        }
        _snapshot = null;
        _actionName.Text = "";
        RefreshActionList(selectLive: false);
        _lists.SelectedTab = _liveTab;
        UpdateButtons();
        _status.Text = $"Arrêté. {_actions.Count} résultat(s) disponible(s). Cliquez sur « 1. Photo avant » pour recommencer.";
    }

    private string ActionName() => string.IsNullOrWhiteSpace(_actionName.Text) ? $"Action {_actions.Count + 1}" : _actionName.Text.Trim();

    private async Task<Snapshot?> Run(SnapshotOptions options, Snapshot? previous, string what)
    {
        _busy = true;
        UpdateButtons();
        _cts = new CancellationTokenSource();
        var progress = new Progress<string>(m => _status.Text = $"{what} : {m}");
        try
        {
            var token = _cts.Token;
            return await Task.Run(() => Snapshot.Take(options, previous, progress, token), token);
        }
        catch (OperationCanceledException) { _status.Text = $"{what} annulée."; return null; }
        catch (Exception ex) { _status.Text = $"{what} impossible : {ex.Message}"; return null; }
        finally { _busy = false; }
    }

    private List<WatchEvent> StopWatcher()
    {
        _tick.Stop();
        if (_watcher == null) { _watchNotes = new(); return new(); }
        var events = _watcher.Stop();
        _watchNotes = _watcher.Errors.ToList();
        if (_watcher.Overflows > 0)
            _watchNotes.Add($"Temps réel débordé {_watcher.Overflows} fois : des événements ont pu être perdus (la comparaison avant/après reste complète).");
        _watcher = null;
        _liveEvents.Clear();
        return events;
    }

    // ---- Affichage ----------------------------------------------------------------------------

    private bool IsViewingLive => _watcher != null && _actionList.SelectedIndex == _actions.Count;

    private void RefreshActionList(bool selectLive)
    {
        _actionList.BeginUpdate();
        _actionList.Items.Clear();
        foreach (var a in _actions)
            _actionList.Items.Add($"{a.Finished:HH:mm:ss} — {a.Name} ({a.Changes.Count} changement(s), {a.Events.Count} événement(s))");
        if (_watcher != null) _actionList.Items.Add(LiveLabel);
        _actionList.EndUpdate();
        if (_actionList.Items.Count == 0) { ShowSelected(); return; }
        _actionList.SelectedIndex = selectLive && _watcher != null ? _actionList.Items.Count - 1 : Math.Max(0, _actions.Count - 1);
    }

    private void ShowSelected()
    {
        _changes.BeginUpdate(); _events.BeginUpdate();
        _changes.Items.Clear(); _events.Items.Clear(); _detail.Clear();
        _changes.EndUpdate(); _events.EndUpdate();
        if (IsViewingLive) { AppendEvents(_liveEvents); return; }
        var index = _actionList.SelectedIndex;
        if (index < 0 || index >= _actions.Count) return;
        var action = _actions[index];

        _changes.BeginUpdate();
        foreach (var c in action.Changes.Where(c => !_hideDateOnly.Checked || c.Kind != ChangeKind.DateSeulement))
        {
            var written = c.After?.LastWriteUtc ?? c.Before?.LastWriteUtc;
            _changes.Items.Add(new ListViewItem(new[]
            {
                FileChange.Label(c.Kind), c.Path, c.Detail,
                written is { } w && w != DateTime.MinValue && c.Kind != ChangeKind.Supprime ? w.ToLocalTime().ToString("HH:mm:ss") : "",
            }) { Tag = c, ForeColor = Colour(c.Kind) });
        }
        _changes.EndUpdate();
        AppendEvents(action.Events);
        if (action.Changes.Count == 0 && action.Events.Count == 0)
            _detail.Text = "Aucun fichier touché pendant cette action (hors exclusions).";
    }

    private void AppendEvents(IEnumerable<WatchEvent> events)
    {
        _events.BeginUpdate();
        foreach (var e in events)
            _events.Items.Add(new ListViewItem(new[] { e.Time.ToString("HH:mm:ss.fff"), e.Kind, e.Path, Summary(e) }) { Tag = e, ForeColor = Colour(e.Kind) });
        _events.EndUpdate();
        if (_autoScroll.Checked && _events.Items.Count > 0) _events.EnsureVisible(_events.Items.Count - 1);
    }

    private static string Summary(WatchEvent e)
    {
        if (e.IsDirectory) return "dossier";
        if (e.IniChanges is { Count: > 0 }) return string.Join("  ", e.IniChanges.Take(3)) + (e.IniChanges.Count > 3 ? " …" : "");
        if (e.Diff != null)
        {
            var lines = e.Diff.Split('\n');
            return $"{lines.Count(l => l.StartsWith('-'))} ligne(s) retirée(s), {lines.Count(l => l.StartsWith('+'))} ajoutée(s)";
        }
        if (e.Kind == "Renommé" && e.OldPath != null) return "ancien nom : " + Path.GetFileName(e.OldPath);
        if (e.Note != null) return e.Note;
        if (e.Size != null) return SnapshotComparer.Format(e.Size.Value) + (e.Text != null ? ", texte lu" : "");
        return "";
    }

    private static Color Colour(string kind) => kind switch
    {
        "Créé" => Color.DarkGreen,
        "Supprimé" => Color.Firebrick,
        "Renommé" => Color.DarkOrange,
        _ => Color.MediumBlue,
    };

    private static Color Colour(ChangeKind kind) => kind switch
    {
        ChangeKind.Ajoute => Color.DarkGreen,
        ChangeKind.Supprime => Color.Firebrick,
        ChangeKind.Modifie or ChangeKind.ContenuSeulement => Color.MediumBlue,
        ChangeKind.Temporaire => Color.DarkOrange,
        _ => Color.Gray,
    };

    private void Export()
    {
        using var dialog = new SaveFileDialog
        {
            Filter = "Rapport texte (*.txt)|*.txt",
            FileName = $"FileTrace_{DateTime.Now:yyyyMMdd_HHmm}.txt",
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        File.WriteAllText(dialog.FileName, Report.Build(_actions, withDetails: true), new System.Text.UTF8Encoding(true));
        _status.Text = $"Rapport enregistré : {dialog.FileName}";
    }

    private sealed record Settings(string Roots, string Exclusions, bool Subfolders, bool Live, bool Capture = false);

    private void LoadSettings()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return;
            var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath));
            if (s == null) return;
            _roots.Text = s.Roots; _exclusions.Text = s.Exclusions; _subfolders.Checked = s.Subfolders; _live.Checked = s.Live; _capture.Checked = s.Capture;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
    }

    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(AppFolder);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(new Settings(_roots.Text, _exclusions.Text, _subfolders.Checked, _live.Checked, _capture.Checked)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
