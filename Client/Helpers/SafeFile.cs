using System.IO;
using System.Threading;

namespace Client.Helpers
{
    /// <summary>
    /// Écriture d'un fichier local d'EyeChat (réglages, liste des utilisateurs) : fichier temporaire puis remplacement d'un coup,
    /// une écriture à la fois dans EyeChat, et nouvel essai si le fichier est tenu un instant (antivirus, sauvegarde, lecture
    /// en cours). Avant, deux écritures simultanées échouaient (« The process cannot access the file »).
    /// </summary>
    public static class SafeFile
    {
        internal static readonly object Gate = new();

        public static void WriteAllText(string path, string text)
        {
            lock (Gate)
            {
                var temporary = path + ".tmp";
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        File.WriteAllText(temporary, text);
                        File.Move(temporary, path, overwrite: true);
                        return;
                    }
                    // « Accès refusé » passager : fichier en cours de remplacement ou ouvert par l'antivirus.
                    catch (System.Exception ex) when ((ex is IOException || ex is System.UnauthorizedAccessException) && attempt < 8)
                    {
                        Thread.Sleep(80 * attempt);
                    }
                }
            }
        }
    }
}
