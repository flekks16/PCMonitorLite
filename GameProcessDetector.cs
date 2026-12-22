using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace PCMonitorLite;

/// <summary>
/// Detects foreground games using a small known-game allowlist and Steam's installed-game manifests.
/// It deliberately does not classify arbitrary fullscreen applications as games.
/// </summary>
public static class GameProcessDetector
{
    private static readonly HashSet<string> KnownProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "cs2", "rdr2", "GTA5", "Cyberpunk2077", "witcher3",
        "VALORANT-Win64-Shipping", "FortniteClient-Win64-Shipping"
    };

    private static readonly object CacheLock = new();
    private static string[] _steamInstallDirectories = Array.Empty<string>();
    private static DateTime _nextSteamRefreshUtc = DateTime.MinValue;

    public static bool IsForegroundGame(int processId, uint foregroundProcessId, string? processName)
        => IsForegroundGame(processId, foregroundProcessId, processName, null);

    public static bool IsForegroundGame(
        int processId, uint foregroundProcessId, string? processName, string? executablePath)
    {
        if (processId <= 0 || (uint)processId != foregroundProcessId)
            return false;

        if (!string.IsNullOrWhiteSpace(processName) && KnownProcessNames.Contains(processName))
            return true;

        return !string.IsNullOrWhiteSpace(executablePath)
            && IsInsideKnownSteamGame(executablePath);
    }

    internal static bool IsPathWithinDirectory(string path, string directory)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(directory))
            return false;

        try
        {
            string fullPath = Path.GetFullPath(path);
            string fullDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            string prefix = fullDirectory + Path.DirectorySeparatorChar;
            return fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsInsideKnownSteamGame(string executablePath)
    {
        string[] directories = GetSteamInstallDirectories();
        foreach (string directory in directories)
        {
            if (IsPathWithinDirectory(executablePath, directory))
                return true;
        }

        return false;
    }

    private static string[] GetSteamInstallDirectories()
    {
        lock (CacheLock)
        {
            if (DateTime.UtcNow < _nextSteamRefreshUtc)
                return _steamInstallDirectories;

            var libraryRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? steamRoot = null;

            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
                steamRoot = key?.GetValue("SteamPath") as string
                    ?? key?.GetValue("InstallPath") as string;
            }
            catch
            {
                // Steam may not be installed or its registry key may be inaccessible.
            }

            if (!string.IsNullOrWhiteSpace(steamRoot))
                libraryRoots.Add(steamRoot);

            try
            {
                string? programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                if (!string.IsNullOrWhiteSpace(programFiles))
                    libraryRoots.Add(Path.Combine(programFiles, "Steam"));
            }
            catch { }

            var discoveredRoots = new HashSet<string>(libraryRoots, StringComparer.OrdinalIgnoreCase);
            foreach (string root in libraryRoots.ToArray())
            {
                string libraryFile = Path.Combine(root, "steamapps", "libraryfolders.vdf");
                try
                {
                    if (!File.Exists(libraryFile))
                        continue;

                    string contents = File.ReadAllText(libraryFile);
                    foreach (Match match in Regex.Matches(contents, "\"path\"\s+\"([^\"]+)\"", RegexOptions.IgnoreCase))
                        discoveredRoots.Add(match.Groups[1].Value.Replace(@"\\", @"\"));
                }
                catch
                {
                    // A broken library list must not disable known-game detection.
                }
            }

            var installDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string root in discoveredRoots)
            {
                string steamApps = Path.Combine(root, "steamapps");
                try
                {
                    if (!Directory.Exists(steamApps))
                        continue;

                    foreach (string manifest in Directory.EnumerateFiles(steamApps, "appmanifest_*.acf", SearchOption.TopDirectoryOnly))
                    {
                        try
                        {
                            string contents = File.ReadAllText(manifest);
                            Match match = Regex.Match(contents, "\"installdir\"\s+\"([^\"]+)\"", RegexOptions.IgnoreCase);
                            if (!match.Success)
                                continue;

                            string installDirectory = Path.Combine(steamApps, "common", match.Groups[1].Value);
                            if (Directory.Exists(installDirectory))
                                installDirectories.Add(Path.GetFullPath(installDirectory));
                        }
                        catch
                        {
                            // Ignore an unreadable individual manifest and continue with other installed games.
                        }
                    }
                }
                catch
                {
                    // Ignore unavailable libraries.
                }
            }

            _steamInstallDirectories = installDirectories.ToArray();
            _nextSteamRefreshUtc = DateTime.UtcNow.AddMinutes(2);
            return _steamInstallDirectories;
        }
    }
}
