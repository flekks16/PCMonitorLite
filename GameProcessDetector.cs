using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace PCMonitorLite;

/// <summary>
/// Detects the foreground game without treating arbitrary fullscreen applications as games.
/// Supports known game processes and installed-game locations exposed by major PC launchers.
/// </summary>
public static class GameProcessDetector
{
    private static readonly HashSet<string> KnownProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        // Steam / standalone titles
        "cs2", "rdr2", "GTA5", "Cyberpunk2077", "witcher3",
        // Riot
        "VALORANT-Win64-Shipping", "League of Legends",
        "League of Runeterra",
        // Epic
        "FortniteClient-Win64-Shipping",
        // Battle.net
        "Wow", "WowClassic", "Overwatch", "Diablo IV",
        "Hearthstone", "StarCraft",
        // EA
        "FIFA", "FC24", "FC25", "FC26",
        // Ubisoft
        "RainbowSix", "RainbowSix_Vulkan", "FarCry6", "ACValhalla",
        // Xbox / Microsoft Store
        "Minecraft.Windows"
    };

    private static readonly string[] LauncherApplicationNames =
    {
        "Steam", "Epic Games Launcher", "EA app", "EA Desktop",
        "Ubisoft Connect", "Uplay", "GOG GALAXY", "Battle.net",
        "Rockstar Games Launcher", "Amazon Games", "Riot Client",
        "itch", "Xbox"
    };

    // Process names differ from the display names used in launcher registry metadata.
    // Reject launcher executables before testing their path against installed-game roots.
    private static readonly HashSet<string> LauncherProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Steam", "steamwebhelper",
        "EpicGamesLauncher", "EpicWebHelper",
        "EADesktop", "EALauncher", "EABackgroundService",
        "UbisoftConnect", "upc", "Uplay",
        "GalaxyClient", "Battle.net", "Agent",
        "RockstarService", "AmazonGames",
        "RiotClientServices", "RiotClientUx",
        "itch", "XboxApp", "FortniteLauncher", "LeagueClient"
    };

    private static readonly object CacheLock = new();
    private static string[] _installedGameDirectories = Array.Empty<string>();
    private static DateTime _nextRefreshUtc = DateTime.MinValue;

    public static bool IsForegroundGame(int processId, uint foregroundProcessId, string? processName)
        => IsForegroundGame(processId, foregroundProcessId, processName, null);

    public static bool IsForegroundGame(
        int processId, uint foregroundProcessId, string? processName, string? executablePath)
    {
        if (processId <= 0 || (uint)processId != foregroundProcessId)
            return false;

        if (IsLauncherProcessName(processName))
            return false;

        if (!string.IsNullOrWhiteSpace(processName) && KnownProcessNames.Contains(processName))
            return true;

        if (string.IsNullOrWhiteSpace(executablePath))
            return false;

        foreach (string directory in GetInstalledGameDirectories())
        {
            if (IsPathWithinDirectory(executablePath, directory))
                return true;
        }

        return false;
    }

    public static bool IsLauncherProcessName(string? processName)
        => !string.IsNullOrWhiteSpace(processName) && LauncherProcessNames.Contains(processName);

    public static bool IsPathWithinDirectory(string path, string directory)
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

    private static string[] GetInstalledGameDirectories()
    {
        lock (CacheLock)
        {
            if (DateTime.UtcNow < _nextRefreshUtc)
                return _installedGameDirectories;

            var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            DiscoverSteam(directories);
            DiscoverEpic(directories);
            DiscoverRegistryGames(directories);
            DiscoverKnownLauncherRoots(directories);

            _installedGameDirectories = directories.ToArray();
            _nextRefreshUtc = DateTime.UtcNow.AddMinutes(2);
            return _installedGameDirectories;
        }
    }

    private static bool AddDirectory(HashSet<string> directories, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        try
        {
            string fullPath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim().Trim('"')));
            if (!Directory.Exists(fullPath))
                return false;

            directories.Add(Path.TrimEndingDirectorySeparator(fullPath));
            return true;
        }
        catch
        {
            // Invalid or inaccessible launcher metadata must not break game detection.
            return false;
        }
    }

    // Steam libraries: registry install path plus all library roots from libraryfolders.vdf.
    private static void DiscoverSteam(HashSet<string> directories)
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            AddRoot(roots, key?.GetValue("SteamPath") as string);
            AddRoot(roots, key?.GetValue("InstallPath") as string);
        }
        catch { }

        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrWhiteSpace(programFiles))
            AddRoot(roots, Path.Combine(programFiles, "Steam"));

        foreach (string root in roots.ToArray())
        {
            string libraryFile = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            try
            {
                if (!File.Exists(libraryFile))
                    continue;

                string contents = File.ReadAllText(libraryFile);
                foreach (Match match in Regex.Matches(
                    contents, @"""path""\s+""([^""]+)""", RegexOptions.IgnoreCase))
                    AddRoot(roots, match.Groups[1].Value.Replace(@"\\", @"\"));
            }
            catch { }
        }

        foreach (string root in roots)
        {
            string steamApps = Path.Combine(root, "steamapps");
            try
            {
                if (!Directory.Exists(steamApps))
                    continue;

                foreach (string manifest in Directory.EnumerateFiles(
                    steamApps, "appmanifest_*.acf", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        string contents = File.ReadAllText(manifest);
                        Match match = Regex.Match(
                            contents, @"""installdir""\s+""([^""]+)""", RegexOptions.IgnoreCase);
                        if (match.Success)
                            AddDirectory(directories, Path.Combine(steamApps, "common", match.Groups[1].Value));
                    }
                    catch { }
                }
            }
            catch { }
        }
    }

    // Epic Games Launcher stores one JSON .item manifest per installed title.
    private static void DiscoverEpic(HashSet<string> directories)
    {
        string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (string.IsNullOrWhiteSpace(common))
            return;

        string manifests = Path.Combine(common, "Epic", "EpicGamesLauncher", "Data", "Manifests");
        try
        {
            if (!Directory.Exists(manifests))
                return;

            foreach (string file in Directory.EnumerateFiles(manifests, "*.item", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    using JsonDocument document = JsonDocument.Parse(File.ReadAllText(file));
                    if (document.RootElement.TryGetProperty("InstallLocation", out JsonElement location)
                        && location.ValueKind == JsonValueKind.String)
                        AddDirectory(directories, location.GetString());
                }
                catch { }
            }
        }
        catch { }
    }

    // GOG, EA, Ubisoft and Blizzard expose installed-game paths through uninstall/game registry entries.
    private static void DiscoverRegistryGames(HashSet<string> directories)
    {
        string[] subKeys =
        {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
            @"SOFTWARE\GOG.com\Games",
            @"SOFTWARE\WOW6432Node\GOG.com\Games",
            @"SOFTWARE\Electronic Arts",
            @"SOFTWARE\WOW6432Node\Electronic Arts",
            @"SOFTWARE\Ubisoft",
            @"SOFTWARE\WOW6432Node\Ubisoft",
            @"SOFTWARE\Blizzard Entertainment",
            @"SOFTWARE\WOW6432Node\Blizzard Entertainment"
        };

        RegistryKey[] hives = { Registry.LocalMachine, Registry.CurrentUser };
        foreach (RegistryKey hive in hives)
        {
            foreach (string subKeyPath in subKeys)
            {
                try
                {
                    using RegistryKey? root = hive.OpenSubKey(subKeyPath);
                    if (root is null)
                        continue;

                    foreach (string childName in root.GetSubKeyNames())
                    {
                        try
                        {
                            using RegistryKey? child = root.OpenSubKey(childName);
                            if (child is null)
                                continue;

                            string? publisher = child.GetValue("Publisher") as string;
                            string? displayName = child.GetValue("DisplayName") as string;
                            string? installLocation = child.GetValue("InstallLocation") as string;
                            string? gameInstall = child.GetValue("Install Dir") as string
                                ?? child.GetValue("InstallDir") as string
                                ?? child.GetValue("InstallPath") as string;

                            if (IsSupportedPublisher(publisher, displayName, subKeyPath)
                                && !IsLauncherApplication(displayName))
                            {
                                if (!AddDirectory(directories, installLocation))
                                    AddDirectory(directories, gameInstall);
                            }
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }
    }

    private static bool IsLauncherApplication(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName))
            return false;

        foreach (string launcherName in LauncherApplicationNames)
        {
            if (displayName.Contains(launcherName, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool IsSupportedPublisher(string? publisher, string? displayName, string registryPath)
    {
        string value = (publisher ?? string.Empty) + " " + (displayName ?? string.Empty) + " " + registryPath;
        return value.Contains("GOG", StringComparison.OrdinalIgnoreCase)
            || value.Contains("Electronic Arts", StringComparison.OrdinalIgnoreCase)
            || value.Contains("Ubisoft", StringComparison.OrdinalIgnoreCase)
            || value.Contains("Blizzard", StringComparison.OrdinalIgnoreCase)
            || value.Contains("Battle.net", StringComparison.OrdinalIgnoreCase)
            || value.Contains("Rockstar", StringComparison.OrdinalIgnoreCase)
            || value.Contains("Amazon Games", StringComparison.OrdinalIgnoreCase);
    }

    // Common install roots catch games whose launcher does not publish a per-game manifest.
    // These are only accepted when the foreground executable is actually inside the root.
    private static void DiscoverKnownLauncherRoots(HashSet<string> directories)
    {
        string[] roots =
        {
            @"C:\Program Files\Epic Games",
            @"C:\Program Files (x86)\Origin Games",
            @"C:\Program Files\EA Games",
            @"C:\Program Files (x86)\Ubisoft\Ubisoft Game Launcher\games",
            @"C:\Program Files\Ubisoft\Ubisoft Game Launcher\games",
            @"C:\Program Files (x86)\World of Warcraft",
            @"C:\Program Files\World of Warcraft",
            @"C:\Program Files (x86)\Overwatch",
            @"C:\Program Files\Diablo IV",
            @"C:\Program Files (x86)\Diablo IV",
            @"C:\GOG Games",
            @"C:\Program Files\GOG Galaxy\Games",
            @"C:\Program Files (x86)\GOG Galaxy\Games",
            @"C:\XboxGames",
            @"D:\XboxGames"
        };

        foreach (string root in roots)
            AddDirectory(directories, root);

        // Xbox app allows selecting any drive for its XboxGames folder.
        try
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                if (drive.IsReady)
                    AddDirectory(directories, Path.Combine(drive.RootDirectory.FullName, "XboxGames"));
            }
        }
        catch { }

        try
        {
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            AddDirectory(directories, Path.Combine(userProfile, "GOG Games"));
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            AddDirectory(directories, Path.Combine(appData, "itch", "apps"));
        }
        catch { }
    }

    private static void AddRoot(HashSet<string> roots, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            string fullPath = Path.GetFullPath(path);
            if (Directory.Exists(fullPath))
                roots.Add(Path.TrimEndingDirectorySeparator(fullPath));
        }
        catch { }
    }
}
