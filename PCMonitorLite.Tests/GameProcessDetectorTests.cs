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
        int processId, uint foregroundProcessId, string processName, bool expected)
    {
        Assert.Equal(expected,
            GameProcessDetector.IsForegroundGame(processId, foregroundProcessId, processName));
    }

    [Fact]
    public void IsForegroundGame_RecognizesSteamGameByInstalledDirectory()
    {
        string root = Path.Combine(Path.GetTempPath(), "flekks-game-detector-tests");
        string gameDirectory = Path.Combine(root, "steamapps", "common", "Example Game");
        string executable = Path.Combine(gameDirectory, "Game.exe");

        Assert.True(GameProcessDetector.IsPathWithinDirectory(executable, gameDirectory));
        Assert.False(GameProcessDetector.IsPathWithinDirectory(
            Path.Combine(root, "steamapps", "common", "Another Game", "Game.exe"), gameDirectory));
    }

    [Theory]
    [InlineData("EADesktop")]
    [InlineData("FortniteLauncher")]
    [InlineData("Game")]
    [InlineData("LeagueClient")]
    public void IsForegroundGame_DoesNotTreatLauncherOrGenericProcessAsGame(string processName)
    {
        Assert.False(GameProcessDetector.IsForegroundGame(123, 123, processName));
    }

    [Fact]
    public void IsForegroundGame_DoesNotTreatNonForegroundProcessAsGameEvenWithPath()
    {
        Assert.False(GameProcessDetector.IsForegroundGame(
            123, 456, "unknown", @"C:\Steam\steamapps\common\Example\Game.exe"));
    }
}
