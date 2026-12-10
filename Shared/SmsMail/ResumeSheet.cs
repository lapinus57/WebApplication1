using System;
using System.Collections.Generic;

namespace EyeChat.SmsMail;

/// <summary>Une ligne du résumé tenu par EyeChat, telle que l'affichent les postes.</summary>
/// <param name="Eye">« G » (général), « OD », « OG » ou « ODG ».</param>
/// <param name="Version">Version lue : une modification sur une version dépassée est refusée (autre poste).</param>
public sealed record ResumeLine(long Id, string Date, bool Approximate, string Eye, string Text, string Source, string UpdatedBy, DateTime UpdatedUtc, int Version);

/// <summary>Résumé d'un patient pour un poste : ses lignes (ordre chronologique, sans date en tête).</summary>
/// <param name="Exists">Le résumé EyeChat est créé (sinon : proposer de le créer depuis les RSE de StudioV).</param>
/// <param name="RsePostIts">RSE de StudioV copiés sur le serveur pour ce patient.</param>
/// <param name="Notice">Compte rendu de la dernière action (reprise des RSE, pachymétrie…).</param>
/// <param name="PatientName">Nom du patient d'après le registre du serveur (vide s'il est inconnu) : titre de la fenêtre.</param>
public sealed record ResumeSheet(int PatientId, bool Exists, int RsePostIts, List<ResumeLine> Lines, string Notice = "", string PatientName = "");
