using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using EyeChat.SmsMail;

namespace Client.SmsMail.Services
{
    public sealed class MessageHistoryEntry
    {
        public string Key { get; set; } = string.Empty;
        public string Channel { get; set; } = string.Empty;
        public string Contact { get; set; } = string.Empty;
        public string Body { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public string CreatedAt { get; set; } = string.Empty;
        public DateTime? CreatedAtLocal { get; set; }
        public long? ProviderId { get; set; }
        public string ProviderService { get; set; } = string.Empty;
        /// <summary>Réponse au lien « Confirmer / Annuler » : vide si le message n'a pas de lien.</summary>
        public string Reply { get; set; } = string.Empty;
        public string ReplyChoice { get; set; } = string.Empty;
        /// <summary>Jour du rendez-vous annoncé dans le message (null s'il est introuvable).</summary>
        public DateTime? AppointmentDay { get; set; }
        public string AppointmentDayText => AppointmentDay is DateTime d ? "RDV du " + d.ToString("dddd d MMMM yyyy", CultureInfo.GetCultureInfo("fr-FR")) : "Jour du RDV inconnu";

        /// <summary>Le lien reste valable 3 heures après le rendez-vous (comme sur le serveur et le service de réponse).</summary>
        public static string ReplyText(string choice, string answeredAtUtc, string appointment, DateTime now)
        {
            switch (choice)
            {
                case "Confirme":
                case "Annule":
                    var at = DateTimeOffset.TryParse(answeredAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                        ? $" le {date.ToLocalTime():dd/MM} à {date.ToLocalTime():HH:mm}" : string.Empty;
                    return (choice == "Annule" ? "❌ Annulé par le patient" : "✅ Confirmé par le patient") + at;
                case "Attente":
                    var expired = DateTime.TryParseExact(appointment, "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
                        && start.AddHours(3) < now;
                    return expired ? "⌛ Lien « Confirmer / Annuler » : pas de réponse" : "⏳ Lien « Confirmer / Annuler » : en attente de réponse";
                default:
                    return string.Empty;
            }
        }

        /// <summary>Date affichée calculée sur le poste (heure et format locaux), à partir de la date UTC enregistrée.</summary>
        public static MessageHistoryEntry From(HistoryRecord record)
        {
            var date = DateTimeOffset.Parse(record.CreatedAtUtc, CultureInfo.InvariantCulture).ToLocalTime();
            return new MessageHistoryEntry
            {
                Key = record.Key, Channel = record.Channel, Contact = record.Contact, Body = record.Body, Status = record.Status,
                CreatedAtLocal = date.DateTime, CreatedAt = date.ToString("g"),
                ProviderId = record.ProviderId, ProviderService = record.ProviderService,
                ReplyChoice = record.ReplyChoice, Reply = ReplyText(record.ReplyChoice, record.ReplyAtUtc, record.ReplyAppointment, DateTime.Now),
                AppointmentDay = AppointmentDayOf(record, date.DateTime)
            };
        }

        private static readonly string[] Months = { "janvier", "février", "mars", "avril", "mai", "juin", "juillet", "août", "septembre", "octobre", "novembre", "décembre" };

        /// <summary>
        /// Jour du RDV : celui enregistré à l'envoi, sinon celui du lien « Confirmer / Annuler », sinon la date écrite dans le
        /// message (« le 15/12/26 », « lundi 15 décembre 2026 ») pour les envois enregistrés avant. Une date antérieure à
        /// l'envoi n'est pas retenue (ce n'est pas celle du RDV).
        /// </summary>
        public static DateTime? AppointmentDayOf(HistoryRecord record, DateTime sentAt)
        {
            if (DateTime.TryParseExact(record.AppointmentDay, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var stored)) return stored;
            if (DateTime.TryParseExact(record.ReplyAppointment, "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var link)) return link.Date;
            var text = record.Channel == "Mail" ? System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(record.Body ?? "", "<[^>]+>", " ")) : record.Body ?? "";
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"\b(\d{1,2})/(\d{1,2})/(\d{4}|\d{2})\b"))
            {
                int d = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), mo = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), y = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
                if (y < 100) y += 2000;
                if (mo is >= 1 and <= 12 && d >= 1 && d <= DateTime.DaysInMonth(y, mo) && new DateTime(y, mo, d) >= sentAt.Date) return new DateTime(y, mo, d);
            }
            var longDate = System.Text.RegularExpressions.Regex.Match(text, @"\b(\d{1,2})\s+(" + string.Join("|", Months) + @")\s+(\d{4})\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (longDate.Success)
            {
                int d = int.Parse(longDate.Groups[1].Value, CultureInfo.InvariantCulture), y = int.Parse(longDate.Groups[3].Value, CultureInfo.InvariantCulture);
                int mo = Array.FindIndex(Months, x => string.Equals(x, longDate.Groups[2].Value, StringComparison.OrdinalIgnoreCase)) + 1;
                if (d >= 1 && d <= DateTime.DaysInMonth(y, mo) && new DateTime(y, mo, d) >= sentAt.Date) return new DateTime(y, mo, d);
            }
            return null;
        }
    }

    /// <summary>Historique des SMS et mails : sur le serveur pour tous les postes, ou local (tests, ancien historique).</summary>
    public interface IMessageHistory
    {
        Task<bool> ReserveAsync(PreparedMessage message);
        Task UpdateAsync(string key, string status, long? providerId = null);
        Task<HashSet<string>> LoadReservedKeysAsync();
        Task<int> ApplyReportAsync(MailDeliveryReport report, string smtpHost);
        Task<DateTimeOffset?> EarliestMailAsync(string smtpHost);
        Task<int> ImportAsync(IReadOnlyList<HistoryRecord> records, IReadOnlyList<HistoryReservationKey> reservations);
        Task<List<MessageHistoryEntry>> LoadAsync();
    }

    public static class MessageHistoryExtensions
    {
        public static HistoryReservation ToReservation(this PreparedMessage message) => new()
        {
            Key = message.Key, ReservationKeys = message.ReservationKeys.ToList(), Channel = message.Channel,
            Contact = message.Contact, Body = message.Body, ProviderService = message.ProviderService,
            AppointmentDay = message.AppointmentStart == default ? string.Empty : message.AppointmentStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        };

        /// <summary>Importe une archive EyeEmail (lue sur ce poste) dans l'historique.</summary>
        public static async Task<int> ImportEyeEmailAsync(this IMessageHistory history, string path)
            => await history.ImportAsync(await SmsMailHistoryStore.ReadEyeEmailAsync(path), Array.Empty<HistoryReservationKey>());
    }

    /// <summary>Historique dans un fichier SQLite de ce poste (ancien fonctionnement, conservé pour les tests et la migration).</summary>
    public sealed class MessageHistory : IMessageHistory
    {
        private readonly SmsMailHistoryStore _store;
        public MessageHistory(string path) => _store = new SmsMailHistoryStore(path);

        public SmsMailHistoryStore Store => _store;
        public Task<bool> ReserveAsync(PreparedMessage message) => _store.ReserveAsync(message.ToReservation());
        public Task UpdateAsync(string key, string status, long? providerId = null) => _store.UpdateAsync(key, status, providerId);
        public async Task<HashSet<string>> LoadReservedKeysAsync() => (await _store.LoadReservedKeysAsync()).ToHashSet();
        public Task<int> ApplyReportAsync(MailDeliveryReport report, string smtpHost) => _store.ApplyReportAsync(report.MessageKey, report.Recipient, report.Status, smtpHost);
        public Task<DateTimeOffset?> EarliestMailAsync(string smtpHost) => _store.EarliestMailAsync(smtpHost);
        public Task<int> ImportAsync(IReadOnlyList<HistoryRecord> records, IReadOnlyList<HistoryReservationKey> reservations) => _store.ImportAsync(records, reservations);
        public async Task<List<MessageHistoryEntry>> LoadAsync() => (await _store.LoadAsync()).Select(MessageHistoryEntry.From).ToList();
    }
}
