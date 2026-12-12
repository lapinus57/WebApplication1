using EyeChat.SmsMail;
using Client.SmsMail.Configuration;
using Client.SmsMail.Models;
using Client.SmsMail.Services;

static class RemarkAndPrintChecks
{
    public static async Task<int> RunAsync()
    {
        int count = 0;
        void Check(bool value, string name) { if (!value) throw new Exception(name); count++; }
        var day = new DateTime(2026, 10, 30);
        var person = new RdvInfo { Id = 700, Nom = "Exemple", Prenom = "Alice", DateRDV = day,
            HeureRDV = day.AddHours(16).AddMinutes(45), Tel1 = "0612345678", Email = "example@example.com" };
        var rules = new Dictionary<TimeSpan, TimeSpan> { [new(16, 45, 0)] = new(16, 35, 0), [new(16, 0, 0)] = new(15, 50, 0) };
        foreach (var remark in new[] { "j'ai dit de venir à 16h00", "J’AI DIT DE VENIR À 16H00", "arriver à 16:00", "Convoquée à 16h", "arrivée pour 16 heures", "venir à 16h00 au lieu de 16h45", "se présenter à 16h00" })
        {
            person.Remarque = remark;
            var decision = RemarkArrivalTime.Resolve(person, rules);
            Check(!decision.NeedsReview && decision.Time == day.AddHours(16), "Explicit instruction takes priority without cascading: " + remark);
        }
        foreach (var remark in new[] { "appel à 16h00", "venir avec les lunettes", "ne pas venir à jeun", "" })
        {
            person.Remarque = remark;
            var decision = RemarkArrivalTime.Resolve(person, rules);
            Check(!decision.NeedsReview && decision.Time == day.AddHours(16).AddMinutes(35), "Unrelated remark retains general rule: " + remark);
        }
        foreach (var remark in new[] { "ne pas venir à 16h00", "venir à 16h00 ou 16h30", "venir vers 16h00", "venir à 25h00", "venir à 16h65", "venir à 16h00 ?", "venir demain à 16h00", "venir le 31/10 à 16h00", "venir à 16h00. arrivée à 15h00", "venir à 16h00, appel à 15h00", "venir à 16h001", "venir à 16h00 au lieu de 17h00", "venir à 16h00 le 31", "souhaite venir à 16h00", "venir à 16 heures et demie", "venir à 16h moins le quart", "venir à 16h et 30", "venir à 16htrente", "venir à 16h00:30", "venir à 4h PM", "venir à 16h + 30 minutes", "venir à 16h et vingt" })
        {
            person.Remarque = remark;
            var decision = RemarkArrivalTime.Resolve(person, rules);
            Check(decision.NeedsReview && decision.Time == person.HeureRDV, "Ambiguous remark cannot silently adjust time: " + remark);
        }
        var settings = new SmsMailSettings { SmsOnlyWhenNoEmail = false, UseEyeEmailFamilies = false };
        person.Remarque = "";
        var baseline = MessagePreparation.Prepare(new[] { person }, day, settings);
        person.Remarque = "j'ai dit de venir à 16h00";
        var messages = MessagePreparation.Prepare(new[] { person }, day, settings);
        Check(messages.Count == 2 && messages.All(m => m.Body.Contains("16:00") && !m.Body.Contains("16:45")), "Mail and SMS announce remark time with general rules disabled");
        Check(messages.All(m => m.AppointmentTimeDisplay == "16:45" && m.ArrivalHint == "Arrivée 16:00"), "Table keeps original time and labels arrival");
        Check(messages.All(m => m.CanSend && m.Selected && m.TimeExplanation.Contains("Remarque")), "Clear adjustment is sendable and explained");
        Check(messages.Select(m => m.Key).SequenceEqual(baseline.Select(m => m.Key)), "Remark cannot bypass duplicate keys");
        Check(messages.Single(m => m.Channel == "SMS").ReservationKeys.SequenceEqual(baseline.Single(m => m.Channel == "SMS").ReservationKeys), "Family guards survive remark adjustment");
        Check(person.HeureRDV == day.AddHours(16).AddMinutes(45), "Input appointment remains unchanged");
        Check(CalendarInvitation.Create(messages.Single(m => m.Channel == "Mail"), "cabinet@example.com").Contains("DTSTART:20261030T150000Z"), "ICS matches announced Paris winter time");
        person.Remarque = "venir à 16h00 ou 16h30";
        var blocked = MessagePreparation.Prepare(new[] { person }, day, settings);
        Check(blocked.All(m => !m.CanSend && !m.Selected && m.Status.Contains("vérifier")), "Ambiguous time blocks both channels");
        foreach (var message in blocked) message.Selected = true;
        Check(MessageSelection.ForSending(blocked).Count == 0, "Checking a blocked message cannot send it");
        var second = new RdvInfo { Id = 701, Nom = "Exemple", Prenom = "Bob", DateRDV = day, HeureRDV = day.AddHours(17), Email = person.Email, Tel1 = person.Tel1 };
        Check(MessagePreparation.Prepare(new[] { second, person }, day, settings).All(m => !m.CanSend), "An ambiguous family member blocks the entire grouped message");

        messages[0].Contact = "<img src='https://example.com/track'>";
        var prepared = MessageExportReport.PreparedSheet(messages);
        Check(prepared.Rows.All(r => r[0] == "16:45" && r[1] == "16:00"), "Export separates scheduled and announced times");
        Check(prepared.Rows.Any(r => r[4] == "<img src='https://example.com/track'>"), "Export keeps imported text as plain text");
        Check(prepared.Headers.Count == prepared.Rows[0].Count, "Every export row fills every column");
        var entries = new List<MessageHistoryEntry>
        {
            new() { Channel = "Mail", Contact = "a@example.com", CreatedAtLocal = day, AppointmentDay = day, CreatedAt = "30/10/2026 00:00", Body = "<p>Bonjour</p><img src='https://example.com/track'><script>alert(1)</script>", Status = "Accepté" },
            new() { Channel = "SMS", Contact = "+33612345678", CreatedAtLocal = day.AddHours(-30), AppointmentDay = day, CreatedAt = "30/10/2026 23:59", Body = "Rappel <test>", Status = "Livré" },
            new() { Channel = "Mail", Contact = "previous@example.com", CreatedAtLocal = day.AddHours(-2), AppointmentDay = day.AddDays(-1), Body = "HIER" },
            new() { Channel = "SMS", Contact = "next", CreatedAtLocal = day.AddHours(-3), AppointmentDay = day.AddDays(1), Body = "DEMAIN" }
        };
        Check(MessageExportReport.FilterHistory(entries, day, "", "").Count == 2, "Day filter uses the appointment day, not the sending day");
        Check(MessageExportReport.FilterHistory(entries, day, "Mail", " A@EXAMPLE ").Count == 1, "History combines day, channel and search");
        Check(MessageExportReport.FilterHistory(entries, null, "", "").Count == 4, "Clearing day restores all entries");
        var report = MessageExportReport.HistorySheet(entries, day);
        var reportText = string.Join("\n", report.Rows.SelectMany(r => r));
        Check(report.Rows.Count == 2 && !reportText.Contains("HIER") && !reportText.Contains("DEMAIN"), "History export enforces selected day independently");
        Check(reportText.Contains("Bonjour") && !reportText.Contains("<script") && !reportText.Contains("<img") && !reportText.Contains("https://example.com"), "Mail export contains readable text and no active resources");
        Check(reportText.Contains("Rappel <test>") && reportText.Contains("Livr"), "SMS body and status preserved");

        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        try
        {
            var history = new MessageHistory(path);
            await history.ReserveAsync(messages[0]);
            var entry = (await history.LoadAsync()).Single();
            Check(entry.CreatedAtLocal.HasValue && Math.Abs((entry.CreatedAtLocal.Value - DateTime.Now).TotalSeconds) < 30, "Existing UTC history timestamps load as typed local dates");
            Check(entry.AppointmentDay == messages[0].AppointmentStart.Date, "Appointment day stored with the sent message");
            Check(MessageExportReport.FilterHistory(new[] { entry }, entry.AppointmentDay!.Value, "", "").Count == 1, "Persisted entry is printable without parsing localized display text");
            var sent = new DateTime(2026, 12, 12, 10, 0, 0);
            Check(MessageHistoryEntry.AppointmentDayOf(new HistoryRecord { Channel = "SMS", Body = "Bonjour Ana, RDV le 15/12/2026 à 08:00." }, sent) == new DateTime(2026, 12, 15)
                && MessageHistoryEntry.AppointmentDayOf(new HistoryRecord { Channel = "SMS", Body = "RDV le 15/12/26 à 08:00." }, sent) == new DateTime(2026, 12, 15)
                && MessageHistoryEntry.AppointmentDayOf(new HistoryRecord { Channel = "Mail", Body = "<p>le <b>mardi 15 décembre 2026</b></p>" }, sent) == new DateTime(2026, 12, 15)
                && MessageHistoryEntry.AppointmentDayOf(new HistoryRecord { Channel = "SMS", Body = "Né le 01/02/1950, RDV le 15/12/26" }, sent) == new DateTime(2026, 12, 15)
                && MessageHistoryEntry.AppointmentDayOf(new HistoryRecord { Channel = "SMS", Body = "Sans date" }, sent) == null,
                "Older entries: appointment day read from the message text");
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); File.Delete(path); }
        return count;
    }
}
