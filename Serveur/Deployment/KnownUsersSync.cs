using Microsoft.EntityFrameworkCore;

namespace ChatServeur.Deployment;

/// <summary>
/// Utilisateurs de la configuration complète enregistrés comme comptes connus du serveur (État du serveur → Gestion des
/// utilisateurs, liste des postes), avec le groupe Secrétariat, comme l'import d'utilisateurs depuis un poste. Un compte qui
/// existe déjà garde son état en ligne, sa salle, sa couleur et sa note.
/// </summary>
public static class KnownUsersSync
{
    private const string DefaultAvatar = "ms-appx:///Assets/utilisateur.png";

    /// <summary>Prévenu après l'enregistrement (le hub met à jour ses listes et les postes connectés).</summary>
    public static event Action<IReadOnlyList<KnownUser>, IReadOnlyCollection<string>>? Synced;

    /// <param name="missingOnly">Au démarrage du serveur : n'ajoute que les comptes absents, sans toucher aux autres.</param>
    public static async Task SyncAsync(ChatDbContext db, IEnumerable<(string Username, string DisplayName, string Avatar, bool IsSecretariat)> users,
        bool missingOnly = false)
    {
        var list = users.Where(u => !string.IsNullOrWhiteSpace(u.Username)
                && !string.Equals(u.Username.Trim(), "A Tous", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(u.Username.Trim(), "Secrétariat", StringComparison.OrdinalIgnoreCase))
            .GroupBy(u => u.Username.Trim(), StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
        if (list.Count == 0) return;
        var known = await db.KnownUsers.ToListAsync();
        var memberships = await db.GroupMemberships.Where(m => m.GroupName == "A Tous" || m.GroupName == "Secrétariat").ToListAsync();
        var saved = new List<KnownUser>();
        var secretariat = new List<string>();
        foreach (var user in list)
        {
            var name = user.Username.Trim();
            var row = known.FirstOrDefault(k => string.Equals(k.Username, name, StringComparison.OrdinalIgnoreCase));
            if (row != null && missingOnly) continue;
            if (row == null)
            {
                row = new KnownUser { Username = name, Room = "Hors ligne", Avatar = string.IsNullOrWhiteSpace(user.Avatar) ? DefaultAvatar : user.Avatar };
                db.KnownUsers.Add(row);
                known.Add(row);
            }
            name = row.Username;
            row.DisplayName = string.IsNullOrWhiteSpace(user.DisplayName) ? name : user.DisplayName.Trim();
            if (string.IsNullOrWhiteSpace(row.Avatar)) row.Avatar = DefaultAvatar;
            saved.Add(row);
            if (user.IsSecretariat) secretariat.Add(name);
            Member(db, memberships, name, "A Tous", true);
            Member(db, memberships, name, "Secrétariat", user.IsSecretariat);
        }
        if (saved.Count == 0) return;
        await db.SaveChangesAsync();
        Synced?.Invoke(saved, secretariat);
    }

    private static void Member(ChatDbContext db, List<GroupMembership> memberships, string user, string group, bool member)
    {
        var existing = memberships.FirstOrDefault(m => m.GroupName == group && string.Equals(m.Username, user, StringComparison.OrdinalIgnoreCase));
        if (member && existing == null)
        {
            var row = new GroupMembership { Username = user, GroupName = group };
            db.GroupMemberships.Add(row);
            memberships.Add(row);
        }
        else if (!member && existing != null)
        {
            db.GroupMemberships.Remove(existing);
            memberships.Remove(existing);
        }
    }
}
