using Launcher.Core.Launching;

namespace Launcher.Core.Tests.Launching;

public sealed class GameRunStatusTests
{
    [Fact]
    public void ALaunchFromIdleStartsThenRunsThenExitsWithItsCode()
    {
        var starting = GameRunStatus.Stopped.BeginLaunch();
        Assert.Equal(GameRunState.Starting, starting.State);
        Assert.Equal(0, starting.RunningInstances);

        var running = starting.ProcessStarted();
        Assert.Equal(GameRunState.Running, running.State);
        Assert.Equal(1, running.RunningInstances);
        Assert.Null(running.ExitCode);

        var exited = running.ProcessExited(-3, exitedQuickly: true);
        Assert.Equal(GameRunState.Exited, exited.State);
        Assert.Equal(0, exited.RunningInstances);
        Assert.Equal(-3, exited.ExitCode);
        Assert.True(exited.ExitedQuickly);
        Assert.Equal(GameLaunchError.None, exited.Error);
    }

    [Fact]
    public void MultipleInstancesStayRunningUntilTheLastOneExits()
    {
        var two = GameRunStatus.Stopped.BeginLaunch().ProcessStarted().BeginLaunch().ProcessStarted();
        Assert.Equal(GameRunState.Running, two.State);
        Assert.Equal(2, two.RunningInstances);

        var one = two.ProcessExited(0, exitedQuickly: false);
        Assert.Equal(GameRunState.Running, one.State);
        Assert.Equal(1, one.RunningInstances);
        Assert.Null(one.ExitCode);

        var none = one.ProcessExited(7, exitedQuickly: false);
        Assert.Equal(GameRunState.Exited, none.State);
        Assert.Equal(7, none.ExitCode);
        Assert.False(none.ExitedQuickly);
    }

    [Fact]
    public void AnUnreadableExitCodeIsReportedAsUnknown()
    {
        var exited = GameRunStatus.Stopped.BeginLaunch().ProcessStarted().ProcessExited(null, exitedQuickly: false);

        Assert.Equal(GameRunState.Exited, exited.State);
        Assert.Null(exited.ExitCode);
    }

    [Fact]
    public void ALaunchWhileRunningDoesNotReportStarting()
    {
        var running = GameRunStatus.Stopped.BeginLaunch().ProcessStarted();

        var relaunching = running.BeginLaunch();

        Assert.Equal(GameRunState.Running, relaunching.State);
        Assert.Equal(1, relaunching.RunningInstances);
    }

    [Fact]
    public void AFailureWithoutARunningInstanceIsFailed()
    {
        var failed = GameRunStatus.Stopped.BeginLaunch().LaunchFailed(GameLaunchError.ExecutableNotFound);

        Assert.Equal(GameRunState.Failed, failed.State);
        Assert.Equal(GameLaunchError.ExecutableNotFound, failed.Error);
        Assert.Equal(0, failed.RunningInstances);

        var retry = failed.BeginLaunch();
        Assert.Equal(GameRunState.Starting, retry.State);
        Assert.Equal(GameLaunchError.None, retry.Error);
    }

    [Fact]
    public void AFailureWhileAnotherInstanceRunsKeepsRunningAndRecordsTheError()
    {
        var running = GameRunStatus.Stopped.BeginLaunch().ProcessStarted();

        var failedSecond = running.BeginLaunch().LaunchFailed(GameLaunchError.AccessDenied);

        Assert.Equal(GameRunState.Running, failedSecond.State);
        Assert.Equal(1, failedSecond.RunningInstances);
        Assert.Equal(GameLaunchError.AccessDenied, failedSecond.Error);

        var exited = failedSecond.ProcessExited(0, exitedQuickly: false);
        Assert.Equal(GameRunState.Exited, exited.State);
        Assert.Equal(GameLaunchError.None, exited.Error);
    }

    [Fact]
    public void AnAbandonedLaunchRevertsToTheIdleStatusBeforeIt()
    {
        var previous = GameRunStatus.Stopped.BeginLaunch().ProcessStarted().ProcessExited(4, exitedQuickly: false);

        var abandoned = previous.BeginLaunch().LaunchAbandoned(previous);

        Assert.Same(previous, abandoned);
    }

    [Fact]
    public void AnAbandonedLaunchKeepsExitsObservedDuringIt()
    {
        var previous = GameRunStatus.Stopped.BeginLaunch().ProcessStarted();
        var duringLaunch = previous.BeginLaunch();
        var exitedMeanwhile = duringLaunch.ProcessExited(0, exitedQuickly: false);

        var abandoned = exitedMeanwhile.LaunchAbandoned(previous);

        Assert.Equal(GameRunState.Exited, abandoned.State);
        Assert.Equal(0, abandoned.RunningInstances);
    }

    [Fact]
    public void RejectsInvalidTransitions()
    {
        Assert.Throws<InvalidOperationException>(() => GameRunStatus.Stopped.ProcessExited(0, exitedQuickly: false));
        Assert.Throws<InvalidOperationException>(() => GameRunStatus.Stopped.BeginLaunch().ProcessExited(0, exitedQuickly: false));
        Assert.Throws<ArgumentOutOfRangeException>(() => GameRunStatus.Stopped.LaunchFailed(GameLaunchError.None));

        var running = GameRunStatus.Stopped.BeginLaunch().ProcessStarted();
        Assert.Throws<ArgumentException>(() => GameRunStatus.Stopped.BeginLaunch().LaunchAbandoned(running));
        Assert.Throws<ArgumentException>(() => GameRunStatus.Stopped.BeginLaunch().LaunchAbandoned(GameRunStatus.Stopped.BeginLaunch()));
    }

    [Fact]
    public void QuickExitThresholdIsPositive()
    {
        Assert.True(GameRunStatus.QuickExitThreshold > TimeSpan.Zero);
    }
}
