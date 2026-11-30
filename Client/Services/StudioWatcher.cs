using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Client.SmsMail.Services;

namespace Client.Services
{
    /// <summary>
    /// Surveille STUDIOV.INI (lecture seule) : quand StudioV ouvre un autre dossier, il y écrit le numéro du patient
    /// (<c>[Echange] NumPat</c>) et <see cref="PatientOpened"/> est levé. Rien ne se passe sur un poste sans StudioV.
    /// </summary>
    public sealed class StudioWatcher : IDisposable
    {
        private readonly string _path;
        private FileSystemWatcher? _watcher;
        private CancellationTokenSource? _pause;
        private (int? Patient, int? Consultation) _last;

        /// <summary>Dossier ouvert (patient, consultation) : levé quand l'un des deux change.</summary>
        public event Action<int, int?>? PatientOpened;

        /// <summary>Plus aucun dossier ouvert (titre « [RM] - StudioVision ») ou StudioV fermé.</summary>
        public event Action? DossierClosed;

        private Timer? _titleTimer;
        private bool _dossierWasOpen;

        public StudioWatcher(string path) { _path = path; }

        public bool Start()
        {
            var folder = Path.GetDirectoryName(_path);
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return false;
            _last = TryRead(); // le dossier déjà ouvert au démarrage ne rouvre pas le post-it
            _watcher = new FileSystemWatcher(folder, Path.GetFileName(_path))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                EnableRaisingEvents = true,
            };
            _watcher.Changed += (_, _) => Debounce();
            _watcher.Created += (_, _) => Debounce();
            _watcher.Renamed += (_, _) => Debounce();
            // STUDIOV.INI ne dit pas quand un dossier est fermé : le titre de la fenêtre StudioV, lui, le dit.
            _titleTimer = new Timer(_ => CheckTitle(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1));
            return true;
        }

        // StudioV réécrit le fichier en plusieurs fois : on attend qu'il ait fini avant de le lire.
        private async void Debounce()
        {
            _pause?.Cancel();
            var pause = _pause = new CancellationTokenSource();
            try { await Task.Delay(150, pause.Token); } catch (TaskCanceledException) { return; }
            (int? Patient, int? Consultation) current = (null, null);
            for (int attempt = 0; attempt < 5 && current.Patient == null; attempt++)
            {
                current = TryRead();
                if (current.Patient == null) { try { await Task.Delay(200, pause.Token); } catch (TaskCanceledException) { return; } }
            }
            if (current.Patient is not int id || current == _last) return;
            _last = current;
            PatientOpened?.Invoke(id, current.Consultation);
        }

        /// <summary>Numéro de consultation lu au démarrage (pour ne pas prendre la consultation déjà ouverte pour une nouvelle).</summary>
        public int? StartConsultation => _last.Consultation;

        private (int? Patient, int? Consultation) TryRead()
        {
            try { var text = StudioIni.Read(_path); return (StudioIni.OpenPatient(text), StudioIni.OpenConsultation(text)); }
            catch (IOException) { return (null, null); }
            catch (UnauthorizedAccessException) { return (null, null); }
        }

        private void CheckTitle()
        {
            bool? open = null;
            try
            {
                foreach (var title in VisibleWindowTitles())
                    if (StudioIni.DossierOpen(title) is bool state) { open = (open ?? false) || state; }
            }
            catch (Exception) { return; }
            var isOpen = open == true;
            if (_dossierWasOpen && !isOpen)
            {
                // Le même dossier rouvert ensuite doit pouvoir rouvrir le post-it.
                _last = (null, _last.Consultation);
                DossierClosed?.Invoke();
            }
            _dossierWasOpen = isOpen;
        }

        /// <summary>Une fiche patient est-elle ouverte (titre de StudioV contenant « Fiche PATIENTS ») ?</summary>
        public bool PatientFicheOpen()
        {
            try { return VisibleWindowTitles().Any(t => StudioIni.DossierOpen(t) == true); }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Date de la consultation ouverte, lue dans les onglets de la fiche StudioV (« … du lundi 13 octobre 2025 »), ou null.
        /// Les onglets sont des fenêtres filles de StudioV : on les parcourt sous chaque fenêtre StudioVision.
        /// </summary>
        public DateTime? CurrentConsultationDate()
        {
            try
            {
                DateTime? found = null;
                EnumWindows((handle, _) =>
                {
                    if (!IsWindowVisible(handle) || !Title(handle).Contains("StudioVision", StringComparison.OrdinalIgnoreCase)) return true;
                    EnumChildWindows(handle, (child, _) =>
                    {
                        if (IsWindowVisible(child) && Client.SmsMail.Services.StudioIni.ConsultationDate(Title(child)) is DateTime date)
                        {
                            found = date;
                            return false;
                        }
                        return true;
                    }, IntPtr.Zero);
                    return found == null;
                }, IntPtr.Zero);
                return found;
            }
            catch (Exception) { return null; }
        }

        private static string Title(IntPtr handle)
        {
            var length = GetWindowTextLength(handle);
            if (length <= 0 || length > 1000) return string.Empty;
            var text = new System.Text.StringBuilder(length + 1);
            GetWindowText(handle, text, text.Capacity);
            return text.ToString();
        }

        /// <summary>Date de la fiche ouverte dans StudioV d'après le titre de sa fenêtre, ou null (pas de fiche, pas de date).</summary>
        public DateTime? CurrentFicheDate()
        {
            try { return VisibleWindowTitles().Select(StudioIni.FicheDate).FirstOrDefault(d => d.HasValue); }
            catch (Exception) { return null; }
        }

        private static System.Collections.Generic.List<string> VisibleWindowTitles()
        {
            var titles = new System.Collections.Generic.List<string>();
            EnumWindows((handle, _) =>
            {
                if (!IsWindowVisible(handle)) return true;
                var length = GetWindowTextLength(handle);
                if (length <= 0 || length > 1000) return true;
                var text = new System.Text.StringBuilder(length + 1);
                GetWindowText(handle, text, text.Capacity);
                titles.Add(text.ToString());
                return true;
            }, IntPtr.Zero);
            return titles;
        }

        private delegate bool EnumWindowsProc(IntPtr handle, IntPtr parameter);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr handle);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr parameter);
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr handle, System.Text.StringBuilder text, int maxCount);
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int GetWindowTextLength(IntPtr handle);

        public void Dispose()
        {
            _titleTimer?.Dispose();
            _pause?.Cancel();
            _watcher?.Dispose();
        }
    }
}
