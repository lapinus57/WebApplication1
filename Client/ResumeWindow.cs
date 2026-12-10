using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using EyeChat.SmsMail;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;

namespace Client
{
    /// <summary>
    /// Résumé du patient tenu par EyeChat (une ligne par date) : lecture par œil, recherche, ajout, modification et
    /// suppression d'une ligne, création depuis les RSE de StudioV et ajout de la pachymétrie des consultations.
    /// Tout est sur le serveur du cabinet ; StudioV n'est jamais modifié. Suit le dossier ouvert tant qu'elle est affichée.
    /// </summary>
    public sealed class ResumeWindow : Window
    {
        private static readonly (string Code, string Label)[] Eyes = { ("G", "Général"), ("OD", "OD"), ("OG", "OG"), ("ODG", "Les deux") };
        private static readonly (string Code, string Label)[] Tabs = { ("Tout", "Tout"), ("G", "Général"), ("OD", "Œil droit"), ("OG", "Œil gauche"), ("ODG", "Les deux") };

        private readonly AppWindow _appWindow;
        private readonly TextBlock _title = new() { FontSize = 16, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap };
        private readonly StackPanel _tabs = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
        private readonly TextBox _search = new() { PlaceholderText = "Chercher (EYLEA, OCT, 2024…)" };
        private readonly StackPanel _list = new() { Spacing = 6 };
        private readonly TextBox _newDate = new() { Header = "Date", PlaceholderText = "12/03/24, oct 2022 (vide = sans date)", Width = 210 };
        private readonly ComboBox _newEye = new() { Header = "Œil", Width = 110 };
        private readonly TextBox _newText = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 60 };
        private readonly Button _sync = new() { Content = "Créer depuis les RSE StudioV" };
        private readonly Button _pachy = new() { Content = "Reprendre les consultations" };
        private readonly TextBlock _status = new() { FontSize = 11, Foreground = Brush(0x5A, 0x5A, 0x5A), TextWrapping = TextWrapping.Wrap };

        private ResumeSheet? _sheet;
        private string _tab = "Tout";
        private long? _editing;
        private long? _confirmDelete;
        private bool _exiting;
        private bool _busy;
        private string _patientLabel = "";

        public int PatientId { get; private set; }

        public ResumeWindow()
        {
            Title = "Résumé du patient";
            foreach (var (_, label) in Eyes) _newEye.Items.Add(label);
            _newEye.SelectedIndex = 0;
            foreach (var (code, label) in Tabs)
            {
                var b = new Button { Content = label, Tag = code, Padding = new Thickness(10, 3, 10, 3) };
                b.Click += (_, _) => { _tab = code; _editing = null; Render(); };
                _tabs.Children.Add(b);
            }
            _search.TextChanged += (_, _) => Render();
            _sync.Click += async (_, _) => await RunAsync(c => c.InvokeAsync<ResumeSheet>("ResumeSyncStudio", PatientId));
            _pachy.Click += async (_, _) => await RunAsync(c => c.InvokeAsync<ResumeSheet>("ResumeAddConsultations", PatientId), "Lecture des consultations…");
            ToolTipService.SetToolTip(_sync, "Reprend les RSE du patient importés dans la base d'EyeChat (une ligne par date, sans doublons). Une ligne déjà reprise (même modifiée ou supprimée ici) n'est jamais reprise deux fois.");
            ToolTipService.SetToolTip(_pachy, "Lit les consultations de StudioV (lecture seule) et n'en garde que l'utile : tonus, traitement, constatations anormales (FO, LAF, Bio), conclusions « => », pachymétrie. Une fois par consultation ; une ligne supprimée ici ne revient pas.");
            var add = new Button { Content = "Ajouter", VerticalAlignment = VerticalAlignment.Bottom };
            add.Click += async (_, _) => await AddAsync();

            var addRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            addRow.Children.Add(_newDate);
            addRow.Children.Add(_newEye);
            addRow.Children.Add(add);
            var addPanel = new StackPanel { Spacing = 4 };
            addPanel.Children.Add(new TextBlock { Text = "Nouvelle ligne", FontSize = 13 });
            addPanel.Children.Add(Toolbar(_newText));
            addPanel.Children.Add(_newText);
            addPanel.Children.Add(addRow);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            actions.Children.Add(_sync);
            actions.Children.Add(_pachy);

            var root = new Grid { Padding = new Thickness(12, 8, 12, 8), RowSpacing = 6, Background = Brush(0xFA, 0xFA, 0xF7), RequestedTheme = ElementTheme.Light };
            foreach (var height in new[] { GridLength.Auto, GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto, GridLength.Auto })
                root.RowDefinitions.Add(new RowDefinition { Height = height });
            void Put(UIElement e, int row) { Grid.SetRow((FrameworkElement)e, row); root.Children.Add(e); }
            Put(_title, 0);
            Put(new ScrollViewer { Content = _tabs, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled }, 1);
            Put(_search, 2);
            Put(new ScrollViewer { Content = _list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, 3);
            Put(new Border { BorderBrush = Brush(0xD0, 0xD4, 0xDA), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 6, 0, 0), Child = addPanel }, 4);
            Put(actions, 5);
            Put(_status, 6);
            Content = root;

            _appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(WindowNative.GetWindowHandle(this)));
            try { _appWindow.Resize(new Windows.Graphics.SizeInt32(620, 820)); } catch (Exception ex) { Helpers.Logger.Log("[Résumé] Taille : " + ex.GetType().Name); }
            // Fermer cache la fenêtre (elle garde sa place) ; fermée pour de bon avec EyeChat.
            _appWindow.Closing += (_, args) => { if (!_exiting) { args.Cancel = true; _appWindow.Hide(); } };
            App.ChatService.ResumeChanged += id => { if (id == PatientId && _appWindow.IsVisible && _editing == null) _ = LoadAsync(PatientId, _patientLabel, activate: false, syncStudio: false); };
        }

        public bool IsShown => _appWindow.IsVisible;

        public void CloseForExit()
        {
            _exiting = true;
            try { Close(); } catch (Exception ex) { Helpers.Logger.Log("[Résumé] Fermeture : " + ex.GetType().Name); }
        }

        private static HubConnection Server() => App.ChatService.GetSmsMailHistoryConnection();

        /// <summary>Affiche le résumé d'un patient (et la fenêtre), puis reprend les RSE importés dans la base d'EyeChat.</summary>
        public async Task LoadAsync(int patientId, string label, bool activate = true, bool syncStudio = true)
        {
            if (patientId <= 0) return;
            if (patientId != PatientId) { _editing = null; _confirmDelete = null; _search.Text = ""; }
            PatientId = patientId;
            _patientLabel = label;
            _title.Text = "Résumé · " + (string.IsNullOrWhiteSpace(label) ? $"patient {patientId}" : label);
            Title = _title.Text;
            if (activate) { _appWindow.Show(true); Activate(); }
            _status.Text = "Chargement…";
            try
            {
                var sheet = await Server().InvokeAsync<ResumeSheet>("ResumeGet", patientId);
                if (sheet.PatientId != PatientId) return; // un autre dossier a été ouvert entre-temps
                _sheet = sheet;
                if (string.IsNullOrWhiteSpace(label) && !string.IsNullOrWhiteSpace(sheet.PatientName))
                {
                    _patientLabel = sheet.PatientName;
                    _title.Text = Title = "Résumé · " + sheet.PatientName;
                }
                _status.Text = sheet.Exists ? $"{sheet.Lines.Count} ligne(s)" : "Pas encore de résumé EyeChat.";
                Render();
            }
            catch (Exception ex) { _status.Text = "Résumé indisponible : " + Message(ex); return; }
            // RSE importés depuis la dernière fois : repris tout de suite (jamais deux fois la même ligne), lignes regroupées par date.
            if (syncStudio) await RunAsync(c => c.InvokeAsync<ResumeSheet>("ResumeSyncStudio", patientId), "Lecture des RSE…");
        }

        private async Task RunAsync(Func<HubConnection, Task<ResumeSheet>> call, string working = "Enregistrement…")
        {
            if (_busy || PatientId <= 0) return;
            _busy = true;
            _status.Text = working;
            try
            {
                var sheet = await call(Server());
                if (sheet.PatientId == PatientId) { _sheet = sheet; _editing = null; _confirmDelete = null; Render(); }
                _status.Text = sheet.Notice.Length > 0 ? sheet.Notice : $"Enregistré · {sheet.Lines.Count} ligne(s)";
            }
            catch (Exception ex)
            {
                _status.Text = Message(ex);
                // Modifiée ailleurs : on recharge pour repartir de la dernière version.
                if (Message(ex).Contains("entre-temps", StringComparison.Ordinal)) { _editing = null; await LoadAsync(PatientId, _patientLabel, activate: false, syncStudio: false); _status.Text = Message(ex); }
            }
            finally { _busy = false; }
        }

        private async Task AddAsync()
        {
            if (string.IsNullOrWhiteSpace(_newText.Text)) { _status.Text = "Écrivez le texte de la ligne."; return; }
            var eye = Eyes[Math.Max(0, _newEye.SelectedIndex)].Code;
            var before = _sheet?.Lines.Count ?? 0;
            await RunAsync(c => c.InvokeAsync<ResumeSheet>("ResumeAdd", PatientId, _newDate.Text, eye, FromBox(_newText.Text)));
            if ((_sheet?.Lines.Count ?? 0) > before) { _newText.Text = ""; _newDate.Text = ""; }
        }

        private static string Message(Exception ex) => ex is HubException hub ? hub.Message.Replace("An unexpected error occurred invoking", "Erreur").Trim() : ex.Message;

        private void Render()
        {
            _sync.Content = _sheet?.Exists == true ? "Reprendre les nouveautés des RSE" : "Créer depuis les RSE StudioV";
            _sync.IsEnabled = _sheet != null;
            foreach (var b in _tabs.Children.OfType<Button>())
            {
                bool on = (string)b.Tag == _tab;
                b.Background = on ? Brush(0x2B, 0x6C, 0xB0) : Brush(0xEE, 0xF0, 0xF3);
                b.Foreground = on ? Brush(0xFF, 0xFF, 0xFF) : Brush(0x20, 0x20, 0x20);
                b.Content = Tabs.First(t => t.Code == (string)b.Tag).Label + (_sheet == null ? "" : $" ({Lines((string)b.Tag).Count()})");
            }
            _list.Children.Clear();
            if (_sheet == null) return;
            var query = _search.Text.Trim();
            var shown = Lines(_tab).Where(l => query.Length < 2 || ResumeLayout.Plain(l.Text).Contains(query, StringComparison.OrdinalIgnoreCase) || l.Date.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
            int? year = null;
            foreach (var line in shown)
            {
                var y = Year(line.Date);
                if (y != null && y != year)
                {
                    year = y;
                    _list.Children.Add(new TextBlock { Text = y.ToString(), FontWeight = FontWeights.Bold, FontSize = 14, Margin = new Thickness(0, 6, 0, 0) });
                }
                _list.Children.Add(line.Id == _editing ? Editor(line) : Row(line));
            }
            if (shown.Count == 0)
                _list.Children.Add(new TextBlock { Text = query.Length >= 2 ? "Rien trouvé." : "Aucune ligne.", Opacity = 0.7 });
        }

        private IEnumerable<ResumeLine> Lines(string tab) => (_sheet?.Lines ?? new List<ResumeLine>()).Where(l => tab switch
        {
            "OD" => l.Eye is "OD" or "ODG",
            "OG" => l.Eye is "OG" or "ODG",
            "ODG" => l.Eye == "ODG",
            "G" => l.Eye == "G",
            _ => true,
        });

        /// <summary>Année d'une date affichée (« 12/03/24 », « oct 2022 », « 2019 »), pour les intertitres.</summary>
        private static int? Year(string date)
        {
            var parts = date.Split(new[] { '/', ' ', '.', '-' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || !int.TryParse(parts[^1], out var y)) return null;
            if (y < 100) y += y <= DateTime.Today.Year % 100 + 1 ? 2000 : 1900;
            return y is > 1900 and < 2200 ? y : null;
        }

        private static SolidColorBrush EyeBrush(string eye) => eye switch
        {
            "OD" => Brush(0x2B, 0x6C, 0xB0),
            "OG" => Brush(0xDD, 0x6B, 0x20),
            "ODG" => Brush(0x80, 0x5A, 0xD5),
            _ => Brush(0x99, 0x99, 0x99),
        };

        private UIElement Row(ResumeLine line)
        {
            // Date dans une colonne fixe, texte à droite : une partie par œil (étiquette de couleur), lignes en retrait sous l'œil.
            // Texte uniforme : seuls le gras, l'italique et le souligné posés à la saisie sont appliqués.
            var date = new TextBlock
            {
                Text = line.Date.Length > 0 ? line.Date + (line.Approximate ? " ≈" : "") : "—",
                FontWeight = FontWeights.SemiBold, FontSize = 13, Width = 78, Margin = new Thickness(0, 1, 0, 0),
            };
            if (line.Approximate) ToolTipService.SetToolTip(date, "Date approximative");
            var body = new StackPanel { Spacing = 3 };
            var parts = ResumeLayout.Parts(line.Text);
            foreach (var part in parts)
            {
                var block = new StackPanel { Spacing = 1 };
                if (part.Eye.Length > 0)
                {
                    var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                    head.Children.Add(new Border
                    {
                        Background = EyeBrush(part.Eye), CornerRadius = new CornerRadius(3), Padding = new Thickness(5, 0, 5, 1),
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = new TextBlock { Text = part.Eye, FontSize = 11, FontWeight = FontWeights.Bold, Foreground = Brush(0xFF, 0xFF, 0xFF) },
                    });
                    if (part.Title.Length > 0)
                    {
                        var title = new RichTextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, VerticalAlignment = VerticalAlignment.Center };
                        var p = new Microsoft.UI.Xaml.Documents.Paragraph();
                        AddSpans(p.Inlines, part.Title);
                        title.Blocks.Add(p);
                        head.Children.Add(title);
                    }
                    block.Children.Add(head);
                }
                // Un seul bloc de texte pour toutes les lignes : on peut sélectionner et copier plusieurs lignes d'un coup
                // (une ligne par paragraphe, avec sa mise en forme).
                if (part.Lines.Count > 0)
                {
                    var rich = new RichTextBlock
                    {
                        FontSize = 13, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
                        Margin = new Thickness(part.Eye.Length > 0 ? 14 : 0, 0, 0, 0),
                    };
                    foreach (var text in part.Lines)
                    {
                        var paragraph = new Microsoft.UI.Xaml.Documents.Paragraph { Margin = new Thickness(0, 0, 0, 1) };
                        AddSpans(paragraph.Inlines, text);
                        rich.Blocks.Add(paragraph);
                    }
                    block.Children.Add(rich);
                }
                body.Children.Add(block);
            }
            if (parts.Count == 0) body.Children.Add(new TextBlock { Text = ResumeLayout.Plain(line.Text), FontSize = 13, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });

            var meta = new TextBlock
            {
                FontSize = 10.5, Opacity = 0.6, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
                Text = $"{Eyes.First(e => e.Code == line.Eye).Label} · {line.Source}" + (line.Version > 1 ? $" · modifiée par {line.UpdatedBy} le {line.UpdatedUtc.ToLocalTime():dd/MM/yy HH:mm}" : ""),
            };
            var edit = new HyperlinkButton { Content = "modifier", Padding = new Thickness(4, 0, 4, 0), FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
            edit.Click += (_, _) => { _editing = line.Id; _confirmDelete = null; Render(); };
            var footer = new Grid { Margin = new Thickness(0, 3, 0, 0) };
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(edit, 1);
            footer.Children.Add(meta);
            footer.Children.Add(edit);

            var grid = new Grid { ColumnSpacing = 8 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn(body, 1);
            Grid.SetRow(footer, 1);
            Grid.SetColumnSpan(footer, 2);
            grid.Children.Add(date);
            grid.Children.Add(body);
            grid.Children.Add(footer);
            return new Border
            {
                BorderBrush = EyeBrush(line.Eye), BorderThickness = new Thickness(4, 0, 0, 0), Padding = new Thickness(10, 6, 8, 5),
                Background = Brush(0xFF, 0xFF, 0xFF), CornerRadius = new CornerRadius(0, 4, 4, 0), Child = grid,
            };
        }

        private UIElement Editor(ResumeLine line)
        {
            var date = new TextBox { Header = "Date", Text = line.Date, Width = 160 };
            var eye = new ComboBox { Header = "Œil", Width = 110 };
            foreach (var (_, label) in Eyes) eye.Items.Add(label);
            eye.SelectedIndex = Math.Max(0, Array.FindIndex(Eyes, e => e.Code == line.Eye));
            var boxText = ToBox(line.Text);
            var lineCount = boxText.Split('\r').Length;
            // Hauteur donnée d'après le nombre de lignes (sinon la zone pouvait n'en montrer qu'une), défilement au-delà.
            // AcceptsReturn AVANT le texte : une zone encore sur une ligne coupe le texte au premier retour à la ligne.
            var text = new TextBox
            {
                AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontSize = 13,
                Height = Math.Clamp(28 + lineCount * 20, 120, 460),
            };
            text.Text = boxText;
            ScrollViewer.SetVerticalScrollBarVisibility(text, ScrollBarVisibility.Auto);
            // Contrôle : ce que la zone contient vraiment (nombres seulement).
            var check = new TextBlock { FontSize = 10.5, Opacity = 0.6 };
            void Count() => check.Text = $"{text.Text.Split('\r').Length} ligne(s), {text.Text.Length} caractères (ligne enregistrée : {lineCount} ligne(s), {line.Text.Length} caractères)";
            text.TextChanged += (_, _) => Count();
            Count();
            var save = new Button { Content = "Enregistrer" };
            save.Click += async (_, _) => await RunAsync(c => c.InvokeAsync<ResumeSheet>("ResumeUpdate", PatientId, line.Id, line.Version, date.Text,
                Eyes[Math.Max(0, eye.SelectedIndex)].Code, FromBox(text.Text)));
            var cancel = new Button { Content = "Annuler" };
            cancel.Click += (_, _) => { _editing = null; _confirmDelete = null; Render(); };
            // Pas de boîte de dialogue (une seule à la fois dans EyeChat) : premier clic « Supprimer », second « Confirmer ».
            var delete = new Button { Content = _confirmDelete == line.Id ? "Confirmer la suppression" : "Supprimer", Foreground = Brush(0xB4, 0x23, 0x18) };
            delete.Click += async (_, _) =>
            {
                if (_confirmDelete != line.Id) { _confirmDelete = line.Id; Render(); return; }
                await RunAsync(c => c.InvokeAsync<ResumeSheet>("ResumeDelete", PatientId, line.Id, line.Version));
            };
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            head.Children.Add(date);
            head.Children.Add(eye);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            buttons.Children.Add(save);
            buttons.Children.Add(cancel);
            buttons.Children.Add(delete);
            var stack = new StackPanel { Spacing = 4 };
            stack.Children.Add(head);
            stack.Children.Add(Toolbar(text));
            stack.Children.Add(text);
            stack.Children.Add(check);
            stack.Children.Add(buttons);
            return new Border
            {
                BorderBrush = EyeBrush(line.Eye), BorderThickness = new Thickness(4, 1, 1, 1), Padding = new Thickness(8, 6, 8, 6),
                Background = Brush(0xFF, 0xFD, 0xE8), Child = stack,
            };
        }

        /// <summary>Ajoute une ligne du résumé avec la mise en forme posée à la saisie (gras, italique, souligné).</summary>
        private static void AddSpans(Microsoft.UI.Xaml.Documents.InlineCollection inlines, string text)
        {
            foreach (var span in ResumeLayout.Spans(text))
            {
                var run = new Microsoft.UI.Xaml.Documents.Run
                {
                    Text = span.Text, Foreground = Brush(0x1F, 0x1F, 0x1F),
                    FontWeight = span.Bold ? FontWeights.Bold : FontWeights.Normal,
                    FontStyle = span.Italic ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal,
                };
                if (span.Underline)
                {
                    var u = new Microsoft.UI.Xaml.Documents.Underline();
                    u.Inlines.Add(run);
                    inlines.Add(u);
                }
                else inlines.Add(run);
            }
        }

        /// <summary>
        /// Petite barre de mise en forme au-dessus d'une zone de saisie : entoure la sélection de **…** (gras), *…* (italique),
        /// __…__ (souligné) ; un second clic sur un texte déjà entouré retire la marque. « • » ajoute une puce en début de ligne.
        /// Raccourcis Ctrl+B, Ctrl+I, Ctrl+U dans la zone.
        /// </summary>
        private static UIElement Toolbar(TextBox box)
        {
            var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            Button Make(string label, string tip, Action action, Windows.UI.Text.FontWeight? weight = null, Windows.UI.Text.FontStyle style = Windows.UI.Text.FontStyle.Normal, bool underline = false)
            {
                var content = new TextBlock { Text = label, FontWeight = weight ?? FontWeights.Normal, FontStyle = style };
                if (underline) content.TextDecorations = Windows.UI.Text.TextDecorations.Underline;
                var b = new Button { Content = content, Padding = new Thickness(9, 2, 9, 3), MinWidth = 34 };
                ToolTipService.SetToolTip(b, tip);
                b.Click += (_, _) => { action(); box.Focus(FocusState.Programmatic); };
                return b;
            }
            bar.Children.Add(Make("G", "Gras (Ctrl+B)", () => Wrap(box, "**"), FontWeights.Bold));
            bar.Children.Add(Make("I", "Italique (Ctrl+I)", () => Wrap(box, "*"), style: Windows.UI.Text.FontStyle.Italic));
            bar.Children.Add(Make("S", "Souligné (Ctrl+U)", () => Wrap(box, "__"), underline: true));
            bar.Children.Add(Make("•", "Puce en début de ligne", () => Bullet(box)));
            bar.Children.Add(new TextBlock
            {
                Text = "Sélectionnez le texte puis cliquez.", FontSize = 10.5, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0),
            });
            box.KeyDown += (_, e) =>
            {
                var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
                    .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
                if (!ctrl) return;
                string? mark = e.Key switch { Windows.System.VirtualKey.B => "**", Windows.System.VirtualKey.I => "*", Windows.System.VirtualKey.U => "__", _ => null };
                if (mark == null) return;
                Wrap(box, mark);
                e.Handled = true;
            };
            return bar;
        }

        /// <summary>Entoure la sélection de la marque (ou la retire si elle y est déjà). Sans sélection, pose les deux marques et place le curseur entre.</summary>
        private static void Wrap(TextBox box, string mark)
        {
            var text = box.Text;
            int start = box.SelectionStart, length = box.SelectionLength;
            // Les espaces sélectionnés aux bords restent hors des marques (« **mot** » et non « **mot ** »).
            while (length > 0 && char.IsWhiteSpace(text[start])) { start++; length--; }
            while (length > 0 && char.IsWhiteSpace(text[start + length - 1])) length--;
            var selected = text.Substring(start, length);
            // Déjà entouré (à l'intérieur ou à l'extérieur de la sélection) : on retire.
            if (length >= 2 * mark.Length && selected.StartsWith(mark, StringComparison.Ordinal) && selected.EndsWith(mark, StringComparison.Ordinal)
                && !(mark == "*" && selected.StartsWith("**", StringComparison.Ordinal) && !selected.StartsWith("***", StringComparison.Ordinal)))
            {
                box.Text = text[..start] + selected[mark.Length..^mark.Length] + text[(start + length)..];
                box.Select(start, length - 2 * mark.Length);
                return;
            }
            if (start >= mark.Length && start + length + mark.Length <= text.Length
                && text.Substring(start - mark.Length, mark.Length) == mark && text.Substring(start + length, mark.Length) == mark)
            {
                box.Text = text[..(start - mark.Length)] + selected + text[(start + length + mark.Length)..];
                box.Select(start - mark.Length, length);
                return;
            }
            if (selected.Contains('\r'))
            {
                // Plusieurs lignes : chaque ligne non vide est entourée (une marque ne passe pas d'une ligne à l'autre).
                var lines = selected.Split('\r').Select(l => l.Trim().Length == 0 ? l : mark + l + mark);
                var wrapped = string.Join("\r", lines);
                box.Text = text[..start] + wrapped + text[(start + length)..];
                box.Select(start, wrapped.Length);
                return;
            }
            box.Text = text[..start] + mark + selected + mark + text[(start + length)..];
            if (length == 0) box.Select(start + mark.Length, 0);
            else box.Select(start + mark.Length, length);
        }

        /// <summary>Ajoute « • » au début de la ligne du curseur (ou de chaque ligne sélectionnée), ou l'enlève s'il y est.</summary>
        private static void Bullet(TextBox box)
        {
            var text = box.Text;
            int start = box.SelectionStart, end = start + box.SelectionLength;
            int lineStart = start == 0 ? 0 : text.LastIndexOf('\r', start - 1) + 1;
            int lineEnd = text.IndexOf('\r', Math.Max(lineStart, end - (end > start ? 1 : 0)));
            if (lineEnd < 0) lineEnd = text.Length;
            var lines = text[lineStart..lineEnd].Split('\r');
            bool remove = lines.All(l => l.StartsWith("• ", StringComparison.Ordinal));
            var changed = string.Join("\r", lines.Select(l => remove ? l[2..] : "• " + l));
            box.Text = text[..lineStart] + changed + text[lineEnd..];
            box.Select(lineStart + changed.Length, 0);
        }

        /// <summary>
        /// Retours à la ligne : la zone de saisie WinUI ne connaît que « \r » (un texte en « \n » n'y montrait que sa première ligne) ;
        /// le serveur garde « \n ».
        /// </summary>
        private static string ToBox(string text) => text.Replace("\r\n", "\r").Replace('\n', '\r');
        private static string FromBox(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

        private static SolidColorBrush Brush(byte r, byte g, byte b) => new(Windows.UI.Color.FromArgb(255, r, g, b));
    }
}
