using EyeChat.Data;

namespace MdbCompare;

/// <summary>
/// Cherche où une mesure connue est rangée dans la base (lecture seule). Les extraits s'affichent seulement à
/// l'écran ; le rapport copié ne contient que des noms de tables, de colonnes et des nombres de lignes.
/// </summary>
public sealed class SearchForm : Form
{
    private readonly AccessReadOptions access;
    private readonly TextBox values = new() { Width = 220, PlaceholderText = "ex. 545 552" };
    private readonly DateTimePicker date = new() { Format = DateTimePickerFormat.Short, Width = 110, ShowCheckBox = true, Checked = false };
    private readonly TextBox keywords = new() { Width = 330, Text = SearchOptions.DefaultKeywords };
    private readonly Button run = new() { Text = "Chercher", AutoSize = true, Padding = new Padding(12, 2, 12, 2) };
    private readonly Button cancel = new() { Text = "Annuler", AutoSize = true, Visible = false };
    private readonly Button copy = new() { Text = "Copier le rapport (sans données patient)", AutoSize = true, Enabled = false };
    private readonly Label status = new() { AutoSize = true, Padding = new Padding(0, 6, 0, 0),
        Text = "Indiquez une pachymétrie connue (les deux yeux si possible) et le jour de la mesure." };
    private readonly ListView found = Grid(("Table", 170), ("Colonne", 150), ("Type", 90), ("Lignes", 60), ("Avec la date", 85), ("Toutes les valeurs", 110), ("Extrait (écran seulement)", 420));
    private readonly ListView names = Grid(("Table", 220), ("Colonne", 220), ("Type", 110), ("Mot reconnu", 120));
    private SearchResult? result;
    private SearchOptions? lastOptions;
    private CancellationTokenSource? running;

    public SearchForm(AccessReadOptions access)
    {
        this.access = access;
        Text = "Chercher une valeur — " + Path.GetFileName(access.DatabasePath);
        Width = 1150; Height = 700; StartPosition = FormStartPosition.CenterParent;
        Font = new Font("Segoe UI", 9f);

        var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Padding = new Padding(8) };
        top.Controls.AddRange(new Control[]
        {
            Caption("Valeurs connues :"), values, Caption("Date de la mesure :"), date,
            Caption("Mots dans le nom des colonnes :"), keywords, run, cancel, copy,
        });
        var help = new Label
        {
            Dock = DockStyle.Top, AutoSize = true, MaximumSize = new Size(1100, 0), Padding = new Padding(10, 0, 10, 6),
            Text = "Séparez les valeurs par des espaces (OD puis OG). 545 trouve aussi 545,0 et 0,545 (mm), et « Pachy 545 » dans un texte. " +
                   "Les colonnes en tête de liste ont la valeur sur la même ligne que la date et que les autres valeurs : c'est presque sûrement le bon champ. " +
                   "La base n'est pas modifiée.",
        };

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 380 };
        split.Panel1.Controls.Add(found);
        split.Panel1.Controls.Add(Title("Colonnes où les valeurs ont été trouvées (les plus probables d'abord)"));
        split.Panel2.Controls.Add(names);
        split.Panel2.Controls.Add(Title("Colonnes dont le nom ressemble à une pachymétrie"));

        Controls.Add(split);
        Controls.Add(status);
        status.Dock = DockStyle.Bottom;
        Controls.Add(help);
        Controls.Add(top);

        run.Click += async (_, _) => await RunAsync();
        cancel.Click += (_, _) => running?.Cancel();
        copy.Click += (_, _) =>
        {
            if (result == null || lastOptions == null) return;
            Clipboard.SetText(result.ToText(lastOptions));
            status.Text = "Rapport copié : il ne contient ni les valeurs cherchées, ni la date, ni les extraits.";
        };
        FormClosing += (_, _) => running?.Cancel();
        AcceptButton = run;
    }

    private static Label Caption(string text) => new() { Text = text, AutoSize = true, Padding = new Padding(0, 6, 0, 0) };
    private static Label Title(string text) => new() { Text = text, Dock = DockStyle.Top, AutoSize = true, Font = new Font("Segoe UI", 9f, FontStyle.Bold), Padding = new Padding(2, 4, 2, 4) };

    private static ListView Grid(params (string Title, int Width)[] columns)
    {
        var list = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, GridLines = true, HideSelection = false };
        foreach (var (title, width) in columns) list.Columns.Add(title, width);
        return list;
    }

    private async Task RunAsync()
    {
        var list = values.Text.Split(new[] { ' ', ';', '/', '\t' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (list.Count == 0 && string.IsNullOrWhiteSpace(keywords.Text))
        {
            status.Text = "Indiquez au moins une valeur ou un mot.";
            return;
        }
        var options = new SearchOptions(list, date.Checked ? date.Value.Date : null, keywords.Text);
        running = new CancellationTokenSource();
        var token = running.Token;
        run.Enabled = false; cancel.Visible = true; UseWaitCursor = true;
        void Progress(string table) => BeginInvoke(() => status.Text = "Lecture de la table " + table + "…");
        try
        {
            result = await Task.Run(() =>
            {
                using var db = AccessDatabase.Open(access);
                return MdbSearcher.Search(db, options, Progress, token);
            }, token);
            lastOptions = options;
            Fill(result);
            var best = result.Ranked().FirstOrDefault();
            status.Text = $"{result.TablesRead} tables lues, {result.Values.Count} colonne(s) contiennent une valeur, {result.Names.Count} nom(s) de colonne reconnu(s)."
                + (best is { Score: >= 2 } ? $" Champ le plus probable : {best.Table} . {best.Column}." : "")
                + (result.Errors.Count > 0 ? $" {result.Errors.Count} table(s) illisible(s)." : "");
            copy.Enabled = true;
        }
        catch (OperationCanceledException) { status.Text = "Recherche annulée."; }
        catch (Exception ex)
        {
            status.Text = "Échec de la recherche.";
            MessageBox.Show(this, ex.Message, "Erreur de lecture Access", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            run.Enabled = true; cancel.Visible = false; UseWaitCursor = false;
            running.Dispose(); running = null;
        }
    }

    private void Fill(SearchResult r)
    {
        found.BeginUpdate();
        found.Items.Clear();
        foreach (var v in r.Ranked())
            found.Items.Add(new ListViewItem(new[]
            {
                v.Table, v.Column, v.Type, v.Rows.ToString(), v.RowsWithDate.ToString(), v.RowsWithAllValues.ToString(), string.Join("   |   ", v.Samples),
            })
            {
                ForeColor = v.Score switch { 3 => Color.DarkGreen, 2 => Color.DarkBlue, 1 => Color.DarkOrange, _ => Color.Gray },
                Font = v.Score >= 2 ? new Font(found.Font, FontStyle.Bold) : found.Font,
            });
        found.EndUpdate();

        names.BeginUpdate();
        names.Items.Clear();
        foreach (var n in r.Names) names.Items.Add(new ListViewItem(new[] { n.Table, n.Column, n.Type, n.Keyword }));
        names.EndUpdate();
    }
}
