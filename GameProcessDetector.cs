namespace PCMonitorLite;

/// <summary>
/// Identifies the small, explicit allowlist of games supported by automatic overlay detection.
/// A recognized process is considered active only while its main window owns the foreground.
/// </summary>
public static class GameProcessDetector
{
    private static readonly HashSet<string> KnownProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "cs2",
        "rdr2",
        "GTA5",
        "Cyberpunk2077",
        "witcher3",
        "VALORANT-Win64-Shipping",
        "FortniteClient-Win64-Shipping"
    };

    public static bool IsForegroundGame(int processId, uint foregroundProcessId, string? processName)
    {
        return processId > 0
            && (uint)processId == foregroundProcessId
            && !string.IsNullOrWhiteSpace(processName)
            && KnownProcessNames.Contains(processName);
    }
}
