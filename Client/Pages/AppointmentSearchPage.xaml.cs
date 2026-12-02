using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Client.Helpers;
using Client.Models;
using Client.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Provider;
using WinRT.Interop;
using System.Text;

namespace Client.Pages
{
    public sealed partial class AppointmentSearchPage : Page
    {
        private AppointmentSearchConfig? _config;
        private MachineConfig _machineConfig = MachineConfig.Load();
        private CancellationTokenSource? _searchToken;
        private bool _suppressHorizonUpdate;
        private readonly ISchoolHolidayService _holidayService = new SchoolHolidayService();
        private int _searchOffsetMonths;
        private DateTime? _lastRangeStart;
        private DateTime? _lastRangeEnd;
        private const int OverlapMarginDays = 1;

        public ObservableCollection<AppointmentSearchResult> Results { get; } = new();

        public AppointmentSearchPage()
        {
            InitializeComponent();
            Loaded += AppointmentSearchPage_Loaded;
            Unloaded += AppointmentSearchPage_Unloaded;
        }

        private async void AppointmentSearchPage_Loaded(object sender, RoutedEventArgs e)
        {
            await LoadConfigAsync();
            if (ReferenceDatePicker.Date is null)
            {
                ReferenceDatePicker.Date = DateTimeOffset.Now.AddMonths(1);
            }
        }

        private void AppointmentSearchPage_Unloaded(object sender, RoutedEventArgs e)
        {
            _searchToken?.Cancel();
            _searchToken?.Dispose();
            _searchToken = null;
        }

        private async Task LoadConfigAsync()
        {
            try
            {
                DateRangeText.Text = string.Empty;
                var cfg = await App.ChatService.GetAppointmentSearchConfigAsync();
                _config = cfg ?? new AppointmentSearchConfig();
                if (!_config.IsValid())
                {
                    StatusText.Text = "Configuration incomplète. Veuillez vérifier les paramètres RDV.";
                }
                else
                {
                    StatusText.Text = string.Empty;
                }
            }
            catch (Exception ex)
            {
                Logger.LogException("[AppointmentSearch] LoadConfig", ex, "CLI41");
                StatusText.Text = "Impossible de charger la configuration (voir les journaux).";
            }
        }

        private async Task RunSearchAsync(bool allowOverload, bool resetOffset)
        {
            DateRangeText.Text = string.Empty;
            if (_config == null || !_config.IsValid())
            {
                await ShowDialogAsync("Configuration manquante", "Les paramètres de connexion à la base Access ne sont pas définis.");
                return;
            }

            if (ReferenceDatePicker.Date is null)
            {
                await ShowDialogAsync("Date manquante", "Veuillez sélectionner une date de référence.");
                return;
            }

            _machineConfig = MachineConfig.Load();

            if (resetOffset)
            {
                _searchOffsetMonths = 0;
                _lastRangeStart = null;
                _lastRangeEnd = null;
            }

            _searchToken?.Cancel();
            _searchToken?.Dispose();
            _searchToken = new CancellationTokenSource();

            var anchorDate = ReferenceDatePicker.Date.Value.Date;
            var mode = GetSelectedMode();
            var (rangeStart, rangeEnd, targetAnchor) = PrepareSearchRange(anchorDate, mode);
            DateRangeText.Text = $"Période analysée : {rangeStart:dd/MM/yyyy} au {rangeEnd:dd/MM/yyyy}";
            var canClimb = ClimbToggle.IsOn;
            var isFo = FoToggle.IsOn;
            var token = _searchToken.Token;
            var filters = BuildFilters();

            ToggleInputs(false);
            StatusText.Text = "Recherche en cours...";
            Results.Clear();

            using var action = Services.Telemetry.Begin("rdv.recherche");
            try
            {
                var service = new AppointmentSearchService(_config, _machineConfig, _holidayService);
                var slots = await service.FindAvailableSlotsAsync(targetAnchor, mode, canClimb, isFo, allowOverload, filters, token);
                var groupedResults = AppointmentGroupBuilder.BuildResults(slots, filters);

                _lastRangeStart = rangeStart;
                _lastRangeEnd = rangeEnd;

                foreach (var result in groupedResults)
                {
                    Results.Add(result);
                }

                if (groupedResults.Any())
                {
                    var offsetText = $" (ancre au {targetAnchor:dd/MM/yyyy})";
                    if (_searchOffsetMonths != 0)
                    {
                        var direction = _searchOffsetMonths > 0 ? "vers le futur" : "vers le passé";
                        var months = Math.Abs(_searchOffsetMonths);
                        offsetText = $" (ancre au {targetAnchor:dd/MM/yyyy}, décalée de {months} mois {direction})";
                    }
                    StatusText.Text = $"{groupedResults.Count} proposition(s) trouvée(s){offsetText}.";
                }
                else
                {
                    StatusText.Text = "Aucun créneau ne respecte les contraintes.";
                }
                action.Ok();
            }
            catch (OperationCanceledException)
            {
                action.Cancel();
                StatusText.Text = "Recherche annulée.";
            }
            catch (Exception ex)
            {
                Logger.LogException("[AppointmentSearch] RunSearch", ex, "CLI42");
                StatusText.Text = "Erreur pendant la recherche (voir les journaux).";
                await ShowDialogAsync("Erreur", ex.Message);
            }
            finally
            {
                ToggleInputs(true);
            }
        }

        private void ToggleInputs(bool isEnabled)
        {
            HorizonCombo.IsEnabled = isEnabled;
            ReferenceDatePicker.IsEnabled = isEnabled;
            ModeCombo.IsEnabled = isEnabled;
            ClimbToggle.IsEnabled = isEnabled;
            FoToggle.IsEnabled = isEnabled;
            SearchBeforeButton.IsEnabled = isEnabled;
            SearchButton.IsEnabled = isEnabled;
            SearchOverloadButton.IsEnabled = isEnabled;
            PersonCountCombo.IsEnabled = isEnabled;
            DayPreferenceCombo.IsEnabled = isEnabled;
            DayPartCombo.IsEnabled = isEnabled;
            HolidayCombo.IsEnabled = isEnabled;
            HolidayZoneCombo.IsEnabled = isEnabled;
            SearchFurtherButton.IsEnabled = isEnabled;
            if (ExportButton is not null)
            {
                ExportButton.IsEnabled = isEnabled && Results.Any();
            }
        }

        private SearchMode GetSelectedMode()
        {
            if (ModeCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            {
                if (Enum.TryParse<SearchMode>(tag, out var mode))
                {
                    return mode;
                }
            }
            return SearchMode.Around;
        }

        private AppointmentSearchFilters BuildFilters()
        {
            var filters = new AppointmentSearchFilters
            {
                PersonCount = GetSelectedPersonCount(),
                PreferredDay = GetPreferredDay(),
                TimePreference = GetTimePreference(),
                HolidayFilter = GetHolidayFilter(),
                HolidayZone = GetHolidayZone()
            };
            return filters;
        }

        private int GetSelectedPersonCount()
        {
            if (PersonCountCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag && int.TryParse(tag, out var count))
            {
                return Math.Clamp(count, 1, 4);
            }

            return 1;
        }

        private DayOfWeek? GetPreferredDay()
        {
            if (DayPreferenceCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            {
                if (string.Equals(tag, "Any", StringComparison.OrdinalIgnoreCase))
                    return null;

                if (Enum.TryParse<DayOfWeek>(tag, true, out var day))
                    return day;
            }

            return null;
        }

        private TimeOfDayPreference GetTimePreference()
        {
            if (DayPartCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            {
                if (Enum.TryParse<TimeOfDayPreference>(tag, true, out var preference))
                {
                    return preference;
                }
            }

            return TimeOfDayPreference.Any;
        }

        private SchoolHolidayFilter GetHolidayFilter()
        {
            if (HolidayCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            {
                if (Enum.TryParse<SchoolHolidayFilter>(tag, true, out var filter))
                {
                    return filter;
                }
            }

            return SchoolHolidayFilter.Any;
        }

        private SchoolHolidayZone GetHolidayZone()
        {
            if (HolidayZoneCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            {
                if (Enum.TryParse<SchoolHolidayZone>(tag, true, out var zone))
                {
                    return zone;
                }
            }

            return SchoolHolidayZone.Any;
        }

        private void HorizonCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (HorizonCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            {
                if (tag.Equals("custom", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                if (int.TryParse(tag, out var months))
                {
                    if (ReferenceDatePicker is null)
                    {
                        return;
                    }

                    _suppressHorizonUpdate = true;
                    ReferenceDatePicker.Date = DateTimeOffset.Now.AddMonths(months);
                    _suppressHorizonUpdate = false;
                }
            }
        }

        private void ReferenceDatePicker_DateChanged(CalendarDatePicker sender, CalendarDatePickerDateChangedEventArgs args)
        {
            if (_suppressHorizonUpdate)
                return;

            if (args.NewDate != null && HorizonCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag && !tag.Equals("custom", StringComparison.OrdinalIgnoreCase))
            {
                HorizonCombo.SelectedIndex = HorizonCombo.Items.Count - 1;
            }
        }

        private async Task ShowDialogAsync(string title, string message)
        {
            if (Content is not FrameworkElement root)
                return;

            var dialog = new ContentDialog
            {
                Title = title,
                Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                CloseButtonText = "Fermer",
                XamlRoot = root.XamlRoot
            };

            await dialog.ShowAsync();
        }

        private async void Search_Click(object sender, RoutedEventArgs e)
        {
            await RunSearchAsync(false, true);
        }

        private async void SearchOverload_Click(object sender, RoutedEventArgs e)
        {
            await RunSearchAsync(true, true);
        }

        private async void SearchBefore_Click(object sender, RoutedEventArgs e)
        {
            _searchOffsetMonths--;
            await RunSearchAsync(false, false);
        }

        private async void SearchFurther_Click(object sender, RoutedEventArgs e)
        {
            _searchOffsetMonths++;
            await RunSearchAsync(false, false);
        }

        private (DateTime start, DateTime end, DateTime anchor) PrepareSearchRange(DateTime anchorDate, SearchMode mode)
        {
            var targetAnchor = anchorDate.AddMonths(_searchOffsetMonths);
            var (rangeStart, rangeEnd) = ComputeSearchRange(targetAnchor, mode);

            if (_lastRangeEnd.HasValue)
            {
                var desiredStart = _lastRangeEnd.Value.AddDays(-OverlapMarginDays);
                while (rangeStart > desiredStart)
                {
                    targetAnchor = targetAnchor.AddDays(-1);
                    (rangeStart, rangeEnd) = ComputeSearchRange(targetAnchor, mode);
                }
            }

            if (_lastRangeStart.HasValue)
            {
                var desiredEnd = _lastRangeStart.Value.AddDays(OverlapMarginDays);
                while (rangeEnd < desiredEnd)
                {
                    targetAnchor = targetAnchor.AddDays(1);
                    (rangeStart, rangeEnd) = ComputeSearchRange(targetAnchor, mode);
                }
            }

            return (rangeStart, rangeEnd, targetAnchor);
        }

        private (DateTime start, DateTime end) ComputeSearchRange(DateTime anchor, SearchMode mode)
        {
            var start = anchor;
            var end = anchor;
            if (mode == SearchMode.Around)
            {
                start = anchor.Date.AddDays(-7);
                end = anchor.Date.AddDays(14).AddHours(23).AddMinutes(59);
            }
            else
            {
                start = anchor.Date;
                end = anchor.Date.AddDays(21).AddHours(23).AddMinutes(59);
            }

            return (start, end);
        }

        private async void Export_Click(object sender, RoutedEventArgs e)
        {
            if (!Results.Any())
            {
                await ShowDialogAsync("Aucun résultat", "Il n'y a pas de résultats à exporter.");
                return;
            }

            if (App.MainWindow is null)
            {
                await ShowDialogAsync("Export impossible", "La fenêtre principale n'est pas disponible.");
                return;
            }

            var picker = new FileSavePicker();
            picker.FileTypeChoices.Add("Fichier CSV", new List<string> { ".csv" });
            picker.SuggestedFileName = $"RDV_{DateTime.Now:yyyyMMdd_HHmm}";

            var hwnd = WindowNative.GetWindowHandle(App.MainWindow);
            InitializeWithWindow.Initialize(picker, hwnd);

            var file = await picker.PickSaveFileAsync();
            if (file == null)
                return;

            try
            {
                var content = BuildCsvExportContent();
                CachedFileManager.DeferUpdates(file);
                await FileIO.WriteTextAsync(file, content);
                await CachedFileManager.CompleteUpdatesAsync(file);
            }
            catch (Exception ex)
            {
                await ShowDialogAsync("Erreur d'export", $"Impossible d'exporter les résultats : {ex.Message}");
            }
        }

        private string BuildCsvExportContent()
        {
            var builder = new StringBuilder();
            builder.AppendLine("Date;Nombre de personnes;Créneaux;Détail;Surcharge;Tolérance rouge;RDV existants");

            var orderedResults = Results
                .OrderBy(r => r.Day == DateTime.MinValue ? DateTime.MaxValue : r.Day)
                .ThenBy(r => r.Slots.FirstOrDefault()?.Slot.SlotStart ?? DateTime.MaxValue)
                .ToList();

            foreach (var result in orderedResults)
            {
                var orderedSlots = result.Slots
                    .OrderBy(s => s.Slot.SlotStart)
                    .ToList();

                var day = orderedSlots.FirstOrDefault()?.Slot.SlotStart.Date ?? result.Day;
                var dateText = day == DateTime.MinValue ? string.Empty : day.ToString("dd/MM/yyyy");
                var slotTimes = string.Join(", ", orderedSlots.Select(s => s.Slot.TimeLabel));
                var detailedSlots = string.Join(" | ", orderedSlots.Select(s => $"{s.Slot.TimeLabel} : {s.Slot.Summary}"));
                var overload = result.UsesOverload ? "Oui" : "Non";
                var redRelax = result.UsesRedRelaxation ? "Oui" : "Non";

                builder.AppendLine(string.Join(";", new[]
                {
                    EscapeCsv(dateText),
                    EscapeCsv(result.PersonCount.ToString()),
                    EscapeCsv(slotTimes),
                    EscapeCsv(result.Detail),
                    EscapeCsv(overload),
                    EscapeCsv(redRelax),
                    EscapeCsv(detailedSlots)
                }));
            }

            return builder.ToString();
        }

        private static string EscapeCsv(string value)
        {
            value ??= string.Empty;
            if (value.Contains('"') || value.Contains(';') || value.Contains('\n') || value.Contains('\r'))
            {
                value = value.Replace("\"", "\"\"");
                return $"\"{value}\"";
            }

            return value;
        }
    }
}
