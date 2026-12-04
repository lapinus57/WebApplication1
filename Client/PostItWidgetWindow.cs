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
    /// revenir le post-it complet pour saisir. Ne prend jamais le clavier, n'apparaît ni dans Alt+Tab ni dans la barre des tâches.
    /// </summary>
    public sealed class PostItWidgetWindow : Window
    {
        public const string PlaceLeft = "gauche", PlaceCenter = "centre", PlaceRight = "droite";

        private readonly AppWindow _appWindow;
        private readonly Border _card;
        private readonly TextBlock _title;
        private readonly StackPanel _lines;
        private const int WidthDip = 430;

        /// <summary>Clic sur le widget : le post-it complet doit revenir.</summary>
        public event Action? Clicked;

        public PostItWidgetWindow()
        {
            _title = new TextBlock { FontWeight = FontWeights.SemiBold, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis };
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
            _card.Tapped += (_, _) => Clicked?.Invoke();
            Content = _card;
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

        /// <summary>Réglage changé (place) : même contenu, replacé.</summary>
        public void Refresh() => Update(_last);

        public void CloseForExit()
        {
            _exiting = true;
            try { Close(); } catch (Exception ex) { Helpers.Logger.Log("[Widget] Fermeture : " + ex.GetType().Name); }
        }

        /// <summary>Affiche le résumé du post-it (null : aucun dossier ouvert) et replace le widget au-dessus de la barre des tâches.</summary>
        public void Update(DayPostIt? note)
        {
            _last = note;
            var content = DayPostItWidget.Build(note);
            _title.Text = content.Title;
            _title.Opacity = content.HasNote ? 1 : 0.75;
            _lines.Children.Clear();
            foreach (var line in content.Lines)
                _lines.Children.Add(new TextBlock { Text = line, FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis });
            _card.Background = Brush(content.HasNote && !string.IsNullOrWhiteSpace(note!.Color) ? note.Color : "#FFF8B0");
            Place(18 + 17 + content.Lines.Count * 17 + 4);
            if (!_appWindow.IsVisible) _appWindow.Show(false); // sans prendre le clavier
        }

        /// <summary>Juste au-dessus de la barre des tâches (zone de travail de l'écran principal), à gauche, au centre ou à droite.</summary>
        private void Place(int heightDip)
        {
            try
            {
                var scale = GetDpiForWindow(WindowNative.GetWindowHandle(this)) / 96.0;
                if (scale <= 0) scale = 1;
                var width = (int)Math.Round(WidthDip * scale);
                var height = (int)Math.Round(heightDip * scale);
                var area = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary).WorkArea;
                var margin = (int)Math.Round(8 * scale);
                var x = Helpers.MachineConfig.Load().PostItWidgetPlace switch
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
    }
}
