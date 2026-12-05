using System.Globalization;
using ChatServeur.Resumes;

namespace ResumeTri;

/// <summary>
/// Apprentissage par lots : quelques consultations tirées au hasard, Ollama propose ce qu'il garde (en imitant vos choix
/// précédents, donnés en exemple), vous corrigez, vous validez ; le lot suivant profite de vos corrections. Le taux d'accord
/// montre quand on peut laisser Ollama trier le reste seul.
/// </summary>
public sealed class LearnForm : Form
{
    private sealed record Row(TriageConsultation? Consultation, string Line, bool FromRules, bool? Proposed, bool Keep);

    private const int BatchSize = 10;
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");
    private readonly ConsultationTriage _triage;
    private readonly string _model;
    private readonly Action _saved;
    private readonly Random _random = new();
    private readonly List<string> _history = new();
    private List<Row> _rows = new();
    private int _lot;
    private CancellationTokenSource? _work;

    private readonly DataGridView _grid = new()
    {
        Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
        RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.CellSelect, BackgroundColor = SystemColors.Window,
        EditMode = DataGridViewEditMode.EditOnEnter
    };
    private readonly Label _head = new() { Dock = DockStyle.Top, AutoSize = false, Height = 52, Padding = new Padding(8, 6, 8, 0) };
    private readonly Label _stats = new() { AutoSize = true, Padding = new Padding(0, 6, 0, 0) };
    private readonly Button _next = new() { Text = "Valider ce lot et en proposer un autre", AutoSize = true, Font = new Font(SystemFonts.MessageBoxFont!, FontStyle.Bold) };
    private readonly Button _skip = new() { Text = "Autre lot sans valider", AutoSize = true };
    private readonly Button _close = new() { Text = "Valider et fermer", AutoSize = true };

    public LearnForm(ConsultationTriage triage, string model, Action saved)
    {
        _triage = triage; _model = model; _saved = saved;
        Text = "Apprendre par lots — Ollama propose, vous corrigez";
        Width = 1100; Height = 800; StartPosition = FormStartPosition.CenterParent;

        _grid.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "Garder", Width = 60 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Ligne", ReadOnly = true, AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Proposé par", ReadOnly = true, Width = 160 });
        _grid.CellFormatting += Format;
        _grid.CurrentCellDirtyStateChanged += (_, _) => { if (_grid.IsCurrentCellDirty) _grid.CommitEdit(DataGridViewDataErrorContexts.Commit); };
        _grid.CellValueChanged += (_, e) =>
        {
            if (e.RowIndex >= 0 && e.RowIndex < _rows.Count && e.ColumnIndex == 0 && _rows[e.RowIndex].Consultation == null)
                _rows[e.RowIndex] = _rows[e.RowIndex] with { Keep = _grid.Rows[e.RowIndex].Cells[0].Value is true };
            _grid.InvalidateRow(Math.Max(e.RowIndex, 0));
        };

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(8) };
        buttons.Controls.AddRange(new Control[] { _next, _skip, _close, _stats });
        Controls.Add(_grid);
        Controls.Add(buttons);
        Controls.Add(_head);

        _next.Click += async (_, _) => { Validate(); await NewLotAsync(); };
        _skip.Click += async (_, _) => await NewLotAsync();
        _close.Click += (_, _) => { Validate(); Close(); };
        FormClosing += (_, _) => _work?.Cancel();
        Shown += async (_, _) => await NewLotAsync();
    }

    private void Format(object? sender, DataGridViewCellFormattingEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _rows.Count || e.CellStyle == null) return;
        var r = _rows[e.RowIndex];
        if (r.Consultation != null)
        {
            e.CellStyle.BackColor = Color.FromArgb(225, 232, 245);
            e.CellStyle.Font = new Font(_grid.Font, FontStyle.Bold);
            return;
        }
        e.CellStyle.BackColor = r.Keep ? Color.FromArgb(226, 246, 226) : Color.FromArgb(246, 236, 236);
        if (r.Proposed is bool p && p != r.Keep && e.ColumnIndex == 2) e.CellStyle.ForeColor = Color.DarkRed;
    }

    /// <summary>Vos choix du lot deviennent des décisions (elles valent pour la même ligne dans toutes les consultations).</summary>
    private void Validate()
    {
        _grid.EndEdit();
        var judged = _rows.Where(r => r.Consultation == null).ToList();
        if (judged.Count == 0) return;
        var now = DateTime.Now;
        foreach (var r in judged)
            _triage.Decisions[ConsultationTriage.Pattern(r.Line)] = new TriageDecision(r.Keep ? TriageChoice.Keep : TriageChoice.Drop, ConsultationTriage.ByYou, now);
        var byModel = judged.Where(r => r.Proposed.HasValue).Select(r => (r.Proposed!.Value, r.Keep)).ToList();
        var agreement = ConsultationTriage.Agreement(byModel);
        _history.Add(double.IsNaN(agreement) ? $"lot {_lot} : —" : $"lot {_lot} : {agreement:P0} d'accord");
        _stats.Text = "   Ollama était d'accord avec vous — " + string.Join(" ; ", _history.TakeLast(6));
        _rows.Clear();
        _saved();
    }

    private async Task NewLotAsync()
    {
        _work?.Cancel();
        _work = new CancellationTokenSource();
        var token = _work.Token;
        _next.Enabled = _skip.Enabled = false;
        _grid.Rows.Clear();
        _rows = new List<Row>();
        var batch = _triage.RandomBatch(BatchSize, _random);
        if (batch.Count == 0) { _head.Text = "Plus aucune consultation avec une ligne à décider. Bravo !"; return; }
        _lot++;
        var examples = _triage.Examples();
        _head.Text = $"Lot {_lot} : {batch.Count} consultations au hasard. Ollama réfléchit (avec {examples.Count} de vos choix en exemple)…";

        // Lignes à faire juger : celles qui ne sont pas encore décidées.
        var open = batch.SelectMany(c => c.Other).Where(l => _triage.ChoiceOf(ConsultationTriage.Pattern(l), false) == TriageChoice.Undecided)
            .Distinct(StringComparer.Ordinal).ToList();
        var proposals = new Dictionary<string, bool>(StringComparer.Ordinal);
        var problem = "";
        try
        {
            using var sorter = new OllamaLineSorter(_model);
            for (var i = 0; i < open.Count; i += 25)
            {
                var part = open.Skip(i).Take(25).ToList();
                var answer = await sorter.SortAsync(part, token, examples);
                if (answer == null) continue;
                for (var k = 0; k < part.Count; k++) proposals[part[k]] = answer[k];
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { problem = " Ollama n'a pas répondu (" + ex.Message + ") : à vous de cocher."; }
        if (token.IsCancellationRequested || IsDisposed) return;

        foreach (var c in batch)
        {
            _rows.Add(new Row(c, $"Patient {c.Patient} — {c.Date.ToString("dd/MM/yyyy", Fr)}", false, null, false));
            foreach (var l in c.RuleLines)
            {
                var choice = _triage.ChoiceOf(ConsultationTriage.Pattern(l), true);
                _rows.Add(new Row(null, l, true, null, choice != TriageChoice.Drop));
            }
            foreach (var l in c.Other)
            {
                var pattern = ConsultationTriage.Pattern(l);
                var decided = _triage.Decisions.TryGetValue(pattern, out var d) ? d : null;
                bool? proposed = proposals.TryGetValue(l, out var p) ? p : null;
                var keep = decided is { Choice: not TriageChoice.Undecided } ? decided.Choice == TriageChoice.Keep : proposed ?? false;
                _rows.Add(new Row(null, l, false, decided is { Choice: not TriageChoice.Undecided } ? null : proposed, keep));
            }
        }
        foreach (var r in _rows)
        {
            var i = _grid.Rows.Add(r.Consultation != null ? null : r.Keep, r.Line, Source(r));
            if (r.Consultation != null) _grid.Rows[i].Cells[0].ReadOnly = true;
        }
        _head.Text = $"Lot {_lot} : {batch.Count} consultations au hasard. Cochez ce qui doit aller dans le résumé, décochez le reste, puis validez. "
            + "Votre choix vaudra pour la même ligne (aux chiffres près) dans toutes les consultations, et servira d'exemple à Ollama pour le lot suivant." + problem;
        _next.Enabled = _skip.Enabled = true;
    }

    private string Source(Row r)
    {
        if (r.Consultation != null) return "";
        if (_triage.Decisions.TryGetValue(ConsultationTriage.Pattern(r.Line), out var d) && d.Choice != TriageChoice.Undecided) return "déjà décidé (" + d.By + ")";
        if (r.FromRules) return "règles";
        return r.Proposed is bool p ? "Ollama : " + (p ? "garder" : "jeter") : "à décider";
    }
}
