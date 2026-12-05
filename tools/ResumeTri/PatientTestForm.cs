using System.Diagnostics;
using System.Globalization;
using System.Text;
using ChatServeur.Resumes;
using EyeChat.Data;
using EyeChat.Fundus;

namespace ResumeTri;

/// <summary>Correspondance des tables de StudioV trouvée dans la copie (noms habituels).</summary>
internal static class StudioCopy
{
    public static FoMapping Mapping(FoAccessData data)
    {
        var schema = data.Inspect();
        var mapping = FoMapping.Suggest(schema);
        if (mapping.ConsultationsTable.Length == 0 || mapping.ConsultationPatientId.Length == 0 || mapping.ConsultationDate.Length == 0 || mapping.ConsultationId.Length == 0)
            throw new InvalidOperationException("Table « Consultation » (champs « N° consultation », « Code patient », « Date ») introuvable dans cette base. "
                + "Tables trouvées : " + string.Join(", ", schema.Select(f => f.Table).Distinct().Take(40)));
        return mapping;
    }
}

/// <summary>
/// Essai sur un patient (au hasard ou choisi) : à gauche ses consultations telles quelles, les lignes gardées par le modèle en vert ;
/// à droite ce que le modèle garde, date par date, et ce que gardent les règles et vos choix. Le modèle ne fait que choisir des
/// lignes (des numéros) : il ne réécrit rien. Rien n'est enregistré : c'est un essai.
/// </summary>
public sealed class PatientTestForm : Form
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");
    private static readonly Color KeptColor = Color.FromArgb(200, 240, 200);
    private readonly AccessReadOptions _options;
    private readonly string _model;
    private readonly string? _decisions;
    private readonly Random _random = new();
    private FoAccessData? _data;
    private FoMapping? _mapping;
    private List<(string Patient, int Consultations)>? _patients;
    private CancellationTokenSource? _work;

    private readonly Button _randomButton = new() { Text = "Patient au hasard", AutoSize = true, Font = new Font(SystemFonts.MessageBoxFont!, FontStyle.Bold) };
    private readonly TextBox _code = new() { Width = 90, PlaceholderText = "Code patient" };
    private readonly Button _load = new() { Text = "Charger ce patient", AutoSize = true };
    private readonly Label _status = new() { AutoSize = true, Padding = new Padding(8, 6, 0, 0) };
    private readonly ProgressBar _progress = new() { Width = 200, Visible = false };
    private readonly RichTextBox _consultations = new() { Dock = DockStyle.Fill, ReadOnly = true, Font = new Font("Consolas", 10f), BackColor = SystemColors.Window, WordWrap = true };
    private readonly RichTextBox _modelSummary = new() { Dock = DockStyle.Fill, ReadOnly = true, Font = new Font("Segoe UI", 10f), BackColor = SystemColors.Window };
    private readonly RichTextBox _rulesSummary = new() { Dock = DockStyle.Fill, ReadOnly = true, Font = new Font("Segoe UI", 10f), BackColor = SystemColors.Window };

    public PatientTestForm(AccessReadOptions options, string model, string? decisionsJson, string patient)
    {
        _options = options; _model = model; _decisions = decisionsJson;
        Text = $"Essai sur un patient — {model} (rien n'est enregistré)";
        Width = 1400; Height = 900; StartPosition = FormStartPosition.CenterParent;
        _code.Text = patient;

        var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(8), WrapContents = false };
        top.Controls.AddRange(new Control[] { _randomButton, _code, _load, _progress, _status });

        var left = new Panel { Dock = DockStyle.Fill };
        left.Controls.Add(_consultations);
        left.Controls.Add(new Label { Dock = DockStyle.Top, Text = "Consultations (en vert : lignes gardées par le modèle)", Font = new Font(SystemFonts.MessageBoxFont!, FontStyle.Bold), Height = 24 });
        var tabs = new TabControl { Dock = DockStyle.Fill };
        var t1 = new TabPage("Ce que le modèle garde"); t1.Controls.Add(_modelSummary);
        var t2 = new TabPage("Ce que gardent les règles et vos choix"); t2.Controls.Add(_rulesSummary);
        tabs.TabPages.Add(t1); tabs.TabPages.Add(t2);
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical };
        split.Panel1.Controls.Add(left);
        split.Panel2.Controls.Add(tabs);
        Controls.Add(split);
        Controls.Add(top);
        Shown += (_, _) => split.SplitterDistance = (int)(split.Width * 0.55);

        _randomButton.Click += async (_, _) => await RandomAsync();
        _load.Click += async (_, _) => await LoadAsync(_code.Text.Trim());
        _code.KeyDown += async (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await LoadAsync(_code.Text.Trim()); } };
        FormClosing += (_, _) => _work?.Cancel();
        Shown += async (_, _) => { if (_code.Text.Trim().Length > 0) await LoadAsync(_code.Text.Trim()); else await RandomAsync(); };
    }

    private async Task<FoMapping> MappingAsync()
    {
        _data ??= new FoAccessData(_options);
        return _mapping ??= await Task.Run(() => StudioCopy.Mapping(_data));
    }

    private async Task RandomAsync()
    {
        try
        {
            Busy(true, "Liste des patients…");
            var mapping = await MappingAsync();
            _patients ??= await Task.Run(() => _data!.ReadConsultationPatients(mapping, CancellationToken.None));
            // De préférence un patient suivi (au moins 3 consultations) : plus intéressant pour juger le tri.
            var followed = _patients.Where(p => p.Consultations >= 3).ToList();
            var pool = followed.Count > 0 ? followed : _patients;
            if (pool.Count == 0) { Busy(false, "Aucun patient avec des consultations."); return; }
            var chosen = pool[_random.Next(pool.Count)].Patient;
            _code.Text = chosen;
            await LoadAsync(chosen);
        }
        catch (Exception ex) { Busy(false, "Impossible : " + ex.Message); }
    }

    private async Task LoadAsync(string patient)
    {
        if (patient.Length == 0) return;
        _work?.Cancel();
        var work = _work = new CancellationTokenSource();
        var token = work.Token;
        _consultations.Clear(); _modelSummary.Clear(); _rulesSummary.Clear();
        try
        {
            Busy(true, $"Lecture des consultations du patient {patient}…");
            var mapping = await MappingAsync();
            var consultations = await Task.Run(() => _data!.ReadPatientConsultations(mapping, patient, token), token);
            if (token.IsCancellationRequested) return;
            if (consultations.Count == 0) { Busy(false, $"Aucune consultation pour le patient {patient}."); return; }

            // Gauche : les consultations telles quelles, ligne par ligne (on note où est chaque ligne pour la colorer ensuite).
            var lines = new List<PatientLine>();
            var where = new List<(int Start, int Length)>();
            var text = new StringBuilder();
            foreach (var c in consultations)
            {
                text.Append("──────── ").Append(c.Date.ToString("dd/MM/yyyy", Fr)).Append(" ────────\n");
                foreach (var l in ConsultationTriage.RawLines(c))
                {
                    where.Add((text.Length, l.Length));
                    lines.Add(new PatientLine(c.Date, c.Id, l, false));
                    text.Append(l).Append('\n');
                }
                text.Append('\n');
            }
            _consultations.Text = text.ToString();
            ShowRules(patient, consultations);
            if (lines.Count == 0) { Busy(false, "Consultations sans texte."); return; }

            // Le modèle lit tout l'historique et choisit les lignes.
            Busy(true, $"{consultations.Count} consultations, {lines.Count} lignes : {_model} choisit ce qui va dans le résumé…");
            _progress.Maximum = lines.Count; _progress.Value = 0;
            var watch = Stopwatch.StartNew();
            using var sorter = new OllamaLineSorter(_model);
            var progress = new Progress<int>(n => { if (!IsDisposed && _work == work) _progress.Value = Math.Min(n, _progress.Maximum); });
            var chosen = await sorter.SelectForPatientAsync(lines, token, progress);
            if (token.IsCancellationRequested || IsDisposed) return;

            var summary = new StringBuilder();
            var lastDate = DateTime.MinValue;
            int kept = 0, unread = 0;
            for (var i = 0; i < lines.Count; i++)
            {
                if (chosen[i] is null) unread++;
                if (chosen[i] != true) continue;
                kept++;
                _consultations.Select(where[i].Start, where[i].Length);
                _consultations.SelectionBackColor = KeptColor;
                if (lines[i].Date.Date != lastDate)
                {
                    if (summary.Length > 0) summary.Append('\n');
                    summary.Append(lines[i].Date.ToString("dd/MM/yy", Fr)).Append('\n');
                    lastDate = lines[i].Date.Date;
                }
                summary.Append("    ").Append(lines[i].Line).Append('\n');
            }
            _consultations.Select(0, 0);
            _modelSummary.Text = kept > 0 ? summary.ToString() : "Le modèle n'a rien gardé.";
            Busy(false, $"Patient {patient} : {consultations.Count} consultations, {lines.Count} lignes ; le modèle en garde {kept} "
                + $"({watch.Elapsed.TotalSeconds:N0} s)." + (unread > 0 ? $" {unread} lignes sans réponse lisible." : ""));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!IsDisposed) Busy(false, "Échec : " + ex.Message); }
    }

    /// <summary>Onglet de comparaison : ce que donneraient les règles et vos décisions enregistrées pour ce patient.</summary>
    private void ShowRules(string patient, IReadOnlyList<FoConsultation> consultations)
    {
        var triage = new ConsultationTriage();
        try { if (_decisions != null) triage.LoadDecisions(_decisions); } catch (Exception) { /* sans décisions : les règles seules */ }
        var id = int.TryParse(patient, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
        foreach (var c in consultations) triage.Add(id, c);
        var b = new StringBuilder();
        foreach (var c in triage.Consultations)
        {
            var kept = triage.Kept(c);
            if (kept.Count == 0) continue;
            b.Append(c.Date.ToString("dd/MM/yy", Fr)).Append('\n');
            foreach (var l in kept) b.Append("    ").Append(l).Append('\n');
            b.Append('\n');
        }
        _rulesSummary.Text = b.Length > 0 ? b.ToString() : "Les règles et vos choix ne gardent rien pour ce patient.";
    }

    private void Busy(bool busy, string message)
    {
        if (IsDisposed) return;
        _status.Text = message;
        _progress.Visible = busy;
        _randomButton.Enabled = _load.Enabled = true;
    }
}
