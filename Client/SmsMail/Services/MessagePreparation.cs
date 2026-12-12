using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using Client.SmsMail.Configuration;
using Client.SmsMail.Models;

namespace Client.SmsMail.Services
{
    public sealed class PreparedMessage
    {
        public bool Selected { get; set; } = true;
        public bool CanSend { get; set; } = true;
        public List<string> ReservationKeys { get; set; } = new();
        public string Channel { get; set; } = string.Empty;
        public string Contact { get; set; } = string.Empty;
        public string Family { get; set; } = string.Empty;
        public string PeopleDisplay { get; set; } = string.Empty;
        public string GroupingReason { get; set; } = string.Empty;
        public DateTime AppointmentStart { get; set; }
        /// <summary>Heures des rendez-vous regroupés quand elles diffèrent (« 13:00 / 16:30 »), sinon vide.</summary>
        public string AppointmentTimesText { get; set; } = string.Empty;
        public string AppointmentTimeDisplay => AppointmentTimesText.Length > 0 ? AppointmentTimesText : AppointmentStart.ToString("HH:mm", CultureInfo.InvariantCulture);
        public string TimeExplanation { get; set; } = string.Empty;
        public string ArrivalHint => CalendarStart == AppointmentStart ? string.Empty : "Arrivée " + CalendarStart.ToString("HH:mm", CultureInfo.InvariantCulture);
        public string BodyDisplay => Channel == "Mail" ? MailTextPreview.ForTable(Body, PeopleDisplay) : Body;
        public string CabinetDisplay { get; set; } = string.Empty;
        public string AddressDisplay { get; set; } = string.Empty;
        public string TableSummary => Channel != "Mail" || CalendarStart == default ? BodyDisplay
            : string.Join(Environment.NewLine, new[]
            {
                (Subject.StartsWith("[TEST]", StringComparison.Ordinal) ? "[TEST] " : string.Empty)
                    + CalendarStart.ToString("dddd dd/MM/yyyy · HH:mm", CultureInfo.GetCultureInfo("fr-FR")),
                CabinetDisplay, AddressDisplay
            }.Where(line => !string.IsNullOrWhiteSpace(line)));
        public string Subject { get; set; } = string.Empty;
        public string Body { get; set; } = string.Empty;
        public string Key { get; set; } = string.Empty;
        public string ProviderService { get; set; } = string.Empty;
        public bool IncludeCalendar { get; set; } = true;
        public bool CalendarIsBusy { get; set; } = true;
        public string CalendarSubject { get; set; } = string.Empty;
        public List<AlertConfiguration> CalendarAlarms { get; set; } = new();
        public DateTime CalendarStart { get; set; }
        public DateTime CalendarEnd { get; set; }
        public string CalendarTimeZone { get; set; } = "Europe/Paris";
        public string CalendarLocation { get; set; } = string.Empty;
        public string CalendarDescription { get; set; } = string.Empty;
        /// <summary>Plusieurs rendez-vous dans la même invitation ; vide : CalendarStart/CalendarEnd.</summary>
        public List<CalendarEvent> CalendarEvents { get; set; } = new();
        public string Status { get; set; } = "À envoyer";
        public string Metrics => Channel == "SMS" ? MessagePreparation.SmsMetrics(Body) : "HTML";
    }

    public static class MessagePreparation
    {
        public static string PreparationSignature(SmsMailSettings settings) => JsonSerializer.Serialize(new
        {
            settings.Cabinet, settings.CabinetAddress, settings.Subject, settings.SmsTemplate, settings.EmailTemplate,
            settings.AdjustReminderTimes, Rules = settings.ReminderTimeRules.Select(r => new { r.From, r.To }).ToArray(),
            settings.SmsMinimumFamilySize, settings.SmsOnlyWhenNoEmail, settings.UseEyeEmailFamilies, settings.FamilyDatabasePath,
            settings.AppointmentDurationMinutes, settings.CalendarTimeZone, settings.CalendarSubject,
            settings.SendCalendarInvites, settings.SendCalendarAlarms, settings.CalendarIsBusy,
            Alerts = settings.Alerts.Select(a => new { a.OffsetMinutes, a.Label }).ToArray(),
            settings.Sms.ServiceName, settings.Email.SmtpHost, settings.Email.FromAddress
        });

        public static string NormalizePhone(string value)
        {
            value = Regex.Replace((value ?? string.Empty).Split('(')[0], @"[\s.\-()]", "");
            if (value.StartsWith("00", StringComparison.Ordinal)) value = "+" + value.Substring(2);
            if (Regex.IsMatch(value, @"^0[67]\d{8}$")) value = "+33" + value.Substring(1);
            if (!Regex.IsMatch(value, @"^\+[1-9]\d{7,14}$")) return string.Empty;
            // A landline written in international form (+33 3…, 00352 2…) cannot receive SMS either.
            // Neighbouring countries: only their mobile ranges are accepted.
            foreach (var (country, mobile) in MobileRanges)
                if (value.StartsWith(country, StringComparison.Ordinal)) return Regex.IsMatch(value, mobile) ? value : string.Empty;
            return value;
        }

        private static readonly (string Country, string Mobile)[] MobileRanges =
        {
            ("+33", @"^\+33[67]\d{8}$"),          // France
            ("+352", @"^\+3526\d{8}$"),           // Luxembourg
            ("+49", @"^\+491[5-7]\d{8,9}$"),      // Allemagne
            ("+32", @"^\+324\d{8}$"),             // Belgique
            ("+41", @"^\+417[5-9]\d{7}$")         // Suisse
        };

        public static IEnumerable<string> Emails(string value)
        {
            foreach (Match match in Regex.Matches(value ?? string.Empty, @"[^\s<>;,()]+@[^\s<>;,()]+\.[^\s<>;,()]+"))
                if (MailAddress.TryCreate(match.Value, out var address)) yield return address.Address.ToLowerInvariant();
        }

        public static List<PreparedMessage> Prepare(IEnumerable<RdvInfo> appointments, DateTime date, SmsMailSettings settings, IReadOnlyList<RdvFamille>? preparedFamilies = null)
        {
            if (settings.SmsMinimumFamilySize < 1 || settings.SmsMinimumFamilySize > 3)
                throw new InvalidOperationException("Choisissez un seuil SMS de 1, 2 ou 3 personnes et plus.");
            var rdvs = appointments.Where(r => r.DateRDV.Date == date.Date && !r.IsCancelled).OrderBy(r => r.HeureRDV).ToList();
            var families = settings.UseEyeEmailFamilies ? (preparedFamilies?.ToList() ?? EyeEmailFamilyGrouping.Build(rdvs))
                : rdvs.Select(r => { var family = new RdvFamille(); family.RDVs.Add(r); return family; }).ToList();
            var originalTimes = families.SelectMany(f => f.RDVs).Distinct().ToDictionary(r => r, r => r.HeureRDV);
            // Family grouping and reservation keys retain the original data.
            // A clear remark takes priority, even when general time rules are disabled.
            var rules = settings.AdjustReminderTimes ? ReminderTimes.Validate(settings.ReminderTimeRules) : new();
            var decisions = new Dictionary<RdvInfo, ArrivalTimeDecision>();
            var copies = families.SelectMany(f => f.RDVs).Distinct().ToDictionary(r => r,
                r => JsonSerializer.Deserialize<RdvInfo>(JsonSerializer.Serialize(r))!);
            foreach (var pair in copies)
            {
                originalTimes[pair.Value] = originalTimes[pair.Key];
                var decision = RemarkArrivalTime.Resolve(pair.Key, rules);
                decisions[pair.Value] = decision;
                pair.Value.HeureRDV = decision.Time;
            }
            families = families.Select(f =>
            {
                var copy = new RdvFamille { Numero = f.Numero };
                foreach (var row in f.RDVs) copy.RDVs.Add(copies[row]);
                return copy;
            }).ToList();
            var familyNumber = new Dictionary<RdvInfo, int>();
            for (int i = 0; i < families.Count; i++) foreach (var row in families[i].RDVs) familyNumber[row] = i;
            var familyKeys = new Dictionary<RdvInfo, List<string>>();
            var mailRows = new List<(RdvInfo Rdv, string Contact)>();
            var smsRows = new List<(RdvInfo Rdv, string Contact)>();
            foreach (var family in families)
            {
                var emails = family.RDVs.SelectMany(r => Emails(r.Email).Concat(r.AdditionalEmails.SelectMany(Emails))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var phones = family.RDVs.SelectMany(r => new[] { NormalizePhone(r.Tel1), NormalizePhone(r.Tel2) }).Where(p => p.Length > 0).Distinct().ToList();
                foreach (var contact in emails) mailRows.AddRange(family.RDVs.Select(r => (r, contact)));
                // One destination per family. Prefer a valid Tel1, then Tel2;
                // patient order is stable even if appointment times change.
                var members = family.RDVs.OrderBy(r => r.Id).ThenBy(r => r.Nom, StringComparer.Ordinal)
                    .ThenBy(r => r.Prenom, StringComparer.Ordinal).ToList();
                var primary = members.Select(r => NormalizePhone(r.Tel1)).FirstOrDefault(p => p.Length > 0)
                    ?? members.Select(r => NormalizePhone(r.Tel2)).FirstOrDefault(p => p.Length > 0);
                var guards = phones.Select(p => ContactKey(date, "SMS", p))
                    .Concat(members.Where(r => r.Id > 0).Select(r => GuardKey(date, "patient", r.Id)))
                    .Concat(members.Where(r => r.ReferenceFamilyNumber > 0).Select(r => GuardKey(date, "family", r.ReferenceFamilyNumber)))
                    .Distinct().ToList();
                foreach (var member in members) familyKeys[member] = guards;
                var personCount = members.Select(r => r.Id > 0 ? "id:" + r.Id
                    : "name:" + (r.Nom ?? string.Empty).Trim() + "|" + (r.Prenom ?? string.Empty).Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                if (personCount >= settings.SmsMinimumFamilySize
                    && (!settings.SmsOnlyWhenNoEmail || emails.Count == 0) && primary != null)
                    smsRows.AddRange(family.RDVs.Select(r => (r, primary)));
            }
            var result = new List<PreparedMessage>();
            AddChannel("Mail", mailRows);
            AddChannel("SMS", smsRows);
            return result;

            void AddChannel(string channel, IEnumerable<(RdvInfo Rdv, string Contact)> contacts)
            {
                foreach (var group in contacts.GroupBy(x => x.Contact, StringComparer.OrdinalIgnoreCase))
                {
                    var people = group.Select(x => x.Rdv).Distinct().OrderBy(r => r.HeureRDV).ToList();
                    var body = Render(channel == "SMS" ? settings.SmsTemplate : settings.EmailTemplate, people, settings.Cabinet, channel == "Mail", settings.CabinetAddress);
                    if (channel == "SMS") body = SmsSafe(body);
                    // Stable across refreshes and template edits: an accepted reminder
                    // for this day/contact must not be submitted twice by accident.
                    var key = ContactKey(date, channel, group.Key);
                    result.Add(new PreparedMessage { Channel = channel, Contact = group.Key,
                        CanSend = people.All(r => !decisions[r].NeedsReview),
                        Selected = people.All(r => !decisions[r].NeedsReview),
                        Status = people.Any(r => decisions[r].NeedsReview) ? "À vérifier — remarque horaire ambiguë" : "À envoyer",
                        TimeExplanation = string.Join(Environment.NewLine, people.Where(r => decisions[r].NeedsReview || decisions[r].Time != originalTimes[r])
                            .Select(r => $"{r.Prenom} {r.Nom} : RDV {originalTimes[r]:HH:mm} → "
                                + (decisions[r].NeedsReview ? "à vérifier" : $"venue {decisions[r].Time:HH:mm}") + $" ({decisions[r].Reason})")),
                        Family = string.Join(", ", people.Select(r => $"{r.Prenom} {r.Nom}")),
                        GroupingReason = GroupingExplanation.Explain(people, r => familyNumber.TryGetValue(r, out var n) ? n : -1),
                        PeopleDisplay = string.Join(Environment.NewLine, people.OrderBy(r => originalTimes[r]).Select(r => $"{r.Prenom} {r.Nom}".Trim()).Distinct()),
                        AppointmentStart = date.Date + people.Min(r => originalTimes[r].TimeOfDay),
                        AppointmentTimesText = people.Select(r => originalTimes[r].TimeOfDay).Distinct().Count() > 1
                            ? string.Join(" / ", people.Select(r => originalTimes[r].TimeOfDay).Distinct().OrderBy(t => t).Select(t => t.ToString(@"hh\:mm"))) : string.Empty,
                        Subject = settings.Subject, Body = body, Key = key,
                        CabinetDisplay = settings.Cabinet, AddressDisplay = settings.CabinetAddress,
                        ReservationKeys = channel == "SMS" ? people.SelectMany(p => familyKeys[p]).Distinct().ToList() : new(),
                        ProviderService = channel == "SMS" ? settings.Sms.ServiceName : settings.Email.SmtpHost,
                        IncludeCalendar = settings.SendCalendarInvites,
                        CalendarIsBusy = settings.CalendarIsBusy,
                        CalendarSubject = settings.CalendarSubject,
                        CalendarAlarms = settings.SendCalendarAlarms ? settings.Alerts.Select(a => new AlertConfiguration { Label = a.Label, OffsetMinutes = a.OffsetMinutes }).ToList() : new(),
                        CalendarStart = date.Date + people.Min(r => r.HeureRDV.TimeOfDay),
                        CalendarEnd = date.Date + people.Max(r => r.HeureRDV.TimeOfDay) + TimeSpan.FromMinutes(Math.Clamp(settings.AppointmentDurationMinutes, 1, 480)),
                        CalendarTimeZone = settings.CalendarTimeZone,
                        CalendarLocation = settings.Cabinet + ", " + settings.CabinetAddress,
                        CalendarDescription = "Rappel de rendez-vous pour " + string.Join(", ", people.Select(r => $"{r.Prenom} {r.Nom}")) });
                }
            }
        }

        private static string ContactKey(DateTime day, string channel, string contact) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{day:yyyy-MM-dd}|{channel}|{contact}")));
        private static string GuardKey(DateTime day, string kind, int id) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{day:yyyy-MM-dd}|SMS|{kind}|{id}")));

        public static string Render(string template, IReadOnlyList<RdvInfo> people, string cabinet, bool html, string cabinetAddress = "")
        {
            if (people.Count == 0) return string.Empty;
            var culture = CultureInfo.GetCultureInfo("fr-FR");
            var first = people.OrderBy(r => r.HeureRDV).First();
            string Encode(string value) => html ? WebUtility.HtmlEncode(value) : value;
            var names = string.Join(", ", people.Select(r => r.Prenom).Distinct());
            var persons = string.Join("", people.Select(r => $"<li>{WebUtility.HtmlEncode($"{r.Prenom} {r.Nom}")} — {r.HeureRDV:HH:mm}</li>"));
            var differentTimes = people.Select(r => r.HeureRDV.TimeOfDay).Distinct().Count() > 1;
            var replacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["[ADRESSE_CABINET]"] = Encode(cabinetAddress), ["[PRENOMS]"] = Encode(names), ["[CABINET]"] = Encode(cabinet),
                ["[DATE_LONGUE]"] = first.DateRDV.ToString("dddd dd MMMM yyyy", culture),
                // SMS : année sur 2 chiffres (15/12/26), 2 caractères de moins à chaque message.
                ["[DATE]"] = first.DateRDV.ToString(html ? "dddd dd MMMM yyyy" : "dd/MM/yy", culture),
                ["[DatejourL]"] = first.DateRDV.ToString("d/MM/yyyy", culture),
                ["[DatejourC]"] = first.DateRDV.ToString("d/MM", culture),
                ["[HEURE]"] = Encode(Times(people, culture)),
                ["[LISTE_PERSONNES]"] = html ? persons : string.Join(", ", people.OrderBy(r => r.HeureRDV)
                    .Select(r => differentTimes ? $"{r.Prenom} {r.Nom} — {r.HeureRDV:HH:mm}" : $"{r.Prenom} {r.Nom}"))
            };
            return Regex.Replace(template, @"\[[A-Z_]+\]", m => replacements.TryGetValue(m.Value, out var value) ? value : m.Value, RegexOptions.IgnoreCase);
        }

        /// <summary>
        /// [HEURE] : l'heure commune, ou, pour des personnes regroupées à des heures différentes, l'heure de chacune
        /// (« 13:00 (Henri), 16:30 (Béatrice) »). Avant, seule la première heure était annoncée à tout le monde.
        /// </summary>
        public static string Times(IReadOnlyList<RdvInfo> people, CultureInfo culture)
        {
            var groups = people.GroupBy(r => r.HeureRDV.TimeOfDay).OrderBy(g => g.Key).ToList();
            if (groups.Count <= 1) return people.Count == 0 ? string.Empty : people.Min(r => r.HeureRDV).ToString("HH:mm", culture);
            return string.Join(", ", groups.Select(g => $"{g.First().HeureRDV.ToString("HH:mm", culture)} ({string.Join(", ", g.Select(r => r.Prenom).Distinct())})"));
        }

        public static string SmsMetrics(string text)
        {
            var (length, segments, unicode) = Measure(text);
            return $"{length} caractères · {segments} SMS · {(unicode ? "Unicode" : "GSM 7 bits")}";
        }

        /// <summary>Nombre de SMS (crédits) que coûte ce texte : 160 / 153 caractères en GSM 7 bits, 70 / 67 en Unicode.</summary>
        public static int SmsSegments(string text) => Measure(text).Segments;

        /// <summary>Coût en SMS (crédits) de messages : somme des SMS de chaque texte (les mails ne comptent pas).</summary>
        public static int SmsCost(IEnumerable<PreparedMessage> messages) => messages.Where(m => m.Channel == "SMS").Sum(m => SmsSegments(m.Body));

        // Lettres hors de l'alphabet SMS de base remplacées par leur équivalent sans accent (é, è, à, ù gardés : ils en font partie).
        // Sans cela, un seul « ê » ou « ç » faisait passer tout le SMS en Unicode : 70 caractères par crédit au lieu de 160.
        private static readonly Dictionary<char, string> SmsReplacements = new()
        {
            ['ê'] = "e", ['ë'] = "e", ['â'] = "a", ['á'] = "a", ['ã'] = "a", ['î'] = "i", ['ï'] = "i", ['í'] = "i",
            ['ô'] = "o", ['ó'] = "o", ['õ'] = "o", ['û'] = "u", ['ú'] = "u", ['ÿ'] = "y", ['ý'] = "y", ['ç'] = "c",
            ['œ'] = "oe", ['Œ'] = "OE", ['À'] = "A", ['Â'] = "A", ['Á'] = "A", ['Ã'] = "A", ['È'] = "E", ['Ê'] = "E", ['Ë'] = "E",
            ['Î'] = "I", ['Ï'] = "I", ['Í'] = "I", ['Ì'] = "I", ['Ô'] = "O", ['Ó'] = "O", ['Ò'] = "O", ['Õ'] = "O",
            ['Ù'] = "U", ['Û'] = "U", ['Ú'] = "U", ['Ÿ'] = "Y", ['Ý'] = "Y",
            ['’'] = "'", ['‘'] = "'", ['´'] = "'", ['`'] = "'", ['«'] = "\"", ['»'] = "\"", ['“'] = "\"", ['”'] = "\"", ['„'] = "\"",
            ['–'] = "-", ['—'] = "-", ['‑'] = "-", ['…'] = "...", ['\u00A0'] = " ", ['\u202F'] = " ", ['\u2009'] = " ", ['\t'] = " ",
        };

        /// <summary>Texte de SMS ramené à l'alphabet SMS de base quand c'est possible (accents, apostrophes et guillemets typographiques).</summary>
        public static string SmsSafe(string text)
        {
            if (string.IsNullOrEmpty(text)) return text ?? string.Empty;
            var builder = new StringBuilder(text.Length);
            foreach (var c in text) builder.Append(SmsReplacements.TryGetValue(c, out var r) ? r : c.ToString());
            return builder.ToString();
        }

        private static (int Length, int Segments, bool Unicode) Measure(string text)
        {
            // Mesuré tel qu'il partira : les accents sont convertis à l'envoi.
            text = SmsSafe(text ?? string.Empty);
            const string basic = "@£$¥èéùìòÇ\nØø\rÅåΔ_ΦΓΛΩΠΨΣΘΞÆæßÉ !\"#¤%&'()*+,-./0123456789:;<=>?¡ABCDEFGHIJKLMNOPQRSTUVWXYZÄÖÑÜ§¿abcdefghijklmnopqrstuvwxyzäöñüà";
            const string extended = "^{}\\[~]|€";
            bool unicode = text.Any(c => !basic.Contains(c) && !extended.Contains(c));
            int length = unicode ? text.Length : text.Sum(c => extended.Contains(c) ? 2 : 1);
            int single = unicode ? 70 : 160, multiple = unicode ? 67 : 153;
            int segments = length == 0 ? 0 : length <= single ? 1 : (int)Math.Ceiling(length / (double)multiple);
            return (length, segments, unicode);
        }
    }
}


