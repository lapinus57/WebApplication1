using Microsoft.UI.Xaml;
using System;
using System.Runtime.InteropServices;
using WinRT.Interop;

namespace Client.Helpers
{
    public static class WindowHelper
    {
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const int SW_RESTORE = 9;
        private static readonly IntPtr HWND_TOPMOST = new(-1);
        private static readonly IntPtr HWND_NOTOPMOST = new(-2);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
            int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        public static void SetTopMost(Window window, bool topMost, bool activate)
        {
            var hwnd = WindowNative.GetWindowHandle(window);
            if (activate && IsIconic(hwnd))
            {
                ShowWindow(hwnd, SW_RESTORE);
            }

            uint flags = SWP_NOMOVE | SWP_NOSIZE | (activate ? 0u : SWP_NOACTIVATE);
            SetWindowPos(hwnd, topMost ? HWND_TOPMOST : HWND_NOTOPMOST,
                0, 0, 0, 0, flags);

            if (activate)
            {
                SetForegroundWindow(hwnd);
            }
        }

        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr processId);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
        [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
        private const byte VK_MENU = 0x12;
        private const uint KEYEVENTF_KEYUP = 0x0002;

        /// <summary>
        /// Met vraiment la fenêtre au premier plan quand l'utilisateur travaille dans un autre programme (StudioV) et tape un
        /// raccourci d'EyeChat. Windows refuse SetForegroundWindow à un programme en arrière-plan (il fait seulement clignoter
        /// son icône) : on restaure la fenêtre si elle est réduite, on la passe un instant au-dessus de tout, puis on se rattache
        /// brièvement à la saisie de la fenêtre active, ce qui autorise le changement ; en dernier recours, appui simulé sur Alt.
        /// </summary>
        /// <param name="keepTopMost">La fenêtre reste « toujours au-dessus » (réglage de l'utilisateur).</param>
        /// <returns>Comment le premier plan a été obtenu (pour le diagnostic) : « déjà devant », « directement »,
        /// « après rattachement », « après Alt » ou « échec ».</returns>
        public static string ForceForeground(Window window, bool keepTopMost)
        {
            var hwnd = WindowNative.GetWindowHandle(window);
            if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE);
            if (!keepTopMost) SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            if (GetForegroundWindow() == hwnd) { window.Activate(); return "déjà devant"; }

            var current = GetCurrentThreadId();
            var foregroundThread = GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero);
            var attached = foregroundThread != 0 && foregroundThread != current && AttachThreadInput(current, foregroundThread, true);
            try
            {
                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);
            }
            finally
            {
                if (attached) AttachThreadInput(current, foregroundThread, false);
            }
            var how = attached ? "après rattachement" : "directement";
            if (GetForegroundWindow() != hwnd)
            {
                keybd_event(VK_MENU, 0, 0, UIntPtr.Zero);
                keybd_event(VK_MENU, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
                SetForegroundWindow(hwnd);
                how = "après Alt";
            }
            window.Activate();
            return GetForegroundWindow() == hwnd ? how : "échec";
        }

        private const int SW_SHOWNOACTIVATE = 4;

        /// <summary>
        /// Met la fenêtre devant les autres (et la ressort si elle est réduite) SANS lui donner le clavier : on peut continuer
        /// à écrire dans StudioV pendant qu'un message arrive. Seul un clic dans EyeChat lui donne le clavier.
        /// </summary>
        /// <param name="keepTopMost">La fenêtre reste « toujours au-dessus » (réglage de l'utilisateur).</param>
        public static void ShowOnTopWithoutFocus(Window window, bool keepTopMost)
        {
            var hwnd = WindowNative.GetWindowHandle(window);
            if (IsIconic(hwnd)) ShowWindow(hwnd, SW_SHOWNOACTIVATE);
            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            // Hors « toujours au-dessus » : reste devant les fenêtres ouvertes (StudioV), sans rester au-dessus de tout.
            if (!keepTopMost) SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        public static bool IsForeground(Window window)
        {
            var hwnd = WindowNative.GetWindowHandle(window);
            return GetForegroundWindow() == hwnd;
        }
    }
}
