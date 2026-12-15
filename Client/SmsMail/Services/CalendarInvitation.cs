using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Mail;
using System.Text;
using Client.SmsMail.Models;

namespace Client.SmsMail.Services
{
    /// <summary>Un rendez-vous de l'invitation (la fiche famille en met un par rendez-vous à venir).</summary>
    public sealed class CalendarEvent
    {
        public DateTime Start { get; set; }
        public DateTime End { get; set; }
        public string Subject { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        /// <summary>Identifiant stable (même famille, même jour) : l'agenda met à jour l'événement au lieu de le doubler.</summary>
        public string Uid { get; set; } = string.Empty;
        /// <summary>Numéro de version : un envoi plus récent remplace le précédent dans l'agenda.</summary>
        public int Sequence { get; set; }
        /// <summary>Jour annulé (RDV déplacé ou supprimé depuis l'envoi précédent) : retiré de l'agenda du patient.</summary>
        public bool Cancelled { get; set; }
    }

    public static class CalendarInvitation
    {
        public static string Create(PreparedMessage prepared, string organizer)
        {
            var from = new MailAddress(organizer).Address;
            var attendee = new MailAddress(prepared.Contact).Address;
            var zone = TimeZoneInfo.FindSystemTimeZoneById(prepared.CalendarTimeZone);
            DateTime ToUtc(DateTime time)
            {
                time = DateTime.SpecifyKind(time, DateTimeKind.Unspecified);
                if (zone.IsInvalidTime(time)) throw new InvalidOperationException("L'heure du rendez-vous n'existe pas dans le fuseau sélectionné (changement d'heure).");
                return TimeZoneInfo.ConvertTimeToUtc(time, zone);
            }
            string Stamp(DateTime value) => value.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
            var result = new StringBuilder();
            void Line(string value)
            {
                // RFC 5545: at most 75 UTF-8 octets per physical line. Never
                // split a Unicode scalar; continuation whitespace counts too.
                int bytes = 0;
                foreach (var rune in value.EnumerateRunes())
                {
                    int width = rune.Utf8SequenceLength;
                    if (bytes + width > 75) { result.Append("\r\n "); bytes = 1; }
                    result.Append(rune.ToString()); bytes += width;
                }
                result.Append("\r\n");
            }
            Line("BEGIN:VCALENDAR");
            Line("PRODID:-//EyeChat//Rappels de rendez-vous//FR");
            Line("VERSION:2.0"); Line("CALSCALE:GREGORIAN"); Line("METHOD:PUBLISH");
            // Un seul rendez-vous (rappel du jour) ou plusieurs (fiche famille) : un VEVENT chacun.
            var events = prepared.CalendarEvents.Count > 0 ? prepared.CalendarEvents
                : new List<CalendarEvent> { new() { Start = prepared.CalendarStart, End = prepared.CalendarEnd,
                    Subject = string.IsNullOrWhiteSpace(prepared.CalendarSubject) ? prepared.Subject : prepared.CalendarSubject,
                    Description = prepared.CalendarDescription } };
            for (int i = 0; i < events.Count; i++)
            {
                var ev = events[i];
                var start = ToUtc(ev.Start);
                var end = ToUtc(ev.End);
                if (end <= start) throw new InvalidOperationException("La fin du rendez-vous doit suivre son début.");
                Line("BEGIN:VEVENT");
                Line("UID:" + (ev.Uid.Length > 0 ? Escape(ev.Uid) + "@eyechat.local"
                    : Escape(prepared.Key) + (events.Count > 1 ? "-" + (i + 1).ToString(CultureInfo.InvariantCulture) : "") + "@eyechaT.local"));
                Line("DTSTAMP:" + Stamp(DateTime.UtcNow));
                Line("DTSTART:" + Stamp(start)); Line("DTEND:" + Stamp(end));
                Line("SUMMARY:" + Escape(ev.Subject));
                Line("DESCRIPTION:" + Escape(ev.Description));
                Line("LOCATION:" + Escape(prepared.CalendarLocation));
                Line("ORGANIZER:mailto:" + from);
                Line("ATTENDEE;ROLE=REQ-PARTICIPANT;RSVP=FALSE:mailto:" + attendee);
                Line("SEQUENCE:" + ev.Sequence.ToString(CultureInfo.InvariantCulture)); Line("STATUS:" + (ev.Cancelled ? "CANCELLED" : "CONFIRMED")); Line("TRANSP:" + (prepared.CalendarIsBusy ? "OPAQUE" : "TRANSPARENT"));
                foreach (var alarm in ev.Cancelled ? new List<AlertConfiguration>() : prepared.CalendarAlarms)
                {
                    if (alarm.OffsetMinutes < 0 || alarm.OffsetMinutes > 525600) throw new InvalidOperationException("Une alerte calendrier doit être comprise entre 0 et 525600 minutes avant le rendez-vous.");
                    Line("BEGIN:VALARM"); Line("TRIGGER:-PT" + alarm.OffsetMinutes.ToString(CultureInfo.InvariantCulture) + "M");
                    Line("ACTION:DISPLAY"); Line("DESCRIPTION:" + Escape(alarm.Label)); Line("END:VALARM");
                }
                Line("END:VEVENT");
            }
            Line("END:VCALENDAR");
            return result.ToString();
        }

        private static string Escape(string value) => value.Replace("\\", "\\\\").Replace("\r\n", "\n")
            .Replace("\r", "\n").Replace("\n", "\\n").Replace(";", "\\;").Replace(",", "\\,");
    }
}

