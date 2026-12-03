using ChatServeur.Resumes;
using EyeChat.Fundus;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Serveur.Pages;

/// <summary>
/// Import des résumés des patients depuis StudioV (base Access, lecture seule) vers le serveur du cabinet (data\resumes.db).
/// Première étape du post-it « résumé » : la présentation sur les postes viendra ensuite.
/// </summary>
[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ResumesModel(ResumeStore store, IResumeSource source, ILogger<ResumesModel> logger) : PageModel
{
    [BindProperty(SupportsGet = true)] public string Table { get; set; } = "";
    [BindProperty] public string PatientColumn { get; set; } = "";
    [BindProperty] public List<string> Fields { get; set; } = new();
    [BindProperty] public bool Nightly { get; set; } = true;
    [BindProperty(SupportsGet = true)] public int? Patient { get; set; }

    public List<string> Tables { get; private set; } = new();
    public List<FoField> Columns { get; private set; } = new();
    public ResumeStats Stats { get; private set; } = new(0, 0, 0, new(), null, "", "");
    public List<ResumeText> PatientTexts { get; private set; } = new();
    public string Notice { get; private set; } = "";
    public string Error { get; private set; } = "";
    public bool Suggested { get; private set; }

    public void OnGet() => Load(fromSaved: true);

    /// <summary>Tables, colonnes et réglages : enregistrés, sinon proposés d'après la base.</summary>
    private void Load(bool fromSaved)
    {
        Stats = store.Stats();
        IReadOnlyList<FoField> schema;
        try { schema = source.Schema(); }
        catch (Exception ex) { Error = "Base Access de StudioV illisible : " + ex.Message + " (page Réglages Access)."; schema = Array.Empty<FoField>(); }
        Tables = schema.Select(f => f.Table).Distinct().OrderBy(t => t).ToList();
        if (fromSaved)
        {
            var saved = store.Mapping();
            var mapping = saved ?? ResumeImport.Suggest(schema);
            Suggested = saved == null && mapping.IsComplete;
            if (Table.Length == 0 || Table == mapping.Table)
            {
                Table = mapping.Table; PatientColumn = mapping.PatientColumn; Fields = mapping.Fields; Nightly = saved?.Nightly ?? true;
            }
        }
        Columns = schema.Where(f => f.Table == Table).OrderBy(f => f.Name).ToList();
        if (Patient is int id && id > 0) PatientTexts = store.For(id);
    }

    public async Task<IActionResult> OnPostImportAsync(CancellationToken ct)
    {
        var mapping = new ResumeMapping { Table = Table ?? "", PatientColumn = PatientColumn ?? "", Fields = (Fields ?? new()).Distinct().ToList(), Nightly = Nightly };
        try
        {
            store.SaveMapping(mapping);
            var result = await ResumeImport.RunAsync(source, store, mapping, ct);
            logger.LogInformation("Résumés importés par {User} : {Summary}", User.Identity?.Name, result.Summary);
            Notice = "Import terminé : " + result.Summary;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Error = "Import impossible : " + ex.Message; }
        Load(fromSaved: false);
        return Page();
    }

    public IActionResult OnPostSave()
    {
        store.SaveMapping(new ResumeMapping { Table = Table ?? "", PatientColumn = PatientColumn ?? "", Fields = (Fields ?? new()).Distinct().ToList(), Nightly = Nightly });
        Notice = "Réglages enregistrés.";
        Load(fromSaved: false);
        return Page();
    }
}
