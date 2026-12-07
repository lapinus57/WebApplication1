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

    /// <summary>Prévenu quand un compte est retiré des listes (renommé) : le hub l'enlève et prévient les postes.</summary>
    public static event Action<string>? Removed;

    /// <summary>Le compte est-il connecté sur un poste ? (branché par le serveur sur le hub ; faux dans les tests)</summary>
    public static Func<string, bool> IsConnected { get; set; } = _ => false;

    /// <summary>
    /// Renomme un compte connu (« Dr Dupon » → « Dr Dupont ») : même compte, mêmes réglages, mêmes groupes, au lieu d'en créer
    /// un deuxième. Refusé si le compte est connecté. Rien à faire si l'ancien nom n'est pas un compte du serveur.
    /// </summary>
    public static async Task RenameAsync(ChatDbContext db, string oldName, string newName)
    {
        oldName = (oldName ?? "").Trim(); newName = (newName ?? "").Trim();
        if (oldName.Length == 0 || newName.Length == 0 || string.Equals(oldName, newName, StringComparison.Ordinal)) return;
        var row = (await db.KnownUsers.ToListAsync()).FirstOrDefault(k => string.Equals(k.Username, oldName, StringComparison.OrdinalIgnoreCase));
        if (row == null) return;
        if (IsConnected(row.Username))
            throw new InvalidDataException($"« {row.Username} » est connecté sur un poste : déconnectez-le avant de le renommer.");
        var clash = (await db.KnownUsers.ToListAsync()).FirstOrDefault(k => k.Id != row.Id && string.Equals(k.Username, newName, StringComparison.OrdinalIgnoreCase));
        if (clash != null) throw new InvalidDataException($"Un compte « {clash.Username} » existe déjà sur le serveur.");
        var old = row.Username;
        row.Username = newName;
        if (string.IsNullOrWhiteSpace(row.DisplayName) || string.Equals(row.DisplayName, old, StringComparison.OrdinalIgnoreCase)) row.DisplayName = newName;
        foreach (var m in await db.GroupMemberships.Where(m => m.Username == old).ToListAsync()) m.Username = newName;
        var settings = await db.UserSettings.Where(u => u.Username == old || u.Username == newName).ToListAsync();
        if (!settings.Any(u => u.Username == newName))
            foreach (var u in settings.Where(u => u.Username == old)) u.Username = newName;
        await db.SaveChangesAsync();
        Removed?.Invoke(old);
    }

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

    /// <summary>
    /// Groupe Secrétariat du serveur aligné sur la configuration (colonne « Secrétariat ») pour les comptes connus, sans rien
    /// changer d'autre. Renvoie le nombre de comptes modifiés ; les postes connectés suivent tout de suite.
    /// </summary>
    public static async Task<int> SyncSecretariatAsync(ChatDbContext db, IEnumerable<(string Username, bool IsSecretariat)> users)
    {
        var known = await db.KnownUsers.ToListAsync();
        var memberships = await db.GroupMemberships.Where(m => m.GroupName == "Secrétariat").ToListAsync();
        var saved = new List<KnownUser>();
        var secretariat = new List<string>();
        var changed = 0;
        foreach (var (username, isSec) in users)
        {
            var row = known.FirstOrDefault(k => string.Equals(k.Username, username?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (row == null) continue;
            var was = memberships.Any(m => string.Equals(m.Username, row.Username, StringComparison.OrdinalIgnoreCase));
            if (was != isSec) changed++;
            Member(db, memberships, row.Username, "Secrétariat", isSec);
            saved.Add(row);
            if (isSec) secretariat.Add(row.Username);
        }
        if (saved.Count == 0) return 0;
        await db.SaveChangesAsync();
        Synced?.Invoke(saved, secretariat);
        return changed;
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
