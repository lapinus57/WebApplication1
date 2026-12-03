using ChatServeur;
using ChatServeur.Ideas;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace Serveur.Pages;

/// <summary>
/// Idées, problèmes et remarques envoyés en privé à EyeIdée : regroupées quand elles se ressemblent. Proposée par plusieurs
/// personnes : à faire ; une seule fois : à juger. Suivi par groupe, réponse privée à chaque auteur.
/// </summary>
[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class IdeasModel(ChatDbContext db, IdeaStore ideas, IHubContext<ChatHub> hub, ILogger<IdeasModel> logger) : PageModel
{
    public sealed record Row(IdeaGroup Group, IdeaState? State, List<ChatMessage> Replies)
    {
        public string Status => State?.Status ?? IdeaStatus.New;
    }

    [BindProperty(SupportsGet = true)] public string? Filter { get; set; }
    public List<Row> Rows { get; private set; } = new();
    public Dictionary<string, int> Counts { get; private set; } = new();
    public int Ideas { get; private set; }
    public string Notice { get; private set; } = "";
    public string Error { get; private set; } = "";

    public async Task OnGetAsync() => await LoadAsync();

    private async Task<List<IdeaGroup>> GroupsAsync()
    {
        var messages = await db.Messages.AsNoTracking()
            .Where(m => !m.IsDeleted && m.Destinataire == ChatHub.IdeasUser && m.Sender != ChatHub.IdeasUser)
            .OrderByDescending(m => m.Timestamp).Take(2000).ToListAsync();
        Ideas = messages.Count;
        return IdeaGrouping.Group(messages.Select(m => new IdeaMessage(m.Id, m.Sender, m.Content, m.Timestamp)));
    }

    private async Task LoadAsync()
    {
        var states = ideas.All();
        var groups = await GroupsAsync();
        var replies = await db.Messages.AsNoTracking()
            .Where(m => !m.IsDeleted && m.Sender == ChatHub.IdeasUser).OrderBy(m => m.Timestamp).ToListAsync();
        var all = groups.Select(g => new Row(g, states.GetValueOrDefault(g.Id),
            replies.Where(r => r.Room == ReplyRoom(g.Id)).GroupBy(r => r.Content).Select(x => x.First()).ToList())).ToList();
        Counts = IdeaStatus.All.ToDictionary(s => s, s => all.Count(r => r.Status == s));
        Rows = all.Where(r => string.IsNullOrEmpty(Filter) || r.Status == Filter).ToList();
    }

    /// <summary>Les réponses gardent le groupe auquel elles répondent (champ « salle » du message).</summary>
    public static string ReplyRoom(int groupId) => $"{ChatHub.IdeasUser}#{groupId}";

    public async Task<IActionResult> OnPostStatusAsync(int id, string status, string? note)
    {
        if ((await GroupsAsync()).Any(g => g.Id == id)) { ideas.Set(id, status, note); Notice = $"Idée marquée « {IdeaStatus.Normalize(status)} »."; }
        else Error = "Idée introuvable.";
        await LoadAsync();
        return Page();
    }

    /// <summary>Réponse envoyée en privé à chaque personne qui a proposé cette idée ; l'idée peut changer d'état en même temps.</summary>
    public async Task<IActionResult> OnPostReplyAsync(int id, string? reply, string? status)
    {
        var text = (reply ?? "").Trim();
        var group = (await GroupsAsync()).FirstOrDefault(g => g.Id == id);
        if (group == null || text.Length == 0) { Error = group == null ? "Idée introuvable." : "Écrivez la réponse."; await LoadAsync(); return Page(); }
        if (text.Length > 2000) text = text[..2000];
        var authors = group.Ideas.Select(i => i.Author).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var sent = new List<ChatMessage>();
        foreach (var author in authors)
        {
            var mine = group.Ideas.Where(i => string.Equals(i.Author, author, StringComparison.OrdinalIgnoreCase)).OrderBy(i => i.Timestamp).Last().Text;
            var quoted = mine.Length > 60 ? mine[..60] + "…" : mine;
            var message = new ChatMessage
            {
                Sender = ChatHub.IdeasUser, Destinataire = author, Room = ReplyRoom(id), Avatar = ChatHub.IdeasAvatar,
                Content = $"À propos de « {quoted} » : {text}", Timestamp = DateTime.Now,
            };
            db.Messages.Add(message);
            sent.Add(message);
        }
        await db.SaveChangesAsync();
        foreach (var m in sent)
            await hub.Clients.Clients(ChatHub.ConnectionsOf(m.Destinataire)).SendAsync("ReceiveMessage", m.Id, m.Sender, m.Room, m.Destinataire, m.Content, m.Avatar, m.Timestamp);
        if (!string.IsNullOrWhiteSpace(status)) ideas.Set(id, status, ideas.All().GetValueOrDefault(id)?.Note);
        logger.LogInformation("Réponse EyeIdée envoyée par {User} à {Count} personne(s).", User.Identity?.Name, authors.Count);
        Notice = $"Réponse envoyée en privé à {string.Join(", ", authors)}.";
        await LoadAsync();
        return Page();
    }
}
