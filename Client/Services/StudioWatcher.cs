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
                // Toutes les fenêtres du programme StudioV (la fiche peut être une fenêtre séparée), et leurs éléments internes.
                var studioProcesses = new System.Collections.Generic.HashSet<uint>();
                EnumWindows((handle, _) =>
                {
                    if (IsWindowVisible(handle) && Title(handle).Contains("StudioVision", StringComparison.OrdinalIgnoreCase)
                        && GetWindowThreadProcessId(handle, out var pid) != 0) studioProcesses.Add(pid);
                    return true;
                }, IntPtr.Zero);
                int windows = 0, children = 0, withText = 0, hidden = 0;
                var dates = new System.Collections.Generic.List<(DateTime Date, bool Visible)>();
                var classes = new System.Collections.Generic.Dictionary<string, int>();
                // Durée maximale d'une lecture : StudioV occupé répond lentement à chaque élément (jusqu'à 200 ms).
                var budget = System.Diagnostics.Stopwatch.StartNew();
                var truncated = false;
                void Check(IntPtr handle, bool visible)
                {
                    if (budget.ElapsedMilliseconds > 400) { truncated = true; return; }
                    var text = ChildText(handle);
                    if (text.Length > 0) withText++;
                    var name = ClassName(handle);
                    if (name.Length > 0) classes[name] = classes.TryGetValue(name, out var n) ? n + 1 : 1;
                    if (Client.SmsMail.Services.StudioIni.ConsultationDate(text) is DateTime date) dates.Add((date.Date, visible));
                }
                EnumWindows((handle, _) =>
                {
                    if (!IsWindowVisible(handle) || GetWindowThreadProcessId(handle, out var pid) == 0 || !studioProcesses.Contains(pid)) return true;
                    windows++;
                    Check(handle, true);
                    // Aussi les éléments cachés : les onglets non affichés de la fiche sont des fenêtres cachées, et leur titre porte la
                    // date (« … du lundi 13 octobre 2025 »). Avant, seuls les éléments visibles étaient lus : date trouvée une fois sur huit.
                    EnumChildWindows(handle, (child, _) =>
                    {
                        children++;
                        var visible = IsWindowVisible(child);
                        if (!visible) hidden++;
                        if (children <= 400) Check(child, visible);
                        return true;
                    }, IntPtr.Zero);
                    return true;
                }, IntPtr.Zero);
                // Une consultation d'aujourd'hui dans la fiche ouverte : c'est elle. Sinon la plus récente (fiche d'un autre jour).
                DateTime? found = dates.Count == 0 ? null : dates.Any(d => d.Date == DateTime.Today) ? DateTime.Today : dates.Max(d => d.Date);
                LastDateSource = found is not DateTime f ? "introuvable"
                    : dates.Any(d => d.Date == f && d.Visible) ? "onglet affiché" : "onglet caché";
                // Pour le diagnostic : nombre de fenêtres, de textes, de dates et types d'éléments (jamais les textes, qui contiennent des noms).
                var kinds = string.Join(" ", classes.OrderByDescending(c => c.Value).Take(6).Select(c => $"{c.Key}×{c.Value}"));
                LastScan = $"fenêtres StudioV {windows}, éléments {children} (cachés {hidden}), textes lus {withText}, dates {dates.Count} "
                    + $"(visibles {dates.Count(d => d.Visible)}){(truncated ? ", lecture écourtée" : "")} · {kinds}";
                return found;
            }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// StudioV tourne-t-il en administrateur ? Dans ce cas Windows isole ses fenêtres d'EyeChat (programme normal) : EyeChat ne
        /// peut ni passer devant lui, ni lire le texte de ses fenêtres. Réponse : « administrateur », « normal » ou « inconnu »
        /// (droits refusés = presque toujours administrateur).
        /// </summary>
        public static string StudioElevation()
        {
            try
            {
                uint pid = 0;
                EnumWindows((handle, _) =>
                {
                    if (IsWindowVisible(handle) && Title(handle).Contains("StudioVision", StringComparison.OrdinalIgnoreCase)) { GetWindowThreadProcessId(handle, out pid); return false; }
                    return true;
                }, IntPtr.Zero);
                if (pid == 0) return "StudioV fermé";
                const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, TOKEN_QUERY = 0x0008;
                var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (process == IntPtr.Zero) return "administrateur (accès refusé)";
                try
                {
                    if (!OpenProcessToken(process, TOKEN_QUERY, out var token)) return "administrateur (accès refusé)";
                    try
                    {
                        // TokenElevation = 20 : un entier, 1 si le programme tourne en administrateur.
                        var elevated = 0;
                        return GetTokenInformation(token, 20, ref elevated, sizeof(int), out _) ? (elevated != 0 ? "administrateur" : "normal") : "inconnu";
                    }
                    finally { CloseHandle(token); }
                }
                finally { CloseHandle(process); }
            }
            catch (Exception) { return "inconnu"; }
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);
        [System.Runtime.InteropServices.DllImport("advapi32.dll")] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [System.Runtime.InteropServices.DllImport("advapi32.dll")] private static extern bool GetTokenInformation(IntPtr token, int infoClass, ref int info, int length, out int returned);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

        /// <summary>Résumé anonyme de la dernière recherche de la date (nombre de fenêtres et de textes lus).</summary>
        public string LastScan { get; private set; } = "";

        /// <summary>Où la date a été trouvée : « onglet affiché », « onglet caché » ou « introuvable ».</summary>
        public string LastDateSource { get; private set; } = "";

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int GetClassName(IntPtr handle, System.Text.StringBuilder name, int capacity);

        /// <summary>Type d'élément Windows (« TTabSheet », « Edit »…) : pour comprendre comment StudioV affiche ses onglets.</summary>
        private static string ClassName(IntPtr handle)
        {
            try
            {
                var name = new System.Text.StringBuilder(128);
                var length = GetClassName(handle, name, name.Capacity);
                var text = length > 0 ? name.ToString() : "";
                // Nom de classe technique ; borné et sans chiffres (certains contiennent des adresses).
                text = new string(text.Where(ch => char.IsLetter(ch) || ch == '_' || ch == '.').Take(30).ToArray());
                return text;
            }
            catch (Exception) { return ""; }
        }

        private static string Title(IntPtr handle)
        {
            var length = GetWindowTextLength(handle);
            if (length <= 0 || length > 1000) return string.Empty;
            var text = new System.Text.StringBuilder(length + 1);
            GetWindowText(handle, text, text.Capacity);
            return text.ToString();
        }

        /// <summary>
        /// Texte d'une fenêtre ou d'un élément d'une autre application. GetWindowText ne lit pas le texte des éléments internes
        /// d'une autre application (seulement les vraies barres de titre) : on envoie WM_GETTEXT, avec un délai maximal pour ne
        /// jamais bloquer si StudioV ne répond pas.
        /// </summary>
        private static string ChildText(IntPtr handle)
        {
            const uint WM_GETTEXT = 0x000D, WM_GETTEXTLENGTH = 0x000E, SMTO_ABORTIFHUNG = 0x0002;
            try
            {
                if (SendMessageTimeout(handle, WM_GETTEXTLENGTH, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 200, out var len) != IntPtr.Zero)
                {
                    var length = (int)len.ToInt64();
                    if (length > 0 && length <= 1000)
                    {
                        var buffer = new System.Text.StringBuilder(length + 1);
                        if (SendMessageTimeoutText(handle, WM_GETTEXT, (IntPtr)(length + 1), buffer, SMTO_ABORTIFHUNG, 200, out _) != IntPtr.Zero)
                            return buffer.ToString();
                    }
                }
            }
            catch (Exception) { }
            return Title(handle);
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
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
        private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeoutText(IntPtr window, uint message, IntPtr wParam, System.Text.StringBuilder text, uint flags, uint timeout, out IntPtr result);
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
