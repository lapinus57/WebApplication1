using ChatServeur.Resumes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Serveur.Pages;

/// <summary>
/// Tri des post-it restés dans le fichier copie (ceux qui ne sont pas des RSE) : regroupés par texte semblable, chaque groupe
/// est jugé utile (copié sur le serveur) ou inutile (seul son NumPI est retenu). Ils sont ensuite retirés du fichier copie si
/// c'est réglé sur la page Résumés ; la base de StudioV n'est jamais modifiée.
/// </summary>
[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class TriPostItModel(ResumeStore store, IResumeSource source, ILogger<TriPostItModel> logger) : PageModel
{
    public const int PageSize = 50;

    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    [BindProperty(SupportsGet = true)] public int? Color { get; set; }
    [BindProperty(SupportsGet = true)] public TriageGrouping Grouping { get; set; } = TriageGrouping.Sorte;
    [BindProperty(SupportsGet = true, Name = "p")] public int PageNumber { get; set; } = 1;
    [BindProperty] public List<string> Keys { get; set; } = new();

    public ResumeSettings Settings { get; private set; } = null!;
    public List<TriageGroup> Groups { get; private set; } = new();
    public int Remaining { get; private set; }
    public Dictionary<int, int> Colors { get; private set; } = new();
    public ResumeStats Stats { get; private set; } = null!;
    public string Notice { get; private set; } = "";
    public string Error { get; private set; } = "";
    public int Pages => Math.Max(1, (Groups.Count + PageSize - 1) / PageSize);
    public IEnumerable<TriageGroup> Shown => Groups.Skip((Math.Clamp(PageNumber, 1, Pages) - 1) * PageSize).Take(PageSize);

    /// <summary>Couleur Access (BGR) en couleur CSS.</summary>
    public static string Css(int color) => $"#{color & 0xFF:X2}{(color >> 8) & 0xFF:X2}{(color >> 16) & 0xFF:X2}";

    public void OnGet() => Load();

    private List<StudioPostIt> Load()
    {
        Settings = store.Settings();
        Stats = store.Stats();
        if (Settings.FilePath.Length == 0) { Error = "Indiquez d'abord le fichier copie sur la page Résumés."; return new(); }
        try
        {
            var rows = source.ReadFile(Settings.FilePath, HttpContext.RequestAborted);
            var decided = Decided();
            var open = rows.Where(r => r.NumPI > 0 && !decided.Contains(r.NumPI)).ToList();
            Remaining = open.Count;
            Colors = open.GroupBy(r => r.Color ?? 0).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => g.Count());
            Groups = PostItTriage.Groups(open, decided, Grouping, Q, Color);
            return rows;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Error = "Fichier copie illisible : " + ex.Message; return new(); }
    }

    private HashSet<int> Decided()
    {
        var decided = store.Discarded();
        decided.UnionWith(store.NumPIs().Keys);
        return decided;
    }

    /// <summary>Groupes cochés jugés utiles (copiés sur le serveur) ou inutiles (NumPI retenu), puis retirés du fichier copie si réglé.</summary>
    public async Task<IActionResult> OnPostDecideAsync(string decision, CancellationToken ct)
    {
        var useful = decision == "utile";
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Load();
        var chosen = Groups.Where(g => Keys.Contains(g.Key)).SelectMany(g => g.PostIts).ToList();
        if (Error.Length > 0) return Page();
        if (chosen.Count == 0) { Error = "Cochez au moins un groupe."; return Page(); }
        if (ResumeImport.SameFile(Settings.FilePath, source.StudioDatabasePath()))
        {
            Error = "Le fichier copie indiqué est la base de StudioV : rien n'est fait.";
            return Page();
        }
        try
        {
            List<int> done;
            if (useful) done = (await store.UpsertAsync(chosen, Settings.RseColor, rseOnly: false, ct, kind: "utile")).Stored;
            else { await store.DiscardAsync(chosen.Select(p => p.NumPI), ct); done = chosen.Select(p => p.NumPI).ToList(); }
            var deleted = Settings.DeleteImported ? await Task.Run(() => source.DeleteFromFile(Settings.FilePath, done, ct), ct) : 0;
            logger.LogInformation("Tri des post-it par {User} : {Count} jugés {Decision}, {Deleted} retirés du fichier copie ({Ms} ms).",
                User.Identity?.Name, done.Count, useful ? "utiles" : "inutiles", deleted, clock.ElapsedMilliseconds);
            ChatServeur.Diagnostics.ServerTelemetry.Record(EyeChat.Telemetry.TelemetryKinds.Timing, "tri-postit.decision", "", clock.Elapsed.TotalMilliseconds);
            ModelState.Clear();
            Load();
            Notice = $"{done.Count:N0} post-it jugés {(useful ? "utiles : copiés sur le serveur" : "inutiles")}"
                + (Settings.DeleteImported ? $", {deleted:N0} retirés du fichier copie." : " (le fichier copie n'est pas modifié).");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Tri des post-it impossible.");
            ChatServeur.Diagnostics.ServerTelemetry.Record(EyeChat.Telemetry.TelemetryKinds.Error, "tri-postit.decision", EyeChat.Telemetry.TelemetryScrub.Error(ex));
            Error = "Tri impossible : " + ex.Message; Load();
        }
        return Page();
    }

    /// <summary>Les post-it jugés inutiles redeviennent à trier (s'ils sont encore dans le fichier copie).</summary>
    public IActionResult OnPostUndoDiscarded()
    {
        var count = store.ClearDiscarded();
        ModelState.Clear();
        Load();
        Notice = $"{count:N0} post-it jugés inutiles remis à trier (ceux déjà retirés du fichier copie reviennent si vous le recopiez depuis StudioV).";
        return Page();
    }
}
