using ChatServeur.Resumes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Serveur.Pages;

/// <summary>
/// Import des post-it de StudioV (résumés RSE) depuis un fichier copie de la table tPostIT, vers le serveur du cabinet
/// (data\resumes.db). La base de StudioV n'est jamais modifiée ; seules les lignes importées sont retirées du fichier copie.
/// </summary>
[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ResumesModel(ResumeStore store, IResumeSource source, ILogger<ResumesModel> logger) : PageModel
{
    [BindProperty] public string FilePath { get; set; } = "";
    [BindProperty] public int RseColor { get; set; } = ResumeSettings.DefaultRseColor;
    [BindProperty] public bool DeleteImported { get; set; } = true;
    [BindProperty(SupportsGet = true)] public int? Patient { get; set; }

    public ResumeStats Stats { get; private set; } = null!;
    public List<ImportedPostIt> PatientPostIts { get; private set; } = new();
    public ResumeComparison? Comparison { get; private set; }
    public string StudioPath { get; private set; } = "";
    public string Notice { get; private set; } = "";
    public string Error { get; private set; } = "";

    public void OnGet()
    {
        var s = store.Settings();
        FilePath = s.FilePath; RseColor = s.RseColor; DeleteImported = s.DeleteImported;
        Load();
    }

    private void Load()
    {
        Stats = store.Stats();
        try { StudioPath = source.StudioDatabasePath(); } catch (Exception) { StudioPath = ""; }
        if (Patient is int id && id > 0) PatientPostIts = store.For(id);
    }

    private ResumeSettings Current() => new((FilePath ?? "").Trim().Trim('"'), RseColor > 0 ? RseColor : ResumeSettings.DefaultRseColor, DeleteImported);

    public async Task<IActionResult> OnPostImportAsync(CancellationToken ct)
    {
        var settings = Current();
        store.SaveSettings(settings);
        FilePath = settings.FilePath; RseColor = settings.RseColor;
        try
        {
            var result = await ResumeImport.RunAsync(source, store, settings, ct);
            logger.LogInformation("Post-it de StudioV importés par {User} : {Summary}", User.Identity?.Name, result.Summary);
            Notice = "Import terminé : " + result.Summary;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Error = "Import impossible : " + ex.Message; }
        ModelState.Clear();
        Load();
        return Page();
    }

    public IActionResult OnPostSave()
    {
        var settings = Current();
        store.SaveSettings(settings);
        FilePath = settings.FilePath; RseColor = settings.RseColor;
        Notice = "Réglages enregistrés.";
        ModelState.Clear();
        Load();
        return Page();
    }

    /// <summary>Compare les NumPI de StudioV (lecture seule, sans texte) avec ceux déjà dans EyeChat.</summary>
    public async Task<IActionResult> OnPostCompareAsync(CancellationToken ct)
    {
        var settings = store.Settings();
        FilePath = settings.FilePath; RseColor = settings.RseColor; DeleteImported = settings.DeleteImported;
        try
        {
            var studio = await Task.Run(() => source.StudioNumPIs(ct), ct);
            Comparison = ResumeImport.Compare(studio, store.NumPIs(), settings.RseColor);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Error = "Comparaison impossible (base de StudioV) : " + ex.Message; }
        ModelState.Clear();
        Load();
        return Page();
    }
}
