using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace EyeChat.Fundus;

public enum FoStatus { Planned, Verify, ProbablyPerformed }
public enum FoFindingKind { Request, Potential, Performed, Cancelled }
public sealed record FoConsultation(string Id, DateTime Date, string Text, string RefractionText = "",
    string CcamCodes = "", string LocalActCode = "", bool ActLinkAvailable = false,
    string PrescriptionText = "", string Tod = "", string Tog = "");
public sealed record FoFinding(FoFindingKind Kind, string Excerpt, string Reason = "", bool AmbiguousTiming = false, bool HasConflict = false);
public sealed record FoAnalysis(string SourceId, DateTime SourceDate, string Excerpt, FoStatus Status,
    string Reason, string EvidenceHash, string LaterExcerpt, DateTime? LaterDate, bool HasConflict = false,
    DateTime? Due = null, DateTime? PreparationFrom = null);

/// <summary>Local, deterministic preparation aid. No diagnosis and no inference from absence alone.</summary>
public static class FundusAnalysis
{
    // Keep expressions together: each extension needs a positive, negative and ambiguous regression case.
    internal const string Exam = @"(?:\b(?:v3\s*)?f\s*\.?\s*o\s*(?:dg|d|g)?\.?\b|\bfonds?\s+d['’ ]?\s*(?:oeil|yeux)\b|\bdilat(?:er|ation)\b)";
    internal const string RepeatRequest = @"\b(?:refaire|recontroler|controler|ctrl|renouveler)\s+(?:(?:un|une|le|la|les|des|du|de)\s+|l['’]\s*)*(?:(?:examen|controle)\s+(?:(?:du|des|de|le|les)\s+|d['’])?)?" + Exam;
    internal const string Delay = FoTiming.Interval;
    private const string ScheduledExam = Exam + @"\s+" + Delay;
    // "FAIRE FO DE CTRL" is an instruction; "FO fait" (completion) is handled separately.
    private const string Future = @"\b(?:prochain\w*|proch\.?|prevoir|prevu\w*|a faire|a dilater|revoir pour|faire\b.{0,30}\bpassage|faire\s+(?:(?:un|une|le|la|les|des)\s+)?(?:v3\s*)?(?:fo|fond))\b";
    private const string Negative = @"\b(?:pas (?:de |d['’])?(?:v3\s*)?(?:fo|fond|dilat)|(?:(?:v3\s*)?fo|fond.{0,12}|dilatation)\s+(?:non necessaire|non indique|inutile)|sans (?:necessite de )?(?:v3\s*)?(?:fo|dilatation)|annul\w*\b.{0,25}(?:fo|fond|dilat))";
    private const string Done = @"\b(?:realis\w*|effectu\w*|fait\w*|dilate\w*)\b";
    private const string DirectFuture = Exam + @"\s*(?:(?:est|sera|a|au|la|le|pour|lors|du|de)\s+)*(?:prochain\w*|proch\.?|prevoir|prevu\w*|faire|dilater)\b|\b(?:prevoir|faire|revoir pour|a)\s+(?:(?:un|une|le|la|les|des)\s+)?" + Exam;
    private const string DirectDone = Exam + @"\s*(?:(?:a|ont|ete|est|sont|bien|deja|aussi)\s+)*" + Done + "|" + Done + @"\s+(?:(?:un|une|le|la|les|des)\s+)?" + Exam;
    private const string Uncertain = @"\b(?:si|peut etre|eventuel\w*|possible|envisag\w*|a confirmer|doute|incertain|a discuter|a verifier)\b|\?";
    private const string Historical = @"\b(?:ancien\w*|anterieur\w*|antecedent\w*|avait|il y a|dernier\w*|en (?:19|20)\d{2})\b";
    private const string NotDone = @"\b(?:non|pas|jamais)\s+(?:encore\s+)?(?:realis\w*|effectu\w*|fait\w*|dilate\w*)\b|\b(?:refus\w*|report\w*|impossible|non fait)\b";

    public static string Normalize(string text)
    {
        var normalized = text.Replace("œ", "oe").Replace("Œ", "OE").Normalize(NormalizationForm.FormD);
        var plain = new string(normalized.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            .ToArray()).Normalize(NormalizationForm.FormC).ToLowerInvariant();
        plain = Regex.Replace(plain, @"\bf\s*\.?\s*o\.?(?!\w)", "fo", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
        return Regex.Replace(plain.Replace('-', ' '), @"\s+", " ", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
    }

    private static bool Has(string value, string pattern) => Regex.IsMatch(value, pattern,
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    public static IReadOnlyList<FoFinding> Detect(string original)
    {
        var result = new List<FoFinding>();
        // Retain the source's spelling, punctuation and accents in the evidence.
        foreach (var part in FoClinicalContext.Clauses(original))
        {
            var excerpt = part.Trim();
            var text = Normalize(excerpt);
            if (!Has(text, Exam)) continue;
            // Describing a non-dilated OCT does not cancel a separate FO follow-up.
            if (Has(text, @"\boct\b") && Has(text, @"\b(?:sans|non)\s+dilat\w*") &&
                !Has(text, @"\b(?:v3\s*)?fo(?:dg|d|g)?\b|\bfond\w*\s+d")) continue;
            var negated = Has(text, Negative);
            var future = Has(text, Future);
            var uncertain = Has(text, Uncertain);
            var notDone = Has(text, NotDone);
            var repeat = Has(text, RepeatRequest);
            var scheduled = Has(text, ScheduledExam);
            if (repeat && Has(text, @"\b(?:(?:ne\s+)?(?:pas|plus|jamais)\s+|(?:inutile|pas necessaire|pas besoin)\s+de\s+)" + RepeatRequest))
            {
                result.Add(new(uncertain ? FoFindingKind.Potential : FoFindingKind.Cancelled, excerpt));
                continue;
            }
            // A historical renewal plan is not a new instruction for the next visit.
            if ((repeat || scheduled) && Has(text, @"\b(?:avait|avaient|etait|etaient|il y a|ancienne? consigne|antecedent\w*)\b")) continue;
            if (negated)
            {
                result.Add(new(uncertain || notDone || Has(text, Done) ? FoFindingKind.Potential : FoFindingKind.Cancelled, excerpt));
                continue;
            }
            // Require an explicit link between the exam and the instruction, not just any future plan.
            if (((future && Has(text, DirectFuture)) || repeat || scheduled) && !Has(text, @"\b(?:pas|non)\s+(?:prevu|a prevoir|a faire)\b"))
            {
                var kind = uncertain || notDone || Has(text, DirectDone) || Has(text, @"\b(?:ne|pas)\b")
                    ? FoFindingKind.Potential : FoFindingKind.Request;
                result.Add(new(kind, excerpt, kind == FoFindingKind.Request && (repeat || scheduled)
                    ? "Consigne de contrôle du FO ; vérifier le délai indiqué." : ""));
                continue;
            }
            if (Has(text, Historical)) continue;
            if (Has(text, DirectDone) && !Has(text, @"\b(?:a|sera|seront|devra|doit|pour)\s+(?:etre\s+)?(?:realis\w*|effectu\w*|fait\w*)\b"))
            {
                result.Add(new(uncertain || notDone ? FoFindingKind.Potential : FoFindingKind.Performed, excerpt));
                continue;
            }
            // A bare FO result (e.g. FO normal) is neither a new request nor proof of completion.
            if (future || notDone || uncertain || Has(text, @"\b(?:a realiser|a effectuer|doit|devra|sera|surveiller|controle a)\b"))
                result.Add(new(FoFindingKind.Potential, excerpt));
        }
        return result;
    }

    private static IEnumerable<FoFinding> ClinicalFindings(FoConsultation consultation)
    {
        var observations = Detect(consultation.Text);
        var refraction = Detect(consultation.RefractionText);
        var findings = observations.Concat(refraction).ToList();
        if (observations.Count > 0 && refraction.Count > 0)
        {
            bool contradicts = findings.Any(f => f.Kind == FoFindingKind.Cancelled) &&
                findings.Any(f => f.Kind is FoFindingKind.Request or FoFindingKind.Potential);
            // The two fields describe the same visit. Keep future requests after current results.
            findings = findings.Select(f => contradicts ? f with { Kind = f.Kind == FoFindingKind.Request ? FoFindingKind.Potential : f.Kind, HasConflict = true } : f)
                .OrderBy(f => f.Kind switch { FoFindingKind.Performed => 0, FoFindingKind.Cancelled => 1, FoFindingKind.Potential => 2, _ => 3 }).ToList();
        }
        // Within one field, preserve explicit paragraph order (including a later cancellation).
        if (FoClinicalContext.PeripheralRequest(consultation) is { } peripheral)
            findings.Add(findings.Any(f => f.Kind == FoFindingKind.Cancelled) ? peripheral with { Kind = FoFindingKind.Potential, HasConflict = true } : peripheral);
        var timings = findings.Where(f => f.Kind is FoFindingKind.Request or FoFindingKind.Potential)
            .Select(f => FoTiming.Read(consultation, f.Excerpt)).ToList();
        if (timings.Any(t => t.Ambiguous) || timings.Select(t => t.Due).Where(d => d.HasValue).Distinct().Count() > 1)
            findings = findings.Select(f => f.Kind is FoFindingKind.Request or FoFindingKind.Potential
                ? f with { Kind = FoFindingKind.Potential, AmbiguousTiming = true, HasConflict = true, Reason = "Délais FO contradictoires dans cette consultation : échéance à vérifier." } : f).ToList();
        var codes = FoCcam.FundusEvidence(consultation);
        if (codes.Length > 0)
        {
            bool contradictory = findings.Any(f => f.Kind == FoFindingKind.Cancelled) ||
                FoClinicalContext.Clauses(consultation.Text).Concat(FoClinicalContext.Clauses(consultation.RefractionText))
                    .Any(c => Has(Normalize(c), Exam) && Has(Normalize(c), NotDone));
            if (contradictory)
            {
                findings.RemoveAll(f => f.Kind == FoFindingKind.Performed);
                findings.Add(new(FoFindingKind.Potential, "Tarif.ACTE : " + codes,
                    "Code CCAM de FO et texte contradictoires : réalisation à vérifier.", HasConflict: true));
            }
            else findings.Insert(0, new(FoFindingKind.Performed, "Tarif.ACTE : " + codes,
                "Acte CCAM de FO / OCT-FO du cabinet enregistré ; réalisation à confirmer dans le dossier."));
        }
        return findings;
    }

    public static FoAnalysis? Analyze(IEnumerable<FoConsultation> consultations, DateTime now, DateTime? appointment = null)
    {
        var rows = consultations.Where(c => c.Date <= now).OrderBy(c => c.Date).ThenBy(c => c.Id, StringComparer.Ordinal).ToList();
        var hash = Hash("fo-chronology-ccam-v1\n" + string.Join("\n", rows.Select(c => $"{c.Id.Length}:{c.Id}|{c.Date:O}|{Hash(c.Text)}|{Hash(c.RefractionText)}|{Hash(c.CcamCodes)}|{Hash(c.LocalActCode)}|{c.ActLinkAvailable}")));
        var preparationDate = (appointment ?? now).Date;
        FoAnalysis? active = null;
        FoAnalysis? context = null;
        DateTime? activeDue = null;
        var annual = new FoAnnualFollowUp();
        bool latestPerformed = false;
        foreach (var group in rows.GroupBy(c => c.Date))
        {
            var events = group.SelectMany(c => ClinicalFindings(c).Select(f => (Consultation: c, Finding: f))).ToList();
            latestPerformed = events.Any(e => e.Finding.Kind == FoFindingKind.Performed);
            annual.Observe(group, events.Any(e => e.Finding.Kind == FoFindingKind.Cancelled),
                events.FirstOrDefault(e => e.Finding.Kind == FoFindingKind.Performed).Consultation);
            // Contextual mentions can suggest a manual check, but cannot override an explicit
            // cancellation/completion or establish that a new FO has been prescribed/performed.
            if (events.Any(e => e.Finding.Kind is FoFindingKind.Cancelled or FoFindingKind.Performed)) context = null;
            else
            {
                var candidate = group.Select(c => (Consultation: c, Finding: FoClinicalContext.Find(c)))
                    .FirstOrDefault(c => c.Finding != null);
                // Weak contextual suggestions are assessed on the latest visit only.
                context = candidate.Finding == null ? null : new(candidate.Consultation.Id, candidate.Consultation.Date, Clip(candidate.Finding.Excerpt),
                    FoStatus.Verify, candidate.Finding.Reason, hash, "", null);
            }
            // Distinct consultations with identical timestamps cannot establish a reliable order.
            var sameTimeConflict = group.Count() > 1 && events.Any(e => e.Finding.Kind is FoFindingKind.Request or FoFindingKind.Potential)
                && events.Any(e => e.Finding.Kind is FoFindingKind.Performed or FoFindingKind.Cancelled);
            foreach (var (consultation, finding) in events)
            {
                if (finding.Kind is FoFindingKind.Request or FoFindingKind.Potential)
                {
                    // A fresh explicit instruction reopens a previously fulfilled episode.
                    if (active == null || active.Status == FoStatus.ProbablyPerformed || finding.Kind == FoFindingKind.Request)
                    {
                        active = new(consultation.Id, consultation.Date, Clip(finding.Excerpt),
                            finding.Kind == FoFindingKind.Request ? FoStatus.Planned : FoStatus.Verify,
                            finding.Reason.Length > 0 ? finding.Reason : finding.Kind == FoFindingKind.Request ? "Consigne explicite retrouvée." : "Formulation à vérifier dans le dossier.",
                            hash, "", null, finding.HasConflict);
                        activeDue = finding.AmbiguousTiming ? null : FoTiming.Due(consultation, finding.Excerpt);
                    }
                    else active = active with { Status = FoStatus.Verify, HasConflict = active.HasConflict || finding.HasConflict, Reason = finding.Reason.Length > 0 ? finding.Reason : "Mention ultérieure incertaine.", LaterExcerpt = Clip(finding.Excerpt), LaterDate = consultation.Date };
                }
                else if (active != null && !sameTimeConflict)
                {
                    if (finding.Kind == FoFindingKind.Cancelled) active = null;
                    else active = active with { Status = FoStatus.ProbablyPerformed, HasConflict = false, Reason = finding.Reason.Length > 0 ? finding.Reason : "Mention de réalisation retrouvée ; à confirmer.", LaterExcerpt = Clip(finding.Excerpt), LaterDate = consultation.Date };
                }
            }
            if (active != null)
            {
                if (sameTimeConflict)
                    active = active with { Status = FoStatus.Verify, HasConflict = true, Reason = "Consultations de même date : chronologie incertaine." };
                else if (group.Key > active.SourceDate && active.Status != FoStatus.ProbablyPerformed &&
                         !events.Any(e => e.Finding.Kind is FoFindingKind.Request or FoFindingKind.Potential))
                    active = active with { Status = FoStatus.Verify, Reason = "Consultation ultérieure sans réalisation clairement établie.",
                        LaterDate = group.Key, LaterExcerpt = "Aucune réalisation de FO clairement retrouvée dans cette consultation." };
            }
        }
        // An explicit open instruction keeps priority. A completed episode can give way
        // to the annual review after one year, while chronic context survives silent visits.
        var annualReview = annual.Analyze(preparationDate, hash);
        var result = annualReview != null && (active == null || active.Status == FoStatus.ProbablyPerformed) ? annualReview : active ?? context;
        if (result != null && ReferenceEquals(result, active) && result.Status != FoStatus.ProbablyPerformed && activeDue.HasValue)
        {
            // Cabinet rule explicitly requested: a six-year renewal enters preparation at five years.
            // Other intervals are kept as written; uncertain chronology is never promoted to Planned.
            bool sixYears = activeDue.Value.Year - result.SourceDate.Year == 6 && activeDue.Value == result.SourceDate.Date.AddYears(6);
            var preparationFrom = sixYears ? result.SourceDate.Date.AddYears(5) : activeDue.Value;
            var future = preparationDate < preparationFrom;
            var reason = result.Reason + $" Échéance calculée depuis la consigne : {activeDue:dd/MM/yyyy}. " +
                (sixYears ? $"Règle du cabinet : préparation dès 5 ans, à partir du {preparationFrom:dd/MM/yyyy}. " : "") +
                (future ? "Rendez-vous avant la période de préparation : anticipation à vérifier." : "Période de préparation atteinte au rendez-vous.");
            result = result with { Status = future ? FoStatus.Verify : result.Status, Reason = reason, Due = activeDue.Value, PreparationFrom = preparationFrom,
                EvidenceHash = Hash(result.EvidenceHash + "|due:" + activeDue.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "|" + future) };
        }
        // A marked acuity drop at the latest visit, without a FO done at that visit, asks for a review.
        var drops = latestPerformed ? Array.Empty<FoAcuity.Drop>() : FoAcuity.LatestDrops(rows);
        if (drops.Count > 0)
        {
            var note = "Baisse d’acuité : " + string.Join(" ; ", drops.Select(FoAcuity.Describe)) + ". FO à discuter.";
            var acuityHash = "|acuity-v1|" + string.Join("|", drops.Select(FoAcuity.Describe));
            if (result == null || result.Status == FoStatus.ProbablyPerformed)
            {
                var after = drops[0].After;
                result = new(after.ConsultationId, after.Date, Clip(string.Join("\n", drops.Select(d => d.After.Line).Distinct())),
                    FoStatus.Verify, note, Hash(hash + acuityHash), "", null);
            }
            else result = result with { Reason = result.Reason + " " + note, EvidenceHash = Hash(result.EvidenceHash + acuityHash) };
        }
        if (result == null) return null;
        var latest = rows[^1];
        var latestCodes = FoCcam.Summarize(rows.Where(c => c.Date == latest.Date).Select(c => c.CcamCodes));
        return result with { Reason = result.Reason + $" Dernière consultation analysée : {latest.Date:dd/MM/yyyy}." +
            (latestCodes.Length == 0 ? "" : " CCAM : " + latestCodes + ".") };
    }

    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string Clip(string value) => value.Length <= 600 ? value : value[..600];
    public static string Label(FoStatus status) => status switch
    {
        FoStatus.Planned => "FO à prévoir", FoStatus.ProbablyPerformed => "FO probablement réalisé", _ => "À vérifier"
    };
}
