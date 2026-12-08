using Client.Models;
using Client.Helpers;
using Client;
using Microsoft.AspNetCore.SignalR.Client;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.Chat;
using Microsoft.VisualBasic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Microsoft.Windows.AppNotifications.Builder;
using Microsoft.Windows.AppNotifications;
using Client.Pages;
using System.IO;
using System.Runtime.InteropServices;

namespace Client.Services
{
    public class SignalRService
    {
        public HubConnection? Connection { get; private set; }
        private DispatcherQueue? _dispatcher;
        private DispatcherQueueTimer? _holdTimeUpdateTimer;
        private int _pickupAlertThresholdMinutes;
        public AppointmentSearchConfig? AppointmentConfig { get; private set; }

        public DispatcherQueue? Dispatcher
        {
            get => _dispatcher;
            set
            {
                if (_dispatcher == value)
                {
                    return;
                }

                _dispatcher = value;
                InitializeHoldTimeTimer();
            }
        }
        public ObservableCollection<UserInfo> ConnectedUsers { get; } = new();
        public ObservableCollection<Patient> Patients { get; } = new();
        public ObservableCollection<object> Messages { get; } = new();
        public string RoomName { get; set; } = string.Empty;

        private HubConnection? GetActiveConnection()
            => Connection is { State: HubConnectionState.Connected } connection ? connection : null;

        private HubConnection GetRequiredConnection()
            => GetActiveConnection() ?? throw new InvalidOperationException("Connexion SignalR non établie.");

        /// <summary>Connexion au hub pour l'historique SMS/mail, partagé sur le serveur ; message clair si le serveur n'est pas joignable.</summary>
        public HubConnection GetSmsMailHistoryConnection()
            => GetActiveConnection() ?? throw new InvalidOperationException(
                "Serveur EyeChat non connecté : l'historique des SMS et mails, commun à tous les postes, est sur le serveur. Réessayez une fois la connexion rétablie.");

        private bool TryGetActiveConnection([NotNullWhen(true)] out HubConnection? connection)
        {
            connection = GetActiveConnection();
            return connection is not null;
        }

        private bool _initialized;
        private bool _historyLoaded;
        private string _username = string.Empty;
        private string _avatar = string.Empty;
        private string _color = string.Empty;
        private List<UserInfo> _lastServerUserList = new();
        private Timer? _reconnectTimer;
        private Timer? _reconnectCountdownTimer;
        private int _reconnectCountdown;
        private Timer? _idleTimer;
        private TimeSpan _idleThreshold = TimeSpan.FromMinutes(3);
        private bool _isAway;
        public event Action<int>? ReconnectCountdownChanged;
        private bool _isConnecting;
        public bool EnableReconnect { get; set; } = true;
        private readonly Dictionary<string, ContentDialog> _loginConflictDialogs = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DispatcherQueueTimer> _loginConflictTimers = new(StringComparer.OrdinalIgnoreCase);

        public bool IsHistoryLoaded => _historyLoaded;
        public IReadOnlyList<UserInfo> KnownUsers => _lastServerUserList;

        private string _serverAddress = string.Empty;
        public string ServerAddress
        {
            get => _serverAddress;
            set => _serverAddress = NormalizeServerAddress(value);
        }

        public int PickupAlertThresholdMinutes
        {
            get => _pickupAlertThresholdMinutes;
            set
            {
                var normalized = Math.Max(0, value);
                if (_pickupAlertThresholdMinutes == normalized)
                {
                    return;
                }

                _pickupAlertThresholdMinutes = normalized;
                RefreshAllPatientHoldTimes();
            }
        }

        public SignalRService()
        {
            var cfg = ConnectionConfig.Load();
            ServerAddress = cfg.ServerAddress;
            var machine = MachineConfig.Load();
            RoomName = machine.RoomName;
            PickupAlertThresholdMinutes = machine.PickupAlertThresholdMinutes;
            AppSettings.SettingsChanged += OnSettingsChanged;
        }

        private static string GetLocalDataFolderPath()
            => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EyeChat");

        private static string GetLocalUsersFilePath(bool ensureDirectory)
        {
            var folder = GetLocalDataFolderPath();
            if (ensureDirectory && !Directory.Exists(folder))
                Directory.CreateDirectory(folder);
            return Path.Combine(folder, "users.json");
        }

        private static string GetUserSettingsFilePath(string username)
        {
            var safeName = AppSettings.SanitizeUserNameForFile(username ?? string.Empty);
            if (string.IsNullOrEmpty(safeName))
                throw new ArgumentException("Le nom d'utilisateur est invalide.", nameof(username));

            return Path.Combine(GetLocalDataFolderPath(), $"{safeName}_settings.json");
        }

        private static async Task WriteUsersToDiskAsync(IEnumerable<UserInfo> users)
        {
            var path = GetLocalUsersFilePath(true);
            var json = JsonConvert.SerializeObject(users, Formatting.Indented);
            await Task.Run(() => SafeFile.WriteAllText(path, json));
        }

        private static bool IsProtectedUser(string username)
            => string.Equals(username, "A Tous", StringComparison.OrdinalIgnoreCase)
               || string.Equals(username, "Secrétariat", StringComparison.OrdinalIgnoreCase)
               || string.Equals(username, UserInfo.IdeasUser, StringComparison.OrdinalIgnoreCase);

        private void OnSettingsChanged()
        {
            if (Dispatcher is DispatcherQueue dispatcher && !dispatcher.HasThreadAccess)
            {
                dispatcher.TryEnqueue(RefreshUserAccentColors);
            }
            else
            {
                RefreshUserAccentColors();
            }
        }

        private void RefreshUserAccentColors()
        {
            foreach (var user in ConnectedUsers)
            {
                user.RefreshAccentAwareColor();
            }
        }

        private void InitializeHoldTimeTimer()
        {
            if (_holdTimeUpdateTimer is { } existing)
            {
                existing.Tick -= HoldTimeTimer_Tick;
                existing.Stop();
            }

            if (_dispatcher is null)
            {
                _holdTimeUpdateTimer = null;
                return;
            }

            var timer = _dispatcher.CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(30);
            timer.IsRepeating = true;
            timer.Tick += HoldTimeTimer_Tick;
            timer.Start();
            _holdTimeUpdateTimer = timer;

            RefreshAllPatientHoldTimes();
        }

        private void HoldTimeTimer_Tick(DispatcherQueueTimer sender, object args)
        {
            RefreshAllPatientHoldTimes();
            if (DateTime.Today != _patientsDay) _ = ReloadPatientsForNewDayAsync();
        }

        /// <summary>Jour de la liste des patients affichée : au changement de jour, celle de la veille est remplacée.</summary>
        private DateTime _patientsDay = DateTime.Today;

        /// <summary>
        /// Poste resté ouvert après minuit : les patients de la veille sont retirés tout de suite (même sans serveur),
        /// puis la liste du jour est relue sur le serveur, qui ne renvoie que les patients du jour.
        /// </summary>
        private async Task ReloadPatientsForNewDayAsync()
        {
            var today = DateTime.Today;
            _patientsDay = today;
            try
            {
                foreach (var old in Patients.Where(p => p.HoldTime.Date != today).ToList())
                    Patients.Remove(old);
                if (!TryGetActiveConnection(out _)) return;
                var patients = await GetPatientsAsync();
                void Replace()
                {
                    Patients.Clear();
                    foreach (var p in patients)
                    {
                        PreparePatient(p);
                        Patients.Add(p);
                    }
                }
                if (Dispatcher is DispatcherQueue dispatcher && !dispatcher.HasThreadAccess) dispatcher.TryEnqueue(Replace);
                else Replace();
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur rechargement des patients au changement de jour", ex);
            }
        }

        // Patients déjà signalés (une alerte par patient et par jour), pour l'alerte de prise en charge.
        private readonly HashSet<string> _pickupAlerted = new();
        private DateTime _pickupAlertedDay = DateTime.Today;

        private void RefreshAllPatientHoldTimes()
        {
            if (_pickupAlertedDay != DateTime.Today) { _pickupAlerted.Clear(); _pickupAlertedDay = DateTime.Today; }
            var overdue = new List<Patient>();
            foreach (var patient in Patients.ToList())
            {
                patient.RefreshHoldTimeInfo(_pickupAlertThresholdMinutes);
                if (patient.RequiresPickupAttention && !patient.IsArchived && _pickupAlerted.Add(patient.Id)
                    && (string.IsNullOrWhiteSpace(RoomName) || string.IsNullOrWhiteSpace(patient.Position)
                        || string.Equals(patient.Position, RoomName, StringComparison.OrdinalIgnoreCase)))
                    overdue.Add(patient);
            }
            if (overdue.Count > 0) ShowPickupAlert(overdue);
        }

        /// <summary>
        /// Alerte de prise en charge : notification Windows quand un patient de la salle de ce poste attend depuis plus que le seuil
        /// (une fois par patient). Avant, seul un « ⚠️ » apparaissait dans la liste, souvent sans qu'on la regarde.
        /// </summary>
        private void ShowPickupAlert(List<Patient> overdue)
        {
            try
            {
                var lines = overdue.Take(4).Select(p =>
                {
                    var minutes = (int)Math.Max(0, (DateTime.Now - p.HoldTime).TotalMinutes);
                    return $"{p.FirstName} {p.LastName}".Trim() + (string.IsNullOrWhiteSpace(p.Exams) ? "" : $" ({p.Exams})") + $" : {minutes} min";
                }).ToList();
                if (overdue.Count > 4) lines.Add($"et {overdue.Count - 4} autre(s)");
                var notification = new Microsoft.Windows.AppNotifications.Builder.AppNotificationBuilder()
                    .AddText(overdue.Count > 1 ? $"{overdue.Count} patients attendent leur prise en charge" : "Patient en attente de prise en charge")
                    .AddText(string.Join("\n", lines))
                    .SetScenario(Microsoft.Windows.AppNotifications.Builder.AppNotificationScenario.Reminder)
                    .AddButton(new Microsoft.Windows.AppNotifications.Builder.AppNotificationButton("Ouvrir EyeChat").AddArgument("action", "open"))
                    .BuildNotification();
                Notifications.Show(notification, "Alerte de prise en charge");
                Telemetry.Usage("prise-en-charge.alerte", overdue.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            catch (Exception ex) { Logger.LogException("[SignalRService] Alerte de prise en charge", ex); }
        }

        public void RefreshPatientHoldTimeInfo(Patient? patient)
        {
            patient?.RefreshHoldTimeInfo(_pickupAlertThresholdMinutes);
        }

        private void PreparePatient(Patient? patient)
        {
            if (patient is null)
            {
                return;
            }

            patient.RefreshHoldTimeInfo(_pickupAlertThresholdMinutes);
        }

        public event Action<ChatMessageModel>? OnMessageReceived;
        public event Func<string, string, Task>? OnCallReceived;
        public event Action<Patient>? OnNewPatient;
        public event Action<string>? OnPatientRemoved;
        public event Action<Patient>? OnPatientUpdated;
        public event Action<IEnumerable<ExamOption>>? ExamOptionsUpdated;
        public event Action<IEnumerable<string>>? RoomsUpdated;

        private static readonly JsonSerializerSettings CamelCaseSettings = new()
        {
            ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver()
        };

        private static string NormalizeServerAddress(string address)
        {
            if (string.IsNullOrWhiteSpace(address))
                return string.Empty;

            address = address.Trim();

            if (!address.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !address.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                address = "http://" + address;
            }

            return address.TrimEnd('/');
        }

        private string ToServerAvatar(string avatar)
        {
            if (string.IsNullOrWhiteSpace(avatar))
                return avatar;
            try
            {
                var serverUri = new Uri(ServerAddress);
                var uri = new Uri(avatar, UriKind.RelativeOrAbsolute);
                if (uri.IsAbsoluteUri)
                {
                    if (string.Equals(uri.Scheme, "ms-appx", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(uri.Scheme, "ms-appdata", StringComparison.OrdinalIgnoreCase))
                        return avatar;

                    if (uri.Host == serverUri.Host && uri.Port == serverUri.Port)
                        return uri.PathAndQuery;
                }
            }
            catch
            {
            }
            return avatar;
        }

        private string ToClientAvatar(string? avatar)
        {
            if (string.IsNullOrWhiteSpace(avatar))
                return UserInfo.DefaultAvatar;
            if (Uri.TryCreate(avatar, UriKind.RelativeOrAbsolute, out var uri))
            {
                if (!uri.IsAbsoluteUri && avatar.StartsWith("/"))
                    return $"{ServerAddress}{avatar}";
            }
            return avatar ?? UserInfo.DefaultAvatar;
        }

        public async Task InitializeAsync()
        {
            if (_initialized)
                return;

            _initialized = true;

            if (string.IsNullOrWhiteSpace(ServerAddress) || ServerAddress.Contains("localhost"))
            {
                var detected = await NetworkScanner.FindServerAsync();
                if (!string.IsNullOrEmpty(detected))
                {
                    ServerAddress = detected;
                    ConnectionConfig.SaveServerAddress(ServerAddress);
                }
                else if (ServerAddress.Contains("localhost"))
                {
                    ServerAddress = string.Empty;
                }
            }

            if (string.IsNullOrWhiteSpace(ServerAddress))
                return;

            var cachedUsers = await LoadUsersFromDiskAsync();
            foreach (var user in cachedUsers)
            {
                user.IsOnline = false;
                user.Rooms.Clear();
                user.Avatar = ToClientAvatar(user.Avatar);
                ConnectedUsers.Add(user);
            }
            UpdateSpecialUsers();

            var color = AppSettings.Get("ColorUserName", "Black");
            var avatar = AppSettings.Get("Avatar", "ms-appx:///Assets/utilisateur.png");
            await ConnectAsync(App.UserName, avatar, RoomName, color);


            var serverUsers = await GetAllUsersAsync();
            if (serverUsers.Count > 0)
            {
                var processed = serverUsers.Select(u =>
                {
                    u.Avatar = ToClientAvatar(u.Avatar);
                    return u;
                }).ToList();
                var finalList = await BuildUserListWithGroupsAsync(processed);
                ConnectedUsers.Clear();
                foreach (var u in finalList)
                    ConnectedUsers.Add(u);
                UpdateSpecialUsers();
                await SaveUsersToDiskAsync();
            }

            Messages.Clear();
            Messages.Add(new LoadMorePlaceholder());

            var cached = await LoadTodayMessagesFromDiskAsync();
            foreach (var msg in cached)
            {
                msg.Avatar = ToClientAvatar(msg.Avatar);
                Messages.Add(msg);
            }

            var result = await LoadTodayMessagesAsync(App.UserName);
            if (result.Success)
            {
                foreach (var item in Messages.OfType<ChatMessageModel>().ToList())
                    Messages.Remove(item);
                foreach (var msg in result.Value ?? new List<ChatMessageModel>())
                    Messages.Add(msg);

                _historyLoaded = true;
                await SaveTodayMessagesToDiskAsync();
            }
            var patients = await GetPatientsAsync();
            Patients.Clear();
            foreach (var p in patients)
            {
                PreparePatient(p);
                Patients.Add(p);
            }
            _patientsDay = DateTime.Today;

            await SyncServerConfigurationAsync();
            await ReportClientVersionAsync();
        }

        // ---------- Version du poste ----------

        /// <summary>Un post-it du jour a été modifié sur un autre poste (patients concernés).</summary>
        public event Action<List<int>>? DayPostItChanged;

        /// <summary>Le résumé EyeChat d'un patient a été modifié sur un autre poste.</summary>
        public event Action<int>? ResumeChanged;

        /// <summary>Les avatars ont été remis par défaut depuis l'administration du serveur.</summary>
        public event Action? AvatarsReset;

        /// <summary>Réglages de ce poste décidés par le serveur (post-it du jour), à la connexion et à chaque changement.</summary>
        public event Action<EyeChat.SmsMail.WorkstationPolicy>? WorkstationPolicyReceived;

        /// <summary>Une version plus récente existe (autre poste ou dossier des mises à jour) : la fenêtre affiche un bandeau.</summary>
        public event EventHandler<ClientUpdateNotice>? UpdateAvailable;

        /// <summary>Version installée de ce poste (paquet MSIX), ou celle du programme hors paquet.</summary>
        public static string CurrentVersion()
        {
            try
            {
                var v = Windows.ApplicationModel.Package.Current.Id.Version;
                return $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}";
            }
            catch (Exception)
            {
                return typeof(SignalRService).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";
            }
        }

        private async Task ReportClientVersionAsync()
        {
            if (!TryGetActiveConnection(out var connection)) return;
            try
            {
                var info = await connection.InvokeAsync<EyeChat.ClientUpdate.ClientUpdateInfo>("ReportClientVersion", CurrentVersion(), Environment.MachineName);
                _lastUpdateInfo = info;
                await CheckUpdateAsync(info);
                // Le poste revérifie lui-même le dossier des mises à jour toutes les 30 minutes (paquet déposé pendant la journée,
                // même si le serveur ne voit pas le partage réseau).
                _updateRecheck ??= new System.Threading.Timer(_ =>
                {
                    if (_lastUpdateInfo is { } last) _ = CheckUpdateSafeAsync(last);
                }, null, TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(30));
            }
            catch (Exception ex)
            {
                // Serveur d'une version précédente, ou dossier réseau inaccessible : pas de bandeau, rien d'autre ne change.
                Logger.LogException("[SignalRService] Vérification de version", ex);
            }
        }

        private EyeChat.ClientUpdate.ClientUpdateInfo? _lastUpdateInfo;
        private System.Threading.Timer? _updateRecheck;
        /// <summary>Version déjà annoncée par le bandeau : il n'est pas réaffiché à chaque vérification.</summary>
        private string _notifiedVersion = "";

        private async Task CheckUpdateSafeAsync(EyeChat.ClientUpdate.ClientUpdateInfo info)
        {
            try { await CheckUpdateAsync(info); }
            catch (Exception ex) { Logger.LogException("[SignalRService] Vérification périodique de version", ex); }
        }

        /// <summary>Compare la version de ce poste à celle du serveur et au paquet le plus récent du dossier des mises à jour (lu par le poste).</summary>
        private async Task CheckUpdateAsync(EyeChat.ClientUpdate.ClientUpdateInfo info)
        {
            if (info.UpdateFolder.Length > 0 || _lastUpdateInfo == null) _lastUpdateInfo = info;
            var mine = CurrentVersion();
            var package = await Task.Run(() => EyeChat.ClientUpdate.ClientVersions.FindLatest(info.UpdateFolder));
            var latest = EyeChat.ClientUpdate.ClientVersions.Max(new[] { info.LatestVersion, package?.Version.ToString() ?? "" });
            if (!EyeChat.ClientUpdate.ClientVersions.IsNewer(latest, mine)) return;
            if (latest == _notifiedVersion) return;
            _notifiedVersion = latest;
            var usable = package != null && package.Version.ToString() == latest ? package : null;
            var notice = new ClientUpdateNotice(mine, latest, info.LatestMachine, info.UpdateFolder, usable?.InstallerPath, usable?.Folder);
            if (Dispatcher is DispatcherQueue dispatcher && !dispatcher.HasThreadAccess) dispatcher.TryEnqueue(() => UpdateAvailable?.Invoke(this, notice));
            else UpdateAvailable?.Invoke(this, notice);
        }

        public async Task ConnectAsync(string username, string avatar, string room, string color)
        {
            if (_isConnecting)
                return;
            _isConnecting = true;
            _connectingSince = DateTime.Now;
            EnableReconnect = true;

            _username = username;
            _avatar = avatar;
            _color = color;

            if (Connection != null)
            {
                try
                {
                    await Connection.StopAsync();
                    await Connection.DisposeAsync();
                }
                catch (Exception ex)
                {
                    Logger.LogException("[SignalRService] Error disposing previous connection", ex);
                }
            }

            // La clé du poste est relue à chaque tentative : une clé saisie entre-temps est prise en compte.
            var connection = new HubConnectionBuilder()
                .WithUrl($"{ServerAddress}/chatHub", options =>
                {
                    options.AccessTokenProvider = () => Task.FromResult(ConnectionConfig.LoadStationKey());
                })
                .Build();

            Connection = connection;

            connection.Closed += async (error) =>
            {
                _disconnectedAt ??= DateTime.Now;
                if (error == null) Telemetry.Error("connexion.perdue", "fermée"); else Telemetry.Error("connexion.perdue", error);
                if (EnableReconnect)
                {
                    try
                    {
                        AppNotification notification = new AppNotificationBuilder()
                            .AddText("Serveur indisponible")
                            .AddText("Le serveur est actuellement injoignable.")
                            .SetDuration(AppNotificationDuration.Long)
                            .BuildNotification();

                        Notifications.Show(notification, "Serveur indisponible");
                    }
                    catch (Exception ex)
                    {
                        Logger.LogException("[SignalRService] Toast error", ex);
                    }
                }

                StopIdleMonitor();

                foreach (var u in ConnectedUsers)
                {
                    u.IsOnline = false;
                    u.Rooms.Clear();
                }
                UpdateSpecialUsers();
                await SaveUsersToDiskAsync();
                await Task.Delay(3000);
                if (EnableReconnect)
                    StartReconnectTimer();
            };

            connection.On<EyeChat.ClientUpdate.ClientUpdateInfo>("ClientUpdateAvailable", info => _ = CheckUpdateAsync(info));
            connection.On<List<int>>("DayPostItChanged", ids => Dispatcher?.TryEnqueue(() => DayPostItChanged?.Invoke(ids)));
            connection.On<int>("ResumeChanged", id => Dispatcher?.TryEnqueue(() => ResumeChanged?.Invoke(id)));
            // Avatars remis à zéro depuis l'administration : ce poste reprend l'avatar par défaut.
            connection.On<string>("AvatarsReset", avatar => Dispatcher?.TryEnqueue(() =>
            {
                AppSettings.Set("Avatar", string.IsNullOrWhiteSpace(avatar) ? UserInfo.DefaultAvatar : avatar);
                AvatarsReset?.Invoke();
            }));
            connection.On<EyeChat.SmsMail.WorkstationPolicy>("WorkstationPolicyChanged", policy => Dispatcher?.TryEnqueue(() => WorkstationPolicyReceived?.Invoke(policy)));

            connection.On<UserInfo>("UserConnected", user =>
            {
                Dispatcher?.TryEnqueue(async () =>
                {
                    user.Avatar = ToClientAvatar(user.Avatar);
                    var existing = ConnectedUsers.FirstOrDefault(u => u.Username == user.Username);
                    if (existing != null)
                    {
                        var index = ConnectedUsers.IndexOf(existing);
                        ConnectedUsers[index] = user;
                    }
                    else
                    {
                        ConnectedUsers.Add(user);
                    }
                    UpdateSpecialUsers();
                    Debug.WriteLine($"✅ User connecté : {user.Username}");
                    await SaveUsersToDiskAsync();
                });
            });

            connection.On<string>("ForceLogout", reason =>
            {
                Dispatcher?.TryEnqueue(async () =>
                {
                    ShowToast(string.IsNullOrWhiteSpace(reason)
                        ? "Vous avez été déconnecté."
                        : reason);
                    CloseAllLoginConflictDialogs();

                    if (Application.Current is App app)
                    {
                        await app.LogoutAsync();
                    }
                    else
                    {
                        await DisconnectAsync();
                    }
                });
            });

            connection.On<string, string, string, int>("LoginConflictPending", (requestId, username, existingMachine, delaySeconds) =>
            {
                Dispatcher?.TryEnqueue(async () =>
                {
                    await ShowLoginConflictPendingDialogAsync(requestId, username, existingMachine, delaySeconds);
                });
            });

            connection.On<string, string, string, int>("LoginConflictRequested", (requestId, username, requestingMachine, delaySeconds) =>
            {
                Dispatcher?.TryEnqueue(async () =>
                {
                    await ShowLoginConflictRequestDialogAsync(requestId, username, requestingMachine, delaySeconds);
                });
            });

            connection.On<string, string>("LoginConflictApproved", (requestId, username) =>
            {
                Dispatcher?.TryEnqueue(async () =>
                {
                    CloseLoginConflictDialog(requestId);
                    ShowToast($"Connexion autorisée pour {username}.");
                    await CompleteLoginAfterApprovalAsync(requestId);
                });
            });

            connection.On<string, string>("LoginConflictDenied", (requestId, username) =>
            {
                Dispatcher?.TryEnqueue(async () =>
                {
                    CloseLoginConflictDialog(requestId);
                    ShowToast($"Connexion refusée pour {username}.");
                    await HandleLoginConflictDeniedAsync();
                });
            });

            connection.On<string, string, string>("LoginConflictResolved", (requestId, username, result) =>
            {
                Dispatcher?.TryEnqueue(() =>
                {
                    CloseLoginConflictDialog(requestId);
                    if (string.Equals(result, "denied", StringComparison.OrdinalIgnoreCase))
                    {
                        ShowToast($"Connexion refusée pour {username}.");
                    }
                    else if (string.Equals(result, "approved", StringComparison.OrdinalIgnoreCase))
                    {
                        ShowToast($"Connexion transférée pour {username}.");
                    }
                });
            });

            connection.On<string, int>("LoginConflictTooEarly", (requestId, delaySeconds) =>
            {
                Dispatcher?.TryEnqueue(() =>
                {
                    ShowToast($"Veuillez attendre {delaySeconds} secondes avant de répondre.");
                });
            });

            connection.On<string, string>("LoginConflictTimedOut", (requestId, username) =>
            {
                Dispatcher?.TryEnqueue(() =>
                {
                    ShowToast($"Délai dépassé pour {username}, décision transférée à l'autre poste.");
                });
            });

            connection.On<List<UserInfo>>("UserListUpdated", users =>
            {
                Dispatcher?.TryEnqueue(async () =>
                {
                    var processed = users.Select(u =>
                    {
                        u.Avatar = ToClientAvatar(u.Avatar);
                        return u;
                    }).ToList();

                    if (AreUserListsEqual(processed))
                        return;

                    _lastServerUserList = processed.ToList();

                    var finalList = await BuildUserListWithGroupsAsync(processed);

                    ConnectedUsers.Clear();
                    foreach (var user in finalList)
                    {
                        ConnectedUsers.Add(user);
                        Debug.WriteLine($"✅ User list ajoutée : {user.Username} ({string.Join(", ", user.Rooms)})");
                    }
                    UpdateSpecialUsers();

                    foreach (var msg in Messages.OfType<ChatMessageModel>())
                    {
                        msg.SenderColor = ConnectedUsers.FirstOrDefault(u => u.Username == msg.Sender)?.ColorUserName ?? "Black";
                        msg.DestinataireColor = ConnectedUsers.FirstOrDefault(u => u.Username == msg.Destinataire)?.ColorUserName ?? "Black";
                    }

                    await SaveUsersToDiskAsync();
                });
            });

            connection.On("GroupsUpdated", () =>
            {
                Dispatcher?.TryEnqueue(async () => await RefreshGroupsAsync());
            });

            connection.On<List<string>>("UserListOrder", order =>
            {
                Dispatcher?.TryEnqueue(() =>
                {
                    var sorted = ConnectedUsers
                        .OrderBy(u =>
                        {
                            int index = order.IndexOf(u.Username);
                            return index >= 0 ? index : int.MaxValue;
                        }).ToList();

                    ConnectedUsers.Clear();
                    foreach (var u in sorted)
                        ConnectedUsers.Add(u);
                });
            });

            connection.On<int, string, string, string, string, string, DateTime>("ReceiveMessage", (id, user, room, destinataire, msg, avatar, time) =>
            {
                var senderColor = ConnectedUsers.FirstOrDefault(u => u.Username == user)?.ColorUserName ?? "Black";
                var destColor = ConnectedUsers.FirstOrDefault(u => u.Username == destinataire)?.ColorUserName ?? "Black";
                var chat = new ChatMessageModel
                {
                    Id = id,
                    Sender = user,
                    Destinataire = destinataire,
                    Room = room,
                    Content = msg,
                    Timestamp = time,
                    Avatar = ToClientAvatar(avatar),
                    SenderColor = senderColor,
                    DestinataireColor = destColor
                };

                Debug.WriteLine($"✅ Message reçu de {user} dans la salle {room} : {msg} ({time})");

                Dispatcher?.TryEnqueue(async () =>
                {
                    Messages.Add(chat);
                    OnMessageReceived?.Invoke(chat);
                    await SaveTodayMessagesToDiskAsync();
                });
            });

            connection.On<string, string>("ReceiveCall", (caller, room) =>
            {
                Dispatcher?.TryEnqueue(async () =>
                {
                    // Un appel ne doit jamais fermer EyeChat (plusieurs appels d'affilée faisaient planter le poste).
                    try
                    {
                        if (OnCallReceived != null)
                            await OnCallReceived(caller, room);
                    }
                    catch (Exception ex) { Logger.LogException("[SignalRService] Appel reçu", ex); }
                });
            });

            connection.On<int>("MessageDeleted", id =>
            {
                Dispatcher?.TryEnqueue(async () =>
                {
                    var message = Messages.OfType<ChatMessageModel>().FirstOrDefault(m => m.Id == id);
                    if (message != null)
                        Messages.Remove(message);

                    await SaveTodayMessagesToDiskAsync();
                });
            });


            connection.On<Patient>("NewPatient", patient =>
            {
                Dispatcher?.TryEnqueue(() =>
                {
                    PreparePatient(patient);
                    Patients.Add(patient);
                    OnNewPatient?.Invoke(patient);
                });
            });

            connection.On<string>("PatientRemoved", id =>
            {
                Dispatcher?.TryEnqueue(() =>
                {
                    var existing = Patients.FirstOrDefault(p => p.Id == id);
                    if (existing != null)
                        Patients.Remove(existing);
                    OnPatientRemoved?.Invoke(id);
                });
            });

            connection.On<Patient>("PatientUpdated", patient =>
            {
                Dispatcher?.TryEnqueue(() =>
                {
                    PreparePatient(patient);
                    var existing = Patients.FirstOrDefault(p => p.Id == patient.Id);
                    // Patient d'un autre jour (serveur ancien, « Désarchiver tout ») : jamais ajouté aux listes du jour.
                    if (patient.HoldTime.Date != DateTime.Today)
                    {
                        if (existing != null) Patients.Remove(existing);
                        return;
                    }
                    if (existing != null)
                    {
                        var index = Patients.IndexOf(existing);
                        Patients[index] = patient;
                    }
                    else
                    {
                        Patients.Add(patient);
                    }
                    OnPatientUpdated?.Invoke(patient);
                });
            });

            connection.On<IEnumerable<ExamOption>>("ExamOptionsUpdated", opts =>
            {
                ExamOptionsUpdated?.Invoke(opts);
            });

            connection.On<IEnumerable<string>>("RoomsUpdated", rooms =>
            {
                RoomsUpdated?.Invoke(rooms);
            });

            connection.On<int>("IdleRoomTimeoutUpdated", seconds =>
            {
                ConfigureIdleMonitor(seconds);
            });

            connection.On<string, string>("UserSettingsUpdated", (username, json) =>
            {
                Dispatcher?.TryEnqueue(() =>
                {
                    try
                    {
                        var appFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EyeChat");
                        Directory.CreateDirectory(appFolder);
                        var sanitized = AppSettings.SanitizeUserNameForFile(username);
                        if (string.IsNullOrWhiteSpace(sanitized))
                        {
                            return;
                        }

                        var currentUser = AppSettings.SanitizeUserNameForFile(App.UserName);
                        if (!string.IsNullOrWhiteSpace(currentUser) &&
                            sanitized.Equals(currentUser, StringComparison.OrdinalIgnoreCase))
                        {
                            // Compte ouvert ici : l'import enregistre lui-même le fichier (pas de double écriture concurrente).
                            AppSettings.Import(json);
                            try
                            {
                                if (App.MainWindow?.Content is FrameworkElement root)
                                    App.ApplySavedAppearance(root);
                            }
                            catch (System.Runtime.InteropServices.COMException) { } // fenêtre déjà fermée (déconnexion, fermeture)
                        }
                        else
                        {
                            SafeFile.WriteAllText(Path.Combine(appFolder, $"{sanitized}_settings.json"), json);
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.LogException("[SignalRService] Erreur MAJ paramètres", ex);
                    }
                });
            });

            try
            {
                // Délai maximal : au réveil de Windows (veille, session verrouillée), le réseau peut ne pas être prêt ; une
                // tentative bloquée empêchait toutes les suivantes.
                using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
                    await connection.StartAsync(limit.Token);
                await connection.InvokeAsync("RegisterUser", username, ToServerAvatar(avatar), room, color, Environment.MachineName);
                // Nom de configuration du poste (« Sec 1 ») : le Secrétariat peut suivre le poste plutôt que le compte.
                try
                {
                    var policy = await connection.InvokeAsync<EyeChat.SmsMail.WorkstationPolicy>("ReportWorkstation", MachineConfig.Load().WorkstationName ?? string.Empty);
                    if (policy != null) Dispatcher?.TryEnqueue(() => WorkstationPolicyReceived?.Invoke(policy));
                }
                catch (Exception ex) { Logger.LogException("[SignalRService] ReportWorkstation (serveur plus ancien ?)", ex); }
                // Configuration du poste (nom, raccourcis d'examens) : complète la liste des postes sur le serveur.
                try
                {
                    var machine = MachineConfig.Load();
                    var report = new EyeChat.SmsMail.WorkstationReport { WorkstationName = machine.WorkstationName ?? string.Empty, MachineName = Environment.MachineName };
                    foreach (var slot in new[] { "ShiftF9Exam", "CtrlF9Exam", "ShiftF10Exam", "CtrlF10Exam", "ShiftF11Exam", "CtrlF11Exam", "ShiftF12Exam", "CtrlF12Exam" })
                        report.Exams[slot] = machine.GetExamShortcut(slot) ?? string.Empty;
                    await connection.InvokeAsync("ReportWorkstationSetup", report);
                }
                catch (Exception ex) { Logger.Log("[SignalRService] ReportWorkstationSetup (serveur plus ancien ?) : " + ex.GetType().Name); }
                ConfigureIdleMonitor(await connection.InvokeAsync<int>("GetIdleRoomTimeoutSeconds"));
                Telemetry.Action("connexion", true);
                if (_disconnectedAt is DateTime lost)
                {
                    // Diagnostic : durée de la coupure (veille de Windows, réseau, serveur arrêté…).
                    Telemetry.Timing("connexion.coupure", DateTime.Now - lost);
                    _disconnectedAt = null;
                }
                StartConnectionWatchdog();
                StopReconnectTimer();
                ResetIdleStatus();
                StartIdleMonitor();
            }
            catch (Exception ex) when (IsStationKeyRefused(ex))
            {
                // Le serveur exige une clé de poste : on la demande au lieu de réessayer en boucle.
                Logger.Log("[SignalR] Connexion refusée : clé du poste absente ou incorrecte.");
                Dispatcher?.TryEnqueue(async () => await PromptStationKeyAsync());
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalR] Connexion au serveur impossible", ex, "CLI70");
                Telemetry.Action("connexion", false);
                try
                {
                    AppNotification notification = new AppNotificationBuilder()
                        .AddText("Eyechat")
                        .AddText($"Erreur de connexion au serveur SignalR {ex.Message}")
                        .BuildNotification();

                    Notifications.Show(notification, "Connexion au serveur");
                }
                catch (Exception toastEx)
                {
                    Debug.WriteLine($"❌ Toast error: {toastEx.Message}");
                }
                if (EnableReconnect)
                    StartReconnectTimer();
            }

            _isConnecting = false;

        }

        private async Task SyncServerConfigurationAsync()
        {
            var examOptions = await GetExamOptionsAsync();
            if (examOptions.Any())
            {
                var ordered = examOptions
                    .OrderBy(o => o.Index)
                    .ToList();
                ExamOption.Save(new ObservableCollection<ExamOption>(ordered));
                Dispatcher?.TryEnqueue(() => ExamOptionsUpdated?.Invoke(ordered));
            }

            var rooms = await GetRoomsAsync();
            if (rooms.Any())
            {
                var roomList = rooms.ToList();
                RoomList.Save(new ObservableCollection<string>(roomList));
                Dispatcher?.TryEnqueue(() => RoomsUpdated?.Invoke(roomList));
            }
        }

        public async Task SendMessage(string sender, string roomname, string destinataire, string message, string avatar, DateTime timemessage)
        {
            using var action = Telemetry.Begin("message.envoi");
            var connection = GetRequiredConnection();
            await connection.InvokeAsync("SendMessage", sender, roomname, destinataire, message, ToServerAvatar(avatar), timemessage);
            action.Ok();

        }

        public async Task CallUser(string sender, string roomname, string destinataire)
        {
            var connection = GetRequiredConnection();
            await connection.InvokeAsync("CallUser", sender, roomname, destinataire);
        }

        public async Task<Result<List<ChatMessageModel>>> LoadTodayMessagesAsync(string username)
        {
            var connection = GetActiveConnection();
            if (connection is null)
            {
                var connected = await TryReconnectAsync();
                if (!connected)
                    return Result<List<ChatMessageModel>>.Fail("Serveur injoignable.");
                connection = GetActiveConnection();
                if (connection is null)
                    return Result<List<ChatMessageModel>>.Fail("Connexion indisponible.");
            }

            try
            {
                var raw = await connection.InvokeAsync<List<ChatMessageModel>>("GetTodayMessages", username);

                var messages = raw.Select(m => new ChatMessageModel
                {
                    Id = m.Id,
                    Sender = m.Sender,
                    Destinataire = m.Destinataire,
                    Room = m.Room,
                    Content = m.Content,
                    Avatar = ToClientAvatar(m.Avatar),
                    Timestamp = m.Timestamp,
                    IsDeleted = m.IsDeleted,
                    SenderColor = ConnectedUsers.FirstOrDefault(u => u.Username == m.Sender)?.ColorUserName ?? "Black",
                    DestinataireColor = ConnectedUsers.FirstOrDefault(u => u.Username == m.Destinataire)?.ColorUserName ?? "Black"
                }).ToList();

                return Result<List<ChatMessageModel>>.Ok(messages);
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur lors du chargement des messages", ex);
                ShowToast("Impossible de récupérer les messages du jour.");
                return Result<List<ChatMessageModel>>.Fail("Erreur interne.");
            }
        }
        public async Task<Result<List<ChatMessageModel>>> LoadMessagesForDateAsync(string username, DateTime date)
        {
            var connection = GetActiveConnection();
            if (connection is null)
                return Result<List<ChatMessageModel>>.Fail("Déconnecté");

            try
            {
                var raw = await connection.InvokeAsync<List<ChatMessageModel>>("GetMessagesForDate", username, date);

                return Result<List<ChatMessageModel>>.Ok(
                    raw.Select(m => new ChatMessageModel
                    {
                        Id = m.Id,
                        Sender = m.Sender,
                        Destinataire = m.Destinataire,
                        Room = m.Room,
                        Content = m.Content,
                        Avatar = ToClientAvatar(m.Avatar),
                        Timestamp = m.Timestamp,
                        IsDeleted = m.IsDeleted,
                        SenderColor = ConnectedUsers.FirstOrDefault(u => u.Username == m.Sender)?.ColorUserName ?? "Black",
                        DestinataireColor = ConnectedUsers.FirstOrDefault(u => u.Username == m.Destinataire)?.ColorUserName ?? "Black"
                    }).ToList()
                );
            }
            catch (Exception ex)
            {
                return Result<List<ChatMessageModel>>.Fail(ex.Message);
            }
        }
        private async Task<bool> TryReconnectAsync()
        {
            if (!EnableReconnect)
                return false;
            try
            {
                if (Connection == null)
                    return false;

                if (Connection.State == HubConnectionState.Disconnected)
                {
                    await Connection.StartAsync();
                    Debug.WriteLine("🔄 Reconnexion réussie.");
                }

                return Connection.State == HubConnectionState.Connected;
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Reconnexion échouée", ex);
                return false;
            }
        }

        private DateTime? _disconnectedAt;
        private DateTime? _connectingSince;
        private Timer? _connectionWatchdog;

        /// <summary>
        /// Toutes les 30 s : poste déconnecté sans tentative en cours (réveil de Windows, tentative restée bloquée) → reconnexion.
        /// </summary>
        private void StartConnectionWatchdog()
        {
            if (!_systemEventsHooked)
            {
                _systemEventsHooked = true;
                // Abonnement depuis une tâche de fond : Windows crée alors une fenêtre cachée dédiée qui reçoit les avis de
                // verrouillage. Depuis la fenêtre d'EyeChat (WinUI), ils n'arrivaient pas (aucun « windows.verrouillage » reçu).
                _ = Task.Run(() =>
                {
                    try
                    {
                        // Session Windows verrouillée (stratégie de sécurité) ou veille : le réseau peut être coupé. Au retour,
                        // reconnexion tout de suite au lieu d'attendre la surveillance.
                        Microsoft.Win32.SystemEvents.SessionSwitch += (_, e) =>
                        {
                            if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionLock)
                            {
                                _lockedAt = DateTime.Now;
                                Telemetry.Usage("windows.verrouillage-recu");
                            }
                            else if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionUnlock)
                            {
                                var connected = Connection?.State == HubConnectionState.Connected;
                                if (_lockedAt is DateTime locked)
                                    Telemetry.Timing("windows.verrouillage", DateTime.Now - locked, connected ? "connecte" : "deconnecte");
                                Telemetry.Action("windows.deverrouillage-connecte", connected);
                                _lockedAt = null;
                                ReconnectNow("déverrouillage");
                            }
                        };
                        Microsoft.Win32.SystemEvents.PowerModeChanged += (_, e) =>
                        {
                            if (e.Mode == Microsoft.Win32.PowerModes.Resume)
                            {
                                Telemetry.Usage("windows.sortie-de-veille");
                                ReconnectNow("sortie de veille");
                            }
                        };
                    }
                    catch (Exception ex) { Logger.LogException("[SignalR] Événements de session Windows", ex); }
                });
            }
            _connectionWatchdog ??= new Timer(_ =>
            {
                try
                {
                    if (!EnableReconnect || string.IsNullOrEmpty(_username)) return;
                    var state = Connection?.State ?? HubConnectionState.Disconnected;
                    if (state == HubConnectionState.Connected) return;
                    if (_isConnecting && _connectingSince is DateTime since && DateTime.Now - since > TimeSpan.FromSeconds(60))
                    {
                        Logger.Log("[SignalR] Tentative de connexion restée bloquée : nouvel essai.");
                        _isConnecting = false;
                    }
                    if (state == HubConnectionState.Disconnected && !_isConnecting && _reconnectTimer == null)
                    {
                        _disconnectedAt ??= DateTime.Now;
                        StartReconnectTimer();
                    }
                }
                catch (Exception ex) { Logger.LogException("[SignalR] Surveillance de la connexion", ex); }
            }, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        }

        private bool _systemEventsHooked;
        private DateTime? _lockedAt;

        private void ReconnectNow(string why)
        {
            try
            {
                if (!EnableReconnect || string.IsNullOrEmpty(_username)) return;
                if (Connection?.State == HubConnectionState.Connected) return;
                Logger.Log($"[SignalR] Reconnexion après {why}.");
                _disconnectedAt ??= DateTime.Now;
                if (_isConnecting) return; // la surveillance débloquera une tentative restée coincée
                var dispatcher = Dispatcher;
                if (dispatcher != null && !dispatcher.HasThreadAccess) dispatcher.TryEnqueue(async () => await ReconnectAsync());
                else _ = ReconnectAsync();
            }
            catch (Exception ex) { Logger.LogException("[SignalR] Reconnexion immédiate", ex); }
        }

        private void StartReconnectTimer()
        {
            if (!EnableReconnect)
                return;
            _reconnectTimer?.Dispose();
            _reconnectCountdownTimer?.Dispose();

            _reconnectCountdown = 10;
            ReconnectCountdownChanged?.Invoke(_reconnectCountdown);

            _reconnectCountdownTimer = new Timer(_ =>
            {
                _reconnectCountdown--;
                if (_reconnectCountdown >= 0)
                    ReconnectCountdownChanged?.Invoke(_reconnectCountdown);
                if (_reconnectCountdown <= 0)
                    _reconnectCountdown = 10;
            }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

            _reconnectTimer = new Timer(async _ =>
            {
                await ReconnectAsync();
            }, null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        }

        private void StopReconnectTimer()
        {
            _reconnectTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _reconnectTimer?.Dispose();
            _reconnectTimer = null;
            _reconnectCountdownTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _reconnectCountdownTimer?.Dispose();
            _reconnectCountdownTimer = null;
            ReconnectCountdownChanged?.Invoke(0);
        }

        private static bool IsStationKeyRefused(Exception ex)
            => ex is System.Net.Http.HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized };

        private bool _isPromptingStationKey;

        private async Task PromptStationKeyAsync()
        {
            if (_isPromptingStationKey || !TryGetDialogRoot(out var root))
                return;

            _isPromptingStationKey = true;
            var saved = false;
            try
            {
                var keyBox = new PasswordBox { PlaceholderText = "Clé du poste", Width = 300 };
                var panel = new StackPanel { Spacing = 8 };
                panel.Children.Add(new TextBlock
                {
                    Text = "Le serveur EyeChat demande la clé de ce poste. Demandez-la à la personne qui administre le serveur.",
                    TextWrapping = TextWrapping.Wrap
                });
                panel.Children.Add(keyBox);

                var dialog = new ContentDialog
                {
                    Title = "Clé du poste requise",
                    Content = panel,
                    PrimaryButtonText = "Enregistrer",
                    CloseButtonText = "Annuler",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = root.XamlRoot
                };

                if (await dialog.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(keyBox.Password))
                {
                    ConnectionConfig.SaveStationKey(keyBox.Password);
                    saved = true;
                }
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalR] Saisie de la clé du poste impossible", ex, "CLI71");
            }
            finally
            {
                _isPromptingStationKey = false;
            }

            if (saved)
                await ReconnectAsync();
        }

        public async Task ReconnectAsync()
        {
            if (!EnableReconnect || _isConnecting || string.IsNullOrEmpty(_username))
                return;

            await ConnectAsync(_username, _avatar, RoomName, _color);
        }

        private async Task ShowLoginConflictPendingDialogAsync(string requestId, string username, string existingMachine, int delaySeconds)
        {
            if (!TryGetDialogRoot(out var root))
                return;

            var machineLabel = string.IsNullOrWhiteSpace(existingMachine) ? "un autre poste" : existingMachine;
            var message = new TextBlock
            {
                Text = $"{username} est déjà connecté sur {machineLabel}. Voulez-vous quand même vous connecter ?",
                TextWrapping = TextWrapping.Wrap
            };
            var countdown = new TextBlock
            {
                Text = $"Vous pourrez répondre dans {delaySeconds} s.",
                TextWrapping = TextWrapping.Wrap
            };
            var progress = new ProgressBar
            {
                Minimum = 0,
                Maximum = delaySeconds,
                Value = 0,
                Height = 6
            };
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(message);
            panel.Children.Add(countdown);
            panel.Children.Add(progress);

            var dialog = new ContentDialog
            {
                Title = "Connexion déjà active",
                Content = panel,
                PrimaryButtonText = "Oui",
                SecondaryButtonText = "Non",
                XamlRoot = root.XamlRoot
            };
            dialog.IsPrimaryButtonEnabled = false;
            dialog.IsSecondaryButtonEnabled = false;

            RegisterLoginConflictDialog(requestId, dialog);

            StartLoginConflictCountdown(requestId, delaySeconds, remaining =>
            {
                if (remaining > 0)
                {
                    countdown.Text = $"Vous pourrez répondre dans {remaining} s.";
                    progress.Value = delaySeconds - remaining;
                    return;
                }

                countdown.Text = "Vous pouvez répondre.";
                progress.Value = delaySeconds;
                dialog.IsPrimaryButtonEnabled = true;
                dialog.IsSecondaryButtonEnabled = true;
            });

            var result = await dialog.ShowAsync();
            StopLoginConflictCountdown(requestId);

            if (result == ContentDialogResult.Primary)
            {
                await RespondToLoginConflictAsync(requestId, true);
            }
            else if (result == ContentDialogResult.Secondary)
            {
                await RespondToLoginConflictAsync(requestId, false);
            }
        }

        private async Task ShowLoginConflictRequestDialogAsync(string requestId, string username, string requestingMachine, int delaySeconds)
        {
            if (!TryGetDialogRoot(out var root))
                return;

            var machineLabel = string.IsNullOrWhiteSpace(requestingMachine) ? "un autre poste" : requestingMachine;
            var message = new TextBlock
            {
                Text = $"Le poste {machineLabel} veut se connecter avec le compte {username}. Autoriser ?",
                TextWrapping = TextWrapping.Wrap
            };
            var countdown = new TextBlock
            {
                Text = $"Vous avez {delaySeconds} s pour répondre.",
                TextWrapping = TextWrapping.Wrap
            };
            var progress = new ProgressBar
            {
                Minimum = 0,
                Maximum = delaySeconds,
                Value = 0,
                Height = 6
            };
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(message);
            panel.Children.Add(countdown);
            panel.Children.Add(progress);

            var dialog = new ContentDialog
            {
                Title = "Demande de connexion",
                Content = panel,
                PrimaryButtonText = "Oui",
                SecondaryButtonText = "Non",
                XamlRoot = root.XamlRoot
            };

            RegisterLoginConflictDialog(requestId, dialog);

            StartLoginConflictCountdown(requestId, delaySeconds, remaining =>
            {
                if (remaining > 0)
                {
                    countdown.Text = $"Vous avez {remaining} s pour répondre.";
                    progress.Value = delaySeconds - remaining;
                    return;
                }

                countdown.Text = $"Délai expiré, décision transférée au poste {machineLabel}.";
                progress.Value = delaySeconds;
                dialog.IsPrimaryButtonEnabled = false;
                dialog.IsSecondaryButtonEnabled = false;
            });

            var result = await dialog.ShowAsync();
            StopLoginConflictCountdown(requestId);

            if (result == ContentDialogResult.Primary)
            {
                await RespondToLoginConflictAsync(requestId, true);
            }
            else if (result == ContentDialogResult.Secondary)
            {
                await RespondToLoginConflictAsync(requestId, false);
            }
        }

        private void RegisterLoginConflictDialog(string requestId, ContentDialog dialog)
        {
            _loginConflictDialogs[requestId] = dialog;
        }

        private void StartLoginConflictCountdown(string requestId, int delaySeconds, Action<int> onTick)
        {
            if (Dispatcher is not DispatcherQueue dispatcher)
                return;

            var remaining = Math.Max(0, delaySeconds);
            onTick(remaining);

            var timer = dispatcher.CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(1);
            timer.Tick += (_, __) =>
            {
                remaining--;
                onTick(remaining);
                if (remaining <= 0)
                {
                    timer.Stop();
                }
            };

            _loginConflictTimers[requestId] = timer;
            timer.Start();
        }

        private void StopLoginConflictCountdown(string requestId)
        {
            if (_loginConflictTimers.Remove(requestId, out var timer))
            {
                timer.Stop();
            }
        }

        private void CloseAllLoginConflictDialogs()
        {
            foreach (var timer in _loginConflictTimers.Values)
            {
                timer.Stop();
            }
            _loginConflictTimers.Clear();

            if (_loginConflictDialogs.Count == 0)
            {
                return;
            }

            void CloseDialogs()
            {
                foreach (var dialog in _loginConflictDialogs.Values)
                {
                    try
                    {
                        dialog.Hide();
                    }
                    catch (Exception ex)
                    {
                        Logger.LogException("[SignalRService] Error closing login conflict dialog", ex);
                    }
                }
                _loginConflictDialogs.Clear();
            }

            if (Dispatcher is { HasThreadAccess: true })
            {
                CloseDialogs();
            }
            else
            {
                Dispatcher?.TryEnqueue(CloseDialogs);
            }
        }

        private void CloseLoginConflictDialog(string requestId)
        {
            StopLoginConflictCountdown(requestId);
            if (_loginConflictDialogs.Remove(requestId, out var dialog))
            {
                dialog.Hide();
            }
        }

        private static bool TryGetDialogRoot(out FrameworkElement root)
        {
            if (App.MainWindow?.Content is FrameworkElement rootElement)
            {
                root = rootElement;
                return true;
            }

            root = null!;
            return false;
        }

        private async Task HandleLoginConflictDeniedAsync()
        {
            await DisconnectAsync();

            if (Application.Current is not App app)
                return;

            var username = await app.PromptForAccountSelectionAsync();
            if (!string.IsNullOrWhiteSpace(username))
            {
                await app.ChangeUserAsync(username);
            }
            else if (App.MainWindow is MainWindow mainWindow)
            {
                mainWindow.SetAccountState(false);
            }
        }

        public async Task RespondToLoginConflictAsync(string requestId, bool approve)
        {
            var connection = GetRequiredConnection();
            await connection.InvokeAsync("RespondToLoginConflict", requestId, approve);
        }

        public async Task CompleteLoginAfterApprovalAsync(string requestId)
        {
            var connection = GetRequiredConnection();
            await connection.InvokeAsync("CompleteLoginAfterApproval", requestId);
        }

        private void ShowToast(string message)
        {
            var payload = $"""
    <AppNotification>
        <Text>{System.Security.SecurityElement.Escape(message)}</Text>
    </AppNotification>
    """;

            try
            {
                Notifications.Show(new AppNotification(payload), "Message du service");
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Toast error", ex);
            }
        }

        public async Task DeclarePatient(Patient p)
        {
            var connection = GetRequiredConnection();
            await connection.InvokeAsync("DeclarePatient", p);
        }

        public async Task RemovePatientAsync(string id)
        {
            var connection = GetActiveConnection();
            if (connection != null)
                await connection.InvokeAsync("RemovePatient", id);
        }

        public async Task SetPatientTakenAsync(string id, bool isTaken)
        {
            var connection = GetActiveConnection();
            if (connection != null)
                await connection.InvokeAsync("UpdatePatientIsTaken", id, isTaken);
        }

        public async Task UpdatePatientHoldTimeAsync(string id, DateTime newTime)
        {
            var connection = GetActiveConnection();
            if (connection != null)
                await connection.InvokeAsync("UpdatePatientHoldTime", id, newTime);
        }

        public async Task UpdatePatientAsync(Patient patient)
        {
            var connection = GetActiveConnection();
            if (connection != null)
                await connection.InvokeAsync("UpdatePatient", patient);
        }

        public async Task DeleteMessageAsync(int id)
        {
            var connection = GetActiveConnection();
            if (connection != null)
                await connection.InvokeAsync("DeleteMessage", id);
        }
        public async Task<List<ChatMessageModel>> LoadTodayMessagesFromDiskAsync()
        {
            try
            {
                var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EyeChat", $"chat_{DateTime.Today:yyyyMMdd}.json");
                if (File.Exists(path))
                {
                    var json = await File.ReadAllTextAsync(path);
                    var list = JsonConvert.DeserializeObject<List<ChatMessageModel>>(json) ?? new();
                    foreach (var m in list)
                    {
                        m.SenderColor = ConnectedUsers.FirstOrDefault(u => u.Username == m.Sender)?.ColorUserName ?? "Black";
                        m.DestinataireColor = ConnectedUsers.FirstOrDefault(u => u.Username == m.Destinataire)?.ColorUserName ?? "Black";
                    }
                    return list;
                }
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur lecture cache local", ex);
            }
            return new();
        }

        public async Task SaveTodayMessagesToDiskAsync()
        {
            try
            {
                var messages = Messages.OfType<ChatMessageModel>().ToList();
                var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EyeChat", $"chat_{DateTime.Today:yyyyMMdd}.json");
                var json = JsonConvert.SerializeObject(messages, Formatting.Indented);
                await File.WriteAllTextAsync(path, json);
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur sauvegarde cache local", ex);
            }
        }

        public async Task<List<UserInfo>> LoadUsersFromDiskAsync()
        {
            const string logPrefix = "[SignalRService][UM-LOCAL]";

            try
            {
                var path = GetLocalUsersFilePath(false);
                var folder = Path.GetDirectoryName(path) ?? string.Empty;
                var folderExists = !string.IsNullOrEmpty(folder) && Directory.Exists(folder);
                var fileExists = folderExists && File.Exists(path);

                Debug.WriteLine($"{logPrefix}-LOAD-START Path={path} FolderExists={folderExists} FileExists={fileExists}");

                if (!folderExists || !fileExists)
                {
                    Debug.WriteLine($"{logPrefix}-LOAD-NOTFOUND Aucun fichier local users.json trouvé.");
                    return new();
                }

                const int maxAttempts = 3;
                for (var attempt = 1; attempt <= maxAttempts; attempt++)
                {
                    try
                    {
                        var json = await File.ReadAllTextAsync(path);
                        var users = JsonConvert.DeserializeObject<List<UserInfo>>(json) ?? new();
                        Debug.WriteLine($"{logPrefix}-LOAD-RAW Count={users.Count}");

                        var filteredUsers = FilterLocalUsersWithSettings(users, folder);
                        Debug.WriteLine($"{logPrefix}-LOAD-FILTERED Count={filteredUsers.Count}");

                        foreach (var u in filteredUsers)
                        {
                            if (u.Rooms.Count == 0)
                                u.IsOnline = false;

                            u.CanRenameLocalUser = !IsProtectedUser(u.Username);
                        }

                        Debug.WriteLine($"{logPrefix}-LOAD-SUCCESS Count={filteredUsers.Count}");
                        return filteredUsers;
                    }
                    catch (IOException ioEx) when (attempt < maxAttempts)
                    {
                        Debug.WriteLine($"{logPrefix}-LOAD-IORETRY Attempt={attempt} Error={ioEx.Message}");
                        await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt));
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"{logPrefix}-LOAD-ERROR {ex}");
            }

            Debug.WriteLine($"{logPrefix}-LOAD-EMPTY Retour d'une liste vide.");
            return new();
        }

        private static List<UserInfo> FilterLocalUsersWithSettings(IEnumerable<UserInfo> users, string folder)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                return new();

            var result = new List<UserInfo>();
            foreach (var user in users)
            {
                if (string.IsNullOrWhiteSpace(user.Username))
                    continue;

                var safeName = AppSettings.SanitizeUserNameForFile(user.Username);
                if (string.IsNullOrWhiteSpace(safeName))
                    continue;

                var settingsPath = Path.Combine(folder, $"{safeName}_settings.json");
                if (!File.Exists(settingsPath))
                {
                    Debug.WriteLine($"[SignalRService][UM-LOCAL] Skipping {user.Username} - missing settings file {settingsPath}");
                    continue;
                }

                result.Add(user);
            }

            return result;
        }

        public async Task SaveUsersToDiskAsync()
        {
            try
            {
                await WriteUsersToDiskAsync(ConnectedUsers.ToList());
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur sauvegarde users cache", ex);
            }
        }

        public async Task<bool> RenameLocalUserAsync(string oldName, string newName)
        {
            if (string.IsNullOrWhiteSpace(oldName) || string.IsNullOrWhiteSpace(newName))
                return false;

            oldName = oldName.Trim();
            newName = newName.Trim();

            if (string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase))
                return false;

            if (IsProtectedUser(oldName) || IsProtectedUser(newName))
                return false;

            try
            {
                var users = await LoadUsersFromDiskAsync();
                var existing = users.FirstOrDefault(u => string.Equals(u.Username, oldName, StringComparison.OrdinalIgnoreCase));
                if (existing == null)
                    return false;

                if (users.Any(u => string.Equals(u.Username, newName, StringComparison.OrdinalIgnoreCase)))
                    return false;

                var originalDisplay = existing.DisplayName;
                var oldSettingsPath = GetUserSettingsFilePath(oldName);
                var newSettingsPath = GetUserSettingsFilePath(newName);

                existing.Username = newName;
                if (string.IsNullOrWhiteSpace(originalDisplay) || string.Equals(originalDisplay, oldName, StringComparison.OrdinalIgnoreCase))
                    existing.DisplayName = newName;

                await WriteUsersToDiskAsync(users);

                try
                {
                    if (File.Exists(oldSettingsPath))
                    {
                        var settingsDirectory = Path.GetDirectoryName(newSettingsPath);
                        if (!string.IsNullOrEmpty(settingsDirectory) && !Directory.Exists(settingsDirectory))
                        {
                            Directory.CreateDirectory(settingsDirectory);
                        }

                        if (File.Exists(newSettingsPath))
                            throw new IOException($"Le fichier {newSettingsPath} existe déjà.");

                        File.Move(oldSettingsPath, newSettingsPath);
                    }
                }
                catch (Exception settingsEx)
                {
                    Debug.WriteLine($"[SignalRService] RenameLocalUserAsync erreur renommage settings : {settingsEx.Message}");

                    existing.Username = oldName;
                    existing.DisplayName = originalDisplay;
                    await WriteUsersToDiskAsync(users);
                    return false;
                }

                Dispatcher?.TryEnqueue(() =>
                {
                    var item = ConnectedUsers.FirstOrDefault(u => string.Equals(u.Username, oldName, StringComparison.OrdinalIgnoreCase));
                    if (item != null)
                    {
                        item.Username = newName;
                        if (string.IsNullOrWhiteSpace(item.DisplayName) || string.Equals(item.DisplayName, oldName, StringComparison.OrdinalIgnoreCase))
                            item.DisplayName = newName;
                    }
                });

                return true;
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] RenameLocalUserAsync erreur", ex);
            }

            return false;
        }

        public async Task<bool> DeleteLocalUserAsync(string username)
        {
            if (string.IsNullOrWhiteSpace(username) || IsProtectedUser(username))
                return false;

            username = username.Trim();

            try
            {
                var users = await LoadUsersFromDiskAsync();
                var index = users.FindIndex(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));
                if (index < 0)
                    return false;

                var removedUser = users[index];
                users.RemoveAt(index);

                await WriteUsersToDiskAsync(users);

                try
                {
                    var settingsPath = GetUserSettingsFilePath(username);
                    if (File.Exists(settingsPath))
                    {
                        File.Delete(settingsPath);
                    }
                }
                catch (Exception settingsEx)
                {
                    Debug.WriteLine($"[SignalRService] DeleteLocalUserAsync erreur suppression settings : {settingsEx.Message}");
                    users.Insert(index, removedUser);
                    await WriteUsersToDiskAsync(users);
                    return false;
                }

                Dispatcher?.TryEnqueue(() =>
                {
                    var item = ConnectedUsers.FirstOrDefault(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));
                    if (item != null)
                        ConnectedUsers.Remove(item);
                });

                return true;
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] DeleteLocalUserAsync erreur", ex);
            }

            return false;
        }

        public async Task<bool> RenameServerUserAsync(string oldName, string newName)
        {
            if (!TryGetActiveConnection(out var connection))
                return false;

            try
            {
                return await connection.InvokeAsync<bool>("RenameKnownUser", oldName, newName);
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] RenameServerUserAsync erreur", ex);
                return false;
            }
        }

        public async Task<bool> DeleteServerUserAsync(string username)
        {
            if (!TryGetActiveConnection(out var connection))
                return false;

            try
            {
                return await connection.InvokeAsync<bool>("DeleteKnownUser", username);
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] DeleteServerUserAsync erreur", ex);
                return false;
            }
        }

        public void ClearLocalData()
        {
            try
            {
                var folder = GetLocalDataFolderPath();
                if (Directory.Exists(folder))
                {
                    foreach (var file in Directory.GetFiles(folder, "chat_*.json"))
                        File.Delete(file);

                }
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur nettoyage cache", ex);
            }

            Dispatcher?.TryEnqueue(() =>
            {
                ConnectedUsers.Clear();
                Patients.Clear();
                Messages.Clear();
                Messages.Add(new LoadMorePlaceholder());
            });
        }
        public async Task SendExamOptionsAsync(IEnumerable<ExamOption> options)
        {
            var connection = GetRequiredConnection();

            try
            {
                await connection.InvokeAsync("SaveExamOptions", options);
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur envoi examens", ex);
            }
        }

        public async Task SendExamOptionsSilentAsync(IEnumerable<ExamOption> options)
        {
            var connection = GetRequiredConnection();

            try
            {
                await connection.InvokeAsync("SaveExamOptionsSilent", options);
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur envoi examens silencieux", ex);
            }
        }

        public async Task SendRoomsAsync(IEnumerable<string> rooms)
        {
            var connection = GetRequiredConnection();

            try
            {
                await connection.InvokeAsync("SaveRooms", rooms);
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur envoi salles", ex);
            }
        }

        public async Task SendRoomsSilentAsync(IEnumerable<string> rooms)
        {
            var connection = GetRequiredConnection();

            try
            {
                await connection.InvokeAsync("SaveRoomsSilent", rooms);
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur envoi salles silencieux", ex);
            }
        }

        public async Task SendReminderAsync(ReminderConfig config)
        {
            if (!TryGetActiveConnection(out var connection))
            {
                var connected = await TryReconnectAsync();
                if (!connected || !TryGetActiveConnection(out connection))
                {
                    Debug.WriteLine("Impossible d'envoyer le rappel : connexion SignalR non établie.");
                    return;
                }
            }

            try
            {
                await connection.InvokeAsync("SaveReminder", config);
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur envoi rappel", ex);
            }
        }

        public async Task<ReminderConfig?> GetReminderAsync()
        {
            if (!TryGetActiveConnection(out var connection))
            {
                var connected = await TryReconnectAsync();
                if (!connected || !TryGetActiveConnection(out connection))
                    return null;
            }

            try
            {
                return await connection.InvokeAsync<ReminderConfig>("GetReminder");
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur récupération rappel", ex);
                return null;
            }
        }

        public async Task SaveAppointmentSearchConfigAsync(AppointmentSearchConfig config)
        {
            AppointmentConfig = config;

            if (!TryGetActiveConnection(out var connection))
            {
                var connected = await TryReconnectAsync();
                if (!connected || !TryGetActiveConnection(out connection))
                {
                    Debug.WriteLine("Impossible d'envoyer la configuration RDV : connexion SignalR non établie.");
                    return;
                }
            }

            try
            {
                await connection.InvokeAsync("SaveAppointmentSearchConfig", config);
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur envoi configuration RDV", ex);
            }
        }

        public async Task<AppointmentSearchConfig?> GetAppointmentSearchConfigAsync()
        {
            if (!TryGetActiveConnection(out var connection))
            {
                var connected = await TryReconnectAsync();
                if (!connected || !TryGetActiveConnection(out connection))
                    return AppointmentConfig;
            }

            try
            {
                AppointmentConfig = await connection.InvokeAsync<AppointmentSearchConfig>("GetAppointmentSearchConfig");
                return AppointmentConfig;
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur récupération configuration RDV", ex);
                return AppointmentConfig;
            }
        }
        public async Task<List<ExamOption>> GetExamOptionsAsync()
        {
            if (!TryGetActiveConnection(out var connection))
            {
                var connected = await TryReconnectAsync();
                if (!connected || !TryGetActiveConnection(out connection))
                    return new List<ExamOption>();
            }

            try
            {
                return await connection.InvokeAsync<List<ExamOption>>("GetExamOptions");
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur récupération examens", ex);
                return new List<ExamOption>();
            }
        }

        public async Task<List<string>> GetRoomsAsync()
        {
            if (!TryGetActiveConnection(out var connection))
            {
                var connected = await TryReconnectAsync();
                if (!connected || !TryGetActiveConnection(out connection))
                    return new List<string>();
            }

            try
            {
                return await connection.InvokeAsync<List<string>>("GetRooms");
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur récupération salles", ex);
                return new List<string>();
            }
        }

        public async Task<List<UserInfo>> GetAllUsersAsync()
        {
            const string logPrefix = "[SignalRService][UM-SERVER]";

            if (!TryGetActiveConnection(out var connection))
            {
                Debug.WriteLine($"{logPrefix}-CONNECTION-MISSING Aucune connexion SignalR active.");
                var connected = await TryReconnectAsync();
                Debug.WriteLine($"{logPrefix}-CONNECTION-RETRY Result={connected}");
                if (!connected || !TryGetActiveConnection(out connection))
                {
                    Debug.WriteLine($"{logPrefix}-CONNECTION-FAILED Impossible d'obtenir une connexion.");
                    return new List<UserInfo>();
                }
            }

            try
            {
                Debug.WriteLine($"{logPrefix}-LOAD-REQUEST Envoi de la requête GetAllUsers.");
                var users = await connection.InvokeAsync<List<UserInfo>>("GetAllUsers");
                var count = users?.Count ?? 0;
                Debug.WriteLine($"{logPrefix}-LOAD-RESPONSE Count={count}");

                if (users == null)
                {
                    Debug.WriteLine($"{logPrefix}-LOAD-NULL La réponse GetAllUsers est nulle.");
                    return new List<UserInfo>();
                }

                foreach (var user in users)
                {
                    user.CanRenameLocalUser = !IsProtectedUser(user.Username);
                }

                Debug.WriteLine($"{logPrefix}-LOAD-SUCCESS Count={users.Count}");
                return users;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"{logPrefix}-LOAD-ERROR {ex}");
                return new List<UserInfo>();
            }
        }

        public async Task SaveUserSettingsAsync(string username, string json)
        {
            if (!TryGetActiveConnection(out var connection))
            {
                Debug.WriteLine("SaveUserSettingsAsync ignoré : connexion SignalR indisponible.");
                return;
            }

            try
            {
                await connection.InvokeAsync("SaveUserSettings", username, json);
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur envoi paramètres", ex);
            }
        }

        /// <summary>
        /// Registers every user from an imported configuration on the server, including
        /// the automatic A Tous membership and the optional Secrétariat membership.
        /// </summary>
        public async Task<bool> ImportConfiguredUsersAsync(
            IEnumerable<UserInfo> users,
            IReadOnlyDictionary<string, string>? settings,
            string applicationPassword,
            DeploymentConfiguration? deploymentConfiguration = null)
        {
            if (!TryGetActiveConnection(out var connection))
                return false;

            var importedUsers = users
                .Where(user => !string.IsNullOrWhiteSpace(user.Username) && !IsProtectedUser(user.Username))
                .GroupBy(user => user.Username.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToList();

            try
            {
                await connection.InvokeAsync("ImportConfiguredUsers", importedUsers, applicationPassword);
                if (deploymentConfiguration is not null)
                    await connection.InvokeAsync(
                        "SaveDeploymentConfiguration",
                        JsonConvert.SerializeObject(deploymentConfiguration),
                        applicationPassword);
                if (settings != null)
                {
                    foreach (var user in importedUsers)
                    {
                        var entry = settings.FirstOrDefault(item =>
                            string.Equals(item.Key, user.Username, StringComparison.OrdinalIgnoreCase));
                        if (!string.IsNullOrWhiteSpace(entry.Key))
                            await connection.InvokeAsync("SaveUserSettings", user.Username, entry.Value ?? string.Empty);
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur import utilisateurs vers le serveur", ex);
                return false;
            }
        }

        public async Task<string> GetUserSettingsAsync(string username)
        {
            if (!TryGetActiveConnection(out var connection))
            {
                var connected = await TryReconnectAsync();
                if (!connected || !TryGetActiveConnection(out connection))
                    return string.Empty;
            }

            try
            {
                return await connection.InvokeAsync<string?>("GetUserSettings", username) ?? string.Empty;
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur récupération paramètres", ex);
                return string.Empty;
            }
        }

        public async Task<Dictionary<string, string>> GetMissingUserSettingsAsync(IEnumerable<string> knownUsers)
        {
            if (!TryGetActiveConnection(out var connection))
            {
                var connected = await TryReconnectAsync();
                if (!connected || !TryGetActiveConnection(out connection))
                    return new Dictionary<string, string>();
            }

            try
            {
                return await connection.InvokeAsync<Dictionary<string, string>>("GetMissingUserSettings", knownUsers);
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur récupération paramètres manquants", ex);
                return new Dictionary<string, string>();
            }
        }


        public async Task<List<Patient>> GetPatientsAsync()
        {
            if (!TryGetActiveConnection(out var connection))
            {
                var connected = await TryReconnectAsync();
                if (!connected || !TryGetActiveConnection(out connection))
                    return new List<Patient>();
            }

            try
            {
                return await connection.InvokeAsync<List<Patient>>("GetPatients");
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur récupération patients", ex);
                return new List<Patient>();
            }
        }

        public async Task UpdateRoomNameAsync(string roomName)
        {
            RoomName = roomName;
            if (!TryGetActiveConnection(out var connection))
                return;

            try
            {
                await connection.InvokeAsync("SetRoomName", roomName);
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur mise à jour nom de salle", ex);
            }
        }

        public async Task UpdateColorUserNameAsync(string color)
        {
            if (!TryGetActiveConnection(out var connection))
                return;

            try
            {
                await connection.InvokeAsync("SetColorUserName", color);
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur mise à jour couleur utilisateur", ex);
            }
        }

        /// <summary>
        /// Demande au serveur si le mot de passe applicatif est correct.
        /// Renvoie null si le serveur est injoignable ou ne connaît pas encore cette vérification.
        /// </summary>
        public async Task<bool?> VerifyApplicationPasswordAsync(string password)
        {
            if (!TryGetActiveConnection(out var connection))
                return null;

            try
            {
                return await connection.InvokeAsync<bool>("VerifyApplicationPassword", password);
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalR] Vérification du mot de passe applicatif impossible", ex, "CLI72");
                return null;
            }
        }

        /// <summary>Envoie l'avatar au serveur. Retourne son chemin (/avatars/…) ou le motif de l'échec, à afficher.</summary>
        public async Task<(string? Path, string? Error)> UploadAvatarAsync(string fileName, string base64)
        {
            if (!TryGetActiveConnection(out var connection))
                return (null, "Le serveur n'est pas connecté : l'avatar ne peut pas être partagé avec les autres postes. Réessayez une fois connecté.");

            try
            {
                var path = await connection.InvokeAsync<string>("UploadAvatar", fileName, base64);
                return string.IsNullOrWhiteSpace(path) ? (null, "Le serveur n'a pas enregistré l'image.") : (path, null);
            }
            catch (Microsoft.AspNetCore.SignalR.HubException ex)
            {
                Logger.LogException("[SignalRService] Avatar refusé par le serveur", ex);
                // Le message du serveur arrive précédé de « … HubException: ».
                var message = ex.Message;
                var marker = message.LastIndexOf("HubException: ", StringComparison.Ordinal);
                return (null, "Avatar refusé : " + (marker >= 0 ? message[(marker + "HubException: ".Length)..] : message));
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur envoi avatar", ex);
                return (null, "Envoi de l'avatar impossible : " + ex.Message);
            }
        }

        public async Task<List<string>> GetAvailableAvatarsAsync()
        {
            if (!TryGetActiveConnection(out var connection))
                return new List<string>();

            try
            {
                var avatars = await connection.InvokeAsync<List<string>>("GetAvailableAvatars");
                return avatars.Select(ToClientAvatar).ToList();
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur récupération avatars", ex);
            }
            return new List<string>();
        }

        public async Task UpdateAvatarAsync(string avatar)
        {
            if (!TryGetActiveConnection(out var connection))
                return;

            try
            {
                await connection.InvokeAsync("SetAvatar", ToServerAvatar(avatar));
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur mise à jour avatar", ex);
            }
        }

        public async Task ArchiveTakenPatientsAsync()
        {
            if (!TryGetActiveConnection(out var connection))
                return;

            try
            {
                await connection.InvokeAsync("ArchiveTakenPatients");
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur archivage patients", ex);
            }
        }

        public async Task ClearTodayPatientsAsync()
        {
            if (!TryGetActiveConnection(out var connection))
                return;

            try
            {
                await connection.InvokeAsync("ClearTodayPatients");
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur suppression patients du jour", ex);
            }
        }

        public async Task ClearTodayMessagesAsync()
        {
            if (!TryGetActiveConnection(out var connection))
                return;

            try
            {
                await connection.InvokeAsync("ClearTodayMessages");
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur suppression messages du jour", ex);
            }
        }

        public async Task GenerateSampleMessagesAsync()
        {
            if (!TryGetActiveConnection(out var connection))
                return;

            try
            {
                await connection.InvokeAsync("GenerateSampleMessages");
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur génération messages", ex);
            }
        }

        public async Task UnarchiveAllPatientsAsync()
        {
            if (!TryGetActiveConnection(out var connection))
                return;

            try
            {
                await connection.InvokeAsync("UnarchiveAllPatients");
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur désarchivage patients", ex);
            }
        }

        public async Task<List<Patient>> GetArchivedPatientsAsync()
        {
            if (!TryGetActiveConnection(out var connection))
            {
                var connected = await TryReconnectAsync();
                if (!connected || !TryGetActiveConnection(out connection))
                    return new List<Patient>();
            }

            try
            {
                return await connection.InvokeAsync<List<Patient>>("GetArchivedPatients");
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur récupération archives", ex);
                return new List<Patient>();
            }
        }

        public async Task UnarchivePatientAsync(string id)
        {
            if (!TryGetActiveConnection(out var connection))
                return;

            try
            {
                await connection.InvokeAsync("UnarchivePatient", id);
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur désarchivage patient", ex);
            }
        }
        public async Task<List<PatientLog>> GetPatientLogsAsync(string patientId)
        {
            if (!TryGetActiveConnection(out var connection))
            {
                var connected = await TryReconnectAsync();
                if (!connected || !TryGetActiveConnection(out connection))
                    return new List<PatientLog>();
            }

            try
            {
                return await connection.InvokeAsync<List<PatientLog>>("GetPatientLogs", patientId);
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur récupération historique patient", ex);
                return new List<PatientLog>();
            }
        }


        public async Task<Dictionary<string, List<string>>> GetAllGroupsAsync()
        {
            if (!TryGetActiveConnection(out var connection))
            {
                var connected = await TryReconnectAsync();
                if (!connected || !TryGetActiveConnection(out connection))
                    return new Dictionary<string, List<string>>();
            }

            try
            {
                return await connection.InvokeAsync<Dictionary<string, List<string>>>("GetAllGroupMembers");
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur r\u00e9cup\u00e9ration groupes", ex);
                return new Dictionary<string, List<string>>();
            }
        }

        public async Task<string> CreateGroupAsync(string groupName, bool isPublic, string password, string applicationPassword)
        {
            if (!TryGetActiveConnection(out var connection))
                return "Le serveur est indisponible.";
            try
            {
                return await connection.InvokeAsync<string>("CreateGroup", groupName, isPublic, password, applicationPassword);
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur création groupe", ex);
                return "Impossible de créer le groupe.";
            }
        }

        public async Task<string> AddUserToGroupAsync(string username, string groupName, string password, string applicationPassword)
        {
            if (!TryGetActiveConnection(out var connection))
                return "Le serveur est indisponible.";
            try
            {
                return await connection.InvokeAsync<string>("AddUserToGroup", username, groupName, password, applicationPassword);
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur ajout au groupe", ex);
                return "Impossible d’ajouter l’utilisateur au groupe.";
            }
        }

        public async Task RenameGroupAsync(string oldName, string newName)
        {
            if (!TryGetActiveConnection(out var connection))
            {
                var connected = await TryReconnectAsync();
                if (!connected || !TryGetActiveConnection(out connection))
                    return;
            }

            try
            {
                await connection.InvokeAsync("RenameGroup", oldName, newName);
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur renommage groupe", ex);
            }
        }

        public async Task ChangeGroupPasswordAsync(string groupName, string password)
        {
            if (!TryGetActiveConnection(out var connection))
            {
                var connected = await TryReconnectAsync();
                if (!connected || !TryGetActiveConnection(out connection))
                    return;
            }

            try
            {
                await connection.InvokeAsync("ChangeGroupPassword", groupName, password);
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur changement mot de passe groupe", ex);
            }
        }

        public async Task RemoveUserFromGroupAsync(string groupName, string username)
        {
            if (!TryGetActiveConnection(out var connection))
            {
                var connected = await TryReconnectAsync();
                if (!connected || !TryGetActiveConnection(out connection))
                    return;
            }

            try
            {
                await connection.InvokeAsync("RemoveUserFromGroup", groupName, username);
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur suppression utilisateur groupe", ex);
            }
        }

        private bool AreUserListsEqual(List<UserInfo> newList)
        {
            if (_lastServerUserList.Count != newList.Count)
                return false;

            for (int i = 0; i < _lastServerUserList.Count; i++)
            {
                var existing = _lastServerUserList[i];
                var incoming = newList[i];
                if (existing.Username != incoming.Username ||
                    existing.DisplayName != incoming.DisplayName ||
                    existing.ColorUserName != incoming.ColorUserName ||
                    existing.Note != incoming.Note ||
                    existing.Avatar != incoming.Avatar ||
                    existing.Status != incoming.Status ||
                    existing.MachineName != incoming.MachineName ||
                    existing.IsOnline != incoming.IsOnline ||
                    existing.Rooms.Count != incoming.Rooms.Count ||
                    !existing.Rooms.SequenceEqual(incoming.Rooms))
                    return false;
            }
            return true;
        }

        private void UpdateSpecialUsers()
        {
            var realUsers = ConnectedUsers.Where(u =>
                u.Username != "A Tous" &&
                u.Username != "Secrétariat" &&
                u.Username != UserInfo.IdeasUser &&
                (!string.IsNullOrEmpty(u.ConnectionId) || !u.IsOnline)).ToList();

            int totalKnown = realUsers.Count;
            int totalOnline = realUsers.Count(u => u.IsOnline);

            var allUser = ConnectedUsers.FirstOrDefault(u => u.Username == "A Tous");
            if (allUser != null)
            {
                allUser.Rooms.Clear();
                allUser.Rooms.Add($"{totalOnline}/{totalKnown}");
            }

            var secretariat = ConnectedUsers.FirstOrDefault(u => u.Username == "Secrétariat");
            if (secretariat != null)
            {
                secretariat.Rooms.Clear();
                secretariat.Rooms.Add(string.Empty);
            }

            var ideas = ConnectedUsers.FirstOrDefault(u => u.Username == UserInfo.IdeasUser);
            if (ideas != null)
            {
                ideas.Rooms.Clear();
                ideas.Rooms.Add("Vos idées et problèmes (privé)");
            }
        }

        private async Task<List<UserInfo>> BuildUserListWithGroupsAsync(IEnumerable<UserInfo> baseList)
        {
            var result = baseList.ToList();
            var groups = await GetAllGroupsAsync();

            foreach (var kvp in groups)
            {
                var name = kvp.Key;
                if (name == "A Tous")
                    continue;

                bool isSecretariat = name == "Secrétariat";
                if (!result.Any(u => u.Username == name))
                {
                    result.Add(new UserInfo
                    {
                        ConnectionId = string.Empty,
                        Username = name,
                        Avatar = isSecretariat ? "ms-appx:///Assets/secretaria.png" : "ms-appx:///Assets/earth.png",
                        Rooms = new ObservableCollection<string>(),
                        DisplayName = name,
                        ColorUserName = isSecretariat ? "Blue" : "Green",
                        IsOnline = true,
                        Status = string.Empty,
                        Note = string.Empty
                    });
                }
            }

            return result;
        }

        public async Task DisconnectAsync(bool disableReconnect = true)
        {
            if (disableReconnect)
                EnableReconnect = false;
            StopReconnectTimer();
            StopIdleMonitor();
            CloseAllLoginConflictDialogs();
            if (Connection != null)
            {
                try
                {
                    await Connection.StopAsync();
                }
                catch (Exception ex)
                {
                    Logger.LogException("[SignalRService] Erreur déconnexion", ex);
                }
            }
            _initialized = false;
        }

        public void ReportUserActivity()
        {
            if (_isAway)
            {
                _ = UpdateUserStatusAsync(false);
            }
        }

        private void StartIdleMonitor()
        {
            _idleTimer?.Dispose();
            var interval = TimeSpan.FromSeconds(Math.Clamp(_idleThreshold.TotalSeconds / 4, 1, 30));
            _idleTimer = new Timer(async _ => await CheckIdleAsync(), null, interval, interval);
        }

        private void ConfigureIdleMonitor(int seconds)
        {
            _idleThreshold = TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 86400));
            if (!string.IsNullOrWhiteSpace(_username))
                StartIdleMonitor();
        }

        private void StopIdleMonitor()
        {
            _idleTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _idleTimer?.Dispose();
            _idleTimer = null;
            _isAway = false;
        }

        private void ResetIdleStatus()
        {
            _isAway = false;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LastInputInfo
        {
            public uint cbSize;
            public uint dwTime;
        }

        [DllImport("user32.dll")]
        private static extern bool GetLastInputInfo(ref LastInputInfo plii);

        private static TimeSpan GetSystemIdleTime()
        {
            var info = new LastInputInfo { cbSize = (uint)Marshal.SizeOf<LastInputInfo>() };
            if (!GetLastInputInfo(ref info))
            {
                return TimeSpan.Zero;
            }

            var tickCount = unchecked((uint)Environment.TickCount);
            var idleMs = unchecked(tickCount - info.dwTime);
            return TimeSpan.FromMilliseconds(idleMs);
        }

        private async Task CheckIdleAsync()
        {
            if (string.IsNullOrWhiteSpace(_username))
                return;

            var idleTime = GetSystemIdleTime();
            if (idleTime < _idleThreshold)
            {
                if (_isAway)
                {
                    await UpdateUserStatusAsync(false);
                }
                return;
            }

            await UpdateUserStatusAsync(true);
        }

        private async Task UpdateUserStatusAsync(bool isAway)
        {
            if (_isAway == isAway)
                return;

            if (!TryGetActiveConnection(out var connection))
                return;

            try
            {
                await connection.InvokeAsync("UpdateIdleState", _username, isAway, RoomName);
                _isAway = isAway;
            }
            catch (Exception ex)
            {
                Logger.LogException("[SignalRService] Erreur MAJ statut utilisateur", ex);
            }
        }

        public async Task RefreshGroupsAsync()
        {
            if (_lastServerUserList.Count == 0)
                return;

            var finalList = await BuildUserListWithGroupsAsync(_lastServerUserList);

            Dispatcher?.TryEnqueue(() =>
            {
                ConnectedUsers.Clear();
                foreach (var u in finalList)
                    ConnectedUsers.Add(u);
                UpdateSpecialUsers();

                foreach (var msg in Messages.OfType<ChatMessageModel>())
                {
                    msg.SenderColor = ConnectedUsers.FirstOrDefault(c => c.Username == msg.Sender)?.ColorUserName ?? "Black";
                    msg.DestinataireColor = ConnectedUsers.FirstOrDefault(c => c.Username == msg.Destinataire)?.ColorUserName ?? "Black";
                }
            });

            await SaveUsersToDiskAsync();
        }
    }
}

namespace Client.Services
{
    /// <summary>Mise à jour disponible : version de ce poste, version la plus récente, et le paquet à ouvrir s'il est trouvé.</summary>
    public sealed record ClientUpdateNotice(string CurrentVersion, string LatestVersion, string LatestMachine, string UpdateFolder,
        string? InstallerPath, string? PackageFolder);
}
