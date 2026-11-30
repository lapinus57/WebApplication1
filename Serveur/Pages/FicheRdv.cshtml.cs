using ChatServeur.SmsMail;
using Client.SmsMail.Configuration;
using Client.SmsMail.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Serveur.Pages;

/// <summary>Formulaire de la page Fiche RDV : en-tête du cabinet, textes et mise en page.</summary>
public sealed class FicheRdvForm
{
    public string Cabinet { get; set; } = "";
    public string Specialty { get; set; } = "";
    public string Address { get; set; } = "";
    public string Phone { get; set; } = "";
    public string Fax { get; set; } = "";
    public string Contact { get; set; } = "";
    public FamilyCardLayout Layout { get; set; } = new();

    public static FicheRdvForm From(SmsMailSettings s) => new()
    {
        Cabinet = s.Cabinet, Specialty = s.CabinetSpecialty, Address = s.CabinetAddress, Phone = s.CabinetPhone, Fax = s.CabinetFax,
        Contact = s.CabinetContact, Layout = (s.FamilyCardLayout ?? new()).Normalized(),
    };

    public SmsMailSettings ApplyTo(SmsMailSettings s)
    {
        if ((Cabinet ?? "").Trim().Length == 0) throw new InvalidDataException("Indiquez le nom du cabinet.");
        s.Cabinet = Cabinet!.Trim(); s.CabinetSpecialty = (Specialty ?? "").Trim(); s.CabinetAddress = (Address ?? "").Trim();
        s.CabinetPhone = (Phone ?? "").Trim(); s.CabinetFax = (Fax ?? "").Trim(); s.CabinetContact = (Contact ?? "").Trim();
        s.FamilyCardLayout = (Layout ?? new()).Normalized();
        return s;
    }

    /// <summary>Fiche d'exemple (personnes fictives) avec ces réglages, pour l'aperçu.</summary>
    public FamilyCard Sample(bool family)
    {
        var day = DateTime.Today.AddDays(30);
        while (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) day = day.AddDays(1);
        var card = new FamilyCard
        {
            Cabinet = Cabinet, Specialty = Specialty, CabinetAddress = Address, Phone = Phone, Fax = Fax, Contact = Contact,
            Layout = (Layout ?? new()).Normalized(), GeneratedAt = DateTime.Now,
        };
        card.Members.Add(new FamilyCardMember { PatientId = 1, Title = "Monsieur", LastName = "EXEMPLE", FirstName = "Jacques" });
        card.Appointments.Add(new FamilyCardAppointment { PatientId = 1, Name = "Jacques", Start = day.AddHours(9) });
        if (family)
        {
            card.Members.Add(new FamilyCardMember { PatientId = 2, Title = "Madame", LastName = "EXEMPLE", FirstName = "Lucie" });
            card.Appointments.Add(new FamilyCardAppointment { PatientId = 2, Name = "Lucie", Start = day.AddHours(9.25) });
            card.Appointments.Add(new FamilyCardAppointment { PatientId = 2, Name = "Lucie", Start = day.AddMonths(6).AddHours(14) });
        }
        return card;
    }
}

[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class FicheRdvModel(SmsMailServerSettings settings, ILogger<FicheRdvModel> logger) : PageModel
{
    [BindProperty] public FicheRdvForm Form { get; set; } = new();
    /// <summary>Aperçu : une personne, ou une famille de deux.</summary>
    [BindProperty] public bool PreviewFamily { get; set; } = true;
    public bool Configured { get; private set; }
    public string Notice { get; private set; } = "";
    public string Error { get; private set; } = "";

    public string PreviewHtml => FamilyCardDocument.Html(Form.Sample(PreviewFamily));
    public string PreviewSubject => FamilyCardDocument.MailSubject(Form.Sample(PreviewFamily));

    public void OnGet()
    {
        var current = settings.Load();
        Configured = current != null;
        Form = FicheRdvForm.From(current ?? new SmsMailSettings());
    }

    public async Task<IActionResult> OnPostSaveAsync()
    {
        try
        {
            await settings.SaveAsync(Form.ApplyTo(settings.Load() ?? new SmsMailSettings()));
            logger.LogInformation("Fiche RDV : réglages enregistrés par {User}.", User.Identity?.Name);
            Notice = "Réglages de la fiche RDV enregistrés : les prochaines fiches les utilisent, sur tous les postes.";
            ModelState.Clear();
            Form = FicheRdvForm.From(settings.Load()!);
        }
        catch (InvalidDataException ex) { Error = ex.Message; }
        Configured = settings.Load() != null;
        return Page();
    }

    /// <summary>Aperçu des réglages saisis, sans les enregistrer.</summary>
    public IActionResult OnPostPreview()
    {
        Form.Layout = (Form.Layout ?? new()).Normalized();
        Notice = "Aperçu mis à jour (pas encore enregistré).";
        Configured = settings.Load() != null;
        return Page();
    }

    public IActionResult OnPostDefaults()
    {
        Form.Layout = new FamilyCardLayout();
        ModelState.Clear();
        Notice = "Textes et mise en page par défaut (comme la fiche de StudioV) remis dans le formulaire : enregistrez pour les garder.";
        Configured = settings.Load() != null;
        return Page();
    }
}
