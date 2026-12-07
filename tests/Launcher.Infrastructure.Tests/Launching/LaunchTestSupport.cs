using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Launcher.Core;
using Launcher.Core.Launching;

namespace Launcher.Infrastructure.Tests.Launching;

internal sealed record ProbeResult(int ProcessId, string WorkingDirectory, string ProcessPath, IReadOnlyList<string> Arguments);

/// <summary>
/// A temporary game folder holding a renamed copy of the harmless test probe. The probe's
/// image name is unique per instance, so parallel tests never see each other's processes.
/// Disposal releases waiting probes and, as test cleanup only, ends any probe that is still
/// running before the folder is deleted. Only processes whose image lies in this instance's
/// temporary folder are touched, so a probe named like a real program (<c>pcsx2-qt.exe</c>, ADR
/// 0014) never affects that program.
/// </summary>
internal sealed class ProbeGame : IDisposable
{
    private const string ProbeName = "Launcher.TestProbe";
    private const string ReleaseFileName = "probe-release";
    private static readonly TimeSpan ResultTimeout = TimeSpan.FromSeconds(30);
    private readonly (IDisposable Owner, string Path) _directory = CreateScratchDirectory();
    private readonly List<string> _probeDirectories = [];

    public ProbeGame(string? executableName = null)
    {
        Root = Path.Combine(_directory.Path, "Game Root é ✓");
        ExecutableDirectory = Path.Combine(Root, "Bin Folder");
        ExecutableName = executableName ?? $"Probe Game ü {Guid.NewGuid().ToString("N")[..8]}.exe";
        ExecutablePath = CopyProbe(ExecutableDirectory, ExecutableName);
    }

    /// <summary>A folder outside the game root, inside the same temporary directory.</summary>
    public string Outside => Directory.CreateDirectory(Path.Combine(_directory.Path, "Outside")).FullName;

    public string Root { get; }

    public string ExecutableDirectory { get; }

    public string ExecutableName { get; }

    public string ExecutablePath { get; }

    public string ProcessName => Path.GetFileNameWithoutExtension(ExecutableName);

    public GameInstallation Installation(string gameId = "inscryption", bool isAvailable = true) =>
        new(gameId, Root, GameInstallationOrigin.Manual, isAvailable, ExecutablePath);

    /// <summary>Copies the probe into another folder under the same image name.</summary>
    public string CopyProbe(string directory, string executableName)
    {
        Directory.CreateDirectory(directory);
        foreach (var suffix in new[] { ".dll", ".runtimeconfig.json", ".deps.json" })
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, ProbeName + suffix), Path.Combine(directory, ProbeName + suffix));
        }

        var executable = Path.Combine(directory, executableName);
        File.Copy(Path.Combine(AppContext.BaseDirectory, ProbeName + ".exe"), executable);
        _probeDirectories.Add(directory);
        return executable;
    }

    /// <summary>Sets how every probe in <paramref name="directory"/> (default: the game's) behaves.</summary>
    public void Configure(int exitCode = 0, int delayMilliseconds = 0, bool waitForRelease = false, string? directory = null)
    {
        var control = new Dictionary<string, object?>
        {
            ["exitCode"] = exitCode,
            ["delayMs"] = delayMilliseconds,
            ["releaseFile"] = waitForRelease ? ReleaseFileName : null
        };
        File.WriteAllText(Path.Combine(directory ?? ExecutableDirectory, "probe-control.json"), JsonSerializer.Serialize(control));
    }

    public void Release()
    {
        foreach (var directory in _probeDirectories)
        {
            if (Directory.Exists(directory))
            {
                File.WriteAllText(Path.Combine(directory, ReleaseFileName), string.Empty);
            }
        }
    }

    public IReadOnlyList<ProbeResult> WaitForResults(int count, string? directory = null)
    {
        var results = Path.Combine(directory ?? ExecutableDirectory, "probe-results");
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var files = Directory.Exists(results) ? Directory.GetFiles(results, "*.json") : [];
            if (files.Length >= count)
            {
                return [.. files.Select(ReadResult)];
            }

            if (watch.Elapsed > ResultTimeout)
            {
                Assert.Fail($"Expected {count} probe result(s) but found {files.Length}.");
            }

            Thread.Sleep(25);
        }
    }

    public int CountResults(string? directory = null)
    {
        var results = Path.Combine(directory ?? ExecutableDirectory, "probe-results");
        return Directory.Exists(results) ? Directory.GetFiles(results, "*.json").Length : 0;
    }

    /// <summary>Process IDs of live probes with this game's image name.</summary>
    public IReadOnlyList<int> LiveProcessIds()
    {
        var processes = Process.GetProcessesByName(ProcessName);
        try
        {
            return [.. processes.Where(IsAlive).Select(process => process.Id)];
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    /// <summary>Starts the probe directly, as a user would outside the launcher.</summary>
    public Process StartExternally(string? executablePath = null)
    {
        var start = new ProcessStartInfo(executablePath ?? ExecutablePath) { UseShellExecute = false };
        return Process.Start(start) ?? throw new InvalidOperationException("The probe did not start.");
    }

    public void Dispose()
    {
        Release();
        var processes = Process.GetProcessesByName(ProcessName);
        foreach (var process in processes)
        {
            using (process)
            {
                if (!IsOwnProbe(process))
                {
                    continue;
                }

                if (!process.WaitForExit(TimeSpan.FromSeconds(10)))
                {
                    // Test cleanup only: a probe that ignores its release file must not outlive the test.
                    process.Kill();
                    process.WaitForExit(TimeSpan.FromSeconds(10));
                }
            }
        }

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                _directory.Owner.Dispose();
                return;
            }
            catch (Exception exception) when (attempt < 40 && exception is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100);
            }
        }
    }

    // The probe is copied and then run as the current user. On Windows the shared %TEMP% grants
    // other accounts (for example a sandbox group) inherited Modify rights, so an executable or the
    // DLL beside it could be swapped before it starts; the copy therefore goes into a private,
    // verified folder under %LOCALAPPDATA% instead.
    private static (IDisposable Owner, string Path) CreateScratchDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            var scratch = new PrivateScratchDirectory();
            return (scratch, scratch.Path);
        }

        var temporary = new TemporaryDirectory();
        return (temporary, temporary.Path);
    }

    /// <summary>True only for a process whose image is inside this instance's temporary folder.</summary>
    private bool IsOwnProbe(Process process)
    {
        try
        {
            var image = process.MainModule?.FileName;
            return image is not null &&
                image.StartsWith(_directory.Path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsAlive(Process process)
    {
        try
        {
            return !process.HasExited;
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static ProbeResult ReadResult(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = document.RootElement;
        return new ProbeResult(
            root.GetProperty("pid").GetInt32(),
            root.GetProperty("cwd").GetString()!,
            root.GetProperty("processPath").GetString()!,
            [.. root.GetProperty("args").EnumerateArray().Select(element => element.GetString()!)]);
    }
}

/// <summary>A clock whose timestamps move only when advanced.</summary>
internal sealed class SteppingTimeProvider : TimeProvider
{
    private long _timestamp;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Read(ref _timestamp);

    public void Advance(TimeSpan duration) => Interlocked.Add(ref _timestamp, duration.Ticks);
}

internal sealed class FakeInstallationService : IGameInstallationService
{
    private readonly ConcurrentDictionary<string, GameInstallation> _installations = new(StringComparer.Ordinal);

    public Exception? Failure { get; set; }

    public void Set(GameInstallation installation) => _installations[installation.GameId] = installation;

    public GameInstallationSnapshot GetSnapshot() =>
        Failure is null ? new GameInstallationSnapshot([.. _installations.Values], 0) : throw Failure;

    public GamePathOperationResult RegisterManualDirectory(string gameId, string directoryPath) => throw new NotSupportedException();

    public GamePathOperationResult RegisterManualExecutable(string gameId, string executablePath) => throw new NotSupportedException();

    public GamePathOperationResult RegisterManualDiscImage(string gameId, string discImagePath) => throw new NotSupportedException();

    public GamePathOperationResult RemoveManualRegistration(string gameId) => throw new NotSupportedException();
}

internal sealed class InMemoryLaunchProfileRepository : ILaunchProfileRepository
{
    private readonly ConcurrentDictionary<string, GameLaunchProfile> _profiles = new(StringComparer.Ordinal);

    public Exception? Failure { get; set; }

    public int Saves { get; private set; }

    public GameLaunchProfile? Get(string gameId) =>
        Failure is not null ? throw Failure : _profiles.GetValueOrDefault(gameId);

    /// <summary>Stores any profile, valid or not, as a tampered database could.</summary>
    public void Put(string gameId, GameLaunchProfile profile) => _profiles[gameId] = profile;

    public void Save(GameLaunchProfile profile)
    {
        if (Failure is not null)
        {
            throw Failure;
        }

        Saves++;
        _profiles[profile.GameId] = profile;
    }

    public void Remove(string gameId)
    {
        if (Failure is not null)
        {
            throw Failure;
        }

        _profiles.TryRemove(gameId, out _);
    }
}

internal sealed class FakeLaunchPlanner : IGameLaunchPlanner
{
    private int _plans;

    public int Plans => Volatile.Read(ref _plans);

    public GameLaunchError Rejection { get; set; }

    public Action? OnPlan { get; set; }

    public List<GameLaunchPlan> Created { get; } = [];

    /// <summary>When set, each plan's start-time hold throws when it is released (after the start, q69).</summary>
    public bool FailHoldRelease { get; set; }

    public List<FailingHold> Holds { get; } = [];

    public GameLaunchPlan Plan(GameInstallation installation, GameLaunchProfile profile)
    {
        Interlocked.Increment(ref _plans);
        OnPlan?.Invoke();
        if (Rejection != GameLaunchError.None)
        {
            throw new GameLaunchException(Rejection);
        }

        var executable = installation.ExecutablePath!;
        var hold = new FailingHold { Fail = FailHoldRelease };
        lock (Holds)
        {
            Holds.Add(hold);
        }

        var plan = new GameLaunchPlan(
            executable,
            executable,
            profile.Arguments,
            profile.WorkingDirectory ?? Path.GetDirectoryName(executable)!,
            hold);
        lock (Created)
        {
            Created.Add(plan);
        }

        return plan;
    }
}

internal sealed class FakeProcessLauncher : IGameProcessLauncher
{
    private readonly ConcurrentQueue<FakeGameProcess> _started = new();

    public Exception? Failure { get; set; }

    public Action<GameLaunchPlan>? OnStart { get; set; }

    /// <summary>When set, each new process reports that it has already exited.</summary>
    public bool StartExited { get; set; }

    public IReadOnlyList<FakeGameProcess> Started => [.. _started];

    public IGameProcess Start(GameLaunchPlan plan)
    {
        OnStart?.Invoke(plan);
        if (Failure is not null)
        {
            throw Failure;
        }

        var process = new FakeGameProcess(plan.Arguments);
        if (StartExited)
        {
            process.Exit(0);
        }

        _started.Enqueue(process);
        return process;
    }
}

internal sealed class FakeGameProcess(IReadOnlyList<string> arguments) : IGameProcess
{
    private readonly TaskCompletionSource<int?> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;

    public IReadOnlyList<string> Arguments { get; } = arguments;

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public bool HasExited => _exit.Task.IsCompleted;

    public void Exit(int? exitCode) => _exit.TrySetResult(exitCode);

    public void FailObservation(Exception exception) => _exit.TrySetException(exception);

    public Task<int?> WaitForExitAsync(CancellationToken cancellationToken) => _exit.Task.WaitAsync(cancellationToken);

    public void Dispose() => Interlocked.Exchange(ref _disposed, 1);
}

internal sealed class FakeRunningProcessProbe : IRunningProcessProbe
{
    private int _checks;

    public bool Running { get; set; }

    public int Checks => Volatile.Read(ref _checks);

    public bool IsRunning(GameLaunchPlan plan)
    {
        Interlocked.Increment(ref _checks);
        return Running;
    }
}

/// <summary>A Steam client planner that records what it was asked and plans a fixed <c>steam.exe</c>.</summary>
internal sealed class FakeSteamClientPlanner : ISteamClientPlanner
{
    public const string SteamExecutable = @"C:\Program Files (x86)\Steam\steam.exe";

    public List<(string AppId, IReadOnlyList<string> Arguments)> Calls { get; } = [];

    /// <summary>When set, planning fails with this error, as when no valid client is found.</summary>
    public GameLaunchError Rejection { get; set; }

    /// <summary>When set, the client plan's hold throws when it is released (after the start, q69).</summary>
    public bool FailHoldRelease { get; set; }

    public List<FailingHold> Holds { get; } = [];

    public GameLaunchPlan Plan(string appId, IReadOnlyList<string> arguments)
    {
        lock (Calls)
        {
            Calls.Add((appId, [.. arguments]));
        }

        if (Rejection != GameLaunchError.None)
        {
            throw new GameLaunchException(Rejection);
        }

        var hold = new FailingHold { Fail = FailHoldRelease };
        lock (Holds)
        {
            Holds.Add(hold);
        }

        return new GameLaunchPlan(SteamExecutable, SteamExecutable, ["-applaunch", appId, .. arguments], Path.GetDirectoryName(SteamExecutable)!, hold);
    }
}

/// <summary>A plan's hold that records its release and, when <see cref="Fail"/> is set, then throws.</summary>
internal sealed class FailingHold : IDisposable
{
    private int _released;

    public bool IsReleased => Volatile.Read(ref _released) != 0;

    public bool Fail { get; init; }

    public void Dispose()
    {
        Interlocked.Exchange(ref _released, 1);
        if (Fail)
        {
            throw new IOException("The test hold failed to release.");
        }
    }
}

/// <summary>
/// The game's processes as the test makes them appear; a snapshot taken before the Steam launch
/// excludes the ones that ran then. Records every look.
/// </summary>
internal sealed class FakeProcessWatcher : IGameProcessWatcher
{
    private readonly List<FakeGameProcess> _running = [];
    private int _looks;

    public int Looks => Volatile.Read(ref _looks);

    public int Snapshots { get; private set; }

    public bool SnapshotDisposed { get; private set; }

    /// <summary>The processes of the last snapshot; each one's handle is released with the snapshot.</summary>
    public IReadOnlyList<FakeGameProcess> LastSnapshotProcesses { get; private set; } = [];

    public List<GameLaunchPlan> Plans { get; } = [];

    public Exception? Failure { get; set; }

    public FakeGameProcess Appear()
    {
        var process = new FakeGameProcess([]);
        lock (_running)
        {
            _running.Add(process);
        }

        return process;
    }

    public IDisposable SnapshotRunning(GameLaunchPlan plan)
    {
        Snapshots++;
        lock (_running)
        {
            var snapshot = new Snapshot(this, [.. _running]);
            LastSnapshotProcesses = snapshot.Processes;
            return snapshot;
        }
    }

    public IGameProcess? TryAttach(GameLaunchPlan plan, IDisposable before)
    {
        Interlocked.Increment(ref _looks);
        lock (Plans)
        {
            Plans.Add(plan);
        }

        if (Failure is not null)
        {
            throw Failure;
        }

        var excluded = ((Snapshot)before).Processes;
        lock (_running)
        {
            return _running.FirstOrDefault(process => !excluded.Contains(process) && !process.HasExited);
        }
    }

    private sealed class Snapshot(FakeProcessWatcher owner, List<FakeGameProcess> processes) : IDisposable
    {
        public List<FakeGameProcess> Processes { get; } = processes;

        public void Dispose() => owner.SnapshotDisposed = true;
    }
}

internal sealed class FakeElevation : IProcessElevation
{
    public bool Elevated { get; set; }

    public Exception? Failure { get; set; }

    public bool IsElevated() => Failure is not null ? throw Failure : Elevated;
}

/// <summary>Records status changes in order and waits for a given state.</summary>
internal sealed class StatusRecorder
{
    private readonly Lock _sync = new();
    private readonly List<GameRunStatus> _statuses = [];

    public StatusRecorder(IGameLaunchService service, string gameId)
    {
        service.StatusChanged += (_, change) =>
        {
            if (change.GameId == gameId)
            {
                lock (_sync)
                {
                    _statuses.Add(change.Status);
                }
            }
        };
    }

    public IReadOnlyList<GameRunStatus> Statuses
    {
        get
        {
            lock (_sync)
            {
                return [.. _statuses];
            }
        }
    }

    public IReadOnlyList<GameRunState> States => [.. Statuses.Select(status => status.State)];

    /// <summary>Waits for a matching status among those recorded after the first <paramref name="skip"/>.</summary>
    public GameRunStatus WaitFor(Func<GameRunStatus, bool> predicate, int skip = 0)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(30))
        {
            var match = Statuses.Skip(skip).LastOrDefault(predicate);
            if (match is not null)
            {
                return match;
            }

            Thread.Sleep(10);
        }

        Assert.Fail("The expected launch status was not reported.");
        return null!;
    }
}
