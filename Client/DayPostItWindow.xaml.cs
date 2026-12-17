using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EyeChat.SmsMail;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinRT.Interop;

namespace Client
{
    /// <summary>
    /// Post-it EyeChat de la famille, pour le jour : s'ouvre au-dessus de StudioV quand un dossier est ouvert (sans lui prendre
    /// le clavier), enregistré sur le serveur pendant la frappe, visible dans le dossier de chaque membre et sur tous les postes.
    /// Les post-it de StudioV ne sont jamais touchés.
    /// </summary>
    public sealed partial class DayPostItWindow : Window
    {
        private readonly AppWindow _appWindow;
        private DayPostIt? _note;
        // Prochains RDV des personnes du post-it (lus dans l'agenda par le serveur), relus au changement de dossier et toutes les 2 min.
        private List<DayPostItAppointment> _appointments = new();
        private int _appointmentsFor;
        private DateTime _appointmentsAt;
        private bool _loadingAppointments;
        private static readonly TimeSpan AppointmentsMaxAge = TimeSpan.FromMinutes(2);
        private static readonly Windows.UI.Color AlreadyFixedColor = Windows.UI.Color.FromArgb(255, 0x1F, 0x5F, 0xA8);
        private static readonly Windows.UI.Color FixedTodayColor = Windows.UI.Color.FromArgb(255, 0x1B, 0x7F, 0x3A);
        private bool _loading;
        private bool _dirty;
        private CancellationTokenSource? _savePause;
        /// <summary>Membres retirés avant la première saisie (le post-it n'existe pas encore sur le serveur).</summary>
        private readonly HashSet<int> _excluded = new();
        private bool _lineDirty;
        /// <summary>Un autre poste a modifié le post-it pendant la saisie : relire dès que la saisie est enregistrée.</summary>
        private bool _refreshPending;
        private int _saving; // enregistrements en cours : une relecture pourrait renvoyer l'ancienne valeur
        private bool Busy => _dirty || _lineDirty || _saving > 0 || PendingForShown;

        /// <summary>Une ligne de ce post-it attend le serveur : on ne réaffiche pas l'ancienne version par-dessus.</summary>
        private bool PendingForShown
        {
            get { lock (_pendingLines) return _note != null && _note.Members.Any(m => _pendingLines.ContainsKey(m.PatientId)); }
        }
        private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _refreshTimer;
        private CancellationTokenSource? _linePause;

        public DayPostItWindow()
        {
            InitializeComponent();
            var id = Win32Interop.GetWindowIdFromWindow(WindowNative.GetWindowHandle(this));
            _appWindow = AppWindow.GetFromWindowId(id);
            if (_appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsAlwaysOnTop = true;
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = true; // la croix réduit le post-it dans la barre des tâches
            }
            PlaceFromSettings(id);
            _appWindow.Changed += AppWindow_Changed;
            // Raccourcis : ils remplissent les champs, qui restent en saisie libre.
            foreach (var cotation in DayPostItLine.CommonCotations)
                CotationShortcuts.Children.Add(Shortcut(cotation, () => CotationBox.Text = Toggle(CotationBox.Text, cotation)));
            for (var row = 0; row < DayPostItLine.DelayRows.Length; row++)
            {
                var (unit, values) = DayPostItLine.DelayRows[row];
                DelayShortcuts.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var label = new TextBlock { Text = unit, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x44, 0x44, 0x44)), VerticalAlignment = VerticalAlignment.Center };
                Grid.SetRow(label, row);
                DelayShortcuts.Children.Add(label);
                var buttons = new Controls.WrapPanel { HorizontalSpacing = 3, VerticalSpacing = 3 };
                foreach (var (text, written) in values)
                {
                    var button = Shortcut(text, () => { DelayBox.Text = written; });
                    ToolTipService.SetToolTip(button, written);
                    buttons.Children.Add(button);
                }
                Grid.SetRow(buttons, row);
                Grid.SetColumn(buttons, 1);
                DelayShortcuts.Children.Add(buttons);
            }
            foreach (var ordo in DayPostItLine.Ordonnances)
                OrdoShortcuts.Children.Add(Shortcut(ordo, () => OrdoBox.Text = Toggle(OrdoBox.Text, ordo)));
            ApplyMode();
            // La croix réduit le post-it dans la barre des tâches (un clic sur son icône le fait revenir) ; il revient aussi
            // tout seul au prochain dossier ouvert. Il n'est caché que quand le dossier est fermé dans StudioV.
            _appWindow.Closing += async (_, args) =>
            {
                if (_exiting) return; // EyeChat se ferme : le post-it se ferme vraiment
                args.Cancel = true;
                await SaveAllAsync();
                if (_appWindow.Presenter is OverlappedPresenter p) p.Minimize();
            };
            // Relecture de sécurité (avis perdu pendant une coupure réseau…) : seulement la base des post-it, pas Access.
            _refreshTimer = DispatcherQueue.CreateTimer();
            _refreshTimer.Interval = TimeSpan.FromSeconds(15);
            _refreshTimer.Tick += async (_, _) =>
            {
                await FlushPendingLinesAsync(); // lignes saisies pendant une coupure du serveur
                if (_dirty && _saving == 0) await SaveNowAsync(); // note restée non enregistrée (coupure) : nouvel essai
                if (_note != null && _appWindow.IsVisible) await RefreshAsync();
            };
            _refreshTimer.Start();
        }

        /// <summary>Raccourci : ajoute le code au champ, ou le retire s'il y est déjà (« CS V3F »).</summary>
        private static string Toggle(string text, string code)
        {
            var parts = (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
            if (parts.RemoveAll(p => string.Equals(p, code, StringComparison.OrdinalIgnoreCase)) == 0) parts.Add(code);
            return string.Join(" ", parts);
        }

        /// <summary>
        /// Fenêtre principale d'EyeChat active (raccourci F9 à F12, Ctrl+E, clic) : le post-it ne reste pas au-dessus, il ne doit
        /// pas cacher la fenêtre de déclaration du patient. Retour dans StudioV : il repasse au-dessus de tout.
        /// </summary>
        public void StayAboveAll(bool above)
        {
            if (_appWindow.Presenter is OverlappedPresenter presenter && presenter.IsAlwaysOnTop != above)
                presenter.IsAlwaysOnTop = above;
        }

        private static Button Shortcut(string text, Action click)
        {
            var button = new Button { Content = text, FontSize = 12, Padding = new Thickness(6, 1, 6, 1), MinWidth = 0 };
            button.Click += (_, _) => click();
            return button;
        }

        private bool _exiting;

        /// <summary>
        /// Fermeture d'EyeChat : enregistre la saisie en cours (5 s au plus), puis ferme vraiment le post-it.
        /// Sans cela, le post-it (dont la croix ne fait que réduire) restait ouvert et gardait EyeChat en marche après sa fermeture.
        /// </summary>
        public async Task CloseForExitAsync()
        {
            if (_exiting) return;
            _exiting = true;
            _refreshTimer.Stop();
            try { await SaveAllAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception ex) { Helpers.Logger.Log("[PostIt] Enregistrement à la fermeture d'EyeChat non terminé : " + ex.GetType().Name); }
            try { Close(); } catch (Exception ex) { Helpers.Logger.Log("[PostIt] Fermeture : " + ex.GetType().Name); }
        }

        private async Task SaveAllAsync()
        {
            await SaveLineNowAsync();
            await SaveNowAsync();
        }

        /// <summary>
        /// Taille et place enregistrées sur ce poste (sinon 520 × 640 en haut à droite), gardées dans l'écran
        /// (un écran débranché ne laisse pas le post-it hors de vue).
        /// </summary>
        private void PlaceFromSettings(Microsoft.UI.WindowId id)
        {
            var machine = Helpers.MachineConfig.Load();
            var width = Math.Max(360, machine.PostItWindowWidth ?? 520);
            var height = Math.Max(300, machine.PostItWindowHeight ?? 640);
            var display = machine.PostItWindowX is int sx && machine.PostItWindowY is int sy
                ? DisplayArea.GetFromPoint(new Windows.Graphics.PointInt32(sx + 40, sy + 20), DisplayAreaFallback.Primary)
                : DisplayArea.GetFromWindowId(id, DisplayAreaFallback.Primary);
            var area = display.WorkArea;
            width = Math.Min(width, area.Width);
            height = Math.Min(height, area.Height);
            var x = machine.PostItWindowX ?? area.X + area.Width - width - 20;
            var y = machine.PostItWindowY ?? area.Y + 20;
            x = Math.Clamp(x, area.X, area.X + area.Width - width);
            y = Math.Clamp(y, area.Y, area.Y + area.Height - height);
            _appWindow.MoveAndResize(new Windows.Graphics.RectInt32(x, y, width, height));
        }

        private CancellationTokenSource? _placeSave;

        /// <summary>Post-it déplacé ou redimensionné : enregistré pour ce poste (une fois le geste fini).</summary>
        private async void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
        {
            if (!args.DidPositionChange && !args.DidSizeChange) return;
            if (!sender.IsVisible || sender.Presenter is OverlappedPresenter { State: not OverlappedPresenterState.Restored }) return;
            _placeSave?.Cancel();
            var cts = _placeSave = new CancellationTokenSource();
            try { await Task.Delay(700, cts.Token); } catch (TaskCanceledException) { return; }
            var (position, size) = (sender.Position, sender.Size);
            if (size.Width < 100 || size.Height < 100) return;
            Helpers.MachineConfig.Update(c =>
            {
                c.PostItWindowX = position.X;
                c.PostItWindowY = position.Y;
                c.PostItWindowWidth = size.Width;
                c.PostItWindowHeight = size.Height;
            });
        }

        /// <summary>Post-it affiché ou modifié (null : dossier fermé) : le widget de la barre des tâches se met à jour.</summary>
        public static event Action<DayPostIt?>? NoteShown;

        /// <summary>Le post-it affiché, avec la ligne en cours de saisie (pas encore enregistrée) à la place de l'ancienne.</summary>
        private void NotifyWidget()
        {
            if (NoteShown == null) return;
            if (_note == null) { NoteShown(null); return; }
            var line = LineToCheck();
            var copy = new DayPostIt
            {
                PatientId = _note.PatientId, Day = _note.Day, Text = _note.Text, Color = _note.Color, Members = _note.Members,
                Lines = _note.Lines.Where(l => line == null || l.PatientId != line.PatientId).ToList(),
            };
            if (line != null) copy.Lines.Add(line);
            try { NoteShown(copy); } catch (Exception ex) { Helpers.Logger.Log("[Widget] " + ex.GetType().Name); }
        }

        /// <summary>Clic sur le widget : le post-it revient (s'il y a un dossier ouvert).</summary>
        public void BringBack()
        {
            if (_note != null) ShowWithoutFocus();
        }

        public int? PatientId => _note?.PatientId;

        /// <summary>Mode choisi pour ce poste sur le serveur (Configuration → Postes) ; vide : réglé sur le poste.</summary>
        public static string ServerMode => DayPostItMode.Normalize(Client.Helpers.MachineConfig.Load().DayPostItServerMode);

        // Réglages du poste (configuration de la machine), pas de l'utilisateur connecté.
        public static bool Enabled => ServerMode switch
        {
            DayPostItMode.Off => false,
            DayPostItMode.Edit or DayPostItMode.Read => true,
            _ => Client.Helpers.MachineConfig.Load().DayPostItEnabled,
        };

        /// <summary>Saisie de la ligne du patient sur ce poste ; désactivée (encaissement) : seulement le post-it de la famille.</summary>
        public static bool LineEditing => ServerMode switch
        {
            DayPostItMode.Edit => true,
            DayPostItMode.Read => false,
            _ => Client.Helpers.MachineConfig.Load().DayPostItLineEditing,
        };

        /// <summary>Applique le réglage du poste : champ 1 visible ou non (le champ 2 montre alors toutes les lignes).</summary>
        public void ApplyMode()
        {
            LinePanel.Visibility = LineEditing || _correcting != null ? Visibility.Visible : Visibility.Collapsed;
            ShowFamilyLines();
        }

        /// <summary>
        /// Patient dont on corrige la ligne avec « Corriger » (autre membre, ou poste en lecture seule) ; null : la ligne du
        /// dossier ouvert (postes en saisie).
        /// </summary>
        private int? _correcting;
        private int EditedPatientId => _correcting ?? _note!.PatientId;

        private async void Correct_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: int patient } || _note == null) return;
            await SaveLineNowAsync();
            _correcting = patient == _note.PatientId && LineEditing ? null : patient;
            Services.Telemetry.Usage("postit.corriger", LineEditing ? "poste en saisie" : "poste en lecture seule");
            Show(_note);
            CotationBox.Focus(FocusState.Programmatic);
        }

        private async void EndCorrection_Click(object sender, RoutedEventArgs e)
        {
            await SaveLineNowAsync();
            _correcting = null;
            if (_note == null) return;
            try { Show(await Server().InvokeAsync<DayPostIt>("DayPostItGet", _note.PatientId)); }
            catch (Exception) { Show(_note); }
        }

        private static HubConnection Server() => App.ChatService.GetSmsMailHistoryConnection();

        /// <summary>
        /// Dossier ouvert dans StudioV : post-it du jour du patient (enregistre d'abord celui en cours). Avec
        /// <paramref name="onlyIfExists"/> (simple ouverture, pas de nouvelle consultation), la fenêtre ne s'ouvre que si la
        /// famille a déjà un post-it aujourd'hui ; sinon elle se cache.
        /// </summary>
        /// <summary>Demande le post-it du jour au serveur (lancé dès l'ouverture du dossier) ; null si le serveur ne répond pas.</summary>
        /// <summary>Date de la consultation d'après son numéro (base Access, par le serveur), ou null.</summary>
        public async Task<DateTime?> ConsultationDateAsync(int patientId, int consultation)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var date = await Server().InvokeAsync<DateTime?>("StudioConsultationDate", patientId, consultation);
                Services.Telemetry.Timing("postit.date-base", watch.Elapsed, date.HasValue ? "trouvée" : "absente");
                return date;
            }
            catch (Exception) { return null; } // serveur ancien ou indisponible : les onglets de StudioV suffisent
        }

        public async Task<DayPostIt?> FetchAsync(int patientId)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var note = await Server().InvokeAsync<DayPostIt>("DayPostItGet", patientId);
                Services.Telemetry.Action("postit.lecture", true, watch.Elapsed);
                Services.Telemetry.Timing("postit.lecture", watch.Elapsed);
                return note;
            }
            catch (Exception) { Services.Telemetry.Action("postit.lecture", false, watch.Elapsed); return null; }
        }

        /// <summary>Post-it d'un jour passé (lecture seule) ; null s'il n'y en a pas eu, ou serveur ancien.</summary>
        public async Task<DayPostIt?> FetchDayAsync(int patientId, DateTime day)
        {
            try { return await Server().InvokeAsync<DayPostIt?>("DayPostItGetDay", patientId, day.Date); }
            catch (Exception) { return null; }
        }

        public async Task ShowForAsync(int patientId, bool onlyIfExists = false, Task<DayPostIt?>? prefetched = null)
        {
            // Une saisie en attente est enregistrée d'abord : le post-it demandé en avance ne la contient pas, on le redemande.
            var hadPending = _dirty || _lineDirty;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await SaveAllAsync();
            try
            {
                var note = (prefetched != null && !hadPending ? await prefetched : null) ?? await Server().InvokeAsync<DayPostIt>("DayPostItGet", patientId);
                if (onlyIfExists && !note.UpdatedAt.HasValue)
                {
                    // Toujours cachée (IsVisible peut être faux après une restauration par Windows) et oubliée :
                    // le post-it du dossier précédent ne revient plus au clic sur le widget.
                    if (_note?.PatientId != patientId) { _appWindow.Hide(); _note = null; NoteShown?.Invoke(null); }
                    return;
                }
                if (_note?.PatientId != patientId) { _excluded.Clear(); _correcting = null; }
                if (!onlyIfExists) MarkTodayConsultation(patientId); // consultation du jour ouverte ici : la cotation est attendue
                Show(note);
                ShowWithoutFocus();
                Services.Telemetry.Action("postit.affichage", true, watch.Elapsed);
            }
            catch (Exception ex)
            {
                Services.Telemetry.Action("postit.affichage", false, watch.Elapsed);
                StatusText.Text = "Post-it indisponible : " + ex.Message;
            }
        }

        /// <summary>Affiche (ou fait revenir s'il était réduit) le post-it au-dessus de StudioV, sans lui prendre le clavier.</summary>
        private void ShowWithoutFocus()
        {
            _appWindow.Show(false);
            if (_appWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized })
                ShowWindow(WindowNative.GetWindowHandle(this), SwShowNoActivate);
        }

        private const int SwShowNoActivate = 4;
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr window, int command);

        /// <summary>Dossier fermé dans StudioV : enregistre et cache la fenêtre.</summary>
        /// <param name="checkExamList">Fermeture du dossier dans StudioV : vérifier qu'un patient coté OR ou V3F est bien dans la
        /// liste des patients d'EyeChat (examen de l'orthoptiste).</param>
        public async Task HideForClosedDossierAsync(bool checkExamList = false)
        {
            var line = LineToCheck();
            await SaveAllAsync();
            if (_appWindow.IsVisible) _appWindow.Hide();
            NoteShown?.Invoke(null); // dossier fermé : le widget l'indique
            if (checkExamList && line != null) { await CheckExamListAsync(line); CheckMissingCotation(line); }
        }

        /// <summary>
        /// Ligne du patient affiché, avec son nom (la saisie ne contient pas le nom : sans lui la vérification ne se faisait jamais).
        /// </summary>
        private DayPostItLine? LineToCheck()
        {
            if (_note == null) return null;
            var line = _correcting == null ? CurrentLine() : _note.Lines.FirstOrDefault(l => l.PatientId == _note.PatientId);
            if (line == null) return null;
            if (string.IsNullOrWhiteSpace(line.Name))
                line.Name = _note.Lines.FirstOrDefault(l => l.PatientId == line.PatientId && !string.IsNullOrWhiteSpace(l.Name))?.Name
                    ?? _note.Members.FirstOrDefault(m => m.PatientId == line.PatientId)?.Name ?? "";
            return line;
        }

        /// <summary>Un autre dossier est ouvert sans fermer le précédent : la ligne du patient quitté est vérifiée aussi.</summary>
        public async Task CheckLeavingPatientAsync(int nextPatient)
        {
            if (_note == null || EditedPatientId == nextPatient || EditedPatientId <= 0) return;
            if (LineToCheck() is { } line) { await CheckExamListAsync(line); CheckMissingCotation(line); }
        }

        /// <summary>Consultations du jour ouvertes sur ce poste (post-it en saisie) : seules elles attendent une cotation.</summary>
        private readonly HashSet<int> _todayConsultations = new();
        private readonly HashSet<int> _missingNotified = new();
        private DateTime _todayConsultationsDay;

        private void MarkTodayConsultation(int patientId)
        {
            if (_todayConsultationsDay != DateTime.Today) { _todayConsultations.Clear(); _missingNotified.Clear(); _todayConsultationsDay = DateTime.Today; }
            if (patientId > 0 && LineEditing) _todayConsultations.Add(patientId);
        }

        /// <summary>
        /// Dossier d'une consultation du jour fermé sans cotation dans le post-it : notification qui reste jusqu'à « Acquitter »
        /// (une fois par patient et par jour). Réglage du poste, désactivé par défaut (à activer sur les postes qui cotent).
        /// </summary>
        private void CheckMissingCotation(DayPostItLine line)
        {
            if (Helpers.AppSettings.Get(Helpers.PatientNotification.MissingCotationKey, "False") != "True" || !LineEditing) return;
            if (_todayConsultationsDay != DateTime.Today || !_todayConsultations.Contains(line.PatientId)) return;
            if (!string.IsNullOrWhiteSpace(line.Cotation) || !_missingNotified.Add(line.PatientId)) return;
            Services.Telemetry.Decision("postit.cotation-manquante", "alerte");
            var name = string.IsNullOrWhiteSpace(line.Name) ? "Ce patient" : line.Name.Trim();
            var notification = new Microsoft.Windows.AppNotifications.Builder.AppNotificationBuilder()
                .AddText("Cotation manquante")
                .AddText($"{name} : le dossier est fermé sans cotation dans le post-it du jour.")
                .SetScenario(Microsoft.Windows.AppNotifications.Builder.AppNotificationScenario.Reminder)
                .AddButton(new Microsoft.Windows.AppNotifications.Builder.AppNotificationButton("Acquitter")
                    .AddArgument(Helpers.Notifications.ActionKey, Helpers.Notifications.Acknowledge))
                .BuildNotification();
            Helpers.Notifications.Show(notification, "Cotation manquante");
        }

        /// <summary>
        /// Cotation OR ou V3F : le patient doit être dans la liste des patients d'EyeChat (examens du jour, en attente ou faits).
        /// Absent → notification Windows, pour le déclarer avant de l'oublier.
        /// </summary>
        private (int, string, DateTime)? _lastExamCheck;

        /// <summary>Patients dont la ligne a été saisie sur ce poste aujourd'hui : seule la personne qui a coté reçoit l'alerte.</summary>
        private readonly HashSet<int> _editedHere = new();
        private DateTime _editedHereDay;

        private void MarkEditedHere(int patientId)
        {
            if (_editedHereDay != DateTime.Today) { _editedHere.Clear(); _editedHereDay = DateTime.Today; }
            if (patientId > 0) _editedHere.Add(patientId);
        }

        /// <summary>Ligne écrite ici (saisie sur ce poste aujourd'hui, ou dernier auteur = utilisateur connecté).</summary>
        private bool EditedHere(DayPostItLine line)
        {
            if (_editedHereDay == DateTime.Today && _editedHere.Contains(line.PatientId)) return true;
            var saved = _note?.Lines.FirstOrDefault(l => l.PatientId == line.PatientId);
            return saved?.UpdatedAt?.Date == DateTime.Today && !string.IsNullOrWhiteSpace(saved.UpdatedBy)
                && string.Equals(saved.UpdatedBy.Trim(), App.UserName.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        private async Task CheckExamListAsync(DayPostItLine line)
        {
            if (Helpers.AppSettings.Get(Helpers.PatientNotification.CheckExamListKey, "False") != "True") return; // vérification désactivée (réglage du poste, par défaut)
            var exam = DayPostItLine.ExamIn(line.Cotation);
            if (exam == null || string.IsNullOrWhiteSpace(line.Name)) return;
            // Seulement chez la personne qui a coté (pas l'encaissement ni un autre poste qui ouvre le dossier ensuite).
            if (!EditedHere(line)) { Services.Telemetry.Decision("postit.verif-liste", "coté sur un autre poste → pas d'alerte ici"); return; }
            // Dossier fermé puis autre dossier ouvert : une seule vérification pour la même ligne.
            var key = (line.PatientId, exam, DateTime.Today);
            if (_lastExamCheck == key) return;
            _lastExamCheck = key;
            try
            {
                var waiting = await Server().InvokeAsync<List<Client.Models.Patient>>("GetPatients");
                var done = await Server().InvokeAsync<List<Client.Models.Patient>>("GetArchivedPatients");
                var listed = waiting.Concat(done).Select(p => (p.LastName ?? "", p.FirstName ?? ""));
                if (DayPostItLine.InExamList(line.Name, listed))
                {
                    Services.Telemetry.Decision("postit.verif-liste", "présent");
                    return;
                }
                Services.Telemetry.Decision("postit.verif-liste", "absent → alerte");
                // Rappel : reste à l'écran jusqu'au clic sur « Acquitter » (une notification ordinaire disparaissait en quelques secondes).
                var notification = new Microsoft.Windows.AppNotifications.Builder.AppNotificationBuilder()
                    .AddText("Patient absent de la liste EyeChat")
                    .AddText($"{line.Name} est coté {exam} mais n'est pas dans la liste des patients d'EyeChat. Pensez à l'ajouter.")
                    .SetScenario(Microsoft.Windows.AppNotifications.Builder.AppNotificationScenario.Reminder)
                    .AddButton(new Microsoft.Windows.AppNotifications.Builder.AppNotificationButton("Acquitter")
                        .AddArgument(Helpers.Notifications.ActionKey, Helpers.Notifications.Acknowledge))
                    .BuildNotification();
                Helpers.Notifications.Show(notification, "Vérification de la liste des patients");
            }
            catch (Exception ex) { Services.Telemetry.Error("postit.verif-liste", ex); } // serveur indisponible : pas de vérification
        }

        /// <summary>Un autre poste a modifié un post-it : relecture si c'est celui affiché et qu'il n'est pas en cours de saisie.</summary>
        public async Task RefreshIfShownAsync(IReadOnlyCollection<int> patients)
        {
            if (_note == null || !patients.Contains(_note.PatientId) || !_appWindow.IsVisible) return;
            await RefreshAsync();
        }

        /// <summary>Relit le post-it affiché ; pendant une saisie, la relecture attend que la saisie soit enregistrée.</summary>
        private async Task RefreshAsync()
        {
            var note = _note;
            if (note == null) return;
            if (Busy) { _refreshPending = true; return; }
            _refreshPending = false;
            try
            {
                var fresh = await Server().InvokeAsync<DayPostIt>("DayPostItGet", note.PatientId);
                // Entre-temps : autre dossier ouvert, ou saisie commencée → on ne l'écrase pas.
                if (!ReferenceEquals(_note, note) || Busy) { _refreshPending = ReferenceEquals(_note, note); return; }
                if (Same(note, fresh)) return; // rien de changé : on ne touche pas aux champs (curseur, sélection)
                Show(fresh);
            }
            catch (Exception) { }
        }

        /// <summary>Ne réécrit le champ que s'il change : le curseur reste en place lors d'une relecture.</summary>
        private static void Set(TextBox box, string text)
        {
            if (box.Text != text) box.Text = text;
        }

        private static bool Same(DayPostIt a, DayPostIt b)
        {
            static string Key(DayPostIt n) => n.Text + "|" + n.Revision + "|" + string.Join(";", n.Members.Select(m => $"{m.PatientId}:{m.AppointmentTime:HHmm}"))
                + "|" + string.Join(";", n.Lines.OrderBy(l => l.PatientId).Select(l => $"{l.PatientId}:{l.Display()}:{l.UpdatedAt:O}"));
            return Key(a) == Key(b);
        }

        private void Show(DayPostIt note)
        {
            _loading = true;
            _note = note;
            Set(NoteText, note.Text);
            _dirty = false;
            // Correction d'une personne qui n'est plus dans ce post-it : on revient au dossier ouvert.
            if (_correcting is int c && note.Members.All(m => m.PatientId != c)) _correcting = null;
            var edited = _correcting ?? note.PatientId;
            var mine = note.Lines.FirstOrDefault(l => l.PatientId == edited);
            var me = note.Members.FirstOrDefault(m => m.PatientId == edited);
            var name = mine?.Name ?? me?.Name ?? "";
            PatientName.Text = _correcting != null ? "Correction : " + name : name;
            EndCorrectionButton.Visibility = _correcting != null ? Visibility.Visible : Visibility.Collapsed;
            LinePanel.Visibility = LineEditing || _correcting != null ? Visibility.Visible : Visibility.Collapsed;
            Set(CotationBox, mine?.Cotation ?? "");
            Set(DelayBox, mine?.Delay ?? "");
            Set(OrdoBox, mine?.Ordo ?? "");
            Set(CommentBox, mine?.Comment ?? "");
            if (FixedBox.IsChecked != (mine?.Fixed == true)) FixedBox.IsChecked = mine?.Fixed == true;
            FixedBox.IsEnabled = DayPostItLine.CanBeFixed(DelayBox.Text);
            _shownNote = NoteText.Text;
            _shownLine = LineKey();
            _lineDirty = false;
            _loading = false;
            ShowFamilyLines();
            var fr = CultureInfo.GetCultureInfo("fr-FR");
            // Seulement ceux qui ont rendez-vous aujourd'hui : les autres membres de la famille ne sont pas affichés.
            var today = note.Members.Where(m => m.AppointmentTime.HasValue).Select(m => $"{m.Name} {m.AppointmentTime:HH:mm}").ToList();
            FamilyText.Text = today.Count == 0 ? "Aucun rendez-vous aujourd'hui dans la famille."
                : (today.Count > 1 ? "Rendez-vous aujourd'hui : " : "Rendez-vous aujourd'hui : ") + string.Join(", ", today);
            Title = "Post-it du " + note.Day.ToString("dddd d MMMM", fr);
            ShowMembers(note);
            ShowAppointments();
            if (note.PatientId != _appointmentsFor || DateTime.Now - _appointmentsAt > AppointmentsMaxAge) _ = LoadAppointmentsAsync(note.PatientId);
            StatusText.Text = note.UpdatedAt.HasValue ? $"Écrit par {note.UpdatedBy} à {note.UpdatedAt:HH:mm}." : "Pas encore de post-it aujourd'hui pour cette famille.";
            NotifyWidget();
        }

        /// <summary>
        /// Champ 2 : les lignes des autres membres (déjà saisies dans leur dossier), comme le post-it StudioV. Ceux qui viennent
        /// aujourd'hui sans ligne sont signalés « à saisir ».
        /// </summary>
        private void ShowFamilyLines()
        {
            if (_note == null) return;
            FamilyLinesPanel.Children.Clear();
            // La ligne en cours de saisie (champ 1) n'est pas répétée ; poste en lecture seule sans correction : toutes les lignes.
            var editingPanel = LineEditing || _correcting != null;
            var edited = _correcting ?? _note.PatientId;
            var lines = _note.Lines.Where(l => !l.IsEmpty && (!editingPanel || l.PatientId != edited))
                .OrderBy(l => l.PatientId == _note.PatientId ? 0 : 1).ToList();
            for (var i = 0; i < lines.Count; i++)
            {
                if (i > 0) FamilyLinesPanel.Children.Add(new TextBlock { Text = "*****************************", Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Black), FontSize = 12 });
                var row = new Grid { ColumnSpacing = 6 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(new TextBlock
                {
                    Text = lines[i].Display(), FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
                    Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Black), IsTextSelectionEnabled = true,
                });
                var fix = new Button { Content = "Corriger", FontSize = 11, Padding = new Thickness(8, 1, 8, 1), VerticalAlignment = VerticalAlignment.Top, Tag = lines[i].PatientId };
                ToolTipService.SetToolTip(fix, "Corriger la ligne de cette personne (sans ouvrir son dossier)");
                fix.Click += Correct_Click;
                Grid.SetColumn(fix, 1);
                row.Children.Add(fix);
                FamilyLinesPanel.Children.Add(row);
            }
            var waiting = _note.Members.Where(m => (!editingPanel || m.PatientId != edited) && m.AppointmentTime.HasValue && lines.All(l => l.PatientId != m.PatientId))
                .Select(m => m.Name).ToList();
            if (waiting.Count > 0)
                FamilyLinesPanel.Children.Add(new TextBlock
                {
                    Text = "À saisir : " + string.Join(", ", waiting), FontSize = 14, TextWrapping = TextWrapping.Wrap,
                    Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Black),
                });
            FamilyLinesPanel.Visibility = FamilyLinesPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private DayPostItLine CurrentLine() => new()
        {
            PatientId = EditedPatientId,
            Cotation = CotationBox.Text,
            Delay = DelayBox.Text,
            Fixed = FixedBox.IsChecked == true && DayPostItLine.CanBeFixed(DelayBox.Text),
            Ordo = OrdoBox.Text,
            Comment = CommentBox.Text,
        };

        private void Line_TextChanged(object sender, TextChangedEventArgs e) => OnLineChanged();
        private void Line_Toggled(object sender, RoutedEventArgs e) => OnLineChanged();

        private async void OnLineChanged()
        {
            if (_loading || _note == null || LineKey() == _shownLine) return;
            // « 2 » : on ne fixe pas le RDV, pas de « ok ».
            var canFix = DayPostItLine.CanBeFixed(DelayBox.Text);
            FixedBox.IsEnabled = canFix;
            if (!canFix && FixedBox.IsChecked == true) { _loading = true; FixedBox.IsChecked = false; _loading = false; }
            _lineDirty = true;
            MarkEditedHere(EditedPatientId);
            NotifyWidget();
            StatusText.Text = "Modification… " + CurrentLine().Display().Replace("\n", " / ").Trim();
            _linePause?.Cancel();
            var pause = _linePause = new CancellationTokenSource();
            try { await Task.Delay(1000, pause.Token); } catch (TaskCanceledException) { return; }
            await SaveLineNowAsync();
        }

        /// <summary>Enregistre la ligne du patient ouvert : chaque poste n'écrit que la sienne, pas de conflit entre deux dossiers.</summary>
        private async Task SaveLineNowAsync()
        {
            if (!_lineDirty || _note == null) return;
            _linePause?.Cancel();
            var note = _note;
            var line = CurrentLine();
            var sentKey = LineKey();
            _lineDirty = false;
            _saving++;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                try
                {
                    await Server().InvokeAsync("DayPostItSaveLine", line, _excluded.ToList());
                    Services.Telemetry.Usage("postit.ligne");
                    Services.Telemetry.Action("postit.enregistrement-ligne", true, watch.Elapsed);
                    Services.Telemetry.Timing("postit.enregistrement-ligne", watch.Elapsed);
                    lock (_pendingLines) _pendingLines.Remove(line.PatientId); // plus récente que la ligne en attente
                }
                finally { _saving--; }
                if (!ReferenceEquals(_note, note)) return;
                _shownLine = sentKey; // ce qui est maintenant sur le serveur
                StatusText.Text = line.IsEmpty ? "Ligne effacée." : $"Enregistré à {DateTime.Now:HH:mm} : {line.Display().Replace("\n", " / ").Trim()}";
                if (_refreshPending && !Busy) { await RefreshAsync(); return; }
                if (!note.UpdatedAt.HasValue && !line.IsEmpty)
                {
                    // Première saisie : le post-it de la famille existe maintenant sur le serveur.
                    var saved = await Server().InvokeAsync<DayPostIt>("DayPostItGet", note.PatientId);
                    if (ReferenceEquals(_note, note))
                    {
                        note.UpdatedAt = saved.UpdatedAt ?? DateTime.Now;
                        note.Members = saved.Members; note.Revision = saved.Revision; note.Lines = saved.Lines;
                        _excluded.Clear();
                        ShowMembers(note);
                    }
                }
            }
            catch (Exception ex)
            {
                // Pas de serveur (veille de Windows, réseau coupé…) : la ligne est gardée et renvoyée dès son retour, même si
                // un autre dossier est ouvert entre-temps.
                lock (_pendingLines) _pendingLines[line.PatientId] = (line, _excluded.ToList());
                StatusText.Text = "Pas de connexion au serveur : la ligne sera enregistrée dès son retour.";
                Services.Telemetry.Error("postit.ligne-en-attente", ex);
                Services.Telemetry.Action("postit.enregistrement-ligne", false, watch.Elapsed);
            }
        }

        /// <summary>Lignes non enregistrées faute de serveur, par patient (la plus récente) : renvoyées toutes les 15 s.</summary>
        private readonly Dictionary<int, (DayPostItLine Line, List<int> Excluded)> _pendingLines = new();

        private async Task FlushPendingLinesAsync()
        {
            List<KeyValuePair<int, (DayPostItLine Line, List<int> Excluded)>> pending;
            lock (_pendingLines) pending = _pendingLines.ToList();
            foreach (var (patient, entry) in pending)
            {
                try { await Server().InvokeAsync("DayPostItSaveLine", entry.Line, entry.Excluded); }
                catch (Exception) { Services.Telemetry.Action("postit.rattrapage-ligne", false); return; } // toujours pas de serveur : nouvel essai au prochain passage
                Services.Telemetry.Action("postit.rattrapage-ligne", true);
                lock (_pendingLines)
                    if (_pendingLines.TryGetValue(patient, out var current) && ReferenceEquals(current.Line, entry.Line)) _pendingLines.Remove(patient);
                Services.Telemetry.Usage("postit.ligne-rattrapee");
                if (_note != null && _note.Members.Any(m => m.PatientId == patient))
                    StatusText.Text = $"Connexion revenue : ligne enregistrée à {DateTime.Now:HH:mm}.";
            }
        }

        /// <summary>Prochains RDV de la famille, sans bloquer l'affichage du post-it.</summary>
        private async Task LoadAppointmentsAsync(int patientId)
        {
            if (_loadingAppointments) return;
            _loadingAppointments = true;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var found = await Server().InvokeAsync<List<DayPostItAppointment>>("DayPostItAppointments", patientId);
                Services.Telemetry.Action("postit.prochains-rdv", true, clock.Elapsed);
                if (_note?.PatientId != patientId) return;
                _appointments = found ?? new();
                _appointmentsFor = patientId;
                _appointmentsAt = DateTime.Now;
                ShowAppointments();
            }
            catch (Exception ex)
            {
                Services.Telemetry.Action("postit.prochains-rdv", false, clock.Elapsed);
                Services.Telemetry.Error("postit.prochains-rdv", ex);
                _appointmentsAt = DateTime.Now; // nouvel essai au prochain rafraîchissement, pas en boucle
            }
            finally { _loadingAppointments = false; }
        }

        /// <summary>
        /// « Prochains RDV » : pour chaque personne du post-it (venue aujourd'hui, ayant une ligne ou un RDV à venir), ses trois
        /// prochains RDV ; en bleu ceux déjà fixés avant aujourd'hui, en vert gras ceux fixés aujourd'hui.
        /// </summary>
        private void ShowAppointments()
        {
            AppointmentsPanel.Children.Clear();
            if (_note == null || _appointmentsFor != _note.PatientId) { AppointmentsBox.Visibility = Visibility.Collapsed; return; }
            var fr = CultureInfo.GetCultureInfo("fr-FR");
            var people = _note.Members
                .Where(m => m.AppointmentTime.HasValue || _note.Lines.Any(l => l.PatientId == m.PatientId && !l.IsEmpty) || _appointments.Any(a => a.PatientId == m.PatientId))
                .OrderBy(m => m.PatientId == _note.PatientId ? 0 : 1).ToList();
            if (people.Count == 0) { AppointmentsBox.Visibility = Visibility.Collapsed; return; }
            Microsoft.UI.Xaml.Media.SolidColorBrush B(Windows.UI.Color c) => new(c);
            var black = B(Windows.UI.Color.FromArgb(255, 0x1A, 0x1A, 0x1A));
            AppointmentsPanel.Children.Add(new TextBlock { Text = "Prochains RDV", FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = black });
            foreach (var person in people)
            {
                AppointmentsPanel.Children.Add(new TextBlock { Text = person.Name, FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = black, Margin = new Thickness(0, 4, 0, 0), IsTextSelectionEnabled = true });
                var mine = _appointments.Where(a => a.PatientId == person.PatientId).OrderBy(a => a.Start).ToList();
                if (mine.Count == 0)
                {
                    AppointmentsPanel.Children.Add(new TextBlock { Text = "aucun RDV à venir", FontSize = 14, Foreground = B(Windows.UI.Color.FromArgb(255, 0x6B, 0x6B, 0x6B)) });
                    continue;
                }
                var pills = new Controls.WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6 };
                foreach (var a in mine)
                {
                    var today = a.FixedToday;
                    var text = a.Start.ToString(a.Start.TimeOfDay == TimeSpan.Zero ? "ddd d MMM yyyy" : "ddd d MMM yyyy · HH:mm", fr);
                    pills.Children.Add(new Border
                    {
                        Background = B(today ? Windows.UI.Color.FromArgb(255, 0xD1, 0xFA, 0xE5) : Windows.UI.Color.FromArgb(255, 0xDB, 0xEA, 0xFE)),
                        BorderBrush = B(today ? Windows.UI.Color.FromArgb(255, 0x6E, 0xE7, 0xB7) : Windows.UI.Color.FromArgb(255, 0x93, 0xC5, 0xFD)),
                        BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 4, 10, 4),
                        Child = new TextBlock
                        {
                            Text = text, FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, IsTextSelectionEnabled = true,
                            Foreground = B(today ? FixedTodayColor : AlreadyFixedColor),
                        },
                    });
                }
                AppointmentsPanel.Children.Add(pills);
            }
            var legend = new TextBlock { FontSize = 12, Margin = new Thickness(0, 4, 0, 0) };
            legend.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "■ fixé aujourd'hui", Foreground = B(FixedTodayColor), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            legend.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "    " });
            legend.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "■ déjà fixé", Foreground = B(AlreadyFixedColor), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            AppointmentsPanel.Children.Add(legend);
            AppointmentsBox.Visibility = Visibility.Visible;
        }

        private async void CheckFixed_Click(object sender, RoutedEventArgs e)
        {
            if (_note == null) return;
            CheckFixedButton.IsEnabled = false;
            StatusText.Text = "Recherche des prochains rendez-vous dans l'agenda…";
            Services.Telemetry.Usage("postit.rdv-fixes");
            using var measure = Services.Telemetry.Measure("postit.rdv-fixes");
            try
            {
                await SaveAllAsync();
                var checks = await Server().InvokeAsync<List<DayPostItFixedCheck>>("DayPostItCheckFixed", _note.PatientId);
                _appointmentsAt = default; // relire les prochains RDV avec le post-it ci-dessous
                if (checks.Count == 0) { StatusText.Text = "Aucune ligne avec un délai à fixer (« 2 » n'est jamais fixé)."; return; }
                var fr = CultureInfo.GetCultureInfo("fr-FR");
                Show(await Server().InvokeAsync<DayPostIt>("DayPostItGet", _note.PatientId));
                StatusText.Text = string.Join(" · ", checks.Select(c => c.Fixed
                        ? $"{c.Name} : ok, {string.Join(", ", c.Appointments.Select(d => d.ToString("d MMM yyyy", fr)))}"
                        : c.Found == 0 ? $"{c.Name} : pas de RDV trouvé"
                        : $"{c.Name} : {c.Found}/{c.Expected} RDV ({string.Join(", ", c.Appointments.Select(d => d.ToString("d MMM yyyy", fr)))}), pas ok"))
                    + (checks.Any(c => c.Fixed) ? ". « Fiche RDV » pour l'imprimer ou l'envoyer." : ".");
            }
            catch (Exception ex) { StatusText.Text = "Vérification impossible : " + ex.Message; }
            finally { CheckFixedButton.IsEnabled = true; }
        }

        /// <summary>Supprime le post-it du jour du patient ouvert seulement, après confirmation.</summary>
        private async void RemovePatient_Click(object sender, RoutedEventArgs e)
        {
            if (_note == null) return;
            var note = _note;
            var name = note.Members.FirstOrDefault(m => m.PatientId == note.PatientId)?.Name is { Length: > 0 } n ? n : "ce patient";
            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                RequestedTheme = ElementTheme.Light,
                Title = "Supprimer le post-it de " + name + " ?",
                Content = "Êtes-vous sûr ? Sa ligne d'aujourd'hui est effacée et il quitte le post-it de la famille. "
                    + "Les autres membres gardent le leur. Cette action ne peut pas être annulée.",
                PrimaryButtonText = "Supprimer",
                CloseButtonText = "Annuler",
                DefaultButton = ContentDialogButton.Close,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            Services.Telemetry.Usage("postit.supprimer");
            try
            {
                // Rien ne doit être réenregistré pour ce patient après la suppression.
                _linePause?.Cancel();
                _lineDirty = false;
                await SaveNowAsync();
                await Server().InvokeAsync("DayPostItRemovePatient", note.PatientId);
                if (!ReferenceEquals(_note, note)) return;
                _excluded.Clear();
                Show(await Server().InvokeAsync<DayPostIt>("DayPostItGet", note.PatientId));
                StatusText.Text = $"Post-it de {name} supprimé à {DateTime.Now:HH:mm}.";
            }
            catch (Exception ex) { StatusText.Text = "Suppression impossible : " + ex.Message; }
        }

        private void PastPostIts_Click(object sender, RoutedEventArgs e)
        {
            if (_note == null) return;
            var patient = EditedPatientId;
            var name = _note.Members.FirstOrDefault(m => m.PatientId == patient)?.Name ?? "";
            if (patient > 0) App.ShowPastPostIts(patient, name);
        }

        private async void FamilyCard_Click(object sender, RoutedEventArgs e)
        {
            if (_note == null || App.MainWindow is not MainWindow main) return;
            Services.Telemetry.Usage("postit.fiche-rdv");
            // Personnes du post-it (y compris celles ajoutées avec « + personne », hors famille) : sur la fiche aussi.
            try { await main.ShowFamilyCardAsync(_note.PatientId, _note.Members.Select(m => m.PatientId).Where(id => id != _note.PatientId).ToList()); }
            catch (Exception ex) { StatusText.Text = "Fiche impossible : " + ex.Message; }
        }

        /// <summary>« + personne » : un patient du jour hors famille (IME, maison de retraite, consultation sans règlement…).</summary>
        private async void AddPerson_Click(object sender, RoutedEventArgs e)
        {
            if (_note == null || sender is not Button button) return;
            try
            {
                Services.Telemetry.Usage("postit.plus-personne");
                var people = await Server().InvokeAsync<List<DayPostItMember>>("DayPostItTodayPatients");
                people = people.Where(p => _note.Members.All(m => m.PatientId != p.PatientId)).ToList();
                var flyout = new MenuFlyout();
                if (people.Count == 0) flyout.Items.Add(new MenuFlyoutItem { Text = "Aucun autre patient aujourd'hui", IsEnabled = false });
                foreach (var person in people)
                {
                    var item = new MenuFlyoutItem
                    {
                        Text = $"{person.AppointmentTime:HH:mm}  {person.Name}{(person.HasPostIt ? "  (a déjà un post-it : regroupé)" : "")}",
                        Tag = person.PatientId,
                    };
                    item.Click += async (_, _) =>
                    {
                        try
                        {
                            await SaveAllAsync();
                            await Server().InvokeAsync("DayPostItAddPerson", _note.PatientId, person.PatientId);
                            Show(await Server().InvokeAsync<DayPostIt>("DayPostItGet", _note.PatientId));
                        }
                        catch (Exception ex) { StatusText.Text = "Ajout impossible : " + ex.Message; }
                    };
                    flyout.Items.Add(item);
                }
                flyout.ShowAt(button);
            }
            catch (Exception ex) { StatusText.Text = "Liste du jour indisponible : " + ex.Message; }
        }

        /// <summary>Un bouton par membre : « Corinne 9:15 ✕ ». La croix retire la personne de ce post-it (elle aura le sien).</summary>
        private void ShowMembers(DayPostIt note)
        {
            MembersPanel.Children.Clear();
            // Croix seulement pour ceux qui viennent aujourd'hui (et le dossier ouvert).
            var visible = note.Members.Where(m => !_excluded.Contains(m.PatientId) && (m.AppointmentTime.HasValue || m.PatientId == note.PatientId)).ToList();
            var add = new Button { Content = "+ personne", FontSize = 12, Padding = new Thickness(8, 2, 8, 2) };
            ToolTipService.SetToolTip(add, "Ajouter un patient du jour à ce post-it (IME, maison de retraite… : personnes sans lien de famille)");
            add.Click += AddPerson_Click;
            if (visible.Count < 2) { MembersPanel.Children.Add(add); return; }
            foreach (var member in visible)
            {
                var button = new Button
                {
                    Content = $"{member.Name}{(member.AppointmentTime.HasValue ? " " + member.AppointmentTime.Value.ToString("HH:mm") : "")}  ✕",
                    FontSize = 12, Padding = new Thickness(8, 2, 8, 2), Tag = member.PatientId,
                };
                ToolTipService.SetToolTip(button, "Retirer de ce post-it (pas de la même famille, ou pas concerné aujourd'hui)");
                button.Click += Remove_Click;
                MembersPanel.Children.Add(button);
            }
            MembersPanel.Children.Add(add);
        }

        private async void Remove_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: int id } || _note == null) return;
            if (!_note.UpdatedAt.HasValue)
            {
                // Pas encore enregistré : la personne ne fera simplement pas partie du post-it.
                _excluded.Add(id);
                ShowMembers(_note);
                return;
            }
            try
            {
                await SaveAllAsync();
                await Server().InvokeAsync("DayPostItDetach", id);
                Show(await Server().InvokeAsync<DayPostIt>("DayPostItGet", _note.PatientId));
            }
            catch (Exception ex) { StatusText.Text = "Retrait impossible : " + ex.Message; }
        }

        /// <summary>Note et ligne telles qu'affichées depuis le serveur : un changement fait par le programme n'est pas une saisie.</summary>
        private string _shownNote = "";
        private string _shownLine = "";

        private string LineKey() => string.Join("\u0001", CotationBox.Text, DelayBox.Text, FixedBox.IsChecked == true, OrdoBox.Text, CommentBox.Text);

        private async void NoteText_TextChanged(object sender, TextChangedEventArgs e)
        {
            // WinUI signale le changement un instant après que le programme a rempli la note : sans saisie réelle, rien à enregistrer
            // (sinon une note vide partait au serveur et le post-it était effacé).
            if (_loading || _note == null || NoteText.Text == _shownNote) return;
            _dirty = true;
            StatusText.Text = "Modification…";
            _savePause?.Cancel();
            var pause = _savePause = new CancellationTokenSource();
            try { await Task.Delay(1200, pause.Token); } catch (TaskCanceledException) { return; }
            await SaveNowAsync();
        }

        private async void NoteText_LostFocus(object sender, RoutedEventArgs e) => await SaveNowAsync();

        private async Task SaveNowAsync()
        {
            if (!_dirty || _note == null) return;
            _savePause?.Cancel();
            var note = _note;
            var sent = NoteText.Text;
            var text = sent;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var merged = false;
                var otherAuthor = "";
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    DayPostItSaveResult result;
                    _saving++;
                    try { result = await Server().InvokeAsync<DayPostItSaveResult>("DayPostItSave", note.PatientId, text, note.Color, _excluded.ToList(), note.Revision); }
                    finally { _saving--; }
                    note.Revision = result.Revision;
                    if (result.Saved) break;
                    // Un autre poste a enregistré pendant la saisie : on garde ce texte et on ajoute ses nouvelles lignes.
                    merged = true;
                    otherAuthor = result.UpdatedBy;
                    text = DayPostItMerge.Merge(text, result.CurrentText);
                }
                // Frappe pendant l'enregistrement : elle reste à enregistrer (le prochain enregistrement la prendra).
                var typedMeanwhile = ReferenceEquals(_note, note) && NoteText.Text != sent;
                if (ReferenceEquals(_note, note) && merged)
                {
                    var shown = typedMeanwhile ? DayPostItMerge.Merge(NoteText.Text, text) : text;
                    if (NoteText.Text != shown)
                    {
                        _loading = true;
                        NoteText.Text = shown;
                        NoteText.SelectionStart = shown.Length;
                        _loading = false;
                    }
                }
                _dirty = typedMeanwhile;
                Services.Telemetry.Action("postit.enregistrement-note", true, watch.Elapsed);
                Services.Telemetry.Timing("postit.enregistrement-note", watch.Elapsed, merged ? "fusionné" : "");
                if (ReferenceEquals(_note, note)) _shownNote = text; // ce qui est maintenant sur le serveur
                if (_refreshPending && !Busy && ReferenceEquals(_note, note)) _ = RefreshAsync();
                StatusText.Text = merged ? $"Fusionné avec la saisie de {otherAuthor} (ajoutée à la fin) et enregistré à {DateTime.Now:HH:mm}."
                    : string.IsNullOrWhiteSpace(text) ? "Post-it effacé." : $"Enregistré à {DateTime.Now:HH:mm}, visible pour toute la famille sur tous les postes.";
                if (!note.UpdatedAt.HasValue && !string.IsNullOrWhiteSpace(text))
                {
                    // Première saisie : le post-it existe maintenant sur le serveur, avec ses membres définitifs.
                    note.UpdatedAt = DateTime.Now;
                    _excluded.Clear();
                    var saved = await Server().InvokeAsync<DayPostIt>("DayPostItGet", note.PatientId);
                    if (ReferenceEquals(_note, note) && !_dirty) { note.Members = saved.Members; note.Revision = saved.Revision; ShowMembers(note); }
                }
            }
            catch (Exception ex)
            {
                StatusText.Text = "Pas de connexion au serveur : le post-it sera enregistré dès son retour (ne fermez pas le dossier).";
                Services.Telemetry.Error("postit.note-en-attente", ex);
                Services.Telemetry.Action("postit.enregistrement-note", false, watch.Elapsed);
            }
        }
    }
}
