using Client.SmsMail.Configuration;
using Client.SmsMail.Models;
using Client.SmsMail.Services;
using EyeChat.SmsMail;

namespace ChatServeur.SmsMail;

/// <summary>Lecture de l'agenda pour l'onglet SMS et mail : le serveur lit Access (lecture seule) avec ses propres réglages.</summary>
public interface ISmsMailAgenda
{
    Task<List<RdvInfo>> DayAsync(DateTime day);
    Task<List<RdvInfo>> RangeAsync(DateTime from, DateTime to);
    /// <summary>Rendez-vous de ces patients seulement (bien plus rapide qu'une période entière).</summary>
    async Task<List<RdvInfo>> RangeForPatientsAsync(DateTime from, DateTime to, IReadOnlyCollection<int> patients)
        => (await RangeAsync(from, to)).Where(r => patients.Contains(r.Id)).ToList();
    Task<List<AgendaVisit>> HistoryAsync(DateTime today);
    Task<SmsMailPostIts> PostItsAsync(DateTime from, DateTime to);
}

/// <summary>
/// Envoi des SMS (OVH) et des mails (SMTP) par le serveur, avec les réglages du serveur. Un message n'est envoyé que s'il a été
/// réservé dans l'historique commun et n'a encore aucun résultat : un poste ne peut ni renvoyer un message, ni en envoyer un
/// sans trace. Le résultat est écrit dans l'historique par le serveur lui-même.
/// </summary>
public sealed class SmsMailDelivery(SmsMailServerSettings settings, SmsMailHistoryStore history, ILogger<SmsMailDelivery> logger, HttpClient? http = null)
{
    public const string NotConfigured = "Réglages SMS et mail absents du serveur : enregistrez-les depuis l'onglet SMS et mail d'un poste.";

    public const string NotAcceptedStatus = "Non accepté par OVH — vérifier le compte avant tout nouvel essai";
    public const string RefusedPrefix = "Refusé par OVH — non envoyé, renvoyable";

    private SmsService Sms(SmsMailSettings s) => new(s.Sms, http);

    private SmsMailSettings Settings() => settings.Load() ?? throw new InvalidOperationException(NotConfigured);

    /// <summary>Vérifie les réglages et fabrique les mails avant un envoi (même contrôle qu'avant, côté serveur).</summary>
    public void Validate(IReadOnlyList<PreparedMessage> messages)
    {
        var s = Settings();
        if (messages.Any(m => m.Channel == "SMS")) Sms(s).Validate();
        if (messages.Any(m => m.Channel == "Mail"))
        {
            var mail = new MailService(s.Email);
            mail.Validate();
            foreach (var m in messages.Where(m => m.Channel == "Mail")) using (mail.CreateMessage(m)) { }
        }
    }

    /// <summary>Le service et l'hôte utilisés pour l'historique (clés de réservation), sans secret.</summary>
    public (string SmsService, string SmtpHost) Services()
    {
        var s = Settings();
        return (s.Sms.ServiceName, s.Email.SmtpHost);
    }

    public async Task<SmsMailSendResult> SendAsync(PreparedMessage message, bool test)
    {
        var record = await history.GetAsync(message.Key);
        if (record == null || record.Status != SmsMailHistoryStore.ReservedStatus
            || !string.Equals(record.Contact, message.Contact, StringComparison.OrdinalIgnoreCase) || record.Channel != message.Channel)
            return new SmsMailSendResult { Status = MessageSender.AlreadyHandledStatus };
        var s = Settings();
        var prefix = test ? "[TEST] " : "";
        SmsMailSendResult result;
        try
        {
            if (message.Channel == "SMS")
            {
                var response = await Sms(s).SendSmsAsync(message.Contact, message.Body);
                result = response.Ids.Length > 0 && response.ValidReceivers.Length > 0
                    ? new SmsMailSendResult { Status = prefix + "Accepté par OVH — réception en attente", ProviderId = response.Ids[0], Accepted = true }
                    : new SmsMailSendResult { Status = prefix + (test ? "Non accepté par OVH — vérifier le compte" : NotAcceptedStatus) };
            }
            else
            {
                await new MailService(s.Email).SendAsync(message);
                result = new SmsMailSendResult { Status = prefix + "Accepté par SMTP — réception non confirmée", Accepted = true };
            }
        }
        catch (SmsRefusedException ex) when (message.Channel == "SMS")
        {
            // Refus net d'OVH (crédits épuisés, clé refusée…) : rien n'est parti, le message redevient proposable aux postes.
            logger.LogWarning("SER32: SMS refusé par OVH ({Code}) : {Reason}", ex.StatusCode, ex.Reason);
            var status = prefix + RefusedPrefix + " : " + (ex.NoCredits ? MessageSender.NoCreditsMarker + ", rechargez le compte OVH" : ex.Reason);
            await history.UpdateAsync(message.Key, status);
            await history.ReleaseAsync(message.Key, status);
            return new SmsMailSendResult { Status = status };
        }
        catch (Exception ex)
        {
            // Le message d'erreur d'OVH ou du serveur mail ne contient pas de données patient ; il aide à régler le compte.
            logger.LogWarning("SER31: Envoi {Channel} non confirmé ({Type}) : {Message}", message.Channel, ex.GetType().Name, ex.Message);
            result = new SmsMailSendResult { Status = test ? "[TEST] Résultat non confirmé — vérifier le compte avant un nouvel essai. " + ex.Message : MessageSender.UncertainStatus };
        }
        await history.UpdateAsync(message.Key, result.Status, result.ProviderId);
        return result;
    }

    /// <summary>
    /// Contrôle avant un envoi, plus les crédits SMS : un lot de N SMS est refusé s'il reste moins de N crédits chez OVH
    /// (un SMS long en coûte davantage). Si les crédits ne peuvent pas être lus, l'envoi n'est pas bloqué pour autant.
    /// </summary>
    public async Task ValidateAsync(IReadOnlyList<PreparedMessage> messages)
    {
        Validate(messages);
        var count = messages.Count(m => m.Channel == "SMS");
        if (count == 0) return;
        decimal credits;
        try { credits = await BalanceAsync(); }
        catch (Exception ex) { logger.LogWarning("Crédits SMS illisibles avant envoi ({Type}) : {Message}", ex.GetType().Name, ex.Message); return; }
        if (credits < count)
            throw new InvalidOperationException($"Crédits SMS insuffisants : {credits:0.##} restant(s) pour {count} SMS. Rechargez le compte OVH, puis relancez l'envoi.");
    }

    /// <summary>SMS au résultat inconnu (ou non accepté) qui attendent une vérification chez OVH.</summary>
    public async Task<List<HistoryRecord>> UncertainSmsAsync()
    {
        var service = Settings().Sms.ServiceName;
        return (await history.LoadAsync()).Where(h => h.Channel == "SMS" && h.ProviderService == service
            && (h.Status == MessageSender.UncertainStatus || h.Status == NotAcceptedStatus)).ToList();
    }

    /// <summary>
    /// Vérifie chez OVH les SMS au résultat inconnu : trouvé dans les envois d'OVH → noté accepté (avec son numéro OVH) ;
    /// absent → rendu renvoyable. Si OVH ne répond pas, rien n'est changé.
    /// </summary>
    public async Task<(int Found, int Released)> VerifyUncertainSmsAsync()
    {
        var s = Settings();
        var uncertain = await UncertainSmsAsync();
        if (uncertain.Count == 0) return (0, 0);
        var dates = uncertain.Select(h => DateTimeOffset.TryParse(h.CreatedAtUtc, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var d) ? d.UtcDateTime : DateTime.UtcNow).ToList();
        var sent = await Sms(s).SentBetweenAsync(dates.Min().AddMinutes(-5), dates.Max().AddMinutes(30));
        int found = 0, released = 0;
        for (var i = 0; i < uncertain.Count; i++)
        {
            var h = uncertain[i];
            var match = sent.Where(x => SamePhone(x.Receiver, h.Contact) && x.CreatedUtc >= dates[i].AddMinutes(-5) && x.CreatedUtc <= dates[i].AddMinutes(30))
                .Select(x => (long?)x.Id).FirstOrDefault();
            if (match.HasValue) { await history.UpdateAsync(h.Key, "Accepté par OVH — réception en attente (vérifié après coup)", match); found++; }
            else if (await history.ReleaseAsync(h.Key, h.Status)) released++;
        }
        logger.LogInformation("SMS non confirmés vérifiés chez OVH : {Found} partis, {Released} rendus renvoyables.", found, released);
        return (found, released);
    }

    /// <summary>Même numéro, quel que soit le format (06…, +336…, 00336…) : les 9 derniers chiffres.</summary>
    public static bool SamePhone(string a, string b)
    {
        static string Tail(string p) { var d = new string(p.Where(char.IsDigit).ToArray()); return d.Length > 9 ? d[^9..] : d; }
        var (x, y) = (Tail(a), Tail(b));
        return x.Length >= 9 && x == y;
    }

    public async Task<decimal> BalanceAsync() => await Sms(Settings()).GetSmsBalanceAsync();

    /// <summary>Statuts OVH des SMS en attente : (actualisés, indisponibles).</summary>
    public async Task<(int Updated, int Errors)> RefreshSmsStatusesAsync()
    {
        var s = Settings();
        var pending = (await history.LoadAsync()).Where(h => h.ProviderId.HasValue && h.ProviderService == s.Sms.ServiceName
            && !h.Status.StartsWith("Reçu", StringComparison.Ordinal)).ToList();
        if (pending.Count == 0) return (0, 0);
        var sms = Sms(s);
        int updated = 0, errors = 0;
        foreach (var entry in pending)
        {
            try
            {
                var detail = await sms.GetSmsOutgoingAsync(entry.ProviderId!.Value);
                var status = detail.DeliveredAt.HasValue || detail.DeliveryReceipt == 1
                    ? "Reçu — " + (detail.DeliveredAt?.ToLocalTime().ToString("g", System.Globalization.CultureInfo.GetCultureInfo("fr-FR")) ?? "confirmation OVH")
                    : "OVH : " + (detail.Status ?? "réception en attente");
                await history.UpdateAsync(entry.Key, status);
                updated++;
            }
            catch { errors++; }
        }
        return (updated, errors);
    }

    /// <summary>Retours mail (IMAP, lecture seule) rapprochés de l'historique. -1 si aucun mail n'a été envoyé depuis ce compte.</summary>
    public async Task<int> ApplyMailReportsAsync()
    {
        var s = Settings();
        var since = await history.EarliestMailAsync(s.Email.SmtpHost);
        if (!since.HasValue) return -1;
        int matched = 0;
        foreach (var report in await MailDeliveryReports.ReadAsync(s.Email, since.Value))
            matched += await history.ApplyReportAsync(report.MessageKey, report.Recipient, report.Status, s.Email.SmtpHost);
        return matched;
    }
}
