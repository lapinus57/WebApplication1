using System.Data.OleDb;
using System.Globalization;
using EyeChat.Data;
using EyeChat.Fundus;

namespace ChatServeur.Resumes;

/// <summary>Lecture des résumés dans la base de StudioV (remplaçable dans les tests).</summary>
public interface IResumeSource
{
    /// <summary>Tables et colonnes de la base (sans contenu).</summary>
    IReadOnlyList<FoField> Schema();
    /// <summary>Textes des colonnes choisies, par patient ; <paramref name="skipped"/> : lignes sans numéro de patient lisible.</summary>
    List<(int Patient, string Field, string Text)> Read(ResumeMapping mapping, out int skipped, CancellationToken ct);
}

/// <summary>Base Access de StudioV, ouverte en lecture seule avec les réglages Access du serveur.</summary>
public sealed class AccessResumeSource(ChatServeur.Fundus.FoAccessReader reader) : IResumeSource
{
    public IReadOnlyList<FoField> Schema() => reader.Inspect();

    public List<(int Patient, string Field, string Text)> Read(ResumeMapping mapping, out int skipped, CancellationToken ct)
    {
        static string Q(string name) => "[" + name.Replace("]", "]]") + "]";
        using var connection = ReadOnlyAccess.Open(reader.AccessOptions());
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {Q(mapping.PatientColumn)}, {string.Join(", ", mapping.Fields.Select(Q))} FROM {Q(mapping.Table)}";
        using var r = command.ExecuteReader()!;
        var rows = new List<(int, string, string)>();
        skipped = 0;
        while (r.Read())
        {
            ct.ThrowIfCancellationRequested();
            var raw = r.IsDBNull(0) ? "" : Convert.ToString(r.GetValue(0), CultureInfo.InvariantCulture) ?? "";
            if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var patient) || patient <= 0) { skipped++; continue; }
            for (var i = 0; i < mapping.Fields.Count; i++)
            {
                if (r.IsDBNull(i + 1)) continue;
                var text = Convert.ToString(r.GetValue(i + 1), CultureInfo.InvariantCulture) ?? "";
                if (text.Trim().Length > 0) rows.Add((patient, mapping.Fields[i], text));
            }
        }
        return rows;
    }
}

public static class ResumeImport
{
    /// <summary>Colonnes de texte d'Access (texte court et mémo).</summary>
    public static bool IsText(FoField field) => field.DataType is 130 or 129 or 202 or 203 or 200 or 201;

    private static readonly string[] PatientColumns = { "Code patient", "Code Patient", "CodePatient", "N° patient", "Num patient", "IdPatient", "Patient" };
    private static readonly string[] ResumeColumns = { "RSE", "ROD", "ROG" };

    /// <summary>
    /// Proposition : la table qui a des colonnes « RSE », « ROD » ou « ROG » (vues dans les résumés), sinon une table dont le nom
    /// évoque un résumé ; colonne du patient par son nom habituel dans StudioV.
    /// </summary>
    public static ResumeMapping Suggest(IReadOnlyList<FoField> schema)
    {
        var tables = schema.GroupBy(f => f.Table).ToList();
        var best = tables.Select(t => (Table: t.Key, Fields: t.ToList(),
                Score: t.Count(f => ResumeColumns.Contains(f.Name, StringComparer.OrdinalIgnoreCase)) * 10
                    + (t.Key.Contains("sum", StringComparison.OrdinalIgnoreCase) || t.Key.Contains("rsm", StringComparison.OrdinalIgnoreCase) ? 3 : 0)))
            .Where(t => t.Score > 0).OrderByDescending(t => t.Score).FirstOrDefault();
        if (best.Table == null) return new ResumeMapping();
        var patient = PatientColumns.Select(n => best.Fields.FirstOrDefault(f => f.Name.Equals(n, StringComparison.OrdinalIgnoreCase))?.Name)
            .FirstOrDefault(n => n != null) ?? "";
        var fields = best.Fields.Where(f => ResumeColumns.Contains(f.Name, StringComparer.OrdinalIgnoreCase)).Select(f => f.Name).ToList();
        if (fields.Count == 0) fields = best.Fields.Where(f => IsText(f) && f.Name != patient).Select(f => f.Name).ToList();
        return new ResumeMapping { Table = best.Table, PatientColumn = patient, Fields = fields };
    }

    /// <summary>Lit les résumés dans StudioV et met à jour la copie du serveur.</summary>
    public static async Task<ResumeImportResult> RunAsync(IResumeSource source, ResumeStore store, ResumeMapping mapping, CancellationToken ct = default)
    {
        if (!mapping.IsComplete) throw new InvalidOperationException("Choisissez la table, la colonne du patient et au moins une colonne de texte.");
        try
        {
            int skipped = 0;
            var rows = await Task.Run(() => source.Read(mapping, out skipped, ct), ct);
            return await store.ReplaceAsync(rows, skipped, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            store.RecordError(ex.Message);
            throw;
        }
    }
}

/// <summary>Import automatique chaque nuit (après 3 h 30), si c'est coché sur la page Résumés.</summary>
public sealed class ResumeNightly(IServiceScopeFactory scopes, ResumeStore store, ILogger<ResumeNightly> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromMinutes(20), stoppingToken); } catch (OperationCanceledException) { return; }
            try
            {
                var mapping = store.Mapping();
                var now = DateTime.Now;
                if (mapping is not { Nightly: true, IsComplete: true } || now.Hour < 3 || now.Hour >= 6) continue;
                if (store.Stats().LastImportUtc is DateTime last && last.ToLocalTime().Date == now.Date) continue;
                using var scope = scopes.CreateScope();
                var source = scope.ServiceProvider.GetRequiredService<IResumeSource>();
                var result = await ResumeImport.RunAsync(source, store, mapping, stoppingToken);
                logger.LogInformation("Résumés importés cette nuit : {Summary}", result.Summary);
                ChatServeur.Diagnostics.ServerTelemetry.Record(EyeChat.Telemetry.TelemetryKinds.Timing, "resumes.import", "", result.Duration.TotalMilliseconds);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Import des résumés impossible cette nuit.");
                ChatServeur.Diagnostics.ServerTelemetry.Record(EyeChat.Telemetry.TelemetryKinds.Error, "resumes.import", EyeChat.Telemetry.TelemetryScrub.Error(ex));
            }
        }
    }
}
