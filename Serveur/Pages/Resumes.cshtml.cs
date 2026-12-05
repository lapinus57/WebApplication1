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
// Le fichier de ResumeTri peut dépasser la limite par défaut (30 Mo) pour un gros cabinet.
[RequestSizeLimit(300_000_000)]
[RequestFormLimits(MultipartBodyLengthLimit = 300_000_000)]
public sealed class ResumesModel(ResumeStore store, ResumeBook book, IResumeSource source, ILogger<ResumesModel> logger) : PageModel
{
    [BindProperty] public string FilePath { get; set; } = "";
    [BindProperty] public int RseColor { get; set; } = ResumeSettings.DefaultRseColor;
    [BindProperty] public bool DeleteImported { get; set; } = true;
    [BindProperty] public bool RseOnly { get; set; } = true;
    public int Others { get; private set; }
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
        FilePath = s.FilePath; RseColor = s.RseColor; DeleteImported = s.DeleteImported; RseOnly = s.RseOnly;
        Load();
    }

    private void Load()
    {
        Stats = store.Stats();
        Others = Math.Max(0, Stats.PostIts - Stats.Rse - Stats.Useful);
        try { StudioPath = source.StudioDatabasePath(); } catch (Exception) { StudioPath = ""; }
        if (Patient is int id && id > 0) PatientPostIts = store.For(id);
    }

    private ResumeSettings Current() => new((FilePath ?? "").Trim().Trim('"'), RseColor > 0 ? RseColor : ResumeSettings.DefaultRseColor, DeleteImported, RseOnly);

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

    /// <summary>Export chiffré des post-it du serveur (résumés RSE, utiles, tri) : sauvegarde ou passage sur un autre serveur.</summary>
    public IActionResult OnPostExport(string? password, string? confirm)
    {
        try
        {
            if (password != confirm) throw new InvalidOperationException("Les deux mots de passe sont différents.");
            var bytes = ResumeTransfer.Export(store, password ?? "");
            logger.LogInformation("Post-it RSE exportés par {User}.", User.Identity?.Name);
            return File(bytes, "application/octet-stream", $"PostIt-RSE_{DateTime.Now:yyyy-MM-dd}{Client.SmsMail.Services.DiagnosticPackage.Extension}");
        }
        catch (InvalidOperationException ex) { Error = "Export impossible : " + ex.Message; }
        OnGet();
        return Page();
    }

    /// <summary>Import du fichier de l'outil ResumeTri : consultations triées hors du cabinet, ajoutées aux résumés (rien n'est remplacé).</summary>
    public async Task<IActionResult> OnPostImportConsultationsAsync(IFormFile? file, string? password, CancellationToken ct)
    {
        try
        {
            if (file is not { Length: > 0 }) throw new InvalidDataException("Choisissez le fichier préparé par ResumeTri (" + ConsultationTriage.Extension + ").");
            using var buffer = new MemoryStream();
            await file.CopyToAsync(buffer, ct);
            var content = ConsultationTriage.Read(buffer.ToArray(), password ?? "");
            var (patients, added, already) = await book.ImportConsultationResumesAsync(content.Items, User.Identity?.Name ?? "?", ct);
            logger.LogInformation("Résumés de consultations importés par {User} : {Patients} patients, {Added} ajoutées, {Already} déjà là.",
                User.Identity?.Name, patients, added, already);
            Notice = $"Import terminé : {content.Items.Count:N0} consultations dans le fichier, {patients:N0} patients ; {added:N0} ajoutées aux résumés"
                + (already > 0 ? $", {already:N0} déjà reprises (ou supprimées du résumé) laissées telles quelles." : ".");
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or System.Text.Json.JsonException or FormatException
                                       or System.Security.Cryptography.CryptographicException or KeyNotFoundException)
        {
            Error = "Import des consultations impossible : " + ex.Message;
        }
        OnGet();
        return Page();
    }

    /// <summary>Import d'un export : les post-it du fichier sont ajoutés ou mis à jour, rien n'est retiré.</summary>
    public async Task<IActionResult> OnPostImportFileAsync(IFormFile? file, string? password, CancellationToken ct)
    {
        try
        {
            if (file is not { Length: > 0 }) throw new InvalidDataException("Choisissez le fichier exporté (.eyediag).");
            using var buffer = new MemoryStream();
            await file.CopyToAsync(buffer, ct);
            var export = ResumeTransfer.Read(buffer.ToArray(), password ?? "");
            var summary = await ResumeTransfer.ImportAsync(store, export, ct);
            logger.LogInformation("Post-it RSE importés d'un fichier par {User} : {Summary}", User.Identity?.Name, summary);
            Notice = "Import du fichier terminé : " + summary;
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or System.Text.Json.JsonException or FormatException
                                       or System.Security.Cryptography.CryptographicException)
        {
            Error = "Import du fichier impossible : " + ex.Message;
        }
        OnGet();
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

    /// <summary>Retire de la copie du serveur les post-it qui ne sont pas des RSE (importés avant le choix « seulement les RSE »).</summary>
    public async Task<IActionResult> OnPostRemoveOthersAsync(CancellationToken ct)
    {
        var settings = store.Settings();
        FilePath = settings.FilePath; RseColor = settings.RseColor; DeleteImported = settings.DeleteImported; RseOnly = settings.RseOnly;
        var removed = await store.RemoveOthersAsync(settings.RseColor, ct);
        logger.LogInformation("{Count} post-it non RSE retirés de la copie du serveur par {User}.", removed, User.Identity?.Name);
        Notice = $"{removed:N0} post-it non RSE retirés de la copie du serveur (StudioV n'est pas touché).";
        ModelState.Clear();
        Load();
        return Page();
    }

    /// <summary>Remise à zéro de l'import : la copie du serveur est vidée pour recommencer (réglages gardés).</summary>
    public async Task<IActionResult> OnPostResetAsync(CancellationToken ct)
    {
        var settings = store.Settings();
        FilePath = settings.FilePath; RseColor = settings.RseColor; DeleteImported = settings.DeleteImported; RseOnly = settings.RseOnly;
        var removed = await store.ResetAsync(ct);
        logger.LogWarning("Import des post-it remis à zéro par {User} : {Count} post-it effacés de la copie du serveur.", User.Identity?.Name, removed);
        Notice = $"Import remis à zéro : {removed:N0} post-it effacés de la copie du serveur. StudioV et le fichier copie ne sont pas touchés.";
        ModelState.Clear();
        Load();
        return Page();
    }

    /// <summary>Compare les NumPI de StudioV (lecture seule, sans texte) avec ceux déjà dans EyeChat.</summary>
    public async Task<IActionResult> OnPostCompareAsync(CancellationToken ct)
    {
        var settings = store.Settings();
        FilePath = settings.FilePath; RseColor = settings.RseColor; DeleteImported = settings.DeleteImported; RseOnly = settings.RseOnly;
        try
        {
            var studio = await Task.Run(() => source.StudioNumPIs(ct), ct);
            Comparison = ResumeImport.Compare(studio, store.NumPIs(), settings.RseColor, store.Discarded());
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Error = "Comparaison impossible (base de StudioV) : " + ex.Message; }
        ModelState.Clear();
        Load();
        return Page();
    }
}
