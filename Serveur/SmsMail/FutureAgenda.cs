using Client.SmsMail.Models;

namespace ChatServeur.SmsMail;

/// <summary>
/// Rendez-vous à venir sur 3 ans (fiche RDV, « RDV fixés ? ») : une lecture d'Access gardée 2 minutes, partagée entre
/// les postes. Plusieurs fiches ou vérifications d'affilée ne relisent pas tout l'agenda à chaque fois.
/// </summary>
public static class FutureAgenda
{
    public static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(2);
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static (DateTime From, DateTime ReadAt, List<RdvInfo> Rows)? _cache;

    /// <summary>Rendez-vous de <paramref name="from"/> à <paramref name="from"/> + <see cref="FamilyCardService.HorizonDays"/>.</summary>
    public static async Task<List<RdvInfo>> RangeAsync(ISmsMailAgenda agenda, DateTime from)
    {
        from = from.Date;
        await Gate.WaitAsync(); // une seule lecture à la fois : les autres attendent et profitent du résultat
        try
        {
            if (_cache is { } c && c.From == from && DateTime.UtcNow - c.ReadAt < KeepFor) return c.Rows;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var rows = await agenda.RangeAsync(from, from.AddDays(FamilyCardService.HorizonDays));
            ChatServeur.Diagnostics.ServerTelemetry.Record(EyeChat.Telemetry.TelemetryKinds.Timing, "access.agenda-3-ans", "", watch.Elapsed.TotalMilliseconds);
            _cache = (from, DateTime.UtcNow, rows);
            return rows;
        }
        finally { Gate.Release(); }
    }

    /// <summary>Après un envoi ou pour les tests : la prochaine demande relit l'agenda.</summary>
    public static void Clear() => _cache = null;
}
