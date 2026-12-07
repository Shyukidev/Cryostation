using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Launcher.UmodPacker.Tests;

/// <summary>Junctions and hard links for the packer tests; on Windows neither needs a privilege.</summary>
internal static partial class PackerTestLinks
{
    private const uint ReparseTagMountPoint = 0xA0000003;
    private const uint FsctlSetReparsePoint = 0x000900A4;
    private const uint FsctlDeleteReparsePoint = 0x000900AC;
    private const uint ReparseTagSymlink = 0xA000000C;
    private const uint FileWriteAttributes = 0x100;
    private const int PrivilegeNotHeldError = 1314;
    private const uint GenericWrite = 0x40000000;
    private const uint ShareAll = 0x7;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint DddRemoveDefinition = 0x2;
    private const uint DddNoBroadcastSystem = 0x8;

    /// <summary>
    /// Makes the existing empty folder (or junction) <paramref name="folder"/> a junction whose substitute name is
    /// exactly <paramref name="substituteName"/> (an NT path such as <c>\??\C:\a.\b</c>), written with
    /// FSCTL_SET_REPARSE_POINT. Unlike mklink, nothing normalizes the name, and the target is never touched.
    /// </summary>
    public static void SetRawJunctionTarget(string folder, string substituteName)
    {
        Assert.True(OperatingSystem.IsWindows(), "Junctions are set with FSCTL_SET_REPARSE_POINT on Windows.");
        var printName = substituteName.StartsWith(@"\??\", StringComparison.Ordinal) ? substituteName[4..] : substituteName;
        var substitute = Encoding.Unicode.GetBytes(substituteName);
        var print = Encoding.Unicode.GetBytes(printName);

        // REPARSE_DATA_BUFFER with a MountPointReparseBuffer: tag, data length, reserved, substitute name offset
        // and length, print name offset and length, then both names, each followed by a NUL.
        var pathBufferLength = substitute.Length + 2 + print.Length + 2;
        var dataLength = 8 + pathBufferLength;
        var buffer = new byte[8 + dataLength];
        BitConverter.TryWriteBytes(buffer.AsSpan(0), ReparseTagMountPoint);
        BitConverter.TryWriteBytes(buffer.AsSpan(4), (ushort)dataLength);
        BitConverter.TryWriteBytes(buffer.AsSpan(8), (ushort)0);
        BitConverter.TryWriteBytes(buffer.AsSpan(10), (ushort)substitute.Length);
        BitConverter.TryWriteBytes(buffer.AsSpan(12), (ushort)(substitute.Length + 2));
        BitConverter.TryWriteBytes(buffer.AsSpan(14), (ushort)print.Length);
        substitute.CopyTo(buffer, 16);
        print.CopyTo(buffer, 16 + substitute.Length + 2);

        using var handle = CreateFile(folder, GenericWrite, ShareAll, 0, OpenExisting, BackupSemantics | OpenReparsePoint, 0);
        Assert.False(handle.IsInvalid, $"The junction folder cannot be opened: {Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError())}");
        Assert.True(
            DeviceIoControl(handle, FsctlSetReparsePoint, buffer, (uint)buffer.Length, null, 0, out _, 0),
            $"FSCTL_SET_REPARSE_POINT failed: {Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError())}");
    }

    /// <summary>
    /// Defines an unused drive letter for <paramref name="folder"/> in this logon session, as <c>subst</c> does
    /// (DefineDosDevice, no administrator rights, no broadcast to other windows), and returns it as <c>X:</c>.
    /// The caller removes it with <see cref="RemoveTemporaryDrive"/> in a finally block.
    /// </summary>
    public static string DefineTemporaryDrive(string folder)
    {
        Assert.True(OperatingSystem.IsWindows(), "Drive letters are defined with DefineDosDevice on Windows.");
        for (var letter = 'Z'; letter >= 'H'; letter--)
        {
            var drive = $"{letter}:";
            if (IsDefined(drive) || Directory.Exists(drive + "\\"))
            {
                continue;
            }

            if (!DefineDosDevice(DddNoBroadcastSystem, drive, folder))
            {
                Assert.Skip($"DefineDosDevice failed: {Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError())}");
            }

            return drive;
        }

        Assert.Skip("No unused drive letter for a temporary subst drive.");
        return string.Empty;
    }

    /// <summary>
    /// Removes every drive letter from H: to Z: whose current definition is a folder whose path starts with
    /// <paramref name="targetPrefix"/> (an NT path such as <c>\??\C:\...\cryostation-packer-tests-</c>), so a letter left
    /// behind by a test host that was killed before its finally block ran is cleaned up. Other letters are not touched.
    /// Returns the letters removed.
    /// </summary>
    public static List<string> RemoveStaleTemporaryDrives(string targetPrefix)
    {
        var removed = new List<string>();
        if (!OperatingSystem.IsWindows())
        {
            return removed;
        }

        for (var letter = 'H'; letter <= 'Z'; letter++)
        {
            var drive = $"{letter}:";

            // A letter can hold stacked definitions; only the current one is removed each time, and only while it is ours.
            for (var attempt = 0; attempt < 8 && Definition(drive) is { } target
                && target.StartsWith(targetPrefix, StringComparison.OrdinalIgnoreCase); attempt++)
            {
                DefineDosDevice(DddRemoveDefinition | DddNoBroadcastSystem, drive, null);
                if (!removed.Contains(drive))
                {
                    removed.Add(drive);
                }
            }
        }

        return removed;
    }

    /// <summary>The current definition of a DOS device name, or <see langword="null"/> when it is not defined.</summary>
    public static string? Definition(string drive)
    {
        var buffer = new char[1024];
        var length = QueryDosDevice(drive, buffer, (uint)buffer.Length);
        if (length == 0)
        {
            return null;
        }

        var end = Array.IndexOf(buffer, '\0');
        return new string(buffer, 0, end < 0 ? (int)length : end);
    }

    /// <summary>
    /// Gives the existing file <paramref name="path"/> a reparse point with the Microsoft tag <paramref name="tag"/>
    /// and a few bytes of opaque data, written with FSCTL_SET_REPARSE_POINT. With no filter for the tag, a following
    /// open of the file fails; an open without following works as for any reparse point.
    /// </summary>
    public static void SetDataReparsePoint(string path, uint tag)
    {
        var buffer = new byte[8 + 8];
        BitConverter.TryWriteBytes(buffer.AsSpan(0), tag);
        BitConverter.TryWriteBytes(buffer.AsSpan(4), (ushort)8);
        for (var i = 8; i < buffer.Length; i++)
        {
            buffer[i] = (byte)i;
        }

        using var handle = OpenForReparseWrite(path);
        Assert.True(
            DeviceIoControl(handle, FsctlSetReparsePoint, buffer, (uint)buffer.Length, null, 0, out _, 0),
            $"FSCTL_SET_REPARSE_POINT failed: {Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError())}");
    }

    /// <summary>
    /// Removes the reparse point with tag <paramref name="tag"/> from <paramref name="path"/> through a new handle with
    /// only FILE_WRITE_ATTRIBUTES (which no share mode restricts, so it works while the packer holds the file).
    /// </summary>
    public static void DeleteReparsePoint(string path, uint tag)
    {
        var buffer = new byte[8];
        BitConverter.TryWriteBytes(buffer.AsSpan(0), tag);
        using var handle = OpenForReparseWrite(path);
        Assert.True(
            DeviceIoControl(handle, FsctlDeleteReparsePoint, buffer, (uint)buffer.Length, null, 0, out _, 0),
            $"FSCTL_DELETE_REPARSE_POINT failed: {Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError())}");
    }

    /// <summary>
    /// Writes a symbolic link reparse point with the absolute substitute name <paramref name="substituteName"/> (an NT
    /// path such as <c>\??\UNC\127.0.0.1\nonexistent\x.dll</c>) onto the existing empty file <paramref name="path"/>, which
    /// has no reparse point. The target is never touched. Returns false when the account may not create symbolic
    /// links (no Developer Mode and no administrator rights).
    /// </summary>
    public static bool TrySetSymbolicLinkReparsePoint(string path, string substituteName)
    {
        var printName = substituteName.StartsWith(@"\??\UNC\", StringComparison.Ordinal)
            ? @"\\" + substituteName[8..]
            : substituteName.StartsWith(@"\??\", StringComparison.Ordinal) ? substituteName[4..] : substituteName;
        var substitute = Encoding.Unicode.GetBytes(substituteName);
        var print = Encoding.Unicode.GetBytes(printName);

        // REPARSE_DATA_BUFFER with a SymbolicLinkReparseBuffer: tag, data length, reserved, substitute name offset and
        // length, print name offset and length, flags (0: absolute), then both names.
        var dataLength = 12 + substitute.Length + print.Length;
        var buffer = new byte[8 + dataLength];
        BitConverter.TryWriteBytes(buffer.AsSpan(0), ReparseTagSymlink);
        BitConverter.TryWriteBytes(buffer.AsSpan(4), (ushort)dataLength);
        BitConverter.TryWriteBytes(buffer.AsSpan(8), (ushort)0);
        BitConverter.TryWriteBytes(buffer.AsSpan(10), (ushort)substitute.Length);
        BitConverter.TryWriteBytes(buffer.AsSpan(12), (ushort)substitute.Length);
        BitConverter.TryWriteBytes(buffer.AsSpan(14), (ushort)print.Length);
        BitConverter.TryWriteBytes(buffer.AsSpan(16), 0u);
        substitute.CopyTo(buffer, 20);
        print.CopyTo(buffer, 20 + substitute.Length);

        using var handle = OpenForReparseWrite(path);
        if (DeviceIoControl(handle, FsctlSetReparsePoint, buffer, (uint)buffer.Length, null, 0, out _, 0))
        {
            return true;
        }

        var error = Marshal.GetLastPInvokeError();
        Assert.True(error == PrivilegeNotHeldError, $"FSCTL_SET_REPARSE_POINT (symbolic link) failed: {Marshal.GetPInvokeErrorMessage(error)}");
        return false;
    }

    private static SafeFileHandle OpenForReparseWrite(string path)
    {
        Assert.True(OperatingSystem.IsWindows(), "Reparse points are set with FSCTL_SET_REPARSE_POINT on Windows.");
        var handle = CreateFile(path, FileWriteAttributes, ShareAll, 0, OpenExisting, BackupSemantics | OpenReparsePoint, 0);
        Assert.False(handle.IsInvalid, $"The file cannot be opened to change its reparse point: {Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError())}");
        return handle;
    }

    /// <summary>Removes a drive letter defined by <see cref="DefineTemporaryDrive"/> and checks it is gone.</summary>
    public static void RemoveTemporaryDrive(string drive)
    {
        DefineDosDevice(DddRemoveDefinition | DddNoBroadcastSystem, drive, null);
        Assert.False(IsDefined(drive), $"The temporary drive {drive} is still defined.");
    }

    private static bool IsDefined(string drive)
    {
        var buffer = new char[1024];
        return QueryDosDevice(drive, buffer, (uint)buffer.Length) != 0;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(
        string fileName, uint desiredAccess, uint shareMode, nint securityAttributes, uint creationDisposition, uint flagsAndAttributes, nint templateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(
        SafeFileHandle device, uint ioControlCode, byte[] inBuffer, uint inBufferSize, byte[]? outBuffer, uint outBufferSize, out uint bytesReturned, nint overlapped);

    [LibraryImport("kernel32.dll", EntryPoint = "DefineDosDeviceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DefineDosDevice(uint flags, string deviceName, string? targetPath);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint QueryDosDevice(string deviceName, [Out] char[] targetPath, uint max);

    public static void CreateJunction(string link, string target)
    {
        RunMklink("/J", link, target);
        Assert.True(new DirectoryInfo(link).Attributes.HasFlag(FileAttributes.ReparsePoint), "The junction was not created.");
    }

    public static void CreateHardLink(string link, string target)
    {
        RunMklink("/H", link, target);
        Assert.True(File.Exists(link), "The hard link was not created.");
    }

    /// <summary>
    /// Creates a symbolic link to <paramref name="target"/> without touching the target (a link to a network
    /// share is only written, never followed). Creating one needs Developer Mode or administrator rights; the
    /// test is skipped when neither is available.
    /// </summary>
    public static void CreateSymbolicLinkOrSkip(string link, string target, bool directory)
    {
        Assert.True(OperatingSystem.IsWindows(), "The symbolic link tests run on Windows.");
        try
        {
            if (directory)
            {
                Directory.CreateSymbolicLink(link, target);
            }
            else
            {
                File.CreateSymbolicLink(link, target);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            && exception.HResult == PrivilegeNotHeldHResult)
        {
            Assert.Skip("Creating a symbolic link needs Developer Mode or administrator rights (ERROR_PRIVILEGE_NOT_HELD).");
        }

        Assert.Equal(target, new FileInfo(link).LinkTarget);
    }

    private const int PrivilegeNotHeldHResult = unchecked((int)0x80070522);

    private static void RunMklink(string kind, string link, string target)
    {
        Assert.True(OperatingSystem.IsWindows(), "Links are created with cmd.exe mklink on Windows.");
        var start = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "/d", "/c", "mklink", kind, link, target })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("cmd.exe did not start.");
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(30_000), "mklink did not finish.");
        Assert.True(process.ExitCode == 0, "mklink failed: " + output);
    }
}
