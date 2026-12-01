namespace ChatServeur.Diagnostics;

/// <summary>Accès à la télémétrie depuis le code du serveur qui n'a pas d'injection (classes statiques, calculs en arrière-plan).</summary>
public static class ServerTelemetry
{
    public static TelemetryStore? Store { get; set; }

    public static void Record(string kind, string name, string detail = "", double? durationMs = null)
    {
        try { Store?.Server(kind, name, detail, durationMs); }
        catch (Exception) { } // le diagnostic ne doit jamais gêner le fonctionnement
    }
}
