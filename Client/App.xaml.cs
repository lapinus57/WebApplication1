using Microsoft.UI.Xaml;
using System;
using System.Collections.Generic;
using Client.Services;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Client.Models;
using Client.Helpers;
using Microsoft.UI.Xaml.Controls;
using System.Linq;
using System.IO;
using Client.Pages;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Dispatching;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Windows.UI.StartScreen;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Collections.ObjectModel;
using System.Net.Http;

namespace Client
{
    public partial class App : Application
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int MessageBox(IntPtr hWnd, string text, string caption, uint type);

        public static SignalRService ChatService { get; } = new SignalRService();
        public static Window? MainWindow { get; private set; }
        public static string UserName { get; set; } = string.Empty;
        /// <summary>Dossier ouvert dans StudioV (0 : aucun) : sert à proposer son nom à la déclaration d'un patient.</summary>
        public static int OpenDossier { get; private set; }
        public static UserInfo? LastUserChanged { get; set; }
        public static HotKeyService HotKeys { get; } = new HotKeyService();
        private readonly UnhandledUiErrorReporter _uiErrorReporter = new();
        private DispatcherQueue? _uiErrorDispatcher;
        private DispatcherQueueTimer? _agendaTimer;
        private bool _agendaSwitchInProgress;
        private bool _restartScheduled;
        /// <summary>Heure où « Mettre à jour » a ouvert l'installeur : la réouverture automatique est suspendue pendant la mise à jour.</summary>
        private DateTime? _updateStartedUtc;
        private static readonly TimeSpan UpdateWindow = TimeSpan.FromMinutes(30);

        /// <summary>
        /// L'installeur de la mise à jour va demander de fermer EyeChat : sans cela, la réouverture automatique relancerait
        /// aussitôt l'ancienne version et l'installation échouerait (application en cours d'utilisation).
        /// </summary>
        public void BeginUpdate()
        {
            _updateStartedUtc = DateTime.UtcNow;
            Telemetry.Usage("mise-a-jour.installeur");
        }
        private bool _forceCloseRequested;
        private EventWaitHandle? _forceCloseEvent;
        private RegisteredWaitHandle? _forceCloseWait;
        private DeploymentConfiguration? _pendingImportedConfiguration;
        private string? _pendingImportedConfigurationPassword;
        private const string ForceCloseArgument = "--force-close";
        private const string ForceCloseDisplayName = "\uE8BB  Forcer la fermeture";
        private const string ForceCloseEventName = @"Local\EyeChat.ForceClose";
        public App()
        {
            this.InitializeComponent();

            _uiErrorDispatcher = DispatcherQueue.GetForCurrentThread();
            this.UnhandledException += App_UnhandledException;
            AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
            TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;

            AppSettings.SettingsChanged += async () =>
            {
                try
                {
                    if (ChatService.Connection != null && ChatService.Connection.State == HubConnectionState.Connected)
                    {
                        await ChatService.SaveUserSettingsAsync(UserName, AppSettings.Export());
                    }
                }
                catch (Exception ex)
                {
                    Logger.LogException("[App] SettingsChanged handler failed", ex, "CLI12");
                }
            };
        }

        protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
        {
            // Depending on how the packaged desktop application is activated, Windows can
            // expose a jump-list argument either here or only on the process command line.
            // Check both before creating the main window; otherwise the helper activation
            // briefly becomes a second, fully initialized EyeChat instance.
            if (IsForceCloseActivation(args.Arguments, Environment.GetCommandLineArgs()))
            {
                SignalForceCloseAndExit();
                return;
            }

            // Un seul EyeChat par session Windows : relancé, il ramène le premier devant et s'arrête.
            if (!ClaimSingleInstance())
            {
                Logger.Log("[App] EyeChat est déjà ouvert : fenêtre existante ramenée, ce lancement s'arrête.");
                Environment.Exit(0);
                return;
            }

            Logger.Log($"[App] Démarrage d'EyeChat ({RuntimeInformation.ProcessArchitecture}, Windows {Environment.OSVersion.Version}).");

            try
            {
                m_window = new MainWindow();
                MainWindow = m_window;
                RegisterForceCloseRequest();
                RegisterShowRequest();

                var theme = AppSettings.Get("AppTheme", "Dark");
                if (Enum.TryParse<ApplicationTheme>(theme, out var appTheme))
                {
                    if (m_window.Content is FrameworkElement rootElement)
                    {
                        rootElement.RequestedTheme =
                            appTheme == ApplicationTheme.Dark ? ElementTheme.Dark : ElementTheme.Light;
                    }
                }

                m_window.Closed += MainWindow_Closed;
                ChatService.Dispatcher = m_window.DispatcherQueue;
                ChatService.OnMessageReceived += ChatService_OnMessageReceived;
                ChatService.OnNewPatient += ChatService_OnNewPatient;
                // Notifications Windows : enregistrement unique ; un clic ramène EyeChat au premier plan.
                Notifications.Clicked += () => m_window?.DispatcherQueue.TryEnqueue(() => (m_window as MainWindow)?.BringToForeground());
                Notifications.Initialize();
                // Register handler once the window root has loaded so XamlRoot is valid
                if (m_window.Content is FrameworkElement windowRoot)
                {
                    windowRoot.Loaded += MainWindow_Loaded;
                }
                // Show the window before optional integrations are initialized. A keyboard-hook
                // failure must not prevent EyeChat from opening on a newly configured computer.
                m_window.Activate();
                _ = RegisterForceCloseJumpListItemAsync();
                ChatService.WorkstationPolicyReceived += ApplyWorkstationPolicy;
                // Fenêtre principale active : le post-it passe derrière elle (il cachait la fenêtre de déclaration du patient) ;
                // retour dans StudioV : il repasse au-dessus de tout.
                m_window!.Activated += (_, args) => _dayPostIt?.StayAboveAll(args.WindowActivationState == WindowActivationState.Deactivated);
                Services.Telemetry.Usage("poste.demarrage");
                StartStudioPostIt();
                ApplyPostItWidget();

                ApplyHotKeys();

                Logger.Log("[App] Fenêtre principale activée.");
            }
            catch (Exception ex)
            {
                Logger.LogException("[App] Startup failed", ex, "CLI26");
                ShowStartupError();
            }
        }

        private static void ShowStartupError()
        {
            var message =
                "EyeChat n'a pas pu démarrer.\n\n" +
                "Le diagnostic a été enregistré ici :\n" + Logger.LogPath + "\n\n" +
                "Transmettez ce fichier au support EyeChat (code CLI26).";

            try
            {
                MessageBox(IntPtr.Zero, message, "Erreur de démarrage EyeChat", 0x00000010);
            }
            catch
            {
                // Logging remains available even if Windows cannot display the fallback dialog.
            }
        }

        private void MainWindow_Closed(object sender, WindowEventArgs e)
        {
            HotKeys.Dispose();
            CloseDayPostItThenExit();

            _forceCloseWait?.Unregister(null);
            _forceCloseWait = null;
            _forceCloseEvent?.Dispose();
            _forceCloseEvent = null;

            if (_restartScheduled || _forceCloseRequested)
                return;

            var config = MachineConfig.Load();
            if (!config.AutoRestartOnClose)
                return;

            if (_updateStartedUtc is DateTime started && DateTime.UtcNow - started < UpdateWindow)
            {
                Logger.Log("[App] Réouverture automatique suspendue : mise à jour en cours (l'installeur relance EyeChat).");
                return;
            }

            _restartScheduled = true;
            try
            {
                Process.Start(RestartCommand() ?? throw new InvalidOperationException("Chemin d'EyeChat introuvable."));
            }
            catch (Exception ex)
            {
                Logger.LogException("[App] Auto restart failed", ex, "CLI25");
            }
        }

        /// <summary>
        /// Relance d'EyeChat par son identité de paquet : c'est la version installée qui démarre (après une mise à jour, le chemin
        /// de l'exécutable actuel est celui de l'ancienne version). Sinon, l'exécutable actuel.
        /// </summary>
        private static ProcessStartInfo? RestartCommand()
        {
            try
            {
                var family = Windows.ApplicationModel.Package.Current.Id.FamilyName;
                if (!string.IsNullOrWhiteSpace(family))
                    return new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{family}!App") { UseShellExecute = true };
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                // Pas d'identité de paquet (lancement depuis Visual Studio sans empaquetage).
            }
            var exePath = Process.GetCurrentProcess().MainModule?.FileName;
            return string.IsNullOrWhiteSpace(exePath) ? null : new ProcessStartInfo { FileName = exePath, UseShellExecute = true };
        }

        public void RequestForceClose()
        {
            if (_forceCloseRequested)
                return;

            _forceCloseRequested = true;
            Logger.Log("[App] Fermeture forcée demandée : le redémarrage automatique est ignoré.");
            MainWindow?.Close();
        }

        internal static bool IsForceCloseActivation(string? launchArguments, IEnumerable<string> commandLineArguments)
        {
            if (ContainsForceCloseArgument(launchArguments))
                return true;

            return commandLineArguments.Any(argument =>
                string.Equals(argument.Trim().Trim('"'), ForceCloseArgument, StringComparison.OrdinalIgnoreCase));
        }

        private static bool ContainsForceCloseArgument(string? arguments)
        {
            if (string.IsNullOrWhiteSpace(arguments))
                return false;

            return arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Any(argument => string.Equals(
                    argument.Trim().Trim('"'),
                    ForceCloseArgument,
                    StringComparison.OrdinalIgnoreCase));
        }

        private const string InstanceMutexName = @"Local\EyeChat.Instance";
        private const string ShowEventName = @"Local\EyeChat.Show";
        private static Mutex? _instanceMutex;
        private EventWaitHandle? _showEvent;
        private RegisteredWaitHandle? _showWait;

        /// <summary>
        /// Premier EyeChat de la session : true. Sinon le premier est prié de revenir devant ; s'il se ferme dans les
        /// secondes qui suivent (mise à jour, redémarrage), ce lancement prend la suite au lieu de laisser le poste sans EyeChat.
        /// </summary>
        private static bool ClaimSingleInstance()
        {
            try
            {
                _instanceMutex = new Mutex(true, InstanceMutexName, out var created);
                if (created) return true;
                try { using var show = EventWaitHandle.OpenExisting(ShowEventName); show.Set(); }
                catch (WaitHandleCannotBeOpenedException) { } // premier EyeChat encore au démarrage ou en train de s'arrêter
                try { if (_instanceMutex.WaitOne(TimeSpan.FromSeconds(4))) return true; }
                catch (AbandonedMutexException) { return true; } // l'ancien s'est arrêté sans libérer : on prend la suite
                return false;
            }
            catch (Exception ex)
            {
                Logger.LogException("[App] Vérification d'un EyeChat déjà ouvert impossible", ex);
                return true; // dans le doute, EyeChat démarre
            }
        }

        /// <summary>Un deuxième lancement demande la fenêtre : elle revient devant.</summary>
        private void RegisterShowRequest()
        {
            try
            {
                _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
                _showWait = ThreadPool.RegisterWaitForSingleObject(_showEvent, (_, timedOut) =>
                {
                    if (!timedOut) MainWindow?.DispatcherQueue.TryEnqueue(() => (MainWindow as MainWindow)?.BringToForeground());
                }, null, Timeout.Infinite, false);
            }
            catch (Exception ex) { Logger.LogException("[App] Rappel de la fenêtre par un deuxième lancement", ex); }
        }

        private void RegisterForceCloseRequest()
        {
            _forceCloseEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ForceCloseEventName);
            _forceCloseWait = ThreadPool.RegisterWaitForSingleObject(
                _forceCloseEvent,
                (_, timedOut) =>
                {
                    if (!timedOut)
                    {
                        MainWindow?.DispatcherQueue.TryEnqueue(RequestForceClose);
                    }
                },
                null,
                Timeout.Infinite,
                false);
        }

        private static void SignalForceCloseAndExit()
        {
            try
            {
                using var forceCloseEvent = EventWaitHandle.OpenExisting(ForceCloseEventName);
                forceCloseEvent.Set();
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                // There is no running EyeChat instance to close.
            }
            finally
            {
                Environment.Exit(0);
            }
        }

        private Services.StudioWatcher? _studioWatcher;
        private DayPostItWindow? _dayPostIt;

        /// <summary>
        /// La fenêtre principale est fermée : le post-it est fermé à son tour (après enregistrement), puis EyeChat s'arrête.
        /// Avant, le post-it restait ouvert, le processus continuait et, avec la réouverture automatique, un deuxième post-it apparaissait.
        /// </summary>
        private static bool _exiting;

        private async void CloseDayPostItThenExit()
        {
            _exiting = true;
            try
            {
                _studioWatcher?.Dispose();
                if (_widget is { } widget) { _widget = null; widget.CloseForExit(); }
                if (_resume is { } resume) { _resume = null; resume.CloseForExit(); }
                if (_pastPostIts is { } past) { _pastPostIts = null; try { past.Close(); } catch (Exception) { } }
                if (_dayPostIt is { } postIt) { _dayPostIt = null; await postIt.CloseForExitAsync(); }
            }
            catch (Exception ex) { Logger.Log("[App] Fermeture du post-it : " + ex.GetType().Name); }
            finally { Exit(); }
        }

        /// <summary>
        /// Post-it de famille du jour : à chaque dossier ouvert dans StudioV (STUDIOV.INI), la fenêtre post-it s'ouvre au-dessus.
        /// Désactivable (réglage « DayPostItEnabled » = false) ; chemin du fichier : réglage « StudioIniPath ».
        /// </summary>
        private bool _dayPostItSubscribed;
        /// <summary>
        /// Dossiers ouverts aujourd'hui sur ce poste pour une consultation du jour : rouverts le même jour, ils rouvrent leur
        /// post-it (même vide), alors que leur numéro de consultation n'est plus « nouveau ».
        /// </summary>
        private readonly HashSet<int> _todayDossiers = new();
        private bool _studioElevationReported;

        private static bool IsEyeChatElevated()
        {
            try
            {
                using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                return new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch (Exception) { return false; }
        }
        private DateTime _todayDossiersDay;

        /// <summary>Le serveur décide du post-it et des raccourcis de ce poste (Configuration → Postes) : mémorisé et appliqué aussitôt.</summary>
        private void ApplyWorkstationPolicy(EyeChat.SmsMail.WorkstationPolicy policy)
        {
            var keys = EyeChat.SmsMail.HotKeysMode.Normalize(policy.HotKeys);
            if (keys != Services.HotKeyService.ServerMode)
            {
                MachineConfig.Update(c => c.HotKeysServerMode = keys);
                ApplyHotKeys();
            }
            var mode = EyeChat.SmsMail.DayPostItMode.Normalize(policy.DayPostIt);
            if (mode == DayPostItWindow.ServerMode) return;
            MachineConfig.Update(c => c.DayPostItServerMode = mode);
            DayPostItSettingsChanged();
        }

        /// <summary>Active ou coupe les raccourcis clavier globaux selon le réglage (sans redémarrer).</summary>
        public static void ApplyHotKeys()
        {
            try
            {
                if (Services.HotKeyService.Enabled) HotKeys.Start();
                else HotKeys.Dispose();
            }
            catch (Exception ex)
            {
                Logger.LogException("[App] Global keyboard shortcuts could not be initialized", ex, "CLI25");
            }
        }

        private PostItWidgetWindow? _widget;
        private ResumeWindow? _resume;

        private PastPostItWindow? _pastPostIts;

        /// <summary>Anciens post-it (cotations) d'un patient, en lecture ; sur <paramref name="day"/> s'il est donné.</summary>
        public static void ShowPastPostIts(int patientId, string label, DateTime? day = null)
        {
            if (Current is not App app || _exiting || patientId <= 0) return;
            try
            {
                if (app._pastPostIts == null)
                {
                    var window = new PastPostItWindow();
                    window.Closed += (_, _) => { if (ReferenceEquals(app._pastPostIts, window)) app._pastPostIts = null; };
                    app._pastPostIts = window;
                }
                Services.Telemetry.Usage("postit.anciens");
                _ = app._pastPostIts.LoadAsync(patientId, label, day);
            }
            catch (Exception ex) { Logger.LogException("[App] Anciens post-it", ex); }
        }

        /// <summary>Résumé EyeChat d'un patient (fenêtre unique, qui suit ensuite le dossier ouvert tant qu'elle est affichée).</summary>
        public static void ShowResume(int patientId, string label)
        {
            if (Current is not App app || _exiting || patientId <= 0) return;
            try
            {
                app._resume ??= new ResumeWindow();
                Services.Telemetry.Usage("resume.ouvert");
                _ = app._resume.LoadAsync(patientId, label);
            }
            catch (Exception ex) { Logger.LogException("[App] Résumé du patient", ex); }
        }

        /// <summary>Widget du post-it (au-dessus de la barre des tâches) : créé ou fermé selon le réglage du poste.</summary>
        public static void ApplyPostItWidget()
        {
            if (Current is not App app || _exiting) return;
            try
            {
                var wanted = DayPostItWindow.Enabled && MachineConfig.Load().PostItWidget;
                if (!wanted)
                {
                    if (app._widget is { } w) { app._widget = null; DayPostItWindow.NoteShown -= app.OnNoteShown; w.CloseForExit(); }
                    return;
                }
                if (app._widget == null)
                {
                    app._widget = new PostItWidgetWindow();
                    // Seulement le post-it du patient montré par le widget (pas celui, caché, d'un dossier précédent).
                    app._widget.Clicked += patient => { if (patient > 0 && app._dayPostIt?.PatientId == patient) app._dayPostIt.BringBack(); };
                    app._widget.ResumeClicked += (patient, label) => ShowResume(patient, label);
                    app._widget.PastClicked += (patient, label, day) => ShowPastPostIts(patient, label, day);
                    DayPostItWindow.NoteShown += app.OnNoteShown;
                    Services.Telemetry.Usage("postit.widget");
                }
                else app._widget.Refresh();
            }
            catch (Exception ex) { Logger.LogException("[App] Widget du post-it", ex); }
        }

        private void OnNoteShown(EyeChat.SmsMail.DayPostIt? note) => _widget?.Update(note);

        /// <summary>Réglages du post-it changés dans Paramètres → Système : appliqués sans redémarrer.</summary>
        public static void DayPostItSettingsChanged()
        {
            if (Current is not App app) return;
            ApplyPostItWidget();
            if (!DayPostItWindow.Enabled)
            {
                app._studioWatcher?.Dispose();
                app._studioWatcher = null;
                if (app._dayPostIt != null) _ = app._dayPostIt.HideForClosedDossierAsync();
                return;
            }
            if (app._studioWatcher == null) app.StartStudioPostIt();
            app._dayPostIt?.ApplyMode();
        }

        private void StartStudioPostIt()
        {
            try
            {
                if (!DayPostItWindow.Enabled) return;
                var path = AppSettings.Get("StudioIniPath", Client.SmsMail.Services.StudioIni.DefaultPath);
                _studioWatcher = new Services.StudioWatcher(path);
                // Nouvelle consultation (numéro plus grand que tous ceux vus sur ce poste) : la fenêtre s'ouvre pour saisir.
                // Simple ouverture de dossier : elle ne s'ouvre que si la famille a déjà un post-it aujourd'hui.
                _studioWatcher.PatientOpened += (patient, consultation) => m_window?.DispatcherQueue.TryEnqueue(async () =>
                {
                    if (_exiting) return; // EyeChat se ferme (mise à jour…) : aucun post-it ne doit se rouvrir
                    var opened = System.Diagnostics.Stopwatch.StartNew();
                    long.TryParse(AppSettings.Get("StudioMaxConsult", "0"), out var maxSeen);
                    var (isNew, max) = Client.SmsMail.Services.StudioIni.NewConsultation(consultation, maxSeen);
                    if (max != maxSeen) AppSettings.Set("StudioMaxConsult", max.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    _dayPostIt ??= new DayPostItWindow();
                    OpenDossier = patient;
                    _widget?.SetPatient(patient); // partie « Résumé » du widget : ce dossier
                    // Résumé affiché : il passe au dossier qui vient d'être ouvert.
                    if (_resume is { IsShown: true } shownResume && shownResume.PatientId != patient) _ = shownResume.LoadAsync(patient, "", activate: false);
                    _ = _dayPostIt.CheckLeavingPatientAsync(patient); // dossier suivant ouvert sans fermer le précédent
                    // Le post-it est demandé au serveur tout de suite, pendant qu'on lit la date de la consultation.
                    var note = _dayPostIt.FetchAsync(patient);
                    // Date de la consultation d'après son numéro (base Access du serveur), en même temps que la lecture des onglets.
                    var baseDate = consultation is int number ? _dayPostIt.ConsultationDateAsync(patient, number) : Task.FromResult<DateTime?>(null);
                    // Post-it seulement sur une fiche patient (« Fiche PATIENTS » dans le titre de StudioV, initiales ignorées).
                    if (_studioWatcher?.PatientFicheOpen() != true)
                    {
                        if (_dayPostIt != null) await _dayPostIt.HideForClosedDossierAsync();
                        return;
                    }
                    // Date de la consultation : titre des onglets de la fiche (« REFRACTION de … - du lundi 13 octobre 2025 »).
                    // Le titre principal « Fiche PATIENTS - 30/11/2026 - 06:59 » donne l'heure du moment, pas la consultation.
                    // Les onglets apparaissent juste après le fichier : on les relit souvent, au plus 2 s. Si la famille a déjà
                    // un post-it aujourd'hui, la fenêtre s'ouvre de toute façon : inutile d'attendre la date.
                    DateTime? ficheDate = null;
                    var dateSource = "";
                    for (int attempt = 0; attempt < 20 && ficheDate == null && opened.Elapsed < TimeSpan.FromSeconds(2.5); attempt++)
                    {
                        if (baseDate.IsCompletedSuccessfully && baseDate.Result is DateTime known) { ficheDate = known; dateSource = "base Access"; break; }
                        ficheDate = _studioWatcher?.CurrentConsultationDate();
                        if (ficheDate != null) dateSource = _studioWatcher?.LastDateSource ?? "";
                        if (ficheDate != null || (note.IsCompletedSuccessfully && note.Result?.UpdatedAt.HasValue == true)) break;
                        await Task.Delay(100);
                    }
                    // Base Access : jour passé, alors que les onglets de StudioV disent aujourd'hui (numéro de consultation d'une ancienne
                    // consultation) : les onglets l'emportent (vu au cabinet : « Post-it du 05/05/26 » sur une consultation du jour).
                    if (dateSource == "base Access" && ficheDate is DateTime fromBase && fromBase.Date < DateTime.Today && _studioWatcher != null)
                    {
                        for (int attempt = 0; attempt < 10; attempt++)
                        {
                            if (_studioWatcher.CurrentConsultationDate() is DateTime tabs)
                            {
                                if (tabs.Date == DateTime.Today) { ficheDate = tabs; dateSource = "onglets (base Access ignorée)"; }
                                break;
                            }
                            await Task.Delay(100);
                        }
                    }
                    // Nouvelle consultation créée : c'est celle du jour, quelle que soit la date lue.
                    if (isNew && ficheDate is DateTime read && read.Date < DateTime.Today) { ficheDate = DateTime.Today; dateSource = "nouvelle consultation"; }
                    if (_todayDossiersDay != DateTime.Today) { _todayDossiers.Clear(); _todayDossiersDay = DateTime.Today; }
                    var reopened = _todayDossiers.Contains(patient);
                    var consultationToday = ficheDate.HasValue ? ficheDate.Value.Date == DateTime.Today : isNew || reopened;
                    if (consultationToday) _todayDossiers.Add(patient);
                    // Pourquoi le post-it s'ouvre ou non (sans nom de patient) : utile si StudioV change ses titres.
                    var reason = $"date des onglets {(ficheDate.HasValue ? (ficheDate.Value.Date == DateTime.Today ? "aujourd'hui" : "autre jour") : "introuvable")}, "
                        + $"nouvelle consultation {(isNew ? "oui" : "non")}, déjà ouvert aujourd'hui {(reopened ? "oui" : "non")} → "
                        + (consultationToday && DayPostItWindow.LineEditing ? "post-it ouvert" : "post-it seulement s'il existe déjà");
                    Logger.Log("[PostIt] Dossier ouvert : " + reason);
                    Services.Telemetry.Decision("postit.ouverture", reason);
                    if (!ficheDate.HasValue && _studioWatcher != null) Services.Telemetry.Decision("postit.onglets", _studioWatcher.LastScan);
                    Services.Telemetry.Decision("postit.date-consultation", ficheDate.HasValue ? dateSource : "introuvable");
                    // Une fois par démarrage : StudioV en administrateur isole ses fenêtres d'EyeChat (premier plan, lecture des onglets).
                    if (!_studioElevationReported)
                    {
                        _studioElevationReported = true;
                        Services.Telemetry.Decision("studiov.droits", Services.StudioWatcher.StudioElevation()
                            + (IsEyeChatElevated() ? " · EyeChat administrateur" : " · EyeChat normal"));
                    }
                    // Poste en lecture seule (encaissement) : seulement un post-it déjà saisi.
                    if (_exiting || _dayPostIt == null) return; // fermeture d'EyeChat pendant la lecture de la date
                    await _dayPostIt.ShowForAsync(patient, onlyIfExists: !consultationToday || !DayPostItWindow.LineEditing, prefetched: note);
                    // Ancienne consultation : le widget montre le post-it (cotation) de ce jour-là, en lecture.
                    if (ficheDate is DateTime past && past.Date < DateTime.Today && _widget != null && _studioWatcher != null)
                    {
                        var old = await _dayPostIt.FetchDayAsync(patient, past.Date);
                        if (!_exiting && _widget != null) _widget.ShowPast(old, past.Date);
                    }
                    Services.Telemetry.Timing("postit.affichage", opened.Elapsed, ficheDate.HasValue ? "date trouvée" : "sans date");
                });
                if (!_dayPostItSubscribed)
                {
                    _dayPostItSubscribed = true;
                    ChatService.DayPostItChanged += ids => { if (_dayPostIt != null) _ = _dayPostIt.RefreshIfShownAsync(ids); };
                }
                _studioWatcher.DossierClosed += () => m_window?.DispatcherQueue.TryEnqueue(async () =>
                {
                    OpenDossier = 0;
                    _widget?.SetPatient(0);
                    if (_dayPostIt != null && !_exiting) await _dayPostIt.HideForClosedDossierAsync(checkExamList: true);
                });
                if (!_studioWatcher.Start()) { _studioWatcher.Dispose(); _studioWatcher = null; return; }
                if (_studioWatcher.StartConsultation is int current)
                {
                    long.TryParse(AppSettings.Get("StudioMaxConsult", "0"), out var seen);
                    if (current > seen) AppSettings.Set("StudioMaxConsult", current.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
            }
            catch (Exception ex)
            {
                Logger.LogException("[App] Post-it du jour (STUDIOV.INI)", ex);
            }
        }

        private static async Task RegisterForceCloseJumpListItemAsync()
        {
            try
            {
                var jumpList = await JumpList.LoadCurrentAsync();
                // JumpListItem only accepts an image URI for Logo; it cannot receive a
                // Segoe Fluent glyph as an icon. Put Windows' ChromeClose glyph directly
                // in the label instead, avoiding an extra bitmap in the application.
                foreach (var existingItem in jumpList.Items
                    .Where(item => string.Equals(
                        item.Arguments,
                        ForceCloseArgument,
                        StringComparison.OrdinalIgnoreCase))
                    .ToList())
                {
                    jumpList.Items.Remove(existingItem);
                }

                var forceCloseItem = JumpListItem.CreateWithArguments(
                    ForceCloseArgument,
                    ForceCloseDisplayName);
                forceCloseItem.Description = "Ferme EyeChat sans le redémarrer automatiquement";
                jumpList.Items.Add(forceCloseItem);
                await jumpList.SaveAsync();
            }
            catch (Exception ex)
            {
                // Jump lists require a packaged Windows installation. The native system
                // menu remains available when running unpackaged or from Visual Studio.
                Logger.LogException("[App] Impossible d'ajouter l'action à la barre des tâches", ex, "CLI27");
            }
        }
        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement root)
                return;

            root.Loaded -= MainWindow_Loaded;
            RegisterActivityHandlers(root);

            try
            {
                await InitializeMainWindowAsync(root);

                // Delay creation of ChatPage until the first-run dialogs are closed and
                // a user has been selected. Loading the page earlier starts its own async
                // XAML/SignalR initialization while a ContentDialog is active, which can
                // surface as an uncatchable Microsoft.UI.Xaml.dll stowed exception.
                if (!string.IsNullOrWhiteSpace(UserName) && MainWindow is MainWindow window)
                    window.ShowChatPage();
            }
            catch (Exception ex)
            {
                Logger.LogException("[App] Main window initialization failed", ex, "CLI28");
                await ShowInitializationErrorAsync(root.XamlRoot);
            }
        }

        private async Task InitializeMainWindowAsync(FrameworkElement root)
        {
            var isFirstRun = !File.Exists(MachineConfig.FilePath)
                && !File.Exists(Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "EyeChat", "users.json"));
            var machine = MachineConfig.Load();

            if (isFirstRun)
            {
                var imported = await PromptForInitialConfigurationAsync(root.XamlRoot, machine);
                if (imported)
                    machine = MachineConfig.Load();
            }

            if (string.IsNullOrWhiteSpace(machine.RoomName))
            {
                var dialog = new ContentDialog
                {
                    Title = "Nom de la salle",
                    PrimaryButtonText = "Valider",
                    XamlRoot = root.XamlRoot
                };

                var box = new TextBox();
                dialog.Content = box;
                var result = await dialog.ShowAsync();
                if (result == ContentDialogResult.Primary)
                {
                    machine.RoomName = box.Text.Trim();
                    MachineConfig.Save(machine);
                }
            }

            var appFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EyeChat");
            Directory.CreateDirectory(appFolder);
            var settingsFiles = Directory.GetFiles(appFolder, "*_settings.json");
            var validSettingsFiles = new List<string>();

            foreach (var file in settingsFiles)
            {
                var rawName = Path.GetFileNameWithoutExtension(file)?.Replace("_settings", string.Empty) ?? string.Empty;
                var sanitized = AppSettings.SanitizeUserNameForFile(rawName);
                if (string.IsNullOrWhiteSpace(sanitized))
                {
                    try
                    {
                        File.Delete(file);
                    }
                    catch (Exception ex)
                    {
                        Logger.LogException($"[App] Impossible de supprimer le fichier de paramètres invalide '{file}'", ex, "CLI24");
                    }

                    continue;
                }

                validSettingsFiles.Add(file);
            }

            settingsFiles = validSettingsFiles.ToArray();

            string? username = null;
            var scheduledUser = machine.GetAgendaUser(DateTime.Now);
            if (!string.IsNullOrWhiteSpace(scheduledUser))
            {
                username = scheduledUser;
            }
            if (settingsFiles.Length == 0 && string.IsNullOrWhiteSpace(username))
            {
                var requested = await PromptForUsernameAsync(root.XamlRoot);
                if (string.IsNullOrWhiteSpace(requested))
                    return;

                username = requested;

                if (string.IsNullOrWhiteSpace(machine.DefaultUser))
                    machine.DefaultUser = username;
                machine.LastUser = username;
                machine.ConnectLastUser = false;
                MachineConfig.Save(machine);
            }
            else if (string.IsNullOrWhiteSpace(username))
            {
                var candidate = machine.ConnectLastUser
                    ? machine.LastUser
                    : machine.DefaultUser;

                if (string.IsNullOrWhiteSpace(candidate))
                {
                    var fromFile = Path.GetFileNameWithoutExtension(settingsFiles[0])?
                        .Replace("_settings", string.Empty) ?? string.Empty;
                    candidate = AppSettings.SanitizeUserNameForFile(fromFile);

                    if (!string.IsNullOrWhiteSpace(candidate))
                    {
                        if (string.IsNullOrWhiteSpace(machine.DefaultUser))
                            machine.DefaultUser = candidate;
                        if (string.IsNullOrWhiteSpace(machine.LastUser))
                            machine.LastUser = candidate;
                        MachineConfig.Save(machine);
                    }
                }

                if (string.IsNullOrWhiteSpace(candidate))
                {
                    candidate = await PromptForUsernameAsync(root.XamlRoot);
                    if (string.IsNullOrWhiteSpace(candidate))
                        return;

                    if (string.IsNullOrWhiteSpace(machine.DefaultUser))
                        machine.DefaultUser = candidate;
                    machine.LastUser = candidate;
                    machine.ConnectLastUser = false;
                    MachineConfig.Save(machine);
                }

                username = candidate;
            }

            if (string.IsNullOrWhiteSpace(username))
                return;

            App.UserName = username;
            AppSettings.Reload();
            ApplySavedAppearance(root);
            AppSettings.CurrentSelectedUser = new UserInfo
            {
                Username = username,
                Avatar = AppSettings.Get("Avatar", "ms-appx:///Assets/utilisateur.png")
            };

            if (!string.IsNullOrWhiteSpace(machine.RoomName) )
            {
                ChatService.RoomName = machine.RoomName;
                await ChatService.InitializeAsync();
                if (_pendingImportedConfiguration is { } importedConfiguration)
                {
                    var serverUpdated = await ChatService.ImportConfiguredUsersAsync(
                        importedConfiguration.Users,
                        importedConfiguration.UserSettings,
                        _pendingImportedConfigurationPassword ?? string.Empty,
                        importedConfiguration);
                    if (serverUpdated)
                    {
                        // InitializeAsync may have received an empty configuration from a new
                        // server just before the imported deployment was published.
                        ExamOption.Save(new ObservableCollection<ExamOption>(importedConfiguration.Exams));
                        RoomList.Save(new ObservableCollection<string>(importedConfiguration.Rooms));
                        _pendingImportedConfiguration = null;
                        _pendingImportedConfigurationPassword = null;
                    }
                    else
                        Logger.Log("[App] Configuration importée localement, mais le serveur n'a pas pu être informé.");
                }
                await SyncUserSettingsAsync(root);
                await DownloadMissingUserSettingsAsync();
            }

            RefreshAgendaTimer();
        }

        private static async Task ShowInitializationErrorAsync(XamlRoot? xamlRoot)
        {
            if (xamlRoot is null)
                return;

            try
            {
                var dialog = new ContentDialog
                {
                    Title = "Initialisation impossible",
                    Content = new TextBlock
                    {
                        Text = "EyeChat n’a pas pu terminer son initialisation. " +
                               $"Le diagnostic a été enregistré dans {Logger.LogPath} (code CLI28).",
                        TextWrapping = TextWrapping.Wrap
                    },
                    CloseButtonText = "Fermer",
                    XamlRoot = xamlRoot
                };
                await dialog.ShowAsync();
            }
            catch (Exception ex)
            {
                // A dialog may already be closing when initialization fails. Logging the
                // secondary error is safer than allowing an async event handler to crash.
                Logger.LogException("[App] Initialization error dialog failed", ex, "CLI29");
            }
        }

        private async Task<bool> PromptForInitialConfigurationAsync(XamlRoot xamlRoot, MachineConfig machine)
        {
            var serverConfiguration = await FindAndLoadServerConfigurationAsync();
            if (serverConfiguration is not null)
                return await ApplyDeploymentConfigurationAsync(xamlRoot, machine, serverConfiguration, publishToServer: false);

            var welcome = new ContentDialog
            {
                Title = "Première configuration d’EyeChat",
                Content = new TextBlock
                {
                    Text = "Voulez-vous commencer à zéro ou importer une configuration préparée sur un autre ordinateur ?",
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = "Importer un fichier",
                CloseButtonText = "Commencer à zéro",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = xamlRoot
            };

            if (await welcome.ShowAsync() != ContentDialogResult.Primary)
                return false;

            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".eyechatsetup");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(MainWindow));
            var file = await picker.PickSingleFileAsync();
            if (file is null)
                return false;

            if (!await AdministrativeAccess.RequestPasswordAsync(xamlRoot))
                return false;

            try
            {
                var configuration = JsonConvert.DeserializeObject<DeploymentConfiguration>(await FileIO.ReadTextAsync(file));
                if (configuration is null)
                    throw new InvalidDataException("Le fichier de configuration est invalide.");

                return await ApplyDeploymentConfigurationAsync(xamlRoot, machine, configuration, publishToServer: true);
            }
            catch (Exception ex)
            {
                var error = new ContentDialog
                {
                    Title = "Import impossible",
                    Content = new TextBlock { Text = ex.Message, TextWrapping = TextWrapping.Wrap },
                    CloseButtonText = "OK",
                    XamlRoot = xamlRoot
                };
                await error.ShowAsync();
                return false;
            }
        }

        private async Task<DeploymentConfiguration?> FindAndLoadServerConfigurationAsync()
        {
            var address = ChatService.ServerAddress;
            var configuration = await TryLoadServerConfigurationAsync(address);
            if (configuration.Found)
                return configuration.Configuration;

            var detected = await NetworkScanner.FindServerAsync();
            if (!string.IsNullOrWhiteSpace(detected))
            {
                address = detected;
                ChatService.ServerAddress = address;
                ConnectionConfig.SaveServerAddress(address);
            }

            if (string.IsNullOrWhiteSpace(address))
                return null;

            configuration = await TryLoadServerConfigurationAsync(address);
            return configuration.Configuration;
        }

        private static async Task<(bool Found, DeploymentConfiguration? Configuration)> TryLoadServerConfigurationAsync(
            string? address)
        {
            if (string.IsNullOrWhiteSpace(address))
                return (false, null);

            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                using var request = new HttpRequestMessage(HttpMethod.Get, $"{address.TrimEnd('/')}/api/configuration");
                var stationKey = ConnectionConfig.LoadStationKey();
                if (stationKey != null)
                    request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", stationKey);
                using var response = await http.SendAsync(request);
                if (response.StatusCode == System.Net.HttpStatusCode.NoContent)
                    return (true, null);
                response.EnsureSuccessStatusCode();
                return (true, JsonConvert.DeserializeObject<DeploymentConfiguration>(
                    await response.Content.ReadAsStringAsync()));
            }
            catch (Exception ex)
            {
                Logger.LogException("[App] Lecture de la configuration du serveur impossible", ex, "CLI30");
                return (false, null);
            }
        }

        private async Task<bool> ApplyDeploymentConfigurationAsync(
            XamlRoot xamlRoot,
            MachineConfig machine,
            DeploymentConfiguration configuration,
            bool publishToServer)
        {
            try
            {
                var users = configuration.Users?
                    .Where(user => !string.IsNullOrWhiteSpace(user.Username))
                    .GroupBy(user => user.Username, StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.First())
                    .ToList() ?? new List<UserInfo>();
                var workstations = configuration.Workstations?
                    .Where(item => !string.IsNullOrWhiteSpace(item.Name))
                    .ToList() ?? new List<DeploymentWorkstation>();

                if (users.Count == 0 || workstations.Count == 0)
                    throw new InvalidDataException("Le fichier doit contenir au moins un utilisateur et un poste.");

                var workstationName = await PromptForListSelectionAsync(
                    xamlRoot, "Choisir ce poste", "Poste", workstations.Select(item => item.Name).ToList());
                if (string.IsNullOrWhiteSpace(workstationName))
                    return false;

                var defaultUser = await PromptForListSelectionAsync(
                    xamlRoot, "Choisir l’utilisateur par défaut", "Utilisateur", users.Select(user => user.Username).ToList());
                if (string.IsNullOrWhiteSpace(defaultUser))
                    return false;

                var workstation = workstations.First(item =>
                    string.Equals(item.Name, workstationName, StringComparison.OrdinalIgnoreCase));
                var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EyeChat");
                Directory.CreateDirectory(folder);
                foreach (var user in users.Where(user => string.IsNullOrWhiteSpace(user.Avatar)))
                    user.Avatar = UserInfo.DefaultAvatar;

                await File.WriteAllTextAsync(Path.Combine(folder, "users.json"),
                    JsonConvert.SerializeObject(users, Formatting.Indented));

                foreach (var user in users)
                {
                    var safeName = AppSettings.SanitizeUserNameForFile(user.Username);
                    if (string.IsNullOrWhiteSpace(safeName))
                        continue;
                    var settings = configuration.UserSettings?
                        .FirstOrDefault(entry => string.Equals(entry.Key, user.Username, StringComparison.OrdinalIgnoreCase))
                        .Value;
                    await File.WriteAllTextAsync(
                        Path.Combine(folder, $"{safeName}_settings.json"),
                        NormalizeImportedUserSettings(settings, user.Username));
                }

                ExamOption.Save(new ObservableCollection<ExamOption>(configuration.Exams ?? new List<ExamOption>()));
                RoomList.Save(new ObservableCollection<string>(configuration.Rooms ?? new List<string>()));

                machine.WorkstationName = workstation.Name;
                machine.DefaultUser = defaultUser;
                machine.LastUser = defaultUser;
                machine.ConnectLastUser = false;
                machine.ShiftF9Exam = workstation.ShiftF9Exam;
                machine.CtrlF9Exam = workstation.CtrlF9Exam;
                machine.ShiftF10Exam = workstation.ShiftF10Exam;
                machine.CtrlF10Exam = workstation.CtrlF10Exam;
                machine.ShiftF11Exam = workstation.ShiftF11Exam;
                machine.CtrlF11Exam = workstation.CtrlF11Exam;
                machine.ShiftF12Exam = workstation.ShiftF12Exam;
                machine.CtrlF12Exam = workstation.CtrlF12Exam;
                MachineConfig.Save(machine);
                if (publishToServer)
                {
                    _pendingImportedConfiguration = configuration;
                    _pendingImportedConfigurationPassword = AdministrativeAccess.ApplicationPassword;
                }
                return true;
            }
            catch (Exception ex)
            {
                var error = new ContentDialog
                {
                    Title = "Import impossible",
                    Content = new TextBlock { Text = ex.Message, TextWrapping = TextWrapping.Wrap },
                    CloseButtonText = "OK",
                    XamlRoot = xamlRoot
                };
                await error.ShowAsync();
                return false;
            }
        }

        private static string NormalizeImportedUserSettings(string? settings, string username)
        {
            var document = string.IsNullOrWhiteSpace(settings)
                ? new JObject()
                : JObject.Parse(settings);

            if (string.IsNullOrWhiteSpace(document.Value<string>("Avatar")))
                document["Avatar"] = UserInfo.DefaultAvatar;

            if (string.IsNullOrWhiteSpace(document.Value<string>("SelectedUser")))
                document["SelectedUser"] = username;

            return document.ToString(Formatting.Indented);
        }

        private static async Task<string?> PromptForListSelectionAsync(
            XamlRoot xamlRoot, string title, string placeholder, IReadOnlyList<string> values)
        {
            var combo = new ComboBox
            {
                ItemsSource = values,
                PlaceholderText = placeholder,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            var dialog = new ContentDialog
            {
                Title = title,
                Content = combo,
                PrimaryButtonText = "Continuer",
                CloseButtonText = "Annuler",
                IsPrimaryButtonEnabled = false,
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = xamlRoot
            };
            combo.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = combo.SelectedItem is string;
            return await dialog.ShowAsync() == ContentDialogResult.Primary
                ? combo.SelectedItem as string
                : null;
        }

        private void RegisterActivityHandlers(FrameworkElement root)
        {
            root.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnUserActivity), true);
            root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnUserActivity), true);
            root.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnUserActivity), true);
            root.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(OnUserActivity), true);
        }

        private void OnUserActivity(object sender, RoutedEventArgs e)
        {
            ChatService.ReportUserActivity();
        }

        public void RefreshAgendaTimer()
        {
            var machine = MachineConfig.Load();
            var dispatcher = MainWindow?.DispatcherQueue ?? DispatcherQueue.GetForCurrentThread();
            if (dispatcher == null)
            {
                return;
            }

            if (!machine.AgendaModeEnabled || !machine.AutoSwitchEnabled)
            {
                void StopTimer() => _agendaTimer?.Stop();
                if (dispatcher.HasThreadAccess)
                {
                    StopTimer();
                }
                else
                {
                    dispatcher.TryEnqueue(StopTimer);
                }

                return;
            }

            void StartTimer()
            {
                if (_agendaTimer == null)
                {
                    _agendaTimer = dispatcher.CreateTimer();
                    _agendaTimer.Interval = TimeSpan.FromMinutes(1);
                    _agendaTimer.Tick += AgendaTimer_Tick;
                }

                _agendaTimer.Start();
            }

            if (dispatcher.HasThreadAccess)
            {
                StartTimer();
            }
            else
            {
                dispatcher.TryEnqueue(StartTimer);
            }
        }

        private async void AgendaTimer_Tick(DispatcherQueueTimer sender, object args)
        {
            await ApplyAgendaSwitchAsync();
        }

        private async Task ApplyAgendaSwitchAsync()
        {
            if (_agendaSwitchInProgress)
            {
                return;
            }

            var machine = MachineConfig.Load();
            if (!machine.AgendaModeEnabled || !machine.AutoSwitchEnabled)
            {
                _agendaTimer?.Stop();
                return;
            }

            var scheduledUser = machine.GetAgendaUser(DateTime.Now);
            if (string.IsNullOrWhiteSpace(scheduledUser))
            {
                return;
            }

            if (string.Equals(scheduledUser, UserName, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _agendaSwitchInProgress = true;
            try
            {
                await ChangeUserAsync(scheduledUser);
            }
            finally
            {
                _agendaSwitchInProgress = false;
            }
        }

        private static async Task<string?> PromptForUsernameAsync(XamlRoot xamlRoot)
        {
            while (true)
            {
                var userDialog = new ContentDialog
                {
                    Title = "Nom d'utilisateur",
                    PrimaryButtonText = "Valider",
                    XamlRoot = xamlRoot,
                    DefaultButton = ContentDialogButton.Primary
                };

                var userBox = new TextBox();
                userDialog.Content = userBox;
                userDialog.IsPrimaryButtonEnabled = false;

                userBox.TextChanged += (_, __) =>
                {
                    userDialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(userBox.Text);
                };

                var userResult = await userDialog.ShowAsync();
                if (userResult != ContentDialogResult.Primary)
                    return null;

                var username = userBox.Text.Trim();
                if (!string.IsNullOrWhiteSpace(username))
                    return username;
            }
        }

        public async Task<string?> PromptForAccountSelectionAsync()
        {
            if (MainWindow?.Content is not FrameworkElement root)
                return null;

            var appFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EyeChat");
            Directory.CreateDirectory(appFolder);
            var settingsFiles = Directory.GetFiles(appFolder, "*_settings.json");
            var users = settingsFiles
                .Select(f => Path.GetFileNameWithoutExtension(f)?.Replace("_settings", string.Empty) ?? string.Empty)
                .Select(AppSettings.SanitizeUserNameForFile)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var dialog = new ContentDialog
            {
                Title = "Choisir l'utilisateur",
                PrimaryButtonText = "OK",
                CloseButtonText = "Annuler",
                XamlRoot = root.XamlRoot
            };

            var stack = new StackPanel { Spacing = 10 };
            var combo = new ComboBox { ItemsSource = users, PlaceholderText = "Utilisateur" };
            var newBox = new TextBox { PlaceholderText = "Nouvel utilisateur" };
            stack.Children.Add(combo);
            stack.Children.Add(newBox);
            dialog.Content = stack;

            var result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary)
                return null;

            var name = !string.IsNullOrWhiteSpace(newBox.Text)
                ? newBox.Text.Trim()
                : combo.SelectedItem as string;

            return string.IsNullOrWhiteSpace(name) ? null : name;
        }

        public static void ApplySavedAppearance(FrameworkElement root)
        {
            var theme = AppSettings.Get("AppTheme", "Dark");
            if (Enum.TryParse<ApplicationTheme>(theme, out var appTheme))
            {
                root.RequestedTheme =
                    appTheme == ApplicationTheme.Dark ? ElementTheme.Dark : ElementTheme.Light;
            }

            var colors = AppSettings.GetObject<AppColorSettings>("Colors");

            var titleBar = root.FindName("AppTitleBar") as Grid;
            var nav = root.FindName("nvSample") as NavigationView;
            var titleText = root.FindName("TitleBarTextBlock") as TextBlock;
            if (root.FindName("PersonPic") is PersonPicture pic)
            {
                var initials = AppSettings.Get("Initials", string.Empty);
                if (string.IsNullOrWhiteSpace(initials))
                {
                    initials = string.Concat(App.UserName.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                        .Select(s => char.ToUpperInvariant(s[0])));
                }
                pic.Initials = initials;

            }

            AppearanceSettingsPage.ApplyColors(colors, titleBar, nav, titleText);
        }

        private void ChatService_OnMessageReceived(ChatMessageModel chat)
        {
            if (MainWindow is not MainWindow mw)
                return;

            bool isForeground = WindowHelper.IsForeground(mw);
            bool isChat = mw.IsChatPageActive;

            if (!isForeground)
            {
                mw.DispatcherQueue.TryEnqueue(() =>
                {
                    mw.ShowChatPage();
                    mw.ShowOnTopWithoutFocus(); // devant, mais le clavier reste dans StudioV
                    mw.ScrollMessagesToEnd();
                });
            }
            else if (mw.IsTopMost)
            {
                if (isChat)
                {
                    mw.DispatcherQueue.TryEnqueue(mw.ScrollMessagesToEnd);
                }
                else
                {
                    mw.DispatcherQueue.TryEnqueue(() => ShowNotification(chat));
                }
            }
            else
            {
                if (isChat)
                {
                    mw.DispatcherQueue.TryEnqueue(mw.ScrollMessagesToEnd);
                }
                else
                {
                    mw.DispatcherQueue.TryEnqueue(() => ShowNotification(chat));
                }
            }
        }

        // Appelé sur le fil de l'interface (SignalRService passe par le Dispatcher).
        private static void ChatService_OnNewPatient(Patient patient)
        {
            var enabled = AppSettings.Get(PatientNotification.SettingKey, "True") != "False";
            if (!PatientNotification.ShouldNotify(patient.Examinator, UserName, enabled))
                return;
            try
            {
                var (header, name, details) = PatientNotification.Build(patient.Title, patient.LastName, patient.FirstName,
                    patient.Exams, patient.Eye, patient.Position, patient.Examinator);
                var builder = new AppNotificationBuilder().AddText(header).AddText(name);
                if (details.Length > 0)
                    builder.AddText(details);
                Notifications.Show(builder.BuildNotification(), "Nouveau patient");
            }
            catch (Exception ex)
            {
                Logger.LogException("[App] New patient notification failed", ex);
            }
        }

        private static void ShowNotification(ChatMessageModel chat)
        {
            try
            {
                var notification = new AppNotificationBuilder()
                    .AddText("EyeChat")
                    .AddText($"{chat.Sender}: {chat.Content}")
                    .BuildNotification();

                Notifications.Show(notification, "Message reçu");
            }
            catch (Exception ex)
            {
                Logger.LogException("[App] ShowNotification failed", ex, "CLI13");
            }
        }

        private async Task SyncUserSettingsAsync(FrameworkElement root)
        {
            try
            {
                var json = await ChatService.GetUserSettingsAsync(App.UserName);
                if (!string.IsNullOrWhiteSpace(json))
                {
                    var avatarBefore = AppSettings.Get("Avatar", UserInfo.DefaultAvatar);
                    AppSettings.Import(json);
                    ApplySavedAppearance(root);
                    // Le poste s'est annoncé avec son ancien avatar ; si les réglages du serveur en donnent un autre (avatars remis à
                    // zéro, ou changés sur un autre poste), on le renvoie pour que tous les postes voient le bon.
                    var avatarAfter = AppSettings.Get("Avatar", UserInfo.DefaultAvatar);
                    if (!string.Equals(avatarBefore, avatarAfter, StringComparison.Ordinal))
                        await ChatService.UpdateAvatarAsync(avatarAfter);
                }
                else
                {
                    var local = AppSettings.Export();
                    if (!string.IsNullOrWhiteSpace(local))
                        await ChatService.SaveUserSettingsAsync(App.UserName, local);
                }
            }
            catch (Exception ex)
            {
                Logger.LogException("[App] SyncUserSettingsAsync failed", ex, "CLI14");
            }
        }

        private async Task DownloadMissingUserSettingsAsync()
        {
            try
            {
                var appFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EyeChat");
                Directory.CreateDirectory(appFolder);
                var localUsers = Directory.GetFiles(appFolder, "*_settings.json")
                    .Select(f => Path.GetFileNameWithoutExtension(f)?.Replace("_settings", string.Empty) ?? string.Empty)
                    .Select(AppSettings.SanitizeUserNameForFile)
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .ToList();
                var missing = await ChatService.GetMissingUserSettingsAsync(localUsers);
                foreach (var kvp in missing)
                {
                    var sanitized = AppSettings.SanitizeUserNameForFile(kvp.Key ?? string.Empty);
                    if (string.IsNullOrWhiteSpace(sanitized))
                    {
                        continue;
                    }

                    var path = Path.Combine(appFolder, $"{sanitized}_settings.json");
                    File.WriteAllText(path, kvp.Value);
                }
            }
            catch (Exception ex)
            {
                Logger.LogException("[App] DownloadMissingUserSettingsAsync failed", ex, "CLI15");
            }
        }

        public async Task ChangeUserAsync(string username)
        {
            if (MainWindow?.Content is not FrameworkElement root)
                return;

            try
            {
                await ChatService.DisconnectAsync();
            }
            catch (Exception ex)
            {
                Logger.LogException("[App] ChangeUserAsync.DisconnectAsync failed", ex, "CLI16");
            }

            ChatService.ClearLocalData();

            UserName = username;
            AppSettings.Reload();
            ApplySavedAppearance(root);
            AppSettings.CurrentSelectedUser = new UserInfo
            {
                Username = username,
                Avatar = AppSettings.Get("Avatar", "ms-appx:///Assets/utilisateur.png")
            };

            var machine = MachineConfig.Load();
            machine.LastUser = username;
            MachineConfig.Save(machine);

            await ChatService.InitializeAsync();
            await SyncUserSettingsAsync(root);
            await DownloadMissingUserSettingsAsync();

            if (MainWindow is MainWindow mw)
            {
                var chat = mw.ShowChatPage();
                chat?.RefreshUsername();
                mw.SetAccountState(true);
                mw.RefreshAgendaSwitchState();
            }

            RefreshAgendaTimer();
        }

        public async Task LogoutAsync()
        {
            try
            {
                await ChatService.DisconnectAsync();
            }
            catch (Exception ex)
            {
                Logger.LogException("LogoutAsync.DisconnectAsync failed", ex, "CLI09");
            }

            ChatService.ClearLocalData();

            if (MainWindow is MainWindow mw)
            {
                mw.SetAccountState(false);
            }
        }

        private Window? m_window;

        private void App_UnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
        {
            // Never inspect Window.Content/XamlRoot or create a XAML dialog while WinUI is reporting
            // a native fault. That can synchronously re-enter this handler until the stack overflows.
            _uiErrorReporter.Report(
                log: () =>
                {
                    if (e.Exception is Exception ex)
                        Logger.LogException("Unhandled UI exception", ex, "CLI01");
                    else
                        Logger.Log("Unhandled UI exception without an Exception instance.");
                },
                markHandled: () => e.Handled = true,
                enqueue: callback => _uiErrorDispatcher?.TryEnqueue(() => callback()) == true,
                notify: () => MessageBox(IntPtr.Zero,
                    "Une erreur est survenue. Le diagnostic initial a été enregistré dans les données locales (code CLI01).",
                    "Erreur EyeChat", 0x00000010));
        }

        private void CurrentDomain_UnhandledException(object? sender, System.UnhandledExceptionEventArgs e)
        {
            if (e.ExceptionObject is Exception ex)
            {
                Logger.LogException("AppDomain unhandled exception", ex, "CLI02");
            }
            else
            {
                Logger.Log($"AppDomain unhandled exception object: {e.ExceptionObject}");
            }
        }

        private void TaskScheduler_UnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            Logger.LogException("Unobserved task exception", e.Exception, "CLI03");
            e.SetObserved();
        }
    }
}
