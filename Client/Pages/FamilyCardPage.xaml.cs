using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Client.SmsMail.Services;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Client.Pages
{
    /// <summary>
    /// Fiche des rendez-vous à venir de toute une famille : le serveur cherche le patient (nom, prénom, date de naissance),
    /// assemble la fiche (familles + agenda) et l'envoie par mail ; le poste l'affiche et l'imprime.
    /// </summary>
    public sealed partial class FamilyCardPage : Page
    {
        public FamilyCardPage()
        {
            InitializeComponent();
            Loaded += async (_, _) => await LoadInviteUpdatesAsync();
        }

        /// <summary>Invitations envoyées dont un RDV a changé (déplacé, annulé, ajouté) : le serveur les repère, on valide le renvoi.</summary>
        private async Task LoadInviteUpdatesAsync()
        {
            try
            {
                var updates = await Server().InvokeAsync<List<CalendarInviteUpdate>>("CalendarInviteUpdates");
                InviteUpdatesItems.Children.Clear();
                foreach (var update in updates.Take(30))
                {
                    var link = new HyperlinkButton { Content = new TextBlock { Text = update.Display, TextWrapping = TextWrapping.Wrap }, Tag = update, Padding = new Thickness(2) };
                    link.Click += InviteUpdate_Click;
                    var ignore = new MenuFlyoutItem { Text = "Ne plus proposer", Tag = update };
                    ignore.Click += InviteIgnore_Click;
                    var menu = new MenuFlyout();
                    menu.Items.Add(ignore);
                    link.ContextFlyout = menu;
                    InviteUpdatesItems.Children.Add(link);
                }
                InviteUpdatesPanel.Visibility = updates.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            catch (Exception) { InviteUpdatesPanel.Visibility = Visibility.Collapsed; } // serveur ancien : pas de suivi
        }

        private async void InviteUpdate_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { Tag: CalendarInviteUpdate update }) return;
            Services.Telemetry.Usage("fiche.invitation-maj");
            await LoadFamilyCardAsync(update.PatientId);
            if (_familyCard == null) return;
            FamilyCardEmailBox.Text = update.Contact;
            FamilyCardStatus.Text = "Invitation à mettre à jour : " + update.Reason + ". Vérifiez la fiche puis « Envoyer la fiche par mail » "
                + "(les jours sans rendez-vous seront annulés dans l'agenda du patient).";
        }

        private async void InviteIgnore_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { Tag: CalendarInviteUpdate update }) return;
            try { await Server().InvokeAsync<int>("CalendarInviteIgnore", update.FamilyKey, update.Contact); }
            catch (Exception ex) { FamilyCardStatus.Text = "Impossible : " + ex.Message; }
            await LoadInviteUpdatesAsync();
        }

        private static HubConnection Server() => App.ChatService.GetSmsMailHistoryConnection();


        private CancellationTokenSource? _familyCardSearch;
        private FamilyCard? _familyCard;
        private readonly HashSet<int> _familyCardExcluded = new();
        /// <summary>Personnes ajoutées à la main (hors famille, venues ensemble) : reprises du post-it ou « + personne ».</summary>
        private readonly HashSet<int> _familyCardAdded = new();
        /// <summary>« + personne » cliqué : la prochaine personne choisie dans la recherche est ajoutée à la fiche ouverte.</summary>
        private bool _addingPerson;

        /// <summary>La fiche telle qu'elle sera imprimée ou envoyée : sans les personnes décochées.</summary>
        private FamilyCard? VisibleFamilyCard => _familyCard == null ? null : FamilyCardDocument.Without(_familyCard, _familyCardExcluded);

        private void ShowFamilyCardMembers()
        {
            FamilyCardMembersPanel.Children.Clear();
            var members = _familyCard?.Members ?? new List<FamilyCardMember>();
            FamilyCardMembersHeader.Visibility = members.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            if (members.Count < 2) return;
            foreach (var member in members)
            {
                var count = _familyCard!.Appointments.Count(a => a.PatientId == member.PatientId);
                var box = new CheckBox
                {
                    Content = $"{FamilyCardDocument.Addressee(member)} ({(count == 0 ? "aucun RDV à venir" : count == 1 ? "1 RDV" : count + " RDV")})",
                    IsChecked = !_familyCardExcluded.Contains(member.PatientId), Tag = member.PatientId
                };
                box.Checked += FamilyCardMember_Toggled;
                box.Unchecked += FamilyCardMember_Toggled;
                // Clic droit : retirer de la famille (pas les personnes ajoutées à la main : elles n'en font pas partie).
                if (!_familyCardAdded.Contains(member.PatientId))
                {
                    var remove = new MenuFlyoutItem { Text = "Retirer de la famille", Tag = member };
                    remove.Click += FamilyCardRemoveFromFamily_Click;
                    var deceased = new MenuFlyoutItem { Text = "Décédé(e)", Tag = member };
                    deceased.Click += FamilyCardDeceased_Click;
                    var menu = new MenuFlyout();
                    menu.Items.Add(remove);
                    menu.Items.Add(deceased);
                    box.ContextFlyout = menu;
                    ToolTipService.SetToolTip(box, "Clic droit : retirer de la famille, décédé(e)");
                }
                FamilyCardMembersPanel.Children.Add(box);
            }
        }

        /// <summary>
        /// Clic droit « Retirer de la famille » : le serveur garde la décision (plus sur la fiche ni dans les rappels de la famille,
        /// même après le prochain calcul). Annulable sur la page Familles du serveur (regrouper les deux patients).
        /// </summary>
        private async void FamilyCardRemoveFromFamily_Click(object sender, RoutedEventArgs e)
        {
            if (_familyCard == null || sender is not MenuFlyoutItem { Tag: FamilyCardMember member }) return;
            var name = FamilyCardDocument.Addressee(member);
            var dialog = new ContentDialog
            {
                Title = "Retirer de la famille ?", XamlRoot = XamlRoot, PrimaryButtonText = "Retirer", CloseButtonText = "Annuler", DefaultButton = ContentDialogButton.Close,
                Content = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = $"{name} ne fera plus partie de cette famille : plus sur la fiche famille "
                    + "ni dans le rappel commun. (Pour annuler : page Familles du serveur, regrouper les patients.)" },
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            try
            {
                var separated = await Server().InvokeAsync<int>("FamilyCardRemoveFromFamily", member.PatientId);
                Services.Telemetry.Action("fiche.retirer-famille", true);
                _familyCardExcluded.Remove(member.PatientId);
                // Fiche ouverte sur la personne retirée : elle reste seule ; sinon la fiche est relue sans elle.
                await LoadFamilyCardAsync(_familyCard.PatientId, _familyCardAdded.ToList());
                FamilyCardStatus.Text = separated > 0 ? $"{name} a été retiré(e) de la famille." : $"{name} était déjà séparé(e) de la famille.";
            }
            catch (Exception ex) { Services.Telemetry.Action("fiche.retirer-famille", false); FamilyCardStatus.Text = "Retrait impossible : " + ex.Message; }
        }

        /// <summary>
        /// Clic droit « Décédé(e) » : la personne n'est plus dans sa famille (fiche, post-it, rappels), noté sur le serveur
        /// seulement (StudioV n'est pas modifié). Annulable sur la page Familles du serveur.
        /// </summary>
        private async void FamilyCardDeceased_Click(object sender, RoutedEventArgs e)
        {
            if (_familyCard == null || sender is not MenuFlyoutItem { Tag: FamilyCardMember member }) return;
            var name = FamilyCardDocument.Addressee(member);
            var dialog = new ContentDialog
            {
                Title = "Déclarer décédé(e) ?", XamlRoot = XamlRoot, PrimaryButtonText = "Décédé(e)", CloseButtonText = "Annuler", DefaultButton = ContentDialogButton.Close,
                Content = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = $"{name} ne sera plus sur la fiche famille, le post-it ni les rappels de sa famille. "
                    + "StudioV n'est pas modifié. (En cas d'erreur : page Familles du serveur.)" },
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            try
            {
                await Server().InvokeAsync<bool>("FamilyCardSetDeceased", member.PatientId, true);
                Services.Telemetry.Action("fiche.decede", true);
                _familyCardExcluded.Remove(member.PatientId);
                var owner = _familyCard.PatientId == member.PatientId
                    ? _familyCard.Members.Select(m => m.PatientId).FirstOrDefault(id => id != member.PatientId) : _familyCard.PatientId;
                if (owner > 0) await LoadFamilyCardAsync(owner, _familyCardAdded.Where(id => id != member.PatientId).ToList());
                FamilyCardStatus.Text = $"{name} est noté(e) décédé(e).";
            }
            catch (Exception ex) { Services.Telemetry.Action("fiche.decede", false); FamilyCardStatus.Text = "Impossible : " + ex.Message; }
        }

        private void FamilyCardMember_Toggled(object sender, RoutedEventArgs e)
        {
            if (sender is not CheckBox { Tag: int id } box) return;
            if (box.IsChecked == true) _familyCardExcluded.Remove(id); else _familyCardExcluded.Add(id);
            RefreshFamilyCardPreview();
        }

        /// <summary>
        /// Démarrage de l'aperçu (WebView2), une seule fois pour la page : deux démarrages en même temps provoquent
        /// « Une méthode a été appelée à un moment inattendu ». Les demandes suivantes attendent le même démarrage ;
        /// en cas d'échec, le prochain essai repart de zéro.
        /// </summary>
        private Task? _previewStart;

        private async Task<bool> PreviewReadyAsync(TimeSpan wait)
        {
            if (FamilyCardPreview.CoreWebView2 != null) return true;
            var start = _previewStart ??= FamilyCardPreview.EnsureCoreWebView2Async().AsTask();
            if (await Task.WhenAny(start, Task.Delay(wait)) != start) return false; // toujours en cours : on le réutilisera
            try { await start; }
            catch (Exception) { _previewStart = null; return false; }
            return FamilyCardPreview.CoreWebView2 != null;
        }

        /// <summary>Aperçu lent à démarrer : la fiche s'y affiche dès qu'il est prêt.</summary>
        private async Task ShowPreviewWhenReadyAsync()
        {
            if (await PreviewReadyAsync(TimeSpan.FromMinutes(2))) RefreshFamilyCardPreview();
        }

        private void RefreshFamilyCardPreview()
        {
            var card = VisibleFamilyCard;
            if (card == null) return;
            var hasPreview = FamilyCardPreview.CoreWebView2 != null;
            if (hasPreview) FamilyCardPreview.NavigateToString(FamilyCardDocument.Html(card));
            var any = card.Members.Count > 0;
            FamilyCardMailButton.IsEnabled = any;
            FamilyCardPrintButton.IsEnabled = any && hasPreview; // l'impression passe par l'aperçu
            FamilyCardStatus.Text = !any ? "Toutes les personnes sont décochées : cochez au moins une personne."
                : $"{card.Members.Count} personne(s), {card.Appointments.Count} rendez-vous à venir."
                  + (hasPreview ? "" : " Aperçu indisponible sur ce poste : l'envoi par mail fonctionne ; pour imprimer, fermez complètement "
                     + "EyeChat (icône près de l'horloge ou gestionnaire des tâches) puis rouvrez-le.");
        }

        private async void FamilyCardSearch_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
        {
            if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
            // Petite pause pendant la frappe : une seule recherche au serveur quand on s'arrête de taper.
            _familyCardSearch?.Cancel();
            var pause = _familyCardSearch = new CancellationTokenSource();
            try { await Task.Delay(350, pause.Token); } catch (TaskCanceledException) { return; }
            await SearchFamilyCardAsync(sender.Text);
        }

        private async void FamilyCardSearch_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
        {
            _familyCardSearch?.Cancel();
            await SearchFamilyCardAsync(args.QueryText);
        }

        private async Task SearchFamilyCardAsync(string text)
        {
            var query = (text ?? "").Trim();
            if (query.Length < 2) { FamilyCardResults.ItemsSource = null; FamilyCardStatus.Text = ""; return; }
            using var action = Services.Telemetry.Begin("fiche.recherche");
            try
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var found = await Server().InvokeAsync<List<FamilyCardCandidate>>("FamilyCardSearch", query);
                Services.Telemetry.Timing("fiche.recherche", watch.Elapsed, found.Count == 0 ? "aucun résultat" : "résultats");
                action.Ok();
                if (FamilyCardSearchBox.Text.Trim() != query) return; // une frappe plus récente a pris le relais
                FamilyCardResults.ItemsSource = found;
                var isDate = System.Text.RegularExpressions.Regex.IsMatch(query, @"^(\d{1,2}[/.\-]\d{1,2}[/.\-]\d{2,4}|\d{6}|\d{8})$");
                FamilyCardStatus.Text = found.Count == 0
                    ? isDate
                        ? $"Aucune personne née le {query} dans la base patients du serveur. La recherche par date de naissance a besoin de la base patients "
                          + "(administration du serveur → Base patients) ; sinon, tapez le nom."
                        : "Aucune personne trouvée. (La recherche utilise la base patients du serveur, ou à défaut les rendez-vous à venir : "
                          + "pensez à importer la base dans l'administration → Base patients.)"
                    : found.Count == 1 ? "Choisissez la personne pour créer la fiche." : $"{found.Count} personnes trouvées : choisissez la bonne.";
                if (found.Count == 1) FamilyCardResults.SelectedIndex = 0;
            }
            catch (Exception ex) { FamilyCardStatus.Text = "Recherche impossible : " + ex.Message; }
        }

        private async void FamilyCardResults_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_clearingSelection || FamilyCardResults.SelectedItem is not FamilyCardCandidate chosen) return;
            if (_addingPerson && _familyCard != null)
            {
                // Le mode ajout reste actif jusqu'à « Terminer l'ajout » : on peut ajouter plusieurs personnes de la liste (toute
                // une famille). Avant, il s'arrêtait après la première, et cliquer sur un deuxième membre de la famille trouvée
                // ouvrait SA fiche à la place : les personnes déjà sur la fiche disparaissaient.
                ClearResultSelection();
                if (chosen.PatientId == _familyCard.PatientId || _familyCard.Members.Any(m => m.PatientId == chosen.PatientId))
                {
                    _familyCardExcluded.Remove(chosen.PatientId); // déjà sur la fiche : recochée
                    ShowFamilyCardMembers();
                    RefreshFamilyCardPreview();
                    FamilyCardStatus.Text = $"{chosen.Name} est déjà sur la fiche. Choisissez une autre personne, ou « Terminer l'ajout ».";
                    return;
                }
                Services.Telemetry.Usage("fiche.plus-personne");
                var added = _familyCardAdded.Append(chosen.PatientId).ToList();
                await LoadFamilyCardAsync(_familyCard.PatientId, added, keepAdding: true);
                FamilyCardStatus.Text = $"{chosen.Name} ajouté(e) à la fiche. Choisissez une autre personne à ajouter, ou « Terminer l'ajout ».";
                return;
            }
            await LoadFamilyCardAsync(chosen.PatientId);
        }

        private bool _clearingSelection;

        /// <summary>Désélectionne la personne choisie sans déclencher un nouveau choix (elle peut être rechoisie ensuite).</summary>
        private void ClearResultSelection()
        {
            _clearingSelection = true;
            try { FamilyCardResults.SelectedIndex = -1; }
            finally { _clearingSelection = false; }
        }

        private void FamilyCardAdd_Click(object sender, RoutedEventArgs e)
        {
            if (_familyCard == null) return;
            _addingPerson = !_addingPerson;
            FamilyCardAddButton.Content = _addingPerson ? "Terminer l'ajout" : "+ personne";
            FamilyCardStatus.Text = _addingPerson
                ? "Cherchez la personne à ajouter (nom, prénom ou date de naissance) puis choisissez-la : ses rendez-vous s'ajoutent à cette fiche."
                : "";
            if (_addingPerson)
            {
                FamilyCardResults.ItemsSource = null;
                FamilyCardSearchBox.Text = "";
                FamilyCardSearchBox.Focus(FocusState.Programmatic);
            }
        }

        /// <summary>Fiche RDV de la famille du patient (ouverte aussi depuis le post-it du jour, après « RDV fixés ? »).</summary>
        /// <param name="added">Personnes hors famille à mettre aussi sur la fiche (membres ajoutés au post-it, « + personne ») ;
        /// sans elle, une nouvelle fiche ne garde pas les ajouts de la précédente.</param>
        public async Task LoadFamilyCardAsync(int patientId, IEnumerable<int>? added = null, bool keepAdding = false)
        {
            var keepExcluded = _familyCard?.PatientId == patientId && added != null;
            _familyCardAdded.Clear();
            foreach (var id in added ?? Enumerable.Empty<int>()) if (id != patientId) _familyCardAdded.Add(id);
            _addingPerson = keepAdding;
            FamilyCardAddButton.Content = keepAdding ? "Terminer l'ajout" : "+ personne";
            FamilyCardPrintButton.IsEnabled = FamilyCardMailButton.IsEnabled = FamilyCardAddButton.IsEnabled = false;
            FamilyCardStatus.Text = "Création de la fiche : lecture des rendez-vous à venir sur le serveur…";
            using var action = Services.Telemetry.Begin("fiche.creation");
            try
            {
                // Limite de temps : la page ne reste plus bloquée si le serveur ou Access ne répond pas.
                using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90)))
                using (Services.Telemetry.Measure("fiche.creation"))
                {
                    try
                    {
                        _familyCard = _familyCardAdded.Count == 0
                            ? await Server().InvokeAsync<FamilyCard>("FamilyCardGet", patientId, limit.Token)
                            : await Server().InvokeAsync<FamilyCard>("FamilyCardGetWith", patientId, _familyCardAdded.ToList(), limit.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        FamilyCardStatus.Text = "Le serveur n'a pas répondu en 90 secondes (lecture de l'agenda Access). Réessayez ; si cela se reproduit, "
                            + "vérifiez l'accès du serveur à l'agenda (administration → Réglages Access).";
                        return;
                    }
                }
                if (!keepExcluded) _familyCardExcluded.Clear();
                FamilyCardAddButton.IsEnabled = true;
                FamilyCardStatus.Text = "Création de la fiche : préparation de l'aperçu…";
                // L'aperçu (WebView2) peut ne pas démarrer, par exemple si un ancien EyeChat tourne encore en arrière-plan :
                // la fiche reste utilisable (personnes, envoi par mail), seule l'impression attend l'aperçu.
                var previewReady = await PreviewReadyAsync(TimeSpan.FromSeconds(20));
                Services.Telemetry.Action("fiche.apercu", previewReady);
                if (!previewReady)
                {
                    Services.Telemetry.Error("fiche.apercu", "aperçu WebView2 non démarré en 20 s");
                    _ = ShowPreviewWhenReadyAsync();
                }
                FamilyCardEmailBox.ItemsSource = _familyCard.Emails;
                FamilyCardEmailBox.Text = _familyCard.Emails.FirstOrDefault() ?? "";
                ShowFamilyCardMembers();
                RefreshFamilyCardPreview();
                action.Ok();
            }
            catch (Exception ex) { FamilyCardStatus.Text = "Fiche impossible : " + ex.Message; }
        }

        private async void FamilyCardPrint_Click(object sender, RoutedEventArgs e)
        {
            if (_familyCard == null || FamilyCardPreview.CoreWebView2 == null) return;
            try { FamilyCardPreview.CoreWebView2.ShowPrintUI(Microsoft.Web.WebView2.Core.CoreWebView2PrintDialogKind.Browser); Services.Telemetry.Action("fiche.impression", true); }
            catch (Exception)
            {
                try { await FamilyCardPreview.CoreWebView2.ExecuteScriptAsync("window.print()"); Services.Telemetry.Action("fiche.impression", true); }
                catch (Exception ex) { Services.Telemetry.Action("fiche.impression", false); FamilyCardStatus.Text = "Impression impossible : " + ex.Message; }
            }
        }

        private async void FamilyCardMail_Click(object sender, RoutedEventArgs e)
        {
            try { if (await SendFamilyCardAsync()) Services.Telemetry.Action("fiche.mail", true); }
            catch (Exception ex) { Services.Telemetry.Action("fiche.mail", false); FamilyCardStatus.Text = "Envoi impossible : " + ex.Message; }
        }

        private async Task<bool> SendFamilyCardAsync()
        {
            var card = VisibleFamilyCard;
            if (_familyCard == null || card == null || card.Members.Count == 0) return false;
            var email = (FamilyCardEmailBox.Text ?? "").Trim();
            if (!System.Net.Mail.MailAddress.TryCreate(email, out _)) throw new InvalidOperationException("Indiquez une adresse mail valide.");
            var dialog = new ContentDialog
            {
                Title = "Envoyer la fiche par mail ?", XamlRoot = XamlRoot, PrimaryButtonText = "Envoyer", CloseButtonText = "Annuler", DefaultButton = ContentDialogButton.Close,
                Content = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = $"Fiche de {string.Join(", ", card.Members.Select(m => m.Name))} ({card.Appointments.Count} rendez-vous) à {email}." }
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return false;
            FamilyCardStatus.Text = "Envoi par le serveur…";
            var result = _familyCardAdded.Count == 0
                ? await Server().InvokeAsync<string>("FamilyCardSendMail", _familyCard.PatientId, email, _familyCardExcluded.ToList())
                : await Server().InvokeAsync<string>("FamilyCardSendMailWith", _familyCard.PatientId, email, _familyCardExcluded.ToList(), _familyCardAdded.ToList());
            FamilyCardStatus.Text = result + " (visible dans l'historique SMS et mail).";
            await LoadInviteUpdatesAsync();
            return true;
        }

    }
}
