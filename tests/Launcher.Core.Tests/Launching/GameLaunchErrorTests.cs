using Launcher.Core.Launching;

namespace Launcher.Core.Tests.Launching;

public sealed class GameLaunchErrorTests
{
    [Theory]
    [InlineData(2, GameLaunchError.ExecutableNotFound)]
    [InlineData(3, GameLaunchError.ExecutableNotFound)]
    [InlineData(5, GameLaunchError.AccessDenied)]
    [InlineData(11, GameLaunchError.BadExecutableFormat)]
    [InlineData(32, GameLaunchError.ExecutableInUse)]
    [InlineData(33, GameLaunchError.ExecutableInUse)]
    [InlineData(191, GameLaunchError.BadExecutableFormat)]
    [InlineData(193, GameLaunchError.BadExecutableFormat)]
    [InlineData(216, GameLaunchError.BadExecutableFormat)]
    [InlineData(225, GameLaunchError.BlockedByPolicy)]
    [InlineData(226, GameLaunchError.BlockedByPolicy)]
    [InlineData(1260, GameLaunchError.BlockedByPolicy)]
    [InlineData(267, GameLaunchError.WorkingDirectoryNotFound)]
    [InlineData(740, GameLaunchError.ElevationRequired)]
    [InlineData(0, GameLaunchError.StartFailed)]
    [InlineData(87, GameLaunchError.StartFailed)]
    [InlineData(-1, GameLaunchError.StartFailed)]
    public void MapsWindowsProcessCreationErrors(int nativeErrorCode, GameLaunchError expected)
    {
        Assert.Equal(expected, GameLaunchErrors.FromNativeStartError(nativeErrorCode));
    }

    [Fact]
    public void ExceptionsCarryOnlyTheErrorCategory()
    {
        var exception = new GameLaunchException(GameLaunchError.ExecutableOutsideGameRoot);

        Assert.Equal(GameLaunchError.ExecutableOutsideGameRoot, exception.Error);
        Assert.Equal("The game launch was rejected: ExecutableOutsideGameRoot.", exception.Message);
        Assert.Throws<ArgumentOutOfRangeException>(() => new GameLaunchException(GameLaunchError.None));
    }

    [Fact]
    public void OnlyTheNoneResultCountsAsStarted()
    {
        Assert.True(GameLaunchResult.Success.Started);
        Assert.All(
            Enum.GetValues<GameLaunchError>().Where(error => error != GameLaunchError.None),
            error => Assert.False(new GameLaunchResult(error).Started));
    }

    [Fact]
    public void APlanCopiesItsArgumentsAndReleasesItsHoldOnce()
    {
        var hold = new CountingDisposable();
        var arguments = new List<string> { "-a" };
        var plan = new GameLaunchPlan(@"C:\Games\Game.exe", @"C:\Games\Game.exe", arguments, @"C:\Games", hold);
        arguments.Add("-b");

        plan.Dispose();
        plan.Dispose();

        Assert.Equal(["-a"], plan.Arguments);
        Assert.Equal(1, hold.Count);
    }

    private sealed class CountingDisposable : IDisposable
    {
        public int Count { get; private set; }

        public void Dispose() => Count++;
    }
}
