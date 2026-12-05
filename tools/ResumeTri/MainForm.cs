using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ChatServeur.Resumes;
using EyeChat.Data;
using EyeChat.Fundus;

namespace ResumeTri;

/// <summary>
/// Fenêtre de l'outil : lecture d'une copie de StudioV (lecture seule), tri des sortes de lignes (vous, ou Ollama sur ce PC),
/// aperçu d'un résumé, puis fichier chiffré à importer au cabinet (page Résumés du serveur).
/// </summary>
public sealed class MainForm : Form
{
    private sealed record Settings(string Database = "", string Workgroup = "", string User = "", string Model = OllamaLineSorter.DefaultModel);

    private static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EyeChat", "ResumeTri");
    private static readonly string DecisionsPath = Path.Combine(Folder, "decisions.json");
    private static readonly string SettingsPath = Path.Combine(Folder, "settings.json");
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    private readonly TextBox _database = new() { Dock = DockStyle.Fill };
    private readonly TextBox _workgroup = new() { Dock = DockStyle.Fill };
    private readonly TextBox _user = new() { Width = 140 };
    private readonly TextBox _password = new() { Width = 140, UseSystemPasswordChar = true };
    private readonly Button _read = new() { Text = "Lire la base", AutoSize = true };
    private readonly ComboBox _sample = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 270 };
    private int _sampled = 1;
    private readonly Label _status = new() { AutoSize = true, Text = "Choisissez la copie de la base StudioV (.mdb), puis « Lire la base »." };
    private readonly ProgressBar _progress = new() { Width = 220, Style = ProgressBarStyle.Continuous, Visible = false };

    private readonly ComboBox _filter = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300 };
    private readonly TextBox _search = new() { Width = 220, PlaceholderText = "Chercher un mot…" };
    private readonly Label _counts = new() { AutoSize = true };
    private readonly DataGridView _grid = new()
    {
        Dock = DockStyle.Fill, VirtualMode = true, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false, RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = true,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None, BackgroundColor = SystemColors.Window
    };
    private readonly Button _keep = new() { Text = "Garder (G)", AutoSize = true };
    private readonly Button _drop = new() { Text = "Jeter (J)", AutoSize = true };
    private readonly Button _clear = new() { Text = "Annuler la décision", AutoSize = true };
    private readonly TextBox _context = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Font = new Font("Consolas", 9.5f) };

    private readonly TextBox _model = new() { Width = 130 };
    private readonly Button _learn = new() { Text = "Apprendre par lots…", AutoSize = true };
    private readonly Button _ollama = new() { Text = "Trier avec Ollama les lignes non décidées", AutoSize = true };
    private readonly Button _stop = new() { Text = "Arrêter", AutoSize = true, Enabled = false };
    private readonly TextBox _patient = new() { Width = 80, PlaceholderText = "Code patient" };
    private readonly Button _preview = new() { Text = "Aperçu du résumé", AutoSize = true };
    private readonly Button _testPatient = new() { Text = "Essai sur un patient (au hasard)…", AutoSize = true, Font = new Font(SystemFonts.MessageBoxFont!, FontStyle.Bold) };
    private readonly Button _export = new() { Text = "Créer le fichier pour le cabinet…", AutoSize = true, Font = new Font(SystemFonts.MessageBoxFont!, FontStyle.Bold) };

    private ConsultationTriage? _triage;
    private List<TriagePattern> _all = new();
    private List<TriagePattern> _view = new();
    private CancellationTokenSource? _work;

    public MainForm()
    {
        Text = "ResumeTri — résumés des consultations (copie de StudioV, lecture seule)";
        Width = 1300; Height = 850; StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;

        var source = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, Padding = new Padding(8, 8, 8, 0) };
        source.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        source.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        source.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        source.Controls.Add(Caption("Copie de StudioV (.mdb)"), 0, 0);
        source.Controls.Add(_database, 1, 0);
        source.Controls.Add(Browse(_database, "Base Access|*.mdb;*.accdb|Tous les fichiers|*.*"), 2, 0);
        source.Controls.Add(Caption("Groupe de travail (.mdw, facultatif)"), 0, 1);
        source.Controls.Add(_workgroup, 1, 1);
        source.Controls.Add(Browse(_workgroup, "Groupe de travail|*.mdw|Tous les fichiers|*.*"), 2, 1);
        _sample.Items.AddRange(new object[] { "Toute la base", "1 patient sur 5", "1 patient sur 20 (pour apprendre vite)", "1 patient sur 100 (essai)" });
        _sample.SelectedIndex = 0;
        var login = Row(Caption("Utilisateur"), _user, Caption("Mot de passe"), _password, Caption("Lire"), _sample, _read, _progress);
        source.Controls.Add(login, 1, 2);
        source.SetColumnSpan(login, 2);

        _filter.Items.AddRange(new object[]
        {
            "Lignes à décider (non retenues par les règles)", "Lignes que les règles retiennent", "Lignes gardées", "Lignes jetées", "Toutes les lignes"
        });
        _filter.SelectedIndex = 0;
        var filters = Row(_filter, _search, _counts);
        filters.Dock = DockStyle.Top;

        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Fois", Width = 60, DefaultCellStyle = { Alignment = DataGridViewContentAlignment.MiddleRight } });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Ligne (exemple)", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Décision", Width = 110 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Par", Width = 70 });
        _grid.CellValueNeeded += GridValue;
        _grid.CellFormatting += GridColor;
        _grid.SelectionChanged += (_, _) => ShowContext();

        var decide = Row(_keep, _drop, _clear);
        decide.Dock = DockStyle.Bottom;
        var left = new Panel { Dock = DockStyle.Fill };
        left.Controls.Add(_grid);
        left.Controls.Add(decide);
        left.Controls.Add(filters);

        var right = new Panel { Dock = DockStyle.Fill };
        right.Controls.Add(_context);
        right.Controls.Add(new Label { Dock = DockStyle.Top, Text = "Dans les consultations (ligne choisie : « >> », retenue : « + », non retenue : « - ») :", AutoSize = true, Padding = new Padding(0, 4, 0, 4) });

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical, SplitterDistance = 760 };
        split.Panel1.Controls.Add(left);
        split.Panel2.Controls.Add(right);

        var bottom = Row(Caption("Modèle"), _model, _learn, _ollama, _stop, Caption("   "), _patient, _preview, _testPatient, Caption("   "), _export);
        bottom.Dock = DockStyle.Bottom;
        bottom.Padding = new Padding(8);
        var status = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(8, 0, 8, 0) };
        status.Controls.Add(_status);

        Controls.Add(split);
        Controls.Add(status);
        Controls.Add(bottom);
        Controls.Add(source);

        _read.Click += async (_, _) => await ReadDatabaseAsync();
        _filter.SelectedIndexChanged += (_, _) => Refilter();
        _search.TextChanged += (_, _) => Refilter();
        _keep.Click += (_, _) => Decide(TriageChoice.Keep);
        _drop.Click += (_, _) => Decide(TriageChoice.Drop);
        _clear.Click += (_, _) => Decide(TriageChoice.Undecided);
        _ollama.Click += async (_, _) => await SortWithOllamaAsync();
        _stop.Click += (_, _) => _work?.Cancel();
        _learn.Click += (_, _) =>
        {
            if (_triage == null) return;
            SaveSettings();
            using var learn = new LearnForm(_triage, _model.Text, SaveDecisions);
            learn.ShowDialog(this);
            Refilter();
        };
        _preview.Click += (_, _) => Preview();
        _testPatient.Click += (_, _) =>
        {
            // Pas besoin d'avoir lu la base : la fenêtre lit seulement les consultations du patient.
            var path = _database.Text.Trim().Trim('"');
            if (!File.Exists(path)) { Fail("Choisissez d'abord la copie de la base StudioV (.mdb)."); return; }
            SaveSettings();
            string? decisions = _triage?.DecisionsJson();
            if (decisions == null) try { decisions = File.Exists(DecisionsPath) ? File.ReadAllText(DecisionsPath) : null; } catch (Exception) { decisions = null; }
            var options = new AccessReadOptions(path, "", _workgroup.Text.Trim().Trim('"'), _user.Text.Trim(), _password.Text);
            using var test = new PatientTestForm(options, _model.Text, decisions, _patient.Text.Trim());
            test.ShowDialog(this);
        };
        _export.Click += (_, _) => Export();
        KeyDown += (_, e) =>
        {
            if (!_grid.Focused) return;
            if (e.KeyCode == Keys.G) { Decide(TriageChoice.Keep); e.Handled = true; }
            else if (e.KeyCode == Keys.J) { Decide(TriageChoice.Drop); e.Handled = true; }
            else if (e.KeyCode == Keys.Delete) { Decide(TriageChoice.Undecided); e.Handled = true; }
        };
        FormClosing += (_, e) =>
        {
            if (_work != null) { e.Cancel = true; _work.Cancel(); return; }
            SaveSettings();
        };
        LoadSettings();
        Ready(false);
    }

    private static Label Caption(string text) => new() { Text = text, AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(0, 6, 0, 0) };

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Dock = DockStyle.Fill };
        row.Controls.AddRange(controls);
        return row;
    }

    private Button Browse(TextBox target, string filter)
    {
        var b = new Button { Text = "Parcourir…", AutoSize = true };
        b.Click += (_, _) =>
        {
            using var dialog = new OpenFileDialog { Filter = filter, CheckFileExists = true };
            if (dialog.ShowDialog(this) == DialogResult.OK) target.Text = dialog.FileName;
        };
        return b;
    }

    private void Ready(bool loaded)
    {
        foreach (var c in new Control[] { _keep, _drop, _clear, _learn, _ollama, _preview, _export, _filter, _search }) c.Enabled = loaded && _work == null;
        _testPatient.Enabled = _work == null;
        _read.Enabled = _work == null;
        _stop.Enabled = _work != null;
    }

    // ---------- Lecture de la base ----------

    private async Task ReadDatabaseAsync()
    {
        var path = _database.Text.Trim().Trim('"');
        if (!File.Exists(path)) { Fail("Fichier introuvable : " + path); return; }
        var options = new AccessReadOptions(path, "", _workgroup.Text.Trim().Trim('"'), _user.Text.Trim(), _password.Text);
        SaveSettings();
        _work = new CancellationTokenSource();
        var token = _work.Token;
        Ready(false);
        _triage = null;
        _progress.Visible = true; _progress.Style = ProgressBarStyle.Marquee;
        _status.Text = "Lecture de la base…";
        var watch = Stopwatch.StartNew();
        try
        {
            var progress = new Progress<int>(n => _status.Text = $"Lecture de la base… {n.ToString("N0", Fr)} consultations lues");
            var every = _sample.SelectedIndex switch { 1 => 5, 2 => 20, 3 => 100, _ => 1 };
            var (triage, read, skipped) = await Task.Run(() => Read(options, every, progress, token), token);
            _sampled = every;
            _triage = triage;
            LoadDecisions();
            _all = triage.Patterns();
            Refilter();
            var patients = triage.Consultations.Select(c => c.Patient).Distinct().Count();
            _status.Text = $"{read.ToString("N0", Fr)} consultations lues en {watch.Elapsed.TotalSeconds:N0} s ; {triage.Consultations.Count.ToString("N0", Fr)} "
                + $"avec du texte utile possible, pour {patients.ToString("N0", Fr)} patients ; {_all.Count.ToString("N0", Fr)} sortes de lignes."
                + (skipped > 0 ? $" {skipped.ToString("N0", Fr)} consultations sans patient numérique ignorées." : "")
                + (_sampled > 1 ? $" Échantillon : 1 patient sur {_sampled} — vos choix serviront aussi quand vous lirez toute la base." : "");
        }
        catch (OperationCanceledException) { _status.Text = "Lecture arrêtée."; }
        catch (Exception ex) { Fail("Lecture impossible : " + ex.Message); }
        finally
        {
            _work.Dispose(); _work = null;
            _progress.Visible = false; _progress.Style = ProgressBarStyle.Continuous;
            Ready(_triage != null);
        }
    }

    private static (ConsultationTriage Triage, int Read, int Skipped) Read(AccessReadOptions options, int onePatientIn, IProgress<int> progress, CancellationToken token)
    {
        var data = new FoAccessData(options);
        var mapping = StudioCopy.Mapping(data);
        var triage = new ConsultationTriage();
        int read = 0, skipped = 0;
        foreach (var (patient, consultation) in data.ReadAllResumeTimelines(mapping, token, onePatientIn))
        {
            if (++read % 2000 == 0) progress.Report(read);
            if (!int.TryParse(patient, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) || id <= 0) { skipped++; continue; }
            triage.Add(id, consultation);
        }
        return (triage, read, skipped);
    }

    // ---------- Liste des sortes de lignes ----------

    private TriageChoice Choice(TriagePattern p) => _triage!.ChoiceOf(p.Pattern, p.FromRules);

    private void Refilter()
    {
        if (_triage == null) return;
        var words = _search.Text.Trim().ToLowerInvariant();
        _view = _all.Where(p => _filter.SelectedIndex switch
        {
            0 => !p.FromRules && Choice(p) == TriageChoice.Undecided,
            1 => p.FromRules,
            2 => Choice(p) == TriageChoice.Keep,
            3 => Choice(p) == TriageChoice.Drop,
            _ => true
        } && (words.Length == 0 || p.Pattern.Contains(words, StringComparison.Ordinal))).ToList();
        _grid.RowCount = 0;
        _grid.RowCount = _view.Count;
        _grid.Invalidate();
        UpdateCounts();
        ShowContext();
    }

    private void UpdateCounts()
    {
        if (_triage == null) return;
        int keep = 0, drop = 0, open = 0;
        foreach (var p in _all)
            switch (Choice(p)) { case TriageChoice.Keep: keep++; break; case TriageChoice.Drop: drop++; break; default: open++; break; }
        _counts.Text = $"   {_view.Count.ToString("N0", Fr)} affichées — gardées {keep.ToString("N0", Fr)}, jetées {drop.ToString("N0", Fr)}, à décider {open.ToString("N0", Fr)}";
        _counts.Padding = new Padding(0, 6, 0, 0);
    }

    private void GridValue(object? sender, DataGridViewCellValueEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _view.Count || _triage == null) return;
        var p = _view[e.RowIndex];
        _triage.Decisions.TryGetValue(p.Pattern, out var d);
        e.Value = e.ColumnIndex switch
        {
            0 => p.Count.ToString("N0", Fr),
            1 => p.Example,
            2 => Choice(p) switch { TriageChoice.Keep => "Garder", TriageChoice.Drop => "Jeter", _ => "?" },
            _ => d is { Choice: not TriageChoice.Undecided } ? d.By : p.FromRules ? "Règles" : ""
        };
    }

    private void GridColor(object? sender, DataGridViewCellFormattingEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _view.Count || _triage == null || e.CellStyle == null) return;
        e.CellStyle.BackColor = Choice(_view[e.RowIndex]) switch
        {
            TriageChoice.Keep => Color.FromArgb(226, 246, 226),
            TriageChoice.Drop => Color.FromArgb(246, 228, 228),
            _ => SystemColors.Window
        };
    }

    private List<TriagePattern> Selected() => _grid.SelectedRows.Cast<DataGridViewRow>()
        .Where(r => r.Index >= 0 && r.Index < _view.Count).OrderBy(r => r.Index).Select(r => _view[r.Index]).ToList();

    private void Decide(TriageChoice choice)
    {
        if (_triage == null) return;
        var selected = Selected();
        if (selected.Count == 0) return;
        var first = _grid.SelectedRows.Cast<DataGridViewRow>().Min(r => r.Index);
        foreach (var p in selected)
        {
            if (choice == TriageChoice.Undecided) _triage.Decisions.Remove(p.Pattern);
            else _triage.Decisions[p.Pattern] = new TriageDecision(choice, ConsultationTriage.ByYou, DateTime.Now);
        }
        SaveDecisions();
        var stays = _filter.SelectedIndex == 4 || _filter.SelectedIndex == 1;
        if (stays) { _grid.Invalidate(); UpdateCounts(); ShowContext(); return; }
        Refilter();
        // On reste au même endroit : la ligne suivante prend la place de celle décidée.
        if (_view.Count > 0)
        {
            var row = Math.Min(first, _view.Count - 1);
            _grid.ClearSelection();
            _grid.CurrentCell = _grid.Rows[row].Cells[1];
            _grid.Rows[row].Selected = true;
        }
    }

    private void ShowContext()
    {
        if (_triage == null) { _context.Text = ""; return; }
        var selected = Selected();
        if (selected.Count != 1) { _context.Text = selected.Count > 1 ? $"{selected.Count} lignes choisies." : ""; return; }
        var p = selected[0];
        var b = new StringBuilder();
        b.Append("Sorte de ligne : ").AppendLine(p.Pattern).AppendLine();
        foreach (var c in _triage.Containing(p.Pattern).Take(8))
        {
            b.Append("Patient ").Append(c.Patient).Append(" — ").AppendLine(c.Date.ToString("dd/MM/yyyy", Fr));
            foreach (var l in c.RuleLines.Concat(c.Other))
            {
                var mine = ConsultationTriage.Pattern(l) == p.Pattern;
                var kept = _triage.Kept(c).Contains(l);
                b.Append(mine ? ">> " : kept ? " + " : " - ").AppendLine(l);
            }
            b.AppendLine();
        }
        _context.Text = b.ToString();
    }

    // ---------- Ollama ----------

    private async Task SortWithOllamaAsync()
    {
        if (_triage == null) return;
        var todo = _all.Where(p => !p.FromRules && Choice(p) == TriageChoice.Undecided).ToList();
        if (todo.Count == 0) { _status.Text = "Aucune ligne à décider."; return; }
        SaveSettings();
        _work = new CancellationTokenSource();
        var token = _work.Token;
        Ready(true);
        _progress.Visible = true; _progress.Maximum = todo.Count; _progress.Value = 0;
        var watch = Stopwatch.StartNew();
        int done = 0, kept = 0, failed = 0;
        const int batch = 25;
        try
        {
            using var sorter = new OllamaLineSorter(_model.Text);
            // Vos choix (lots d'apprentissage, G/J) servent d'exemples : Ollama les imite.
            var examples = _triage.Examples();
            for (var i = 0; i < todo.Count; i += batch)
            {
                token.ThrowIfCancellationRequested();
                var part = todo.Skip(i).Take(batch).ToList();
                var answer = await sorter.SortAsync(part.Select(p => p.Example).ToList(), token, examples);
                if (answer == null) failed += part.Count;
                else
                    for (var k = 0; k < part.Count; k++)
                    {
                        // Une décision prise entre-temps par vous n'est jamais remplacée.
                        if (_triage.Decisions.TryGetValue(part[k].Pattern, out var d) && d.By == ConsultationTriage.ByYou) continue;
                        _triage.Decisions[part[k].Pattern] = new TriageDecision(answer[k] ? TriageChoice.Keep : TriageChoice.Drop, ConsultationTriage.ByModel);
                        if (answer[k]) kept++;
                    }
                done += part.Count;
                SaveDecisions();
                _progress.Value = Math.Min(done, _progress.Maximum);
                var left = TimeSpan.FromSeconds(watch.Elapsed.TotalSeconds / done * (todo.Count - done));
                _status.Text = $"Ollama : {done.ToString("N0", Fr)} / {todo.Count.ToString("N0", Fr)} lignes, {kept.ToString("N0", Fr)} gardées"
                    + (failed > 0 ? $", {failed.ToString("N0", Fr)} sans réponse lisible (restent à décider)" : "")
                    + $" — reste environ {(left.TotalHours >= 1 ? $"{(int)left.TotalHours} h {left.Minutes:00}" : $"{left.Minutes} min")}. Vous pouvez arrêter et reprendre plus tard.";
                if ((i / batch) % 8 == 0) { _grid.Invalidate(); UpdateCounts(); }
            }
            _status.Text = $"Ollama a fini : {done.ToString("N0", Fr)} lignes, {kept.ToString("N0", Fr)} gardées. Vérifiez « Lignes gardées » et « Lignes jetées » : vos choix priment.";
        }
        catch (OperationCanceledException) { _status.Text = $"Arrêté : {done.ToString("N0", Fr)} lignes triées par Ollama (gardées). Reprenez quand vous voulez."; }
        catch (Exception ex) { Fail(ex.Message); }
        finally
        {
            SaveDecisions();
            _work.Dispose(); _work = null;
            _progress.Visible = false;
            Ready(true);
            Refilter();
        }
    }

    // ---------- Aperçu et export ----------

    private void Preview()
    {
        if (_triage == null) return;
        if (!int.TryParse(_patient.Text.Trim(), out var id)) { _context.Text = "Indiquez un code patient (nombre)."; return; }
        var b = new StringBuilder();
        b.Append("Résumé du patient ").Append(id).AppendLine(" tel qu'il partira au cabinet (une ligne par consultation retenue) :").AppendLine();
        var any = false;
        foreach (var c in _triage.Consultations.Where(c => c.Patient == id).OrderBy(c => c.Date))
        {
            var kept = _triage.Kept(c);
            if (kept.Count == 0) continue;
            any = true;
            b.AppendLine(c.Date.ToString("dd/MM/yy", Fr));
            foreach (var l in kept) b.Append("    ").AppendLine(l);
        }
        if (!any) b.AppendLine("Rien de retenu pour ce patient.");
        _grid.ClearSelection();
        _context.Text = b.ToString();
    }

    private void Export()
    {
        if (_triage == null) return;
        var items = _triage.Build();
        var open = _all.Count(p => Choice(p) == TriageChoice.Undecided);
        var patients = items.Select(i => i.Patient).Distinct().Count();
        var message = $"{items.Count.ToString("N0", Fr)} consultations pour {patients.ToString("N0", Fr)} patients partiront au cabinet.";
        if (open > 0) message += $"\n\n{open.ToString("N0", Fr)} sortes de lignes ne sont pas décidées : elles ne partiront pas.";
        if (_sampled > 1) message += $"\n\nAttention : seule une partie de la base a été lue (1 patient sur {_sampled}). Pour tous les patients, "
            + "relisez « Toute la base » : vos choix sont gardés.";
        message += "\n\nLe fichier contient des textes de dossiers : il sera chiffré par un mot de passe (10 caractères au moins), "
            + "à donner à la page Résumés du serveur du cabinet. Continuer ?";
        if (MessageBox.Show(this, message, Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        var password = AskPassword();
        if (password == null) return;
        using var dialog = new SaveFileDialog
        {
            Filter = "Résumés EyeChat|*" + ConsultationTriage.Extension, DefaultExt = ConsultationTriage.Extension,
            FileName = "resumes-consultations-" + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ConsultationTriage.Extension
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            File.WriteAllBytes(dialog.FileName, ConsultationTriage.Export(items, password));
            _status.Text = $"Fichier créé : {dialog.FileName} ({new FileInfo(dialog.FileName).Length / 1024.0 / 1024.0:N1} Mo). "
                + "Au cabinet : page Résumés du serveur, « Importer les résumés ».";
        }
        catch (Exception ex) { Fail("Fichier non créé : " + ex.Message); }
    }

    private string? AskPassword()
    {
        using var form = new Form { Text = "Mot de passe du fichier", Width = 420, Height = 200, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false };
        var first = new TextBox { UseSystemPasswordChar = true, Width = 240 };
        var second = new TextBox { UseSystemPasswordChar = true, Width = 240 };
        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Text = "Annuler", DialogResult = DialogResult.Cancel, AutoSize = true };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(10) };
        layout.Controls.Add(Caption("Mot de passe"), 0, 0); layout.Controls.Add(first, 1, 0);
        layout.Controls.Add(Caption("Confirmer"), 0, 1); layout.Controls.Add(second, 1, 1);
        layout.Controls.Add(Row(ok, cancel), 1, 2);
        form.Controls.Add(layout);
        form.AcceptButton = ok; form.CancelButton = cancel;
        while (form.ShowDialog(this) == DialogResult.OK)
        {
            if (first.Text.Length < 10) MessageBox.Show(form, "10 caractères au moins.", form.Text);
            else if (first.Text != second.Text) MessageBox.Show(form, "Les deux mots de passe sont différents.", form.Text);
            else return first.Text;
        }
        return null;
    }

    // ---------- Fichiers locaux (sur ce PC seulement) ----------

    private void LoadDecisions()
    {
        try { if (File.Exists(DecisionsPath)) _triage!.LoadDecisions(File.ReadAllText(DecisionsPath)); }
        catch (Exception ex) { Fail("Décisions précédentes illisibles (" + ex.Message + ") : on repart de zéro."); }
    }

    private void SaveDecisions()
    {
        if (_triage == null) return;
        try
        {
            Directory.CreateDirectory(Folder);
            var temp = DecisionsPath + ".tmp";
            File.WriteAllText(temp, _triage.DecisionsJson());
            File.Move(temp, DecisionsPath, overwrite: true);
        }
        catch (Exception ex) { Fail("Décisions non enregistrées : " + ex.Message); }
    }

    private void LoadSettings()
    {
        try
        {
            var s = File.Exists(SettingsPath) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath)) : null;
            s ??= new Settings();
            _database.Text = s.Database; _workgroup.Text = s.Workgroup; _user.Text = s.User;
            _model.Text = string.IsNullOrWhiteSpace(s.Model) ? OllamaLineSorter.DefaultModel : s.Model;
        }
        catch (Exception) { _model.Text = OllamaLineSorter.DefaultModel; }
    }

    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            // Le mot de passe de la base n'est jamais enregistré.
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(new Settings(_database.Text.Trim(), _workgroup.Text.Trim(), _user.Text.Trim(), _model.Text.Trim())));
        }
        catch (Exception) { /* réglages de confort seulement */ }
    }

    private void Fail(string message)
    {
        _status.Text = message;
        MessageBox.Show(this, message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }
}
