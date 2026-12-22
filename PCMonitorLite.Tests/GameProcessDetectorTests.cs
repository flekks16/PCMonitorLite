using Xunit;
using PCMonitorLite;
using Xunit;

namespace PCMonitorLite.Tests;

public sealed class GameProcessDetectorTests
{
    [Theory]
    [InlineData(123, 123u, "cs2", true)]
    [InlineData(123, 123u, "RDR2", true)]
    [InlineData(123, 456u, "cs2", false)]
    [InlineData(123, 123u, "not-a-game", false)]
    [InlineData(0, 0u, "cs2", false)]
    [InlineData(123, 123u, "", false)]
    public void IsForegroundGame_RequiresKnownForegroundProcess(
        int processId,
        uint foregroundProcessId,
        string processName,
        bool expected)
    {
        Assert.Equal(
            expected,
            GameProcessDetector.IsForegroundGame(processId, foregroundProcessId, processName));
    }
}
