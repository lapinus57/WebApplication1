using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using ChatServeur.Resumes;
using Microsoft.AspNetCore.Html;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Serveur.Pages;

/// <summary>
/// Essai des quatre présentations du post-it « résumé » (A onglets, B chronologie, C synthèse, D texte avec plan)
/// sur les vrais RSE copiés sur le serveur, sans en choisir une. Lecture seule : rien n'est modifié.
/// </summary>
[Authorize]
public sealed class ResumeApercuModel(ResumeStore store, ResumeBook book) : PageModel
{
    [BindProperty(SupportsGet = true)] public int? Patient { get; set; }
    [BindProperty(SupportsGet = true)] public string Vue { get; set; } = "C";
    /// <summary>A : onglet (G, OD, OG, ODG, Tout).</summary>
    [BindProperty(SupportsGet = true)] public string Onglet { get; set; } = "OG";
    /// <summary>B : yeux affichés (OD, OG, G, ODG) et thème.</summary>
    [BindProperty(SupportsGet = true)] public string[] Yeux { get; set; } = Array.Empty<string>();
    [BindProperty(SupportsGet = true)] public string Theme { get; set; } = "";
    /// <summary>D : recherche surlignée.</summary>
    [BindProperty(SupportsGet = true)] public string Q { get; set; } = "";

    public static readonly string[] Themes = { "OCT", "Tonus", "Chirurgie", "Injection", "Traitement", "Avis", "À savoir" };

    public List<(int Patient, long Characters, int PostIts)> Longest { get; private set; } = new();
    public string Text { get; private set; } = "";
    public int PostItCount { get; private set; }
    /// <summary>Affiche le résumé EyeChat (modifiable) plutôt que les RSE bruts.</summary>
    public bool FromBook { get; private set; }
    public ParsedResume? Resume { get; private set; }

    public void OnGet()
    {
        Vue = Vue is "A" or "B" or "C" or "D" ? Vue : "C";
        var rseColor = store.Settings().RseColor;
        Longest = store.LongestRse(rseColor);
        if (Patient is not int id || id <= 0) return;
        // Résumé tenu par EyeChat s'il existe (entrées modifiées), sinon les RSE de StudioV lus tels quels.
        if (book.Exists(id))
        {
            var entries = book.Entries(id);
            FromBook = true;
            PostItCount = entries.Count;
            Resume = ResumeView.FromEntries(entries.Select(e => e.ToView()));
            Text = string.Join("\n", Resume.Lines);
            return;
        }
        var all = store.For(id);
        var rse = all.Where(p => p.Color == rseColor).ToList();
        var shown = (rse.Count > 0 ? rse : all).OrderBy(p => p.Date ?? DateTime.MinValue).ThenBy(p => p.NumPI).ToList();
        PostItCount = shown.Count;
        Text = string.Join("\n\n", shown.Select(p => p.Text.Trim()));
        Resume = ResumeView.ParseMany(shown.Select(p => p.Text));
    }

    public string Link(string? vue = null, string? onglet = null, string[]? yeux = null, string? theme = null, string? q = null)
    {
        var parts = new List<string> { "Patient=" + Patient, "Vue=" + (vue ?? Vue) };
        if ((vue ?? Vue) == "A") parts.Add("Onglet=" + Uri.EscapeDataString(onglet ?? Onglet));
        if ((vue ?? Vue) == "B")
        {
            parts.AddRange((yeux ?? Yeux).Select(y => "Yeux=" + Uri.EscapeDataString(y)));
            if ((theme ?? Theme).Length > 0) parts.Add("Theme=" + Uri.EscapeDataString(theme ?? Theme));
        }
        if ((vue ?? Vue) == "D" && (q ?? Q).Length > 0) parts.Add("Q=" + Uri.EscapeDataString(q ?? Q));
        return "?" + string.Join("&", parts);
    }

    /// <summary>B : entrées filtrées par œil et thème, dans l'ordre chronologique.</summary>
    public List<ResumeEntry> Timeline()
    {
        if (Resume == null) return new();
        var eyes = Yeux.Length == 0 ? new[] { "OD", "OG", "ODG", "G" } : Yeux;
        return ResumeView.Chronology(Resume).Where(e =>
            eyes.Contains(e.Eye switch { ResumeEye.Right => "OD", ResumeEye.Left => "OG", ResumeEye.Both => "ODG", _ => "G" })
            && (Theme.Length == 0 || e.Is(Theme))).ToList();
    }

    /// <summary>A : entrées de l'onglet choisi, injections regroupées.</summary>
    public List<ResumeItem> TabItems()
    {
        if (Resume == null) return new();
        IEnumerable<ResumeEntry> entries = Onglet switch
        {
            "OD" => Resume.Entries.Where(e => ResumeView.Matches(e, ResumeEye.Right)),
            "OG" => Resume.Entries.Where(e => ResumeView.Matches(e, ResumeEye.Left)),
            "ODG" => Resume.Entries.Where(e => e.Eye == ResumeEye.Both),
            "G" => Resume.Entries.Where(e => e.Eye == ResumeEye.General),
            _ => Resume.Entries,
        };
        return ResumeView.Group(entries);
    }

    public int Count(string onglet) => Resume == null ? 0 : onglet switch
    {
        "OD" => Resume.Entries.Count(e => ResumeView.Matches(e, ResumeEye.Right)),
        "OG" => Resume.Entries.Count(e => ResumeView.Matches(e, ResumeEye.Left)),
        "ODG" => Resume.Entries.Count(e => e.Eye == ResumeEye.Both),
        "G" => Resume.Entries.Count(e => e.Eye == ResumeEye.General),
        _ => Resume.Entries.Count,
    };

    /// <summary>D : nombre de lignes qui contiennent la recherche.</summary>
    public int Hits => Resume == null || Q.Trim().Length < 2 ? 0 : Resume.Lines.Count(l => l.Contains(Q.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>D : une ligne du texte, encodée, avec dates, OD/OG et recherche en couleur.</summary>
    public HtmlString RenderLine(string line)
    {
        var html = HtmlEncoder.Default.Encode(line);
        html = Regex.Replace(html, @"^(\s*)(\d{1,2}[/.\-]\d{1,2}[/.\-]\d{2,4})", "$1<span class=\"d\">$2</span>");
        html = Regex.Replace(html, @"\b(ODG|OD|OG)\b", m => $"<span class=\"{(m.Value == "OD" ? "eye-od" : m.Value == "OG" ? "eye-og" : "eye-odg")} tag\">{m.Value}</span>");
        var q = Q.Trim();
        if (q.Length >= 2)
        {
            var encoded = HtmlEncoder.Default.Encode(q);
            html = Regex.Replace(html, "(?<![<][^>]*)" + Regex.Escape(encoded), m => $"<mark>{m.Value}</mark>", RegexOptions.IgnoreCase);
        }
        return new HtmlString(html);
    }

    public static string EyeClass(ResumeEye eye) => eye switch { ResumeEye.Right => "eye-od", ResumeEye.Left => "eye-og", ResumeEye.Both => "eye-odg", _ => "eye-g" };
}
