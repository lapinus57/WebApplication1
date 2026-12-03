using ChatServeur;
using ChatServeur.Ideas;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace Serveur.Pages;

/// <summary>Idées, problèmes et remarques envoyés à EyeIdée depuis les postes : suivi et réponses visibles par tous.</summary>
[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class IdeasModel(ChatDbContext db, IdeaStore ideas, IHubContext<ChatHub> hub, ILogger<IdeasModel> logger) : PageModel
{
    public sealed record Row(ChatMessage Message, IdeaState? State)
    {
        public string Status => State?.Status ?? IdeaStatus.New;
        public bool FromAdmin => Message.Sender == ChatHub.IdeasUser;
    }

    [BindProperty(SupportsGet = true)] public string? Filter { get; set; }
    public List<Row> Rows { get; private set; } = new();
    public Dictionary<string, int> Counts { get; private set; } = new();
    public string Notice { get; private set; } = "";
    public string Error { get; private set; } = "";

    public async Task OnGetAsync() => await LoadAsync();

    private async Task LoadAsync()
    {
        var states = ideas.All();
        var messages = await db.Messages.AsNoTracking()
            .Where(m => !m.IsDeleted && m.Destinataire == ChatHub.IdeasUser)
            .OrderByDescending(m => m.Timestamp).Take(1000).ToListAsync();
        var all = messages.Select(m => new Row(m, states.GetValueOrDefault(m.Id))).ToList();
        Counts = IdeaStatus.All.ToDictionary(s => s, s => all.Count(r => !r.FromAdmin && r.Status == s));
        Rows = all.Where(r => string.IsNullOrEmpty(Filter) || (!r.FromAdmin && r.Status == Filter)).ToList();
    }

    public async Task<IActionResult> OnPostStatusAsync(int id, string status, string? note)
    {
        if (await db.Messages.AsNoTracking().AnyAsync(m => m.Id == id && m.Destinataire == ChatHub.IdeasUser))
        {
            ideas.Set(id, status, note);
            Notice = $"Idée marquée « {IdeaStatus.Normalize(status)} ».";
        }
        else Error = "Idée introuvable.";
        await LoadAsync();
        return Page();
    }

    /// <summary>Réponse publiée dans le fil EyeIdée, visible par tous les postes ; l'idée peut changer d'état en même temps.</summary>
    public async Task<IActionResult> OnPostReplyAsync(int id, string? reply, string? status)
    {
        var text = (reply ?? "").Trim();
        var idea = await db.Messages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id && m.Destinataire == ChatHub.IdeasUser);
        if (idea == null || text.Length == 0) { Error = idea == null ? "Idée introuvable." : "Écrivez la réponse."; await LoadAsync(); return Page(); }
        if (text.Length > 2000) text = text[..2000];
        var quoted = idea.Content.Length > 60 ? idea.Content[..60] + "…" : idea.Content;
        var message = new ChatMessage
        {
            Sender = ChatHub.IdeasUser, Destinataire = ChatHub.IdeasUser, Room = ChatHub.IdeasUser, Avatar = ChatHub.IdeasAvatar,
            Content = $"Réponse à {idea.Sender} (« {quoted} ») : {text}", Timestamp = DateTime.Now,
        };
        db.Messages.Add(message);
        await db.SaveChangesAsync();
        if (!string.IsNullOrWhiteSpace(status)) ideas.Set(id, status, ideas.All().GetValueOrDefault(id)?.Note);
        await hub.Clients.All.SendAsync("ReceiveMessage", message.Id, message.Sender, message.Room, message.Destinataire, message.Content, message.Avatar, message.Timestamp);
        logger.LogInformation("Réponse publiée dans EyeIdée par {User}.", User.Identity?.Name);
        Notice = "Réponse publiée dans EyeIdée : tous les postes la voient.";
        await LoadAsync();
        return Page();
    }
}
