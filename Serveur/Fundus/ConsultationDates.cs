using System.Collections.Concurrent;
using System.Data.OleDb;
using EyeChat.Data;

namespace ChatServeur.Fundus;

/// <summary>
/// Date d'une consultation StudioV d'après son numéro (STUDIOV.INI), lue dans la table « Consultation » de la base Access
/// (colonnes « N° consultation », « Code patient », « Date »). Plus sûr et plus rapide que la lecture des onglets de StudioV.
/// Une consultation qui vient d'être créée peut ne pas être encore écrite dans Access : réponse null, le poste lit alors les onglets.
/// </summary>
/// <summary>Source de la date d'une consultation (base Access du serveur ; remplaçable dans les tests).</summary>
public interface IConsultationDateSource
{
    DateTime? Find(int consultation, int patient);
}

public static class ConsultationDates
{
    // Les dates des consultations déjà vues ne changent pas : gardées en mémoire (bornées).
    private static readonly ConcurrentDictionary<int, (int? Patient, DateTime Date)> Known = new();

    public static DateTime? Find(AccessReadOptions options, int consultation, int patient)
    {
        if (consultation <= 0) return null;
        if (Known.TryGetValue(consultation, out var known)) return known.Patient is int p && p != patient ? null : known.Date;
        using var connection = ReadOnlyAccess.Open(options);
        // Numéro de consultation stocké en nombre ou en texte selon les bases : on essaie les deux.
        foreach (var asText in new[] { false, true })
        {
            try
            {
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT TOP 1 [Date], [Code patient] FROM [Consultation] WHERE [N° consultation] = ?";
                if (asText) command.Parameters.Add("?", OleDbType.VarWChar).Value = consultation.ToString(System.Globalization.CultureInfo.InvariantCulture);
                else command.Parameters.Add("?", OleDbType.Integer).Value = consultation;
                using var reader = command.ExecuteReader()!;
                if (!reader.Read()) return null;
                if (reader.IsDBNull(0)) return null;
                var date = Convert.ToDateTime(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture).Date;
                int? owner = reader.IsDBNull(1) ? null : int.TryParse(Convert.ToString(reader.GetValue(1), System.Globalization.CultureInfo.InvariantCulture), out var o) ? o : null;
                if (Known.Count > 5000) Known.Clear();
                Known[consultation] = (owner, date);
                // Sécurité : la consultation doit être celle du patient ouvert.
                return owner is int code && code != patient ? null : date;
            }
            catch (OleDbException) when (!asText) { } // type différent : nouvel essai en texte
        }
        return null;
    }
}
