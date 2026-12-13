using System.Text.Json;

namespace FileTrace;

public sealed class MainForm : Form
{
    private const string DefaultExclusions = "*.mdb; *.ldb; *.mde; *.mdw; *.sva; *.laccdb; *.accdb; sauvegarde studiovision";

    private readonly TextBox _roots = new() { Multiline = true, ScrollBars = ScrollBars.Vertical, Height = 54, Dock = DockStyle.Fill, Text = @"C:\Studiov2000" };
    private readonly TextBox _exclusions = new() { Dock = DockStyle.Fill, Text = DefaultExclusions };
    private readonly TextBox _actionName = new() { Dock = DockStyle.Fill, PlaceholderText = "ex. : ouverture d'une fiche patient, impression d'une ordonnance…" };
    private readonly CheckBox _subfolders = new() { Text = "Sous-dossiers", Checked = true, AutoSize = true };
    private readonly CheckBox _live = new() { Text = "Surveillance en direct (fichiers temporaires)", Checked = true, AutoSize = true };
    private readonly CheckBox _rehash = new() { Text = "Relire tout le contenu (plus lent)", AutoSize = true };
    private readonly CheckBox _hideDateOnly = new() { Text = "Masquer « date seulement »", AutoSize = true };
    private readonly Button _before = new() { Text = "1. Photo avant", AutoSize = true, Font = new Font(SystemFonts.DefaultFont, FontStyle.Bold) };
    private readonly Button _after = new() { Text = "2. Comparer après l'action", AutoSize = true, Enabled = false, Font = new Font(SystemFonts.DefaultFont, FontStyle.Bold) };
    private readonly Button _cancel = new() { Text = "Annuler", AutoSize = true, Enabled = false };
    private readonly Button _export = new() { Text = "Exporter le rapport…", AutoSize = true, Enabled = false };
    private readonly Button _copy = new() { Text = "Copier le rapport", AutoSize = true, Enabled = false };
    private readonly Button _browse = new() { Text = "Ajouter un dossier…", AutoSize = true };
    private readonly Label _status = new() { Dock = DockStyle.Fill, AutoSize = false, Height = 40, Text = "Indiquez les dossiers, puis cliquez sur « 1. Photo avant ».", ForeColor = Color.DarkBlue };
    private readonly ComboBox _actionList = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
    private readonly ListView _changes = new() { View = View.Details, FullRowSelect = true, Dock = DockStyle.Fill, HideSelection = false };
    private readonly TextBox _detail = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill, Font = new Font(FontFamily.GenericMonospace, 9f), BackColor = SystemColors.Window };
    private readonly ListView _events = new() { View = View.Details, FullRowSelect = true, Dock = DockStyle.Fill };
    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 1000 };

    private readonly List<ActionResult> _actions = new();
    private Snapshot? _snapshot;
    private SnapshotOptions? _options;
    private LiveWatcher? _watcher;
    private DateTime _actionStart;
    private CancellationTokenSource? _cts;
    private List<string> _watchNotes = new();

    private static string SettingsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FileTrace", "settings.json");

    public MainForm()
    {
        Text = "FileTrace — quels fichiers change une action ?";
        Width = 1200; Height = 820; StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(800, 560);

        var top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, Padding = new Padding(8) };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.Controls.Add(Caption("Dossiers ou fichiers\n(un par ligne) :"), 0, 0);
        top.Controls.Add(_roots, 1, 0);
        top.Controls.Add(_browse, 2, 0);
        top.Controls.Add(Caption("Exclure :"), 0, 1);
        top.Controls.Add(_exclusions, 1, 1);
        var resetExcl = new Button { Text = "Par défaut", AutoSize = true };
        resetExcl.Click += (_, _) => _exclusions.Text = DefaultExclusions;
        top.Controls.Add(resetExcl, 2, 1);
        var options = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true };
        options.Controls.AddRange(new Control[] { _subfolders, _live, _rehash, _hideDateOnly });
        top.Controls.Add(options, 1, 2);
        top.Controls.Add(Caption("Action testée :"), 0, 3);
        top.Controls.Add(_actionName, 1, 3);
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        buttons.Controls.AddRange(new Control[] { _before, _after, _cancel, new Label { Width = 30 }, _export, _copy });
        top.Controls.Add(buttons, 1, 4);
        top.Controls.Add(_status, 0, 5);
        top.SetColumnSpan(_status, 3);
        var pick = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 2 };
        pick.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        pick.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        pick.Controls.Add(Caption("Résultat affiché :"), 0, 0);
        pick.Controls.Add(_actionList, 1, 0);
        top.Controls.Add(pick, 0, 6);
        top.SetColumnSpan(pick, 3);

        _changes.Columns.Add("Changement", 150);
        _changes.Columns.Add("Fichier", 560);
        _changes.Columns.Add("Détail", 300);
        _changes.Columns.Add("Écrit à", 90);
        _events.Columns.Add("Heure", 100);
        _events.Columns.Add("Événement", 90);
        _events.Columns.Add("Fichier", 700);
        _events.Columns.Add("Ancien nom", 300);

        var tabs = new TabControl { Dock = DockStyle.Fill };
        var detailTab = new TabPage("Détail du fichier sélectionné");
        detailTab.Controls.Add(_detail);
        var eventsTab = new TabPage("Événements vus en direct");
        eventsTab.Controls.Add(_events);
        tabs.TabPages.Add(detailTab);
        tabs.TabPages.Add(eventsTab);

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 300 };
        split.Panel1.Controls.Add(_changes);
        split.Panel2.Controls.Add(tabs);

        Controls.Add(split);
        Controls.Add(top);

        _browse.Click += (_, _) => Browse();
        _before.Click += async (_, _) => await TakeBefore();
        _after.Click += async (_, _) => await CompareAfter();
        _cancel.Click += (_, _) => _cts?.Cancel();
        _export.Click += (_, _) => Export();
        _copy.Click += (_, _) => { Clipboard.SetText(Report.Build(_actions, withDetails: true)); _status.Text = "Rapport copié dans le presse-papiers."; };
        _actionList.SelectedIndexChanged += (_, _) => ShowAction();
        _hideDateOnly.CheckedChanged += (_, _) => ShowAction();
        _changes.SelectedIndexChanged += (_, _) => ShowDetail();
        _tick.Tick += (_, _) => UpdateLiveStatus();
        FormClosing += (_, _) => { SaveSettings(); _watcher?.Dispose(); };
        LoadSettings();
    }

    private static Label Caption(string text) => new() { Text = text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 6, 3, 3) };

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

    private void SetBusy(bool busy)
    {
        _before.Enabled = !busy;
        _after.Enabled = !busy && _snapshot != null;
        _cancel.Enabled = busy;
        _roots.Enabled = _exclusions.Enabled = _subfolders.Enabled = _browse.Enabled = !busy && _snapshot == null;
        UseWaitCursor = busy;
    }

    private async Task TakeBefore()
    {
        StopWatcher();
        _snapshot = null;
        _options = ReadOptions();
        if (_options.Roots.Count == 0) { _status.Text = "Indiquez au moins un dossier."; return; }
        var snapshot = await Run(_options, null, "Photo avant");
        if (snapshot == null) { SetBusy(false); return; }
        _snapshot = snapshot;
        StartAction();
        SetBusy(false);
    }

    private void StartAction()
    {
        _actionStart = DateTime.Now;
        if (_live.Checked && _options != null)
        {
            _watcher = new LiveWatcher(_options);
            _tick.Start();
        }
        UpdateLiveStatus();
    }

    private void UpdateLiveStatus()
    {
        if (_snapshot == null) return;
        var live = _watcher != null ? $" Surveillance en direct : {_watcher.Count} événement(s)." : "";
        _status.Text = $"Photo prise à {_snapshot.TakenAt:HH:mm:ss} ({_snapshot.Files.Count} fichiers).{live}\n"
                     + "Faites maintenant l'action dans StudioVision, puis cliquez sur « 2. Comparer après l'action ».";
    }

    private async Task CompareAfter()
    {
        if (_snapshot == null || _options == null) return;
        var events = StopWatcher();
        var options = ReadOptions();
        options.Roots = _options.Roots; options.Exclusions = _options.Exclusions; options.IncludeSubfolders = _options.IncludeSubfolders;
        var after = await Run(options, _snapshot, "Photo après");
        if (after == null) { StartAction(); SetBusy(false); return; }

        var result = new ActionResult
        {
            Name = string.IsNullOrWhiteSpace(_actionName.Text) ? $"Action {_actions.Count + 1}" : _actionName.Text.Trim(),
            Started = _actionStart,
            Finished = DateTime.Now,
            Changes = SnapshotComparer.Compare(_snapshot, after, events),
            Events = events,
            FilesBefore = _snapshot.Files.Count,
            FilesAfter = after.Files.Count,
            Errors = after.Errors.Concat(_watchNotes).Distinct().ToList(),
        };
        _actions.Add(result);
        _actionList.Items.Add($"{result.Finished:HH:mm:ss} — {result.Name} ({result.Changes.Count} changement(s))");
        _actionList.SelectedIndex = _actionList.Items.Count - 1;
        _export.Enabled = _copy.Enabled = true;

        // La photo après devient la photo avant de l'action suivante.
        _snapshot = after;
        _actionName.Text = "";
        StartAction();
        SetBusy(false);
        _status.Text = $"« {result.Name} » : {result.Changes.Count} changement(s). "
                     + "Prêt pour l'action suivante : la photo après sert de nouvelle photo avant.";
    }

    private async Task<Snapshot?> Run(SnapshotOptions options, Snapshot? previous, string what)
    {
        SetBusy(true);
        _cts = new CancellationTokenSource();
        var progress = new Progress<string>(m => _status.Text = $"{what} : {m}");
        try
        {
            var token = _cts.Token;
            return await Task.Run(() => Snapshot.Take(options, previous, progress, token), token);
        }
        catch (OperationCanceledException)
        {
            _status.Text = $"{what} annulée.";
            return null;
        }
        catch (Exception ex)
        {
            _status.Text = $"{what} impossible : {ex.Message}";
            return null;
        }
    }

    private List<WatchEvent> StopWatcher()
    {
        _tick.Stop();
        var events = _watcher?.Stop() ?? new List<WatchEvent>();
        _watchNotes = _watcher?.Errors.ToList() ?? new List<string>();
        if (_watcher?.Overflows > 0)
            _watchNotes.Add($"Surveillance en direct débordée {_watcher.Overflows} fois : des événements ont pu être perdus (la comparaison avant/après reste complète).");
        _watcher = null;
        return events;
    }

    private ActionResult? Current => _actionList.SelectedIndex >= 0 && _actionList.SelectedIndex < _actions.Count ? _actions[_actionList.SelectedIndex] : null;

    private void ShowAction()
    {
        _changes.BeginUpdate(); _events.BeginUpdate();
        _changes.Items.Clear(); _events.Items.Clear(); _detail.Clear();
        var action = Current;
        if (action != null)
        {
            foreach (var c in action.Changes.Where(c => !_hideDateOnly.Checked || c.Kind != ChangeKind.DateSeulement))
            {
                var written = c.After?.LastWriteUtc ?? c.Before?.LastWriteUtc;
                var item = new ListViewItem(new[]
                {
                    FileChange.Label(c.Kind), c.Path, c.Detail,
                    written is { } w && w != DateTime.MinValue && c.Kind != ChangeKind.Supprime ? w.ToLocalTime().ToString("HH:mm:ss") : "",
                }) { Tag = c, ForeColor = Colour(c.Kind) };
                _changes.Items.Add(item);
            }
            if (action.Changes.Count == 0)
                _detail.Text = "Aucun fichier modifié pendant cette action (hors exclusions).";
            foreach (var e in action.Events)
                _events.Items.Add(new ListViewItem(new[] { e.Time.ToString("HH:mm:ss.fff"), e.Kind, e.Path, e.OldPath ?? "" }));
        }
        _changes.EndUpdate(); _events.EndUpdate();
    }

    private static Color Colour(ChangeKind kind) => kind switch
    {
        ChangeKind.Ajoute => Color.DarkGreen,
        ChangeKind.Supprime => Color.Firebrick,
        ChangeKind.Modifie or ChangeKind.ContenuSeulement => Color.MediumBlue,
        ChangeKind.Temporaire => Color.DarkOrange,
        _ => Color.Gray,
    };

    private void ShowDetail()
    {
        if (_changes.SelectedItems.Count == 0 || _changes.SelectedItems[0].Tag is not FileChange change) return;
        _detail.Text = Report.Detail(change).Replace("\r\n", "\n").Replace("\n", "\r\n");
    }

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

    private sealed record Settings(string Roots, string Exclusions, bool Subfolders, bool Live);

    private void LoadSettings()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return;
            var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath));
            if (s == null) return;
            _roots.Text = s.Roots; _exclusions.Text = s.Exclusions; _subfolders.Checked = s.Subfolders; _live.Checked = s.Live;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
    }

    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(new Settings(_roots.Text, _exclusions.Text, _subfolders.Checked, _live.Checked)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
