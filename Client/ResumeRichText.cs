using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Client.Helpers;
using EyeChat.SmsMail;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Client
{
    /// <summary>
    /// Zone de saisie du résumé en texte enrichi : le gras, l'italique et le souligné s'y voient directement (pas de « ** »).
    /// Le texte est enregistré avec des marques (**gras**, *italique*, __souligné__) : le serveur, sa page et la recherche
    /// gardent un texte simple. Mise en forme par les boutons seulement (raccourcis clavier désactivés), collage en texte brut.
    /// </summary>
    internal static class ResumeRichText
    {
        public static RichEditBox Create(string marked)
        {
            var box = new RichEditBox
            {
                AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontSize = 13,
                DisabledFormattingAccelerators = DisabledFormattingAccelerators.All,
                ClipboardCopyFormat = RichEditClipboardFormat.PlainText,
            };
            ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
            // Collage : texte seul (pas les polices ni couleurs d'un autre logiciel).
            box.Paste += async (_, e) =>
            {
                e.Handled = true;
                try
                {
                    var content = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
                    if (!content.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text)) return;
                    var text = (await content.GetTextAsync()).Replace("\r\n", "\r").Replace('\n', '\r');
                    var selection = box.Document.Selection;
                    selection.SetText(TextSetOptions.None, text);
                    selection.CharacterFormat.Bold = FormatEffect.Off;
                    selection.CharacterFormat.Italic = FormatEffect.Off;
                    selection.CharacterFormat.Underline = UnderlineType.None;
                    selection.Collapse(false);
                }
                catch (Exception ex) { Logger.LogException("[Résumé] Collage", ex); }
            };
            SetMarked(box, marked);
            return box;
        }

        /// <summary>Affiche un texte enregistré (avec marques) mis en forme, sans les marques.</summary>
        public static void SetMarked(RichEditBox box, string marked)
        {
            var plain = new StringBuilder();
            var formats = new List<(int Start, ResumeSpan Span)>();
            var lines = (marked ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (i > 0) plain.Append('\r');
                foreach (var span in ResumeLayout.Spans(lines[i]))
                {
                    if (span.Bold || span.Italic || span.Underline) formats.Add((plain.Length, span));
                    plain.Append(span.Text);
                }
            }
            var doc = box.Document;
            doc.SetText(TextSetOptions.None, plain.ToString());
            var all = doc.GetRange(0, TextConstants.MaxUnitCount);
            all.CharacterFormat.Bold = FormatEffect.Off;
            all.CharacterFormat.Italic = FormatEffect.Off;
            all.CharacterFormat.Underline = UnderlineType.None;
            foreach (var (start, span) in formats)
            {
                var range = doc.GetRange(start, start + span.Text.Length);
                if (span.Bold) range.CharacterFormat.Bold = FormatEffect.On;
                if (span.Italic) range.CharacterFormat.Italic = FormatEffect.On;
                if (span.Underline) range.CharacterFormat.Underline = UnderlineType.Single;
            }
            doc.Selection.SetRange(plain.Length, plain.Length);
        }

        /// <summary>Texte de la zone (retours à la ligne « \r »), sans le dernier retour que la zone ajoute toujours.</summary>
        public static string Plain(RichEditBox box)
        {
            box.Document.GetText(TextGetOptions.None, out var text);
            return text.EndsWith('\r') ? text[..^1] : text;
        }

        /// <summary>Texte de la zone avec marques, prêt à enregistrer (« \n » entre les lignes).</summary>
        public static string GetMarked(RichEditBox box)
        {
            var text = Plain(box);
            var doc = box.Document;
            var spans = new List<ResumeSpan>();
            int pos = 0;
            while (pos < text.Length)
            {
                var format = doc.GetRange(pos, pos + 1).CharacterFormat;
                bool bold = format.Bold == FormatEffect.On, italic = format.Italic == FormatEffect.On, underline = format.Underline != UnderlineType.None;
                // Suite de caractères de même forme : un seul morceau.
                int end = pos + 1;
                var run = doc.GetRange(pos, pos + 1);
                run.Expand(TextRangeUnit.CharacterFormat);
                if (run.EndPosition > end) end = Math.Min(run.EndPosition, text.Length);
                spans.Add(new ResumeSpan(text[pos..end], bold, italic, underline));
                pos = end;
            }
            return ResumeLayout.Marked(spans);
        }

        /// <summary>Barre G / I / S / • au-dessus de la zone : met en forme la sélection (second clic : retire).</summary>
        public static UIElement Toolbar(RichEditBox box)
        {
            var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            Button Make(string label, string tip, Action<ITextCharacterFormat> apply, Windows.UI.Text.FontWeight? weight = null,
                Windows.UI.Text.FontStyle style = Windows.UI.Text.FontStyle.Normal, bool underline = false)
            {
                var content = new TextBlock { Text = label, FontWeight = weight ?? FontWeights.Normal, FontStyle = style };
                if (underline) content.TextDecorations = Windows.UI.Text.TextDecorations.Underline;
                // Le bouton ne prend pas le focus : la sélection reste dans la zone de saisie.
                var b = new Button { Content = content, Padding = new Thickness(9, 2, 9, 3), MinWidth = 34, AllowFocusOnInteraction = false };
                ToolTipService.SetToolTip(b, tip);
                b.Click += (_, _) => apply(box.Document.Selection.CharacterFormat);
                return b;
            }
            bar.Children.Add(Make("G", "Gras", f => f.Bold = f.Bold == FormatEffect.On ? FormatEffect.Off : FormatEffect.On, FontWeights.Bold));
            bar.Children.Add(Make("I", "Italique", f => f.Italic = f.Italic == FormatEffect.On ? FormatEffect.Off : FormatEffect.On, style: Windows.UI.Text.FontStyle.Italic));
            bar.Children.Add(Make("S", "Souligné", f => f.Underline = f.Underline == UnderlineType.Single ? UnderlineType.None : UnderlineType.Single, underline: true));
            var bullet = new Button { Content = "•", Padding = new Thickness(9, 2, 9, 3), MinWidth = 34, AllowFocusOnInteraction = false };
            ToolTipService.SetToolTip(bullet, "Puce en début de ligne");
            bullet.Click += (_, _) => Bullet(box);
            bar.Children.Add(bullet);
            bar.Children.Add(new TextBlock
            {
                Text = "Sélectionnez le texte puis cliquez.", FontSize = 10.5, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0),
            });
            return bar;
        }

        /// <summary>Ajoute « • » au début de la ligne du curseur (ou de chaque ligne sélectionnée), ou l'enlève s'il y est.</summary>
        private static void Bullet(RichEditBox box)
        {
            var text = Plain(box);
            var selection = box.Document.Selection;
            int start = Math.Min(selection.StartPosition, text.Length), end = Math.Min(selection.EndPosition, text.Length);
            var starts = new List<int> { start == 0 ? 0 : text.LastIndexOf('\r', start - 1) + 1 };
            for (int i = starts[0]; i < end; i++) if (text[i] == '\r' && i + 1 < end) starts.Add(i + 1);
            bool remove = starts.All(s => text.AsSpan(s).StartsWith("• "));
            // De la dernière ligne à la première : les positions des précédentes ne bougent pas.
            foreach (var s in Enumerable.Reverse(starts))
            {
                var range = box.Document.GetRange(s, remove ? s + 2 : s);
                range.SetText(TextSetOptions.None, remove ? "" : "• ");
                if (!remove) { range.CharacterFormat.Bold = FormatEffect.Off; range.CharacterFormat.Italic = FormatEffect.Off; range.CharacterFormat.Underline = UnderlineType.None; }
            }
        }
    }
}
