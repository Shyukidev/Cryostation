using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Launcher.Installers.Tests;

/// <summary>
/// Names the processes that hold an open handle to test files (FileProcessIdsUsingFileInformation,
/// no administrator rights needed). Crash tests intermittently hit sharing violations right after
/// the crash host was terminated; the holder was never captured. Any process other than the test
/// process that still holds a file (a crash host that has not fully gone, an on-access scanner, an
/// indexer) is waited for after termination and named when a test-side file operation or a
/// recovery fails. Nothing in the installer is retried or loosened.
/// </summary>
internal static class FileHolders
{
    private const uint FileReadAttributes = 0x0080;
    private const uint FileShareAll = 0x1 | 0x2 | 0x4;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const int FileProcessIdsUsingFileInformation = 47;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(25);

    /// <summary>Every file or directory under the roots that another process has open, with its holders.</summary>
    public static IReadOnlyList<string> HeldByOtherProcesses(IEnumerable<string> roots)
    {
        var held = new List<string>();
        foreach (var root in roots)
        {
            foreach (var path in Entries(root))
            {
                var others = ProcessIds(path).Where(processId => processId != Environment.ProcessId).ToList();
                if (others.Count > 0)
                {
                    held.Add($"{path} held by {string.Join(", ", others.Select(Describe))}");
                }
            }
        }

        return held;
    }

    /// <summary>
    /// Runs a test-side file operation and, when it fails with an I/O error, rethrows it with the
    /// processes that hold the file at that moment. It does not retry.
    /// </summary>
    public static T Explain<T>(Func<T> operation, string path)
    {
        try
        {
            return operation();
        }
        catch (IOException exception)
        {
            throw new IOException($"{exception.Message} {Describe(path)}", exception);
        }
    }

    /// <inheritdoc cref="Explain{T}(Func{T}, string)"/>
    public static void Explain(Action operation, string path) =>
        Explain<object?>(() =>
        {
            operation();
            return null;
        }, path);

    /// <summary>Names the other processes holding entries under the roots, or says that none does.</summary>
    public static string DescribeTree(IEnumerable<string> roots)
    {
        var held = HeldByOtherProcesses(roots);
        return held.Count == 0
            ? "No other process held the test files when the failure was diagnosed."
            : "Held by other processes: " + string.Join("; ", held);
    }

    private static string Describe(string path)
    {
        var others = ProcessIds(path).Where(processId => processId != Environment.ProcessId).ToList();
        return others.Count == 0
            ? $"No other process held '{path}' when the failure was diagnosed."
            : $"'{path}' was held by {string.Join(", ", others.Select(Describe))}.";
    }

    /// <summary>
    /// Waits until no other process holds an entry under the roots, and fails with the names of
    /// the holders when they are still present at the deadline.
    /// </summary>
    public static async Task WaitUntilReleasedAsync(IReadOnlyCollection<string> roots, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            var held = HeldByOtherProcesses(roots);
            if (held.Count == 0)
            {
                return;
            }

            if (deadline.Elapsed >= timeout)
            {
                Assert.Fail(
                    $"Test files were still open in another process {timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s after the crash host exited:\n"
                    + string.Join('\n', held));
            }

            await Task.Delay(PollInterval, cancellationToken);
        }
    }

    /// <summary>The IDs of the processes with an open handle to the entry; empty when it no longer exists.</summary>
    public static IReadOnlyList<int> ProcessIds(string path)
    {
        using var handle = CreateFileW(
            path,
            FileReadAttributes,
            FileShareAll,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            return [];
        }

        var buffer = new byte[256];
        while (true)
        {
            var status = NtQueryInformationFile(handle, out _, buffer, (uint)buffer.Length, FileProcessIdsUsingFileInformation);
            if (status == StatusInfoLengthMismatch)
            {
                buffer = new byte[buffer.Length * 2];
                continue;
            }

            if (status < 0)
            {
                throw new IOException($"Querying the processes using '{path}' failed with NTSTATUS 0x{status:X8}.");
            }

            break;
        }

        var count = BitConverter.ToInt32(buffer, 0);
        var holders = new List<int>(count);
        for (var index = 0; index < count; index++)
        {
            var offset = IntPtr.Size * (index + 1);
            var processId = (int)(IntPtr.Size == 8 ? BitConverter.ToInt64(buffer, offset) : BitConverter.ToInt32(buffer, offset));
            holders.Add(processId);
        }

        return holders;
    }

    private static string Describe(int processId) =>
        $"{ProcessName(processId)} (PID {processId.ToString(CultureInfo.InvariantCulture)})";

    private static string ProcessName(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.ProcessName;
        }
        catch (ArgumentException)
        {
            return "exited process";
        }
        catch (InvalidOperationException)
        {
            return "exited process";
        }
    }

    // Walks the tree without following junctions or symbolic links.
    private static IEnumerable<string> Entries(string root)
    {
        if (!Directory.Exists(root))
        {
            yield break;
        }

        yield return root;
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = new DirectoryInfo(pending.Pop());
            FileSystemInfo[] children;
            try
            {
                children = directory.GetFileSystemInfos();
            }
            catch (DirectoryNotFoundException)
            {
                continue;
            }

            foreach (var child in children)
            {
                yield return child.FullName;
                if (child is DirectoryInfo && !child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    pending.Push(child.FullName);
                }
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public IntPtr Status;
        public UIntPtr Information;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("ntdll.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NtQueryInformationFile(
        SafeFileHandle fileHandle,
        out IoStatusBlock ioStatusBlock,
        byte[] fileInformation,
        uint length,
        int fileInformationClass);
}
