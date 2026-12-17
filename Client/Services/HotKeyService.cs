using System;
using Microsoft.AspNetCore.SignalR.Client;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Linq;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using System.ComponentModel;
using Windows.ApplicationModel.DataTransfer;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinRT.Interop;
using Client.Helpers;
using Client.Models;

namespace Client.Services
{
    public sealed class HotKeyService : IDisposable
    {
        private const int WH_KEYBOARD_LL = 13;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_SYSKEYDOWN = 0x0104;

        private const int VK_E = 0x45;
        private const int VK_V = 0x56;

        private const int VK_F5 = 0x74;
        private const int VK_F6 = 0x75;
        private const int VK_F7 = 0x76;
        private const int VK_F8 = 0x77;
        private const int VK_F9 = 0x78;
        private const int VK_F10 = 0x79;
        private const int VK_F11 = 0x7A;
        private const int VK_F12 = 0x7B;

        private const int VK_CONTROL = 0x11;
        private const int VK_SHIFT = 0x10;

        private const uint KEYEVENTF_KEYUP = 0x0002;
        public string RoomName { get; set; } = string.Empty;

        private static XamlRoot? GetMainWindowXamlRoot()
            => App.MainWindow?.Content is FrameworkElement root ? root.XamlRoot : null;

        [StructLayout(LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public UIntPtr dwExtraInfo;
        }

        private IntPtr _hookID = IntPtr.Zero;
        private LowLevelKeyboardProc? _proc;
        private static ContentDialog? _activePatientDialog;

        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);
        [DllImport("user32.dll")]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);
        [DllImport("user32.dll")]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
        [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr GetModuleHandle(string? lpModuleName);

        private static bool IsNotepadActive()
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero)
                return false;
            GetWindowThreadProcessId(hwnd, out uint pid);
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                return proc.ProcessName.Equals("notepad", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }
        private static string GetActiveWindowTitle()
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero)
                return string.Empty;
            var sb = new System.Text.StringBuilder(256);
            if (GetWindowText(hwnd, sb, sb.Capacity) > 0)
                return sb.ToString().Trim();
            return string.Empty;
        }

        private static string ProcessTemplate(string text)
        {
            var machine = MachineConfig.Load();
            return text.Replace("[ROOM]", machine.RoomName)
                       .Replace("[NEWLINE]", System.Environment.NewLine)
                       .Replace("[TIME]", DateTime.Now.ToString("HH:mm"));
        }


        private static void PasteClipboardAndSendF12()
        {
            keybd_event(VK_CONTROL, 0, 0, UIntPtr.Zero);
            keybd_event(VK_V, 0, 0, UIntPtr.Zero);
            keybd_event(VK_V, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            keybd_event(VK_CONTROL, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            keybd_event(VK_F12, 0, 0, UIntPtr.Zero);
            keybd_event(VK_F12, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        }
        private static void BringMainWindowToForeground()
        {
            if (App.MainWindow != null)
            {
                // Windows bloque le simple SetForegroundWindow d'un programme en arrière-plan (raccourci tapé dans StudioV).
                var how = Client.Helpers.WindowHelper.ForceForeground(App.MainWindow, (App.MainWindow as MainWindow)?.IsTopMost == true);
                Telemetry.Decision("raccourci.premier-plan", how);
            }
        }

        private static bool TryExtractPatientFromTitle(string title, out string patientTitle, out string lastName, out string firstName)
        {
            patientTitle = string.Empty;
            lastName = string.Empty;
            firstName = string.Empty;
            if (string.IsNullOrWhiteSpace(title))
                return false;

            string[] patterns = new[] { "ORTHOPTIE de ", "PATHOLOGIES de ", "LENTILLES de ", "REFRACTION de " };
            foreach (var p in patterns)
            {
                int idx = title.IndexOf(p, StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    string remaining = title[(idx + p.Length)..];
                    int commaIndex = remaining.IndexOf(',');
                    if (commaIndex > 0)
                        remaining = remaining.Substring(0, commaIndex);
                    PatientStringHelper.ExtractInfoFromInput(remaining.Trim(), out patientTitle, out lastName, out firstName);
                    return !string.IsNullOrWhiteSpace(lastName) || !string.IsNullOrWhiteSpace(firstName);
                }
            }
            return false;
        }

        private static string? FindExamWindowTitle()
        {
            string? foundTitle = null;
            EnumWindows((hWnd, lParam) =>
            {
                var sb = new System.Text.StringBuilder(256);
                if (GetWindowText(hWnd, sb, sb.Capacity) > 0)
                {
                    var t = sb.ToString();
                    if (TryExtractPatientFromTitle(t, out _, out _, out _))
                    {
                        foundTitle = t;
                        return false; // stop enumeration
                    }
                }
                return true;
            }, IntPtr.Zero);
            return foundTitle;
        }
        public static async Task ShowPatientDialogAsync(string? examIdentifier, string? patientName = null)
        {
            var options = ExamOption.Load();
            var rooms = RoomList.Load();

            var xamlRoot = GetMainWindowXamlRoot();
            if (xamlRoot is null)
                return;

            if (_activePatientDialog is ContentDialog openedDialog)
            {
                try
                {
                    openedDialog.Hide();
                }
                catch (Exception ex)
                {
                    Logger.LogException("[HotKeyService] Failed to hide existing patient dialog", ex);
                }
            }

            var dialog = new ContentDialog
            {
                Title = "Ajout d'un patient",
                PrimaryButtonText = "Valider",
                CloseButtonText = "Annuler",
                XamlRoot = xamlRoot,
            };

            _activePatientDialog = dialog;

            var grid = new Grid { ColumnSpacing = 10, RowSpacing = 4 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            for (int i = 0; i < 5; i++)
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var nameBox = new TextBox { PlaceholderText = "Nom du patient" ,Width = 600};
            var sanitizedExamIdentifier = examIdentifier?.Trim();
            var examCombo = new ComboBox
            {
                ItemsSource = options,
                DisplayMemberPath = nameof(ExamOption.DisplayLabel),
                SelectedValuePath = nameof(ExamOption.Id),
                Width = 600
            };
            var eyeCombo = new ComboBox { Width = 600 };
            eyeCombo.Items.Add(new ComboBoxItem { Content = "ODG" });
            eyeCombo.Items.Add(new ComboBoxItem { Content = "OD" });
            eyeCombo.Items.Add(new ComboBoxItem { Content = "OG" });
            eyeCombo.SelectedIndex = 0;

            var floorCombo = new ComboBox { Width = 600, ItemsSource = rooms };
            var commentBox = new TextBox { PlaceholderText = "Commentaire", Width = 600 };
            string? appliedAnnotation = string.Empty;

            void ApplyExamDefaults(ExamOption? option)
            {
                if (option is null)
                {
                    return;
                }

                var floor = option.Floor?.Trim();
                if (!string.IsNullOrWhiteSpace(floor))
                {
                    var existing = rooms.FirstOrDefault(r =>
                        string.Equals(r, floor, StringComparison.OrdinalIgnoreCase));
                    if (existing is null)
                    {
                        rooms.Add(floor);
                        existing = floor;
                    }

                    floorCombo.SelectedItem = existing;
                }

                if (!string.IsNullOrWhiteSpace(option.Annotation))
                {
                    if (string.IsNullOrWhiteSpace(commentBox.Text) ||
                        string.Equals(commentBox.Text, appliedAnnotation, StringComparison.Ordinal))
                    {
                        commentBox.Text = option.Annotation;
                        appliedAnnotation = option.Annotation;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(appliedAnnotation) &&
                         string.Equals(commentBox.Text, appliedAnnotation, StringComparison.Ordinal))
                {
                    commentBox.Text = string.Empty;
                    appliedAnnotation = string.Empty;
                }
            }

            commentBox.TextChanged += (s, _) =>
            {
                if (!string.Equals(commentBox.Text, appliedAnnotation, StringComparison.Ordinal))
                {
                    appliedAnnotation = commentBox.Text;
                }
            };

            var examOpt = ExamOption.FindByIdentifier(options, sanitizedExamIdentifier);
            if (examOpt is not null)
            {
                examCombo.SelectedValue = examOpt.Id;
            }
            else if (!string.IsNullOrEmpty(sanitizedExamIdentifier) &&
                     options.Any(o => string.Equals(o.Id, sanitizedExamIdentifier, StringComparison.OrdinalIgnoreCase)))
            {
                examCombo.SelectedValue = sanitizedExamIdentifier;
            }

            ApplyExamDefaults(examOpt);

            examCombo.SelectionChanged += (s, _) =>
            {
                if (examCombo.SelectedItem is ExamOption selected)
                {
                    ApplyExamDefaults(selected);
                }
            };

            // Extract patient name either from parameter or active window title
            if (string.IsNullOrWhiteSpace(patientName))
            {
                var title = GetActiveWindowTitle();
                Debug.WriteLine($"[HotKeyService] Active window title: {title}");

                if (!TryExtractPatientFromTitle(title, out var patientTitle, out var lastName, out var firstName))
                {
                    var other = FindExamWindowTitle();
                    if (!string.IsNullOrEmpty(other))
                    {
                        Debug.WriteLine($"[HotKeyService] Using window title: {other}");
                        TryExtractPatientFromTitle(other, out patientTitle, out lastName, out firstName);
                    }
                }

                if (!string.IsNullOrWhiteSpace(patientTitle) || !string.IsNullOrWhiteSpace(lastName) || !string.IsNullOrWhiteSpace(firstName))
                    nameBox.Text = $"{patientTitle} {lastName} {firstName}".Trim();
                else if (App.OpenDossier > 0)
                {
                    // Pas d'onglet REF, LEN ni PATHO ouvert : le dossier ouvert (le même que pour le post-it) donne le nom.
                    var dossier = App.OpenDossier;
                    try
                    {
                        var identity = await App.ChatService.GetSmsMailHistoryConnection().InvokeAsync<string>("PatientIdentity", dossier);
                        if (string.IsNullOrWhiteSpace(nameBox.Text) && !string.IsNullOrWhiteSpace(identity)) nameBox.Text = identity;
                        Telemetry.Decision("patient.nom", string.IsNullOrWhiteSpace(identity) ? "dossier ouvert : nom inconnu" : "dossier ouvert");
                    }
                    catch (Exception ex) { Logger.LogException("[HotKeyService] Nom du dossier ouvert", ex); }
                }
            }
            else
            {
                nameBox.Text = patientName;
            }

            // Layout
            AddLabeledControl(grid, 0, "Nom", nameBox);
            AddLabeledControl(grid, 1, "Examen", examCombo);
            AddLabeledControl(grid, 2, "Œil", eyeCombo);
            AddLabeledControl(grid, 3, "Salle", floorCombo);
            AddLabeledControl(grid, 4, "Commentaire", commentBox);

            dialog.Content = grid;

            try
            {
                var result = await dialog.ShowAsync();

                if (result == ContentDialogResult.Primary)
                {
                    var inputName = nameBox.Text.Trim();
                    PatientStringHelper.ExtractInfoFromInput(inputName,
                        out var titleBox, out var lastNameBox, out var firstNameBox);

                    var selectedExamId = examCombo.SelectedValue as string ?? string.Empty;
                    var opt = ExamOption.FindByIdentifier(options, selectedExamId);
                    var resolvedExamName = opt?.Name ?? sanitizedExamIdentifier ?? string.Empty;

                    var patient = new Patient
                    {
                        Id = Guid.NewGuid().ToString(),
                        Colors = opt?.Color ?? string.Empty,
                        Title = titleBox,
                        LastName = lastNameBox,
                        FirstName = firstNameBox,
                        Exams = resolvedExamName,
                        Eye = (eyeCombo.SelectedItem as ComboBoxItem)?.Content as string ?? string.Empty,
                        Annotation = string.IsNullOrWhiteSpace(commentBox.Text) ? opt?.Annotation ?? string.Empty : commentBox.Text.Trim(),
                        Position = floorCombo.SelectedItem as string ?? string.Empty,
                        HoldTime = DateTime.Now,
                        Examinator = App.UserName,

                    };

                    try
                    {
                        await App.ChatService.DeclarePatient(patient);
                    }
                    catch (Exception ex)
                    {
                        Logger.LogException("[HotKeyService] Error declaring patient", ex);
                    }
                }
            }
            finally
            {
                if (ReferenceEquals(_activePatientDialog, dialog))
                {
                    _activePatientDialog = null;
                }
            }
        }

        public static async Task ShowEditPatientDialogAsync(Patient patient)
        {
            var options = ExamOption.Load();
            var rooms = RoomList.Load();

            var xamlRoot = GetMainWindowXamlRoot();
            if (xamlRoot is null)
                return;

            var dialog = new ContentDialog
            {
                Title = "Modifier un patient",
                PrimaryButtonText = "Valider",
                CloseButtonText = "Annuler",
                XamlRoot = xamlRoot,
            };

            var grid = new Grid { ColumnSpacing = 10, RowSpacing = 4 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            for (int i = 0; i < 5; i++)
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var nameBox = new TextBox { Width = 600, Text = $"{patient.Title} {patient.LastName} {patient.FirstName}".Trim() };
            var selectedExam = ExamOption.FindByIdentifier(options, patient.Exams);
            var examCombo = new ComboBox
            {
                ItemsSource = options,
                DisplayMemberPath = nameof(ExamOption.DisplayLabel),
                SelectedValuePath = nameof(ExamOption.Id),
                SelectedValue = selectedExam?.Id,
                Width = 600
            };
            var eyeCombo = new ComboBox { Width = 600 };
            eyeCombo.Items.Add(new ComboBoxItem { Content = "ODG" });
            eyeCombo.Items.Add(new ComboBoxItem { Content = "OD" });
            eyeCombo.Items.Add(new ComboBoxItem { Content = "OG" });
            eyeCombo.SelectedItem = eyeCombo.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(i => (string)i.Content == patient.Eye) ?? eyeCombo.Items[0];

            var floorCombo = new ComboBox { Width = 600, ItemsSource = rooms, SelectedItem = patient.Position };
            var timePicker = new TimePicker { Time = patient.HoldTime.TimeOfDay, ClockIdentifier = "24HourClock", MinuteIncrement = 1};
            var commentBox = new TextBox { Width = 600, Text = patient.Annotation };

            AddLabeledControl(grid, 0, "Nom", nameBox);
            AddLabeledControl(grid, 1, "Examen", examCombo);
            AddLabeledControl(grid, 2, "Heure", timePicker);
            AddLabeledControl(grid, 3, "Salle", floorCombo);
            AddLabeledControl(grid, 4, "Commentaire", commentBox);

            dialog.Content = grid;

            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary)
            {
                var inputName = nameBox.Text.Trim();
                PatientStringHelper.ExtractInfoFromInput(inputName,
                    out var titleBox, out var lastNameBox, out var firstNameBox);

                var selectedExamId = examCombo.SelectedValue as string ?? string.Empty;
                var opt = ExamOption.FindByIdentifier(options, selectedExamId);

                patient.Title = titleBox;
                patient.LastName = lastNameBox;
                patient.FirstName = firstNameBox;
                patient.Exams = opt?.Name ?? patient.Exams;
                patient.Eye = (eyeCombo.SelectedItem as ComboBoxItem)?.Content as string ?? string.Empty;
                patient.Annotation = string.IsNullOrWhiteSpace(commentBox.Text) ? opt?.Annotation ?? string.Empty : commentBox.Text.Trim();
                patient.Position = floorCombo.SelectedItem as string ?? string.Empty;
                patient.Colors = opt?.Color ?? string.Empty;
                var date = patient.HoldTime.Date;
                patient.HoldTime = date + timePicker.Time;
                App.ChatService.RefreshPatientHoldTimeInfo(patient);

                try
                {
                    await App.ChatService.UpdatePatientAsync(patient);
                }
                catch (Exception ex)
                {
                    Logger.LogException("[HotKeyService] Error updating patient", ex);
                }
            }
        }

        public static async Task ShowPatientInfoDialogAsync(Patient patient)
        {
            List<PatientLog> logs;
            try
            {
                logs = await App.ChatService.GetPatientLogsAsync(patient.Id);
            }
            catch (Exception ex)
            {
                Logger.LogException("[HotKeyService] Error retrieving patient logs", ex);
                logs = new List<PatientLog>();
            }

            var sb = new StringBuilder();
            sb.AppendLine($"{patient.Title} {patient.LastName} {patient.FirstName}".Trim());
            sb.AppendLine($"Examen : {patient.Exams}");
            sb.AppendLine($"Œil : {patient.Eye}");
            sb.AppendLine($"Salle : {patient.Position}");
            sb.AppendLine();
            foreach (var log in logs.OrderBy(l => l.Timestamp))
                sb.AppendLine($"{log.Timestamp:dd/MM HH:mm} - {log.Username} - {log.Action} {log.Details}");

            var xamlRoot = GetMainWindowXamlRoot();
            if (xamlRoot is null)
                return;

            var dialog = new ContentDialog
            {
                Title = "Informations patient",
                CloseButtonText = "Fermer",
                Content = new ScrollViewer
                {
                    Content = new TextBlock { Text = sb.ToString(), TextWrapping = TextWrapping.Wrap }
                },
                XamlRoot = xamlRoot,
            };

            await dialog.ShowAsync();
        }
        public static async Task DeclarePatientAsync(string examIdentifier, string patientName)
        {
            var options = ExamOption.Load();
            var opt = ExamOption.FindByIdentifier(options, examIdentifier);

            PatientStringHelper.ExtractInfoFromInput(patientName.Trim(),
                out var title, out var lastName, out var firstName);

            var resolvedExamName = opt?.Name ?? examIdentifier;

            var patient = new Patient
            {
                Id = Guid.NewGuid().ToString(),
                Colors = opt?.Color ?? string.Empty,
                Title = title,
                LastName = lastName,
                FirstName = firstName,
                Exams = resolvedExamName ?? string.Empty,
                Eye = "ODG",
                Annotation = opt?.Annotation ?? string.Empty,
                Position = opt?.Floor ?? string.Empty,
                HoldTime = DateTime.Now,
                Examinator = App.UserName,
            };

            try
            {
                await App.ChatService.DeclarePatient(patient);
            }
            catch (Exception ex)
            {
                Logger.LogException("[HotKeyService] Error declaring patient", ex);
            }
        }

        private static void AddLabeledControl(Grid grid, int row, string label, UIElement control)
        {
            var tb = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(tb, row);
            Grid.SetColumn(tb, 0);
            grid.Children.Add(tb);

            Grid.SetRow((FrameworkElement)control, row);
            Grid.SetColumn((FrameworkElement)control, 1);
            grid.Children.Add(control);
        }


        /// <summary>Mode choisi pour ce poste sur le serveur (Configuration → Postes) ; vide : réglé sur le poste.</summary>
        public static string ServerMode => EyeChat.SmsMail.HotKeysMode.Normalize(Client.Helpers.MachineConfig.Load().HotKeysServerMode);

        /// <summary>
        /// Raccourcis clavier actifs sur ce poste (réglage du serveur, sinon celui de Paramètres → Système). Réglage du poste,
        /// pas de l'utilisateur : il ne change pas avec l'utilisateur connecté.
        /// </summary>
        public static bool Enabled => ServerMode switch
        {
            EyeChat.SmsMail.HotKeysMode.On => true,
            EyeChat.SmsMail.HotKeysMode.Off => false,
            _ => Client.Helpers.MachineConfig.Load().HotKeysEnabled,
        };

        public bool IsRunning => _hookID != IntPtr.Zero;

        public void Start()
        {
            if (_hookID != IntPtr.Zero) return;
            _proc = HookCallback;
            IntPtr module = GetModuleHandle(null);
            _hookID = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, module, 0);
            if (_hookID == IntPtr.Zero)
            {
                _proc = null;
                throw new Win32Exception(Marshal.GetLastWin32Error(),
                    "Impossible d'activer les raccourcis clavier globaux.");
            }
        }

        public void Dispose()
        {
            if (_hookID != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hookID);
                _hookID = IntPtr.Zero;
            }
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && (wParam == (IntPtr)WM_KEYDOWN || wParam == (IntPtr)WM_SYSKEYDOWN))
            {
                if (lParam == IntPtr.Zero)
                    return CallNextHookEx(_hookID, nCode, wParam, lParam);

                var kb = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                int vkCode = (int)kb.vkCode;
                if (vkCode == VK_E && (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0)
                {
                    // Ctrl+E => show chat
                    App.MainWindow?.DispatcherQueue?.TryEnqueue(() =>
                    {
                        BringMainWindowToForeground();
                        if (App.MainWindow is MainWindow mw)
                        {
                            var chat = mw.ShowChatPage();
                            chat.FocusInputBox();
                        }
                    });
                }
                else if (vkCode == VK_F5 || vkCode == VK_F6 || vkCode == VK_F7 || vkCode == VK_F8)
                {
                    Telemetry.Usage("raccourci", "F" + (vkCode - VK_F5 + 5));

                    var title = GetActiveWindowTitle();
                    string suffix = string.Empty;
                    if (title.StartsWith("REFRACTION", StringComparison.OrdinalIgnoreCase))
                        suffix = "Refraction";
                    else if (title.Contains("PATHOLOGIES", StringComparison.OrdinalIgnoreCase))
                        suffix = "Pathologies";
                    else if (title.Contains("LENTILLES", StringComparison.OrdinalIgnoreCase))
                        suffix = "Lentilles";
                    else if (title.Contains("ORTHOPTIE", StringComparison.OrdinalIgnoreCase))
                        suffix = "Orthoptie";

                    if (!string.IsNullOrEmpty(suffix))
                    {
                        string keyPrefix = vkCode switch
                        {
                            VK_F5 => "ShortcutF5",
                            VK_F6 => "ShortcutF6",
                            VK_F7 => "ShortcutF7",
                            VK_F8 => "ShortcutF7",
                            _ => string.Empty
                        };

                        var text = AppSettings.Get(keyPrefix + suffix, string.Empty);
                        if (!string.IsNullOrEmpty(text))
                        {
                            text = ProcessTemplate(text);
                            App.MainWindow?.DispatcherQueue?.TryEnqueue(() =>
                            {
                                var data = new DataPackage();
                                data.SetText(text);
                                Clipboard.SetContent(data);
                                Clipboard.Flush();
                                PasteClipboardAndSendF12();
                            });
                        }
                    }
                }
                else if (vkCode == VK_F9 || vkCode == VK_F10 || vkCode == VK_F11 || vkCode == VK_F12)
                {
                    bool ctrl = (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;
                    bool shift = (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
                    if (ctrl || shift) Telemetry.Usage("raccourci", (ctrl ? "Ctrl+" : "Maj+") + "F" + (vkCode - VK_F9 + 9));
                    if (ctrl || shift)
                    {
                        string prefix = ctrl ? "Ctrl" : "Shift";
                        string key = vkCode switch
                        {
                            VK_F9 => $"{prefix}F9Exam",
                            VK_F10 => $"{prefix}F10Exam",
                            VK_F11 => $"{prefix}F11Exam",
                            VK_F12 => $"{prefix}F12Exam",
                            _ => string.Empty
                        };
                        if (!string.IsNullOrEmpty(key))
                        {
                            // F9-F12 describe this workstation's workflow, not the
                            // currently connected user's preferences.
                            var exam = MachineConfig.Load().GetExamShortcut(key);

                            App.MainWindow?.DispatcherQueue?.TryEnqueue(async () =>
                            {
                                BringMainWindowToForeground();
                                if (App.MainWindow is MainWindow mw)
                                {
                                    mw.ShowChatPage();
                                    await ShowPatientDialogAsync(exam);
                                }
                            });

                        }
                    }
                }
            }
            return CallNextHookEx(_hookID, nCode, wParam, lParam);
        }

    }
}
