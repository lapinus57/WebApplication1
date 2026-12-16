using System;
using EyeChat.SmsMail;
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
    /// Widget du post-it : petite fenêtre sans bordure, toujours visible, posée juste au-dessus de la barre des tâches (Windows 10
    /// et 11 : les vrais widgets de la barre des tâches n'existent plus). Il résume le post-it du dossier ouvert ; un clic fait
    /// revenir le post-it complet pour saisir. À droite, une seconde partie ouvre le résumé (RSE) du patient. Ne prend jamais le clavier, n'apparaît ni dans Alt+Tab ni dans la barre des tâches.
    /// </summary>
    public sealed class PostItWidgetWindow : Window
    {
        public const string PlaceLeft = "gauche", PlaceCenter = "centre", PlaceRight = "droite";

        private readonly AppWindow _appWindow;
        private readonly Border _card;
        private readonly TextBlock _title;
        private readonly StackPanel _lines;
        private readonly Border _rseCard;
        private readonly TextBlock _rseText;
        private const int WidthDip = 430, RseWidthDip = 110, GapDip = 6, GripWidthDip = 14;
        private static readonly SolidColorBrush Ink = new(Windows.UI.Color.FromArgb(255, 0x1F, 0x1F, 0x1F));
        private readonly Border _grip;

        /// <summary>Clic sur le widget (post-it du jour) : le post-it de ce patient doit revenir (0 : aucun post-it affiché).</summary>
        public event Action<int>? Clicked;

        /// <summary>Clic sur le post-it d'une ancienne consultation : fenêtre « Anciens post-it » (patient, nom, jour).</summary>
        public event Action<int, string, DateTime>? PastClicked;

        /// <summary>Clic sur la partie « Résumé » : ouvrir le résumé (RSE) de ce patient.</summary>
        public event Action<int, string>? ResumeClicked;

        public PostItWidgetWindow()
        {
            // Couleurs fixes (texte foncé sur fond clair) : avec Windows en mode sombre, le texte devenait blanc sur le jaune.
            _title = new TextBlock { FontWeight = FontWeights.SemiBold, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Ink };
            _lines = new StackPanel { Spacing = 1 };
            var stack = new StackPanel { Spacing = 2 };
            stack.Children.Add(_title);
            stack.Children.Add(_lines);
            _card = new Border
            {
                Padding = new Thickness(10, 6, 10, 6),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xC9, 0xB8, 0x5C)),
                Background = Brush("#FFF8B0"),
                Child = stack,
            };
            ToolTipService.SetToolTip(_card, "Cliquer pour ouvrir le post-it");
            _card.Tapped += (_, _) => Card_Tapped();

            _rseText = new TextBlock { Text = "Résumé\nRSE", FontWeight = FontWeights.SemiBold, FontSize = 13, TextAlignment = TextAlignment.Center, Foreground = Ink,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            _rseCard = new Border
            {
                Padding = new Thickness(6),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x6F, 0xB0, 0x68)),
                Background = Brush("#C8FFC0"), // couleur des RSE dans StudioV
                Child = _rseText,
            };
            ToolTipService.SetToolTip(_rseCard, "Cliquer pour ouvrir le résumé (RSE) du patient");
            _rseCard.Tapped += (_, _) =>
            {
                var patient = _patient > 0 ? _patient : _last?.PatientId ?? 0;
                if (patient > 0) ResumeClicked?.Invoke(patient, _last?.PatientId == patient ? _title.Text : "");
            };

            // Poignée à gauche : glisser le widget ailleurs (par exemple pour ne pas cacher les post-it de StudioV). La place est retenue.
            _grip = new Border
            {
                Background = Brush("#E2D68A"),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xC9, 0xB8, 0x5C)),
                Child = new TextBlock { Text = "⋮", FontSize = 16, Foreground = Ink, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            };
            ToolTipService.SetToolTip(_grip, "Glisser pour déplacer le widget");
            _grip.PointerPressed += Grip_PointerPressed;
            _grip.PointerMoved += Grip_PointerMoved;
            _grip.PointerReleased += Grip_PointerReleased;
            _grip.PointerCaptureLost += (_, _) => EndDrag();

            var grid = new Grid { ColumnSpacing = GapDip, RequestedTheme = ElementTheme.Light, Background = Brush("#F3F3F3") }; // fond clair entre les cases (noir en mode sombre)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(GripWidthDip) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(RseWidthDip) });
            Grid.SetColumn(_card, 1);
            Grid.SetColumn(_rseCard, 2);
            grid.Children.Add(_grip);
            grid.Children.Add(_card);
            grid.Children.Add(_rseCard);
            Content = grid;
            Title = "Post-it EyeChat";

            var id = Win32Interop.GetWindowIdFromWindow(WindowNative.GetWindowHandle(this));
            _appWindow = AppWindow.GetFromWindowId(id);
            _appWindow.IsShownInSwitchers = false;
            if (_appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsResizable = false;
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;
                presenter.IsAlwaysOnTop = true;
            }
            // Fermé seulement avec EyeChat (voir CloseForExit) : Alt+F4 sur le widget le cache.
            _appWindow.Closing += (_, args) => { if (!_exiting) { args.Cancel = true; _appWindow.Hide(); } };
            Update(null);
        }

        private bool _exiting;
        private DayPostIt? _last;
        private DateTime? _lastPastDay;
        private int _patient;

        /// <summary>Dossier ouvert dans StudioV (0 : aucun), même sans post-it : la partie « Résumé » l'ouvre.</summary>
        public void SetPatient(int patient)
        {
            var changed = patient != _patient;
            _patient = patient;
            // Autre dossier ouvert : le post-it du précédent ne reste pas affiché en attendant celui-ci.
            if (changed && patient > 0 && _last?.PatientId != patient) { Update(null, null); return; }
            ShowRseActive(patient > 0 || _last is { PatientId: > 0 });
        }

        /// <summary>
        /// Post-it d'une ancienne consultation : affiché en entier au-dessus du widget, en lecture (la fenêtre du post-it ne sert
        /// qu'au jour même ; avant, le clic ramenait le post-it du jour d'un autre patient). Sinon : le post-it du jour de ce patient.
        /// </summary>
        private void Card_Tapped()
        {
            if (_lastPastDay is DateTime day)
            {
                // Ancienne consultation : les anciens post-it du patient, ouverts sur ce jour-là (même s'il n'y en a pas eu).
                var patient = _last?.PatientId is > 0 ? _last.PatientId : _patient;
                if (patient > 0) PastClicked?.Invoke(patient, _last != null ? _title.Text.Replace("📝 ", "").Split(" · ")[0] : "", day);
                return;
            }
            Clicked?.Invoke(_last?.PatientId ?? 0);
        }

        /// <summary>Réglage changé (place) : même contenu, replacé.</summary>
        public void Refresh() => Update(_last, _lastPastDay);

        public void CloseForExit()
        {
            _exiting = true;
            try { Close(); } catch (Exception ex) { Helpers.Logger.Log("[Widget] Fermeture : " + ex.GetType().Name); }
        }

        /// <summary>Affiche le résumé du post-it (null : aucun dossier ouvert) et replace le widget au-dessus de la barre des tâches.</summary>
        public void Update(DayPostIt? note) => Update(note, null);

        /// <summary>Ancienne consultation ouverte : post-it de ce jour-là (null : il n'y en a pas eu).</summary>
        public void ShowPast(DayPostIt? note, DateTime day) => Update(note, day.Date);

        private void Update(DayPostIt? note, DateTime? pastDay)
        {
            _last = note;
            _lastPastDay = pastDay;
            var content = DayPostItWidget.Build(note, pastDay);
            // Dossier ouvert sans post-it aujourd'hui : on le dit (et non « aucun dossier ouvert »).
            if (note == null && pastDay == null && _patient > 0) content = content with { Title = "Post-it : aucun aujourd'hui pour ce dossier" };
            _title.Text = content.Title;
            _title.FontStyle = content.HasNote ? Windows.UI.Text.FontStyle.Normal : Windows.UI.Text.FontStyle.Italic;
            _lines.Children.Clear();
            foreach (var line in content.Lines)
                _lines.Children.Add(new TextBlock { Text = line, FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Ink });
            _card.Background = Brush(content.HasNote && !string.IsNullOrWhiteSpace(note!.Color) ? note.Color : "#FFF8B0");
            // Résumé : seulement quand un dossier est ouvert.
            ShowRseActive(_patient > 0 || note is { PatientId: > 0 });
            Place(18 + 17 + content.Lines.Count * 17 + 4);
            if (!_appWindow.IsVisible) _appWindow.Show(false); // sans prendre le clavier
        }

        /// <summary>
        /// « Résumé » utilisable (dossier ouvert) : vert des RSE ; sinon gris clair, texte gris. Pas de transparence :
        /// le fond d'écran passait au travers et rendait la case illisible.
        /// </summary>
        private void ShowRseActive(bool active)
        {
            _rseCard.Opacity = 1;
            _rseCard.Background = Brush(active ? "#C8FFC0" : "#EEEEEE");
            _rseCard.BorderBrush = Brush(active ? "#6FB068" : "#C8C8C8");
            _rseText.Foreground = active ? Ink : Brush("#6B6B6B");
        }

        // ---- Déplacement par la poignée ----
        private bool _dragging;
        private Windows.Graphics.PointInt32 _dragStartCursor, _dragStartWindow;

        private void Grip_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (!GetCursorPos(out var p)) return;
            _dragging = _grip.CapturePointer(e.Pointer);
            _dragStartCursor = new Windows.Graphics.PointInt32(p.X, p.Y);
            _dragStartWindow = _appWindow.Position;
            e.Handled = true;
        }

        private void Grip_PointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (!_dragging || !GetCursorPos(out var p)) return;
            _appWindow.Move(new Windows.Graphics.PointInt32(_dragStartWindow.X + p.X - _dragStartCursor.X, _dragStartWindow.Y + p.Y - _dragStartCursor.Y));
            e.Handled = true;
        }

        private void Grip_PointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            _grip.ReleasePointerCapture(e.Pointer);
            EndDrag();
            e.Handled = true;
        }

        private void EndDrag()
        {
            if (!_dragging) return;
            _dragging = false;
            try
            {
                var pos = _appWindow.Position;
                var size = _appWindow.Size;
                // Bord bas retenu : quand le post-it a plus de lignes, le widget grandit vers le haut.
                Helpers.MachineConfig.Update(c => { c.PostItWidgetX = pos.X; c.PostItWidgetBottom = pos.Y + size.Height; });
                Place(_heightDip);
            }
            catch (Exception ex) { Helpers.Logger.Log("[Widget] Déplacement : " + ex.GetType().Name); }
        }

        private int _heightDip = 60;

        /// <summary>Juste au-dessus de la barre des tâches (zone de travail de l'écran principal), à gauche, au centre ou à droite.</summary>
        private void Place(int heightDip)
        {
            _heightDip = heightDip;
            if (_dragging) return;
            try
            {
                var scale = GetDpiForWindow(WindowNative.GetWindowHandle(this)) / 96.0;
                if (scale <= 0) scale = 1;
                var width = (int)Math.Round((GripWidthDip + GapDip + WidthDip + GapDip + RseWidthDip) * scale);
                var height = (int)Math.Round(heightDip * scale);
                var margin = (int)Math.Round(8 * scale);
                var config = Helpers.MachineConfig.Load();
                if (config.PostItWidgetX is int savedX && config.PostItWidgetBottom is int savedBottom)
                {
                    // Place choisie en glissant : gardée, mais ramenée dans l'écran (écran débranché, résolution changée…).
                    var screen = DisplayArea.GetFromPoint(new Windows.Graphics.PointInt32(savedX + width / 2, savedBottom - height / 2), DisplayAreaFallback.Primary).WorkArea;
                    var sx = Math.Clamp(savedX, screen.X, Math.Max(screen.X, screen.X + screen.Width - width));
                    var sy = Math.Clamp(savedBottom - height, screen.Y, Math.Max(screen.Y, screen.Y + screen.Height - height));
                    _appWindow.MoveAndResize(new Windows.Graphics.RectInt32(sx, sy, width, height));
                    return;
                }
                var area = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary).WorkArea;
                var x = config.PostItWidgetPlace switch
                {
                    PlaceLeft => area.X + margin,
                    PlaceCenter => area.X + (area.Width - width) / 2,
                    _ => area.X + area.Width - width - margin,
                };
                _appWindow.MoveAndResize(new Windows.Graphics.RectInt32(x, area.Y + area.Height - height - margin, width, height));
            }
            catch (Exception ex) { Helpers.Logger.Log("[Widget] Placement : " + ex.GetType().Name); }
        }

        private static SolidColorBrush Brush(string hex)
        {
            try
            {
                var h = hex.TrimStart('#');
                if (h.Length == 6) h = "FF" + h;
                var v = Convert.ToUInt32(h, 16);
                return new SolidColorBrush(Windows.UI.Color.FromArgb((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v));
            }
            catch (FormatException) { return new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xFF, 0xF8, 0xB0)); }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool GetCursorPos(out POINT point);
    }
}
