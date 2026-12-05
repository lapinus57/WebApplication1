using System.Diagnostics;
using System.Globalization;
using System.Text;
using ChatServeur.Resumes;

namespace ResumeTri;

/// <summary>
/// Test « un patient entier » : tout l'historique du patient est donné au modèle, qui choisit les lignes du résumé (des numéros,
/// jamais de texte réécrit). Comparé ligne par ligne avec les règles et vos choix. Rien n'est enregistré : c'est un essai.
/// </summary>
public sealed class PatientTestForm : Form
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");
    private readonly ConsultationTriage _triage;
    private readonly string _model;
    private readonly int _patient;
    private readonly CancellationTokenSource _work = new();
    private List<PatientLine> _lines = new();
    private bool?[] _choices = Array.Empty<bool?>();

    private readonly Label _head = new() { Dock = DockStyle.Top, AutoSize = false, Height = 46, Padding = new Padding(8, 6, 8, 0) };
    private readonly CheckBox _onlyDiff = new() { Text = "Seulement les lignes où MedGemma et vos choix diffèrent", AutoSize = true, Enabled = false };
    private readonly CheckBox _onlyKept = new() { Text = "Seulement ce que le modèle garde (son résumé)", AutoSize = true, Enabled = false };
    private readonly DataGridView _grid = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
        RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect, BackgroundColor = SystemColors.Window
    };
    private readonly ProgressBar _progress = new() { Dock = DockStyle.Top, Height = 8 };

    public PatientTestForm(ConsultationTriage triage, string model, int patient)
    {
        _triage = triage; _model = model; _patient = patient;
        Text = $"Test sur le patient {patient} — {model} (essai : rien n'est enregistré)";
        Width = 1200; Height = 850; StartPosition = FormStartPosition.CenterParent;
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Date", Width = 85 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Ligne", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Modèle", Width = 80 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Règles / vos choix", Width = 130 });
        var options = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(8, 0, 8, 4) };
        options.Controls.AddRange(new Control[] { _onlyDiff, _onlyKept });
        Controls.Add(_grid);
        Controls.Add(options);
        Controls.Add(_progress);
        Controls.Add(_head);
        _onlyDiff.CheckedChanged += (_, _) => { if (_onlyDiff.Checked) _onlyKept.Checked = false; Fill(); };
        _onlyKept.CheckedChanged += (_, _) => { if (_onlyKept.Checked) _onlyDiff.Checked = false; Fill(); };
        _grid.CellFormatting += Format;
        FormClosing += (_, _) => _work.Cancel();
        Shown += async (_, _) => await RunAsync();
    }

    private TriageChoice Current(PatientLine l) => _triage.ChoiceOf(ConsultationTriage.Pattern(l.Line), l.FromRules);

    private async Task RunAsync()
    {
        _lines = _triage.PatientLines(_patient);
        if (_lines.Count == 0) { _head.Text = "Aucune ligne pour ce patient (code inconnu, ou consultations vides)."; return; }
        var consultations = _lines.Select(l => l.ConsultationId).Distinct().Count();
        _progress.Maximum = _lines.Count;
        _head.Text = $"{consultations} consultations, {_lines.Count} lignes : {_model} lit tout l'historique et choisit les lignes du résumé…";
        var watch = Stopwatch.StartNew();
        try
        {
            using var sorter = new OllamaLineSorter(_model);
            var progress = new Progress<int>(n => { if (!IsDisposed) _progress.Value = Math.Min(n, _progress.Maximum); });
            _choices = await sorter.SelectForPatientAsync(_lines, _work.Token, progress);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { if (!IsDisposed) _head.Text = "Échec : " + ex.Message; return; }
        if (IsDisposed) return;
        _progress.Visible = false;
        int kept = 0, unread = 0, both = 0, onlyModel = 0, onlyYou = 0;
        for (var i = 0; i < _lines.Count; i++)
        {
            var mine = Current(_lines[i]);
            if (_choices[i] is not bool m) { unread++; continue; }
            if (m) kept++;
            if (m && mine == TriageChoice.Keep) both++;
            else if (m && mine != TriageChoice.Keep) onlyModel++;
            else if (!m && mine == TriageChoice.Keep) onlyYou++;
        }
        _head.Text = $"{watch.Elapsed.TotalSeconds:N0} s — {consultations} consultations, {_lines.Count} lignes. Le modèle garde {kept} lignes : "
            + $"{both} gardées aussi par les règles / vos choix, {onlyModel} en plus (vert foncé) ; il en jette {onlyYou} que vous gardez (rouge)."
            + (unread > 0 ? $" {unread} lignes sans réponse lisible." : "");
        _onlyDiff.Enabled = _onlyKept.Enabled = true;
        Fill();
    }

    private void Fill()
    {
        _grid.Rows.Clear();
        for (var i = 0; i < _lines.Count; i++)
        {
            var l = _lines[i];
            var mine = Current(l);
            var m = i < _choices.Length ? _choices[i] : null;
            var differs = m is bool b && b != (mine == TriageChoice.Keep);
            if (_onlyDiff.Checked && !differs) continue;
            if (_onlyKept.Checked && m != true) continue;
            var row = _grid.Rows.Add(l.Date.ToString("dd/MM/yy", Fr), l.Line,
                m switch { true => "garder", false => "jeter", _ => "?" },
                (mine switch { TriageChoice.Keep => "garder", TriageChoice.Drop => "jeter", _ => "à décider" }) + (l.FromRules ? " (règles)" : ""));
            _grid.Rows[row].Tag = i;
        }
    }

    private void Format(object? sender, DataGridViewCellFormattingEventArgs e)
    {
        if (e.RowIndex < 0 || e.CellStyle == null || _grid.Rows[e.RowIndex].Tag is not int i) return;
        var mine = Current(_lines[i]) == TriageChoice.Keep;
        var m = _choices.Length > i ? _choices[i] : null;
        e.CellStyle.BackColor = m switch
        {
            true when mine => Color.FromArgb(226, 246, 226),
            true => Color.FromArgb(190, 232, 190),
            false when mine => Color.FromArgb(246, 214, 214),
            _ => SystemColors.Window
        };
        if (m != true) e.CellStyle.ForeColor = Color.DimGray;
    }
}
