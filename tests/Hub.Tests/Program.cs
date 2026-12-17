// Vérifie le hub SignalR avec un vrai serveur en mémoire (boucle locale) et plusieurs postes simulés.
// Aucune donnée réelle : base SQLite temporaire, supprimée à la fin.
using ChatServeur;
using ChatServeur.Startup;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using System.Net;

int checks = 0;
void Check(bool condition, string message)
{
    if (!condition) throw new Exception("ÉCHEC : " + message);
    checks++;
}

var folder = Path.Combine(Path.GetTempPath(), "EyeChat-Hub-Test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(folder);
var timeout = TimeSpan.FromSeconds(10);
try
{
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = folder, WebRootPath = folder });
    builder.Logging.ClearProviders();
    builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
    builder.Services.AddDbContext<ChatDbContext>(o => o.UseSqlite($"Data Source={Path.Combine(folder, "chat.db")};Default Timeout=30"));
    builder.Services.AddSignalR(o => { o.MaximumReceiveMessageSize = 2 * 1024 * 1024; o.AddFilter<ChatHubStateFilter>(); }); // Même limite que Program.cs.
    var access = new StationAccess("cle-de-test", "mot-de-passe-test");
    builder.Services.AddSingleton(access);
    builder.Services.AddSingleton(new EyeChat.SmsMail.SmsMailHistoryStore(Path.Combine(folder, "sms-mail-history.db")));
    var familyStore = new ChatServeur.Families.FamilyStore(Path.Combine(folder, "families.db"));
    builder.Services.AddSingleton(familyStore);
    builder.Services.AddSingleton(sp => new ChatServeur.SmsMail.SmsMailServerSettings(
        sp.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(), Path.Combine(folder, "sms-mail-settings.dat")));
    builder.Services.AddSingleton<ChatServeur.SmsMail.SmsMailDelivery>();
    builder.Services.AddSingleton<ChatServeur.SmsMail.ISmsMailAgenda, FakeAgenda>();
    builder.Services.AddSingleton<ChatServeur.Fundus.IConsultationDateSource, FakeConsultations>();
    var versions = new ChatServeur.ClientUpdate.ClientVersionRegistry(folder);
    builder.Services.AddSingleton(versions);
    builder.Services.AddDbContext<ChatServeur.EyeMail.EyeMailDbContext>(o => o.UseSqlite($"Data Source={Path.Combine(folder, "eyemail.db")}"));
    var inviteStore = new ChatServeur.SmsMail.CalendarInviteStore(Path.Combine(folder, "invitations-calendrier.db"));
    builder.Services.AddSingleton(inviteStore);
    builder.Services.AddScoped<ChatServeur.SmsMail.FamilyCardService>();
    builder.Services.AddSingleton(new ChatServeur.Families.DayPostItStore(Path.Combine(folder, "day-postits.db")));
    var resumeStore = new ChatServeur.Resumes.ResumeStore(Path.Combine(folder, "resumes.db"));
    builder.Services.AddSingleton(resumeStore);
    builder.Services.AddSingleton(new ChatServeur.Resumes.ResumeBook(resumeStore));
    builder.Services.AddSingleton<ChatServeur.Resumes.IResumeConsultationSource, FakeResumeConsultations>();
    builder.Services.AddScoped<ChatServeur.SmsMail.DayPostItService>();
    var agendaSnapshot = new ChatServeur.SmsMail.AgendaSnapshot(Path.Combine(folder, "agenda-pre-lecture.db"));
    builder.Services.AddSingleton(agendaSnapshot);
    builder.Services.AddSingleton<ChatServeur.SmsMail.AgendaSnapshotService>(); // pas lancé en tâche de fond dans les tests
    var telemetry = new ChatServeur.Diagnostics.TelemetryStore(Path.Combine(folder, "telemetry.db"));
    builder.Services.AddSingleton(telemetry);
    // Réponses des patients : service externe et envoi de mail simulés (aucun appel réseau réel).
    var relay = new FakeRelay();
    var mailer = new FakeMailer();
    Microsoft.AspNetCore.DataProtection.DataProtectionBuilderExtensions.SetApplicationName(builder.Services.AddDataProtection(), "EyeChat.Tests");
    builder.Services.AddHttpClient("replies").ConfigurePrimaryHttpMessageHandler(() => relay);
    builder.Services.AddSingleton<ChatServeur.Replies.IReplyMailer>(mailer);
    builder.Services.AddScoped<ChatServeur.Replies.ReplySettingsStore>();
    builder.Services.AddScoped<ChatServeur.Replies.ReplyLinkServiceFactory>();
    await using var app = builder.Build();
    using (var scope = app.Services.CreateScope())
    {
        scope.ServiceProvider.GetRequiredService<ChatDbContext>().Database.EnsureCreated();
        var eyeMail = scope.ServiceProvider.GetRequiredService<ChatServeur.EyeMail.EyeMailDbContext>();
        eyeMail.Database.EnsureCreated();
        eyeMail.Patients.AddRange(
            new ChatServeur.EyeMail.EyeMailPatient { AccessPatientId = "601", LastName = "BRUN", FirstName = "Ana", BirthDate = new DateTime(1980, 3, 5), Email = "ana@example.fr", Phone1 = "03 87 00 00 01", Phone2 = "06 12 34 56 78", Phone2Info = "portable", City = "Metz", IsActive = true, SearchName = ChatServeur.EyeMail.EyeMailColumns.SearchText("BRUN", "Ana", "", "601") },
            new ChatServeur.EyeMail.EyeMailPatient { AccessPatientId = "602", LastName = "BRUN", FirstName = "Eli", BirthDate = new DateTime(2015, 6, 1), City = "Metz", IsActive = true, SearchName = ChatServeur.EyeMail.EyeMailColumns.SearchText("BRUN", "Eli", "", "602") },
            new ChatServeur.EyeMail.EyeMailPatient { AccessPatientId = "777", LastName = "NOIR", FirstName = "Ana", BirthDate = new DateTime(1990, 1, 1), IsActive = true, SearchName = ChatServeur.EyeMail.EyeMailColumns.SearchText("NOIR", "Ana", "", "777") });
        eyeMail.SaveChanges();
    }
    // Même contrôle que Program.cs.
    app.Use(async (context, next) =>
    {
        if (StationAccess.IsProtectedPath(context.Request.Path) && !access.IsStationAuthorized(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        await next();
    });
    app.MapHub<ChatHub>("/chatHub");
    await app.StartAsync();
    var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

    var connections = new List<HubConnection>();
    async Task<HubConnection> Connect()
    {
        var c = new HubConnectionBuilder()
            .WithUrl(address + "/chatHub", o => o.AccessTokenProvider = () => Task.FromResult<string?>("cle-de-test"))
            .Build();
        await c.StartAsync();
        connections.Add(c);
        return c;
    }
    TaskCompletionSource<T> Expect<T>(HubConnection c, string method)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        c.On<T>(method, value => tcs.TrySetResult(value));
        return tcs;
    }
    async Task<T> Within<T>(Task<T> task, string what)
    {
        var done = await Task.WhenAny(task, Task.Delay(timeout));
        Check(done == task, what);
        return await task;
    }
    async Task<UserInfo?> FindUser(HubConnection c, string username)
        => (await c.InvokeAsync<List<UserInfo>>("GetAllUsers")).FirstOrDefault(u => u.Username == username);

    // 0. Clé de poste : sans elle, ou avec une mauvaise clé, la connexion est refusée.
    foreach (var wrongKey in new string?[] { null, "mauvaise-cle" })
    {
        var intruder = new HubConnectionBuilder()
            .WithUrl(address + "/chatHub", o => { if (wrongKey != null) o.AccessTokenProvider = () => Task.FromResult<string?>(wrongKey); })
            .Build();
        try
        {
            await intruder.StartAsync();
            Check(false, "Un poste sans clé valide ne doit pas se connecter");
        }
        catch (HttpRequestException ex) { Check(ex.StatusCode == HttpStatusCode.Unauthorized, "Refus 401 sans clé valide"); }
        await intruder.DisposeAsync();
    }
    // WebSocket direct (sans négociation) : la clé passe dans access_token.
    var direct = new HubConnectionBuilder()
        .WithUrl(address + "/chatHub", Microsoft.AspNetCore.Http.Connections.HttpTransportType.WebSockets, o =>
        {
            o.SkipNegotiation = true;
            o.AccessTokenProvider = () => Task.FromResult<string?>("cle-de-test");
        })
        .Build();
    await direct.StartAsync();
    Check(direct.State == HubConnectionState.Connected, "La clé est acceptée en WebSocket direct");
    await direct.DisposeAsync();

    // 1. Changement de poste : l'ancien poste accepte, seul le nouveau reste, avec sa salle.
    var pcA = await Connect();
    await pcA.InvokeAsync("RegisterUser", "Marie", "", "Salle 1", "Blue", "PC-A");
    Check((await FindUser(pcA, "Marie"))?.Rooms.SequenceEqual(new[] { "Salle 1" }) == true, "Marie apparaît en Salle 1");

    var requested = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    pcA.On<string, string, string, int>("LoginConflictRequested", (id, _, machine, _) => { if (machine == "PC-B") requested.TrySetResult(id); });
    var forceLogout = Expect<string>(pcA, "ForceLogout");
    var pcB = await Connect();
    var approved = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    pcB.On<string, string>("LoginConflictApproved", (id, _) => approved.TrySetResult(id));
    await pcB.InvokeAsync("RegisterUser", "Marie", "", "Salle 3", "Blue", "PC-B");
    var requestId = await Within(requested.Task, "PC-A est prévenu de la demande de PC-B");
    await pcA.InvokeAsync("RespondToLoginConflict", requestId, true);
    await Within(approved.Task, "PC-B reçoit l'accord");
    await pcB.InvokeAsync("CompleteLoginAfterApproval", requestId);
    var reason = await Within(forceLogout.Task, "PC-A est déconnecté");
    Check(reason.Contains("PC-B"), "Le message de déconnexion nomme le nouveau poste");
    var marie = await FindUser(pcB, "Marie");
    Check(marie?.Rooms.SequenceEqual(new[] { "Salle 3" }) == true, "Seule la salle du nouveau poste est affichée");
    Check(marie?.MachineName == "PC-B", "Le compte est rattaché au dernier poste");

    // Après la prise de relais, l'ancien poste ne reçoit plus les messages privés.
    var privateOnA = Expect<int>(pcA, "ReceiveMessage");
    var privateOnB = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    pcB.On<int, string, string, string, string, string, DateTime>("ReceiveMessage", (_, _, _, _, content, _, _) => privateOnB.TrySetResult(content));
    var sender = await Connect();
    await sender.InvokeAsync("RegisterUser", "Paul", "", "Accueil", "Red", "PC-ACCUEIL");
    await sender.InvokeAsync("SendMessage", "Paul", "Accueil", "Marie", "Patient prêt", "", DateTime.Now);
    Check(await Within(privateOnB.Task, "Le nouveau poste reçoit le message privé") == "Patient prêt", "Contenu du message privé");
    await Task.Delay(300);
    Check(!privateOnA.Task.IsCompleted, "L'ancien poste ne reçoit plus le message privé");

    // L'ancien poste se déconnecte : Marie reste en ligne sur PC-B.
    await pcA.StopAsync();
    await Task.Delay(300);
    marie = await FindUser(pcB, "Marie");
    Check(marie?.IsOnline == true && marie.Rooms.SequenceEqual(new[] { "Salle 3" }), "La déconnexion de l'ancien poste ne met pas Marie hors ligne");

    // 2. Reconnexion du même poste (coupure réseau) : pas de demande, l'ancienne connexion est remplacée.
    var conflictOnSamePc = false;
    var pcB2 = await Connect();
    pcB2.On<string, string, string, int>("LoginConflictPending", (_, _, _, _) => conflictOnSamePc = true);
    var replaced = Expect<string>(pcB, "ForceLogout");
    await pcB2.InvokeAsync("RegisterUser", "Marie", "", "Salle 3", "Blue", "PC-B");
    await Within(replaced.Task, "L'ancienne connexion du même poste est libérée");
    Check(!conflictOnSamePc, "Aucune demande de conflit pour une reconnexion du même poste");

    // 3. Même nom avec une autre casse : pas de doublon.
    var lower = await Connect();
    await lower.InvokeAsync("RegisterUser", "paul", "", "Accueil", "Red", "PC-ACCUEIL");
    var users = await lower.InvokeAsync<List<UserInfo>>("GetAllUsers");
    Check(users.Count(u => string.Equals(u.Username, "Paul", StringComparison.OrdinalIgnoreCase)) == 1, "« paul » et « Paul » restent un seul compte");

    // 4. Avatars : une page HTML déguisée est refusée avec un message clair.
    try
    {
        await pcB2.InvokeAsync<string>("UploadAvatar", "piege.html", Convert.ToBase64String("<script>alert(1)</script>"u8.ToArray()));
        Check(false, "Un avatar HTML doit être refusé");
    }
    catch (HubException ex) { Check(ex.Message.Contains("PNG"), "Le refus d'avatar explique les formats acceptés"); }
    var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13 };
    var avatarPath = await pcB2.InvokeAsync<string>("UploadAvatar", "photo.jpg", Convert.ToBase64String(png));
    Check(avatarPath.StartsWith("/avatars/") && avatarPath.EndsWith(".png"), "L'extension de l'avatar vient du contenu");

    // 5. Requêtes par date : messages et patients du jour.
    var today = await pcB2.InvokeAsync<List<ChatMessage>>("GetTodayMessages", "Marie");
    Check(today.Any(m => m.Content == "Patient prêt"), "Le message du jour est retrouvé");
    Check((await pcB2.InvokeAsync<List<ChatMessage>>("GetMessagesForDate", "Marie", DateTime.Today.AddDays(-1))).Count == 0, "Rien la veille");
    await pcB2.InvokeAsync("DeclarePatient", new Patient { Id = "p1", LastName = "TEST", FirstName = "Synthétique", HoldTime = DateTime.Now, TimeOrder = DateTime.Now.TimeOfDay });
    await pcB2.InvokeAsync("DeclarePatient", new Patient { Id = "p0", LastName = "HIER", HoldTime = DateTime.Today.AddMinutes(-1), TimeOrder = TimeSpan.Zero });
    var patients = await pcB2.InvokeAsync<List<Patient>>("GetPatients");
    Check(patients.Count == 1 && patients[0].Id == "p1", "Seuls les patients du jour sont renvoyés");
    var logs = await pcB2.InvokeAsync<List<PatientLog>>("GetPatientLogs", "p1");
    Check(logs.Count == 1 && logs[0].Username == "Marie", "Le journal du patient garde l'auteur");

    // 6. Sécurité des actions : expéditeur, mot de passe applicatif, groupes protégés.
    // (« lower » est la connexion active de Paul : celle de l'étape 1 a été remplacée à l'étape 3.)
    var spoofed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    pcB2.On<int, string, string, string, string, string, DateTime>("ReceiveMessage", (_, from, _, _, content, _, _) => { if (content == "usurpation") spoofed.TrySetResult(from); });
    await lower.InvokeAsync("SendMessage", "Marie", "Accueil", "Marie", "usurpation", "", DateTime.Now);
    Check(await Within(spoofed.Task, "Le message usurpé arrive") == "Paul", "L'expéditeur est imposé par le serveur");
    var anonymous = await Connect();
    await anonymous.InvokeAsync("SendMessage", "Marie", "Accueil", "A Tous", "anonyme", "", DateTime.Now);
    Check(!(await pcB2.InvokeAsync<List<ChatMessage>>("GetTodayMessages", "Marie")).Any(m => m.Content == "anonyme"), "Un poste non enregistré ne peut pas écrire");
    // EyeIdée : boîte à idées privée (les autres ne voient pas l'idée), gardée au-delà du jour.
    var ideaMine = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var ideaLeak = false;
    lower.On<int, string, string, string, string, string, DateTime>("ReceiveMessage", (_, from, _, to, content, _, _) => { if (to == "EyeIdée") ideaMine.TrySetResult(from + ":" + content); });
    pcB2.On<int, string, string, string, string, string, DateTime>("ReceiveMessage", (_, _, _, to, _, _, _) => { if (to == "EyeIdée") ideaLeak = true; });
    await lower.InvokeAsync("SendMessage", "Paul", "Accueil", "EyeIdée", "Idée : trier les patients par heure", "", DateTime.Now);
    Check(await Within(ideaMine.Task, "L'idée revient à son auteur") == "Paul:Idée : trier les patients par heure", "EyeIdée : l'auteur voit son idée");
    Check((await pcB2.InvokeAsync<List<UserInfo>>("GetAllUsers")).Any(u => u.Username == "EyeIdée"), "EyeIdée dans la liste des utilisateurs");
    using (var ideaScope = app.Services.CreateScope())
    {
        var ideaDb = ideaScope.ServiceProvider.GetRequiredService<ChatServeur.ChatDbContext>();
        ideaDb.Messages.Add(new ChatMessage { Sender = "Marie", Destinataire = "EyeIdée", Room = "Accueil", Content = "ancienne idée", Timestamp = DateTime.Today.AddDays(-40) });
        ideaDb.Messages.Add(new ChatMessage { Sender = "EyeIdée", Destinataire = "Marie", Room = "EyeIdée#1", Content = "réponse à Marie", Timestamp = DateTime.Today.AddDays(-39) });
        ideaDb.Messages.Add(new ChatMessage { Sender = "Marie", Destinataire = "A Tous", Room = "Accueil", Content = "ancien message", Timestamp = DateTime.Today.AddDays(-40) });
        ideaDb.SaveChanges();
    }
    var withIdeas = await pcB2.InvokeAsync<List<ChatMessage>>("GetTodayMessages", "Marie");
    Check(!ideaLeak && withIdeas.Any(m => m.Content == "ancienne idée") && withIdeas.Any(m => m.Content == "réponse à Marie") && !withIdeas.Any(m => m.Content == "ancien message")
        && !withIdeas.Any(m => m.Content.StartsWith("Idée : trier")), "EyeIdée : chacun ne voit que ses idées et les réponses, sur les derniers mois");
    var ideaGroups = ChatServeur.Ideas.IdeaGrouping.Group(new[]
    {
        new ChatServeur.Ideas.IdeaMessage(1, "Paul", "Trier les patients par heure d'arrivée", DateTime.Today.AddDays(-3)),
        new ChatServeur.Ideas.IdeaMessage(2, "Marie", "Ce serait bien de pouvoir trier la liste des patients par heure", DateTime.Today.AddDays(-2)),
        new ChatServeur.Ideas.IdeaMessage(3, "Paul", "Imprimer la fiche RDV en couleur", DateTime.Today.AddDays(-1)),
        new ChatServeur.Ideas.IdeaMessage(4, "Paul", "les patients arrivent trop tard", DateTime.Today),
    });
    Check(ideaGroups.Count == 3 && ideaGroups[0] is { Authors: 2, Id: 1 } && ideaGroups[0].Ideas.Count == 2 && ideaGroups.All(g => g.Ideas.All(i => i.Id != 4) || g.Ideas.Count == 1),
        "Idées semblables regroupées, les plus demandées d'abord (petits mots, accents et pluriels ignorés)");
    var ideas = new ChatServeur.Ideas.IdeaStore(Path.Combine(Path.GetTempPath(), "ideas-" + Guid.NewGuid().ToString("N") + ".db"));
    ideas.Set(42, "en cours", " à voir ");
    ideas.Set(43, "n'importe quoi", null);
    Check(ideas.All()[42] is { Status: "en cours", Note: "à voir" } && ideas.All()[43].Status == "nouvelle", "Suivi des idées : état et note");
    Check(await pcB2.InvokeAsync<bool>("VerifyApplicationPassword", "mot-de-passe-test"), "Le mot de passe applicatif configuré est accepté");
    Check(!await pcB2.InvokeAsync<bool>("VerifyApplicationPassword", "901027"), "L'ancien mot de passe ne marche plus une fois configuré");
    Check(!(await pcB2.InvokeAsync<string>("CreateGroup", "Bloc", false, "secret-bloc", "mot-de-passe-test")).Contains("incorrect"), "Création d’un groupe protégé avec le mot de passe configuré");
    try
    {
        await lower.InvokeAsync("ChangeGroupPassword", "Bloc", "pirate");
        Check(false, "Un non-membre ne doit pas changer le mot de passe du groupe");
    }
    catch (HubException ex) { Check(ex.Message.Contains("membres"), "Refus expliqué pour le mot de passe de groupe"); }
    Check(await lower.InvokeAsync<string>("JoinProtectedGroup", "Bloc", "pirate") == "wrong_password", "Le mot de passe du groupe n'a pas changé");
    await pcB2.InvokeAsync("ChangeGroupPassword", "Bloc", "nouveau-secret");
    Check(await lower.InvokeAsync<string>("JoinProtectedGroup", "Bloc", "nouveau-secret") == "joined", "Un membre peut changer le mot de passe");

    // 7. Connexions simultanées : 30 postes en même temps, aucun utilisateur perdu.
    var crowd = await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => Connect()));
    await Task.WhenAll(crowd.Select((c, i) => c.InvokeAsync("RegisterUser", $"Poste{i:00}", "", $"Salle {i % 5}", "Green", $"PC-{i:00}")));
    users = await crowd[0].InvokeAsync<List<UserInfo>>("GetAllUsers");
    Check(Enumerable.Range(0, 30).All(i => users.Any(u => u.Username == $"Poste{i:00}" && u.IsOnline)), "Les 30 postes simultanés sont tous en ligne");
    await Task.WhenAll(crowd.Select(c => c.StopAsync()));
    await Task.Delay(500);
    users = await pcB2.InvokeAsync<List<UserInfo>>("GetAllUsers");
    Check(Enumerable.Range(0, 30).All(i => users.Any(u => u.Username == $"Poste{i:00}" && !u.IsOnline)), "Les 30 postes déconnectés passent hors ligne");

    // 8. Historique SMS/mail commun : un envoi réservé sur un poste est visible et bloqué sur un autre.
    var posteA = await Connect();
    var posteB = await Connect();
    var reservation = new EyeChat.SmsMail.HistoryReservation
    {
        Key = "sms-test-1", ReservationKeys = new() { "famille-80|2026-10-23", "tel-+33612345678|2026-10-23" },
        Channel = "SMS", Contact = "+33612345678", Body = "Rappel de rendez-vous", ProviderService = "sms-test"
    };
    Check(await posteA.InvokeAsync<bool>("SmsMailReserve", reservation), "Le premier poste réserve l'envoi");
    Check(!await posteB.InvokeAsync<bool>("SmsMailReserve", reservation), "Un autre poste ne peut pas renvoyer le même rappel");
    var sameFamily = new EyeChat.SmsMail.HistoryReservation { Key = "sms-test-2", ReservationKeys = new() { "famille-80|2026-10-23" }, Channel = "SMS", Contact = "+33698765432", Body = "x", ProviderService = "sms-test" };
    Check(!await posteB.InvokeAsync<bool>("SmsMailReserve", sameFamily), "Même famille, autre numéro : bloqué depuis un autre poste");
    await posteA.InvokeAsync("SmsMailUpdate", "sms-test-1", "Accepté par OVH", (long?)123);
    var shared = await posteB.InvokeAsync<List<EyeChat.SmsMail.HistoryRecord>>("SmsMailLoad");
    Check(shared.Single() is { Key: "sms-test-1", Status: "Accepté par OVH", ProviderId: 123 }, "Le second poste voit l'envoi et son statut");
    Check((await posteB.InvokeAsync<List<string>>("SmsMailReservedKeys")).Contains("famille-80|2026-10-23"), "Les réservations sont partagées");
    Check((await posteA.InvokeAsync<List<EyeChat.SmsMail.FamilyMembershipDto>>("SmsMailFamilies", new List<int> { 1, 2 })).Count == 0, "Aucun calcul de familles : liste vide");
    var familyScan = new EyeChat.Families.FamilyScanner { Today = new DateTime(2026, 11, 24) };
    foreach (var day in new[] { new DateTime(2025, 3, 2), new DateTime(2026, 3, 2) })
        foreach (var (id, first) in new[] { (601, "Ana"), (602, "Eli") })
            familyScan.Add(new EyeChat.Families.ScanRow(id, day, day.AddHours(9), null, null, "", "BRUN", "", first, "4 rue B", "Metz", new[] { "0601000601" }, Array.Empty<string>(), false));
    await familyStore.SaveResultAsync(familyScan.Finish(), "");
    var known = await posteA.InvokeAsync<List<EyeChat.SmsMail.FamilyMembershipDto>>("SmsMailFamilies", new List<int> { 601, 602, 603 });
    Check(known.Count == 2 && known.All(k => k.FamilyNumber == 1 && !k.ToReview && k.Why.Contains("Ana BRUN et Eli BRUN")), "Familles du serveur reçues par le poste, avec le pourquoi");
    Check(await posteA.InvokeAsync<int>("SmsMailFamilyAnswer", new List<int> { 602, 601 }, false, "ACCUEIL") == 1
        && (await posteB.InvokeAsync<List<EyeChat.SmsMail.FamilyMembershipDto>>("SmsMailFamilies", new List<int> { 601, 602 })).Select(k => k.SubGroup).Distinct().Count() == 2,
        "Réponse d'un poste gardée par le serveur et vue par les autres postes");
    Check(await posteA.InvokeAsync<int>("SmsMailFamilyAnswer", new List<int> { 601, 602 }, true, "ACCUEIL") == 1
        && (await posteB.InvokeAsync<List<EyeChat.SmsMail.FamilyMembershipDto>>("SmsMailFamilies", new List<int> { 601, 602 })).Select(k => k.SubGroup).Distinct().Count() == 1,
        "Réponse changée au poste (« Regrouper ») : la plus récente l'emporte");
    var mail = new EyeChat.SmsMail.HistoryRecord { Key = "mail-ancien", Channel = "Mail", Contact = "Lea@Example.fr", Body = "<p>" + new string('x', 400_000) + "</p>", Status = "Accepté", CreatedAtUtc = "2026-10-20T08:00:00.0000000+00:00", ProviderService = "smtp.test" };
    Check(await posteA.InvokeAsync<int>("SmsMailImport", new List<EyeChat.SmsMail.HistoryRecord> { mail, mail }, new List<EyeChat.SmsMail.HistoryReservationKey>()) == 1, "Import : une seule ligne ajoutée pour une clé en double");
    Check(await posteB.InvokeAsync<DateTimeOffset?>("SmsMailEarliestMail", "smtp.test") == new DateTimeOffset(2026, 10, 20, 8, 0, 0, TimeSpan.Zero), "Date du premier mail");
    Check(await posteB.InvokeAsync<int>("SmsMailApplyReport", "mail-ancien", "lea@example.fr", "Remis", "smtp.test") == 1, "Retour de remise appliqué depuis un autre poste");

    // 9. Message individuel avec lien « Confirmer / Annuler ».
    var poste = await Connect();
    var tomorrow = DateTime.Today.AddDays(1).AddHours(9).AddMinutes(30);
    var linkRequest = new EyeChat.SmsMail.ReplyLinkRequest
    {
        MessageKey = "individuel-1", Channel = "SMS", Contact = "+33612345678", People = "Léa MARTIN", AppointmentStart = tomorrow,
        Cabinet = "Cabinet Test", CabinetAddress = "1 rue des Lilas", ReplyEmail = "secretariat@example.fr"
    };
    Check(await poste.InvokeAsync<string>("SmsMailReplyLinkBase") == "", "Service de réponse non configuré : aucune adresse");
    try { await poste.InvokeAsync<string>("SmsMailCreateReplyLink", linkRequest); Check(false, "Lien refusé sans configuration"); }
    catch (HubException ex) { Check(ex.Message.Contains("Réponses des patients"), "Refus expliqué sans configuration"); }

    using (var scope = app.Services.CreateScope())
        await scope.ServiceProvider.GetRequiredService<ChatServeur.Replies.ReplySettingsStore>().SaveAsync(new ChatServeur.Replies.ReplySettings
        {
            RelayUrl = "https://rdv.test.workers.dev/", SmtpHost = "smtp.test", FromAddress = "eyechat@example.fr"
        }, FakeRelay.Key, "mot-de-passe-smtp", CancellationToken.None);
    Check(await poste.InvokeAsync<string>("SmsMailReplyLinkBase") == "https://rdv.test.workers.dev", "Adresse du service configurée");

    var url = await poste.InvokeAsync<string>("SmsMailCreateReplyLink", linkRequest);
    var token = url["https://rdv.test.workers.dev/".Length..];
    Check(url.StartsWith("https://rdv.test.workers.dev/") && token.Length == 8 && token.All(char.IsLetterOrDigit), "Lien court créé : adresse + jeton de 8 caractères");
    Check(relay.LinkBodies.Count == 1 && relay.LinkBodies[0].Contains(token) && relay.LinkBodies[0].Contains("Cabinet Test") && relay.LinkBodies[0].Contains("9h30"),
        "Le service externe reçoit le jeton, le cabinet et l'heure");
    Check(!relay.LinkBodies[0].Contains("MARTIN") && !relay.LinkBodies[0].Contains("612345678") && !relay.LinkBodies[0].Contains("secretariat"),
        "Le service externe ne reçoit ni nom, ni téléphone, ni adresse mail");
    relay.FailWith = "Base D1 non liée : Worker → Paramètres → Liaisons";
    try { await poste.InvokeAsync<string>("SmsMailCreateReplyLink", linkRequest); Check(false, "Erreur du service attendue"); }
    catch (HubException ex) { Check(ex.Message.Contains("(500)") && ex.Message.Contains("Base D1 non liée"), "La cause donnée par le service s'affiche sur le poste"); }
    relay.FailWith = null;
    var past = new EyeChat.SmsMail.ReplyLinkRequest { MessageKey = "x", Channel = "SMS", Contact = "+33600000000", AppointmentStart = DateTime.Now.AddDays(-1), ReplyEmail = "a@example.fr" };
    try { await poste.InvokeAsync<string>("SmsMailCreateReplyLink", past); Check(false, "RDV passé refusé"); }
    catch (HubException ex) { Check(ex.Message.Contains("passé"), "RDV passé : pas de lien"); }

    Check(await poste.InvokeAsync<bool>("SmsMailReserve", new EyeChat.SmsMail.HistoryReservation { Key = "sans-lien", Channel = "SMS", Contact = "+33611111111", Body = "x", ProviderService = "sms-test" }), "Message sans lien");
    Check(await poste.InvokeAsync<bool>("SmsMailReserve", new EyeChat.SmsMail.HistoryReservation { Key = "individuel-1", Channel = "SMS", Contact = "+33612345678", Body = "RDV " + url, ProviderService = "sms-test" }),
        "Le message individuel est inscrit dans l'historique");

    var beforeReply = await poste.InvokeAsync<List<EyeChat.SmsMail.HistoryRecord>>("SmsMailLoad");
    Check(beforeReply.Single(h => h.Key == "individuel-1") is { ReplyChoice: "Attente", ReplyAppointment.Length: > 0 } && beforeReply.Single(h => h.Key == "sans-lien").ReplyChoice == "",
        "Avant réponse : « en attente » pour le message avec lien, rien pour les autres");

    async Task<int> Poll()
    {
        using var scope = app.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ChatServeur.Replies.ReplyLinkServiceFactory>().Create().PollAsync();
    }
    relay.Answer(token, "Annule");
    Check(await Poll() == 1, "Réponse relevée");
    var history = await poste.InvokeAsync<List<EyeChat.SmsMail.HistoryRecord>>("SmsMailLoad");
    Check(history.Single(h => h.Key == "individuel-1") is { ReplyChoice: "Annule", Status: "Envoi commencé — résultat à vérifier" } && history.Single(h => h.Key == "individuel-1").ReplyAtUtc.Length > 0,
        "L'annulation s'affiche à part dans l'historique commun, sans effacer le statut d'envoi");
    Check(mailer.Sent.Count == 1 && mailer.Sent[0].To == "secretariat@example.fr" && mailer.Sent[0].Subject.Contains("ANNULATION") && mailer.Sent[0].Subject.Contains("Léa MARTIN"),
        "Mail d'annulation envoyé à l'adresse choisie, avec le nom du patient");
    Check(await Poll() == 0 && mailer.Sent.Count == 1, "Pas de second mail pour la même réponse");

    mailer.Fail = true;
    relay.Answer(token, "Confirme");
    await Poll();
    Check(mailer.Sent.Count == 1, "Mail en échec : rien d'envoyé");
    mailer.Fail = false;
    await Poll();
    Check(mailer.Sent.Count == 2 && mailer.Sent[1].Subject.Contains("Confirmation"), "Mail retenté au relevé suivant (patient qui change d'avis)");
    await poste.InvokeAsync("SmsMailUpdate", "individuel-1", "Reçu — 22/11 18:05", (long?)null); // « Statuts SMS » d'OVH
    Check((await poste.InvokeAsync<List<EyeChat.SmsMail.HistoryRecord>>("SmsMailLoad")).Single(h => h.Key == "individuel-1") is { ReplyChoice: "Confirme", Status: "Reçu — 22/11 18:05" },
        "La dernière réponse reste visible après l'actualisation des statuts OVH");
    relay.Answer("Inconnu1", "Annule");
    Check(await Poll() == 0 && mailer.Sent.Count == 2, "Réponse pour un lien inconnu ignorée");

    // 9. Rappels : réglages communs sur le serveur, agenda lu et messages envoyés par le serveur.
    var secretariat = await Connect();
    await secretariat.InvokeAsync("RegisterUser", "Secretariat", "", "Accueil", "Blue", "PC-ACCUEIL");
    var none = await secretariat.InvokeAsync<Client.SmsMail.Models.SmsMailStationSettings>("SmsMailSettingsGet");
    Check(!none.Exists, "Aucun réglage SMS/mail sur le serveur au départ");
    var local = new Client.SmsMail.Configuration.SmsMailSettings { Cabinet = "Cabinet Test" };
    local.Sms.ApplicationSecret = "SECRET-OVH"; local.Sms.ConsumerKey = "CONSUMER-OVH"; local.Sms.ServiceName = "sms-test";
    local.Email.Password = "MOT-DE-PASSE-SMTP"; local.Email.SmtpHost = "127.0.0.1"; local.Email.SmtpPort = 1; local.Email.EnableSsl = false;
    local.Email.FromAddress = "cabinet@example.fr"; local.Email.SenderAddress = "cabinet@example.fr"; local.Email.UserName = "cabinet";
    Check(await secretariat.InvokeAsync<bool>("SmsMailSettingsImport", local) && !await posteB.InvokeAsync<bool>("SmsMailSettingsImport", local),
        "Les réglages du premier poste mis à jour sont importés, une seule fois");
    var common = await posteB.InvokeAsync<Client.SmsMail.Models.SmsMailStationSettings>("SmsMailSettingsGet");
    Check(common.Exists && common.Settings.Cabinet == "Cabinet Test" && common.Secrets is { SmsApplicationSecret: true, SmsConsumerKey: true, MailPassword: true }
        && common.Settings.Sms.ApplicationSecret == "" && common.Settings.Sms.ConsumerKey == "" && common.Settings.Email.Password == "",
        "Les autres postes voient les mêmes réglages, sans aucun secret");
    common.Settings.Cabinet = "Cabinet Modifié";
    await secretariat.InvokeAsync("SmsMailSettingsSave", common.Settings);
    var stored = app.Services.GetRequiredService<ChatServeur.SmsMail.SmsMailServerSettings>().Load()!;
    Check(stored.Cabinet == "Cabinet Modifié" && stored.Sms.ApplicationSecret == "SECRET-OVH" && stored.Email.Password == "MOT-DE-PASSE-SMTP",
        "Enregistrer sans retaper les secrets garde ceux du serveur");
    Check(!File.ReadAllText(Path.Combine(folder, "sms-mail-settings.dat")).Contains("MOT-DE-PASSE-SMTP"), "Réglages chiffrés sur le disque du serveur");
    try { await posteB.InvokeAsync("SmsMailSettingsSave", common.Settings); Check(false, "Poste non identifié refusé"); }
    catch (HubException) { checks++; }

    var agendaDay = await secretariat.InvokeAsync<List<Client.SmsMail.Models.RdvInfo>>("SmsMailAgendaDay", new DateTime(2026, 12, 3));
    Check(agendaDay.Single() is { Id: 4242, Nom: "AGENDA", Prenom: "Serveur" } r0 && r0.HeureRDV == new DateTime(2026, 12, 3, 9, 30, 0), "Le serveur lit l'agenda du jour");
    var visits = await secretariat.InvokeAsync<List<Client.SmsMail.Services.AgendaVisit>>("SmsMailAgendaHistory", new DateTime(2026, 12, 3));
    Check(visits.Single() is { PatientId: 4242, ArrivalTime: not null }, "Historique des venues transmis");
    var postIts = await secretariat.InvokeAsync<Client.SmsMail.Models.SmsMailPostIts>("SmsMailAgendaPostIts", new DateTime(2026, 1, 1), new DateTime(2026, 12, 31));
    Check(postIts.PostIts.Single().Text == "avec sa fille" && postIts.Names.Single().Nom == "AGENDA", "Post-it transmis");

    var mailMessage = new Client.SmsMail.Services.PreparedMessage
    {
        Key = "mail-serveur-1", Channel = "Mail", Contact = "patient@example.fr", Subject = "Rappel", Body = "<p>Bonjour</p>",
        ProviderService = "127.0.0.1", AppointmentStart = new DateTime(2026, 12, 3, 9, 30, 0), CalendarStart = new DateTime(2026, 12, 3, 9, 30, 0),
        CalendarEnd = new DateTime(2026, 12, 3, 10, 0, 0), IncludeCalendar = false
    };
    var notReserved = await secretariat.InvokeAsync<Client.SmsMail.Models.SmsMailSendResult>("SmsMailSend", mailMessage, false);
    Check(!notReserved.Accepted && notReserved.Status == Client.SmsMail.Services.MessageSender.AlreadyHandledStatus, "Message non réservé : jamais envoyé");
    Check(await secretariat.InvokeAsync<bool>("SmsMailReserve", new EyeChat.SmsMail.HistoryReservation
        { Key = mailMessage.Key, Channel = "Mail", Contact = mailMessage.Contact, Body = mailMessage.Body, ProviderService = "127.0.0.1" }), "Réservation du mail");
    var sent = await secretariat.InvokeAsync<Client.SmsMail.Models.SmsMailSendResult>("SmsMailSend", mailMessage, false);
    Check(!sent.Accepted && sent.Status == Client.SmsMail.Services.MessageSender.UncertainStatus, "Serveur mail injoignable : résultat « à vérifier »");
    var after = (await secretariat.InvokeAsync<List<EyeChat.SmsMail.HistoryRecord>>("SmsMailLoad")).Single(h => h.Key == mailMessage.Key);
    Check(after.Status == Client.SmsMail.Services.MessageSender.UncertainStatus, "Le serveur écrit lui-même le résultat dans l'historique");
    var again = await secretariat.InvokeAsync<Client.SmsMail.Models.SmsMailSendResult>("SmsMailSend", mailMessage, false);
    Check(again.Status == Client.SmsMail.Services.MessageSender.AlreadyHandledStatus, "Un message déjà tenté n'est jamais renvoyé");
    try { await posteB.InvokeAsync<Client.SmsMail.Models.SmsMailSendResult>("SmsMailSend", mailMessage, false); Check(false, "Envoi par un poste non identifié refusé"); }
    catch (HubException) { checks++; }
    stored.Sms.ApplicationKey = "";
    await app.Services.GetRequiredService<ChatServeur.SmsMail.SmsMailServerSettings>().SaveAsync(stored);
    try
    {
        await secretariat.InvokeAsync("SmsMailValidate", new List<Client.SmsMail.Services.PreparedMessage> { new() { Channel = "SMS", Contact = "+33612345678", Body = "x" } });
        Check(false, "Réglages SMS incomplets : refusé");
    }
    catch (HubException ex) { Check(ex.Message.Length > 0, "Réglages SMS incomplets : le message d'erreur est transmis au poste"); }

    // 10. Versions des postes : un poste plus récent se connecte, les plus anciens sont avertis.
    var oldPc = await Connect();
    await oldPc.InvokeAsync("RegisterUser", "Accueil", "", "Accueil", "Blue", "PC-ANCIEN");
    var firstReport = await oldPc.InvokeAsync<EyeChat.ClientUpdate.ClientUpdateInfo>("ReportClientVersion", "0.1.34.0", "PC-ANCIEN");
    Check(firstReport.LatestVersion == "0.1.34.0" && firstReport.LatestMachine == "PC-ANCIEN", "Premier poste : sa version est la plus récente");
    var warned = Expect<EyeChat.ClientUpdate.ClientUpdateInfo>(oldPc, "ClientUpdateAvailable");
    var newPc = await Connect();
    await newPc.InvokeAsync("RegisterUser", "Docteur", "", "Salle 1", "Blue", "PC-NOUVEAU");
    var secondReport = await newPc.InvokeAsync<EyeChat.ClientUpdate.ClientUpdateInfo>("ReportClientVersion", "0.1.38.0", "PC-NOUVEAU");
    var notice = await warned.Task.WaitAsync(timeout);
    Check(secondReport.LatestVersion == "0.1.38.0" && notice.LatestVersion == "0.1.38.0" && notice.LatestMachine == "PC-NOUVEAU",
        "Un poste plus récent se connecte : les postes plus anciens sont avertis");
    Check(EyeChat.ClientUpdate.ClientVersions.IsNewer(notice.LatestVersion, "0.1.34.0") && !EyeChat.ClientUpdate.ClientVersions.IsNewer("0.1.38.0", "0.1.38.0"),
        "Comparaison des versions");
    var updates = Path.Combine(folder, "uptEye");
    Directory.CreateDirectory(Path.Combine(updates, "Client_0.1.40.0_Test"));
    File.WriteAllText(Path.Combine(updates, "Client_0.1.40.0_Test", "Client_0.1.40.0_x64.msixbundle"), "paquet");
    File.WriteAllText(Path.Combine(updates, "Client_0.1.40.0_Test", "Install.ps1"), "");
    Directory.CreateDirectory(Path.Combine(updates, "Client_0.1.39.0_Test"));
    versions.UpdateFolder = updates;
    var withFolder = await oldPc.InvokeAsync<EyeChat.ClientUpdate.ClientUpdateInfo>("ReportClientVersion", "0.1.34.0", "PC-ANCIEN");
    var newestPackage = EyeChat.ClientUpdate.ClientVersions.FindLatest(updates);
    Check(withFolder.LatestVersion == "0.1.40.0" && withFolder.LatestMachine == "" && withFolder.UpdateFolder == updates
        && newestPackage!.Version == new Version(0, 1, 40, 0) && newestPackage.InstallerPath!.EndsWith("Client_0.1.40.0_x64.msixbundle"),
        "Paquet plus récent déposé dans le dossier des mises à jour : trouvé, avec son .msixbundle");
    Check(EyeChat.ClientUpdate.ClientVersions.FindLatest(Path.Combine(folder, "absent")) == null, "Dossier absent : aucune erreur");
    Check(versions.Entries().Select(e => e.Machine).SequenceEqual(new[] { "PC-NOUVEAU", "PC-ANCIEN" }), "Liste des postes et de leurs versions");
    try { await oldPc.InvokeAsync<EyeChat.ClientUpdate.ClientUpdateInfo>("ReportClientVersion", "pas une version", "X"); Check(false, "Version invalide refusée"); }
    catch (HubException) { checks++; }

    // 11. Fiche « RDV de la famille » : recherche, fiche des RDV à venir, envoi par mail par le serveur.
    var byName = await secretariat.InvokeAsync<List<Client.SmsMail.Services.FamilyCardCandidate>>("FamilyCardSearch", "brun ana");
    Check(byName.Single() is { PatientId: 601, FamilySize: 2 } c601 && c601.Display.Contains("05/03/1980"), "Recherche par nom et prénom : la personne, avec la taille de sa famille");
    Check(byName.Single().Phones.SequenceEqual(new[] { "06 12 34 56 78 · portable", "03 87 00 00 01" }), "Téléphones du patient, portable d'abord (message individuel)");
    var byBirth = await secretariat.InvokeAsync<List<Client.SmsMail.Services.FamilyCardCandidate>>("FamilyCardSearch", "5/3/1980");
    Check(byBirth.Single().PatientId == 601, "Recherche par date de naissance");
    Check((await secretariat.InvokeAsync<List<Client.SmsMail.Services.FamilyCardCandidate>>("FamilyCardSearch", "ana")).Select(c => c.PatientId).OrderBy(x => x).SequenceEqual(new[] { 601, 777 }),
        "Recherche par prénom seul : plusieurs personnes");
    var card = await secretariat.InvokeAsync<Client.SmsMail.Services.FamilyCard>("FamilyCardGet", 602);
    Check(card.Members.Select(m => m.PatientId).SequenceEqual(new[] { 601, 602 }) && card.Appointments.Select(a => a.PatientId).SequenceEqual(new[] { 601, 602 })
        && card.Appointments[0].Name == "Ana BRUN" && card.Emails.SequenceEqual(new[] { "ana@example.fr" }) && card.Cabinet == "Cabinet Modifié",
        "Fiche : toute la famille du plus âgé au plus jeune (recherche faite avec l'enfant), RDV dans l'ordre, mail proposé");
    var html = Client.SmsMail.Services.FamilyCardDocument.Html(card);
    Check(html.Contains("Rendez-vous de la famille") && html.Contains("BRUN Ana") && html.Contains("BRUN Eli") && html.Contains("14:30") && !html.Contains("Remarque"),
        "Fiche imprimable : membres, dates et heures");
    Check(Client.SmsMail.Services.FamilyCardDocument.JoinNames(new[] { "Jacques", "Lucie", "Jeanne" }) == "Jacques, Lucie et Jeanne"
        && Client.SmsMail.Services.FamilyCardDocument.JoinNames(new[] { "Jacques" }) == "Jacques" && html.Contains("Pour Ana") && html.Contains("Pour Eli"),
        "Fiche : « Pour Jacques, Lucie et Jeanne » sous chaque rendez-vous");
    Check(card.Appointments.All(a => a.Start.Date > DateTime.Today), "Fiche : le rendez-vous du jour n'y figure pas");
    var alone = await secretariat.InvokeAsync<Client.SmsMail.Services.FamilyCard>("FamilyCardGet", 777);
    // Date de la consultation d'après son numéro (post-it) ; absente ou Access indisponible : null, sans erreur.
    Check(await secretariat.InvokeAsync<DateTime?>("StudioConsultationDate", 601, 9001) == DateTime.Today
        && await secretariat.InvokeAsync<DateTime?>("StudioConsultationDate", 601, 9002) == null
        && await secretariat.InvokeAsync<DateTime?>("StudioConsultationDate", 601, 666) == null, "Date de consultation par son numéro (base Access)");
    // Personne hors famille venue avec elle (ajoutée au post-it ou par « + personne ») : sur la même fiche.
    var together = await secretariat.InvokeAsync<Client.SmsMail.Services.FamilyCard>("FamilyCardGetWith", 602, new List<int> { 777, 601, 777 });
    Check(together.Members.Select(m => m.PatientId).OrderBy(x => x).SequenceEqual(new[] { 601, 602, 777 }) && together.PatientId == 602,
        "Fiche avec une personne ajoutée à la main : famille + personne, sans doublon");
    var aloneWithFamilyMember = await secretariat.InvokeAsync<Client.SmsMail.Services.FamilyCard>("FamilyCardGetWith", 777, new List<int> { 602 });
    Check(aloneWithFamilyMember.Members.Select(m => m.PatientId).OrderBy(x => x).SequenceEqual(new[] { 602, 777 }),
        "Personne d'une autre famille ajoutée : la fiche garde ses personnes");
    // Cotation OR / V3F : le patient doit être dans la liste des patients d'EyeChat.
    Check(EyeChat.SmsMail.DayPostItLine.ExamIn("CS OR") == "OR" && EyeChat.SmsMail.DayPostItLine.ExamIn("v3f+cv") == "V3F"
        && EyeChat.SmsMail.DayPostItLine.ExamIn("CS CV") == null && EyeChat.SmsMail.DayPostItLine.ExamIn("ORTHO") == null
        && EyeChat.SmsMail.DayPostItLine.ExamIn("OCT") == null && EyeChat.SmsMail.DayPostItLine.ExamIn("OR DE20") == "OR"
        && EyeChat.SmsMail.DayPostItLine.ExamIn("or v3f") == "OR + V3F" && EyeChat.SmsMail.DayPostItLine.ExamIn("OR V3F DE20") == "OR + V3F",
        "Cotations d'examen reconnues (OR, V3F ; pas OCT)");
    var listed = new[] { ("Humbert", "Jean"), ("DÉSIRÉ", "") };
    Check(EyeChat.SmsMail.DayPostItLine.InExamList("Jean HUMBERT", listed) && EyeChat.SmsMail.DayPostItLine.InExamList("Anne DESIRE", listed)
        && !EyeChat.SmsMail.DayPostItLine.InExamList("Liliane HUMBERT", listed) && !EyeChat.SmsMail.DayPostItLine.InExamList("Robert DILINGER", listed),
        "Liste des patients : nom et prénom comparés sans accents ni majuscules");
    var mailedTogether = await secretariat.InvokeAsync<string>("FamilyCardSendMailWith", 602, "ana@example.fr", new List<int>(), new List<int> { 777 });
    Check(mailedTogether.StartsWith("Fiche famille"), "Envoi par mail de la fiche avec la personne ajoutée");
    Check(alone.Members.Single().PatientId == 777 && Client.SmsMail.Services.FamilyCardDocument.Html(alone).Contains("Aucun rendez-vous à venir"), "Personne seule sans RDV");
    var mailed = await secretariat.InvokeAsync<string>("FamilyCardSendMail", 601, "ana@example.fr", new List<int> { 602 });
    Check(mailed.StartsWith("Fiche famille — non confirmée") && (await secretariat.InvokeAsync<List<EyeChat.SmsMail.HistoryRecord>>("SmsMailLoad"))
        .Any(h => h.Key.StartsWith("fiche-famille-601-") && h.Contact == "ana@example.fr" && h.Status.StartsWith("Fiche famille")), "Envoi par mail : résultat écrit dans l'historique");
    var withoutEli = Client.SmsMail.Services.FamilyCardDocument.Without(card, new[] { 602 });
    Check(withoutEli.Members.Single().PatientId == 601 && withoutEli.Appointments.All(a => a.PatientId == 601)
        && !Client.SmsMail.Services.FamilyCardDocument.Html(withoutEli).Contains("Eli"), "Personne retirée : ni dans l'en-tête, ni dans les rendez-vous");
    try { await secretariat.InvokeAsync<string>("FamilyCardSendMail", 601, "ana@example.fr", new List<int> { 601, 602 }); Check(false, "Fiche vide refusée"); }
    catch (HubException) { checks++; }
    try { await secretariat.InvokeAsync<string>("FamilyCardSendMail", 601, "pas-une-adresse", new List<int>()); Check(false, "Adresse invalide refusée"); }
    catch (HubException) { checks++; }

    Check(ChatServeur.SmsMail.FamilyCardService.ParseDate("27/10/90") == new DateTime(1990, 10, 27)
        && ChatServeur.SmsMail.FamilyCardService.ParseDate("27-10-90") == new DateTime(1990, 10, 27)
        && ChatServeur.SmsMail.FamilyCardService.ParseDate("27.10.1990") == new DateTime(1990, 10, 27)
        && ChatServeur.SmsMail.FamilyCardService.ParseDate("271090") == new DateTime(1990, 10, 27)
        && ChatServeur.SmsMail.FamilyCardService.ParseDate("05/03/30") == new DateTime(1930, 3, 5)
        && ChatServeur.SmsMail.FamilyCardService.ParseDate("BRUN") == null, "Fiche famille : dates de naissance sous toutes les formes");

    async Task<string> Catch(Func<Task> call)
    {
        try { await call(); return ""; }
        catch (HubException ex) { return ex.Message; }
    }
    // Titre seul du post-it RSE (« RSE », « R.S.E : ») : jamais une ligne du résumé.
    var titled = ChatServeur.Resumes.ResumeView.Parse("RSE\n04/04/17 OCT : naevus sans relief\nR.S.E :\n12/06/17 OCT : stable");
    Check(titled.Entries.Count == 2 && titled.Entries.All(e => e.Date != null), "Résumé : le titre « RSE » du post-it n'est pas une ligne");
    var notTitle = ChatServeur.Resumes.ResumeView.Parse("RSE de 2019 perdus");
    Check(notTitle.Entries.Count == 1, "Résumé : une vraie ligne qui commence par RSE est gardée");

    // 11 bis. Résumé EyeChat depuis les postes : création depuis les RSE, saisie, modification, conflit, pachymétrie, prévenir les autres.
    await resumeStore.UpsertAsync(new[] { new ChatServeur.Resumes.StudioPostIt(900, 701, new DateTime(2024, 1, 1), 12648392, "ŒIL DROIT\n12/03/14 : OCT OD normal\n20/08/24 : 15ème injection EYLEA OD") }, 12648392);
    var blank = await secretariat.InvokeAsync<EyeChat.SmsMail.ResumeSheet>("ResumeGet", 701);
    Check(!blank.Exists && blank.RsePostIts == 1 && blank.Lines.Count == 0, "Résumé (poste) : pas encore créé, un RSE disponible");
    var resumeChanged = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    oldPc.On<int>("ResumeChanged", id => resumeChanged.TrySetResult(id));
    var synced = await secretariat.InvokeAsync<EyeChat.SmsMail.ResumeSheet>("ResumeSyncStudio", 701);
    Check(synced.Exists && synced.Lines.Count == 2 && synced.Lines.All(l => l.Eye == "OD") && synced.Notice.Contains("créé"), "Résumé (poste) : créé depuis le RSE");
    Check(await resumeChanged.Task.WaitAsync(timeout) == 701, "Résumé (poste) : les autres postes sont prévenus");
    var resumeWithLine = await secretariat.InvokeAsync<EyeChat.SmsMail.ResumeSheet>("ResumeAdd", 701, "oct 2025", "OG", "Champ visuel OG normal");
    var cv = resumeWithLine.Lines.Single(l => l.Text == "Champ visuel OG normal");
    Check(cv is { Eye: "OG", Approximate: true, Date: "oct 2025", Source: "Saisie", UpdatedBy: "Secretariat" }, "Résumé (poste) : ligne ajoutée");
    var edited = await oldPc.InvokeAsync<EyeChat.SmsMail.ResumeSheet>("ResumeUpdate", 701, cv.Id, cv.Version, "12/10/25", "OG", "Champ visuel OG normal, fiable");
    Check(edited.Lines.Single(l => l.Id == cv.Id) is { Date: "12/10/25", Version: 2, UpdatedBy: "Accueil" }, "Résumé (poste) : ligne modifiée depuis un autre poste");
    var refused = await Catch(() => secretariat.InvokeAsync<EyeChat.SmsMail.ResumeSheet>("ResumeUpdate", 701, cv.Id, cv.Version, "", "OG", "écrase"));
    Check(refused.Contains("modifiée ou supprimée entre-temps"), "Résumé (poste) : modification sur une version dépassée refusée");
    var badResumeDate = await Catch(() => secretariat.InvokeAsync<EyeChat.SmsMail.ResumeSheet>("ResumeAdd", 701, "hier", "OG", "x"));
    Check(badResumeDate.Contains("non comprise"), "Résumé (poste) : date incomprise refusée avec un message clair");
    var pachySheet = await secretariat.InvokeAsync<EyeChat.SmsMail.ResumeSheet>("ResumeAddPachymetry", 701);
    Check(pachySheet.Notice.Contains("1 ajoutée") && pachySheet.Lines.Any(l => l.Source == "Pachymétrie" && l.Eye == "ODG" && l.Text.Contains("OD 540 µm")), "Résumé (poste) : pachymétrie ajoutée");
    var gone = await secretariat.InvokeAsync<EyeChat.SmsMail.ResumeSheet>("ResumeDelete", 701, cv.Id, 2);
    Check(gone.Lines.All(l => l.Id != cv.Id), "Résumé (poste) : ligne supprimée");
    Check(ChatServeur.ChatHubStateFilter.IsSlowExternal("ResumeAddPachymetry"), "Résumé (poste) : la lecture des consultations ne bloque pas le hub");
    // Une ligne par date : deux post-it RSE du même patient (OD puis OG le même jour, et une ligne recopiée) ne font qu'une ligne.
    await resumeStore.UpsertAsync(new[]
    {
        new ChatServeur.Resumes.StudioPostIt(950, 702, new DateTime(2023, 1, 1), 12648392, "ŒIL DROIT\n12/03/24 : OCT OD normal\n20/08/24 : IVT EYLEA OD"),
        new ChatServeur.Resumes.StudioPostIt(951, 702, new DateTime(2024, 9, 1), 12648392, "ŒIL GAUCHE\n12/03/24 : OCT OG œdème maculaire\n\nRSE recopié :\n20/08/24 : IVT EYLEA OD"),
        new ChatServeur.Resumes.StudioPostIt(952, 703, null, 65535, "Rappeler"),
    }, 12648392);
    var byDate = await secretariat.InvokeAsync<EyeChat.SmsMail.ResumeSheet>("ResumeSyncStudio", 702);
    var march = byDate.Lines.Where(l => l.Date == "12/03/24").ToList();
    Check(march.Count == 1 && march[0].Eye == "ODG" && march[0].Text.Contains("OD : OCT OD normal") && march[0].Text.Contains("OG : OCT OG"),
        "Résumé (poste) : une seule ligne pour une date (OD et OG réunis)");
    Check(byDate.Lines.Count(l => l.Date == "20/08/24") == 1 && byDate.Lines.Single(l => l.Date == "20/08/24").Text.Split('\n').Length == 1,
        "Résumé (poste) : ligne recopiée gardée une seule fois");
    var sameDay = await secretariat.InvokeAsync<EyeChat.SmsMail.ResumeSheet>("ResumeAdd", 702, "12/03/2024", "OD", "Champ visuel OD normal");
    Check(sameDay.Lines.Count(l => l.Date == "12/03/24") == 1 && sameDay.Lines.Single(l => l.Date == "12/03/24").Text.Contains("Champ visuel OD normal"),
        "Résumé (poste) : saisie à une date existante ajoutée à sa ligne");
    var crlf = await secretariat.InvokeAsync<EyeChat.SmsMail.ResumeSheet>("ResumeAdd", 702, "01/01/20", "OG", "RM consulte\rV3F OG = déchirure\r\n+ déchirure à 5h");
    Check(crlf.Lines.Single(l => l.Date == "01/01/20").Text == "RM consulte\nV3F OG = déchirure\n+ déchirure à 5h", "Résumé (poste) : retours à la ligne du poste gardés");
    Check(ChatServeur.Resumes.ResumeBook.Lines("OD : angio OCT Dr X" + new string(' ', 120) + "OD = 9/10   \r\nFOD = RAS") == "OD : angio OCT Dr X\nOD = 9/10\nFOD = RAS",
        "Résumé : espaces de mise en colonnes de StudioV remplacés par un retour à la ligne");
    var layout = EyeChat.SmsMail.ResumeLayout.Parts("OD : OCT Dr X\n   Fine récidive traitée ce jour\n/ Sera revue à 9 semaines\nOG : OCT Dr X\nPas de signe exsudatif");
    Check(layout.Count == 2 && layout[0] is { Eye: "OD", Title: "OCT Dr X" } && layout[0].Lines[0] == "Fine récidive traitée ce jour"
        && layout[0].Lines[1] == "Sera revue à 9 semaines" && layout[1].Lines.Single() == "Pas de signe exsudatif",
        "Résumé : mise en forme par œil, texte uniforme");
    var spans = EyeChat.SmsMail.ResumeLayout.Spans("IVT **EYLEA** n°3, *revoir* dans __4 semaines__ ***urgent***");
    Check(spans.Single(x => x.Text == "EYLEA") is { Bold: true, Italic: false, Underline: false }
        && spans.Single(x => x.Text == "revoir") is { Italic: true, Bold: false }
        && spans.Single(x => x.Text == "4 semaines") is { Underline: true, Bold: false }
        && spans.Single(x => x.Text == "urgent") is { Bold: true, Italic: true }
        && spans.First().Text == "IVT " && !spans.First().Bold,
        "Résumé : gras, italique, souligné posés par l'utilisateur");
    {
        var typed = new List<EyeChat.SmsMail.ResumeSpan>
        {
            new("FOG = ", false, false, false), new("déficit de son EP temporal", false, false, true), new("\r", false, false, false),
            new("TOG = 24 ", true, false, false), new("à recontrôler", true, true, false), new(" par RM ", false, false, false),
            new("\r3 * 2", false, false, false),
        };
        var marked = EyeChat.SmsMail.ResumeLayout.Marked(typed);
        var back = marked.Split('\n').Select(EyeChat.SmsMail.ResumeLayout.Spans).ToList();
        Check(marked == "FOG = __déficit de son EP temporal__\n**TOG = 24** ***à recontrôler*** par RM \n3 * 2"
            && back[0][1] is { Text: "déficit de son EP temporal", Underline: true } && back[1][0] is { Text: "TOG = 24", Bold: true, Italic: false }
            && back[1][2] is { Text: "à recontrôler", Bold: true, Italic: true } && back[1][3] is { Text: " par RM ", Bold: false } && back[2].Single().Text == "3 * 2",
            "Résumé : texte mis en forme dans la zone de saisie enregistré puis relu à l'identique");
    }
    Check(EyeChat.SmsMail.ResumeLayout.Plain("TO 3 * 2 = 6\n* note\n**fin") == "TO 3 * 2 = 6\n* note\n**fin",
        "Résumé : étoiles sans marque de fin gardées telles quelles");
    Check(EyeChat.SmsMail.ResumeLayout.Plain("**EYLEA** OD\n__RDV__ *1 mois*") == "EYLEA OD\nRDV 1 mois", "Résumé : texte brut sans marques");
    Check(EyeChat.SmsMail.ResumeLayout.Html("<b>x</b> **gras**") == "&lt;b&gt;x&lt;/b&gt; <b>gras</b>", "Résumé : HTML encodé avec la mise en forme");
    Check(EyeChat.SmsMail.ResumeLayout.EyeBullets("OCT FOD : Papille normale petite perte sup\nComplexe ganglionnaire subnormal\nFOG : Papille normale\nComplexe normal\n=> NO OD SUBNORMAL\n=> NO OG NORMAL")
        == "OCT :\n• FOD : Papille normale petite perte sup\nComplexe ganglionnaire subnormal\n• FOG : Papille normale\nComplexe normal\n=> NO OD SUBNORMAL\n=> NO OG NORMAL",
        "Résumé : « OCT FOD : » mis en liste (titre puis • FOD, • FOG)");
    Check(EyeChat.SmsMail.ResumeLayout.EyeBullets("TONUS TOD : 18\nTOG : 17\nSANS TRAITEMENT TOD - TOG : 23 22\nBio OD : ras\nOG : ras")
        == "TONUS :\n• TOD : 18\n• TOG : 17\nSANS TRAITEMENT TOD - TOG : 23 22\nBio :\n• OD : ras\n• OG : ras",
        "Résumé : TOD, TOG, OD, OG mis en liste (pas « TOD - TOG : »)");
    Check(EyeChat.SmsMail.ResumeLayout.Parts("Bio OD : ras\nmacula ok").Select(p => p.Eye).SequenceEqual(new[] { "", "OD" }), "Résumé : « • OD : » gardé avec l'étiquette de l'œil");
    Check(EyeChat.SmsMail.ResumeLayout.EyeBullets("OCT :\n• FOD : x\n• FOG : y") == "OCT :\n• FOD : x\n• FOG : y", "Résumé : liste de fond d'œil déjà faite gardée");
    Check(EyeChat.SmsMail.ResumeLayout.Parts("Glaucome\nTimoptol 0,5 %").Single() is { Eye: "", Lines.Count: 2 }, "Résumé : texte sans œil gardé en un bloc");
    var digest = ChatServeur.Resumes.ConsultationDigest.Of(
        "CONTRÔLE TONUS\nMESURE PAR TONOMETRE A AIR\nSANS  TRAITEMENT  TOD -  TOG :       23          22\nTonus Rectifie             -3       -4            20          18\n"
        + "FOG :Papille un peu excavée\n          perte de fibres en inférieur\n          épaisseur totale RNFL 70 => 71\n     Macula normale Champ rétinien normal\n"
        + "Bio OG = lésion fictive stable\nBio ODG = ras\n=> TONUS BON\n=> REVOIR DANS 1 AN");
    Check(digest == "TO 23 / 22 sans traitement, corrigé 20 / 18 (air)\nFOG : Papille un peu excavée, perte de fibres en inférieur, épaisseur totale RNFL 70 => 71\n"
        + "Bio OG : lésion fictive stable\n=> TONUS BON\n=> REVOIR DANS 1 AN", "Consultation : tonus, constatations anormales et conclusions gardés, normal retiré");
    var consults = await secretariat.InvokeAsync<EyeChat.SmsMail.ResumeSheet>("ResumeAddConsultations", 704);
    var june = consults.Lines.SingleOrDefault(l => l.Date == "09/06/25");
    Check(june != null && june.Source == "Consultation" && june.Text == "TO 18 / 17 sous traitement (air)\nTraitement : Met TRUSOPT\nFOD : Macula avec OMC fictif\n=> SURVEILLER OMC OD\n=> REVOIR DS 1 AN"
        && consults.Lines.All(l => l.Date != "01/09/25") && consults.Lines.Any(l => l.Source == "Pachymétrie"),
        "Résumé (poste) : consultations reprises, posologie et examens normaux laissés de côté");
    Check(consults.Lines.Single(l => l.Date == "04/11/25").Text == "TO 19 / 20\nOrdonnance : XALATAN", "Résumé (poste) : tonus des champs TOD/TOG et ordonnance repris");
    var consultsAgain = await secretariat.InvokeAsync<EyeChat.SmsMail.ResumeSheet>("ResumeAddConsultations", 704);
    Check(consultsAgain.Lines.Count == consults.Lines.Count && consultsAgain.Notice.Contains("0 ligne(s) ajoutée(s)"), "Résumé (poste) : consultations pas reprises deux fois");
    var resync = await secretariat.InvokeAsync<EyeChat.SmsMail.ResumeSheet>("ResumeSyncStudio", 702);
    Check(resync.Lines.Count == crlf.Lines.Count && resync.Notice.Contains("Rien de nouveau"), "Résumé (poste) : lignes regroupées pas reprises de nouveau");
    var otherColor = await secretariat.InvokeAsync<EyeChat.SmsMail.ResumeSheet>("ResumeSyncStudio", 703);
    Check(otherColor.Lines.Count == 0 && otherColor.Notice.Contains("1 post-it d'une autre couleur"), "Résumé (poste) : post-it d'une autre couleur signalé");

    // 11 ter. Outil ResumeTri : tri des lignes des consultations hors du cabinet, puis import du fichier chiffré.
    var triage = new ChatServeur.Resumes.ConsultationTriage();
    triage.Add(705, new EyeChat.Fundus.FoConsultation("t1", new DateTime(2023, 2, 1), "Glaucome chronique connu\nVient pour renouvellement\n=> REVOIR DANS 1 AN", ""));
    triage.Add(705, new EyeChat.Fundus.FoConsultation("t2", new DateTime(2024, 2, 1), "Vient pour renouvellement\nIntolérance à l'iode 2024", ""));
    triage.Add(706, new EyeChat.Fundus.FoConsultation("t3", new DateTime(2024, 3, 5), "Vient pour renouvellement", ""));
    var sorts = triage.Patterns();
    Check(sorts[0] is { Pattern: "vient pour renouvellement", Count: 3, FromRules: false } && sorts.Any(p => p.Pattern == "=> revoir dans # an" && p.FromRules),
        "ResumeTri : lignes regroupées par sorte (chiffres près), les plus fréquentes d'abord");
    Check(ChatServeur.Resumes.ConsultationTriage.Pattern("Allergie au COSOPT 2024.") == "allergie au cosopt #", "ResumeTri : sorte d'une ligne");
    Check(triage.Build().Select(i => i.Id).SequenceEqual(new[] { "t1" }), "ResumeTri : sans décision, seules les lignes des règles partent");
    triage.Decisions["glaucome chronique connu"] = new(ChatServeur.Resumes.TriageChoice.Keep, ChatServeur.Resumes.ConsultationTriage.ByYou);
    triage.Decisions["vient pour renouvellement"] = new(ChatServeur.Resumes.TriageChoice.Drop, ChatServeur.Resumes.ConsultationTriage.ByModel);
    triage.Decisions["=> revoir dans # an"] = new(ChatServeur.Resumes.TriageChoice.Drop, ChatServeur.Resumes.ConsultationTriage.ByYou);
    var reloaded = new ChatServeur.Resumes.ConsultationTriage();
    reloaded.LoadDecisions(triage.DecisionsJson());
    Check(reloaded.Decisions.Count == 3 && reloaded.Decisions["glaucome chronique connu"].By == "Vous", "ResumeTri : décisions enregistrées et relues");
    var items = triage.Build();
    Check(items.Count == 1 && items[0] is { Patient: 705, Id: "t1", Text: "Glaucome chronique connu" } && triage.Containing("vient pour renouvellement").Count() == 3,
        "ResumeTri : lignes gardées par vous ajoutées, lignes des règles jetées retirées");
    Check(ChatServeur.Resumes.OllamaLineSorter.Parse("{\"garder\":[2,9,0,\"x\"]}", 3) is { } keepMask && keepMask.SequenceEqual(new[] { false, true, false })
        && ChatServeur.Resumes.OllamaLineSorter.Parse("pas du json", 3) == null && ChatServeur.Resumes.OllamaLineSorter.Prompt(new[] { "a\n b", "c" }) == "1. a b\n2. c\n",
        "ResumeTri : réponse d'Ollama lue (numéros hors liste ignorés), réponse illisible laissée à décider");
    var lot = triage.RandomBatch(10, new Random(1));
    Check(lot.Count == 1 && lot[0].Id == "t2", "ResumeTri : lot au hasard parmi les consultations qui ont encore une ligne à décider");
    triage.Decisions["intolérance à l'iode #"] = new(ChatServeur.Resumes.TriageChoice.Keep, ChatServeur.Resumes.ConsultationTriage.ByYou, DateTime.Now);
    var examples = triage.Examples();
    Check(examples.Count == 3 && examples[0] == ("Intolérance à l'iode 2024", true) && examples.All(e => e.Line != "Vient pour renouvellement")
        && triage.RandomBatch(10, new Random(1)).Count == 0, "ResumeTri : vos choix (les plus récents d'abord) donnés en exemple, pas ceux d'Ollama");
    Check(ChatServeur.Resumes.OllamaLineSorter.Prompt(new[] { "x" }, new[] { ("a", true), ("b", false) }).Contains("GARDER : a\nJETER : b\n\nLignes à classer :\n1. x")
        && ChatServeur.Resumes.ConsultationTriage.Agreement(new[] { (true, true), (false, true), (false, false), (true, true) }) == 0.75,
        "ResumeTri : exemples dans la demande à Ollama, taux d'accord du lot");
    triage.Decisions.Remove("intolérance à l'iode #");
    var patientHistory = triage.PatientLines(705);
    Check(patientHistory.Select(l => l.Line).SequenceEqual(new[] { "=> REVOIR DANS 1 AN", "Glaucome chronique connu", "Vient pour renouvellement", "Vient pour renouvellement", "Intolérance à l'iode 2024" })
        && patientHistory[0].FromRules && patientHistory[4].Date.Year == 2024, "Test sur un patient : tout son historique, dans l'ordre des dates");
    var patientPrompt = ChatServeur.Resumes.OllamaLineSorter.PatientPrompt(patientHistory.Skip(2).ToList(), patientHistory.Take(1).ToList());
    Check(patientPrompt.Contains("- 01/02/2023 : => REVOIR DANS 1 AN\n") && patientPrompt.Contains("1. [01/02/2023] Vient pour renouvellement\n")
        && patientPrompt.Contains("3. [01/02/2024] Intolérance à l'iode 2024\n"), "Test sur un patient : lignes datées et numérotées, déjà retenu rappelé");
    Check(ChatServeur.Resumes.ConsultationTriage.RawLines(new EyeChat.Fundus.FoConsultation("r1", DateTime.Today, "FOD :  drusen\r\n\r\n  ---  \n  Sera revu", "OD +1,00", Tod: "18"))
        .SequenceEqual(new[] { "FOD : drusen", "Sera revu", "OD +1,00", "TOD / TOG : 18 / ?" }), "Essai sur un patient : lignes brutes des consultations (vides et traits retirés, tonus ajouté)");
    var fakeOllama = new FakeOllama();
    using (var sorter = new ChatServeur.Resumes.OllamaLineSorter("essai", fakeOllama))
    {
        var chosen = await sorter.SelectForPatientAsync(patientHistory, CancellationToken.None);
        Check(chosen.SequenceEqual(new bool?[] { false, true, false, false, true }) && fakeOllama.Requests == 2 && fakeOllama.LastBody.Contains("\"think\":false") == false,
            "Test sur un patient : numéros choisis par le modèle ; option « think » retirée si Ollama la refuse");
    }
    Check(EyeChat.Fundus.FoAccessData.InSample("1240", 20) && !EyeChat.Fundus.FoAccessData.InSample("1241", 20) && EyeChat.Fundus.FoAccessData.InSample("7", 1)
        && Enumerable.Range(0, 2000).Count(i => EyeChat.Fundus.FoAccessData.InSample("P" + i, 20)) is > 50 and < 150,
        "ResumeTri : échantillon « 1 patient sur N » (code numérique multiple de N, sinon empreinte stable)");
    items.Add(new ChatServeur.Resumes.ConsultationResumeItem(705, "t9", new DateTime(2023, 2, 1, 10, 0, 0), "OD : DMLA exsudative\nIVT EYLEA"));
    var sealedFile = ChatServeur.Resumes.ConsultationTriage.Export(items, "mot-de-passe-long");
    Check(!System.Text.Encoding.UTF8.GetString(sealedFile).Contains("Glaucome"), "ResumeTri : fichier chiffré (aucun texte lisible)");
    var wrongPassword = false;
    try { ChatServeur.Resumes.ConsultationTriage.Read(sealedFile, "mauvais-mot-de-passe"); } catch (InvalidOperationException) { wrongPassword = true; }
    Check(wrongPassword, "ResumeTri : mauvais mot de passe refusé");
    var opened = ChatServeur.Resumes.ConsultationTriage.Read(sealedFile, "mot-de-passe-long");
    var book = app.Services.GetRequiredService<ChatServeur.Resumes.ResumeBook>();
    var imported = await book.ImportConsultationResumesAsync(opened.Items, "test");
    var importedSheet = await secretariat.InvokeAsync<EyeChat.SmsMail.ResumeSheet>("ResumeGet", 705);
    Check(imported == (1, 2, 0) && importedSheet.Lines.Count == 1 && importedSheet.Lines[0].Date == "01/02/23"
        && importedSheet.Lines[0].Text.Contains("Glaucome chronique connu") && importedSheet.Lines[0].Text.Contains("IVT EYLEA"),
        "Import ResumeTri : consultations ajoutées au résumé, une ligne par date");
    Check(await book.ImportConsultationResumesAsync(opened.Items, "test") == (1, 0, 2), "Import ResumeTri : fichier réimporté sans doublon");

    // 12. Post-it de famille du jour : une saisie, visible depuis le dossier de chaque membre, sur tous les postes.
    var empty = await secretariat.InvokeAsync<EyeChat.SmsMail.DayPostIt>("DayPostItGet", 601);
    Check(empty.Text == "" && empty.Members.Select(m => m.PatientId).OrderBy(x => x).SequenceEqual(new[] { 601, 602 }), "Post-it du jour : vide, prêt pour toute la famille");
    var changed = new TaskCompletionSource<List<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
    oldPc.On<List<int>>("DayPostItChanged", ids => changed.TrySetResult(ids));
    await secretariat.InvokeAsync<EyeChat.SmsMail.DayPostItSaveResult>("DayPostItSave", 601, "Ana CS\n*****\nEli OR 1ok", "#FFF8B0", new List<int>(), 0L);
    var notified = await changed.Task.WaitAsync(timeout);
    Check(notified.OrderBy(x => x).SequenceEqual(new[] { 601, 602 }), "Les autres postes sont prévenus pour toute la famille");
    var fromChild = await oldPc.InvokeAsync<EyeChat.SmsMail.DayPostIt>("DayPostItGet", 602);
    Check(fromChild.Text.Contains("Eli OR 1ok") && fromChild.UpdatedBy == "Secretariat" && fromChild.Members.Count == 2, "Dossier d'un autre membre : le même post-it");
    var stale = fromChild.Revision;
    Check((await oldPc.InvokeAsync<EyeChat.SmsMail.DayPostItSaveResult>("DayPostItSave", 602, "Ana CS\n*****\nEli OR 2ok", "#FFF8B0", new List<int>(), fromChild.Revision)).Saved,
        "Enregistrement sur la dernière version : accepté");
    // Deux postes en même temps : le second part d'une version dépassée → rien n'est écrasé, le texte de l'autre est renvoyé.
    var conflict = await secretariat.InvokeAsync<EyeChat.SmsMail.DayPostItSaveResult>("DayPostItSave", 601, "Ana CS\n*****\nEli OR 1ok\nPaul CS", "#FFF8B0", new List<int>(), stale);
    Check(!conflict.Saved && conflict.CurrentText.EndsWith("Eli OR 2ok") && conflict.UpdatedBy == "Accueil", "Saisie simultanée : refus, texte de l'autre poste renvoyé");
    var merged = EyeChat.SmsMail.DayPostItMerge.Merge("Ana CS\n*****\nEli OR 1ok\nPaul CS", conflict.CurrentText);
    Check(merged == "Ana CS\n*****\nEli OR 1ok\nPaul CS\nEli OR 2ok", "Fusion : les lignes des deux postes sont gardées");
    Check((await secretariat.InvokeAsync<EyeChat.SmsMail.DayPostItSaveResult>("DayPostItSave", 601, merged, "#FFF8B0", new List<int>(), conflict.Revision)).Saved,
        "Texte fusionné enregistré");
    Check((await oldPc.InvokeAsync<EyeChat.SmsMail.DayPostIt>("DayPostItGet", 602)).Text.Contains("Paul CS"), "L'autre poste voit la fusion");
    Check((await secretariat.InvokeAsync<EyeChat.SmsMail.DayPostIt>("DayPostItGet", 601)).Text.EndsWith("Eli OR 2ok"), "Un seul post-it par famille : modifié depuis n'importe quel membre");
    Check(EyeChat.SmsMail.DayPostItMerge.Merge("a\nb", "a\nb") == "a\nb", "Rien de nouveau : texte inchangé");
    Check((await secretariat.InvokeAsync<EyeChat.SmsMail.DayPostIt>("DayPostItGet", 777)).Members.Single().PatientId == 777, "Patient sans famille : post-it à lui seul");
    await secretariat.InvokeAsync("DayPostItDetach", 602);
    var separated = await oldPc.InvokeAsync<EyeChat.SmsMail.DayPostIt>("DayPostItGet", 602);
    var kept = await oldPc.InvokeAsync<EyeChat.SmsMail.DayPostIt>("DayPostItGet", 601);
    Check(separated.Text == "" && kept.Text.EndsWith("Eli OR 2ok") && kept.Members.Single().PatientId == 601,
        "Membre retiré du post-it : il retrouve un post-it vide, les autres gardent le leur");
    await oldPc.InvokeAsync<EyeChat.SmsMail.DayPostItSaveResult>("DayPostItSave", 602, "Eli seul", "#FFF8B0", new List<int>(), 0L);
    Check((await secretariat.InvokeAsync<EyeChat.SmsMail.DayPostIt>("DayPostItGet", 602)).Members.Single().PatientId == 602
        && (await secretariat.InvokeAsync<EyeChat.SmsMail.DayPostIt>("DayPostItGet", 601)).Text.EndsWith("Eli OR 2ok"),
        "Son nouveau post-it ne touche pas celui de la famille (qui l'a déjà)");
    await secretariat.InvokeAsync("DayPostItDetach", 602);
    await secretariat.InvokeAsync<EyeChat.SmsMail.DayPostItSaveResult>("DayPostItSave", 601, "  ", "#FFF8B0", new List<int>(),
        (await secretariat.InvokeAsync<EyeChat.SmsMail.DayPostIt>("DayPostItGet", 601)).Revision);
    Check((await oldPc.InvokeAsync<EyeChat.SmsMail.DayPostIt>("DayPostItGet", 601)).Text == "", "Texte effacé : post-it supprimé");
    await secretariat.InvokeAsync<EyeChat.SmsMail.DayPostItSaveResult>("DayPostItSave", 602, "Sans Ana", "#FFF8B0", new List<int> { 601 }, 0L);
    Check((await secretariat.InvokeAsync<EyeChat.SmsMail.DayPostIt>("DayPostItGet", 602)).Members.Single().PatientId == 602
        && (await secretariat.InvokeAsync<EyeChat.SmsMail.DayPostIt>("DayPostItGet", 601)).Text == "", "Membre retiré avant la première saisie : pas dans le post-it");

    // 12 ter. Patient sans RDV ce jour-là et hors famille : son nom vient du registre des patients (pas son numéro seul).
    using (var regScope = app.Services.CreateScope())
    {
        var regDb = regScope.ServiceProvider.GetRequiredService<ChatDbContext>();
        regDb.PatientRegistry.Add(new ChatServeur.Registry.PatientRegistryEntry
        {
            SourceKey = "test", AccessPatientId = "36990", LastName = "MARTIN", FirstName = "Léa", SearchName = "martin lea 36990", IsActive = true, ImportedUtc = DateTime.UtcNow
        });
        await regDb.SaveChangesAsync();
    }
    var named = await secretariat.InvokeAsync<EyeChat.SmsMail.DayPostIt>("DayPostItGet", 36990);
    var unknown = await secretariat.InvokeAsync<EyeChat.SmsMail.DayPostIt>("DayPostItGet", 36991);
    Check(named.Members.Single().Name == "Léa MARTIN" && unknown.Members.Single().Name == "36991",
        "Post-it du jour : patient sans RDV ni famille nommé d'après le registre (numéro seulement s'il est inconnu)");
    Check((await secretariat.InvokeAsync<EyeChat.SmsMail.ResumeSheet>("ResumeGet", 777)).PatientName == "Ana NOIR",
        "Résumé : patient absent du registre nommé d'après la base EyeChat · EyeMail");

    Check(!EyeChat.SmsMail.DayPostItLine.CanBeFixed("a les rdv") && !EyeChat.SmsMail.DayPostItLine.CanBeFixed("A les RDV ok")
        && EyeChat.SmsMail.DayPostItLine.DelayRows.Any(r => r.Values.Any(v => v.Text == "a les rdv"))
        && new EyeChat.SmsMail.DayPostItLine { Delay = "a les rdv", Fixed = true }.Display() == "a les rdv", "« a les RDV » : bouton du délai, jamais « ok »");
    Check(!EyeChat.SmsMail.DayPostItLine.CanBeFixed("2") && !EyeChat.SmsMail.DayPostItLine.CanBeFixed("2 ans") && !EyeChat.SmsMail.DayPostItLine.CanBeFixed("2 an")
        && EyeChat.SmsMail.DayPostItLine.CanBeFixed("2 sem") && EyeChat.SmsMail.DayPostItLine.CanBeFixed("2 mois") && EyeChat.SmsMail.DayPostItLine.CanBeFixed("1,5 an")
        && EyeChat.SmsMail.DayPostItLine.ExpectedAppointments("3+3 mois") == 2 && EyeChat.SmsMail.DayPostItLine.ExpectedAppointments("4/6 mois") == 1,
        "Post-it : seul « 2 ans » n'est jamais fixé ; « 3+3 mois » attend 2 RDV");

    // 12 quater. Ancienne consultation ouverte : le post-it de ce jour-là se relit (lecture seule), aucun s'il n'y en a pas eu.
    using (var pastScope = app.Services.CreateScope())
        await pastScope.ServiceProvider.GetRequiredService<ChatServeur.SmsMail.DayPostItService>()
            .SaveLineAsync(DateTime.Today.AddDays(-2), new EyeChat.SmsMail.DayPostItLine { PatientId = 36990, Cotation = "CS", Delay = "2" }, "test");
    var pastNote = await secretariat.InvokeAsync<EyeChat.SmsMail.DayPostIt?>("DayPostItGetDay", 36990, DateTime.Today.AddDays(-2));
    var noPast = await secretariat.InvokeAsync<EyeChat.SmsMail.DayPostIt?>("DayPostItGetDay", 36990, DateTime.Today.AddDays(-3));
    Check(pastNote != null && pastNote.Lines.Single().Cotation == "CS" && pastNote.Lines.Single().Name == "Léa MARTIN" && noPast == null
        && EyeChat.SmsMail.DayPostItWidget.Build(null, DateTime.Today.AddDays(-3)).Title.StartsWith("Post-it du ")
        && EyeChat.SmsMail.DayPostItWidget.Build(pastNote, DateTime.Today.AddDays(-2)).Title.EndsWith(DateTime.Today.AddDays(-2).ToString("dd/MM/yy")),
        "Post-it d'un jour passé relu pour une ancienne consultation (aucun ce jour-là : null)");
    var pastDays = await secretariat.InvokeAsync<List<DateTime>>("DayPostItPastDays", 36990);
    Check(pastDays.Contains(DateTime.Today.AddDays(-2)) && pastDays.All(d => d < DateTime.Today), "Anciens post-it : jours passés du patient (sans aujourd'hui)");
    var fullPast = EyeChat.SmsMail.DayPostItWidget.Full(pastNote, DateTime.Today.AddDays(-2));
    Check(fullPast.Contains(DateTime.Today.AddDays(-2).ToString("dd/MM/yy")) && fullPast.Contains("CS"), "Clic sur le widget d'un post-it passé : texte complet de ce jour-là");

    // 12 bis. Note vidée alors que le post-it a des lignes : seule la note est vidée, le post-it reste (la croix l'effaçait).
    await secretariat.InvokeAsync("DayPostItSaveLine", new EyeChat.SmsMail.DayPostItLine { PatientId = 900, Cotation = "CS" }, new List<int>());
    var withLine = await secretariat.InvokeAsync<EyeChat.SmsMail.DayPostIt>("DayPostItGet", 900);
    var emptied = await secretariat.InvokeAsync<EyeChat.SmsMail.DayPostItSaveResult>("DayPostItSave", 900, "", "#FFF8B0", new List<int>(), withLine.Revision);
    var stillThere = await secretariat.InvokeAsync<EyeChat.SmsMail.DayPostIt>("DayPostItGet", 900);
    Check(emptied.Saved && stillThere.UpdatedAt.HasValue && stillThere.Lines.Single().Cotation == "CS" && stillThere.Text == "",
        "Note vide sur un post-it avec des lignes : le post-it et ses lignes restent");
    await secretariat.InvokeAsync("DayPostItRemovePatient", 900);

    // 13. Une ligne par patient : « Ana CS 6-1 GOU », « Eli OR 2 » ; « RDV fixés ? » met ok où l'agenda a un RDV (jamais après 2).
    await secretariat.InvokeAsync("DayPostItDetach", 602);
    await secretariat.InvokeAsync("DayPostItSaveLine", new EyeChat.SmsMail.DayPostItLine { PatientId = 601, Cotation = "CS", Delay = "1,5", Ordo = "GOU", Fixed = false }, new List<int>());
    await oldPc.InvokeAsync("DayPostItSaveLine", new EyeChat.SmsMail.DayPostItLine { PatientId = 602, Cotation = "OR", Delay = "2", Fixed = true }, new List<int>());
    var lines = (await secretariat.InvokeAsync<EyeChat.SmsMail.DayPostIt>("DayPostItGet", 602)).Lines.OrderBy(l => l.PatientId).ToList();
    Check(lines.Count == 2 && lines[0].Display() == "Ana BRUN CS 1,5 GOU" && lines[1].Display() == "Eli BRUN OR 2" && !lines[1].Fixed,
        "Lignes : nom et prénom préremplis, « 2 » jamais suivi de ok");
    var fixedChecks = await secretariat.InvokeAsync<List<EyeChat.SmsMail.DayPostItFixedCheck>>("DayPostItCheckFixed", 602);
    Check(fixedChecks.Single().PatientId == 601 && fixedChecks[0].Fixed && fixedChecks[0].NextAppointment?.Date == DateTime.Today.AddDays(3),
        "RDV fixés ? : seul le délai fixable est vérifié, RDV trouvé dans l'agenda");
    var afterCheck = await oldPc.InvokeAsync<EyeChat.SmsMail.DayPostIt>("DayPostItGet", 601);
    Check(EyeChat.SmsMail.DayPostItLine.FamilyText(afterCheck.Lines.OrderBy(l => l.PatientId)) == "Ana BRUN CS 1,5ok GOU\n*****************************\nEli BRUN OR 2",
        "Post-it de famille : « 1,5ok » après vérification, lignes séparées par des étoiles");
    await secretariat.InvokeAsync("DayPostItSaveLine", new EyeChat.SmsMail.DayPostItLine { PatientId = 601, Cotation = "CS", Delay = "4-8-12" }, new List<int>());
    var partial = (await secretariat.InvokeAsync<List<EyeChat.SmsMail.DayPostItFixedCheck>>("DayPostItCheckFixed", 601)).Single();
    Check(!partial.Fixed && partial.Found == 1 && partial.Expected == 3
        && !(await secretariat.InvokeAsync<EyeChat.SmsMail.DayPostIt>("DayPostItGet", 601)).Lines.Single(l => l.PatientId == 601).Fixed,
        "4-8-12 : 3 RDV attendus, 1 seul pris → pas ok");
    await secretariat.InvokeAsync("DayPostItSaveLine", new EyeChat.SmsMail.DayPostItLine { PatientId = 888, Cotation = "CS", Delay = "1,5" }, new List<int>());
    var far = (await secretariat.InvokeAsync<List<EyeChat.SmsMail.DayPostItFixedCheck>>("DayPostItCheckFixed", 888)).Single();
    Check(far.Fixed && far.NextAppointment?.Date == DateTime.Today.AddDays(700), "RDV fixés ? : un rendez-vous à près de 2 ans est trouvé");
    await secretariat.InvokeAsync("DayPostItRemovePatient", 888);
    var nextRdv = await secretariat.InvokeAsync<List<EyeChat.SmsMail.DayPostItAppointment>>("DayPostItAppointments", 601);
    Check(nextRdv.Any(r => r.PatientId == 601 && r.Start.Date == DateTime.Today.AddDays(3)) && nextRdv.All(r => r.Start.Date > DateTime.Today),
        "Post-it : prochains RDV de la famille lus dans l'agenda");
    // Pré-lecture de l'agenda : servie tant qu'elle est du jour, mise à jour par « RDV fixés ? ».
    Check(await app.Services.GetRequiredService<ChatServeur.SmsMail.AgendaSnapshotService>().RebuildAsync()
        && agendaSnapshot.Status() is { BuiltLocal: not null, Count: > 0, Error: "" }, "Pré-lecture de l'agenda faite (lecture complète)");
    var snapFrom = DateTime.Today.AddDays(1); var snapTo = DateTime.Today.AddDays(ChatServeur.SmsMail.FamilyCardService.HorizonDays);
    agendaSnapshot.ReplaceAll(snapFrom, snapTo, new[] { new Client.SmsMail.Models.RdvInfo { Id = 601, Nom = "BRUN", HeureRDV = DateTime.Today.AddDays(9).AddHours(8) } }, TimeSpan.FromSeconds(1), DateTime.Now);
    var fromSnapshot = await secretariat.InvokeAsync<List<EyeChat.SmsMail.DayPostItAppointment>>("DayPostItAppointments", 601);
    Check(fromSnapshot.Count == 1 && fromSnapshot[0].Start == DateTime.Today.AddDays(9).AddHours(8), "Prochains RDV lus dans la pré-lecture (sans Access)");
    agendaSnapshot.ReplaceAll(snapFrom, snapTo, Array.Empty<Client.SmsMail.Models.RdvInfo>(), TimeSpan.Zero, DateTime.Now.AddDays(-1));
    Check((await secretariat.InvokeAsync<List<EyeChat.SmsMail.DayPostItAppointment>>("DayPostItAppointments", 601)).Any(r => r.Start.Date == DateTime.Today.AddDays(3)),
        "Pré-lecture d'hier : l'agenda est relu directement");
    agendaSnapshot.ReplaceAll(snapFrom, snapTo, new[] { new Client.SmsMail.Models.RdvInfo { Id = 601, HeureRDV = DateTime.Today.AddDays(9) } }, TimeSpan.Zero, DateTime.Now);
    await secretariat.InvokeAsync<List<EyeChat.SmsMail.DayPostItFixedCheck>>("DayPostItCheckFixed", 601);
    var snapAfterCheck = agendaSnapshot.ForPatients(snapFrom, snapTo, new[] { 601 }, DateTime.Today)!;
    Check(snapAfterCheck.All(r => r.HeureRDV.Date != DateTime.Today.AddDays(9)) && snapAfterCheck.Any(r => r.HeureRDV.Date == DateTime.Today.AddDays(3)),
        "RDV fixés ? : lecture fraîche d'Access, la pré-lecture de ces patients est remplacée");
    var d = new DateTime(2026, 12, 7);
    Check(ChatServeur.SmsMail.AgendaSnapshotService.NextRun(d.AddHours(2)) == d.AddHours(5) && ChatServeur.SmsMail.AgendaSnapshotService.NextRun(d.AddHours(5).AddMinutes(1)) == d.AddHours(7)
        && ChatServeur.SmsMail.AgendaSnapshotService.NextRun(d.AddHours(9).AddMinutes(5)) == d.AddHours(9).AddMinutes(15)
        && ChatServeur.SmsMail.AgendaSnapshotService.NextRun(d.AddHours(20).AddMinutes(1)) == d.AddDays(1).AddHours(5), "Pré-lecture : 5 h, puis toutes les 15 min de 7 h à 20 h");
    Check(new[] { "SmsMailSend", "SmsMailRefreshSmsStatuses", "SmsMailApplyMailReports", "FamilyCardSendMail", "FamilyCardSendMailWith", "DayPostItGet" }
        .All(ChatServeur.ChatHubStateFilter.IsSlowExternal), "Appels à OVH / au serveur mail hors du verrou commun (un envoi de SMS ne bloque pas les post-it)");
    var widgetNote = new EyeChat.SmsMail.DayPostIt
    {
        PatientId = 2, Text = "Famille vue ensemble", Members = new() { new() { PatientId = 1, Name = "Léa ROUX" }, new() { PatientId = 2, Name = "Tom ROUX" }, new() { PatientId = 3, Name = "Zoé ROUX" } },
        Lines = new() { new() { PatientId = 1, Name = "Léa ROUX", Cotation = "CS", Delay = "1", Comment = "revoir" }, new() { PatientId = 2, Name = "Tom ROUX", Cotation = "OR V3F", Delay = "6-1", Fixed = true, Ordo = "LUN" }, new() { PatientId = 3, Name = "Zoé ROUX" } },
    };
    var widget = EyeChat.SmsMail.DayPostItWidget.Build(widgetNote);
    Check(widget.Title == "📝 Tom ROUX · famille de 3" && widget.Lines.Count == 2 && widget.Lines[0] == "Tom ROUX OR V3F 6-1ok LUN" && widget.Lines[1] == "Léa ROUX CS 1"
        && EyeChat.SmsMail.DayPostItWidget.Build(null) is { HasNote: false, Lines.Count: 0 }
        && EyeChat.SmsMail.DayPostItWidget.Build(new EyeChat.SmsMail.DayPostIt { PatientId = 9, Text = "à voir\nsuite" }).Lines.Single() == "à voir",
        "Widget du post-it : patient du dossier d'abord, lignes courtes sans commentaire, aucun dossier");
    var t0 = DateTime.Today;
    var picked = ChatServeur.SmsMail.DayPostItService.Next(new[]
    {
        new Client.SmsMail.Models.RdvInfo { Id = 1, HeureRDV = t0.AddDays(30).AddHours(9), DatePriseRDV = t0.AddHours(10) },
        new Client.SmsMail.Models.RdvInfo { Id = 1, HeureRDV = t0.AddDays(30).AddHours(10), DatePriseRDV = t0.AddHours(10) },
        new Client.SmsMail.Models.RdvInfo { Id = 1, HeureRDV = t0.AddDays(10).AddHours(9), DatePriseRDV = t0.AddDays(-40) },
        new Client.SmsMail.Models.RdvInfo { Id = 1, HeureRDV = t0.AddDays(60), DatePriseRDV = t0 }, new Client.SmsMail.Models.RdvInfo { Id = 1, HeureRDV = t0.AddDays(90), DatePriseRDV = t0 },
        new Client.SmsMail.Models.RdvInfo { Id = 2, HeureRDV = t0.AddHours(15), DatePriseRDV = t0 }, new Client.SmsMail.Models.RdvInfo { Id = 3, HeureRDV = t0.AddDays(5), DatePriseRDV = t0 },
    }, new[] { 1, 2 }, t0);
    Check(picked.Count == 3 && picked.All(p => p.PatientId == 1) && !picked[0].FixedToday && picked[1] is { FixedToday: true } && picked[1].Start.Hour == 9 && picked[2].Start == t0.AddDays(60),
        "Post-it : 3 prochains RDV, un par jour, « fixé aujourd'hui » d'après la date de prise ; RDV du jour et autres patients exclus");
    Check(EyeChat.SmsMail.DayPostItLine.ExpectedAppointments("6-1") == 2 && EyeChat.SmsMail.DayPostItLine.ExpectedAppointments("1,5") == 1
        && EyeChat.SmsMail.DayPostItLine.ExpectedAppointments("6-1ok") == 2, "Nombre de RDV attendus d'après le délai");
    await secretariat.InvokeAsync("DayPostItSaveLine", new EyeChat.SmsMail.DayPostItLine { PatientId = 601, Cotation = "CS", Delay = "1,5", Comment = "revoir FO" }, new List<int>());
    Check((await secretariat.InvokeAsync<EyeChat.SmsMail.DayPostIt>("DayPostItGet", 601)).Lines.Single(l => l.PatientId == 601).Display() == "Ana BRUN CS 1,5\nrevoir FO",
        "Commentaire du patient sur une deuxième ligne");
    var todayPatients = await secretariat.InvokeAsync<List<EyeChat.SmsMail.DayPostItMember>>("DayPostItTodayPatients");
    Check(todayPatients.Any(p => p.PatientId == 4242 && !p.HasPostIt), "+ personne : patients du jour");
    // Le patient 4242 a déjà son post-it (consultation ouverte, ligne saisie) : il est quand même regroupé, avec sa note.
    await oldPc.InvokeAsync("DayPostItSaveLine", new EyeChat.SmsMail.DayPostItLine { PatientId = 4242, Cotation = "CS" }, new List<int>());
    await oldPc.InvokeAsync<EyeChat.SmsMail.DayPostItSaveResult>("DayPostItSave", 4242, "IME Les Tilleuls", "#FFF8B0", new List<int>(),
        (await oldPc.InvokeAsync<EyeChat.SmsMail.DayPostIt>("DayPostItGet", 4242)).Revision);
    Check((await secretariat.InvokeAsync<List<EyeChat.SmsMail.DayPostItMember>>("DayPostItTodayPatients")).Single(p => p.PatientId == 4242).HasPostIt,
        "+ personne : un patient qui a déjà son post-it est proposé (marqué)");
    await secretariat.InvokeAsync("DayPostItAddPerson", 601, 4242);
    Check((await secretariat.InvokeAsync<EyeChat.SmsMail.DayPostIt>("DayPostItGet", 4242)).Members.Select(m => m.PatientId).OrderBy(x => x).SequenceEqual(new[] { 601, 602, 4242 }),
        "Personne ajoutée (IME) : partage le post-it de la famille");
    var grouped = await secretariat.InvokeAsync<EyeChat.SmsMail.DayPostIt>("DayPostItGet", 601);
    Check(grouped.Text.Contains("IME Les Tilleuls") && grouped.Lines.Any(l => l.PatientId == 4242 && l.Cotation == "CS"),
        "Regroupé : sa ligne et sa note suivent dans le post-it commun");
    await secretariat.InvokeAsync("DayPostItSaveLine", new EyeChat.SmsMail.DayPostItLine { PatientId = 602 }, new List<int>());
    await secretariat.InvokeAsync("DayPostItRemovePatient", 4242);
    var withoutIme = await secretariat.InvokeAsync<EyeChat.SmsMail.DayPostIt>("DayPostItGet", 601);
    Check(withoutIme.Members.All(m => m.PatientId != 4242) && withoutIme.Lines.All(l => l.PatientId != 4242) && withoutIme.Text.Contains("IME Les Tilleuls")
        && !(await secretariat.InvokeAsync<EyeChat.SmsMail.DayPostIt>("DayPostItGet", 4242)).UpdatedAt.HasValue,
        "Post-it d'un seul patient supprimé : la famille garde le sien");
    Check((await secretariat.InvokeAsync<EyeChat.SmsMail.DayPostIt>("DayPostItGet", 601)).Lines.All(l => l.PatientId != 602), "Ligne vidée : supprimée");

    // 15. Une fiche famille longue (Access lent) ne bloque pas les autres postes.
    FakeAgenda.Delay = TimeSpan.FromSeconds(3);
    ChatServeur.SmsMail.FutureAgenda.Clear();
    var slowCard = secretariat.InvokeAsync<Client.SmsMail.Services.FamilyCard>("FamilyCardGet", 601);
    await Task.Delay(200);
    var started = DateTime.UtcNow;
    await oldPc.InvokeAsync<List<EyeChat.SmsMail.DayPostItMember>>("DayPostItTodayPatients");
    await oldPc.InvokeAsync<int>("GetIdleRoomTimeoutSeconds");
    await oldPc.InvokeAsync("SendMessage", "Accueil", "Accueil", "A Tous", "pendant la fiche", "", DateTime.Now);
    Check(DateTime.UtcNow - started < TimeSpan.FromSeconds(2), "Lecture longue de l'agenda : les autres postes ne sont pas bloqués");
    Check((await slowCard).Members.Count == 2, "La fiche longue aboutit");
    FakeAgenda.Delay = TimeSpan.Zero;

    // Clic droit « Retirer de la famille » sur la fiche : effet immédiat ; « Regrouper » (poste ou page Familles) annule.
    Check(await secretariat.InvokeAsync<int>("FamilyCardRemoveFromFamily", 602) == 1
        && (await secretariat.InvokeAsync<Client.SmsMail.Services.FamilyCard>("FamilyCardGet", 601)).Members.Select(m => m.PatientId).SequenceEqual(new[] { 601 })
        && (await secretariat.InvokeAsync<Client.SmsMail.Services.FamilyCard>("FamilyCardGet", 602)).Members.Select(m => m.PatientId).SequenceEqual(new[] { 602 })
        && await secretariat.InvokeAsync<int>("FamilyCardRemoveFromFamily", 602) == 0,
        "Fiche famille : personne retirée de la famille (plus sur la fiche des autres, ni eux sur la sienne)");
    await secretariat.InvokeAsync<int>("SmsMailFamilyAnswer", new List<int> { 601, 602 }, true, "test");
    Check((await secretariat.InvokeAsync<Client.SmsMail.Services.FamilyCard>("FamilyCardGet", 601)).Members.Count == 2, "Regroupés à nouveau : la fiche les réunit");

    // Clic droit « Décédé(e) » : plus dans la famille des autres ; annulable.
    Check(await secretariat.InvokeAsync<bool>("FamilyCardSetDeceased", 602, true)
        && (await secretariat.InvokeAsync<Client.SmsMail.Services.FamilyCard>("FamilyCardGet", 601)).Members.Select(m => m.PatientId).SequenceEqual(new[] { 601 })
        && familyStore.DeceasedList().Single().PatientId == 602, "Décédé : plus sur la fiche de sa famille, listé pour la page Familles");
    Check(await familyStore.SetDeceasedAsync(602, false, "test")
        && (await secretariat.InvokeAsync<Client.SmsMail.Services.FamilyCard>("FamilyCardGet", 601)).Members.Count == 2, "Décès annulé : revient dans sa famille");
    Check(await secretariat.InvokeAsync<string>("PatientIdentity", 601) is { Length: > 0 } ident && ident.Contains("BRUN"), "Nom du dossier ouvert pour la déclaration d'un patient");

    // Invitations calendrier gardées : RDV déplacé, heure changée ou nouveau RDV → proposées à la mise à jour (rien n'est envoyé).
    ChatServeur.SmsMail.SentInvite Invite(string contact, DateTime start) => new($"fiche-famille-601-{start:yyyyMMdd}", "601", 602, contact, start, start.AddMinutes(30),
        new List<int> { 601, 602 }, "Ana BRUN", "RDV Ana BRUN — Cabinet", 1, DateTime.UtcNow);
    var d3 = DateTime.Today.AddDays(3).AddHours(10); var d10 = DateTime.Today.AddDays(10).AddHours(14.5);
    await inviteStore.SaveSentAsync(new[] { Invite("ana@example.fr", d3), Invite("ana@example.fr", d10.AddMinutes(30)), Invite("ana@example.fr", DateTime.Today.AddDays(20).AddHours(9)) },
        Array.Empty<string>(), "ana@example.fr");
    await inviteStore.SaveSentAsync(new[] { Invite("eli@example.fr", d3), Invite("eli@example.fr", d10) }, Array.Empty<string>(), "eli@example.fr");
    var toUpdate = await secretariat.InvokeAsync<List<Client.SmsMail.Services.CalendarInviteUpdate>>("CalendarInviteUpdates");
    Check(toUpdate.Count == 1 && toUpdate[0].Contact == "ana@example.fr" && toUpdate[0].PatientId == 602
        && toUpdate[0].Reason.Contains("déplacé ou annulé") && toUpdate[0].Reason.Contains("heure changée") && toUpdate[0].Reason.Contains("15:00 → 14:30"),
        "Invitations à mettre à jour : jour sans RDV et heure changée ; invitation toujours juste : rien");
    // Même jour pour deux personnes, une seule annule : le jour reste, l'invitation est proposée à la correction.
    await inviteStore.SaveSentAsync(new[] { Invite("duo@example.fr", d3) with { DayPeople = new List<int> { 601, 602 } } }, Array.Empty<string>(), "duo@example.fr");
    var duo = (await secretariat.InvokeAsync<List<Client.SmsMail.Services.CalendarInviteUpdate>>("CalendarInviteUpdates")).SingleOrDefault(u => u.Contact == "duo@example.fr");
    Check(duo != null && duo.Reason.Contains("plus de RDV pour 1 personne") && !duo.Reason.Contains("déplacé ou annulé"),
        "Une personne sur deux annule le même jour : correction proposée, le jour n'est pas annulé");
    await inviteStore.IgnoreAsync("601", "duo@example.fr", DateTime.Today);
    var nextSend = inviteStore.Active(DateTime.Today, "601", "ANA@example.fr");
    Check(nextSend.Count == 3, "Invitations envoyées retrouvées par famille et adresse (sans tenir compte des majuscules)");
    Check(await secretariat.InvokeAsync<int>("CalendarInviteIgnore", "601", "ana@example.fr") == 3
        && (await secretariat.InvokeAsync<List<Client.SmsMail.Services.CalendarInviteUpdate>>("CalendarInviteUpdates")).Count == 0,
        "« Ne plus proposer » : plus dans la liste");

    // 16. Télémétrie anonyme : événements des postes nettoyés, erreurs du hub notées.
    await secretariat.InvokeAsync("ReportTelemetry", "0.1.42.0", new List<EyeChat.Telemetry.TelemetryEvent>
    {
        new() { Kind = "decision", Name = "postit.ouverture", Detail = "date des onglets introuvable → post-it ouvert" },
        new() { Kind = "timing", Name = "fiche.creation", DurationMs = 850 },
        new() { Kind = "error", Name = "poste.CLI14", Detail = "Erreur pour ana@example.fr au 06 12 34 56 78, patient 601234" },
        new() { Kind = "inconnu", Name = "ignoré" },
    });
    try { await secretariat.InvokeAsync("DayPostItGet", 0); } catch (HubException) { }
    await Task.Delay(500);
    var summary = telemetry.Summary(1);
    var leaked = string.Join("|", summary.Select(s => s.Detail));
    Check(summary.Any(s => s.Name == "postit.ouverture" && s.Kind == "decision") && summary.Any(s => s.Name == "fiche.creation" && s.MedianMs == 850)
        && summary.All(s => s.Name != "ignoré"), "Télémétrie : événements du poste enregistrés, type inconnu ignoré");
    Check(!leaked.Contains("ana@example.fr") && !leaked.Contains("06 12 34 56 78") && !leaked.Contains("601234") && leaked.Contains("[mail]"),
        "Télémétrie : ni mail, ni téléphone, ni numéro de patient");
    Check(summary.Any(s => s.Kind == "error" && s.Name == "hub.DayPostItGet" && s.Detail.Contains("Patient inconnu")), "Télémétrie : erreur d'un appel au serveur notée");
    Check(telemetry.Sources(1).Any(s => s.Version == "0.1.42.0") && !telemetry.ExportCsv(1).Contains("PC-"), "Télémétrie : poste et version ; export sans nom de poste");
    // Actions réussies / en échec : regroupées par le poste (Count) et comptées par le serveur pour chaque appel.
    await secretariat.InvokeAsync("ReportTelemetry", "0.1.42.0", new List<EyeChat.Telemetry.TelemetryEvent>
    {
        new() { Kind = "action", Name = "fiche.impression", Detail = "ok", Count = 3, DurationMs = 40 },
        new() { Kind = "action", Name = "fiche.impression", Detail = "erreur", Count = 1 },
    });
    await telemetry.FlushActionsAsync();
    var actions = telemetry.Actions(1);
    var print = actions.FirstOrDefault(a => a.Name == "fiche.impression");
    Check(print != null && print.Ok == 3 && print.Failed == 1, "Actions : réussies et en échec comptées (lot du poste)");
    var hubGet = actions.FirstOrDefault(a => a.Name == "hub.DayPostItGet");
    Check(hubGet != null && hubGet.Failed >= 1 && hubGet.FailedPostes.Length > 0, "Actions : appel au serveur en échec compté, avec le poste");
    Check(actions.Any(a => a.Name == "hub.RegisterUser" && a.Ok > 0), "Actions : appels réussis comptés");
    Check(telemetry.Summary(1).All(s => s.Kind != "action") && telemetry.ExportCsv(1).Contains("\"fiche.impression\";\"erreur\";1"), "Actions : hors du résumé, dans l'export");

    // 14. Secrétariat par poste : le poste « Sec 2 » est coché ; BM s'y connecte (AG absente) et reçoit les messages du Secrétariat.
    var ag = await Connect(); var bm = await Connect(); var doc = await Connect();
    await ag.InvokeAsync("RegisterUser", "AG", "", "Accueil", "Blue", "PC-SEC1");
    await ag.InvokeAsync("ReportWorkstation", "Sec 1");
    await bm.InvokeAsync("RegisterUser", "BM", "", "Accueil", "Blue", "PC-SEC2");
    await bm.InvokeAsync("ReportWorkstation", "Sec 2");
    await doc.InvokeAsync("RegisterUser", "Docteur2", "", "Salle 1", "Blue", "PC-DOC");
    ChatServeur.Deployment.SecretariatPostes.Load("""{ "Workstations": [ { "Name": "Sec 2", "Secretariat": true }, { "Name": "Sec 1", "Secretariat": false } ] }""");
    await ChatServeur.ChatHub.ReapplySecretariatAsync(app.Services.GetRequiredService<Microsoft.AspNetCore.SignalR.IHubContext<ChatServeur.ChatHub>>().Groups);
    var onBm = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var onAg = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    bm.On<int, string, string, string, string, string, DateTime>("ReceiveMessage", (_, _, _, to, content, _, _) => { if (content == "Patient à encaisser") onBm.TrySetResult(to); });
    ag.On<int, string, string, string, string, string, DateTime>("ReceiveMessage", (_, _, _, _, content, _, _) => { if (content == "Patient à encaisser") onAg.TrySetResult(content); });
    await doc.InvokeAsync("SendMessage", "Docteur2", "Salle 1", "Secrétariat", "Patient à encaisser", "", DateTime.Now);
    Check(await onBm.Task.WaitAsync(timeout) == "Secrétariat", "Secrétariat par poste : reçu sur le poste coché, quel que soit le compte");
    await Task.Delay(300);
    Check(!onAg.Task.IsCompleted, "Poste non coché : pas de message du Secrétariat");
    // Par nom Windows aussi (poste d'une ancienne version qui n'annonce pas son nom de configuration).
    ChatServeur.Deployment.SecretariatPostes.Load("""{ "Workstations": [ { "Name": "PC-SEC1", "Secretariat": true } ] }""");
    await ChatServeur.ChatHub.ReapplySecretariatAsync(app.Services.GetRequiredService<Microsoft.AspNetCore.SignalR.IHubContext<ChatServeur.ChatHub>>().Groups);
    var onAg2 = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    ag.On<int, string, string, string, string, string, DateTime>("ReceiveMessage", (_, _, _, _, content, _, _) => { if (content == "Second patient") onAg2.TrySetResult(content); });
    await doc.InvokeAsync("SendMessage", "Docteur2", "Salle 1", "Secrétariat", "Second patient", "", DateTime.Now);
    Check(await onAg2.Task.WaitAsync(timeout) == "Second patient", "Poste reconnu par son nom Windows");
    // Post-it du jour réglé par poste sur le serveur : envoyé à la connexion et à chaque changement.
    ChatServeur.Deployment.SecretariatPostes.Load("""{ "Workstations": [ { "Name": "Sec 2", "DayPostIt": "read", "HotKeys": "off" }, { "Name": "PC-DOC", "DayPostIt": "edit" } ] }""");
    var bmPolicy = await bm.InvokeAsync<EyeChat.SmsMail.WorkstationPolicy>("ReportWorkstation", "Sec 2");
    Check(bmPolicy.DayPostIt == "read" && bmPolicy.HotKeys == "off", "Poste : post-it en lecture seule, raccourcis désactivés");
    var pushed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    doc.On<EyeChat.SmsMail.WorkstationPolicy>("WorkstationPolicyChanged", p => pushed.TrySetResult(p.DayPostIt));
    await ChatServeur.ChatHub.PushPoliciesAsync(app.Services.GetRequiredService<Microsoft.AspNetCore.SignalR.IHubContext<ChatServeur.ChatHub>>().Clients);
    Check(await pushed.Task.WaitAsync(timeout) == "edit", "Changement envoyé au poste connecté (reconnu par son nom Windows)");
    Check((await ag.InvokeAsync<EyeChat.SmsMail.WorkstationPolicy>("ReportWorkstation", "Sec 1")).DayPostIt == "", "Poste sans réglage : réglé sur le poste");
    ChatServeur.Deployment.SecretariatPostes.Load(null);

    // 14 bis. Sans poste coché : « Secrétariat » coché dans Configuration pour un compte déjà connecté → il reçoit tout de suite ;
    // décoché → il ne reçoit plus ; l'auteur voit son message une seule fois.
    ChatServeur.ChatHub.ApplyImportedUsers(new[] { new ChatServeur.KnownUser { Username = "AG", DisplayName = "AG" } }, new[] { "AG" });
    var agGot = new List<string>(); var docGot = new List<string>();
    ag.On<int, string, string, string, string, string, DateTime>("ReceiveMessage", (_, _, _, _, content, _, _) => { lock (agGot) agGot.Add(content); });
    doc.On<int, string, string, string, string, string, DateTime>("ReceiveMessage", (_, _, _, _, content, _, _) => { lock (docGot) docGot.Add(content); });
    await doc.InvokeAsync("SendMessage", "Docteur2", "Salle 1", "Secrétariat", "Coché à chaud", "", DateTime.Now);
    await Task.Delay(400);
    Check(agGot.Count(c => c == "Coché à chaud") == 1, "Secrétariat coché pour un compte connecté : reçu sans reconnexion");
    Check(docGot.Count(c => c == "Coché à chaud") == 1, "Auteur : son message une seule fois");
    ChatServeur.ChatHub.ApplyImportedUsers(new[] { new ChatServeur.KnownUser { Username = "AG", DisplayName = "AG" } }, Array.Empty<string>());
    await doc.InvokeAsync("SendMessage", "Docteur2", "Salle 1", "Secrétariat", "Décoché", "", DateTime.Now);
    await Task.Delay(400);
    Check(!agGot.Contains("Décoché") && docGot.Count(c => c == "Décoché") == 1, "Secrétariat décoché : plus reçu");
    // Configuration (colonne « Secrétariat » = oui) différente du groupe du serveur : signalée, puis appliquée d'un clic.
    using (var cfgScope = app.Services.CreateScope())
    {
        var cfgDb = cfgScope.ServiceProvider.GetRequiredService<ChatServeur.ChatDbContext>();
        var cfg = await cfgDb.ServerConfigs.SingleOrDefaultAsync();
        if (cfg == null) { cfg = new ChatServeur.ServerConfig(); cfgDb.ServerConfigs.Add(cfg); }
        var oldJson = cfg.DeploymentConfigurationJson;
        cfg.DeploymentConfigurationJson = """{ "FormatVersion": 1, "Users": [ { "Username": "AG", "IsSecretariat": true } ] }""";
        await cfgDb.SaveChangesAsync();
        var editor = new ChatServeur.Deployment.DeploymentEditor(cfgDb);
        // Comme Program.cs du serveur : la configuration enregistrée met à jour les listes du hub.
        Action<IReadOnlyList<ChatServeur.KnownUser>, IReadOnlyCollection<string>> onSynced = (users, sec) => ChatServeur.ChatHub.ApplyImportedUsers(users, sec);
        ChatServeur.Deployment.KnownUsersSync.Synced += onSynced;
        var diff = await editor.SecretariatDifferencesAsync();
        Check(diff.Count == 1 && diff[0].User == "AG" && diff[0].InConfig, "Configuration : « oui » absent du groupe du serveur signalé");
        Check(await editor.ApplySecretariatAsync() == 1 && (await editor.SecretariatDifferencesAsync()).Count == 0, "Configuration : colonne Secrétariat appliquée au serveur");
        await doc.InvokeAsync("SendMessage", "Docteur2", "Salle 1", "Secrétariat", "Après application", "", DateTime.Now);
        await Task.Delay(400);
        Check(agGot.Contains("Après application"), "Après application : le compte connecté reçoit sans reconnexion");
        ChatServeur.Deployment.KnownUsersSync.Synced -= onSynced;
        cfg.DeploymentConfigurationJson = oldJson;
        await cfgDb.SaveChangesAsync();
    }

    // 14 ter. Chaque poste annonce sa configuration à la connexion : la liste des postes se complète, puis se met à jour,
    // sans toucher aux réglages décidés sur le serveur.
    async Task<System.Text.Json.Nodes.JsonObject?> PosteInConfig(string name)
    {
        using var s2 = app.Services.CreateScope();
        var json = (await s2.ServiceProvider.GetRequiredService<ChatServeur.ChatDbContext>().ServerConfigs.AsNoTracking().SingleAsync()).DeploymentConfigurationJson;
        var root = System.Text.Json.Nodes.JsonNode.Parse(json ?? "{}") as System.Text.Json.Nodes.JsonObject;
        return (root?["Workstations"] as System.Text.Json.Nodes.JsonArray)?.OfType<System.Text.Json.Nodes.JsonObject>()
            .FirstOrDefault(w => (string?)w["Name"] == name);
    }
    var rep = new EyeChat.SmsMail.WorkstationReport { WorkstationName = "", MachineName = "PC-ORTHO3" };
    rep.Exams["ShiftF9Exam"] = "exam-oct";
    await doc.InvokeAsync("ReportWorkstationSetup", rep);
    var added = await PosteInConfig("PC-ORTHO3");
    Check(added != null && (string?)added["ShiftF9Exam"] == "exam-oct" && (bool?)added["Secretariat"] == false, "Poste inconnu : ajouté à la configuration avec ses raccourcis");
    using (var s3 = app.Services.CreateScope())
        await new ChatServeur.Deployment.DeploymentEditor(s3.ServiceProvider.GetRequiredService<ChatServeur.ChatDbContext>())
            .SaveWorkstationAsync("PC-ORTHO3", new ChatServeur.Deployment.DeploymentWorkstationEdit { Name = "PC-ORTHO3", Secretariat = true, DayPostIt = "read",
                Exams = new() { ["ShiftF9Exam"] = "exam-oct" } });
    rep.Exams["ShiftF9Exam"] = "exam-cv";
    await doc.InvokeAsync("ReportWorkstationSetup", rep);
    var updated = await PosteInConfig("PC-ORTHO3");
    Check(updated != null && (string?)updated["ShiftF9Exam"] == "exam-cv" && (bool?)updated["Secretariat"] == true && (string?)updated["DayPostIt"] == "read",
        "Poste connu : raccourcis mis à jour, Secrétariat et post-it du serveur gardés");
    rep.Exams.Clear();
    await doc.InvokeAsync("ReportWorkstationSetup", rep);
    Check((string?)(await PosteInConfig("PC-ORTHO3"))?["ShiftF9Exam"] == "exam-cv", "Raccourcis vides envoyés : ceux de la liste gardés");
    await doc.InvokeAsync("ReportWorkstationSetup", new EyeChat.SmsMail.WorkstationReport { WorkstationName = "Ortho 3", MachineName = "PC-ORTHO3" });
    Check(await PosteInConfig("Ortho 3") == null, "Même poste sous son nom de configuration : pas de doublon");
    ChatServeur.Deployment.SecretariatPostes.Load(null);

    foreach (var c in connections)
        await c.DisposeAsync();
    await app.StopAsync();
}
finally
{
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    try { Directory.Delete(folder, recursive: true); } catch { }
}
Console.WriteLine($"{checks} hub checks passed; local loopback server, synthetic data only.");

// Service de réponse simulé : mêmes adresses et même clé que le Worker Cloudflare (relay/worker.js).
sealed class FakeRelay : HttpMessageHandler
{
    public const string Key = "cle-du-service-de-reponse-0123456789";
    public List<string> LinkBodies { get; } = new();
    public string? FailWith { get; set; }
    private readonly List<(long Id, string Token, string Choice, long At)> _responses = new();
    public void Answer(string token, string choice) => _responses.Add((_responses.Count + 1, token, choice, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Headers.Authorization?.Parameter != Key) return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        var path = request.RequestUri!.AbsolutePath;
        if (FailWith != null)
            return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new { error = FailWith })) };
        if (path == "/api/links" && request.Method == HttpMethod.Post)
        {
            LinkBodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return Json("{\"created\":1}");
        }
        if (path == "/api/responses")
        {
            var after = long.Parse(System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["after"] ?? "0");
            var list = _responses.Where(r => r.Id > after).Select(r => new { id = r.Id, token = r.Token, choice = r.Choice, answeredAt = r.At });
            return Json(System.Text.Json.JsonSerializer.Serialize(new { responses = list }));
        }
        if (path == "/api/ping") return Json("{\"ok\":true}");
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
}

sealed class FakeMailer : ChatServeur.Replies.IReplyMailer
{
    public List<(string To, string Subject, string Html)> Sent { get; } = new();
    public bool Fail { get; set; }
    public Task SendAsync(ChatServeur.Replies.ReplyConfiguration config, string to, string subject, string htmlBody, CancellationToken ct)
    {
        if (Fail) throw new System.Net.Mail.SmtpException("serveur mail indisponible");
        Sent.Add((to, subject, htmlBody));
        return Task.CompletedTask;
    }
}

sealed class FakeConsultations : ChatServeur.Fundus.IConsultationDateSource
{
    public DateTime? Find(int consultation, int patient)
        => consultation == 9001 && patient == 601 ? DateTime.Today : consultation == 666 ? throw new InvalidOperationException("Access indisponible") : null;
}

sealed class FakeAgenda : ChatServeur.SmsMail.ISmsMailAgenda
{
    /// <summary>Simule un Access lent pour les lectures sur plusieurs jours.</summary>
    public static TimeSpan Delay = TimeSpan.Zero;
    private static Client.SmsMail.Models.RdvInfo Row(DateTime day) => new()
    {
        Id = 4242, Nom = "AGENDA", Prenom = "Serveur", DateRDV = day, HeureRDV = day.AddHours(9.5), Tel1 = "0612345678"
    };
    public Task<List<Client.SmsMail.Models.RdvInfo>> DayAsync(DateTime day) => Task.FromResult(new List<Client.SmsMail.Models.RdvInfo> { Row(day) });
    public async Task<List<Client.SmsMail.Models.RdvInfo>> RangeAsync(DateTime from, DateTime to)
    {
        if (Delay > TimeSpan.Zero) await Task.Delay(Delay);
        return AllRows(from).Where(r => r.HeureRDV.Date <= to.Date).ToList();
    }
    private static List<Client.SmsMail.Models.RdvInfo> AllRows(DateTime from) => new()
    {
        Row(from.AddDays(2)),
        new() { Id = 602, Nom = "BRUN", Prenom = "Eli", DateRDV = DateTime.Today.AddDays(10), HeureRDV = DateTime.Today.AddDays(10).AddHours(14.5) },
        new() { Id = 601, Nom = "BRUN", Prenom = "Ana", DateRDV = DateTime.Today.AddDays(3), HeureRDV = DateTime.Today.AddDays(3).AddHours(10), Email = "ana@example.fr", Remarque = "Remarque privée" },
        new() { Id = 601, Nom = "BRUN", Prenom = "Ana", DateRDV = DateTime.Today.AddDays(-5), HeureRDV = DateTime.Today.AddDays(-5).AddHours(10) },
        // Rendez-vous lointain (plus d'un an) : doit être vu par « RDV fixés ? » s'il est dans la période demandée.
        // Rendez-vous d'aujourd'hui (plus tard dans la journée) : pas sur la fiche des prochains RDV.
        new() { Id = 601, Nom = "BRUN", Prenom = "Ana", DateRDV = DateTime.Today, HeureRDV = DateTime.Today.AddHours(23).AddMinutes(30) },
        new() { Id = 888, Nom = "LOIN", Prenom = "Max", DateRDV = DateTime.Today.AddDays(700), HeureRDV = DateTime.Today.AddDays(700).AddHours(9) },
    };
    public Task<List<Client.SmsMail.Services.AgendaVisit>> HistoryAsync(DateTime today) => Task.FromResult(new List<Client.SmsMail.Services.AgendaVisit>
        { new() { PatientId = 4242, Date = today.AddYears(-1), RdvTime = today.AddYears(-1).AddHours(9), ArrivalTime = today.AddYears(-1).AddHours(8.9) } });
    public Task<Client.SmsMail.Models.SmsMailPostIts> PostItsAsync(DateTime from, DateTime to) => Task.FromResult(new Client.SmsMail.Models.SmsMailPostIts
    {
        PostIts = new() { new() { PatientCode = 4242, Date = from, Text = "avec sa fille", Nom = "AGENDA", Prenom = "Serveur" } },
        Names = new() { new() { Nom = "AGENDA", Prenom = "Serveur" } }
    });
}

sealed class FakeResumeConsultations : ChatServeur.Resumes.IResumeConsultationSource
{
    public IReadOnlyList<EyeChat.Fundus.FoConsultation> Read(int patient, CancellationToken ct) =>
        new[]
        {
            new EyeChat.Fundus.FoConsultation("k1", new DateTime(2025, 4, 3), "", "Pachymétrie :\nOD = 540 µm (TO Brute = 15) -> 15\nOG = 545 µm"),
            new EyeChat.Fundus.FoConsultation("k2", new DateTime(2025, 6, 9),
                "TONUS MESURE PAR AIR\nAVEC  TRAITEMENT   TOD - TOG  :     18          17\nMet TRUSOPT\n\nTRUSOPT\nUne goutte le matin\n\nA RENOUVELER   QSP  6   MOIS\n"
                + "FOD : Papille normale\n      Macula avec OMC fictif\n      Champ rétinien normal\nFOG : Papille normale\n      Macula normale\n\nLAF OD : CRISTALLIN clair\nOCT\nMDT\n=> SURVEILLER OMC OD\n=> REVOIR DS 1 AN"),
            new EyeChat.Fundus.FoConsultation("k3", new DateTime(2025, 9, 1), "Bio ODG = ras\nOCT\nFOD : Papille normale Macula normale"),
            new EyeChat.Fundus.FoConsultation("k4", new DateTime(2025, 11, 4), "OCT", PrescriptionText: "XALATAN\nUne goutte le soir. 1 Flacon\nQSP 3 MOIS", Tod: "19", Tog: "20"),
        };
}

sealed class FakeOllama : HttpMessageHandler
{
    public int Requests;
    public string LastBody = "";
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests++;
        LastBody = await request.Content!.ReadAsStringAsync(cancellationToken);
        if (LastBody.Contains("\"think\":false"))
            return new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":\"think value not supported\"}") };
        return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("{\"done\":true,\"message\":{\"role\":\"assistant\",\"content\":\"{\\\"garder\\\":[2,5]}\"}}")
        };
    }
}
