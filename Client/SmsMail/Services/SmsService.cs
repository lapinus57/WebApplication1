using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Client.SmsMail.Configuration;
using Client.SmsMail.Models;

namespace Client.SmsMail.Services
{
    public sealed class SmsService
    {
        private readonly HttpClient Http;
        private readonly SmsSettings _settings;
        public SmsService(SmsSettings settings, HttpClient? http = null)
        {
            _settings = settings;
            Http = http ?? SharedHttp;
        }
        private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(30) };
        private static readonly JsonSerializerOptions SerializerOptions = new()
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        public async Task<decimal> GetSmsBalanceAsync()
        {
            var settings = _settings;
            Validate();
            var timestamp = await Http.GetStringAsync(settings.TimeEndpoint).ConfigureAwait(false);
            timestamp = timestamp.Trim();

            var url = $"{settings.BalanceEndpoint}/{settings.ServiceName}";
            var signature = CreateSignature(settings, "GET", url, string.Empty, timestamp);

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            AddAuthenticationHeaders(request, settings, signature, timestamp);

            using var response = await Http.SendAsync(request).ConfigureAwait(false);
            var payload = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"[{response.StatusCode}] {payload}");
            }

            using var document = JsonDocument.Parse(payload);
            return document.RootElement.GetProperty("creditsLeft").GetDecimal();
        }

        public async Task<SmsApiResponse> SendSmsAsync(string phoneNumber, string message, DateTime? deferredDate = null)
        {
            var settings = _settings;
            Validate();

            var job = new SmsJob
            {
                Receivers = new[] { phoneNumber },
                Sender = settings.Sender,
                // Accents hors alphabet SMS convertis (sinon tout le SMS passe en Unicode et coûte 2 à 3 fois plus).
                Message = MessagePreparation.SmsSafe(message),
                NoStopClause = true,
                DifferedPeriod = deferredDate.HasValue
                    ? (int)Math.Round((deferredDate.Value.ToUniversalTime() - DateTime.UtcNow).TotalMinutes)
                    : null
            };

            var body = JsonSerializer.Serialize(job, SerializerOptions);
            var timestamp = (await Http.GetStringAsync(settings.TimeEndpoint).ConfigureAwait(false)).Trim();

            var url = $"{settings.BalanceEndpoint}/{settings.ServiceName}/jobs";
            var signature = CreateSignature(settings, "POST", url, body, timestamp);

            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };

            AddAuthenticationHeaders(request, settings, signature, timestamp);

            using var response = await Http.SendAsync(request).ConfigureAwait(false);
            var payload = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                // Une réponse 4xx d'OVH (crédits épuisés, clé refusée, numéro invalide…) est un refus net : le SMS n'est pas parti.
                if ((int)response.StatusCode is >= 400 and < 500) throw new SmsRefusedException((int)response.StatusCode, payload);
                throw new InvalidOperationException($"[{response.StatusCode}] {payload}");
            }

            var apiResponse = JsonSerializer.Deserialize<SmsApiResponse>(payload) ?? new SmsApiResponse();

            return apiResponse;
        }

        public async Task<SmsOutgoingResponse> GetSmsOutgoingAsync(long smsId)
        {
            var settings = _settings;
            Validate();
            var timestamp = (await Http.GetStringAsync(settings.TimeEndpoint).ConfigureAwait(false)).Trim();
            var url = $"{settings.BalanceEndpoint}/{settings.ServiceName}/outgoing/{smsId}";
            var signature = CreateSignature(settings, "GET", url, string.Empty, timestamp);

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            AddAuthenticationHeaders(request, settings, signature, timestamp);

            using var response = await Http.SendAsync(request).ConfigureAwait(false);
            var payload = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"[{response.StatusCode}] {payload}");
            }

            return JsonSerializer.Deserialize<SmsOutgoingResponse>(payload) ?? new SmsOutgoingResponse();
        }

        public void Validate()
        {
            if (string.IsNullOrWhiteSpace(_settings.ApplicationKey) || string.IsNullOrWhiteSpace(_settings.ApplicationSecret)
                || string.IsNullOrWhiteSpace(_settings.ConsumerKey) || string.IsNullOrWhiteSpace(_settings.ServiceName)
                || string.IsNullOrWhiteSpace(_settings.Sender))
                throw new InvalidOperationException("Complétez les paramètres du compte SMS OVH.");
            if (!Uri.TryCreate(_settings.BalanceEndpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme != "https"
                || !Uri.TryCreate(_settings.TimeEndpoint, UriKind.Absolute, out var time) || time.Scheme != "https")
                throw new InvalidOperationException("Les adresses API OVH doivent utiliser HTTPS.");
        }

        /// <summary>SMS envoyés (outgoing) puis en attente d'envoi (jobs) créés dans la période : identifiant, destinataire, date de création.</summary>
        public async Task<List<(long Id, string Receiver, DateTime CreatedUtc)>> SentBetweenAsync(DateTime fromUtc, DateTime toUtc, int max = 2000)
        {
            Validate();
            var found = new List<(long, string, DateTime)>();
            var query = "?creationDatetime.from=" + Uri.EscapeDataString(fromUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture))
                + "&creationDatetime.to=" + Uri.EscapeDataString(toUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture));
            foreach (var kind in new[] { "outgoing" + query, "jobs" })
            {
                var ids = JsonSerializer.Deserialize<long[]>(await SignedGetAsync($"{_settings.BalanceEndpoint}/{_settings.ServiceName}/{kind}").ConfigureAwait(false)) ?? Array.Empty<long>();
                if (ids.Length > max) throw new InvalidOperationException($"Trop de SMS chez OVH sur la période ({ids.Length}) : vérification impossible.");
                var path = kind.StartsWith("jobs", StringComparison.Ordinal) ? "jobs" : "outgoing";
                foreach (var id in ids)
                {
                    using var detail = JsonDocument.Parse(await SignedGetAsync($"{_settings.BalanceEndpoint}/{_settings.ServiceName}/{path}/{id}").ConfigureAwait(false));
                    var root = detail.RootElement;
                    var receiver = root.TryGetProperty("receiver", out var r) ? r.GetString() ?? "" : "";
                    var created = root.TryGetProperty("creationDatetime", out var c) && c.TryGetDateTimeOffset(out var at) ? at.UtcDateTime : DateTime.UtcNow;
                    found.Add((id, receiver, created));
                }
            }
            return found;
        }

        private async Task<string> SignedGetAsync(string url)
        {
            var timestamp = (await Http.GetStringAsync(_settings.TimeEndpoint).ConfigureAwait(false)).Trim();
            var signature = CreateSignature(_settings, "GET", url, string.Empty, timestamp);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            AddAuthenticationHeaders(request, _settings, signature, timestamp);
            using var response = await Http.SendAsync(request).ConfigureAwait(false);
            var payload = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"[{response.StatusCode}] {payload}");
            return payload;
        }

        private static string CreateSignature(SmsSettings settings, string method, string url, string body, string timestamp)
        {
            var toSign = $"{settings.ApplicationSecret}+{settings.ConsumerKey}+{method}+{url}+{body}+{timestamp}";
            return "$1$" + Sha1Hex(toSign);
        }

        private static void AddAuthenticationHeaders(HttpRequestMessage request, SmsSettings settings, string signature, string timestamp)
        {
            request.Headers.TryAddWithoutValidation("X-Ovh-Application", settings.ApplicationKey);
            request.Headers.TryAddWithoutValidation("X-Ovh-Consumer", settings.ConsumerKey);
            request.Headers.TryAddWithoutValidation("X-Ovh-Signature", signature);
            request.Headers.TryAddWithoutValidation("X-Ovh-Timestamp", timestamp);
        }

        private static string Sha1Hex(string text)
        {
            using var sha = SHA1.Create();
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", string.Empty).ToLowerInvariant();
        }
    }

    /// <summary>OVH a refusé l'envoi (réponse 4xx) : le SMS n'est pas parti, il peut être renvoyé une fois la cause réglée.</summary>
    public sealed class SmsRefusedException(int statusCode, string payload) : InvalidOperationException($"[{statusCode}] {payload}")
    {
        public int StatusCode { get; } = statusCode;
        /// <summary>Message d'OVH seul (champ « message » du JSON), sinon la réponse brute raccourcie.</summary>
        public string Reason
        {
            get
            {
                try { using var d = JsonDocument.Parse(payload); if (d.RootElement.TryGetProperty("message", out var m) && m.GetString() is { Length: > 0 } text) return text; }
                catch (JsonException) { }
                return payload.Length > 200 ? payload[..200] : payload;
            }
        }
        public bool NoCredits => Reason.Contains("credit", StringComparison.OrdinalIgnoreCase) || Reason.Contains("crédit", StringComparison.OrdinalIgnoreCase);
    }
}
