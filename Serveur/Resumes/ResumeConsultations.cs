using System.Text.Json;
using ChatServeur.Fundus;
using EyeChat.Fundus;
using Microsoft.EntityFrameworkCore;

namespace ChatServeur.Resumes;

/// <summary>
/// Consultations d'un patient lues dans StudioV (lecture seule), avec la correspondance des champs Access déjà réglée
/// pour le fond d'œil ou le registre (Observation, REFRACTION, Ordonnance, TOD, TOG). Sert à reprendre la pachymétrie et l'utile
/// des consultations dans le résumé.
/// </summary>
public sealed class ResumeConsultations(ChatServeur.ChatDbContext db, FoAccessReader reader) : IResumeConsultationSource
{
    public IReadOnlyList<FoConsultation> Read(int patient, CancellationToken ct)
    {
        var json = db.FoSettings.AsNoTracking().Where(s => s.Id == 1).Select(s => s.MappingJson).FirstOrDefault()
            ?? db.PatientRegistrySettings.AsNoTracking().Where(s => s.Id == 1).Select(s => s.MappingJson).FirstOrDefault()
            ?? throw new FoDataException("Les champs Access des consultations ne sont pas encore réglés (page Fond d'œil ou Registre patients).");
        var mapping = JsonSerializer.Deserialize<FoMapping>(json) ?? throw new FoDataException("Correspondance Access illisible.");
        return new FoAccessData(reader.AccessOptions()).ReadResumeTimeline(mapping, patient.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
    }
}
