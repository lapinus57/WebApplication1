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
    private static readonly Regex EyeHead = new(@"^(ODG|OD|OG)\s*[:=]\s*(.*)$", RegexOptions.Compiled);

    public static List<ResumePart> Parts(string text)
    {
        var parts = new List<ResumePart>();
        ResumePart? current = null;
        foreach (var raw in (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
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

    /// <summary>Texte sans les marques de mise en forme (recherche, copies en texte brut).</summary>
    public static string Plain(string text) =>
        string.Join("\n", (text ?? "").Replace("\r\n", "\n").Split('\n').Select(l => string.Concat(Spans(l).Select(s => s.Text))));

    /// <summary>Texte en HTML (encodé) avec la mise en forme de l'utilisateur, pour les pages du serveur.</summary>
    public static string Html(string text) =>
        string.Join("<br>", (text ?? "").Replace("\r\n", "\n").Split('\n').Select(l => string.Concat(Spans(l).Select(s =>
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
