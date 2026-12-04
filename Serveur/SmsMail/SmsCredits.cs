using Client.SmsMail.Configuration;
using Client.SmsMail.Services;

namespace ChatServeur.SmsMail;

/// <summary>Lecture des crédits SMS restants (OVH), avec la dernière valeur lue gardée quelques minutes.</summary>
public sealed record SmsCreditReading(decimal? Credits, DateTime? ReadAt, string Error)
{
    public bool Low => Credits is { } c && c < SmsCredits.LowThreshold;
}

/// <summary>
/// Compteur de crédits SMS pour la page SMS et mail : seul le nombre de crédits est lu chez OVH, les clés restent sur le serveur.
/// La valeur est gardée <see cref="CacheDuration"/> pour ne pas interroger OVH à chaque affichage ; une erreur n'empêche pas la page de s'afficher.
/// </summary>
public sealed class SmsCredits(SmsMailServerSettings settings, ILogger<SmsCredits> logger, Func<SmsSettings, CancellationToken, Task<decimal>>? reader = null)
{
    public const decimal LowThreshold = 50;
    public static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private SmsCreditReading? _last;
    private DateTime _lastUtc;

    private static readonly HttpClient Http = new() { Timeout = Timeout };
    private readonly Func<SmsSettings, CancellationToken, Task<decimal>> _reader = reader ?? ((s, _) => new SmsService(s, Http).GetSmsBalanceAsync());

    /// <summary>Dernière valeur lue, sans interroger OVH.</summary>
    public SmsCreditReading? Last => _last;

    public async Task<SmsCreditReading> ReadAsync(bool refresh = false)
    {
        await _gate.WaitAsync();
        try
        {
            if (!refresh && _last != null && DateTime.UtcNow - _lastUtc < CacheDuration) return _last;
            _last = await ReadNowAsync();
            _lastUtc = DateTime.UtcNow;
            return _last;
        }
        finally { _gate.Release(); }
    }

    private async Task<SmsCreditReading> ReadNowAsync()
    {
        SmsSettings sms;
        try { sms = (settings.Load() ?? throw new InvalidOperationException("Compte SMS OVH non configuré.")).Sms; new SmsService(sms).Validate(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            return new SmsCreditReading(null, null, ex is InvalidOperationException ? ex.Message : "Configuration du serveur illisible.");
        }
        try
        {
            using var cts = new CancellationTokenSource(Timeout);
            var task = _reader(sms, cts.Token);
            var credits = await task.WaitAsync(cts.Token);
            return new SmsCreditReading(credits, DateTime.Now, "");
        }
        catch (Exception ex)
        {
            // Le message d'OVH ne contient pas de données patient.
            logger.LogWarning("Crédits SMS illisibles ({Type}) : {Message}", ex.GetType().Name, ex.Message);
            var message = ex is OperationCanceledException or TaskCanceledException ? "OVH ne répond pas." : ex.Message;
            return new SmsCreditReading(null, DateTime.Now, "Crédits SMS indisponibles : " + message);
        }
    }
}
