using System.Globalization;
using System.Text.Json;
using Client.SmsMail.Services;

namespace ChatServeur.Resumes;

/// <summary>Une ligne de l'export des post-it (résumés RSE et post-it jugés utiles).</summary>
public sealed record ResumeExportRow(int NumPI, int Patient, DateTime? Date, int? Color, string Text, string Kind);

/// <summary>Contenu de l'export : post-it gardés et NumPI jugés inutiles (pour ne pas les reproposer au tri).</summary>
public sealed record ResumeExport(DateTime ExportedUtc, int RseColor, List<ResumeExportRow> PostIts, List<int> Discarded);

/// <summary>
/// Export et import des post-it du serveur (résumés RSE, post-it utiles, tri) : fichier chiffré par un mot de passe, car il
/// contient des textes de dossiers. Sert à sauvegarder ou à passer d'un serveur à l'autre ; StudioV n'est jamais touché.
/// </summary>
public static class ResumeTransfer
{
    public const string Format = "eyechat-postit-rse-v1";

    public static byte[] Export(ResumeStore store, string password)
    {
        var export = new ResumeExport(DateTime.UtcNow, store.Settings().RseColor, store.ExportRows(), store.Discarded().OrderBy(n => n).ToList());
        return DiagnosticPackage.Encrypt(JsonSerializer.Serialize(export), password, Format);
    }

    public static ResumeExport Read(byte[] file, string password)
    {
        var json = DiagnosticPackage.Decrypt(file, password);
        var export = JsonSerializer.Deserialize<ResumeExport>(json) ?? throw new InvalidDataException("Fichier de post-it vide.");
        if (export.PostIts == null) throw new InvalidDataException("Ce fichier n'est pas un export des post-it RSE.");
        return export;
    }

    /// <summary>Ajoute ou met à jour les post-it du fichier (rien n'est retiré du serveur). Renvoie un résumé.</summary>
    public static async Task<string> ImportAsync(ResumeStore store, ResumeExport export, CancellationToken ct = default)
    {
        int added = 0, changed = 0, unchanged = 0;
        foreach (var group in export.PostIts.GroupBy(r => r.Kind ?? ""))
        {
            var rows = group.Select(r => new StudioPostIt(r.NumPI, r.Patient, r.Date, r.Color, r.Text ?? "")).ToList();
            var (result, _) = await store.UpsertAsync(rows, export.RseColor, rseOnly: false, ct, kind: group.Key.Length > 0 ? group.Key : null);
            added += result.Added; changed += result.Changed; unchanged += result.Unchanged;
        }
        var discarded = export.Discarded is { Count: > 0 } d ? await store.DiscardAsync(d, ct) : 0;
        var fr = CultureInfo.GetCultureInfo("fr-FR");
        var summary = $"{export.PostIts.Count.ToString("N0", fr)} post-it dans le fichier : {added.ToString("N0", fr)} ajoutés, {changed.ToString("N0", fr)} mis à jour, "
            + $"{unchanged.ToString("N0", fr)} déjà là ; {(export.Discarded?.Count ?? 0).ToString("N0", fr)} jugés inutiles repris.";
        store.RecordSummary("Import d'un fichier : " + summary);
        return summary;
    }
}
