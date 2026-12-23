namespace PCMonitorLite.Telemetry;

/// <summary>
/// Classifies SQLite failures so the telemetry writer can avoid wasting retry time
/// on conditions that require external repair.
/// </summary>
public static class SqliteErrorClassifier
{
    public const int Busy = 5;
    public const int Locked = 6;
    public const int ReadOnly = 8;
    public const int IoError = 10;
    public const int Corrupt = 11;
    public const int Full = 13;
    public const int CannotOpen = 14;
    public const int Permission = 3;
    public const int TooBig = 18;
    public const int Constraint = 19;
    public const int Mismatch = 20;
    public const int Authorization = 23;
    public const int Range = 25;
    public const int NotDatabase = 26;
    public const int NoMemory = 7;

    public static bool IsBusyOrLocked(int errorCode, int extendedErrorCode)
    {
        int primaryCode = extendedErrorCode != 0
            ? extendedErrorCode & 0xFF
            : errorCode & 0xFF;
        return primaryCode is Busy or Locked;
    }

    public static SqliteFailureKind Classify(int errorCode, int extendedErrorCode)
    {
        // Extended SQLite result codes retain the primary result code in the low byte.
        int primaryCode = extendedErrorCode != 0
            ? extendedErrorCode & 0xFF
            : errorCode & 0xFF;

        return primaryCode switch
        {
            Busy or Locked or IoError => SqliteFailureKind.Transient,

            Permission or NoMemory or ReadOnly or Corrupt or Full or CannotOpen
                or TooBig or Constraint or Mismatch or Authorization or Range or NotDatabase
                => SqliteFailureKind.Permanent,

            _ => SqliteFailureKind.Unknown
        };
    }
}

public enum SqliteFailureKind
{
    Unknown,
    Transient,
    Permanent
}
