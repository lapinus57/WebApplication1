using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;

namespace Client.SmsMail.Services
{
    /// <summary>Patient trouvé par la recherche de la fiche famille (nom, prénom ou date de naissance).</summary>
    public sealed class FamilyCardCandidate
    {
        public int PatientId { get; set; }
        public string Name { get; set; } = "";
        public DateTime? BirthDate { get; set; }
        public string City { get; set; } = "";
        /// <summary>Nombre de personnes de sa famille (1 s'il n'est dans aucune famille).</summary>
        public int FamilySize { get; set; } = 1;
        /// <summary>Téléphones connus (« 06 12 34 56 78 · portable »), portables d'abord : pour le message individuel.</summary>
        public List<string> Phones { get; set; } = new();
        public string Display => Name + (BirthDate.HasValue ? $" · né(e) le {BirthDate:dd/MM/yyyy}" : "") + (City.Length > 0 ? $" · {City}" : "")
            + (FamilySize > 1 ? $" · famille de {FamilySize}" : "");
    }

    public sealed class FamilyCardMember
    {
        public int PatientId { get; set; }
        /// <summary>Civilité (Madame, Monsieur…), nom et prénom séparés : la fiche écrit « Madame WINCKEL Sandra ».</summary>
        public string Title { get; set; } = "";
        public string LastName { get; set; } = "";
        public string FirstName { get; set; } = "";
        public string Name { get; set; } = "";
        public DateTime? BirthDate { get; set; }
    }

    public sealed class FamilyCardAppointment
    {
        public int PatientId { get; set; }
        public string Name { get; set; } = "";
        public DateTime Start { get; set; }
    }

    /// <summary>Fiche des rendez-vous à venir d'une famille, préparée par le serveur (familles + agenda).</summary>
    /// <summary>
    /// Textes et mise en page de la fiche RDV, réglés sur le serveur (administration → Fiche RDV). Les valeurs par défaut
    /// reproduisent la fiche imprimée par StudioV.
    /// </summary>
    public sealed class FamilyCardLayout
    {
        public string IntroOne { get; set; } = "Votre prochain rendez-vous est fixé au :";
        public string IntroMany { get; set; } = "Vos prochains rendez-vous sont fixés au :";
        public string NoAppointment { get; set; } = "Aucun rendez-vous à venir.";
        public string Note { get; set; } = "En cas d'empêchement, merci de nous prévenir le plus rapidement possible.";
        /// <summary>Ajouté à la note dans le mail.</summary>
        public string MailNote { get; set; } = "Ce message est envoyé automatiquement.";
        /// <summary>Objet du mail : {titre} (« Rendez-vous de la famille » ou « Votre prochain rendez-vous »), {cabinet}.</summary>
        public string MailSubject { get; set; } = "{titre} — {cabinet}";
        /// <summary>« Pour Jacques, Lucie et Jeanne » sous chaque date quand la fiche concerne plusieurs personnes.</summary>
        public bool ShowForNames { get; set; } = true;
        /// <summary>Taille du texte en pourcentage (100 = comme StudioV).</summary>
        public int FontScalePercent { get; set; } = 100;
        public double MarginTopMm { get; set; } = 12;
        public double MarginSideMm { get; set; } = 12.5;

        public FamilyCardLayout Normalized() => new()
        {
            IntroOne = Text(IntroOne, 200), IntroMany = Text(IntroMany, 200), NoAppointment = Text(NoAppointment, 200),
            Note = Text(Note, 400), MailNote = Text(MailNote, 400), MailSubject = Text(MailSubject, 200),
            ShowForNames = ShowForNames,
            FontScalePercent = Math.Clamp(FontScalePercent, 60, 160),
            MarginTopMm = Math.Clamp(MarginTopMm, 0, 40), MarginSideMm = Math.Clamp(MarginSideMm, 0, 40),
        };

        private static string Text(string? value, int max) => (value ?? "").Trim() is var t && t.Length > max ? t[..max] : (value ?? "").Trim();
    }

    public sealed class FamilyCard
    {
        /// <summary>Textes et mise en page réglés sur le serveur.</summary>
        public FamilyCardLayout Layout { get; set; } = new();
        public string Cabinet { get; set; } = "";
        public string CabinetAddress { get; set; } = "";
        public string Specialty { get; set; } = "";
        public string Phone { get; set; } = "";
        public string Fax { get; set; } = "";
        public string Contact { get; set; } = "";
        public int PatientId { get; set; }
        public DateTime GeneratedAt { get; set; }
        public List<FamilyCardMember> Members { get; set; } = new();
        public List<FamilyCardAppointment> Appointments { get; set; } = new();
        /// <summary>Adresses mail connues des membres, pour proposer l'envoi.</summary>
        public List<string> Emails { get; set; } = new();
    }

    /// <summary>
    /// Mise en page de la fiche (impression A4 et mail), la même sur le poste et sur le serveur, dans le style de la fiche de
    /// rendez-vous du cabinet : en-tête du cabinet à gauche, patient(s) à droite, puis les rendez-vous en gras.
    /// </summary>
    public static class FamilyCardDocument
    {
        private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");
        /// <summary>Échappe seulement les caractères spéciaux du HTML : les accents restent lisibles (mail, source de la page).</summary>
        private static string E(string? text) => (text ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

        /// <summary>La fiche sans certaines personnes (retirées à la main) : ni dans l'en-tête, ni dans les rendez-vous.</summary>
        public static FamilyCard Without(FamilyCard card, IEnumerable<int>? excluded)
        {
            var removed = (excluded ?? Array.Empty<int>()).ToHashSet();
            if (removed.Count == 0) return card;
            return new FamilyCard
            {
                Cabinet = card.Cabinet, CabinetAddress = card.CabinetAddress, Specialty = card.Specialty, Phone = card.Phone, Fax = card.Fax,
                Contact = card.Contact, PatientId = card.PatientId, GeneratedAt = card.GeneratedAt, Emails = card.Emails,
                Members = card.Members.Where(m => !removed.Contains(m.PatientId)).ToList(),
                Appointments = card.Appointments.Where(a => !removed.Contains(a.PatientId)).ToList(),
            };
        }

        public static string Title(FamilyCard card) => card.Members.Count > 1 ? "Rendez-vous de la famille" : "Votre prochain rendez-vous";

        /// <summary>« Mme » → « Madame », « M. » → « Monsieur »… ; une civilité inconnue est gardée telle quelle.</summary>
        public static string Civility(string? title)
        {
            var t = (title ?? "").Trim().TrimEnd('.').ToUpperInvariant();
            return t switch
            {
                "MME" or "MADAME" or "MRS" => "Madame",
                "M" or "MR" or "MONSIEUR" => "Monsieur",
                "MLLE" or "MADEMOISELLE" => "Mademoiselle",
                "" => "",
                _ => (title ?? "").Trim(),
            };
        }

        /// <summary>« Madame WINCKEL Sandra » (ou le nom tel qu'il est connu).</summary>
        public static string Addressee(FamilyCardMember m)
        {
            var name = m.LastName.Length > 0 || m.FirstName.Length > 0 ? $"{m.LastName.ToUpper(Fr)} {m.FirstName}".Trim() : m.Name;
            var civility = Civility(m.Title);
            return civility.Length > 0 ? civility + " " + name : name;
        }

        /// <summary>Le prénom ; si deux membres ont le même prénom, le prénom et le nom.</summary>
        private static string DisplayFirstName(FamilyCardMember m, IReadOnlyList<FamilyCardMember> all)
        {
            var first = m.FirstName.Length > 0 ? m.FirstName : m.Name;
            return all.Count(o => string.Equals(o.FirstName, m.FirstName, StringComparison.OrdinalIgnoreCase)) > 1 && m.LastName.Length > 0
                ? $"{first} {m.LastName.ToUpper(Fr)}" : first;
        }

        /// <summary>« Jacques », « Jacques et Lucie », « Jacques, Lucie et Jeanne ».</summary>
        public static string JoinNames(IReadOnlyList<string> names)
            => names.Count <= 1 ? names.FirstOrDefault() ?? "" : string.Join(", ", names.Take(names.Count - 1)) + " et " + names[^1];

        /// <summary>« 37, Rue de la République, 57 320 BOUZONVILLE » → rue, puis code postal et ville.</summary>
        public static List<string> AddressLines(string address)
        {
            var m = System.Text.RegularExpressions.Regex.Match(address ?? "", @"^(?<street>.*?)[,\s]+(?<city>\d{2}\s?\d{3}\s+.+)$");
            return (m.Success ? new[] { m.Groups["street"].Value, m.Groups["city"].Value } : new[] { address ?? "" })
                .Select(x => x.Trim().TrimEnd(',')).Where(x => x.Length > 0).ToList();
        }

        /// <summary>Objet du mail de la fiche.</summary>
        public static string MailSubject(FamilyCard card)
        {
            var subject = (card.Layout ?? new FamilyCardLayout()).Normalized().MailSubject;
            if (subject.Length == 0) subject = "{titre} — {cabinet}";
            return subject.Replace("{titre}", Title(card), StringComparison.OrdinalIgnoreCase).Replace("{cabinet}", card.Cabinet, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Lien « Ajouter à mon agenda » (Google Agenda, s'ouvre aussi sur téléphone) ; sans nom de patient dans l'adresse.
        /// L'invitation .ics jointe au mail sert aux autres agendas (Outlook, iPhone).</summary>
        public static string CalendarLink(FamilyCard card, DateTime first, DateTime last, int durationMinutes = 30)
        {
            var paris = TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");
            string U(DateTime t) => TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(t, DateTimeKind.Unspecified), paris).ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
            var cabinet = card.Cabinet.Length > 0 ? card.Cabinet : "cabinet";
            var location = string.Join(", ", new[] { card.Cabinet, card.CabinetAddress.Replace("\r", " ").Replace("\n", " ") }.Where(x => !string.IsNullOrWhiteSpace(x)));
            return "https://calendar.google.com/calendar/render?action=TEMPLATE"
                + "&text=" + Uri.EscapeDataString("Rendez-vous — " + cabinet)
                + "&dates=" + U(first) + "/" + U(last.AddMinutes(Math.Clamp(durationMinutes, 1, 480)))
                + "&location=" + Uri.EscapeDataString(location)
                + "&ctz=Europe/Paris";
        }

        public static string Html(FamilyCard card, bool forMail = false)
        {
            var layout = (card.Layout ?? new FamilyCardLayout()).Normalized();
            var k = layout.FontScalePercent / 100.0;
            string Pt(double size) => (size * k).ToString("0.##", CultureInfo.InvariantCulture) + "pt";
            string Mm(double size) => size.ToString("0.##", CultureInfo.InvariantCulture) + "mm";
            var sb = new StringBuilder();
            sb.Append("<!DOCTYPE html><html lang=\"fr\"><head><meta charset=\"utf-8\"><title>").Append(E(Title(card))).Append("</title><style>")
              // Mesures relevées sur la fiche imprimée par StudioV (A4) : marges 12,5 mm, tailles en points (réglables : Fiche RDV).
              // Fond blanc et thème clair forcés : en thème sombre, l'aperçu était noir avec le texte invisible.
              .Append("@page{size:A4;margin:0}html{background:#fff;color-scheme:light}")
              .Append("body{font-family:Arial,Helvetica,sans-serif;color:#000;background:#fff;margin:0;padding:").Append(Mm(layout.MarginTopMm)).Append(' ').Append(Mm(layout.MarginSideMm))
              .Append(";font-size:").Append(Pt(11)).Append(";line-height:1.25;max-width:185mm}")
              .Append(".head{display:flex;justify-content:space-between;align-items:flex-start;gap:6mm;padding-bottom:2mm;border-bottom:1px solid #d0d0d0}")
              .Append(".cab b{display:block;font-size:").Append(Pt(14)).Append("}.cab .spe,.cab .adr{width:62mm;border-bottom:1px solid #000;padding-bottom:0.5mm;margin-bottom:1.2mm}")
              .Append(".cab .spe{font-size:").Append(Pt(12)).Append("}.cab .adr{font-style:italic;font-size:").Append(Pt(11)).Append('}')
              .Append(".cab .tel{font-style:italic;font-weight:700;font-size:").Append(Pt(11)).Append("}.to{font-weight:700;font-size:").Append(Pt(12.5)).Append(";text-align:right}.to div+div{margin-top:1mm}")
              .Append(".intro{font-size:").Append(Pt(14)).Append(";margin:3mm 0 2mm 3mm}.rdv{display:flex;flex-wrap:nowrap;align-items:baseline;gap:6mm;margin:2mm 0 1mm 21mm;font-size:").Append(Pt(15)).Append(";white-space:nowrap}")
              .Append(".rdv .d{font-weight:700;min-width:72mm}.rdv .h b{font-weight:700}.for{margin:0 0 2mm 25mm;font-size:").Append(Pt(12)).Append('}')
              .Append(".none{margin:2.5mm 0 2.5mm 25mm;font-size:").Append(Pt(13)).Append("}.note{font-style:italic;font-size:").Append(Pt(11)).Append(";margin:3.5mm 0 0 3mm;padding-bottom:3mm;border-bottom:1px solid #d0d0d0}")
              .Append(".cal{margin:0 0 2mm 25mm;font-size:").Append(Pt(11)).Append("}.cal a{color:#1a5fb4}")
              .Append("@media print{body{max-width:none}}</style></head><body>");

            // En-tête : cabinet à gauche, patient(s) à droite.
            var address = AddressLines(card.CabinetAddress);
            sb.Append("<div class=\"head\"><div class=\"cab\"><b>").Append(E(card.Cabinet)).Append("</b>");
            if (card.Specialty.Length > 0) sb.Append("<div class=\"spe\">").Append(E(card.Specialty)).Append("</div>");
            if (address.Count > 0) sb.Append("<div class=\"adr\">").Append(string.Join("<br>", address.Select(E))).Append("</div>");
            var lines = new List<string>();
            if (card.Phone.Length > 0) lines.Add("TEL : " + E(card.Phone));
            if (card.Fax.Length > 0) lines.Add("FAX : " + E(card.Fax));
            if (card.Contact.Length > 0) lines.Add("CONTACT RDV : " + E(card.Contact));
            if (lines.Count > 0) sb.Append("<div class=\"tel\">").Append(string.Join("<br>", lines)).Append("</div>");
            sb.Append("</div><div class=\"to\">");
            foreach (var m in card.Members) sb.Append("<div>").Append(E(Addressee(m))).Append("</div>");
            sb.Append("</div></div>");

            var upcoming = card.Appointments.OrderBy(a => a.Start).ThenBy(a => a.Name).ToList();
            var many = card.Members.Count > 1;
            sb.Append("<div class=\"intro\">").Append(E(upcoming.Count > 1 ? layout.IntroMany : layout.IntroOne)).Append("</div>");
            if (upcoming.Count == 0) sb.Append("<div class=\"none\">").Append(E(layout.NoAppointment)).Append("</div>");
            // Même jour : une seule ligne à la première heure (la famille vient ensemble), puis « Pour Jacques, Lucie et Jeanne ».
            foreach (var slot in upcoming.GroupBy(a => a.Start.Date))
            {
                var first = slot.Min(a => a.Start);
                sb.Append("<div class=\"rdv\"><span class=\"d\">").Append(E(first.ToString("dddd d MMMM yyyy", Fr))).Append("</span>")
                  .Append("<span class=\"h\">à : <b>").Append(first.ToString("HH:mm", Fr)).Append(" heures</b></span></div>");
                if (many && layout.ShowForNames)
                {
                    var names = slot.OrderBy(a => a.Start).ThenBy(a => card.Members.FindIndex(m => m.PatientId == a.PatientId) is var i && i >= 0 ? i : int.MaxValue)
                        .Select(a => card.Members.FirstOrDefault(m => m.PatientId == a.PatientId) is { } m ? DisplayFirstName(m, card.Members) : a.Name)
                        .Distinct().ToList();
                    sb.Append("<div class=\"for\">Pour ").Append(E(JoinNames(names))).Append("</div>");
                }
                if (forMail) sb.Append("<div class=\"cal\"><a href=\"").Append(E(CalendarLink(card, first, slot.Max(a => a.Start))))
                    .Append("\">Ajouter à mon agenda</a></div>");
            }
            sb.Append("<div class=\"note\">").Append(E(layout.Note))
              .Append(forMail && layout.MailNote.Length > 0 ? " " + E(layout.MailNote) : "").Append("</div></body></html>");
            return sb.ToString();
        }
    }
}
