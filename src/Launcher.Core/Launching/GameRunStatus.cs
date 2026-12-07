namespace Launcher.Core.Launching;

public enum GameRunState
{
    Stopped,
    Starting,
    Running,
    Exited,
    Failed,

    /// <summary>
    /// Steam was asked to start the game, and the game's process was not seen in time (ADR 0012).
    /// If the game runs, Steam started it and the launcher does not track it.
    /// </summary>
    HandedOff
}

/// <summary>
/// The observed state of game processes started by this launcher. Instances started elsewhere
/// are not tracked. Transitions return new values; invalid transitions throw.
/// </summary>
public sealed record GameRunStatus
{
    private GameRunStatus(GameRunState state, int runningInstances, int? exitCode, GameLaunchError error, bool exitedQuickly)
    {
        State = state;
        RunningInstances = runningInstances;
        ExitCode = exitCode;
        Error = error;
        ExitedQuickly = exitedQuickly;
    }

    /// <summary>An exit sooner than this suggests the game handed off to another process, such as Steam.</summary>
    public static TimeSpan QuickExitThreshold { get; } = TimeSpan.FromSeconds(10);

    public static GameRunStatus Stopped { get; } = new(GameRunState.Stopped, 0, null, GameLaunchError.None, false);

    public GameRunState State { get; }

    public int RunningInstances { get; }

    /// <summary>Set only in <see cref="GameRunState.Exited"/>, and null there when the code could not be read.</summary>
    public int? ExitCode { get; }

    /// <summary>
    /// The last launch error. Set in <see cref="GameRunState.Failed"/>, and in
    /// <see cref="GameRunState.Running"/> when another launch attempt failed.
    /// </summary>
    public GameLaunchError Error { get; }

    public bool ExitedQuickly { get; }

    public GameRunStatus BeginLaunch() => RunningInstances > 0
        ? new GameRunStatus(GameRunState.Running, RunningInstances, null, GameLaunchError.None, false)
        : new GameRunStatus(GameRunState.Starting, 0, null, GameLaunchError.None, false);

    public GameRunStatus ProcessStarted() =>
        new(GameRunState.Running, checked(RunningInstances + 1), null, GameLaunchError.None, false);

    public GameRunStatus ProcessExited(int? exitCode, bool exitedQuickly) => RunningInstances switch
    {
        <= 0 => throw new InvalidOperationException("No tracked game process is running."),
        1 => new GameRunStatus(GameRunState.Exited, 0, exitCode, GameLaunchError.None, exitedQuickly),
        _ => new GameRunStatus(GameRunState.Running, RunningInstances - 1, null, Error, false)
    };

    /// <summary>A launch through Steam whose game process was not seen: nothing is tracked.</summary>
    public GameRunStatus LaunchHandedOff() => RunningInstances > 0
        ? new GameRunStatus(GameRunState.Running, RunningInstances, null, GameLaunchError.None, false)
        : new GameRunStatus(GameRunState.HandedOff, 0, null, GameLaunchError.None, false);

    public GameRunStatus LaunchFailed(GameLaunchError error)
    {
        if (error == GameLaunchError.None)
        {
            throw new ArgumentOutOfRangeException(nameof(error));
        }

        return RunningInstances > 0
            ? new GameRunStatus(GameRunState.Running, RunningInstances, null, error, false)
            : new GameRunStatus(GameRunState.Failed, 0, null, error, false);
    }

    /// <summary>
    /// Ends a launch that started no process without reporting a failure. A pending
    /// <see cref="GameRunState.Starting"/> reverts to the idle status recorded before the launch;
    /// anything observed since, including exits, is kept.
    /// </summary>
    public GameRunStatus LaunchAbandoned(GameRunStatus statusBeforeLaunch)
    {
        ArgumentNullException.ThrowIfNull(statusBeforeLaunch);
        if (State != GameRunState.Starting)
        {
            return this;
        }

        if (statusBeforeLaunch.RunningInstances != 0 || statusBeforeLaunch.State == GameRunState.Starting)
        {
            throw new ArgumentException("A pending launch can only revert to an idle status.", nameof(statusBeforeLaunch));
        }

        return statusBeforeLaunch;
    }
}

public sealed class GameRunStatusChangedEventArgs(string gameId, GameRunStatus status) : EventArgs
{
    public string GameId { get; } = gameId;

    public GameRunStatus Status { get; } = status;
}
