using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Launcher.Core.Launching;
using static Launcher.Infrastructure.Launching.LaunchingNativeMethods;

namespace Launcher.Infrastructure.Launching;

/// <summary>
/// Detects a live process whose image is the planned executable, including processes started
/// outside the launcher. Candidates are found by image name and confirmed by image path or, when
/// the paths differ in form, by file identity. Processes that cannot be queried, such as protected
/// processes, are not counted.
/// </summary>
public sealed unsafe class WindowsRunningProcessProbe : IRunningProcessProbe
{
    private const uint MaxImagePathLength = 32_768;

    public bool IsRunning(GameLaunchPlan plan)
    {
        var matches = OpenMatchingProcesses(plan, excludedProcessIds: null, firstOnly: true);
        foreach (var match in matches)
        {
            match.Handle.Dispose();
        }

        return matches.Count > 0;
    }

    /// <summary>
    /// The live processes whose image is the planned executable, opened with query-limited and
    /// synchronize rights only. The image path is read through the returned handle, so a reused
    /// process ID cannot stand in for the process that was checked; while a handle stays open, its
    /// process ID cannot be reused either. Processes in <paramref name="excludedProcessIds"/> are
    /// skipped. The caller owns the handles.
    /// </summary>
    internal static List<(int ProcessId, SafeProcessHandle Handle)> OpenMatchingProcesses(
        GameLaunchPlan plan,
        IReadOnlySet<int>? excludedProcessIds,
        bool firstOnly)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var name = Path.GetFileNameWithoutExtension(plan.ResolvedExecutablePath);
        var candidates = Process.GetProcessesByName(name);
        var matches = new List<(int, SafeProcessHandle)>();
        LaunchFileIdentity? planIdentity = null;
        var planIdentityRead = false;
        try
        {
            foreach (var candidate in candidates)
            {
                var opened = TryOpenLive(candidate);
                if (opened is not { } live)
                {
                    continue;
                }

                if (excludedProcessIds?.Contains(live.ProcessId) == true)
                {
                    live.Handle.Dispose();
                    continue;
                }

                if (IsImageOf(TryGetImagePath(live.Handle), plan, ref planIdentity, ref planIdentityRead))
                {
                    matches.Add(live);
                    if (firstOnly)
                    {
                        break;
                    }

                    continue;
                }

                live.Handle.Dispose();
            }

            return matches;
        }
        catch
        {
            foreach (var (_, handle) in matches)
            {
                handle.Dispose();
            }

            throw;
        }
        finally
        {
            foreach (var candidate in candidates)
            {
                candidate.Dispose();
            }
        }
    }

    /// <summary>
    /// The same path, or the same file identity when the paths differ in form. The identity is read
    /// only for a canonical local path on a fixed drive: a UNC, device or removable path that a
    /// process reports is never opened.
    /// </summary>
    private static bool IsImageOf(string? imagePath, GameLaunchPlan plan, ref LaunchFileIdentity? planIdentity, ref bool planIdentityRead)
    {
        if (imagePath is null)
        {
            return false;
        }

        if (string.Equals(imagePath, plan.ResolvedExecutablePath, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(imagePath, plan.ExecutablePath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IsLocalFixedPath(imagePath))
        {
            return false;
        }

        if (!planIdentityRead)
        {
            planIdentity = IsLocalFixedPath(plan.ResolvedExecutablePath) ? LaunchFileSystem.ReadIdentity(plan.ResolvedExecutablePath) : null;
            planIdentityRead = true;
        }

        return planIdentity is not null && LaunchFileSystem.ReadIdentity(imagePath) == planIdentity;
    }

    /// <summary>One comparison of an image path with the plan, as the watch and the duplicate check make it.</summary>
    internal static bool MatchesImage(string? imagePath, GameLaunchPlan plan)
    {
        LaunchFileIdentity? identity = null;
        var read = false;
        return IsImageOf(imagePath, plan, ref identity, ref read);
    }

    internal static bool IsLocalFixedPath(string path) =>
        LaunchPathRules.IsCanonicalLocalPath(path, LaunchPathRules.MaxExecutablePathLength, allowDriveRoot: false)
        && GetDriveType(path[..3]) == DriveFixed;

    /// <summary>True while the process of this handle has not ended.</summary>
    internal static bool IsAlive(SafeProcessHandle handle) => WaitForSingleObject(handle, 0) == WaitTimeout;

    private static (int ProcessId, SafeProcessHandle Handle)? TryOpenLive(Process candidate)
    {
        int processId;
        try
        {
            processId = candidate.Id;
        }
        catch (InvalidOperationException)
        {
            return null;
        }

        if (processId == Environment.ProcessId)
        {
            return null;
        }

        var handle = OpenProcess(ProcessQueryLimitedInformation | Synchronize, inheritHandle: false, (uint)processId);
        if (handle.IsInvalid || !IsAlive(handle))
        {
            handle.Dispose();
            return null;
        }

        return (processId, handle);
    }

    private static string? TryGetImagePath(SafeProcessHandle handle)
    {
        var size = 1024u;
        while (true)
        {
            var buffer = new char[size];
            var length = size;
            bool succeeded;
            fixed (char* pointer = buffer)
            {
                succeeded = QueryFullProcessImageName(handle, 0, pointer, &length);
            }

            if (succeeded)
            {
                return new string(buffer, 0, (int)length);
            }

            const int ErrorInsufficientBuffer = 122;
            if (Marshal.GetLastPInvokeError() != ErrorInsufficientBuffer || size >= MaxImagePathLength)
            {
                return null;
            }

            size = Math.Min(size * 2, MaxImagePathLength);
        }
    }
}
