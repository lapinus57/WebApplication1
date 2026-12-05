using ChatServeur.Resumes;
using EyeChat.Fundus;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Serveur.Pages;

/// <summary>
/// Résumé d'un patient tenu par EyeChat : une entrée par date, modifiable. Créé depuis les RSE de StudioV (copiés sur le
/// serveur), complété à la main, par les nouveautés des RSE et par la pachymétrie des consultations. StudioV n'est jamais modifié.
/// </summary>
[Authorize]
public sealed class ResumeEditModel(ResumeBook book, ResumeStore store, ILogger<ResumeEditModel> logger) : PageModel
{
    [BindProperty(SupportsGet = true)] public int? Patient { get; set; }
    [BindProperty(SupportsGet = true)] public string Oeil { get; set; } = "Tout";
    /// <summary>Entrée ouverte en modification.</summary>
    [BindProperty(SupportsGet = true)] public long? Edit { get; set; }

    public List<ResumeBookEntry> Entries { get; private set; } = new();
    public bool Exists { get; private set; }
    public int RsePostIts { get; private set; }
    public string Notice { get; private set; } = "";
    public string Error { get; private set; } = "";
    /// <summary>Saisie refusée, rendue au formulaire pour ne pas la perdre.</summary>
    public (string Date, string Eye, string Text) Draft { get; private set; } = ("", "G", "");

    private string UserName => User.Identity?.Name is { Length: > 0 } n ? n : "admin";

    public void OnGet() => Load();

    private void Load()
    {
        if (Patient is not int id || id <= 0) return;
        Exists = book.Exists(id);
        Entries = book.Entries(id);
        var rse = store.Settings().RseColor;
        RsePostIts = store.For(id).Count(p => p.Color == rse);
    }

    public IEnumerable<ResumeBookEntry> Shown() => Oeil switch
    {
        "OD" => Entries.Where(e => e.Eye is ResumeEye.Right or ResumeEye.Both),
        "OG" => Entries.Where(e => e.Eye is ResumeEye.Left or ResumeEye.Both),
        "ODG" => Entries.Where(e => e.Eye == ResumeEye.Both),
        "G" => Entries.Where(e => e.Eye == ResumeEye.General),
        _ => Entries,
    };

    public async Task<IActionResult> OnPostSyncAsync(CancellationToken ct)
    {
        if (Patient is int id && id > 0)
        {
            var reader = HttpContext.RequestServices.GetService<IStudioPostItReader>();
            IReadOnlyList<StudioPostIt>? studio = null;
            var studioError = "";
            try { if (reader != null) studio = await Task.Run(() => reader.ForPatient(id, ct), ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                studioError = ex.GetType().Name;
                logger.LogWarning("Résumé {Patient} : post-it de StudioV illisibles ({Error})", id, ex.Message);
            }
            var result = await book.SyncFromStudioAsync(id, UserName, ct, studio, studioError);
            Notice = result.Summary;
            logger.LogInformation("Résumé {Patient} : {Added} lignes reprises des RSE", id, result.Added);
        }
        Load();
        return Page();
    }

    public async Task<IActionResult> OnPostPachymetryAsync(CancellationToken ct)
    {
        if (Patient is int id && id > 0)
        {
            var source = HttpContext.RequestServices.GetService<IResumeConsultationSource>();
            try
            {
                if (source == null) throw new InvalidOperationException("Lecture des consultations indisponible sur ce serveur.");
                var consultations = await Task.Run(() => source.Read(id, ct), ct);
                var readings = Pachymetry.All(consultations);
                var added = await book.AddPachymetryAsync(id, readings, UserName, ct);
                Notice = readings.Count == 0 ? "Aucune pachymétrie trouvée dans les consultations de StudioV."
                    : $"{readings.Count} pachymétrie(s) trouvée(s) dans les consultations, {added} ajoutée(s) au résumé ({readings.Count - added} déjà là).";
            }
            catch (Exception ex) when (ex is FoDataException or InvalidOperationException or System.Data.Common.DbException or IOException)
            {
                Error = "Lecture des consultations impossible : " + ex.Message;
            }
        }
        Load();
        return Page();
    }

    public async Task<IActionResult> OnPostAddAsync(string? date, string? eye, string? text, CancellationToken ct)
    {
        if (Patient is int id && id > 0)
        {
            try
            {
                await book.AddAsync(id, date, ResumeBook.EyeFrom(eye), text ?? "", UserName, ct);
                Notice = "Ligne ajoutée.";
            }
            catch (ArgumentException ex) { Error = ex.Message; Draft = (date ?? "", eye ?? "G", text ?? ""); }
        }
        Load();
        return Page();
    }

    public async Task<IActionResult> OnPostSaveAsync(long id, int version, string? date, string? eye, string? text, CancellationToken ct)
    {
        if (Patient is int patient && patient > 0)
        {
            try
            {
                await book.UpdateAsync(patient, id, version, date, ResumeBook.EyeFrom(eye), text ?? "", UserName, ct);
                Notice = "Ligne modifiée.";
                Edit = null;
            }
            catch (ArgumentException ex) { Error = ex.Message; Edit = id; }
            catch (ResumeConflictException ex) { Error = ex.Message; Edit = null; }
        }
        Load();
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteAsync(long id, int version, CancellationToken ct)
    {
        if (Patient is int patient && patient > 0)
        {
            try { await book.DeleteAsync(patient, id, version, UserName, ct); Notice = "Ligne supprimée."; }
            catch (ResumeConflictException ex) { Error = ex.Message; }
        }
        Load();
        return Page();
    }

    public static string EyeCode(ResumeEye eye) => eye switch { ResumeEye.Right => "OD", ResumeEye.Left => "OG", ResumeEye.Both => "ODG", _ => "G" };
}
