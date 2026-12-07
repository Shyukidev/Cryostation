using System.Diagnostics;

namespace Launcher.Infrastructure.Tests;

internal static class FileSystemLinks
{
    /// <summary>
    /// Creates a directory symbolic link, or on Windows a junction, which needs no privilege.
    /// Returns <see langword="false"/> when neither can be created here.
    /// </summary>
    public static bool TryCreateDirectoryLink(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }

        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var start = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "/d", "/c", "mklink", "/J", link, target })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start);
        if (process is null)
        {
            return false;
        }

        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        return process.WaitForExit(30_000)
            && process.ExitCode == 0
            && new DirectoryInfo(link).Attributes.HasFlag(FileAttributes.ReparsePoint);
    }

    /// <summary>Creates a hard link to a file on Windows, which needs no privilege.</summary>
    public static bool TryCreateHardLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var start = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "/d", "/c", "mklink", "/H", link, target })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start);
        if (process is null)
        {
            return false;
        }

        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        return process.WaitForExit(30_000) && process.ExitCode == 0 && File.Exists(link);
    }

    /// <summary>Creates a file symbolic link; returns <see langword="false"/> without the privilege.</summary>
    public static bool TryCreateFileLink(string link, string target)
    {
        try
        {
            File.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Turns on per-directory case sensitivity for an empty directory with <c>fsutil</c>. Windows
    /// allows it without administrator rights only where the Windows Subsystem for Linux feature is
    /// enabled; returns <see langword="false"/> when it cannot be done here (nothing is installed).
    /// <c>fsutil</c> exits with 0 even when it refuses (for example "The directory is not empty"), so
    /// the result is proven with a probe: <c>a</c> and <c>A</c> must be two separate files.
    /// </summary>
    /// <exception cref="ArgumentException">The directory is not empty: a test bug, not a skip.</exception>
    public static bool TryEnableCaseSensitivity(string directory)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        if (Directory.EnumerateFileSystemEntries(directory).Any())
        {
            throw new ArgumentException(
                "Case sensitivity can only be turned on for an empty directory; create its content afterwards.",
                nameof(directory));
        }

        var start = new ProcessStartInfo("fsutil.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "file", "setCaseSensitiveInfo", directory, "enable" })
        {
            start.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(start);
            if (process is null)
            {
                return false;
            }

            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            if (!process.WaitForExit(30_000) || process.ExitCode != 0)
            {
                return false;
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }

        return IsCaseSensitiveByProbe(directory);
    }

    /// <summary>
    /// Creates <c>a</c> and then <c>A</c> with <see cref="FileMode.CreateNew"/> in an empty directory:
    /// only a case-sensitive folder holds both as separate files. Both probes are deleted again.
    /// </summary>
    private static bool IsCaseSensitiveByProbe(string directory)
    {
        var lower = Path.Combine(directory, "a");
        var upper = Path.Combine(directory, "A");
        var created = new List<string>();
        try
        {
            using (var stream = new FileStream(lower, FileMode.CreateNew, FileAccess.Write))
            {
                stream.WriteByte((byte)'a');
            }

            created.Add(lower);
            try
            {
                using var stream = new FileStream(upper, FileMode.CreateNew, FileAccess.Write);
                stream.WriteByte((byte)'A');
            }
            catch (IOException)
            {
                // "A" already exists: it is "a" under another case, so the folder is case-insensitive.
                return false;
            }

            created.Add(upper);
            return File.ReadAllText(lower) == "a"
                && File.ReadAllText(upper) == "A"
                && Directory.EnumerateFiles(directory).Count() == 2;
        }
        finally
        {
            foreach (var path in Enumerable.Reverse(created))
            {
                File.Delete(path);
            }
        }
    }
}
