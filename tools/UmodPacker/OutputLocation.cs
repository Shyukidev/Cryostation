namespace Launcher.UmodPacker;

/// <summary>
/// Where a package may be written. The packer writes only a new <c>.umod</c> file (or replaces one with
/// <c>--force</c>) in an existing folder that is neither inside a game folder nor inside a Git
/// repository other than this launcher's. It never creates folders.
/// </summary>
internal static class OutputLocation
{
    internal const string LauncherSolutionName = "UniversalModLauncher.sln";

    /// <summary>
    /// Returns <see langword="null"/> when <paramref name="fullOutputPath"/> may be used, otherwise why not.
    /// The folder rules are checked on the path as given and on the folder's final target (every link and
    /// junction resolved), and an existing output file is compared with the inputs by file identity
    /// (volume serial number and file ID), not by path text.
    /// </summary>
    public static string? Refusal(string fullOutputPath, bool force, IReadOnlyCollection<FileIdentity> inputIdentities)
    {
        // Checked on the text alone, before anything touches the file system, so a UNC or device output path
        // (\\server\share, \\?\, \\.\) never reaches the network or a device and no partial file is created.
        var locationRefusal = InputLocation.FullPathRefusal(fullOutputPath);
        if (locationRefusal is not null)
        {
            return $"The output path {locationRefusal}; write the package to a folder on a local drive.";
        }

        var root = Path.GetPathRoot(fullOutputPath);
        if (string.IsNullOrEmpty(root) || !NativeFile.IsLocalDrive(root))
        {
            return "The output path is on a drive that is not a local disk; write the package to a folder on a local drive.";
        }

        if (!fullOutputPath.EndsWith(".umod", StringComparison.OrdinalIgnoreCase))
        {
            return "The output file name must end in .umod.";
        }

        var directory = Path.GetDirectoryName(fullOutputPath);
        if (string.IsNullOrEmpty(directory))
        {
            return "The output folder does not exist; the packer does not create folders.";
        }

        // Every component of the output path is walked like an input's before anything below follows a link:
        // a symbolic link (which could lead to a network share) is refused, a junction only after its target
        // (a plain local drive or volume path) was walked, and a drive letter only when it stands for a volume
        // device (a subst or DefineDosDevice drive is refused). The walked entries stay open, without delete
        // sharing, while the folder is checked; the checks and the writes below still use the path by name.
        var walked = new List<Microsoft.Win32.SafeHandles.SafeFileHandle>();
        try
        {
            string? linkRefusal;
            try
            {
                linkRefusal = InputLocation.LinkRefusal(directory, walked);
            }
            catch (IOException exception) when (InputLocation.IsNotFound(exception))
            {
                return "The output folder does not exist; the packer does not create folders.";
            }
            catch (IOException exception)
            {
                return $"The output folder cannot be checked for links: {exception.Message}";
            }

            if (linkRefusal is not null)
            {
                return $"The output folder {linkRefusal}";
            }

            // An existing output file is a component too (with --force it is opened below); a missing one is fine.
            try
            {
                linkRefusal = InputLocation.LinkRefusal(fullOutputPath, walked);
            }
            catch (IOException exception) when (InputLocation.IsNotFound(exception))
            {
                linkRefusal = null;
            }
            catch (IOException exception)
            {
                return $"The output file cannot be checked for links: {exception.Message}";
            }

            if (linkRefusal is not null)
            {
                return $"The output path {linkRefusal}";
            }

            return CheckedPathRefusal(fullOutputPath, directory, force, inputIdentities);
        }
        finally
        {
            foreach (var entry in walked)
            {
                entry.Dispose();
            }
        }
    }

    private static string? CheckedPathRefusal(
        string fullOutputPath, string directory, bool force, IReadOnlyCollection<FileIdentity> inputIdentities)
    {
        if (!Directory.Exists(directory))
        {
            return "The output folder does not exist; the packer does not create folders.";
        }

        if (Directory.Exists(fullOutputPath))
        {
            return "The output path is a folder.";
        }

        var exists = File.Exists(fullOutputPath);
        if (exists && !force)
        {
            return "The output file already exists; pass --force to replace it.";
        }

        string finalDirectory;
        try
        {
            finalDirectory = NativeFile.FinalDirectoryPath(directory);
        }
        catch (IOException exception)
        {
            return $"The output folder cannot be resolved to its final target: {exception.Message}";
        }

        if (exists)
        {
            try
            {
                using var existing = File.OpenHandle(
                    fullOutputPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (inputIdentities.Contains(NativeFile.Identity(existing)))
                {
                    return "The output file is also one of the input files.";
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return $"The existing output file cannot be opened to compare it with the inputs: {exception.Message}";
            }
        }

        // Both the folder as given and its final target must pass: a junction must not lead into a game
        // folder or repository, and a game folder must not be reached by a path that only looks harmless.
        return AncestorRefusal(directory) ?? AncestorRefusal(finalDirectory);
    }

    private static string? AncestorRefusal(string directory)
    {
        var repositoryChecked = false;
        for (var current = new DirectoryInfo(directory); current is not null; current = current.Parent)
        {
            if (string.Equals(current.Name, "steamapps", StringComparison.OrdinalIgnoreCase)
                || Directory.Exists(Path.Combine(current.FullName, "BepInEx"))
                || File.Exists(Path.Combine(current.FullName, "UnityPlayer.dll")))
            {
                return "The output folder is inside a game folder or Steam library; write the package elsewhere.";
            }

            // The nearest repository decides: only this launcher's repository (identified by its solution
            // file) may receive packages, for example under its git-ignored artifacts folder.
            var gitPath = Path.Combine(current.FullName, ".git");
            if (!repositoryChecked && (Directory.Exists(gitPath) || File.Exists(gitPath)))
            {
                repositoryChecked = true;
                if (!File.Exists(Path.Combine(current.FullName, LauncherSolutionName)))
                {
                    return "The output folder is inside another Git repository; write the package elsewhere.";
                }
            }
        }

        return null;
    }
}
