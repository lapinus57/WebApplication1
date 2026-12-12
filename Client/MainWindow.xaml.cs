using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Linq;
using Microsoft.UI.Windowing;
using WinRT.Interop;
using Windows.UI;
using Microsoft.UI;
using Windows.Graphics;
using Windows.Foundation;
using Client.Helpers;

namespace Client
{
    public sealed partial class MainWindow : Window
    {
        public bool IsTopMost { get; private set; }
        private readonly AppWindow _appWindow;
        private readonly NativeWindowForceCloseMenu _forceCloseMenu;
        private bool _isUpdatingAgendaToggle;

        public bool IsChatPageActive => contentFrame.CurrentSourcePageType == typeof(Pages.ChatPage);

        public MainWindow()
        {
            this.InitializeComponent();
            App.ChatService.UpdateAvailable += ChatService_UpdateAvailable;
            // Use the custom AppTitleBar element as the window title bar
            this.ExtendsContentIntoTitleBar = true;
            this.SetTitleBar(AppTitleBar);

            // Hide default title bar button backgrounds for seamless look
            var hwnd = WindowNative.GetWindowHandle(this);
            var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
            _appWindow = AppWindow.GetFromWindowId(windowId);
            _forceCloseMenu = new NativeWindowForceCloseMenu(hwnd, () =>
            {
                if (Application.Current is App app)
                {
                    app.RequestForceClose();
                }
            });
            Closed += (_, _) => _forceCloseMenu.Dispose();
            RefreshAgendaSwitchState();

        }

        private void AppTitleBar_Loaded(object sender, RoutedEventArgs e)
        {
            if (_appWindow is not null)
            {
                // Make the entire title bar draggable, excluding interactive controls like the account button.
                // SetDragRectangles expects coordinates in physical pixels, so scale from effective pixels using the XamlRoot scale.
                SetDragRegion();
            }
        }

        private void SetDragRegion()
        {
            if (TitleBarDragRegion is null || !TitleBarDragRegion.IsLoaded || AppTitleBar?.XamlRoot is null)
            {
                return;
            }

            if (TitleBarDragRegion.ActualWidth <= 0 || TitleBarDragRegion.ActualHeight <= 0)
            {
                return;
            }

            double scale = AppTitleBar.XamlRoot.RasterizationScale;
            var transform = TitleBarDragRegion.TransformToVisual(AppTitleBar);
            var bounds = transform.TransformBounds(new Rect(0, 0, TitleBarDragRegion.ActualWidth, TitleBarDragRegion.ActualHeight));
            var dragRect = new RectInt32(
                (int)(bounds.X * scale),
                (int)(bounds.Y * scale),
                (int)(bounds.Width * scale),
                (int)(bounds.Height * scale));

            _appWindow.TitleBar.SetDragRectangles(new[] { dragRect });
        }

        private void nvSample_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
        {
            if (args.SelectedItem is NavigationViewItem item)
            {
                var tag = item.Tag?.ToString();
                if (!string.IsNullOrEmpty(tag)) Client.Services.Telemetry.Usage("page", tag);
                Type? pageType = tag switch
                {
                    "ChatPage" => typeof(Pages.ChatPage),
                    "HistoryPage" => typeof(Pages.HistoryPage),
                    "AppointmentSearchPage" => typeof(Pages.AppointmentSearchPage),
                    "SmsMailPage" => typeof(Pages.SmsMailPage),
                    "FamilyCardPage" => typeof(Pages.FamilyCardPage),
                    _ => null
                };
                if (pageType != null && contentFrame.CurrentSourcePageType != pageType)
                {
                    contentFrame.Navigate(pageType);
                }
                if (args.IsSettingsSelected)
                {
                    contentFrame.Navigate(typeof(Pages.SettingsPage));
                }
            }
        }

        public void RefreshAgendaSwitchState()
        {
            var config = MachineConfig.Load();
            _isUpdatingAgendaToggle = true;
            AutoSwitchToggle.IsOn = config.AgendaModeEnabled && config.AutoSwitchEnabled;
            AutoSwitchPanel.Visibility = config.AgendaModeEnabled ? Visibility.Visible : Visibility.Collapsed;
            _isUpdatingAgendaToggle = false;
            DispatcherQueue.TryEnqueue(SetDragRegion);
        }
        /// <summary>Ouvre la fiche RDV de la famille du patient (bouton du post-it du jour).</summary>
        public async System.Threading.Tasks.Task ShowFamilyCardAsync(int patientId, System.Collections.Generic.IEnumerable<int>? added = null)
        {
            var item = nvSample.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => (string)i.Tag == "FamilyCardPage");
            if (item != null) nvSample.SelectedItem = item;
            if (contentFrame.CurrentSourcePageType != typeof(Pages.FamilyCardPage)) contentFrame.Navigate(typeof(Pages.FamilyCardPage));
            BringToForeground();
            if (contentFrame.Content is Pages.FamilyCardPage page) await page.LoadFamilyCardAsync(patientId, added);
        }

        public Pages.ChatPage? ShowChatPage()
        {
            var chatItem = nvSample.MenuItems.OfType<NavigationViewItem>()
                .FirstOrDefault(item => (string)item.Tag == "ChatPage");
            if (chatItem != null)
            {
                nvSample.SelectedItem = chatItem;
            }

            if (contentFrame.CurrentSourcePageType != typeof(Pages.ChatPage))
            {
                contentFrame.Navigate(typeof(Pages.ChatPage));
            }

            return contentFrame.Content as Pages.ChatPage;
        }

        public void SetTopMost(bool topMost, bool activate = false)
        {
            WindowHelper.SetTopMost(this, topMost, activate);
            IsTopMost = topMost;
        }

        public void BringToForeground()
        {
            // Premier plan fiable même quand un autre programme (StudioV) est actif ; garde le réglage « toujours au-dessus ».
            WindowHelper.ForceForeground(this, IsTopMost);
        }

        /// <summary>Message ou appel reçu : fenêtre devant, sans prendre le clavier (on continue d'écrire dans StudioV).</summary>
        public void ShowOnTopWithoutFocus() => WindowHelper.ShowOnTopWithoutFocus(this, IsTopMost);

        public void ScrollMessagesToEnd()
        {
            if (contentFrame.Content is Pages.ChatPage chat)
            {
                chat.ScrollToLastMessage();
            }
        }

        public void SetAccountState(bool isConnected)
        {
            ChangeAccountMenuItem.Text = isConnected ? "Changer de compte" : "Choisir un compte";
            LogoutMenuItem.Visibility = isConnected ? Visibility.Visible : Visibility.Collapsed;

            if (!isConnected)
            {
                PersonPic.Initials = string.Empty;
            }
        }

        private async void ChangeAccount_Click(object sender, RoutedEventArgs e)
        {
            if (Application.Current is not App app)
                return;

            var name = await app.PromptForAccountSelectionAsync();
            if (!string.IsNullOrWhiteSpace(name))
            {
                await app.ChangeUserAsync(name);
            }
        }

        private async void Logout_Click(object sender, RoutedEventArgs e)
        {
            await ((App)Application.Current).LogoutAsync();
        }

        private void AutoSwitchToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingAgendaToggle)
            {
                return;
            }

            var config = MachineConfig.Load();
            config.AutoSwitchEnabled = config.AgendaModeEnabled && AutoSwitchToggle.IsOn;
            MachineConfig.Save(config);

            if (Application.Current is App app)
            {
                app.RefreshAgendaTimer();
            }
        }
    
        private Client.Services.ClientUpdateNotice? _update;

        /// <summary>Un poste plus récent existe, ou un paquet plus récent est dans le dossier des mises à jour.</summary>
        private void ChatService_UpdateAvailable(object? sender, Client.Services.ClientUpdateNotice notice)
        {
            _update = notice;
            var where = notice.LatestMachine.Length > 0 ? $" (déjà installée sur {notice.LatestMachine})" : "";
            UpdateBar.Message = $"Version {notice.LatestVersion} disponible{where} ; ce poste a la version {notice.CurrentVersion}. "
                + (notice.InstallerPath != null ? "« Mettre à jour » ouvre l'installation ; fermez EyeChat quand l'installeur le demande."
                   : notice.UpdateFolder.Length > 0 ? $"Paquet introuvable dans {notice.UpdateFolder} : déposez-y le dossier Client_{notice.LatestVersion}_Test."
                   : "Aucun dossier de mise à jour n'est réglé sur le serveur (administration → Postes).");
            UpdateButton.Content = notice.InstallerPath != null ? "Mettre à jour" : "Ouvrir le dossier";
            UpdateButton.IsEnabled = notice.InstallerPath != null || notice.UpdateFolder.Length > 0;
            UpdateBar.IsOpen = true;
        }

        private async void UpdateButton_Click(object sender, RoutedEventArgs e)
        {
            if (_update == null) return;
            try
            {
                var target = _update.InstallerPath ?? _update.PackageFolder ?? _update.UpdateFolder;
                if (_update.InstallerPath != null)
                {
                    // Le paquet est d'abord copié sur ce PC : ouvert directement dans le dossier partagé, l'installeur échouait
                    // (0x80070020, fichier utilisé par un autre processus : copie pas finie, antivirus, autre poste qui installe).
                    UpdateButton.IsEnabled = false;
                    UpdateBar.Message = "Copie de la mise à jour sur ce poste…";
                    var installer = _update.InstallerPath;
                    target = await System.Threading.Tasks.Task.Run(() => LocalCopy(installer)) ?? installer;
                    UpdateButton.IsEnabled = true;
                    if (Application.Current is App app) app.BeginUpdate();
                }
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                UpdateButton.IsEnabled = true;
                UpdateBar.Severity = InfoBarSeverity.Warning;
                UpdateBar.Message = "Impossible d'ouvrir la mise à jour : " + ex.Message;
            }
        }

        /// <summary>
        /// Copie le paquet dans %TEMP%\EyeChat\MiseAJour (lecture partagée, trois essais espacés si le fichier est occupé).
        /// Null si la copie est impossible : on ouvre alors le paquet du dossier partagé, comme avant.
        /// </summary>
        private static string? LocalCopy(string source)
        {
            var folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "EyeChat", "MiseAJour");
            var destination = System.IO.Path.Combine(folder, System.IO.Path.GetFileName(source));
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    System.IO.Directory.CreateDirectory(folder);
                    foreach (var old in System.IO.Directory.GetFiles(folder))
                        if (!string.Equals(old, destination, StringComparison.OrdinalIgnoreCase)) try { System.IO.File.Delete(old); } catch (System.IO.IOException) { }
                    using (var input = new System.IO.FileStream(source, System.IO.FileMode.Open, System.IO.FileAccess.Read,
                               System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete))
                    using (var output = new System.IO.FileStream(destination, System.IO.FileMode.Create, System.IO.FileAccess.Write, System.IO.FileShare.None))
                        input.CopyTo(output);
                    return destination;
                }
                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
                {
                    Helpers.Logger.Log($"[Mise à jour] Copie locale, essai {attempt} : {ex.GetType().Name}");
                    System.Threading.Thread.Sleep(2000 * attempt);
                }
            }
            return null;
        }
    }
}
