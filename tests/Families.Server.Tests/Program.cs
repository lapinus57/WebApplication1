using System.Text;
using ChatServeur.Families;
using EyeChat.Families;

int checks = 0;
var creditReads = 0;
var ovh = new FakeOvh();
void Check(bool condition, string message)
{
    if (!condition) throw new Exception("ÉCHEC : " + message);
    checks++;
}

var folder = Path.Combine(Path.GetTempPath(), "families-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(folder);
var dbPath = Path.Combine(folder, "families.db");
try
{
    var store = new FamilyStore(dbPath);

    // Post-it de StudioV : import du fichier copie par NumPI, RSE par couleur, suppression dans la copie seulement.
    var resumes = new ChatServeur.Resumes.ResumeStore(Path.Combine(folder, "resumes.db"));
    var copy = new FakeResumes();
    var rseColor = ChatServeur.Resumes.ResumeSettings.DefaultRseColor;
    var copyPath = Path.Combine(folder, "Tpostit.accdb");
    var importOne = await ChatServeur.Resumes.ResumeImport.RunAsync(copy, resumes, new(copyPath, rseColor, true));
    Check(importOne is { Read: 2, Added: 2, Rse: 2, Formatted: 1, Other: 2, Skipped: 1, Deleted: 2 } && copy.Rows.Select(r => r.NumPI).Order().SequenceEqual(new[] { 12, 13, 14 })
        && resumes.For(7).Select(p => p.NumPI).SequenceEqual(new[] { 11, 10 }) && resumes.For(8).Count == 0,
        "Post-it : seuls les RSE sont importés et retirés du fichier copie, les autres y restent");
    copy.Rows.Add(new(10, 7, new DateTime(2020, 1, 2), rseColor, "RSE corrigé"));
    var importTwo = await ChatServeur.Resumes.ResumeImport.RunAsync(copy, resumes, new(copyPath, rseColor, false));
    Check(importTwo is { Read: 1, Changed: 1, Deleted: 0, DeleteAsked: false } && copy.Rows.Count == 4 && resumes.Stats() is { PostIts: 2, Patients: 1, Rse: 2, MinNumPI: 10, MaxNumPI: 11 }
        && resumes.For(7).Last().Text == "RSE corrigé", "Post-it : réimport sans suppression, rien n'est retiré de la copie du serveur");
    var studioRefused = false;
    try { await ChatServeur.Resumes.ResumeImport.RunAsync(copy, resumes, new(copy.StudioDatabasePath(), rseColor, true)); }
    catch (InvalidOperationException ex) { studioRefused = ex.Message.Contains("base de StudioV"); }
    Check(studioRefused && copy.Rows.Count == 4, "Post-it : import refusé sur la base de StudioV elle-même");
    var cmp = ChatServeur.Resumes.ResumeImport.Compare(copy.StudioNumPIs(default), resumes.NumPIs(), rseColor);
    Check(cmp is { Studio: 4, StudioRse: 3, Both: 2, OnlyStudio: 2, OnlyStudioRse: 1, OnlyEyeChat: 0 } && cmp.MissingRseSample.SequenceEqual(new[] { 20 }), "Post-it : comparaison des NumPI avec StudioV");
    var importAll = await ChatServeur.Resumes.ResumeImport.RunAsync(copy, resumes, new(copyPath, rseColor, false, RseOnly: false));
    Check(importAll is { Read: 2, Added: 1, Other: 0 } && await resumes.RemoveOthersAsync(rseColor) == 1 && resumes.Stats() is { PostIts: 2, Rse: 2 },
        "Post-it : les post-it non RSE peuvent être retirés de la copie du serveur");
    await resumes.DiscardAsync(new[] { 9999 });
    var rseFile = ChatServeur.Resumes.ResumeTransfer.Export(resumes, "mot de passe export");
    var otherServer = new ChatServeur.Resumes.ResumeStore(Path.Combine(folder, "resumes-autre.db"));
    var transferSummary = await ChatServeur.Resumes.ResumeTransfer.ImportAsync(otherServer, ChatServeur.Resumes.ResumeTransfer.Read(rseFile, "mot de passe export"));
    var badPassword = "";
    try { ChatServeur.Resumes.ResumeTransfer.Read(rseFile, "mauvais mot de passe"); } catch (InvalidOperationException ex) { badPassword = ex.Message; }
    Check(otherServer.Stats() is { PostIts: 2, Rse: 2, Discarded: 1 } && transferSummary.Contains("2 ajoutés") && badPassword.Length > 0
        && !System.Text.Encoding.UTF8.GetString(rseFile).Contains(resumes.ExportRows()[0].Text),
        "Post-it RSE : export chiffré, import sur un autre serveur, mauvais mot de passe refusé");
    resumes.ClearDiscarded();
    resumes.SaveSettings(new(copyPath, rseColor, true));
    Check(await resumes.ResetAsync() == 2 && resumes.Stats() is { PostIts: 0, LastImportUtc: null } && resumes.Settings().FilePath == copyPath,
        "Post-it : remise à zéro de l'import, réglages gardés");
    // Tri du reste : textes semblables regroupés (chiffres, accents, ponctuation confondus).
    Check(ChatServeur.Resumes.PostItTriage.Key("Rappeler le 12/03/2024 !") == ChatServeur.Resumes.PostItTriage.Key("rappeler LE 5/4/24")
        && ChatServeur.Resumes.PostItTriage.Key("Dilatation à prévoir, OD") == "dilatation a prevoir od"
        && ChatServeur.Resumes.PostItTriage.Key("Dilatation à prévoir, OD", ChatServeur.Resumes.TriageGrouping.Mot) == "dilatation", "Tri : clé de regroupement");
    // Textes fictifs, à la manière des post-it de cotation.
    Check(ChatServeur.Resumes.PostItTriage.Kind("OR DE 20\n\nA RV") == "[Cotations] OR" && ChatServeur.Resumes.PostItTriage.Kind("OR 1ok  LUN\nDL MT et d") == "[Cotations] OR"
        && ChatServeur.Resumes.PostItTriage.Kind("Paul cs lun 1  ok\nJeanne  cs  len 1ok") == "[Cotations] CS"
        && ChatServeur.Resumes.PostItTriage.Kind("Paul CS 1ok LUN\nJeanne OR 1ok LUN") == "[Cotations] CS + OR"
        && ChatServeur.Resumes.PostItTriage.Kind("Paul 6 ok") == "[Cotations] délai seulement (1 ok…)"
        && ChatServeur.Resumes.PostItTriage.Kind("Pas de vaccin, or allergie") == null && ChatServeur.Resumes.PostItTriage.Kind("Mots croisés") == null,
        "Tri : post-it de cotation reconnus quels que soient les prénoms (« or » minuscule ignoré)");
    var triRows = new List<ChatServeur.Resumes.StudioPostIt>
    {
        new(30, 5, new DateTime(2024, 3, 12), 65535, "Rappeler le 12/03"), new(31, 6, new DateTime(2024, 4, 5), 65535, "rappeler le 5/04"),
        new(32, 7, null, 255, "Allergie pénicilline"), new(33, 8, null, 255, "Rappeler le 1/1"),
    };
    var triGroups = ChatServeur.Resumes.PostItTriage.Groups(triRows, new HashSet<int> { 33 }, ChatServeur.Resumes.TriageGrouping.Texte);
    Check(triGroups.Count == 2 && triGroups[0] is { Count: 2, Sample: "rappeler le 5/04" } && triGroups[1].Key == "allergie penicilline"
        && ChatServeur.Resumes.PostItTriage.Groups(triRows, new HashSet<int>(), ChatServeur.Resumes.TriageGrouping.Texte, "PENICILLINE").Single().Count == 1
        && ChatServeur.Resumes.PostItTriage.Groups(triRows, new HashSet<int>(), ChatServeur.Resumes.TriageGrouping.Texte, null, 255).Sum(g => g.Count) == 2,
        "Tri : groupes (déjà décidés exclus), recherche sans accents, filtre par couleur");
    Check(await resumes.DiscardAsync(new[] { 30, 31, 31 }) == 2 && resumes.Discarded().SetEquals(new[] { 30, 31 }) && resumes.Stats().Discarded == 2
        && ChatServeur.Resumes.ResumeImport.Compare(new() { [30] = 65535, [40] = 1 }, new(), rseColor, resumes.Discarded()) is { Discarded: 1, OnlyStudio: 1 }
        && resumes.ClearDiscarded() == 2, "Tri : post-it jugés inutiles retenus, comptés à part dans la comparaison, remis à trier");
    var kept = await resumes.UpsertAsync(new[] { triRows[2] }, rseColor, rseOnly: false, kind: "utile");
    await resumes.UpsertAsync(new[] { triRows[2] }, rseColor, rseOnly: false);
    Check(kept.Stored.Single() == 32 && resumes.For(7).Single().Kind == "utile" && resumes.Stats().Useful == 1 && await resumes.RemoveOthersAsync(rseColor) == 0,
        "Tri : post-it utile gardé (et pas retiré avec les non RSE)");

    // Photo Vitale
    var vitale = new List<VitaleRow>
    {
        new(1, "DUPONT", "MARTIN", "Marie", new DateTime(1980, 5, 1), "HASHCARTE1", 0, true, new DateTime(2010, 1, 1), null) { UsualName = "DUPONT", Sex = "F", LastConsultation = new DateTime(2019, 3, 2) },
        new(2, "DUPONT", "", "Lucas", new DateTime(2012, 5, 1), "HASHCARTE1", 6, null, null, new DateTime(2030, 1, 1)),
    };
    await store.ReplaceVitaleAsync(vitale, "export-vitale.csv");
    var loaded = store.LoadVitale();
    Check(loaded.Count == 2 && loaded[0] == vitale[0] && loaded[1] == vitale[1], "Photo Vitale relue à l'identique");
    await store.ReplaceVitaleAsync(vitale.Take(1).ToList(), "autre.csv");
    Check(store.VitaleCount() == 1 && store.Meta("vitale_file") == "autre.csv", "Un nouvel import Vitale remplace le précédent");

    // Paiements : le NIR n'est jamais stocké, ni son empreinte
    var csv = "IdPayeur;DateFacture;NomPayeur;PrenomPayeur;NomBeneficiaire;PrenomBeneficiaire;NIRBeneficiaire\n"
        + ";2025-02-03;CPAM;;ROUX;Léa;2850357463012\n"
        + ";2025-02-10;CPAM;;ROUX;Claire;2850357463012\n"
        + ";2025-03-10;CPAM;;GRIS;Marc;1700357000111\n";
    var rows = PaymentLinks.ReadCsv(new StringReader(csv));
    var batch = await store.AddPaymentsAsync(rows, "paiements-2025.csv");
    Check(batch.Lines == 3 && batch.First == new DateTime(2025, 2, 3) && batch.Last == new DateTime(2025, 3, 10), "Export des paiements enregistré");
    var payments = store.LoadPayments();
    Check(payments[0].Card == payments[1].Card && payments[0].Card != payments[2].Card && payments[0].Card == $"{batch.Id}:1" && payments[0].Batch == batch.Id.ToString(),
        "Cartes réduites à un numéro de groupe par export");
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    var bytes = Encoding.Latin1.GetString(File.ReadAllBytes(dbPath) .Concat(File.Exists(dbPath + "-wal") ? File.ReadAllBytes(dbPath + "-wal") : Array.Empty<byte>()).ToArray());
    Check(!bytes.Contains("2850357463012") && !bytes.Contains(rows[0].Card), "Ni NIR ni empreinte dans la base");
    var second = await store.AddPaymentsAsync(rows, "paiements-2026.csv");
    Check(store.PaymentBatches().Count == 2 && store.LoadPayments().Count == 6, "Deuxième export ajouté");
    await store.DeletePaymentBatchAsync(second.Id);
    Check(store.PaymentBatches().Single().Id == batch.Id && store.LoadPayments().Count == 3, "Export supprimé");

    // Décisions : la plus récente l'emporte pour une même paire
    await store.AddDecisionAsync(new FamilyDecision(FamilyDecisionKind.Separate, 12, 11), "secretariat");
    await store.AddDecisionAsync(new FamilyDecision(FamilyDecisionKind.Join, 11, 12), "secretariat");
    await store.AddDecisionAsync(new FamilyDecision(FamilyDecisionKind.Validate, 0, 0, "3,4"), "secretariat");
    var decisions = store.LoadDecisions();
    Check(decisions.Count == 2 && decisions.Any(d => d is { Kind: FamilyDecisionKind.Join, A: 11, B: 12 }) && decisions.Any(d => d.Kind == FamilyDecisionKind.Validate && d.Members == "3,4"),
        "Décisions : regrouper après séparer = regroupés");

    // Résultat d'un calcul
    var scanner = new FamilyScanner { Today = new DateTime(2026, 11, 24) };
    foreach (var day in new[] { new DateTime(2025, 3, 2), new DateTime(2026, 3, 2) })
    {
        scanner.Add(new ScanRow(501, day, day.AddHours(9), null, null, "", "BRUN", "", "Ana", "4 rue B", "Metz", new[] { "0601000501" }, Array.Empty<string>(), false));
        scanner.Add(new ScanRow(502, day, day.AddHours(9), null, null, "", "BRUN", "", "Eli", "4 rue B", "Metz", new[] { "0601000501" }, Array.Empty<string>(), false));
        scanner.Add(new ScanRow(503, day, day.AddHours(11), null, null, "", "ROSE", "", "Ines", "8 rue R", "Metz", new[] { "0601000503" }, Array.Empty<string>(), false));
    }
    var result = scanner.Finish();
    await store.SaveResultAsync(result, FamilyScanReport.Anonymous(result));
    var members = store.Memberships(new[] { 501, 502, 503, 999 });
    Check(members.Count == 2 && members.All(m => m.FamilyNumber == 1 && !m.ToReview) && members[0].Why.Contains("Ana BRUN et Eli BRUN") && members[0].Why.Contains("même adresse"),
        "Familles des patients du jour, avec le pourquoi");
    Check(members[0].Members.SequenceEqual(new[] { 501, 502 }) && members[0].Links.Single() is { A: 501, B: 502 } link0 && link0.Reasons.Contains("même adresse")
        && !link0.Reasons.Contains("BRUN"), "Membres et relations transmis au poste, sans nom dans les raisons");
    Check(store.FamilyCount() == 1 && store.FamilyCount(toReviewOnly: true) == 0 && store.Families(patientId: 502).Single().Members.Count == 2, "Recherche d'une famille par patient");
    Check(store.Meta("last_report")!.Contains("Familles") && store.Meta("last_run_utc") != null, "Rapport anonymisé conservé");
    await store.SaveResultAsync(result, "");
    Check(store.FamilyCount() == 1, "Un nouveau calcul remplace le précédent");

    // Réponses des postes à « Famille à vérifier »
    var chain = new ScanFamily { Number = 1, HasChain = true };
    chain.Members.AddRange(new[] { 701, 702, 703 });
    chain.Questions.Add(new FamilyQuestion(701, 702, LinkStrength.Moyenne, true, new[] { 701 }, new[] { 702, 703 }));
    var chainResult = new ScanResult
    {
        Families = new[] { chain },
        PatientsById = new[] { 701, 702, 703 }.ToDictionary(id => id, id => new PatientInfo { Id = id, Name = "Patient " + id, LastSeen = new DateTime(2026, 1, 1) }),
    };
    var solidLink = new PatientLink { A = 703, B = 704, Strength = LinkStrength.Forte, SameHouseholdNow = true, Reasons = "même adresse" };
    var weakLink = new PatientLink { A = 704, B = 705, Strength = LinkStrength.Moyenne, SameHouseholdNow = true, Reasons = "même nom" };
    var big = new ScanFamily { Number = 2, HasChain = true };
    big.Members.AddRange(new[] { 703, 704, 705 });
    big.Questions.Add(new FamilyQuestion(704, 705, LinkStrength.Moyenne, true, new[] { 703, 704 }, new[] { 705 }));
    var bigResult = new ScanResult
    {
        Families = new[] { big }, Links = new[] { solidLink, weakLink },
        PatientsById = new[] { 703, 704, 705 }.ToDictionary(id => id, id => new PatientInfo { Id = id, Name = "Patient " + id, LastSeen = new DateTime(2026, 1, 1) }),
    };
    var solidStore = new FamilyStore(Path.Combine(folder, "solid.db"));
    await solidStore.SaveResultAsync(bigResult, "");
    Check(solidStore.Memberships(new[] { 703, 704 }).All(m => !m.ToReview), "Famille à vérifier, mais ces deux-là ont un lien fort direct : pas de question");
    Check(solidStore.Memberships(new[] { 704, 705 }).All(m => m.ToReview && m.ReviewReason == "lien moyen ou faible entre ces personnes"), "Lien direct moyen : question");
    Check(solidStore.Memberships(new[] { 703, 705 }).All(m => m.ToReview && m.ReviewReason == "pas de lien direct entre ces personnes"), "Pas de lien direct : question");
    var answerStore = new FamilyStore(Path.Combine(folder, "answers.db"));
    await answerStore.SaveResultAsync(chainResult, "");
    Check(answerStore.Memberships(new[] { 701, 702 }).All(m => m.ToReview && m.SubGroup == 0 && m.Why.StartsWith("À vérifier")), "Famille à vérifier : la question sera posée");
    Check(await answerStore.RecordAnswerAsync(new[] { 702, 701 }, together: true, "poste ACCUEIL") == 1, "Réponse « Regrouper » enregistrée");
    Check(answerStore.Memberships(new[] { 701, 702 }).All(m => !m.ToReview && m.SubGroup == 0), "Confirmés ensemble : plus de question, sur aucun poste");
    Check(answerStore.Memberships(new[] { 701, 702, 703 }).All(m => m.ToReview), "Une autre personne de la famille ce jour-là : on redemande");
    await answerStore.RecordAnswerAsync(new[] { 702, 703 }, together: false, "poste ACCUEIL");
    var apart = answerStore.Memberships(new[] { 702, 703 });
    Check(apart.Single(m => m.PatientId == 702).SubGroup != apart.Single(m => m.PatientId == 703).SubGroup, "Gardés séparés : groupes différents, immédiatement");
    Check(answerStore.LoadDecisions().Count == 2 && answerStore.FamilyCount(toReviewOnly: true) == 1, "Réponses gardées pour le prochain calcul ; la famille reste à vérifier sur la page");
    Check(await answerStore.RecordAnswerAsync(new[] { 702 }, together: true, "x") == 0, "Une seule personne : rien à enregistrer");

    // Questions simples de la page et journal anonymisé
    var qStore = new FamilyStore(Path.Combine(folder, "questions.db"));
    await qStore.SaveResultAsync(bigResult, "");
    var pending = qStore.PendingQuestions();
    Check(pending.Single() is { Family: 2, A: 704, B: 705, Bridge: true } q1 && q1.SideB.SequenceEqual(new[] { 705 }) && q1.Reasons == "même nom" && qStore.QuestionCounts().Pending == 1,
        "Question en attente : le lien qui décide, avec la séparation si non");
    await qStore.AnswerQuestionAsync(704, 705, together: false, "admin");
    Check(qStore.PendingQuestions().Count == 0 && qStore.Memberships(new[] { 704, 705 }).Select(m => m.SubGroup).Distinct().Count() == 2,
        "Réponse « non » : plus de question, rappels séparés tout de suite");
    await qStore.SaveResultAsync(bigResult, "");
    Check(qStore.PendingQuestions().Count == 0, "Après un nouveau calcul, la question répondue n'est pas reposée");
    await qStore.RecordAnswerAsync(new[] { 703, 704 }, together: true, "poste ACCUEIL");
    var log = qStore.AnonymousLog();
    Check(log.Contains("Question : n° 704 et n° 705 vivent-ils ensemble aujourd'hui ?") && log.Contains("Réponse : Non") && log.Contains("Si non, la famille se sépare en : n° 703, n° 704 | n° 705")
        && log.Contains("n° 703 – n° 704 (forte) : même adresse") && log.Contains("[poste] ") && log.Contains("Réponse : Regrouper") && !log.Contains("Patient 70"),
        "Journal anonymisé : questions de la page et des postes, relations, réponses, sans nom");


// ---------- Page d'administration, servie pour de vrai ----------
{
    var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder(new Microsoft.AspNetCore.Builder.WebApplicationOptions
    {
        ApplicationName = typeof(Serveur.Pages.FamiliesModel).Assembly.GetName().Name, EnvironmentName = "Development"
    });
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Logging.ClearProviders();
    builder.Services.AddRazorPages().AddApplicationPart(typeof(Serveur.Pages.FamiliesModel).Assembly);
    builder.Services.AddAuthentication("test").AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, TestAuth>("test", null);
    builder.Services.AddAuthorization();
    var pageStore = new FamilyStore(Path.Combine(folder, "page.db"));
    builder.Services.AddSingleton(pageStore);
    builder.Services.AddSingleton<FamilyRebuild>();
    var registry = new ChatServeur.ClientUpdate.ClientVersionRegistry(folder);
    registry.Record("PC-ACCUEIL", "Accueil", "0.1.34.0", DateTime.UtcNow);
    registry.Record("PC-DOCTEUR", "Docteur", "0.1.38.0", DateTime.UtcNow);
    builder.Services.AddSingleton(registry);
    var serverInstall = Path.Combine(folder, "installation");
    Directory.CreateDirectory(serverInstall);
    builder.Services.AddSingleton(new ChatServeur.ClientUpdate.ServerSelfUpdate(serverInstall, false, "ChatServeur"));
    Microsoft.AspNetCore.DataProtection.DataProtectionBuilderExtensions.SetApplicationName(builder.Services.AddDataProtection(), "EyeChat.Tests");
    builder.Services.AddSingleton<ChatServeur.SmsMail.ISmsMailAgenda, PageAgenda>();
    builder.Services.AddSingleton(sp => new ChatServeur.SmsMail.SmsMailServerSettings(
        sp.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(), Path.Combine(folder, "sms-mail-settings.dat")));
    builder.Services.AddSingleton(new ChatServeur.SmsMail.AgendaSnapshot(Path.Combine(folder, "agenda-pre-lecture.db")));
    builder.Services.AddSingleton<ChatServeur.SmsMail.AgendaSnapshotService>();
    builder.Services.AddSingleton(new EyeChat.SmsMail.SmsMailHistoryStore(Path.Combine(folder, "sms-mail-history.db")));
    builder.Services.AddSingleton(sp => new ChatServeur.SmsMail.SmsMailDelivery(sp.GetRequiredService<ChatServeur.SmsMail.SmsMailServerSettings>(),
        sp.GetRequiredService<EyeChat.SmsMail.SmsMailHistoryStore>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ChatServeur.SmsMail.SmsMailDelivery>.Instance,
        new HttpClient(ovh)));
    builder.Services.AddSingleton(sp => new ChatServeur.SmsMail.SmsCredits(sp.GetRequiredService<ChatServeur.SmsMail.SmsMailServerSettings>(),
        Microsoft.Extensions.Logging.Abstractions.NullLogger<ChatServeur.SmsMail.SmsCredits>.Instance,
        (sms, _) => { creditReads++; return Task.FromResult(sms.Sender == "PEU" ? 12m : 123.5m); }));
    builder.Services.AddDbContext<ChatServeur.ChatDbContext>(o => Microsoft.EntityFrameworkCore.SqliteDbContextOptionsBuilderExtensions.UseSqlite(o, $"Data Source={Path.Combine(folder, "chat.db")}"));
    builder.Services.AddScoped<ChatServeur.Deployment.DeploymentConfigurationStore>();
    builder.Services.AddScoped<ChatServeur.Deployment.DeploymentEditor>();
    builder.Services.AddSingleton(new ChatServeur.Diagnostics.TelemetryStore(Path.Combine(folder, "telemetry.db")));
    builder.Services.AddSingleton(new ChatServeur.Diagnostics.ServerFacts(DateTime.UtcNow.AddHours(-3), DateTime.Now.AddDays(10), false, false, true));
    builder.Services.AddScoped<ChatServeur.Diagnostics.DiagnosticChecks>();
    builder.Services.AddSingleton(new ChatServeur.Resumes.ResumeStore(Path.Combine(folder, "resumes-page.db")));
    builder.Services.AddSingleton<ChatServeur.Resumes.IResumeSource>(new FakeResumes());
    builder.Services.AddSingleton(p => new ChatServeur.Resumes.ResumeBook(p.GetRequiredService<ChatServeur.Resumes.ResumeStore>()));
    builder.Services.AddSingleton<ChatServeur.Resumes.IResumeConsultationSource>(new FakeConsultations());
    var app = builder.Build();
    using (var scope = app.Services.CreateScope())
        scope.ServiceProvider.GetRequiredService<ChatServeur.ChatDbContext>().Database.EnsureCreated();
    app.UseAuthentication(); app.UseAuthorization();
    app.MapRazorPages();
    await app.StartAsync();
    var address = app.Urls.First();
    using var http = new HttpClient { BaseAddress = new Uri(address) };

    var page = System.Net.WebUtility.HtmlDecode(await http.GetStringAsync("/Families"));
    string Token0(string html) => System.Text.RegularExpressions.Regex.Match(html, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value;

    // Configuration complète des postes (.eyechatsetup) importée depuis l'administration.
    var configResponse = await http.GetAsync("/Configuration");
    var configPage = System.Net.WebUtility.HtmlDecode(await configResponse.Content.ReadAsStringAsync());
    if (!configResponse.IsSuccessStatusCode) Console.WriteLine(configPage[..Math.Min(4000, configPage.Length)]);
    Check(configPage.Contains("Aucune configuration complète"), "Configuration : page affichée, rien sur le serveur");
    async Task<string> ImportSetup(string json)
    {
        var form = new MultipartFormDataContent();
        form.Add(new StringContent(Token0(await http.GetStringAsync("/Configuration"))), "__RequestVerificationToken");
        form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(json)), "file", "EyeChat_Configuration.eyechatsetup");
        return System.Net.WebUtility.HtmlDecode(await (await http.PostAsync("/Configuration?handler=Import", form)).Content.ReadAsStringAsync());
    }
    // Même forme que l'export du poste (Newtonsoft, propriétés en PascalCase).
    var setup = """
        { "FormatVersion": 1, "Users": [ { "Username": "accueil", "DisplayName": "Accueil" }, { "Username": "docteur", "DisplayName": "Docteur" } ],
          "UserSettings": { "accueil": "{ \"Theme\": \"Dark\" }" },
          "Workstations": [ { "Name": "PC-ACCUEIL", "ShiftF9Exam": "0fd57f3d-3e0f-46cf-8800-ff5a5a969449", "CtrlF9Exam": "11111111-2222-3333-4444-555555555555" } ],
          "Exams": [ { "Id": "0fd57f3d-3e0f-46cf-8800-ff5a5a969449", "Index": 0, "Name": "OCT", "Color": "#FF0000" } ], "Rooms": [ "Salle 1", "Salle 2" ] }
        """;
    var importedSetup = await ImportSetup(setup);
    Check(importedSetup.Contains("Configuration importée : 2 utilisateur(s), 1 poste(s), 1 examen(s), 2 salle(s)") && importedSetup.Contains("PC-ACCUEIL")
        && importedSetup.Contains("Salle 2"), "Configuration complète importée et résumée");
    Check(importedSetup.Contains(">OCT</td>") && importedSetup.Contains(">examen supprimé</td>"), "Raccourcis des postes : nom de l'examen, pas son identifiant");
    Check((await ImportSetup("{ \"Users\": [] }")).Contains("au moins un utilisateur et un poste")
        && (await ImportSetup("pas du json")).Contains("n'est pas une configuration complète"), "Fichier vide ou invalide refusé, configuration gardée");
    using (var scope = app.Services.CreateScope())
    {
        var savedSetup = await scope.ServiceProvider.GetRequiredService<ChatServeur.Deployment.DeploymentConfigurationStore>().LoadAsync();
        Check(savedSetup?.Workstations.Single().ShiftF9Exam == "0fd57f3d-3e0f-46cf-8800-ff5a5a969449" && savedSetup.Rooms.Count == 2, "Configuration du serveur : celle du dernier fichier valide");
    }
    // Modifier sur le serveur comme dans le générateur du poste : utilisateurs (F5-F8), postes (F9-F12).
    async Task<string> PostConfig(string handler, Dictionary<string, string> fields)
    {
        fields["__RequestVerificationToken"] = Token0(await http.GetStringAsync("/Configuration"));
        return System.Net.WebUtility.HtmlDecode(await (await http.PostAsync("/Configuration?handler=" + handler, new FormUrlEncodedContent(fields))).Content.ReadAsStringAsync());
    }
    var addedUser = await PostConfig("SaveUser", new() { ["UserForm.Name"] = "Dr Martin", ["UserForm.Initials"] = "DM", ["UserForm.IsSecretariat"] = "true",
        ["UserForm.Shortcuts[ShortcutF5Refraction]"] = "RAS" });
    Check(addedUser.Contains("Utilisateur « Dr Martin » ajouté") && addedUser.Contains("3 utilisateur(s)"), "Utilisateur ajouté depuis le serveur");
    var editUserPage = System.Net.WebUtility.HtmlDecode(await http.GetStringAsync("/Configuration?user=Dr%20Martin"));
    Check(editUserPage.Contains("Modifier « Dr Martin »") && editUserPage.Contains("value=\"RAS\"") && editUserPage.Contains("value=\"DM\""), "Utilisateur rouvert pour modification");
    await PostConfig("SaveUser", new() { ["UserOriginal"] = "accueil", ["UserForm.Name"] = "Accueil RDC", ["UserForm.Shortcuts[ShortcutF6Orthoptie]"] = "CV" });
    Check((await PostConfig("SaveUser", new() { ["UserForm.Name"] = "Dr Martin" })).Contains("existe déjà"), "Doublon d'utilisateur refusé");
    var postePage = await PostConfig("SavePoste", new() { ["PosteForm.Name"] = "Ortho 9", ["PosteForm.Exams[ShiftF9Exam]"] = "0fd57f3d-3e0f-46cf-8800-ff5a5a969449" });
    Check(postePage.Contains("Poste « Ortho 9 » ajouté") && postePage.Contains("2 poste(s)"), "Poste ajouté avec son raccourci");
    await PostConfig("SavePoste", new() { ["PosteOriginal"] = "PC-ACCUEIL", ["PosteForm.Name"] = "PC-ACCUEIL", ["PosteForm.Exams[CtrlF12Exam]"] = "0fd57f3d-3e0f-46cf-8800-ff5a5a969449" });
    var secPage = await PostConfig("SavePoste", new() { ["PosteForm.Name"] = "Sec 1", ["PosteForm.Secretariat"] = "true", ["PosteForm.DayPostIt"] = "read", ["PosteForm.HotKeys"] = "off" });
    Check(secPage.Contains(">Lecture seule (encaissement)</td>") && ChatServeur.Deployment.SecretariatPostes.PolicyFor("Sec 1", null).DayPostIt == "read"
        && ChatServeur.Deployment.SecretariatPostes.PolicyFor("Sec 1", null).HotKeys == "off" && secPage.Contains(">Désactivés</td>"),
        "Post-it du jour réglé par poste");
    Check(secPage.Contains("Messages du Secrétariat reçus sur : <strong>Sec 1</strong>") && secPage.Contains(">reçoit</td>") && ChatServeur.Deployment.SecretariatPostes.Matches("Sec 1", "PC-X")
        && !ChatServeur.Deployment.SecretariatPostes.Matches("Ortho 9", "PC-Y"), "Poste coché « Secrétariat »");
    await PostConfig("DeletePoste", new() { ["name"] = "Sec 1" });
    Check(!ChatServeur.Deployment.SecretariatPostes.Configured, "Plus de poste coché : Secrétariat d'après les comptes");
    await PostConfig("DeleteUser", new() { ["name"] = "docteur" });
    var afterDelete = await PostConfig("DeletePoste", new() { ["name"] = "Ortho 9" });
    Check(afterDelete.Contains("2 utilisateur(s), 1 poste(s)"), "Suppression d'un utilisateur et d'un poste");
    using (var scope = app.Services.CreateScope())
    {
        var edited = await scope.ServiceProvider.GetRequiredService<ChatServeur.Deployment.DeploymentConfigurationStore>().LoadAsync();
        var renamed = edited!.UserSettings["Accueil RDC"];
        Check(edited.Users.Any(u => u.Username == "Accueil RDC") && !edited.UserSettings.ContainsKey("accueil") && renamed.Contains("\"ShortcutF6Orthoptie\": \"CV\"")
            && renamed.Contains("\"Theme\": \"Dark\"") && renamed.Contains("\"SelectedUser\": \"Accueil RDC\""),
            "Renommage : réglages suivis, réglages inconnus de la page gardés");
        var pc = edited.Workstations.Single();
        Check(pc.Name == "PC-ACCUEIL" && pc.CtrlF12Exam == "0fd57f3d-3e0f-46cf-8800-ff5a5a969449" && pc.ShiftF9Exam == "", "Raccourcis du poste modifiés");
        Check(edited.Users.Single(u => u.Username == "Dr Martin").IsSecretariat, "Secrétariat enregistré");
        var chat = scope.ServiceProvider.GetRequiredService<ChatServeur.ChatDbContext>();
        var known = chat.KnownUsers.Select(k => k.Username).ToList();
        Check(!known.Contains("accueil") && known.Contains("docteur") && known.Contains("Dr Martin") && known.Contains("Accueil RDC"),
            "Utilisateurs importés ou ajoutés : comptes connus du serveur ; « accueil » renommé, pas de doublon");
        Check(chat.GroupMemberships.Any(m => m.Username == "Dr Martin" && m.GroupName == "Secrétariat")
            && chat.GroupMemberships.Any(m => m.Username == "Accueil RDC" && m.GroupName == "A Tous") && !chat.GroupMemberships.Any(m => m.Username == "accueil"), "Groupes A Tous et Secrétariat enregistrés");
        var renamedRow = chat.KnownUsers.Single(k => k.Username == "Dr Martin");
        renamedRow.DisplayName = "Docteur Martin (modifié)";
        chat.SaveChanges();
        await ChatServeur.Deployment.KnownUsersSync.SyncAsync(chat, new[] { ("Dr Martin", "Dr Martin", "", false), ("Nouveau", "Nouveau", "", false) }, missingOnly: true);
        Check(chat.KnownUsers.Single(k => k.Username == "Dr Martin").DisplayName == "Docteur Martin (modifié)" && chat.KnownUsers.Any(k => k.Username == "Nouveau")
            && chat.GroupMemberships.Any(m => m.Username == "Dr Martin" && m.GroupName == "Secrétariat"),
            "Démarrage : seuls les comptes absents sont ajoutés, les autres ne bougent pas");
    }
    // Page Diagnostic : vérification complète et télémétrie.
    var diag = System.Net.WebUtility.HtmlDecode(await http.GetStringAsync("/Diagnostic"));
    Check(diag.Contains("Vérification du serveur") && diag.Contains("Clé de poste (StationKey)") && diag.Contains("tout appareil du réseau")
        && diag.Contains("Mot de passe par défaut") && diag.Contains("Renouveler le certificat") && diag.Contains("Lecture de l'agenda du jour")
        && diag.Contains("Copie hors du serveur"), "Diagnostic : sécurité, certificat, agenda et sauvegardes vérifiés");
    var csvResponse = await http.GetAsync("/Diagnostic?handler=Export&days=7");
    Check(csvResponse.Content.Headers.ContentDisposition?.FileName?.Contains("eyechat-diagnostic") == true
        && (await csvResponse.Content.ReadAsStringAsync()).Contains("type;nom;precision"), "Diagnostic : export CSV anonyme");
    var setupExportForm = new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = Token0(await http.GetStringAsync("/Configuration")) });
    var exportedSetup = await http.PostAsync("/Configuration?handler=Export", setupExportForm);
    var exportedJson = await exportedSetup.Content.ReadAsStringAsync();
    Check(exportedSetup.Content.Headers.ContentDisposition?.FileName?.Contains(".eyechatsetup") == true
        && ChatServeur.Deployment.DeploymentConfigurationStore.Parse(exportedJson).Users.Count == 2 && exportedJson.Contains("\"Salle 2\""), "Export : fichier .eyechatsetup réimportable");
    // Utilisateurs affichés sur les postes (connus du serveur) mais absents de la configuration : proposés, puis ajoutés.
    using (var scope = app.Services.CreateScope())
    {
        var chatDb = scope.ServiceProvider.GetRequiredService<ChatServeur.ChatDbContext>();
        chatDb.UserSettings.Add(new ChatServeur.UserSetting { Username = "Nouveau", SettingsJson = "{\"Initials\":\"NV\",\"ShortcutF5Refraction\":\"RAS\"}" });
        chatDb.SaveChanges();
    }
    var configWithMissing = System.Net.WebUtility.HtmlDecode(await http.GetStringAsync("/Configuration"));
    Check(configWithMissing.Contains("affiché(s) sur les postes") && configWithMissing.Contains("Nouveau"), "Configuration : utilisateurs des postes absents signalés");
    var addedKnown = System.Net.WebUtility.HtmlDecode(await (await http.PostAsync("/Configuration?handler=AddKnownUsers", new FormUrlEncodedContent(new Dictionary<string, string>
        { ["__RequestVerificationToken"] = Token0(configWithMissing) }))).Content.ReadAsStringAsync());
    using (var scope = app.Services.CreateScope())
    {
        var editor = scope.ServiceProvider.GetRequiredService<ChatServeur.Deployment.DeploymentEditor>();
        var nouveau = await editor.UserAsync("Nouveau");
        Check(addedKnown.Contains("ajouté(s) à la configuration") && !addedKnown.Contains("affiché(s) sur les postes") && (await editor.MissingKnownUsersAsync()).Count == 0
            && nouveau is { Initials: "NV" } && nouveau.Shortcuts["ShortcutF5Refraction"] == "RAS", "Configuration : utilisateurs des postes ajoutés avec leurs réglages");
    }
    using (var scope = app.Services.CreateScope())
    {
        var editor = scope.ServiceProvider.GetRequiredService<ChatServeur.Deployment.DeploymentEditor>();
        var chatDb = scope.ServiceProvider.GetRequiredService<ChatServeur.ChatDbContext>();
        await ChatServeur.Deployment.KnownUsersSync.SyncAsync(chatDb, new[] { ("Nouveau", "Nouveau", "", false) });
        var renamed = await editor.UserAsync("Nouveau");
        renamed!.Name = "Nouveau Nom";
        await editor.SaveUserAsync("Nouveau", renamed);
        var config = await scope.ServiceProvider.GetRequiredService<ChatServeur.Deployment.DeploymentConfigurationStore>().LoadAsync();
        var knownNames = chatDb.KnownUsers.AsQueryable().Select(k => k.Username).ToList();
        Check(knownNames.Contains("Nouveau Nom") && !knownNames.Contains("Nouveau") && config!.Users.Count(u => u.Username.StartsWith("Nouveau")) == 1
            && chatDb.UserSettings.AsQueryable().Any(u => u.Username == "Nouveau Nom") && !chatDb.UserSettings.AsQueryable().Any(u => u.Username == "Nouveau")
            && (await editor.MissingKnownUsersAsync()).Count == 0, "Configuration : utilisateur renommé (même compte), pas de doublon");
    }

    Check(page.Contains("Familles reconstituées") && page.Contains("0 famille(s)"), "Page affichée (base vide)");
    string Token(string html) => System.Text.RegularExpressions.Regex.Match(html, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value;

    async Task<string> Upload(string handler, string content, string name)
    {
        var form = new MultipartFormDataContent();
        form.Add(new StringContent(Token(await http.GetStringAsync("/Families"))), "__RequestVerificationToken");
        form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(content)), "file", name);
        var response = await http.PostAsync("/Families?handler=" + handler, form);
        return System.Net.WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
    }
    var vitaleCsv = "PAT_ID;NOM;NOM_NAISSANCE;PRENOM;NAISSANCE;CARTE;QUALITE;ACTIF;CREATION;FIN_VALIDITE\n1;DUPONT;;Marie;1980-05-01;H1;0;1;2010-01-01;\n2;DUPONT;;Lucas;2012-05-01;H1;6;1;2012-06-01;\n";
    var afterVitale = await Upload("Vitale", vitaleCsv, "export-vitale.csv");
    Check(afterVitale.Contains("Photo de la carte Vitale importée : 2 fiches") && pageStore.VitaleCount() == 2, "Import de la photo Vitale depuis la page");
    var afterPayments = await Upload("Payments", csv, "paiements.csv");
    Check(afterPayments.Contains("Export des paiements ajouté : 3 factures") && afterPayments.Contains("paiements.csv") && !afterPayments.Contains("2850357463012"),
        "Ajout d'un export des paiements depuis la page");

    await pageStore.SaveResultAsync(result, FamilyScanReport.Anonymous(result));
    var withFamily = System.Net.WebUtility.HtmlDecode(await http.GetStringAsync("/Families?Patient=501"));
    Check(withFamily.Contains("Famille 1") && withFamily.Contains("Ana BRUN") && withFamily.Contains("même adresse"), "Famille d'un patient, avec le pourquoi");
    var join = new FormUrlEncodedContent(new Dictionary<string, string>
    {
        ["__RequestVerificationToken"] = Token(withFamily), ["first"] = "502", ["second"] = "503"
    });
    var joined = System.Net.WebUtility.HtmlDecode(await (await http.PostAsync("/Families?handler=Join", join)).Content.ReadAsStringAsync());
    Check(joined.Contains("seront regroupés") && pageStore.LoadDecisions().Single() is { Kind: FamilyDecisionKind.Join, A: 502, B: 503 }, "Regroupement enregistré");
    var remove = new FormUrlEncodedContent(new Dictionary<string, string>
    {
        ["__RequestVerificationToken"] = Token(withFamily), ["patient"] = "501", ["members"] = "501,502"
    });
    await http.PostAsync("/Families?handler=Remove", remove);
    Check(pageStore.LoadDecisions().Any(d => d is { Kind: FamilyDecisionKind.Separate, A: 501, B: 502 }), "Retrait du foyer enregistré");
    // Question simple sur la page
    var chainLink = new PatientLink { A = 901, B = 902, Strength = LinkStrength.Moyenne, SameHouseholdNow = true, Reasons = "venus ensemble 2 fois" };
    var pageFamily = new ScanFamily { Number = 1, HasChain = true };
    pageFamily.Members.AddRange(new[] { 901, 902 });
    pageFamily.Questions.Add(new FamilyQuestion(901, 902, LinkStrength.Moyenne, true, new[] { 901 }, new[] { 902 }));
    await pageStore.SaveResultAsync(new ScanResult
    {
        Families = new[] { pageFamily }, Links = new[] { chainLink },
        PatientsById = new Dictionary<int, PatientInfo>
        {
            [901] = new() { Id = 901, Name = "Jeanne FICTIVE", LastSeen = new DateTime(2026, 2, 2), Address = "1 RUE DES TESTS METZ" },
            [902] = new() { Id = 902, Name = "Hugo FICTIF", LastSeen = new DateTime(2026, 3, 3) },
        },
    }, "");
    var questions = System.Net.WebUtility.HtmlDecode(await http.GetStringAsync("/Families"));
    Check(questions.Contains("Jeanne FICTIVE et Hugo FICTIF vivent-ils ensemble aujourd'hui ?") && questions.Contains("venus ensemble 2 fois") && questions.Contains("1 RUE DES TESTS METZ")
        && questions.Contains("Si non, la famille se sépare en"), "Page : question simple avec coordonnées et séparation");
    var answer = new FormUrlEncodedContent(new Dictionary<string, string>
    {
        ["__RequestVerificationToken"] = Token(questions), ["a"] = "901", ["b"] = "902", ["answer"] = "oui"
    });
    var answered = System.Net.WebUtility.HtmlDecode(await (await http.PostAsync("/Families?handler=Answer", answer)).Content.ReadAsStringAsync());
    Check(answered.Contains("Noté : 901 et 902 vivent ensemble") && answered.Contains("Aucune question en attente"), "Page : réponse enregistrée");
    var download = await http.GetAsync("/Families?handler=Log");
    var logText = await download.Content.ReadAsStringAsync();
    Check(download.Content.Headers.ContentDisposition?.FileName?.Contains("journal-anonymise") == true && logText.Contains("Réponse : Oui") && !logText.Contains("FICTIVE") && !logText.Contains("RUE DES TESTS"),
        "Page : journal anonymisé téléchargé, sans nom ni adresse");
    var clients = System.Net.WebUtility.HtmlDecode(await http.GetStringAsync("/Clients"));
    // Mise à jour du serveur : vérification du dossier de publication (la mise à jour elle-même ne tourne que sous Windows).
    Check(clients.Contains("Mettre à jour le serveur") && clients.Contains("comme application"), "Page Postes : bloc de mise à jour du serveur");
    var publish = Path.Combine(folder, "publishserveur");
    Directory.CreateDirectory(publish);
    async Task<string> CheckServer(string path)
    {
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
            { ["__RequestVerificationToken"] = Token(System.Net.WebUtility.HtmlDecode(await http.GetStringAsync("/Clients"))), ["ServerFolder"] = path });
        return System.Net.WebUtility.HtmlDecode(await (await http.PostAsync("/Clients?handler=CheckServer", form)).Content.ReadAsStringAsync());
    }
    Check((await CheckServer("")).Contains("Indiquez le dossier") && (await CheckServer("relatif\\dossier")).Contains("chemin complet")
        && (await CheckServer(Path.Combine(folder, "absent"))).Contains("ne trouve pas ce dossier")
        && (await CheckServer(serverInstall)).Contains("déjà installé")
        && (await CheckServer(publish)).Contains("pas une publication du serveur"), "Dossier de publication refusé : vide, relatif, absent, installation, sans le serveur");
    var mainDll = typeof(ChatServeur.ClientUpdate.ServerSelfUpdate).Assembly.Location;
    File.Copy(mainDll, Path.Combine(publish, Path.GetFileName(mainDll)));
    // Sous Windows, la publication doit aussi contenir le programme (Serveur.exe ; ici celui du test).
    if (OperatingSystem.IsWindows() && Environment.ProcessPath is { } exe && File.Exists(exe))
        File.Copy(exe, Path.Combine(publish, Path.GetFileName(exe)), overwrite: true);
    var okCheck = await CheckServer(publish);
    Check(okCheck.Contains("Publication trouvée : version") && !System.Text.RegularExpressions.Regex.IsMatch(okCheck, "name=\"handler\"[^>]*UpdateServer[^>]*disabled")
        && okCheck.Contains("Mettre à jour maintenant"), "Publication du serveur reconnue : mise à jour proposée");
    Check(ChatServeur.ClientUpdate.ServerSelfUpdate.Script.Contains("$PreservedFileNames = @('appsettings.json'")
        && ChatServeur.ClientUpdate.ServerSelfUpdate.Script.Contains("-ieq 'data'"), "Script : data et appsettings.json conservés");
    Check(clients.Contains("Versions des postes") && clients.Contains("PC-ACCUEIL") && clients.Contains("à mettre à jour") && clients.Contains("0.1.38.0 </strong>") == false
        && clients.Contains("(sur PC-DOCTEUR)"), "Page Postes : versions et postes à mettre à jour");
    var folderForm = new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = Token(clients), ["UpdateFolder"] = @"\\NAS\uptEye" });
    var savedFolder = System.Net.WebUtility.HtmlDecode(await (await http.PostAsync("/Clients", folderForm)).Content.ReadAsStringAsync());
    Check(savedFolder.Contains("Dossier des mises à jour enregistré") && registry.UpdateFolder == @"\\NAS\uptEye", "Page Postes : dossier des mises à jour enregistré");
    // Page SMS et mail : import d'un fichier exporté d'un poste, puis sauvegarde
    var smsPage = System.Net.WebUtility.HtmlDecode(await http.GetStringAsync("/SmsMail"));
    Check(smsPage.Contains("Aucune configuration encore") && smsPage.Contains("Docteur René MULLER"), "Page SMS et mail : vide au départ, formulaire prérempli");
    var fromStation = new Client.SmsMail.Configuration.SmsMailSettings { Cabinet = "Cabinet du poste" };
    fromStation.Sms.ServiceName = "sms-xy1"; fromStation.Sms.ApplicationSecret = "CLE-SECRETE"; fromStation.Sms.ConsumerKey = "CONSO";
    fromStation.Email.SmtpHost = "smtp.example.fr"; fromStation.Email.Password = "MDP-SMTP";
    var upload = new MultipartFormDataContent();
    upload.Add(new StringContent(Token(smsPage)), "__RequestVerificationToken");
    upload.Add(new StringContent("mot de passe du fichier"), "password");
    upload.Add(new ByteArrayContent(Client.SmsMail.Services.SmsMailConfigFile.Export(fromStation, "mot de passe du fichier")), "file", "config.eyeconfig");
    var imported = System.Net.WebUtility.HtmlDecode(await (await http.PostAsync("/SmsMail?handler=Import", upload)).Content.ReadAsStringAsync());
    var serverSettings = app.Services.GetRequiredService<ChatServeur.SmsMail.SmsMailServerSettings>().Load();
    Check(imported.Contains("Configuration importée") && imported.Contains("Cabinet du poste") && imported.Contains("Enregistré — laisser vide pour garder") && !imported.Contains("CLE-SECRETE")
        && serverSettings!.Sms.ApplicationSecret == "CLE-SECRETE" && serverSettings.Email.Password == "MDP-SMTP", "Page SMS et mail : import, secrets gardés sur le serveur, jamais affichés");
    var badUpload = new MultipartFormDataContent();
    badUpload.Add(new StringContent(Token(smsPage)), "__RequestVerificationToken");
    badUpload.Add(new StringContent("mauvais mot de passe"), "password");
    badUpload.Add(new ByteArrayContent(Client.SmsMail.Services.SmsMailConfigFile.Export(fromStation, "mot de passe du fichier")), "file", "config.eyeconfig");
    var refused = System.Net.WebUtility.HtmlDecode(await (await http.PostAsync("/SmsMail?handler=Import", badUpload)).Content.ReadAsStringAsync());
    Check(refused.Contains("Mot de passe incorrect"), "Page SMS et mail : mauvais mot de passe refusé");
    var exportForm = new FormUrlEncodedContent(new Dictionary<string, string>
        { ["__RequestVerificationToken"] = Token(smsPage), ["password"] = "sauvegarde du serveur", ["confirm"] = "sauvegarde du serveur" });
    var exported = await http.PostAsync("/SmsMail?handler=Export", exportForm);
    var backup = Client.SmsMail.Services.SmsMailConfigFile.Import(await exported.Content.ReadAsByteArrayAsync(), "sauvegarde du serveur");
    Check(exported.Content.Headers.ContentDisposition?.FileName?.EndsWith(".eyeconfig") == true && backup.Sms.ApplicationSecret == "CLE-SECRETE",
        "Page SMS et mail : sauvegarde chiffrée téléchargée, réimportable");
    // Recalcul au démarrage : sans familles, ou quand le moteur a changé depuis le dernier calcul
    var rebuild = app.Services.GetRequiredService<FamilyRebuild>();
    Check(rebuild.NeedsRebuildAtStartup(), "Moteur jamais utilisé pour ce calcul : recalcul au démarrage");
    pageStore.SetMeta("engine_version", FamilyRebuild.EngineVersion);
    Check(!rebuild.NeedsRebuildAtStartup(), "Même moteur et familles présentes : pas de recalcul au démarrage");
    pageStore.SetMeta("engine_version", "ancienne-version");
    Check(rebuild.NeedsRebuildAtStartup(), "Serveur mis à jour : recalcul au démarrage");
    // Formulaire complet : paramètres, modèles, alertes et heures annoncées ; secrets vides = gardés
    var form = System.Net.WebUtility.HtmlDecode(await http.GetStringAsync("/SmsMail"));
    var fields = new Dictionary<string, string>
    {
        ["__RequestVerificationToken"] = Token(form), ["Form.Cabinet"] = "Cabinet Formulaire", ["Form.CabinetAddress"] = "1 rue A, 57000 Metz",
        ["Form.AppointmentDurationMinutes"] = "20", ["Form.Subject"] = "Rappel", ["Form.SmsTemplate"] = "Bonjour [PRENOMS]", ["Form.EmailTemplate"] = "<p>[PRENOMS]</p>",
        ["Form.SmsMinimumFamilySize"] = "2", ["Form.UseEyeEmailFamilies"] = "true", ["Form.AdjustReminderTimes"] = "true",
        ["Form.ReminderTimeRules"] = "11:30 → 11:20\n18h00 -> 17h50", ["Form.Alerts"] = "1440 ; Rappel la veille\n60 ; Une heure avant",
        ["Form.SmsServiceName"] = "sms-xy1", ["Form.SmtpHost"] = "smtp.example.fr", ["Form.SmtpPort"] = "587", ["Form.ImapPort"] = "993",
        ["Form.MailFrom"] = "cabinet@example.fr", ["Form.SmsApplicationSecret"] = "", ["Form.MailPassword"] = "",
    };
    var saved = System.Net.WebUtility.HtmlDecode(await (await http.PostAsync("/SmsMail?handler=Save", new FormUrlEncodedContent(fields))).Content.ReadAsStringAsync());
    var afterSave = app.Services.GetRequiredService<ChatServeur.SmsMail.SmsMailServerSettings>().Load()!;
    Check(saved.Contains("Paramètres enregistrés pour tous les postes") && afterSave.Cabinet == "Cabinet Formulaire" && afterSave.AppointmentDurationMinutes == 20
        && afterSave.SmsMinimumFamilySize == 2 && afterSave.ReminderTimeRules.Count == 2 && afterSave.ReminderTimeRules[1].From == new TimeSpan(18, 0, 0)
        && afterSave.Alerts.Select(a => a.OffsetMinutes).SequenceEqual(new[] { 1440, 60 }) && afterSave.Alerts[0].Label == "Rappel la veille"
        && afterSave.Sms.ApplicationSecret == "CLE-SECRETE" && afterSave.Email.Password == "MDP-SMTP" && afterSave.Email.SenderAddress == "cabinet@example.fr",
        "Page SMS et mail : paramètres et modèles enregistrés, secrets vides gardés");
    // Page Fiche RDV : en-tête, textes et mise en page de la fiche ; la page SMS et mail ne les efface pas.
    var fiche = System.Net.WebUtility.HtmlDecode(await http.GetStringAsync("/FicheRdv"));
    Check(fiche.Contains("Fiche de rendez-vous") && fiche.Contains("Votre prochain rendez-vous est fixé au :") && fiche.Contains("srcdoc="),
        "Page Fiche RDV affichée avec l'aperçu");
    var ficheFields = new Dictionary<string, string>
    {
        ["__RequestVerificationToken"] = Token(fiche), ["Form.Cabinet"] = "Cabinet Formulaire", ["Form.Specialty"] = "MALADIES DES YEUX",
        ["Form.Address"] = "1 rue A, 57000 Metz", ["Form.Phone"] = "03 00 00 00 00", ["Form.Fax"] = "", ["Form.Contact"] = "rdv@example.fr",
        ["Form.Layout.IntroOne"] = "Votre rendez-vous :", ["Form.Layout.IntroMany"] = "Vos rendez-vous :", ["Form.Layout.NoAppointment"] = "Rien de prévu.",
        ["Form.Layout.Note"] = "Prévenez-nous en cas d'absence.", ["Form.Layout.MailNote"] = "", ["Form.Layout.MailSubject"] = "{titre} | {cabinet}",
        ["Form.Layout.FontScalePercent"] = "110", ["Form.Layout.MarginTopMm"] = "15", ["Form.Layout.MarginSideMm"] = "200", ["Form.Layout.ShowForNames"] = "false", ["PreviewFamily"] = "true",
    };
    var ficheSaved = System.Net.WebUtility.HtmlDecode(await (await http.PostAsync("/FicheRdv?handler=Save", new FormUrlEncodedContent(ficheFields))).Content.ReadAsStringAsync());
    var ficheSettings = app.Services.GetRequiredService<ChatServeur.SmsMail.SmsMailServerSettings>().Load()!;
    Check(ficheSaved.Contains("Réglages de la fiche RDV enregistrés") && ficheSettings.CabinetContact == "rdv@example.fr" && ficheSettings.CabinetFax == ""
        && ficheSettings.FamilyCardLayout.IntroMany == "Vos rendez-vous :" && !ficheSettings.FamilyCardLayout.ShowForNames
        && ficheSettings.FamilyCardLayout.FontScalePercent == 110 && ficheSettings.FamilyCardLayout.MarginSideMm == 40
        && ficheSettings.Sms.ApplicationSecret == "CLE-SECRETE", "Fiche RDV enregistrée (marge plafonnée, case décochée, autres réglages gardés)");
    Check(ficheSaved.Contains("Vos rendez-vous :") && ficheSaved.Contains("Famille | Cabinet Formulaire") == false
        && ficheSaved.Contains("Rendez-vous de la famille | Cabinet Formulaire") && !ficheSaved.Contains("class=\"for\""),
        "Aperçu : textes enregistrés, objet du mail, sans « Pour … »");
    await http.PostAsync("/SmsMail?handler=Save", new FormUrlEncodedContent(new Dictionary<string, string>(fields) { ["__RequestVerificationToken"] = Token(System.Net.WebUtility.HtmlDecode(await http.GetStringAsync("/SmsMail"))) }));
    var afterSms = app.Services.GetRequiredService<ChatServeur.SmsMail.SmsMailServerSettings>().Load()!;
    Check(afterSms.CabinetContact == "rdv@example.fr" && afterSms.CabinetSpecialty == "MALADIES DES YEUX" && afterSms.FamilyCardLayout.FontScalePercent == 110,
        "Page SMS et mail enregistrée : l'en-tête et la mise en page de la fiche sont gardés");
    var creditsForm = new Dictionary<string, string> { ["__RequestVerificationToken"] = Token(System.Net.WebUtility.HtmlDecode(await http.GetStringAsync("/SmsMail"))) };
    var notConfigured = System.Net.WebUtility.HtmlDecode(await (await http.PostAsync("/SmsMail?handler=Credits", new FormUrlEncodedContent(creditsForm))).Content.ReadAsStringAsync());
    Check(notConfigured.Contains("Crédits SMS") && notConfigured.Contains("Complétez les paramètres du compte SMS OVH") && creditReads == 0,
        "Crédits SMS : compte incomplet signalé, OVH pas interrogé");
    var smsStore = app.Services.GetRequiredService<ChatServeur.SmsMail.SmsMailServerSettings>();
    var withSms = smsStore.Load()!;
    withSms.Sms.ApplicationKey = "AK"; withSms.Sms.ConsumerKey = "CK-SECRET"; withSms.Sms.Sender = "CABINET";
    await smsStore.SaveAsync(withSms);
    var creditsPage = System.Net.WebUtility.HtmlDecode(await (await http.PostAsync("/SmsMail?handler=Credits", new FormUrlEncodedContent(creditsForm))).Content.ReadAsStringAsync());
    var cachedPage = System.Net.WebUtility.HtmlDecode(await http.GetStringAsync("/SmsMail"));
    Check(creditsPage.Contains("123,5</strong> crédit(s) restant(s)") && !creditsPage.Contains("CK-SECRET") && !creditsPage.Contains("bientôt épuisés")
        && cachedPage.Contains("123,5</strong>") && creditReads == 1, "Crédits SMS affichés, relus sur demande, gardés quelques minutes, sans secret");
    withSms.Sms.Sender = "PEU"; await smsStore.SaveAsync(withSms);
    var lowPage = System.Net.WebUtility.HtmlDecode(await (await http.PostAsync("/SmsMail?handler=Credits", new FormUrlEncodedContent(creditsForm))).Content.ReadAsStringAsync());
    Check(lowPage.Contains("12</strong>") && lowPage.Contains("bientôt épuisés"), "Crédits SMS bas : alerte affichée");
    var snapPage = System.Net.WebUtility.HtmlDecode(await http.GetStringAsync("/SmsMail"));
    var rebuilt = System.Net.WebUtility.HtmlDecode(await (await http.PostAsync("/SmsMail?handler=Snapshot", new FormUrlEncodedContent(creditsForm))).Content.ReadAsStringAsync());
    Check(snapPage.Contains("Pré-lecture de l'agenda") && snapPage.Contains("Pas encore faite") && rebuilt.Contains("Agenda relu.") && rebuilt.Contains("Dernière lecture : <strong>" + DateTime.Now.ToString("dd/MM/yyyy")),
        "Page SMS et mail : pré-lecture de l'agenda affichée et relue à la demande");
    var smsHistory = app.Services.GetRequiredService<EyeChat.SmsMail.SmsMailHistoryStore>();
    var delivery = app.Services.GetRequiredService<ChatServeur.SmsMail.SmsMailDelivery>();
    foreach (var (key, phone) in new[] { ("sms-parti", "0611111111"), ("sms-pas-parti", "0622222222") })
    {
        await smsHistory.ReserveAsync(new EyeChat.SmsMail.HistoryReservation { Key = key, ReservationKeys = new() { key + "-famille" }, Channel = "SMS", Contact = phone, Body = "Rappel", ProviderService = "sms-xy1" });
        await smsHistory.UpdateAsync(key, Client.SmsMail.Services.MessageSender.UncertainStatus);
    }
    var uncertainPage = System.Net.WebUtility.HtmlDecode(await http.GetStringAsync("/SmsMail"));
    Check(uncertainPage.Contains("2 SMS au résultat non confirmé") && uncertainPage.Contains("Vérifier chez OVH"), "SMS non confirmés signalés sur la page");
    ovh.Outgoing = new() { [101] = "+33611111111" };
    var verified = System.Net.WebUtility.HtmlDecode(await (await http.PostAsync("/SmsMail?handler=VerifySms", new FormUrlEncodedContent(creditsForm))).Content.ReadAsStringAsync());
    var keysAfter = await smsHistory.LoadReservedKeysAsync();
    var parti = await smsHistory.GetAsync("sms-parti");
    Check(verified.Contains("1 SMS n'étaient pas partis") && verified.Contains("1 SMS étaient bien partis") && !verified.Contains("au résultat non confirmé")
        && parti?.ProviderId == 101 && keysAfter.Contains("sms-parti-famille") && !keysAfter.Contains("sms-pas-parti") && !keysAfter.Contains("sms-pas-parti-famille"),
        "SMS non confirmés vérifiés chez OVH : le parti reste envoyé, l'autre redevient renvoyable");
    await smsHistory.ReserveAsync(new EyeChat.SmsMail.HistoryReservation { Key = "sms-sans-credit", ReservationKeys = new() { "sans-credit-famille" }, Channel = "SMS", Contact = "0633333333", Body = "Rappel", ProviderService = "sms-xy1" });
    var refusedSend = await delivery.SendAsync(new Client.SmsMail.Services.PreparedMessage { Key = "sms-sans-credit", Channel = "SMS", Contact = "0633333333", Body = "Rappel" }, false);
    var keysRefused = await smsHistory.LoadReservedKeysAsync();
    Check(refusedSend.Status.Contains("crédits SMS épuisés") && !refusedSend.Accepted && !keysRefused.Contains("sms-sans-credit") && !keysRefused.Contains("sans-credit-famille"),
        "SMS refusé par OVH (plus de crédits) : noté non envoyé et renvoyable");
    ovh.Credits = 1;
    var tooFew = new List<Client.SmsMail.Services.PreparedMessage> { new() { Key = "a", Channel = "SMS", Contact = "0611111111", Body = "x" }, new() { Key = "b", Channel = "SMS", Contact = "0622222222", Body = "x" } };
    string blocked = "";
    try { await delivery.ValidateAsync(tooFew); } catch (InvalidOperationException ex) { blocked = ex.Message; }
    ovh.Credits = 10; var allowed = true;
    try { await delivery.ValidateAsync(tooFew); } catch (InvalidOperationException) { allowed = false; }
    Check(blocked.Contains("Crédits SMS insuffisants : 1 restant(s) pour 2 SMS") && allowed, "Envoi bloqué avant de partir quand les crédits ne suffisent pas");
    fields["Form.Alerts"] = "la veille";
    var badAlert = System.Net.WebUtility.HtmlDecode(await (await http.PostAsync("/SmsMail?handler=Save", new FormUrlEncodedContent(fields))).Content.ReadAsStringAsync());
    Check(badAlert.Contains("Alerte illisible") && app.Services.GetRequiredService<ChatServeur.SmsMail.SmsMailServerSettings>().Load()!.Alerts.Count == 2,
        "Page SMS et mail : saisie illisible refusée, rien n'est changé");
    var postIt = new FormUrlEncodedContent(new Dictionary<string, string>
    {
        ["__RequestVerificationToken"] = Token(form), ["from"] = "2026-01-01", ["to"] = "2026-06-30", ["pseudonymize"] = "true",
        ["password"] = "mot de passe post-it", ["confirm"] = "mot de passe post-it", ["kind"] = "postits"
    });
    var postItFile = await http.PostAsync("/SmsMail?handler=PostIts", postIt);
    var postItBytes = await postItFile.Content.ReadAsByteArrayAsync();
    var postItJson = Client.SmsMail.Services.DiagnosticPackage.Decrypt(postItBytes, "mot de passe post-it");
    Check(postItFile.Content.Headers.ContentDisposition?.FileName?.StartsWith("PostIt_2026-01-01") == true && postItJson.Contains("dilatation") && !postItJson.Contains("FICTIVE"),
        "Page SMS et mail : export des post-it chiffré et pseudonymisé");
    // Page Résumés : import du fichier copie, patient, comparaison.
    var resumesPage = System.Net.WebUtility.HtmlDecode(await http.GetStringAsync("/Resumes"));
    Check(resumesPage.Contains("Pas encore d'import") && resumesPage.Contains("value=\"12648392\""), "Page Résumés affichée (couleur RSE par défaut)");
    var resumeImport = System.Net.WebUtility.HtmlDecode(await (await http.PostAsync("/Resumes?handler=Import", new FormUrlEncodedContent(new[]
    {
        new KeyValuePair<string, string>("__RequestVerificationToken", Token(resumesPage)), new("FilePath", "\"C:\\copie\\Tpostit.accdb\""),
        new("RseColor", "12648392"), new("RseOnly", "true"), new("RseOnly", "false"), new("DeleteImported", "true"), new("DeleteImported", "false"),
    }))).Content.ReadAsStringAsync());
    var resumeStore = app.Services.GetRequiredService<ChatServeur.Resumes.ResumeStore>();
    Check(resumeImport.Contains("Import terminé : 2 post-it lus") && resumeImport.Contains("2 autres post-it (pas RSE) laissés dans le fichier") && resumeImport.Contains("2 supprimés du fichier copie") && resumeStore.Stats().Rse == 2
        && resumeStore.Settings() is { FilePath: "C:\\copie\\Tpostit.accdb", DeleteImported: true, RseOnly: true }, "Page Résumés : import et réglages enregistrés");
    var resumeOne = System.Net.WebUtility.HtmlDecode(await http.GetStringAsync("/Resumes?Patient=7"));
    Check(resumeOne.Contains("RSE du 02/01/2020") && resumeOne.Contains("IVT OD n°3"), "Page Résumés : post-it d'un patient");
    Check(resumeOne.Contains("Remettre l'import à zéro") && !resumeOne.Contains("post-it non RSE</button>"), "Page Résumés : bouton de remise à zéro, rien de non RSE à retirer");
    var resumeCmp = System.Net.WebUtility.HtmlDecode(await (await http.PostAsync("/Resumes?handler=Compare", new FormUrlEncodedContent(new[]
        { new KeyValuePair<string, string>("__RequestVerificationToken", Token(resumesPage)) }))).Content.ReadAsStringAsync());
    Check(resumeCmp.Contains("Pas encore dans EyeChat : 2 (dont 1 RSE)") && resumeCmp.Contains(": 20"), "Page Résumés : comparaison avec StudioV");
    // Aperçu des 4 présentations du résumé (texte fictif).
    var fictive = string.Join("\n", new[]
    {
        "Ne supporte pas : collyre X", "Diabète NID depuis 2018", "Pachymétrie :", "OD = 558 µm (TO Brute = 18) -> 17", "OG = 560 µm (TO Brute = 16) -> 15",
        "ŒIL DROIT", "**********", "printemps 2003 : Opéré CATARACTE OD", "20/08/24 : 15ème injection EYLEA OD", "17/12/24 : Opéré ectropion OD Dr B.",
        "ŒIL GAUCHE", "**********", "06/12/12 : 1ère injection LUCENTIS OG", "07/01/13 : 2ème injection LUCENTIS OG", "08/02/13 : 3ème injection LUCENTIS OG",
        "31/07/13 : OCT Dr A. fine lame de DSR OG,", "contrôle mi septembre", "oct 2022 : TO 19 sous GANFORT",
    });
    var parsed = ChatServeur.Resumes.ResumeView.Parse(fictive);
    var cataract = parsed.Entries.Single(e => e.Text.Contains("CATARACTE"));
    Check(cataract is { Eye: ChatServeur.Resumes.ResumeEye.Right, Approximate: true } && cataract.Date == new DateTime(2003, 4, 1) && cataract.Is("Chirurgie"),
        "Résumé : date approximative (printemps), section œil droit, chirurgie");
    var octLine = parsed.Entries.Single(e => e.Is("OCT"));
    Check(octLine.Eye == ChatServeur.Resumes.ResumeEye.Left && octLine.Text.Contains("contrôle mi septembre") && octLine.Date == new DateTime(2013, 7, 31),
        "Résumé : ligne de suite rattachée à la ligne datée");
    var groups = ChatServeur.Resumes.ResumeView.Group(parsed.Entries.Where(e => ChatServeur.Resumes.ResumeView.Matches(e, ChatServeur.Resumes.ResumeEye.Left)));
    Check(groups.Count(g => g.Series != null) == 1 && groups.Single(g => g.Series != null).Series!.Entries.Count == 3 && groups.Single(g => g.Series != null).Series!.Drug == "LUCENTIS",
        "Résumé : série de 3 injections LUCENTIS OG regroupée");
    Check(parsed.Outline.Select(o => o.Title).SequenceEqual(new[] { "Œil droit", "2003", "2024", "Œil gauche", "2012", "2013", "2022" }), "Résumé : plan (sections et années)");
    var twice = ChatServeur.Resumes.ResumeView.Parse("oct 2002 : début du TT pour HTO : TIMOPTOL 0,25 LP\nnov 2003 : mettre TIMOPTOL 0,50 LP\n\nRSE recopié :\noct 2002 : début du TT  pour HTO : TIMOPTOL 0,25 LP\nNov 2003 : mettre TIMOPTOL 0,50 LP.");
    Check(twice.Duplicates == 2 && twice.Entries.Count(e => e.Text.Contains("TIMOPTOL")) == 2, "Résumé : lignes en double (deux RSE qui se recopient) masquées");
    var block = ChatServeur.Resumes.ResumeView.Parse(string.Join("\n", new[]
    {
        "oct 2020 :  SANS  TRAITEMENT  TOD -  TOG :       18        21", "                    Tonus rectifié     -1       -1      17   20", "",
        "                     OCT        FOD : Papille  excavée", "                                     pas de perte de fibres   RNFL 101", "                 => NERFS OPTIQUES NORMAUX ODG", "",
        "fev 2021:  SANS  TRAITEMENT  TOD -  TOG :  25  28", "                   =>  Tonus trop fort,  mettre MONOPROST", "",
        "25/03/25 : FOD : Papille excavée", "                    => NERF OPTIQUE OD NORMAL",
    }));
    Check(block.Entries.Count == 3 && block.Entries[0].Text.Contains("RNFL 101") && block.Entries[0].Text.Contains("NERFS OPTIQUES NORMAUX") && block.Entries[0].Is("OCT") && block.Entries[0].Is("Tonus")
        && block.Entries[1].Date == new DateTime(2021, 2, 1) && block.Entries[1].Is("Traitement") && block.Entries[2].Text.Contains("NERF OPTIQUE OD"),
        "Résumé : bloc daté avec lignes en retrait (même après une ligne vide) gardé sous sa date");
    var cards = ChatServeur.Resumes.ResumeView.Synthesis(parsed, fictive);
    Check(cards.Single(c => c.Title == "À savoir").Lines[0].Contains("Ne supporte pas") && cards.Single(c => c.Title.StartsWith("Tonus")).Lines[0].Contains("OD 558 µm · OG 560 µm (TO corrigé 17 / 15)")
        && cards.Single(c => c.Title == "Injections").Lines.Any(l => l.StartsWith("OG : LUCENTIS 3")) && cards.Single(c => c.Title.StartsWith("Traitement")).Lines[0].Contains("GANFORT"),
        "Résumé : cartes de synthèse (à savoir, pachymétrie, injections, traitement)");
    Check(ChatServeur.Resumes.ResumeView.ReadDate("en 2019 il a eu…").Date == new DateTime(2019, 1, 1) && ChatServeur.Resumes.ResumeView.ReadDate("10/10 P2").Date == null
        && ChatServeur.Resumes.ResumeView.ReadDate("31/02/14 : x").Date == null && ChatServeur.Resumes.ResumeView.ReadDate("05/03/99 : x").Date == new DateTime(1999, 3, 5),
        "Résumé : dates reconnues ou refusées");
    await resumeStore.UpsertAsync(new[] { new ChatServeur.Resumes.StudioPostIt(500, 99, new DateTime(2025, 1, 1), 12648392, fictive) }, 12648392);
    foreach (var (vue, expected) in new[] { ("A", "Injections LUCENTIS OG · 3 injections"), ("B", "id=\"y2013\""), ("C", "OD 558 µm · OG 560 µm"), ("D", "class=\"lvl0\" href=\"#l5\">Œil droit") })
    {
        var view = System.Net.WebUtility.HtmlDecode(await http.GetStringAsync($"/Resumes/Apercu?Patient=99&Vue={vue}&Onglet=OG"));
        Check(view.Contains(expected) && view.Contains("Essayer les présentations") && !view.Contains("en double masquée"), $"Aperçu du résumé : présentation {vue}");
    }
    await resumeStore.UpsertAsync(new[] { new ChatServeur.Resumes.StudioPostIt(501, 98, new DateTime(2024, 1, 1), 12648392, "oct 2002 : TIMOPTOL 0,25 LP"),
        new ChatServeur.Resumes.StudioPostIt(502, 98, new DateTime(2025, 1, 1), 12648392, "oct 2002 : TIMOPTOL 0,25 LP\nnov 2003 : TIMOPTOL 0,50 LP") }, 12648392);
    var doubled = System.Net.WebUtility.HtmlDecode(await http.GetStringAsync("/Resumes/Apercu?Patient=98&Vue=B"));
    Check(doubled.Contains("1 ligne(s) en double masquée(s)") && doubled.Contains("les 2 post-it RSE") && doubled.Contains("2 lignes affichées"), "Aperçu : doublons entre deux RSE masqués et signalés");
    var searched = await http.GetStringAsync("/Resumes/Apercu?Patient=99&Vue=D&Q=lucentis");
    Check(searched.Contains("<mark>LUCENTIS</mark>") && searched.Contains("3 ligne(s)"), "Aperçu D : recherche surlignée");
    var filtered = System.Net.WebUtility.HtmlDecode(await http.GetStringAsync("/Resumes/Apercu?Patient=99&Vue=B&Yeux=OD&Theme=Chirurgie"));
    Check(filtered.Contains("2 lignes affichées") && filtered.Contains("ectropion"), "Aperçu B : filtre œil et thème");
    var longest = System.Net.WebUtility.HtmlDecode(await http.GetStringAsync("/Resumes/Apercu"));
    Check(longest.Contains("href=\"?Patient=99&Vue=C\""), "Aperçu : patients aux RSE les plus longs proposés");
    // Résumé EyeChat modifiable : création depuis les RSE, modification, conflit, suppression, reprise, saisie, pachymétrie.
    var book = app.Services.GetRequiredService<ChatServeur.Resumes.ResumeBook>();
    async Task<string> PostResume(string handler, string page, params (string Key, string Value)[] fields)
    {
        var form = new List<KeyValuePair<string, string>> { new("__RequestVerificationToken", Token(page)) };
        form.AddRange(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)));
        return System.Net.WebUtility.HtmlDecode(await (await http.PostAsync($"/Resumes/Patient?Patient=99&handler={handler}", new FormUrlEncodedContent(form))).Content.ReadAsStringAsync());
    }
    var editPage = System.Net.WebUtility.HtmlDecode(await http.GetStringAsync("/Resumes/Patient?Patient=99"));
    Check(editPage.Contains("Créer le résumé depuis les RSE StudioV") && editPage.Contains("Pas encore de résumé EyeChat"), "Résumé EyeChat : pas encore créé");
    var created = await PostResume("Sync", editPage);
    var expectedLines = ChatServeur.Resumes.ResumeView.Parse(fictive).Entries.Count;
    Check(created.Contains($"Résumé EyeChat créé : {expectedLines} ligne(s)") && book.Entries(99).Count == expectedLines && created.Contains("Reprendre les nouveautés"),
        "Résumé EyeChat : créé depuis les RSE StudioV, une ligne par date");
    Check((await PostResume("Sync", created)).Contains($"Rien de nouveau dans les RSE de StudioV ({expectedLines} ligne(s) déjà reprises)"), "Résumé EyeChat : reprise sans doublon");
    var ectropion = book.Entries(99).Single(e => e.Text.Contains("ectropion"));
    var savedLine = await PostResume("Save", created, ("id", ectropion.Id.ToString()), ("version", ectropion.Version.ToString()), ("date", "18/12/24"), ("eye", "OD"), ("text", "Opéré ectropion OD Dr B., bon résultat"));
    var after = book.Entries(99).Single(e => e.Id == ectropion.Id);
    Check(savedLine.Contains("Ligne modifiée.") && after is { Version: 2, DateText: "18/12/24", Text: "Opéré ectropion OD Dr B., bon résultat" } && after.Date == new DateTime(2024, 12, 18)
        && savedLine.Contains("modifiée par"), "Résumé EyeChat : ligne modifiée (date et texte), auteur noté");
    var conflict = await PostResume("Save", savedLine, ("id", ectropion.Id.ToString()), ("version", "1"), ("date", ""), ("eye", "OD"), ("text", "autre poste"));
    Check(conflict.Contains("modifiée ou supprimée entre-temps") && book.Entries(99).Single(e => e.Id == ectropion.Id).Text.Contains("bon résultat"), "Résumé EyeChat : modification concurrente refusée");
    var badDate = await PostResume("Add", savedLine, ("date", "un jour"), ("eye", "OG"), ("text", "Texte à garder"));
    Check(badDate.Contains("Date « un jour » non comprise") && badDate.Contains("Texte à garder"), "Résumé EyeChat : date incomprise refusée, saisie gardée");
    var addedLine = await PostResume("Add", savedLine, ("date", "nov 2026"), ("eye", "OG"), ("text", "Champ visuel OG stable"));
    Check(addedLine.Contains("Ligne ajoutée.") && book.Entries(99).Any(e => e is { Text: "Champ visuel OG stable", Approximate: true, Source: "Saisie", Eye: ChatServeur.Resumes.ResumeEye.Left }),
        "Résumé EyeChat : ligne saisie ajoutée");
    var cataractLine = book.Entries(99).Single(e => e.Text.Contains("CATARACTE"));
    var deleted = await PostResume("Delete", addedLine, ("id", cataractLine.Id.ToString()), ("version", cataractLine.Version.ToString()));
    Check(deleted.Contains("Ligne supprimée.") && !book.Entries(99).Any(e => e.Text.Contains("CATARACTE")), "Résumé EyeChat : ligne supprimée");
    await resumeStore.UpsertAsync(new[] { new ChatServeur.Resumes.StudioPostIt(503, 99, new DateTime(2026, 6, 1), 12648392, "printemps 2003 : Opéré CATARACTE OD\n03/06/26 : OCT OD stable") }, 12648392);
    var resync = await PostResume("Sync", deleted);
    Check(resync.Contains("1 nouvelle(s) ligne(s) reprise(s)") && book.Entries(99).Any(e => e.Text == "OCT OD stable") && !book.Entries(99).Any(e => e.Text.Contains("CATARACTE"))
        && book.Entries(99).Single(e => e.Id == ectropion.Id).Text.Contains("bon résultat"),
        "Résumé EyeChat : seule la nouveauté du RSE est reprise (ni la ligne supprimée, ni écrasement)");
    var pachy = await PostResume("Pachymetry", resync);
    Check(pachy.Contains("1 pachymétrie(s) trouvée(s) dans les consultations, 1 ajoutée(s)") && book.Entries(99).Any(e => e.Source == "Pachymétrie" && e.Text.Contains("OD 550 µm (TO brute 17 → corrigée 16)") && e.DateText == "02/05/25"),
        "Résumé EyeChat : pachymétrie des consultations ajoutée");
    Check((await PostResume("Pachymetry", pachy)).Contains("0 ajoutée(s) au résumé (1 déjà là)"), "Résumé EyeChat : pachymétrie pas ajoutée deux fois");
    var fromBook = System.Net.WebUtility.HtmlDecode(await http.GetStringAsync("/Resumes/Apercu?Patient=99&Vue=A&Onglet=OD"));
    Check(fromBook.Contains("résumé EyeChat") && fromBook.Contains("bon résultat") && !fromBook.Contains("CATARACTE") && fromBook.Contains("OCT OD stable"),
        "Aperçu : utilise le résumé EyeChat (modifications comprises)");
    // Page Tri des post-it : groupes du fichier copie, décision « inutiles » puis « utiles ».
    var triPage = System.Net.WebUtility.HtmlDecode(await http.GetStringAsync("/TriPostIt"));
    Check(triPage.Contains("<strong>3</strong> post-it à trier") && triPage.Contains("value=\"rappeler\"") && triPage.Contains("value=\"sans patient\"") && triPage.Contains("value=\"(vide)\""),
        "Page Tri : post-it restés dans le fichier copie, regroupés");
    var triDone = System.Net.WebUtility.HtmlDecode(await (await http.PostAsync("/TriPostIt?handler=Decide", new FormUrlEncodedContent(new[]
    {
        new KeyValuePair<string, string>("__RequestVerificationToken", Token(triPage)), new("Keys", "rappeler"), new("decision", "inutile"), new("Grouping", "Texte"),
    }))).Content.ReadAsStringAsync());
    Check(triDone.Contains("1 post-it jugés inutiles, 1 retirés du fichier copie") && triDone.Contains("<strong>2</strong> post-it à trier")
        && resumeStore.Stats().Discarded == 1, "Page Tri : groupe jugé inutile, retiré du fichier copie");
    var triUseful = System.Net.WebUtility.HtmlDecode(await (await http.PostAsync("/TriPostIt?handler=Decide", new FormUrlEncodedContent(new[]
    {
        new KeyValuePair<string, string>("__RequestVerificationToken", Token(triDone)), new("Keys", "sans patient"), new("decision", "utile"),
    }))).Content.ReadAsStringAsync());
    Check(triUseful.Contains("Cochez au moins un groupe") == false && resumeStore.Stats().Useful == 0 && triUseful.Contains("0 post-it jugés utiles"),
        "Page Tri : un post-it sans patient n'est pas copié (ni retiré du fichier)");
    var progress = await http.GetStringAsync("/Families?handler=Progress");
    Check(progress.Contains("\"running\":false"), "Suivi du calcul en JSON");
    await app.StopAsync();
}
}
finally
{
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    try { Directory.Delete(folder, true); } catch (IOException) { }
}
Console.WriteLine($"{checks} vérifications réussies.");

sealed class TestAuth(Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions> options,
    ILoggerFactory logger, System.Text.Encodings.Web.UrlEncoder encoder)
    : Microsoft.AspNetCore.Authentication.AuthenticationHandler<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<Microsoft.AspNetCore.Authentication.AuthenticateResult> HandleAuthenticateAsync()
    {
        var identity = new System.Security.Claims.ClaimsIdentity(new[] { new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, "admin") }, "test");
        return Task.FromResult(Microsoft.AspNetCore.Authentication.AuthenticateResult.Success(
            new Microsoft.AspNetCore.Authentication.AuthenticationTicket(new System.Security.Claims.ClaimsPrincipal(identity), "test")));
    }
}

sealed class FakeConsultations : ChatServeur.Resumes.IResumeConsultationSource
{
    public IReadOnlyList<EyeChat.Fundus.FoConsultation> Read(int patient, CancellationToken ct) => new[]
    {
        new EyeChat.Fundus.FoConsultation("c1", new DateTime(2025, 5, 2), "RAS", "Pachymétrie :\nOD = 550 µm (TO Brute = 17) -> 16\nOG = 548 µm (TO Brute = 15) -> 14"),
        new EyeChat.Fundus.FoConsultation("c2", new DateTime(2025, 9, 1), "Contrôle", "AV 10/10"),
    };
}

sealed class FakeResumes : ChatServeur.Resumes.IResumeSource
{
    public List<ChatServeur.Resumes.StudioPostIt> Rows = new()
    {
        new(10, 7, new DateTime(2020, 1, 2), 12648392, "RSE : Glaucome chronique"), new(11, 7, new DateTime(2024, 5, 6), 12648392, "<div>IVT OD n°3</div>"),
        new(12, 8, null, 65535, "Rappeler"), new(13, 0, null, null, "sans patient"), new(14, 9, null, 12648392, "  "),
    };
    public string StudioDatabasePath() => Path.Combine(Path.GetTempPath(), "StudioV-fictif.mdb");
    public List<ChatServeur.Resumes.StudioPostIt> ReadFile(string path, CancellationToken ct) => Rows.ToList();
    public int DeleteFromFile(string path, IReadOnlyCollection<int> numPIs, CancellationToken ct) => Rows.RemoveAll(r => numPIs.Contains(r.NumPI));
    public Dictionary<int, int?> StudioNumPIs(CancellationToken ct) => new() { [10] = 12648392, [11] = 12648392, [20] = 12648392, [21] = null };
}

sealed class PageAgenda : ChatServeur.SmsMail.ISmsMailAgenda
{
    public Task<List<Client.SmsMail.Models.RdvInfo>> DayAsync(DateTime day) => Task.FromResult(new List<Client.SmsMail.Models.RdvInfo>());
    public Task<List<Client.SmsMail.Models.RdvInfo>> RangeAsync(DateTime from, DateTime to) => Task.FromResult(new List<Client.SmsMail.Models.RdvInfo>());
    public Task<List<Client.SmsMail.Services.AgendaVisit>> HistoryAsync(DateTime today) => Task.FromResult(new List<Client.SmsMail.Services.AgendaVisit>());
    public Task<Client.SmsMail.Models.SmsMailPostIts> PostItsAsync(DateTime from, DateTime to) => Task.FromResult(new Client.SmsMail.Models.SmsMailPostIts
    {
        PostIts = new() { new() { PatientCode = 5, Date = from.AddDays(3), Text = "CS FO dilatation 6 ok, Jeanne FICTIVE", Nom = "FICTIVE", Prenom = "Jeanne" } },
        Names = new() { new() { Nom = "FICTIVE", Prenom = "Jeanne" } }
    });
}

sealed class FakeOvh : HttpMessageHandler
{
    public Dictionary<long, string> Outgoing { get; set; } = new();
    public decimal Credits { get; set; } = 100;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        (System.Net.HttpStatusCode code, string body) answer =
            path.EndsWith("/auth/time") ? (System.Net.HttpStatusCode.OK, "1700000000")
            : request.Method == HttpMethod.Post && path.EndsWith("/jobs") ? (System.Net.HttpStatusCode.Forbidden, "{\"message\":\"Not enough credits\"}")
            : path.EndsWith("/jobs") ? (System.Net.HttpStatusCode.OK, "[]")
            : path.EndsWith("/outgoing") ? (System.Net.HttpStatusCode.OK, "[" + string.Join(",", Outgoing.Keys) + "]")
            : path.Contains("/outgoing/") ? (System.Net.HttpStatusCode.OK, System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
                { ["receiver"] = Outgoing[long.Parse(path[(path.LastIndexOf('/') + 1)..])], ["creationDatetime"] = DateTimeOffset.Now.ToString("O") }))
            : (System.Net.HttpStatusCode.OK, "{\"creditsLeft\":" + Credits.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}");
        return Task.FromResult(new HttpResponseMessage(answer.code) { Content = new StringContent(answer.body) });
    }
}
