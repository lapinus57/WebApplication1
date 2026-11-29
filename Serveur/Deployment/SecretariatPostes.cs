using System.Text.Json;
using System.Text.Json.Nodes;

namespace ChatServeur.Deployment;

/// <summary>
/// Postes qui reçoivent les messages du Secrétariat, cochés dans l'administration (Configuration → Postes). Quand au moins un
/// poste est coché, le Secrétariat suit le poste et non plus le compte : la personne connectée sur un de ces postes reçoit
/// les messages adressés au Secrétariat, qui qu'elle soit (« AG est absente, BM se connecte sur son poste »). Aucun poste
/// coché : comme avant, d'après le groupe Secrétariat des utilisateurs.
/// </summary>
public static class SecretariatPostes
{
    private static readonly object Gate = new();
    private static HashSet<string> _postes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Prévenu quand la liste change (le hub met à jour les postes connectés).</summary>
    public static event Action? Changed;

    public static bool Configured { get { lock (Gate) return _postes.Count > 0; } }
    public static IReadOnlyCollection<string> Names { get { lock (Gate) return _postes.ToList(); } }

    /// <summary>Un poste est reconnu par son nom de configuration (« Sec 1 ») ou par son nom Windows.</summary>
    public static bool Matches(string? workstationName, string? machineName)
    {
        lock (Gate)
            return (!string.IsNullOrWhiteSpace(workstationName) && _postes.Contains(workstationName.Trim()))
                || (!string.IsNullOrWhiteSpace(machineName) && _postes.Contains(machineName.Trim()));
    }

    /// <summary>Relit les postes cochés dans le JSON de la configuration complète.</summary>
    public static void Load(string? deploymentJson)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!string.IsNullOrWhiteSpace(deploymentJson) && JsonNode.Parse(deploymentJson) is JsonObject root
                && root.FirstOrDefault(p => string.Equals(p.Key, "Workstations", StringComparison.OrdinalIgnoreCase)).Value is JsonArray postes)
                foreach (var poste in postes.OfType<JsonObject>())
                {
                    string Text(string n) => poste.FirstOrDefault(p => string.Equals(p.Key, n, StringComparison.OrdinalIgnoreCase)).Value is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
                    var flag = poste.FirstOrDefault(p => string.Equals(p.Key, "Secretariat", StringComparison.OrdinalIgnoreCase)).Value;
                    if (flag is JsonValue f && f.TryGetValue<bool>(out var on) && on && Text("Name").Trim().Length > 0) names.Add(Text("Name").Trim());
                }
        }
        catch (JsonException) { }
        bool changed;
        lock (Gate)
        {
            changed = !names.SetEquals(_postes);
            _postes = names;
        }
        if (changed) Changed?.Invoke();
    }
}
