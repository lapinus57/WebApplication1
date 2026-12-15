using ChatServeur.Startup;
using Microsoft.EntityFrameworkCore;
using ChatServeur;
using ChatServeur.Fundus;
using ChatServeur.Registry;
using ChatServeur.EyeMail;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.DataProtection;

try
{
var webRoot = WebRootLocator.Find(AppContext.BaseDirectory);
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
    // Sans wwwroot, les pages d'administration s'affichent sans mise en forme (voir WebRootLocator).
    WebRootPath = webRoot
});

var administrationUsername = builder.Configuration["Administration:Username"];
var administrationPassword = builder.Configuration["Administration:Password"];
var certificatePath = builder.Configuration["Administration:HttpsCertificatePath"];
var certificatePassword = builder.Configuration["Administration:HttpsCertificatePassword"];
var useDevelopmentHttp = builder.Environment.IsDevelopment() &&
    string.IsNullOrWhiteSpace(certificatePath);
if (string.IsNullOrWhiteSpace(administrationUsername) ||
    string.IsNullOrWhiteSpace(administrationPassword) ||
    administrationPassword.Length < 12 ||
    string.Equals(administrationPassword, "change-me", StringComparison.OrdinalIgnoreCase))
{
    throw new StartupConfigurationException(
        "Configurez Administration:Username et un mot de passe Administration:Password d’au moins 12 caractères avant de démarrer le serveur.");
}
if (string.IsNullOrWhiteSpace(certificatePath) && !useDevelopmentHttp)
    throw new StartupConfigurationException("Configurez Administration:HttpsCertificatePath avec un certificat HTTPS PFX valide.");

if (!useDevelopmentHttp)
{
    certificatePath = Path.IsPathRooted(certificatePath!)
        ? certificatePath
        : Path.Combine(AppContext.BaseDirectory, certificatePath!);
    if (!File.Exists(certificatePath))
        throw new StartupConfigurationException($"Le certificat HTTPS d’administration est introuvable : {certificatePath}");
}

using var administrationCertificate = useDevelopmentHttp ? null
    : AdministrationCertificate.Load(certificatePath!, certificatePassword);

builder.WebHost.ConfigureKestrel(options =>
{
    options.ListenAnyIP(5000);
    if (!useDevelopmentHttp)
        options.ListenAnyIP(5443, listenOptions => listenOptions.UseHttps(administrationCertificate!));
});

if (OperatingSystem.IsWindows() && Environment.UserInteractive && !WindowsServiceHelpers.IsWindowsService())
{
    builder.Services.AddHostedService<TrayIconHostedService>();
}

if (OperatingSystem.IsWindows())
{
    builder.Host.UseWindowsService(options =>
    {
        options.ServiceName = "ChatServeur";
    });
}

var dbFolder = Path.Combine(AppContext.BaseDirectory, "data");
Directory.CreateDirectory(dbFolder);
var dbPath = Path.Combine(dbFolder, "chat.db");

// Default Timeout : attend jusqu'à 30 s qu'une autre écriture se termine au lieu d'échouer
// immédiatement avec « database is locked ».
builder.Services.AddDbContext<ChatDbContext>(options =>
    options.UseSqlite(new SqliteConnectionStringBuilder { DataSource = dbPath, DefaultTimeout = 30 }.ToString()));

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/Login";
        options.AccessDeniedPath = "/Login";
        options.Cookie.Name = "EyeChat.Admin";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.SecurePolicy = useDevelopmentHttp
            ? CookieSecurePolicy.SameAsRequest
            : CookieSecurePolicy.Always;
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.SlidingExpiration = true;
    });
builder.Services.AddAuthorization();
builder.Services.AddRazorPages(options =>
{
    options.Conventions.AuthorizeFolder("/");
    options.Conventions.AllowAnonymousToPage("/Login");
});
builder.Services.AddSignalR(o =>
{
    o.MaximumReceiveMessageSize = 2 * 1024 * 1024;
    o.AddFilter<ChatHubStateFilter>();
});
var stationAccess = StationAccess.FromConfiguration(builder.Configuration);
builder.Services.AddSingleton(stationAccess);
builder.Services.AddHostedService<ReminderService>();
builder.Services.AddHostedService<DatabaseBackupService>();
// Clés de chiffrement gardées dans data\cles (protégées par Windows) : le mot de passe Access saisi
// dans l'administration et les sessions de connexion restent valables après un redémarrage.
var dataProtection = builder.Services.AddDataProtection()
    .SetApplicationName("EyeChat.Serveur")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(AppContext.BaseDirectory, "data", "cles")));
if (OperatingSystem.IsWindows())
    dataProtection.ProtectKeysWithDpapi(protectToLocalMachine: true);
builder.Services.AddScoped<ServerAccessSettingsStore>();
builder.Services.AddScoped<FoAccessReader>();
builder.Services.AddScoped<IFoAccessReader>(p => p.GetRequiredService<FoAccessReader>());
builder.Services.AddScoped<IRegistryAccessReader>(p => p.GetRequiredService<FoAccessReader>());
builder.Services.AddScoped<ChatServeur.Fundus.IConsultationDateSource>(p => p.GetRequiredService<FoAccessReader>());
builder.Services.AddScoped<PatientRegistryStore>();
builder.Services.AddSingleton<PatientRegistryImport>();
builder.Services.AddScoped<FoStore>();

// Base EyeChat des patients (EyeMail) : fichier séparé data/eyemail.db.
var eyeMailPath = Path.Combine(dbFolder, "eyemail.db");
builder.Services.AddDbContext<EyeMailDbContext>(options =>
    options.UseSqlite(new SqliteConnectionStringBuilder { DataSource = eyeMailPath, DefaultTimeout = 30 }.ToString()));
builder.Services.AddScoped<EyeMailStore>();
builder.Services.AddScoped<IEyeMailSource, EyeMailAccessSource>();
builder.Services.AddSingleton<EyeMailImport>();
// Historique des SMS et mails, commun à tous les postes.
builder.Services.AddSingleton(new EyeChat.SmsMail.SmsMailHistoryStore(Path.Combine(dbFolder, "sms-mail-history.db")));
// Versions des postes et dossier des mises à jour (data\client-versions.json, data\client-update.json).
builder.Services.AddSingleton(new ChatServeur.ClientUpdate.ClientVersionRegistry(dbFolder));
// Rappels SMS et mail : réglages communs (data\sms-mail-settings.dat, chiffré), agenda lu et messages envoyés par le serveur.
builder.Services.AddSingleton(sp => new ChatServeur.SmsMail.SmsMailServerSettings(
    sp.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(), Path.Combine(dbFolder, "sms-mail-settings.dat")));
builder.Services.AddSingleton<ChatServeur.SmsMail.SmsMailDelivery>();
builder.Services.AddSingleton<ChatServeur.SmsMail.SmsCredits>();
builder.Services.AddScoped<ChatServeur.SmsMail.ISmsMailAgenda, ChatServeur.SmsMail.SmsMailAccessAgenda>();
builder.Services.AddSingleton(new ChatServeur.SmsMail.CalendarInviteStore(Path.Combine(dbFolder, "invitations-calendrier.db")));
builder.Services.AddScoped<ChatServeur.SmsMail.FamilyCardService>();
builder.Services.AddScoped<ChatServeur.Deployment.DeploymentConfigurationStore>();
// Diagnostic : télémétrie anonyme des postes et du serveur (data\telemetry.db, 30 jours) et vérifications (page Diagnostic).
var telemetryStore = new ChatServeur.Diagnostics.TelemetryStore(Path.Combine(dbFolder, "telemetry.db"));
builder.Services.AddSingleton(telemetryStore);
ChatServeur.Diagnostics.ServerTelemetry.Store = telemetryStore;
builder.Services.AddSingleton(new ChatServeur.Diagnostics.ServerFacts(DateTime.UtcNow, administrationCertificate?.NotAfter,
    OperatingSystem.IsWindows() && WindowsServiceHelpers.IsWindowsService(), stationAccess.RequiresStationKey, stationAccess.UsesLegacyApplicationPassword));
builder.Services.AddScoped<ChatServeur.Diagnostics.DiagnosticChecks>();
// Paquet des postes déposé dans le dossier des mises à jour : postes connectés prévenus (vérifié toutes les 5 minutes).
builder.Services.AddHostedService<ChatServeur.ClientUpdateWatcher>();
// Mise à jour du serveur depuis l'administration (page Postes) : service Windows « ChatServeur » ou application.
builder.Services.AddSingleton(new ChatServeur.ClientUpdate.ServerSelfUpdate(AppContext.BaseDirectory,
    OperatingSystem.IsWindows() && WindowsServiceHelpers.IsWindowsService(), "ChatServeur"));
builder.Services.AddScoped<ChatServeur.Deployment.DeploymentEditor>();
// Post-it de famille du jour (data\day-postits.db) : affiché sur les postes à l'ouverture d'un dossier StudioV.
builder.Services.AddSingleton(new ChatServeur.Families.DayPostItStore(Path.Combine(dbFolder, "day-postits.db"),
    builder.Configuration.GetValue("DayPostIt:KeepDays", ChatServeur.Families.DayPostItStore.DefaultKeepDays)));
builder.Services.AddScoped<ChatServeur.SmsMail.DayPostItService>();
builder.Services.AddSingleton(new ChatServeur.SmsMail.AgendaSnapshot(Path.Combine(dbFolder, "agenda-pre-lecture.db")));
builder.Services.AddSingleton<ChatServeur.SmsMail.AgendaSnapshotService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ChatServeur.SmsMail.AgendaSnapshotService>());
// Familles reconstituées (agenda, photo Vitale, exports des paiements, décisions manuelles) : data/families.db.
builder.Services.AddSingleton(new ChatServeur.Families.FamilyStore(Path.Combine(dbFolder, "families.db")));
// Post-it de StudioV (résumés) importés d'un fichier copie de tPostIT : data\resumes.db. La base de StudioV n'est jamais modifiée.
builder.Services.AddSingleton(new ChatServeur.Resumes.ResumeStore(Path.Combine(dbFolder, "resumes.db")));
// Résumé tenu par EyeChat (une entrée par date, modifiable), dans la même base resumes.db.
builder.Services.AddSingleton(p => new ChatServeur.Resumes.ResumeBook(p.GetRequiredService<ChatServeur.Resumes.ResumeStore>()));
builder.Services.AddScoped<ChatServeur.Resumes.IResumeConsultationSource, ChatServeur.Resumes.ResumeConsultations>();
builder.Services.AddSingleton(new ChatServeur.Ideas.IdeaStore(Path.Combine(dbFolder, "ideas.db")));
builder.Services.AddScoped<ChatServeur.Resumes.IResumeSource, ChatServeur.Resumes.AccessResumeSource>();
builder.Services.AddSingleton<ChatServeur.Families.FamilyRebuild>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ChatServeur.Families.FamilyRebuild>());
// Réponses des patients (lien « Confirmer / Annuler » des rappels, service externe Cloudflare Worker).
builder.Services.AddHttpClient("replies", c => c.Timeout = TimeSpan.FromSeconds(20));
builder.Services.AddSingleton<ChatServeur.Replies.IReplyMailer, ChatServeur.Replies.SmtpReplyMailer>();
builder.Services.AddScoped<ChatServeur.Replies.ReplySettingsStore>();
builder.Services.AddScoped<ChatServeur.Replies.ReplyLinkServiceFactory>();
builder.Services.AddHostedService<ChatServeur.Replies.ReplyPollingService>();

var app = builder.Build();
var logger = app.Logger;
if (webRoot == null)
    logger.LogError(WebRootLocator.MissingMessage(AppContext.BaseDirectory));
else if (!string.Equals(webRoot, Path.Combine(AppContext.BaseDirectory, WebRootLocator.FolderName), StringComparison.OrdinalIgnoreCase))
    logger.LogWarning("SER28: wwwroot absent à côté de Serveur.exe ; utilisation de celui du projet : {WebRoot}. Pour installer le serveur, utilisez le dossier « publish ».", webRoot);

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

//app.UseHttpsRedirection();
// Avatars importés (data\avatars) d'abord, puis fichiers de wwwroot (dont les anciens avatars).
var avatarFolder = AvatarStorage.Folder(AppContext.BaseDirectory);
Directory.CreateDirectory(avatarFolder);
try
{
    var imported = AvatarStorage.ImportLegacy(AppContext.BaseDirectory);
    if (imported > 0) logger.LogInformation("SER29: {Count} avatar(s) de wwwroot\\avatars recopié(s) dans data\\avatars.", imported);
}
catch (Exception ex) { logger.LogWarning(ex, "SER29: anciens avatars non recopiés dans data\\avatars."); }
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(avatarFolder),
    RequestPath = AvatarStorage.RequestPath
});
app.UseStaticFiles();

app.Use(async (context, next) =>
{
    var isAdministrationPage = context.Request.Path == "/" ||
        context.Request.Path.StartsWithSegments("/Index") ||
        context.Request.Path.StartsWithSegments("/Mobile") ||
        context.Request.Path.StartsWithSegments("/Fundus") ||
        context.Request.Path.StartsWithSegments("/PatientRegistry") ||
        context.Request.Path.StartsWithSegments("/EyeMail") ||
        context.Request.Path.StartsWithSegments("/AccessSettings") ||
        context.Request.Path.StartsWithSegments("/Replies") ||
        context.Request.Path.StartsWithSegments("/Families") ||
        context.Request.Path.StartsWithSegments("/Clients") ||
        context.Request.Path.StartsWithSegments("/Configuration") ||
        context.Request.Path.StartsWithSegments("/SmsMail") ||
        context.Request.Path.StartsWithSegments("/FicheRdv") ||
        context.Request.Path.StartsWithSegments("/Resumes") ||
        context.Request.Path.StartsWithSegments("/TriPostIt") ||
        context.Request.Path.StartsWithSegments("/Ideas") ||
        context.Request.Path.StartsWithSegments("/Diagnostic") ||
        context.Request.Path.StartsWithSegments("/Login") ||
        context.Request.Path.StartsWithSegments("/Logout");
    if (!useDevelopmentHttp && !context.Request.IsHttps && isAdministrationPage)
    {
        var httpsHost = new HostString(context.Request.Host.Host, 5443);
        var destination = UriHelper.BuildAbsolute("https", httpsHost, context.Request.PathBase, context.Request.Path, context.Request.QueryString);
        context.Response.Redirect(destination, permanent: false);
        return;
    }
    await next();
});

if (!stationAccess.RequiresStationKey)
    logger.LogWarning("SER22: Administration:StationKey est vide : n'importe quel appareil du réseau peut se connecter au hub et lire les patients.");
if (stationAccess.UsesLegacyApplicationPassword)
    logger.LogWarning("SER23: Administration:ApplicationPassword n'est pas configuré : le mot de passe applicatif par défaut est utilisé.");

// Postes : une clé partagée protège le hub et la configuration de déploiement.
app.Use(async (context, next) =>
{
    if (StationAccess.IsProtectedPath(context.Request.Path) && !stationAccess.IsStationAuthorized(context.Request))
    {
        logger.LogWarning("Connexion refusée sans clé de poste valide depuis {Address}.", context.Connection.RemoteIpAddress);
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }
    await next();
});

app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ChatDbContext>();
    try
    {
        db.Database.EnsureCreated();
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "SER00: Failed to ensure SQLite database is created.");
        throw;
    }

    FoSchema.Ensure(db);
    PatientRegistrySchema.Ensure(db);
    EnsurePatientsTable(db, logger);
    EnsureColumn(db, logger, "Patients", "IsArchived", "INTEGER NOT NULL DEFAULT 0", "SER02");
    EnsureColumn(db, logger, "Messages", "IsDeleted", "INTEGER NOT NULL DEFAULT 0", "SER04");
    EnsurePatientLogsTable(db, logger);
    EnsureUserSettingsTable(db, logger);
    EnsureColumn(db, logger, "ServerConfigs", "ReminderJson", "TEXT NOT NULL DEFAULT ''", "SER07");
    EnsureColumn(db, logger, "ServerConfigs", "AppointmentSearchJson", "TEXT NOT NULL DEFAULT ''", "SER15");
    EnsureColumn(db, logger, "ServerConfigs", "DeploymentConfigurationJson", "TEXT NOT NULL DEFAULT ''", "SER17");
    EnsureColumn(db, logger, "ServerConfigs", "IdleRoomTimeoutSeconds", "INTEGER NOT NULL DEFAULT 180", "SER18");
    EnsureColumn(db, logger, "ServerConfigs", "AccessSettingsJson", "TEXT NOT NULL DEFAULT ''", "SER26");
    EnsureColumn(db, logger, "ServerConfigs", "ReplySettingsJson", "TEXT NOT NULL DEFAULT ''", "SER33");
    EnsureKnownUsersTable(db, logger);
    EnsureColumn(db, logger, "SecureGroups", "IsPublic", "INTEGER NOT NULL DEFAULT 0", "SER15");
    CleanupKnownUsers(db, logger);
    ConfigureSqlite(db, logger);

    try
    {
        EyeMailSchema.Ensure(scope.ServiceProvider.GetRequiredService<EyeMailDbContext>());
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "SER25: Failed to create the EyeMail database (eyemail.db).");
        throw;
    }
    if (!db.ServerConfigs.Any())
    {
        db.ServerConfigs.Add(new ServerConfig());
        db.SaveChanges();
    }
}

// Mode WAL : les lectures (liste des patients, historique) ne bloquent plus les écritures.
// Index : l'historique des messages et la file du jour sont filtrés par date.
void ConfigureSqlite(ChatDbContext db, ILogger logger)
{
    var connection = db.Database.GetDbConnection();
    connection.Open();
    try
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode=WAL;";
        cmd.ExecuteNonQuery();
        foreach (var (table, statement) in new[]
        {
            ("Messages", "CREATE INDEX IF NOT EXISTS IX_Messages_Timestamp ON Messages (Timestamp)"),
            ("Patients", "CREATE INDEX IF NOT EXISTS IX_Patients_HoldTime ON Patients (HoldTime)"),
            ("PatientLogs", "CREATE INDEX IF NOT EXISTS IX_PatientLogs_PatientId ON PatientLogs (PatientId)"),
        })
        {
            if (!TableExists(connection, table, logger))
                continue;
            cmd.CommandText = statement;
            cmd.ExecuteNonQuery();
        }
    }
    catch (Exception ex)
    {
        // Optimisation seulement : le serveur fonctionne sans.
        logger.LogWarning(ex, "SER21: Failed to enable WAL mode or create indexes.");
    }
    finally
    {
        connection.Close();
    }
}

// Ajoute une colonne manquante à une table existante (mise à niveau des anciennes bases).
// Les noms viennent uniquement des appels ci-dessus, jamais d’une saisie utilisateur.
void EnsureColumn(ChatDbContext db, ILogger logger, string table, string column, string definition, string errorCode)
{
    var connection = db.Database.GetDbConnection();
    connection.Open();
    try
    {
        if (!TableExists(connection, table, logger))
            return;

        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info('{table}')";
        var exists = false;
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
                exists |= string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase);
        }
        if (!exists)
        {
            cmd.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition}";
            cmd.ExecuteNonQuery();
        }
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "{ErrorCode}: Failed to ensure {Table} contains {Column} column.", errorCode, table, column);
        throw;
    }
    finally
    {
        connection.Close();
    }
}

void EnsurePatientsTable(ChatDbContext db, ILogger logger)
{
    var connection = db.Database.GetDbConnection();
    connection.Open();
    try
    {
        if (TableExists(connection, "Patients", logger))
        {
            return;
        }

        using var cmd = connection.CreateCommand();
        cmd.CommandText = @"CREATE TABLE Patients (
            Id TEXT NOT NULL PRIMARY KEY,
            Colors TEXT NOT NULL DEFAULT '',
            Title TEXT NOT NULL DEFAULT '',
            LastName TEXT NOT NULL DEFAULT '',
            FirstName TEXT NOT NULL DEFAULT '',
            Exams TEXT NOT NULL DEFAULT '',
            Eye TEXT NOT NULL DEFAULT '',
            Annotation TEXT NOT NULL DEFAULT '',
            Position TEXT NOT NULL DEFAULT '',
            HoldTime TEXT NOT NULL,
            PickUpTime TEXT NULL,
            TimeOrder TEXT NOT NULL,
            Examinator TEXT NOT NULL DEFAULT '',
            OperatorName TEXT NOT NULL DEFAULT '',
            IsTaken INTEGER NOT NULL DEFAULT 0,
            IsArchived INTEGER NOT NULL DEFAULT 0
        )";
        cmd.ExecuteNonQuery();
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "SER01: Failed to create Patients table.");
        throw;
    }
    finally
    {
        connection.Close();
    }
}

bool TableExists(System.Data.Common.DbConnection connection, string tableName, ILogger logger)
{
    try
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name=$name";
        var parameter = cmd.CreateParameter();
        parameter.ParameterName = "$name";
        parameter.Value = tableName;
        cmd.Parameters.Add(parameter);
        var result = cmd.ExecuteScalar();
        return result != null;
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "SER03: Failed to check existence of table {TableName}.", tableName);
        throw;
    }
}


void EnsureUserSettingsTable(ChatDbContext db, ILogger logger)
{
    var connection = db.Database.GetDbConnection();
    connection.Open();
    try
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name='UserSettings'";
        var result = cmd.ExecuteScalar();
        if (result == null)
        {
            cmd.CommandText = "CREATE TABLE UserSettings (Id INTEGER PRIMARY KEY AUTOINCREMENT, Username TEXT NOT NULL UNIQUE, SettingsJson TEXT NOT NULL)";
            cmd.ExecuteNonQuery();
        }
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "SER06: Failed to ensure UserSettings table exists.");
        throw;
    }
    finally
    {
        connection.Close();
    }
}



void EnsurePatientLogsTable(ChatDbContext db, ILogger logger)
{
    var connection = db.Database.GetDbConnection();
    connection.Open();
    try
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name='PatientLogs'";
        var result = cmd.ExecuteScalar();
        if (result == null)
        {
            cmd.CommandText = "CREATE TABLE PatientLogs (Id INTEGER PRIMARY KEY AUTOINCREMENT, PatientId TEXT NOT NULL, Username TEXT NOT NULL, Action TEXT NOT NULL, Details TEXT NOT NULL, Timestamp TEXT NOT NULL)";
            cmd.ExecuteNonQuery();
        }
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "SER05: Failed to ensure PatientLogs table exists.");
        throw;
    }
    finally
    {
        connection.Close();
    }
}

void EnsureKnownUsersTable(ChatDbContext db, ILogger logger)
{
    var connection = db.Database.GetDbConnection();
    connection.Open();
    try
    {
        if (TableExists(connection, "KnownUsers", logger))
        {
            return;
        }

        using var cmd = connection.CreateCommand();
        cmd.CommandText = @"CREATE TABLE KnownUsers (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            ConnectionId TEXT NOT NULL DEFAULT '',
            Username TEXT NOT NULL DEFAULT '',
            Avatar TEXT NOT NULL DEFAULT '',
            Room TEXT NOT NULL DEFAULT '',
            DisplayName TEXT NOT NULL DEFAULT '',
            ColorUserName TEXT NOT NULL DEFAULT '',
            IsOnline INTEGER NOT NULL DEFAULT 0,
            Note TEXT NOT NULL DEFAULT ''
        )";
        cmd.ExecuteNonQuery();
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "SER08: Failed to ensure KnownUsers table exists.");
        throw;
    }
    finally
    {
        connection.Close();
    }
}

void CleanupKnownUsers(ChatDbContext db, ILogger logger)
{
    var connection = db.Database.GetDbConnection();
    connection.Open();
    try
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM KnownUsers WHERE (Username IS NULL OR Username = '') AND (DisplayName IS NULL OR DisplayName = '')";
        cmd.ExecuteNonQuery();
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "SER09: Failed to cleanup KnownUsers table.");
        throw;
    }
    finally
    {
        connection.Close();
    }
}

app.MapRazorPages();
app.MapGet("/api/discovery", (HttpResponse response) =>
{
    response.Headers.Append("X-EyeChat-Server", "1");
    return Results.Ok(new { service = "EyeChat", version = 1 });
});
app.MapGet("/api/configuration", async (ChatDbContext db) =>
{
    var config = await db.ServerConfigs.AsNoTracking().SingleOrDefaultAsync();
    if (string.IsNullOrWhiteSpace(config?.DeploymentConfigurationJson))
        return Results.NoContent();
    // Configuration en cours de préparation dans l'administration (sans utilisateur ou sans poste) : pas encore proposée.
    try { ChatServeur.Deployment.DeploymentConfigurationStore.Parse(config.DeploymentConfigurationJson); }
    catch (InvalidDataException) { return Results.NoContent(); }

    return Results.Content(config.DeploymentConfigurationJson, "application/json");
});
app.MapHub<ChatHub>("/chatHub");
// Utilisateurs de la configuration complète enregistrés depuis l'administration : listes du hub et postes à jour.
ChatServeur.Deployment.KnownUsersSync.Synced += (users, secretariat) =>
{
    var list = ChatHub.ApplyImportedUsers(users, secretariat);
    if (list != null)
        _ = app.Services.GetRequiredService<Microsoft.AspNetCore.SignalR.IHubContext<ChatHub>>().Clients.All.SendAsync("UserListUpdated", list);
};
// Compte renommé depuis Configuration : l'ancien nom est retiré des listes du hub et des postes.
ChatServeur.Deployment.KnownUsersSync.IsConnected = ChatHub.IsUserConnected;
ChatServeur.Deployment.KnownUsersSync.Removed += username =>
{
    var list = ChatHub.ApplyAdministrativeUserRemoval(username);
    if (list != null)
        _ = app.Services.GetRequiredService<Microsoft.AspNetCore.SignalR.IHubContext<ChatHub>>().Clients.All.SendAsync("UserListUpdated", list);
};
// Secrétariat par poste, post-it et raccourcis par poste (Configuration → Postes) : appliqués aux postes connectés à chaque changement.
ChatServeur.Deployment.SecretariatPostes.Changed += () =>
{
    var hub = app.Services.GetRequiredService<Microsoft.AspNetCore.SignalR.IHubContext<ChatHub>>();
    _ = ChatHub.ReapplySecretariatAsync(hub.Groups);
    _ = ChatHub.PushPoliciesAsync(hub.Clients);
};
// Une fois le serveur démarré (jamais pendant le démarrage : une erreur ici ne doit pas l'empêcher de démarrer) :
// réglages des postes lus, et utilisateurs de la configuration absents des comptes ajoutés.
app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
{
    try
    {
        using var scope = app.Services.CreateScope();
        var deploymentJson = (await scope.ServiceProvider.GetRequiredService<ChatDbContext>().ServerConfigs.AsNoTracking()
            .SingleOrDefaultAsync())?.DeploymentConfigurationJson;
        ChatServeur.Deployment.SecretariatPostes.Load(deploymentJson);
        if (await scope.ServiceProvider.GetRequiredService<ChatServeur.Deployment.DeploymentConfigurationStore>().LoadAsync() is { } deployment)
            await ChatServeur.Deployment.KnownUsersSync.SyncAsync(scope.ServiceProvider.GetRequiredService<ChatDbContext>(),
                deployment.Users.Select(u => (u.Username, u.DisplayName, u.Avatar, u.IsSecretariat)), missingOnly: true);
    }
    catch (Exception ex) { app.Logger.LogWarning(ex, "Configuration des postes non relue au démarrage."); }
}));

// À partir de l'arrêt (icône, service), une erreur n'est plus présentée comme un échec de démarrage.
app.Lifetime.ApplicationStopping.Register(() => ChatServeur.Startup.StartupFailure.ShuttingDown = true);
// Actions des postes comptées depuis le dernier enregistrement : écrites avant l'arrêt.
app.Lifetime.ApplicationStopping.Register(() =>
{
    try { app.Services.GetService<ChatServeur.Diagnostics.TelemetryStore>()?.FlushActionsAsync().Wait(TimeSpan.FromSeconds(3)); } catch (Exception) { }
});
app.Run();


}
catch (Exception exception)
{
    StartupFailure.Report(exception);
    Environment.ExitCode = 1;
}
