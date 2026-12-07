using Launcher.Core.Launching;
using Microsoft.Win32.SafeHandles;

namespace Launcher.Infrastructure.Launching;

/// <summary>
/// Finds the game's process after Steam has started it (ADR 0012) with the same match as the
/// duplicate check, and observes it through a handle that can only query and wait. Processes of the
/// game that already ran before Steam was asked are snapshotted with their handles kept open, so
/// their process IDs cannot be reused, and they are never taken for the new one. The exit code of a
/// process the launcher did not start is not read. Disposing releases the handles; no process is
/// ever affected.
/// </summary>
public sealed class WindowsGameProcessWatcher : IGameProcessWatcher
{
    public IDisposable SnapshotRunning(GameLaunchPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return new Snapshot(WindowsRunningProcessProbe.OpenMatchingProcesses(plan, excludedProcessIds: null, firstOnly: false));
    }

    public IGameProcess? TryAttach(GameLaunchPlan plan, IDisposable before)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (before is not Snapshot snapshot)
        {
            throw new ArgumentException("The snapshot must come from this watcher.", nameof(before));
        }

        var matches = WindowsRunningProcessProbe.OpenMatchingProcesses(plan, snapshot.ProcessIds, firstOnly: true);
        return matches.Count == 0 ? null : new WatchedProcess(matches[0].Handle);
    }

    private sealed class Snapshot : IDisposable
    {
        private readonly List<(int ProcessId, SafeProcessHandle Handle)> _held;

        public Snapshot(List<(int ProcessId, SafeProcessHandle Handle)> held)
        {
            _held = held;
            ProcessIds = held.Select(entry => entry.ProcessId).ToHashSet();
        }

        public IReadOnlySet<int> ProcessIds { get; }

        public void Dispose()
        {
            foreach (var (_, handle) in _held)
            {
                handle.Dispose();
            }
        }
    }

    private sealed class WatchedProcess(SafeProcessHandle handle) : IGameProcess
    {
        private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

        public bool HasExited => !WindowsRunningProcessProbe.IsAlive(handle);

        public async Task<int?> WaitForExitAsync(CancellationToken cancellationToken)
        {
            while (WindowsRunningProcessProbe.IsAlive(handle))
            {
                await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
            }

            return null;
        }

        public void Dispose() => handle.Dispose();
    }
}
