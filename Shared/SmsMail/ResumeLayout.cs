using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace EyeChat.SmsMail;

/// <summary>Un morceau de texte du résumé et sa mise en forme (choisie par l'utilisateur, jamais automatique).</summary>
public sealed record ResumeSpan(string Text, bool Bold, bool Italic, bool Underline);

/// <summary>Une partie d'une ligne du résumé : un œil (« OD », « OG », « ODG » ou vide), son titre et ses lignes.</summary>
public sealed record ResumePart(string Eye, string Title, List<string> Lines);

/// <summary>
/// Découpe le texte d'une ligne du résumé pour l'afficher lisiblement : une partie par œil (« OD : … », « OG : … »), retraits
/// et « / » de début de ligne retirés. Le texte est uniforme : seule la mise en forme posée par l'utilisateur
/// (**gras**, *italique*, __souligné__) est appliquée. Le texte enregistré n'est pas modifié.
/// </summary>
public static class ResumeLayout
{
    private static readonly Regex EyeHead = new(@"^(?:•\s*)?(ODG|OD|OG)\s*[:=]\s*(.*)$", RegexOptions.Compiled);

    private static readonly Regex TitleWithEye = new(@"^(?<title>(?:(?!\b(?:FODG|FOD|FOG|TOD|TOG|ODG|OD|OG)\b)[^:•=>/\n]){1,30}?)(?<![-\s])\s+(?<eye>FODG|FOD|FOG|TOD|TOG|ODG|OD|OG)\s*:\s*(?<rest>.*)$", RegexOptions.Compiled);
    private static readonly Regex EyeLine = new(@"^(?<eye>FODG|FOD|FOG|TOD|TOG|ODG|OD|OG)\s*:\s*(?<rest>.*)$", RegexOptions.Compiled);

    /// <summary>
    /// Liste par œil : « OCT FOD : … » devient « OCT : » puis « • FOD : … », et chaque ligne « FOG : », « TOD : », « OG : »…
    /// prend une puce (FOD, FOG, FODG, TOD, TOG, OD, OG, ODG). Sur les postes, « • OD : » s'affiche avec l'étiquette de couleur.
    /// Les lignes suivantes (suite du texte, « => … ») ne changent pas. Sans effet sur un texte déjà mis en liste.
    /// Affichage seulement : le texte enregistré n'est pas modifié.
    /// </summary>
    public static string EyeBullets(string text)
    {
        var lines = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var result = new List<string>(lines.Length + 2);
        foreach (var line in lines)
        {
            var t = line.Trim();
            var head = TitleWithEye.Match(t);
            if (head.Success)
            {
                result.Add(head.Groups["title"].Value.Trim() + " :");
                result.Add($"• {head.Groups["eye"].Value} : {head.Groups["rest"].Value}".TrimEnd());
                continue;
            }
            var eye = EyeLine.Match(t);
            result.Add(eye.Success ? $"• {eye.Groups["eye"].Value} : {eye.Groups["rest"].Value}".TrimEnd() : line);
        }
        return string.Join("\n", result);
    }

    public static List<ResumePart> Parts(string text)
    {
        var parts = new List<ResumePart>();
        ResumePart? current = null;
        foreach (var raw in EyeBullets(text).Split('\n'))
        {
            var line = Clean(raw);
            if (line.Length == 0) continue;
            var head = EyeHead.Match(line);
            if (head.Success)
            {
                current = new ResumePart(head.Groups[1].Value, head.Groups[2].Value.Trim(), new());
                parts.Add(current);
                continue;
            }
            if (current == null) { current = new ResumePart("", "", new()); parts.Add(current); }
            current.Lines.Add(line);
        }
        return parts;
    }

    /// <summary>
    /// Découpe une ligne selon les marques de mise en forme : « ** » gras, « __ » souligné, « * » italique.
    /// Une marque sans sa marque de fin sur la même ligne reste du texte (« 3 * 2 », « * » de StudioV).
    /// </summary>
    public static List<ResumeSpan> Spans(string line)
    {
        var spans = new List<ResumeSpan>();
        var text = line ?? "";
        var buffer = new System.Text.StringBuilder();
        bool bold = false, italic = false, underline = false;
        void Flush()
        {
            if (buffer.Length == 0) return;
            spans.Add(new ResumeSpan(buffer.ToString(), bold, italic, underline));
            buffer.Clear();
        }
        for (int i = 0; i < text.Length;)
        {
            string? mark = text.AsSpan(i).StartsWith("**") ? "**" : text.AsSpan(i).StartsWith("__") ? "__" : text[i] == '*' ? "*" : null;
            bool on = mark switch { "**" => bold, "__" => underline, "*" => italic, _ => false };
            // Ouverture seulement si la marque de fin suit (avec du texte entre les deux) ; fermeture toujours.
            if (mark != null && (on || Closes(text, i + mark.Length, mark)))
            {
                Flush();
                switch (mark) { case "**": bold = !bold; break; case "__": underline = !underline; break; default: italic = !italic; break; }
                i += mark.Length;
                continue;
            }
            buffer.Append(text[i]);
            i++;
        }
        Flush();
        return spans;
    }

    private static bool Closes(string text, int from, string mark)
    {
        if (from >= text.Length || char.IsWhiteSpace(text[from])) return false;
        for (int j = from + 1; j < text.Length; j++)
        {
            if (mark == "*" && text.AsSpan(j).StartsWith("**")) { j++; continue; }
            if (text.AsSpan(j).StartsWith(mark)) return !char.IsWhiteSpace(text[j - 1]);
        }
        return false;
    }

    /// <summary>
    /// Inverse de <see cref="Spans"/> : texte mis en forme dans la zone de saisie (morceaux gras, italiques, soulignés,
    /// retours à la ligne compris) remis en texte avec marques, tel qu'il est enregistré.
    /// </summary>
    public static string Marked(IEnumerable<ResumeSpan> spans)
    {
        var lines = new List<List<ResumeSpan>> { new() };
        foreach (var span in spans)
        {
            var pieces = (span.Text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            for (int k = 0; k < pieces.Length; k++)
            {
                if (k > 0) lines.Add(new());
                if (pieces[k].Length == 0) continue;
                var line = lines[^1];
                // Morceaux voisins de même forme réunis (« **ab** » et non « **a****b** »).
                if (line.Count > 0 && line[^1] is var last && last.Bold == span.Bold && last.Italic == span.Italic && last.Underline == span.Underline)
                    line[^1] = last with { Text = last.Text + pieces[k] };
                else line.Add(span with { Text = pieces[k] });
            }
        }
        return string.Join("\n", lines.Select(line => string.Concat(line.Select(MarkSpan))));
    }

    private static string MarkSpan(ResumeSpan span)
    {
        var core = span.Text.Trim();
        if (core.Length == 0 || !(span.Bold || span.Italic || span.Underline)) return span.Text;
        int lead = span.Text.Length - span.Text.TrimStart().Length;
        var open = (span.Bold ? "**" : "") + (span.Italic ? "*" : "") + (span.Underline ? "__" : "");
        var close = (span.Underline ? "__" : "") + (span.Italic ? "*" : "") + (span.Bold ? "**" : "");
        return span.Text[..lead] + open + core + close + span.Text[(lead + core.Length)..];
    }

    /// <summary>Texte sans les marques de mise en forme (recherche, copies en texte brut).</summary>
    public static string Plain(string text) =>
        string.Join("\n", (text ?? "").Replace("\r\n", "\n").Split('\n').Select(l => string.Concat(Spans(l).Select(s => s.Text))));

    /// <summary>Texte en HTML (encodé) avec la mise en forme de l'utilisateur, pour les pages du serveur.</summary>
    public static string Html(string text) =>
        string.Join("<br>", EyeBullets(text).Split('\n').Select(l => string.Concat(Spans(l).Select(s =>
        {
            var h = System.Net.WebUtility.HtmlEncode(s.Text);
            if (s.Underline) h = $"<u>{h}</u>";
            if (s.Italic) h = $"<i>{h}</i>";
            if (s.Bold) h = $"<b>{h}</b>";
            return h;
        }))));

    /// <summary>Retraits, espaces multiples et « / » de début de ligne (séparateurs de StudioV) retirés.</summary>
    public static string Clean(string line)
    {
        var t = Regex.Replace(line, @"[ \t ]+", " ").Trim();
        while (t.StartsWith("/", StringComparison.Ordinal)) t = t[1..].TrimStart();
        return t;
    }
}
