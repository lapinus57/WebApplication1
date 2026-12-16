using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using EyeChat.SmsMail;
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
    /// Anciens post-it (cotations) d'un patient, en lecture : la liste des jours où il avait un post-it et, pour le jour choisi,
    /// toutes les lignes de la famille en entier (cotation, délai, ordonnance, commentaire) et la note. Rien n'est modifiable :
    /// la fenêtre du post-it ne sert qu'au jour même.
    /// </summary>
    public sealed class PastPostItWindow : Window
    {
        private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");
        private readonly TextBlock _title = new() { FontSize = 16, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap };
        private readonly ListView _days = new() { SelectionMode = ListViewSelectionMode.Single, Width = 170 };
        private readonly StackPanel _content = new() { Spacing = 8 };
        private readonly Border _card = new() { Padding = new Thickness(14), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1) };
        private readonly TextBlock _status = new() { FontSize = 11, Opacity = 0.75, TextWrapping = TextWrapping.Wrap };
        private int _patientId;
        private string _label = "";
        private bool _filling;

        public int PatientId => _patientId;

        public PastPostItWindow()
        {
            Title = "Anciens post-it";
            _card.BorderBrush = Brush("#C9B85C");
            _card.Child = new ScrollViewer { Content = _content };
            var daysHeader = new TextBlock { Text = "Jours", FontWeight = FontWeights.SemiBold };
            var left = new Grid { RowSpacing = 6 };
            left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            left.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            left.Children.Add(daysHeader);
            Grid.SetRow(_days, 1);
            left.Children.Add(_days);
            _days.SelectionChanged += async (_, _) => { if (!_filling && _days.SelectedItem is ListViewItem { Tag: DateTime day }) await ShowDayAsync(day); };

            var body = new Grid { ColumnSpacing = 14 };
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            body.Children.Add(left);
            Grid.SetColumn(_card, 1);
            body.Children.Add(_card);

            var root = new Grid { Padding = new Thickness(16), RowSpacing = 10, Background = Brush("#FFFDF2"), RequestedTheme = ElementTheme.Light };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.Children.Add(_title);
            Grid.SetRow(body, 1);
            root.Children.Add(body);
            Grid.SetRow(_status, 2);
            root.Children.Add(_status);
            Content = root;
            AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(WindowNative.GetWindowHandle(this))).Resize(new Windows.Graphics.SizeInt32(760, 560));
        }

        private static HubConnection Server() => App.ChatService.GetSmsMailHistoryConnection();

        /// <summary>Ouvre les anciens post-it du patient, sur <paramref name="day"/> s'il est donné, sinon le plus récent.</summary>
        public async Task LoadAsync(int patientId, string label, DateTime? day = null)
        {
            _patientId = patientId;
            _label = label ?? "";
            _title.Text = "Anciens post-it" + (_label.Length > 0 ? " · " + _label : "");
            _status.Text = "Lecture sur le serveur…";
            Activate();
            List<DateTime> days;
            try { days = await Server().InvokeAsync<List<DateTime>>("DayPostItPastDays", patientId); }
            catch (Exception ex) { _status.Text = "Anciens post-it indisponibles : " + ex.Message; return; }
            if (patientId != _patientId) return; // autre patient demandé entre-temps
            if (day is DateTime wanted && !days.Contains(wanted.Date)) days.Insert(0, wanted.Date); // jour de la consultation ouverte, même sans post-it
            _filling = true;
            _days.Items.Clear();
            foreach (var d in days.Distinct().OrderByDescending(d => d))
                _days.Items.Add(new ListViewItem { Content = d.ToString("ddd dd/MM/yyyy", Fr), Tag = d });
            var select = _days.Items.Cast<ListViewItem>().FirstOrDefault(i => day.HasValue && (DateTime)i.Tag == day.Value.Date) ?? _days.Items.Cast<ListViewItem>().FirstOrDefault();
            _days.SelectedItem = select;
            _filling = false;
            if (select?.Tag is DateTime first) await ShowDayAsync(first);
            else { _content.Children.Clear(); _card.Background = Brush("#FFF8B0"); _status.Text = "Aucun ancien post-it pour ce patient."; }
        }

        private async Task ShowDayAsync(DateTime day)
        {
            var patient = _patientId;
            _status.Text = "Lecture du " + day.ToString("dd/MM/yyyy", Fr) + "…";
            DayPostIt? note;
            try { note = await Server().InvokeAsync<DayPostIt?>("DayPostItGetDay", patient, day.Date); }
            catch (Exception ex) { _status.Text = "Post-it indisponible : " + ex.Message; return; }
            if (patient != _patientId) return;
            _content.Children.Clear();
            _content.Children.Add(new TextBlock { Text = "Post-it du " + day.ToString("dddd d MMMM yyyy", Fr), FontSize = 15, FontWeight = FontWeights.SemiBold });
            _card.Background = Brush(note != null && !string.IsNullOrWhiteSpace(note.Color) ? note.Color : "#FFF8B0");
            if (note == null)
            {
                _content.Children.Add(new TextBlock { Text = "Pas de post-it ce jour-là.", FontStyle = Windows.UI.Text.FontStyle.Italic });
                _status.Text = "";
                return;
            }
            // Le patient d'abord, puis les autres membres de la famille dans leur ordre.
            var order = note.Members.Select((m, i) => (m.PatientId, i)).ToDictionary(x => x.PatientId, x => x.i);
            foreach (var line in note.Lines.Where(l => !l.IsEmpty)
                         .OrderBy(l => l.PatientId == patient ? -1 : order.TryGetValue(l.PatientId, out var i) ? i : int.MaxValue))
            {
                var block = new StackPanel { Spacing = 1 };
                var name = line.Name.Trim().Length > 0 ? line.Name.Trim() : note.Members.FirstOrDefault(m => m.PatientId == line.PatientId)?.Name ?? "";
                block.Children.Add(new TextBlock { Text = name, FontWeight = FontWeights.SemiBold, IsTextSelectionEnabled = true });
                var detail = string.Join("   ", new[] { line.Cotation.Trim(), DelayText(line), line.Ordo.Trim() }.Where(p => p.Length > 0));
                if (detail.Length > 0) block.Children.Add(new TextBlock { Text = detail, FontSize = 15, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap });
                if (line.Comment.Trim().Length > 0)
                    block.Children.Add(new TextBlock { Text = line.Comment.Trim(), FontStyle = Windows.UI.Text.FontStyle.Italic, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap });
                var by = line.UpdatedBy.Trim().Length > 0 ? $"écrit par {line.UpdatedBy}" + (line.UpdatedAt is DateTime at ? $" à {at:HH:mm}" : "") : "";
                if (by.Length > 0) block.Children.Add(new TextBlock { Text = by, FontSize = 11, Opacity = 0.6 });
                _content.Children.Add(block);
            }
            if (note.Text.Trim().Length > 0)
            {
                _content.Children.Add(new TextBlock { Text = "Note pour la famille", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 0) });
                _content.Children.Add(new TextBlock { Text = note.Text.Trim(), IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap });
            }
            if (_content.Children.Count == 1) _content.Children.Add(new TextBlock { Text = "Post-it vide.", FontStyle = Windows.UI.Text.FontStyle.Italic });
            _status.Text = note.UpdatedAt.HasValue ? $"Dernière modification par {note.UpdatedBy} le {note.UpdatedAt.Value:dd/MM à HH:mm}. Lecture seule." : "Lecture seule.";
        }

        private static string DelayText(DayPostItLine line)
        {
            var delay = line.Delay.Trim();
            if (delay.EndsWith("ok", StringComparison.OrdinalIgnoreCase)) delay = delay[..^2].Trim();
            return delay.Length == 0 ? "" : delay + (line.Fixed && DayPostItLine.CanBeFixed(delay) ? " ok" : "");
        }

        private static SolidColorBrush Brush(string hex)
        {
            hex = hex.TrimStart('#');
            if (hex.Length != 6 || !uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v)) v = 0xFFF8B0;
            return new SolidColorBrush(Windows.UI.Color.FromArgb(255, (byte)(v >> 16), (byte)(v >> 8), (byte)v));
        }
    }
}
