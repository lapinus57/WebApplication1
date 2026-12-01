using System.Diagnostics;
using System.Text;

namespace ChatServeur.ClientUpdate;

/// <summary>Résultat de la vérification d'un dossier de publication du serveur.</summary>
public sealed record ServerUpdateCheck(bool Ok, string Message, string CurrentVersion, string NewVersion, DateTime? NewBuilt);

/// <summary>
/// Mise à jour du serveur depuis l'administration : on indique le dossier de la nouvelle publication. Un script PowerShell
/// (data\maj\maj-serveur.ps1), lancé hors du serveur, arrête le serveur, sauvegarde l'installation (data\sauvegardes\serveur-…),
/// copie la publication en conservant le dossier data, appsettings*.json et le certificat (*.pfx), puis relance le serveur ;
/// si la copie échoue, l'ancienne version est remise. Compte rendu : data\maj\maj-serveur.log.
/// </summary>
public sealed class ServerSelfUpdate(string installFolder, bool runsAsService, string serviceName)
{
    public const string TaskName = "EyeChat mise a jour serveur";
    private string Install => Path.GetFullPath(installFolder).TrimEnd('\\', '/');
    private string UpdateFolder => Path.Combine(Install, "data", "maj");
    public string LogPath => Path.Combine(UpdateFolder, "maj-serveur.log");
    public bool RunsAsService => runsAsService;

    /// <summary>Nom du programme du serveur (Serveur.exe) et de sa bibliothèque (Serveur.dll).</summary>
    private static string ExeName => Path.GetFileName(Environment.ProcessPath ?? "Serveur.exe");
    private static string MainDll => typeof(ServerSelfUpdate).Assembly.GetName().Name + ".dll";

    public static string VersionOf(string folder)
    {
        var dll = Path.Combine(folder, MainDll);
        if (!File.Exists(dll)) return "";
        var info = FileVersionInfo.GetVersionInfo(dll);
        return string.IsNullOrWhiteSpace(info.ProductVersion) ? info.FileVersion ?? "" : info.ProductVersion.Split('+')[0];
    }

    public string CurrentVersion => VersionOf(Install);
    public DateTime? CurrentBuilt => File.Exists(Path.Combine(Install, MainDll)) ? File.GetLastWriteTime(Path.Combine(Install, MainDll)) : null;

    /// <summary>Vérifie que le dossier est bien une publication du serveur, différente de l'installation.</summary>
    public ServerUpdateCheck Check(string? folder)
    {
        var source = (folder ?? "").Trim().Trim('"');
        ServerUpdateCheck Fail(string message) => new(false, message, CurrentVersion, "", null);
        if (source.Length == 0) return Fail("Indiquez le dossier de la nouvelle publication du serveur.");
        if (!Path.IsPathRooted(source)) return Fail("Indiquez un chemin complet (par exemple C:\\Users\\…\\publishserveur ou \\\\serveur\\partage\\publishserveur).");
        string full;
        try { full = Path.GetFullPath(source).TrimEnd('\\', '/'); }
        catch (Exception) { return Fail("Chemin invalide."); }
        if (!Directory.Exists(full)) return Fail("Le serveur ne trouve pas ce dossier (chemin, ou droits du compte du serveur sur le partage).");
        if (string.Equals(full, Install, StringComparison.OrdinalIgnoreCase)) return Fail("C'est le dossier où le serveur est déjà installé : indiquez le dossier de la nouvelle publication.");
        if (Install.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || full.StartsWith(Install + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return Fail("Le dossier de publication ne doit pas être dans l'installation (ni l'inverse).");
        if (!File.Exists(Path.Combine(full, MainDll)) || (OperatingSystem.IsWindows() && !File.Exists(Path.Combine(full, ExeName))))
            return Fail($"Ce dossier n'est pas une publication du serveur EyeChat ({MainDll} introuvable).");
        var version = VersionOf(full);
        var built = File.GetLastWriteTime(Path.Combine(full, MainDll));
        var message = $"Publication trouvée : version {version}, compilée le {built:dd/MM/yyyy HH:mm}.";
        if (CurrentBuilt is { } now && built <= now) message += " Attention : elle n'est pas plus récente que le serveur installé.";
        return new(true, message, CurrentVersion, version, built);
    }

    /// <summary>
    /// Lance la mise à jour hors du serveur. Renvoie vrai si le serveur doit maintenant s'arrêter lui-même (mode application) ;
    /// en service Windows, c'est la tâche planifiée qui arrête et relance le service.
    /// </summary>
    public bool Start(string folder)
    {
        if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("La mise à jour automatique du serveur ne fonctionne que sous Windows.");
        var check = Check(folder);
        if (!check.Ok) throw new InvalidOperationException(check.Message);
        var source = Path.GetFullPath(folder.Trim().Trim('"')).TrimEnd('\\', '/');
        Directory.CreateDirectory(UpdateFolder);
        var script = Path.Combine(UpdateFolder, "maj-serveur.ps1");
        File.WriteAllText(script, Script, new UTF8Encoding(true));
        if (File.Exists(LogPath)) File.Delete(LogPath);
        static string Q(string s) => "\"" + s.Replace("\"", "") + "\"";
        var args = $"-NoProfile -ExecutionPolicy Bypass -File {Q(script)} -Source {Q(source)} -Install {Q(Install)} -Log {Q(LogPath)}";
        if (runsAsService)
        {
            // Tâche planifiée à usage unique (compte SYSTEM) : elle survit à l'arrêt du service et le relance.
            var cmd = Path.Combine(UpdateFolder, "maj-serveur.cmd");
            // UTF-8 (chcp 65001) : un chemin avec accents passe tel quel.
            File.WriteAllText(cmd, $"@echo off\r\nchcp 65001 >nul\r\npowershell.exe {args} -Service {Q(serviceName)} -Task {Q(TaskName)}\r\n", new UTF8Encoding(false));
            Run("schtasks.exe", $"/Create /TN {Q(TaskName)} /TR {Q(cmd)} /SC ONCE /ST 23:59 /RU SYSTEM /RL HIGHEST /F");
            Run("schtasks.exe", $"/Run /TN {Q(TaskName)}");
            return false;
        }
        // Serveur lancé comme application : le script attend sa fermeture, copie, puis le relance.
        Process.Start(new ProcessStartInfo("powershell.exe", $"{args} -ProcessId {Environment.ProcessId} -Exe {Q(ExeName)}")
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = UpdateFolder,
        });
        return true;
    }

    private static void Run(string file, string arguments)
    {
        using var p = Process.Start(new ProcessStartInfo(file, arguments)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        }) ?? throw new InvalidOperationException($"{file} n'a pas pu démarrer.");
        var error = p.StandardError.ReadToEnd();
        p.WaitForExit(30000);
        if (p.ExitCode != 0) throw new InvalidOperationException($"{file} : {error.Trim()}");
    }

    /// <summary>Compte rendu de la dernière mise à jour (fin du journal), ou vide.</summary>
    public string LastLog()
    {
        try
        {
            if (!File.Exists(LogPath)) return "";
            // Sans l'en-tête technique de Start-Transcript (lignes d'étoiles et « Nom: valeur » qui suivent).
            var lines = new List<string>();
            var header = false;
            foreach (var line in File.ReadAllLines(LogPath))
            {
                if (line.StartsWith("*****")) { header = !header; continue; }
                if (!header && line.Trim().Length > 0) lines.Add(line);
            }
            return string.Join(Environment.NewLine, lines.TakeLast(25)) + Environment.NewLine + $"(journal du {File.GetLastWriteTime(LogPath):dd/MM/yyyy HH:mm})";
        }
        catch (IOException) { return "Mise à jour en cours…"; }
    }

    /// <summary>Script de mise à jour : mêmes règles de conservation que ChatServeurService.ps1 (-Action Update).</summary>
    public const string Script = """
        param([string]$Source, [string]$Install, [string]$Log, [string]$Service, [string]$Task, [int]$ProcessId, [string]$Exe)
        $ErrorActionPreference = 'Stop'
        try { Start-Transcript -LiteralPath $Log -Force | Out-Null } catch { }
        # Fichiers propres à chaque installation : jamais remplacés s'ils existent déjà. Le dossier data n'est jamais copié.
        $PreservedFileNames = @('appsettings.json', 'appsettings.Production.json', 'appsettings.Development.json')
        $PreservedExtensions = @('.pfx')
        function Copy-Release([string]$From, [string]$To) {
            $separators = [char[]]@([System.IO.Path]::DirectorySeparatorChar, [System.IO.Path]::AltDirectorySeparatorChar)
            $root = (Resolve-Path -LiteralPath $From).ProviderPath.TrimEnd($separators)
            foreach ($item in Get-ChildItem -LiteralPath $root -Recurse -Force) {
                $relative = $item.FullName.Substring($root.Length).TrimStart($separators)
                if ($relative.Split($separators)[0] -ieq 'data') { continue }
                $target = Join-Path $To $relative
                if ($item.PSIsContainer) { New-Item -ItemType Directory -Force -Path $target | Out-Null; continue }
                $atRoot = $relative.IndexOfAny($separators) -lt 0
                $preserved = $atRoot -and (($PreservedFileNames -contains $item.Name) -or ($PreservedExtensions -contains $item.Extension))
                if ($preserved -and (Test-Path -LiteralPath $target)) { Write-Host "Conservé (réglages de cette installation) : $relative"; continue }
                Copy-Item -LiteralPath $item.FullName -Destination $target -Force
            }
        }
        $backup = $null
        try {
            Write-Host "Mise à jour du serveur depuis $Source"
            if ($Service) {
                Write-Host "Arrêt du service $Service..."
                Stop-Service -Name $Service -Force
                (Get-Service -Name $Service).WaitForStatus('Stopped', [TimeSpan]::FromMinutes(2))
            }
            if ($ProcessId -gt 0) {
                Write-Host "Attente de la fermeture du serveur..."
                try { Wait-Process -Id $ProcessId -Timeout 120 -ErrorAction Stop } catch { }
            }
            Start-Sleep -Seconds 2
            $backup = Join-Path $Install ("data\sauvegardes\serveur-" + (Get-Date -Format 'yyyyMMdd-HHmmss'))
            New-Item -ItemType Directory -Force -Path $backup | Out-Null
            Get-ChildItem -LiteralPath $Install -Force | Where-Object { $_.Name -ine 'data' } |
                ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $backup -Recurse -Force }
            Write-Host "Sauvegarde de la version installée : $backup"
            # Seules les 3 dernières sauvegardes du programme sont gardées (les bases ont leur propre sauvegarde).
            Get-ChildItem -LiteralPath (Join-Path $Install 'data\sauvegardes') -Directory -Filter 'serveur-*' |
                Sort-Object Name -Descending | Select-Object -Skip 3 | ForEach-Object { Remove-Item -LiteralPath $_.FullName -Recurse -Force }
            try {
                Copy-Release -From $Source -To $Install
                Write-Host "Mise à jour terminée : fichiers copiés (data, appsettings.json et certificat conservés)."
            }
            catch {
                Write-Host "ÉCHEC de la copie : $($_.Exception.Message). Retour à la version précédente."
                Get-ChildItem -LiteralPath $backup -Force | ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $Install -Recurse -Force }
                Write-Host "Version précédente remise."
            }
        }
        catch { Write-Host "ERREUR : $($_.Exception.Message)" }
        finally {
            try {
                if ($Service) { Start-Service -Name $Service }
                elseif ($Exe) { Start-Process -FilePath (Join-Path $Install $Exe) -WorkingDirectory $Install }
                Write-Host "Serveur relancé."
            }
            catch { Write-Host "ERREUR au redémarrage : $($_.Exception.Message). Relancez le serveur à la main." }
            if ($Task) { schtasks.exe /Delete /TN $Task /F | Out-Null }
            try { Stop-Transcript | Out-Null } catch { }
        }
        """;
}
