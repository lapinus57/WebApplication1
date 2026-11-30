using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace ChatServeur.Deployment;

/// <summary>Utilisateur de la configuration complète, tel que le générateur de configuration du poste le règle.</summary>
public sealed class DeploymentUserEdit
{
    public static readonly string[] Keys = { "F5", "F6", "F7", "F8" };
    public static readonly string[] Categories = { "Refraction", "Lentilles", "Pathologies", "Orthoptie" };
    public static readonly string[] CategoryLabels = { "Réfraction", "Lentilles", "Pathologies", "Orthoptie" };

    public string Name { get; set; } = "";
    public string Initials { get; set; } = "";
    public bool IsSecretariat { get; set; }
    /// <summary>Raccourcis d'en-tête : clé « ShortcutF5Refraction »… → texte.</summary>
    public Dictionary<string, string> Shortcuts { get; set; } = new();

    public static string ShortcutKey(string key, string category) => $"Shortcut{key}{category}";
}

/// <summary>Poste de la configuration complète : raccourcis examens Maj/Ctrl + F9 à F12 (identifiants d'examen).</summary>
public sealed class DeploymentWorkstationEdit
{
    public static readonly string[] Slots = { "ShiftF9Exam", "CtrlF9Exam", "ShiftF10Exam", "CtrlF10Exam", "ShiftF11Exam", "CtrlF11Exam", "ShiftF12Exam", "CtrlF12Exam" };
    public static string SlotLabel(string slot) => slot.Replace("Exam", "").Replace("Shift", "Maj+").Replace("Ctrl", "Ctrl+");

    public string Name { get; set; } = "";
    public Dictionary<string, string> Exams { get; set; } = new();
    /// <summary>Reçoit les messages du Secrétariat, quel que soit l'utilisateur connecté.</summary>
    public bool Secretariat { get; set; }
    /// <summary>Post-it du jour sur ce poste (<see cref="EyeChat.SmsMail.DayPostItMode"/>).</summary>
    public string DayPostIt { get; set; } = "";
    /// <summary>Raccourcis clavier sur ce poste (<see cref="EyeChat.SmsMail.HotKeysMode"/>).</summary>
    public string HotKeys { get; set; } = "";
}

/// <summary>
/// Modifie la configuration complète des postes depuis l'administration, comme le générateur de configuration du poste.
/// Le fichier est modifié tel quel (JSON) : les réglages que la page ne montre pas sont gardés. Examens et salles restent
/// ceux du serveur (page Accueil).
/// </summary>
public sealed class DeploymentEditor(ChatDbContext db)
{
    public const string DefaultAvatar = "ms-appx:///Assets/utilisateur.png";

    private async Task<(ServerConfig Config, JsonObject Root)> LoadAsync()
    {
        var config = await db.ServerConfigs.SingleOrDefaultAsync();
        if (config is null) { config = new ServerConfig(); db.ServerConfigs.Add(config); }
        JsonObject? root = null;
        try { root = string.IsNullOrWhiteSpace(config.DeploymentConfigurationJson) ? null : JsonNode.Parse(config.DeploymentConfigurationJson) as JsonObject; }
        catch (JsonException) { }
        root ??= new JsonObject { ["FormatVersion"] = 1 };
        if (Get(root, "Users") is not JsonArray) root["Users"] = new JsonArray();
        if (Get(root, "UserSettings") is not JsonObject) root["UserSettings"] = new JsonObject();
        if (Get(root, "Workstations") is not JsonArray) root["Workstations"] = new JsonArray();
        return (config, root);
    }

    /// <summary>Propriété sans tenir compte de la casse (fichier Newtonsoft du poste ou System.Text.Json du serveur).</summary>
    private static JsonNode? Get(JsonObject o, string name)
        => o.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

    private static string Key(JsonObject o, string name)
        => o.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Key ?? name;

    private static void Set(JsonObject o, string name, JsonNode? value) => o[Key(o, name)] = value;

    private static string Text(JsonObject o, string name) => Get(o, name) is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static JsonArray Users(JsonObject root) => (JsonArray)Get(root, "Users")!;
    private static JsonObject Settings(JsonObject root) => (JsonObject)Get(root, "UserSettings")!;
    private static JsonArray Workstations(JsonObject root) => (JsonArray)Get(root, "Workstations")!;

    private static JsonObject? Find(JsonArray list, string property, string name)
        => list.OfType<JsonObject>().FirstOrDefault(o => string.Equals(Text(o, property), name, StringComparison.OrdinalIgnoreCase));

    private async Task SaveAsync(ServerConfig config, JsonObject root)
    {
        // Examens et salles : ceux du serveur, modifiés sur la page Accueil.
        try { if (!string.IsNullOrWhiteSpace(config.ExamOptionsJson)) Set(root, "Exams", JsonNode.Parse(config.ExamOptionsJson)); } catch (JsonException) { }
        try { if (!string.IsNullOrWhiteSpace(config.RoomsJson)) Set(root, "Rooms", JsonNode.Parse(config.RoomsJson)); } catch (JsonException) { }
        config.DeploymentConfigurationJson = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        await db.SaveChangesAsync();
        SecretariatPostes.Load(config.DeploymentConfigurationJson);
    }

    public async Task<DeploymentUserEdit?> UserAsync(string name)
    {
        var (_, root) = await LoadAsync();
        var user = Find(Users(root), "Username", name);
        if (user == null) return null;
        var edit = new DeploymentUserEdit
        {
            Name = Text(user, "Username"),
            IsSecretariat = Get(user, "IsSecretariat") is JsonValue b && b.TryGetValue<bool>(out var sec) && sec,
        };
        var settings = UserSettingsOf(root, edit.Name);
        edit.Initials = Text(settings, "Initials");
        foreach (var key in DeploymentUserEdit.Keys)
            foreach (var category in DeploymentUserEdit.Categories)
                edit.Shortcuts[DeploymentUserEdit.ShortcutKey(key, category)] = Text(settings, DeploymentUserEdit.ShortcutKey(key, category));
        return edit;
    }

    /// <summary>Les réglages d'un utilisateur sont une chaîne JSON dans le fichier (format du poste).</summary>
    private static JsonObject UserSettingsOf(JsonObject root, string name)
    {
        var entry = Settings(root).FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
        try
        {
            if (entry is JsonValue v && v.TryGetValue<string>(out var json) && !string.IsNullOrWhiteSpace(json)) return JsonNode.Parse(json) as JsonObject ?? new JsonObject();
            if (entry is JsonObject o) return (JsonObject)o.DeepClone();
        }
        catch (JsonException) { }
        return new JsonObject();
    }

    /// <summary>Ajoute ou modifie un utilisateur (<paramref name="original"/> vide : ajout ; sinon renommage possible).</summary>
    public async Task SaveUserAsync(string? original, DeploymentUserEdit edit)
    {
        var name = (edit.Name ?? "").Trim();
        if (name.Length == 0) throw new InvalidDataException("Le nom de l'utilisateur est obligatoire.");
        if (name.Length > 80) throw new InvalidDataException("Nom d'utilisateur trop long.");
        var (config, root) = await LoadAsync();
        var users = Users(root);
        var existing = string.IsNullOrWhiteSpace(original) ? null : Find(users, "Username", original!);
        var clash = Find(users, "Username", name);
        if (clash != null && !ReferenceEquals(clash, existing)) throw new InvalidDataException($"« {name} » existe déjà dans la configuration.");
        var settings = UserSettingsOf(root, existing != null ? Text(existing, "Username") : name);
        if (existing == null)
        {
            existing = new JsonObject { ["Username"] = name, ["DisplayName"] = name, ["Avatar"] = DefaultAvatar, ["IsOnline"] = false };
            users.Add(existing);
        }
        else
        {
            var old = Text(existing, "Username");
            var oldKey = Settings(root).FirstOrDefault(p => string.Equals(p.Key, old, StringComparison.OrdinalIgnoreCase)).Key;
            if (oldKey != null) Settings(root).Remove(oldKey);
        }
        Set(existing, "Username", name);
        Set(existing, "DisplayName", name);
        if (Text(existing, "Avatar").Length == 0) Set(existing, "Avatar", DefaultAvatar);
        Set(existing, "IsSecretariat", edit.IsSecretariat);
        Set(settings, "SelectedUser", name);
        if (Text(settings, "Avatar").Length == 0) Set(settings, "Avatar", DefaultAvatar);
        Set(settings, "Initials", (edit.Initials ?? "").Trim());
        foreach (var key in DeploymentUserEdit.Keys)
            foreach (var category in DeploymentUserEdit.Categories)
            {
                var k = DeploymentUserEdit.ShortcutKey(key, category);
                Set(settings, k, edit.Shortcuts.TryGetValue(k, out var value) ? value ?? "" : "");
            }
        Settings(root)[name] = settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        await SaveAsync(config, root);
        await KnownUsersSync.SyncAsync(db, new[] { (name, name, Text(existing, "Avatar"), edit.IsSecretariat) });
    }

    public async Task DeleteUserAsync(string name)
    {
        var (config, root) = await LoadAsync();
        if (Find(Users(root), "Username", name) is { } user) Users(root).Remove(user);
        var key = Settings(root).FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Key;
        if (key != null) Settings(root).Remove(key);
        await SaveAsync(config, root);
    }

    public async Task<DeploymentWorkstationEdit?> WorkstationAsync(string name)
    {
        var (_, root) = await LoadAsync();
        var poste = Find(Workstations(root), "Name", name);
        if (poste == null) return null;
        var edit = new DeploymentWorkstationEdit
        {
            Name = Text(poste, "Name"),
            Secretariat = Get(poste, "Secretariat") is JsonValue f && f.TryGetValue<bool>(out var on) && on,
            DayPostIt = EyeChat.SmsMail.DayPostItMode.Normalize(Text(poste, "DayPostIt")),
            HotKeys = EyeChat.SmsMail.HotKeysMode.Normalize(Text(poste, "HotKeys")),
        };
        foreach (var slot in DeploymentWorkstationEdit.Slots) edit.Exams[slot] = Text(poste, slot);
        return edit;
    }

    public async Task SaveWorkstationAsync(string? original, DeploymentWorkstationEdit edit)
    {
        var name = (edit.Name ?? "").Trim();
        if (name.Length == 0) throw new InvalidDataException("Le nom du poste est obligatoire.");
        if (name.Length > 80) throw new InvalidDataException("Nom de poste trop long.");
        var (config, root) = await LoadAsync();
        var postes = Workstations(root);
        var existing = string.IsNullOrWhiteSpace(original) ? null : Find(postes, "Name", original!);
        var clash = Find(postes, "Name", name);
        if (clash != null && !ReferenceEquals(clash, existing)) throw new InvalidDataException($"Le poste « {name} » existe déjà.");
        if (existing == null) { existing = new JsonObject(); postes.Add(existing); }
        Set(existing, "Name", name);
        foreach (var slot in DeploymentWorkstationEdit.Slots)
            Set(existing, slot, edit.Exams.TryGetValue(slot, out var exam) ? (exam ?? "").Trim() : "");
        Set(existing, "Secretariat", edit.Secretariat);
        Set(existing, "DayPostIt", EyeChat.SmsMail.DayPostItMode.Normalize(edit.DayPostIt));
        Set(existing, "HotKeys", EyeChat.SmsMail.HotKeysMode.Normalize(edit.HotKeys));
        await SaveAsync(config, root);
    }

    public async Task DeleteWorkstationAsync(string name)
    {
        var (config, root) = await LoadAsync();
        if (Find(Workstations(root), "Name", name) is { } poste) Workstations(root).Remove(poste);
        await SaveAsync(config, root);
    }
}
