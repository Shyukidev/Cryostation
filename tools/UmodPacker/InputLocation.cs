using Microsoft.Win32.SafeHandles;

namespace Launcher.UmodPacker;

/// <summary>
/// One opened input file. The handle is opened once, shares only reading (no other handle may write the
/// file while the packer holds it), and every byte the packer measures, hashes and copies is read through it.
/// </summary>
internal sealed class PackInput(PackSpecFile file, SafeFileHandle handle, string finalPath, FileIdentity identity, long length)
    : IDisposable
{
    public PackSpecFile File { get; } = file;

    public SafeFileHandle Handle { get; } = handle;

    /// <summary>The final path of the opened file, with every link and junction resolved.</summary>
    public string FinalPath { get; } = finalPath;

    public FileIdentity Identity { get; } = identity;

    public long Length { get; } = length;

    public void Dispose() => Handle.Dispose();
}

/// <summary>Test hooks for <see cref="InputLocation.Open"/>; production passes none.</summary>
internal sealed class InputHooks
{
    /// <summary>Runs with a junction's path after its target was read and before the target is opened.</summary>
    public Action<string>? AfterJunctionRead { get; init; }

    /// <summary>Runs with an input's path after it was opened without following and before a data reparse point is reopened.</summary>
    public Action<string>? BeforeDataReopen { get; init; }

    /// <summary>Replaces <see cref="NativeFile.Identity"/> for the identity check of a reopened data reparse point.</summary>
    public Func<SafeFileHandle, FileIdentity>? ReadIdentity { get; init; }
}

/// <summary>
/// Where an input file may come from. Always refused: UNC and network paths, device paths (<c>\\.\</c>,
/// <c>\\?\</c>, <c>\??\</c>), drive-relative paths and any colon beyond the drive letter (an alternate data
/// stream). By default an input must also lie inside the pack spec's folder, both after full normalization
/// and after every link and junction is resolved to its final target; <c>--allow-outside-inputs</c> lifts
/// only that containment rule.
/// <para>
/// No name is resolved twice and no link is followed before it is checked. Every path component that leads
/// to an input (below the spec's folder, starting from the folder's handle, or from the drive root for an
/// input outside it) is opened relative to the handle of the folder before it, without being followed, and
/// its reparse tag is read; the input itself is opened the same way, relative to its folder's handle. A
/// symbolic link (which can name a network share, and following one would already connect to it) is always
/// refused. A junction or volume mount point is followed by reading its target once, checking that the target
/// is a plain local drive or volume path that Windows would not normalize (<see cref="JunctionTarget"/>), and
/// walking it from that target's root; the walk then continues below the target's handle, so retargeting the
/// junction afterwards changes nothing. Any other kind of name-surrogate link is refused. A drive is used only
/// when it is a local drive type and its letter (or volume name) stands for a volume device, not for a
/// <c>subst</c> folder or a network share (<see cref="IsVolumeDevice"/>), and the root that opens must be that
/// device's root. The walked entries stay open, without delete sharing, until the input is open.
/// </para>
/// </summary>
internal static class InputLocation
{
    internal const string AllowOutsideOption = "--allow-outside-inputs";

    /// <summary>Checks the path as written in the spec, before it is combined with the spec's folder.</summary>
    public static string? WrittenPathRefusal(string path)
    {
        if (path.Length >= 2 && IsSeparator(path[0]) && IsSeparator(path[1]))
        {
            return path.Length >= 4 && path[2] is '.' or '?' && IsSeparator(path[3])
                ? "is a device path (\\\\.\\ or \\\\?\\); name a file on a local drive"
                : "is a UNC or network path; copy the file to a local drive first";
        }

        if (path.StartsWith(@"\??\", StringComparison.Ordinal) || path.StartsWith("/??/", StringComparison.Ordinal))
        {
            return "is a device path (\\??\\); name a file on a local drive";
        }

        for (var i = 0; i < path.Length; i++)
        {
            if (path[i] != ':')
            {
                continue;
            }

            if (i != 1 || !char.IsAsciiLetter(path[0]))
            {
                return "contains a colon beyond the drive letter (an alternate data stream)";
            }

            if (path.Length == 2 || !IsSeparator(path[2]))
            {
                return "is drive-relative (a drive letter without a backslash); write a full or spec-relative path";
            }
        }

        return null;
    }

    /// <summary>Checks a fully normalized local path: <c>X:\</c> followed by no further colon.</summary>
    public static string? FullPathRefusal(string fullPath)
    {
        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return fullPath.Length >= 4 && fullPath[2] is '.' or '?' && fullPath[3] == '\\'
                ? "resolves to a device path"
                : "resolves to a UNC or network path";
        }

        if (fullPath.Length < 3 || !char.IsAsciiLetter(fullPath[0]) || fullPath[1] != ':' || fullPath[2] != '\\')
        {
            return "does not resolve to a path on a local drive";
        }

        return fullPath.IndexOf(':', 2) >= 0 ? "contains a colon beyond the drive letter (an alternate data stream)" : null;
    }

    /// <summary>
    /// Opens every input, checks where it really is, and prints the resolved paths. On any refusal the
    /// handles opened so far are closed and nothing is read. <paramref name="hooks"/> are test hooks.
    /// </summary>
    public static List<PackInput> Open(PackSpec spec, bool allowOutside, TextWriter log, InputHooks? hooks = null)
    {
        var specFolder = Path.TrimEndingDirectorySeparator(spec.BaseDirectory);
        SafeFileHandle specFolderHandle;
        string specFolderFinal;
        try
        {
            specFolderHandle = NativeFile.OpenFolder(specFolder);
        }
        catch (IOException exception)
        {
            throw new PackingException($"The pack spec's folder cannot be resolved: {exception.Message}", exception);
        }

        var inputs = new List<PackInput>(spec.Files.Count);
        try
        {
            try
            {
                specFolderFinal = Path.TrimEndingDirectorySeparator(NativeFile.FinalPath(specFolderHandle));
            }
            catch (IOException exception)
            {
                throw new PackingException($"The pack spec's folder cannot be resolved: {exception.Message}", exception);
            }

            foreach (var file in spec.Files)
            {
                inputs.Add(OpenOne(file, specFolder, specFolderHandle, specFolderFinal, allowOutside, hooks));
            }
        }
        catch
        {
            foreach (var input in inputs)
            {
                input.Dispose();
            }

            throw;
        }
        finally
        {
            specFolderHandle.Dispose();
        }

        foreach (var input in inputs.OrderBy(input => input.File.EntryName, StringComparer.Ordinal))
        {
            var shown = IsInside(input.FinalPath, specFolderFinal)
                ? Path.GetRelativePath(specFolderFinal, input.FinalPath)
                : input.FinalPath;
            log.WriteLine($"input: {input.File.EntryName} <- {shown}");
        }

        return inputs;
    }

    private static PackInput OpenOne(
        PackSpecFile file,
        string specFolder,
        SafeFileHandle specFolderHandle,
        string specFolderFinal,
        bool allowOutside,
        InputHooks? hooks)
    {
        var location = file.Location;
        var inside = IsInside(file.SourcePath, specFolder);
        if (!allowOutside && !inside)
        {
            throw new PackingException(
                $"{location} resolves outside the pack spec's folder; move the file next to the spec or pass {AllowOutsideOption}.");
        }

        SafeFileHandle? handle = null;
        var walked = new List<SafeFileHandle>();
        try
        {
            // Inside the spec's folder only the components below it are walked, starting from the folder's own
            // handle (the folder itself is the one the publisher chose); an input outside it is walked from its
            // drive root. Its drive is checked either way. Every component, and the input itself, is opened
            // relative to the handle of the folder before it, so nothing is resolved by name twice.
            var state = new WalkState(walked, hooks);
            var refusal = inside
                ? DriveRefusal(file.SourcePath[..DriveRootLength], file.SourcePath[..2], file.SourcePath[..DriveRootLength], out _)
                    ?? WalkBelow(
                        specFolderHandle,
                        WithSeparator(specFolder),
                        Names(file.SourcePath, WithSeparator(specFolder).Length),
                        state,
                        openLastForReading: true,
                        out handle,
                        out _)
                : WalkLocal(file.SourcePath, state, openLastForReading: true, out handle);
            if (refusal is not null)
            {
                handle?.Dispose();
                throw new PackingException($"{location} {refusal}");
            }
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException
            || (exception is IOException && exception.HResult is NotFoundHResult or PathNotFoundHResult))
        {
            handle?.Dispose();
            throw new PackingException($"The input file for {file.EntryName} ({location}) does not exist.", exception);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            handle?.Dispose();
            throw new PackingException($"The input file for {file.EntryName} ({location}) cannot be read: {exception.Message}", exception);
        }
        finally
        {
            foreach (var entry in walked)
            {
                entry.Dispose();
            }
        }

        try
        {
            if (handle is null || !NativeFile.IsDiskFile(handle))
            {
                throw new PackingException($"{location} is not a file on a disk.");
            }

            string finalPath;
            try
            {
                finalPath = NativeFile.FinalPath(handle);
            }
            catch (IOException exception)
            {
                throw new PackingException($"{location} cannot be resolved to a final path: {exception.Message}", exception);
            }

            var reason = FullPathRefusal(finalPath);
            if (reason is not null)
            {
                throw new PackingException($"{location} {reason} after its links are resolved.");
            }

            if (!allowOutside && !IsInside(finalPath, specFolderFinal))
            {
                throw new PackingException(
                    $"{location} resolves through a link or junction to a file outside the pack spec's folder; "
                    + $"pass {AllowOutsideOption} to pack it anyway.");
            }

            return new PackInput(file, handle, finalPath, NativeFile.Identity(handle), RandomAccess.GetLength(handle));
        }
        catch
        {
            handle?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Whether <paramref name="path"/> lies strictly below <paramref name="folder"/> (ASCII and Unicode case
    /// ignored, as NTFS does). A drive root such as <c>C:\</c> already ends with its separator.
    /// </summary>
    internal static bool IsInside(string path, string folder)
    {
        var prefix = WithSeparator(folder);
        return path.Length > prefix.Length && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary><paramref name="folder"/> ending with exactly one directory separator.</summary>
    internal static string WithSeparator(string folder)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(folder);
        return Path.EndsInDirectorySeparator(trimmed) ? trimmed : trimmed + Path.DirectorySeparatorChar;
    }

    /// <summary>
    /// The local root of a junction's substitute name: <c>\??\X:\...</c> (a drive) or
    /// <c>\??\Volume{GUID}\...</c> (a volume). Anything else, such as <c>\??\UNC\...</c> or a device path,
    /// gives <see langword="null"/>. Returns the path to open, always in the <c>\\?\</c> form that Windows does
    /// not normalize, and the length of its root (7 for <c>\\?\X:\</c>).
    /// <para>
    /// The kernel follows a junction's raw name, while a Win32 path is normalized first (trailing dots and
    /// spaces dropped, <c>.</c> and <c>..</c> collapsed, <c>/</c> turned into <c>\</c>), so a target is accepted only
    /// when the two cannot differ: no <c>/</c> or NUL, no <c>.</c> or <c>..</c> component, no empty component
    /// (a doubled separator), no component ending in a dot or a space, and for a drive target
    /// <see cref="Path.GetFullPath(string)"/> must return it unchanged.
    /// </para>
    /// </summary>
    internal static (string Path, int RootLength)? JunctionTarget(string substituteName)
    {
        if (!substituteName.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            return null;
        }

        var rest = substituteName[4..];
        if (rest.AsSpan().IndexOfAny('/', '\0') >= 0)
        {
            return null;
        }

        if (rest.Length >= 3 && char.IsAsciiLetter(rest[0]) && rest[1] == ':' && rest[2] == '\\')
        {
            if (rest.IndexOf(':', 2) >= 0 || !HasPlainComponents(rest, DriveRootLength))
            {
                return null;
            }

            string normalized;
            try
            {
                normalized = Path.GetFullPath(rest);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }

            return string.Equals(normalized, rest, StringComparison.Ordinal) ? (ExtendedPrefix + rest, ExtendedDriveRootLength) : null;
        }

        const string volumePrefix = "Volume{";
        if (rest.StartsWith(volumePrefix, StringComparison.OrdinalIgnoreCase))
        {
            var close = rest.IndexOf('}', StringComparison.Ordinal);
            if (close == volumePrefix.Length + 36
                && Guid.TryParseExact(rest[(volumePrefix.Length - 1)..(close + 1)], "B", out _)
                && rest.Length > close + 1
                && rest[close + 1] == '\\'
                && rest.IndexOf(':', close) < 0
                && HasPlainComponents(rest, close + 2))
            {
                return (ExtendedPrefix + rest, ExtendedPrefix.Length + close + 2);
            }
        }

        return null;
    }

    /// <summary>
    /// Whether every component of <paramref name="path"/> after its first <paramref name="start"/> characters is
    /// a plain name that Win32 normalization leaves alone: not empty (one trailing separator is allowed), not
    /// <c>.</c> or <c>..</c>, and not ending in a dot or a space.
    /// </summary>
    internal static bool HasPlainComponents(string path, int start)
    {
        if (start >= path.Length)
        {
            return true;
        }

        var components = path[start..].Split('\\');
        for (var i = 0; i < components.Length; i++)
        {
            var component = components[i];
            if (component.Length == 0)
            {
                if (i == components.Length - 1)
                {
                    continue;
                }

                return false;
            }

            if (component is "." or ".." || component[^1] is '.' or ' ')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether a DOS device name's current definition (from QueryDosDevice) is a local volume device such as
    /// <c>\Device\HarddiskVolume3</c>. A <c>subst</c> or DefineDosDevice drive (<c>\??\C:\folder</c>, which
    /// would be followed without being walked), a network redirector (<c>\Device\LanmanRedirector\...</c>,
    /// <c>\Device\Mup\...</c>), any other device and an undefined name are not.
    /// </summary>
    internal static bool IsVolumeDevice(string? target) =>
        target is not null
        && target.StartsWith(DevicePrefix, StringComparison.Ordinal)
        && target.Length > DevicePrefix.Length
        && target.IndexOf('\\', DevicePrefix.Length) < 0
        && target.Contains("Volume", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Walks every component of a local path (<c>X:\...</c>, already passed by <see cref="FullPathRefusal"/>)
    /// from its drive root with the same rules as an input: no component is followed before it is checked,
    /// symbolic links are refused, and junctions are followed only after their local targets were walked.
    /// The walked entries are added to <paramref name="walked"/>; the caller keeps them open while it uses the
    /// path. Throws <see cref="IOException"/> when a component cannot be opened (<see cref="IsNotFound"/>).
    /// </summary>
    internal static string? LinkRefusal(string localPath, List<SafeFileHandle> walked) =>
        WalkLocal(localPath, new WalkState(walked, null), openLastForReading: false, out _);

    /// <summary>Whether a walk failed because a component does not exist.</summary>
    internal static bool IsNotFound(IOException exception) => exception.HResult is NotFoundHResult or PathNotFoundHResult;

    /// <summary>The components of <paramref name="path"/> after its first <paramref name="start"/> characters.</summary>
    internal static string[] Names(string path, int start) =>
        start >= path.Length ? [] : path[start..].Split('\\', StringSplitOptions.RemoveEmptyEntries);

    private const int NotFoundHResult = unchecked((int)0x80070002);
    private const int PathNotFoundHResult = unchecked((int)0x80070003);

    // Each junction followed counts, including junctions inside junction targets; the walk stops well
    // before the system's own limit of 63 reparse points per open.
    private const int MaxJunctions = 31;

    // A source path has passed FullPathRefusal: it starts with X:\ and has no further colon.
    private const int DriveRootLength = 3;
    private const string ExtendedPrefix = @"\\?\";
    private const int ExtendedDriveRootLength = 7;
    private const string DevicePrefix = @"\Device\";

    private sealed class WalkState(List<SafeFileHandle> walked, InputHooks? hooks)
    {
        public List<SafeFileHandle> Walked { get; } = walked;

        public InputHooks? Hooks { get; } = hooks;

        public int Junctions { get; set; }
    }

    /// <summary>
    /// Checks a drive or volume before anything on it is opened: it must be a local drive type, and its DOS
    /// device name must stand for a volume device, not for a folder (<c>subst</c>) or a network share.
    /// <paramref name="device"/> is the device it stands for.
    /// </summary>
    private static string? DriveRefusal(string typeRoot, string dosName, string shown, out string? device)
    {
        device = null;
        if (!NativeFile.IsLocalDrive(typeRoot))
        {
            return $"is on a drive that is not a local disk ({shown}); copy the file to a local drive first.";
        }

        device = NativeFile.DosDeviceTarget(dosName);
        if (!IsVolumeDevice(device))
        {
            return $"is on {shown}, which is not a local volume but stands for {device ?? "nothing"} "
                + "(a subst or DefineDosDevice drive is never followed); use the real path instead.";
        }

        return null;
    }

    /// <summary>
    /// Opens the root of an extended path (<c>\\?\X:\</c> or <c>\\?\Volume{GUID}\</c>, <paramref name="rootLength"/>
    /// characters) after <see cref="DriveRefusal"/>, and checks that the opened root is the root of the volume device
    /// the name stood for, so a drive letter redefined in the meantime is caught.
    /// </summary>
    private static string? OpenRoot(string extendedPath, int rootLength, WalkState state, out SafeFileHandle? root)
    {
        root = null;
        var rootPath = extendedPath[..rootLength];
        var isDrive = rootLength == ExtendedDriveRootLength;
        var dosName = isDrive ? extendedPath[4..6] : extendedPath[4..(rootLength - 1)];
        var typeRoot = isDrive ? extendedPath[4..7] : rootPath;
        var refusal = DriveRefusal(typeRoot, dosName, typeRoot, out var device);
        if (refusal is not null)
        {
            return refusal;
        }

        var handle = NativeFile.OpenEntryWithoutFollowing(rootPath);
        state.Walked.Add(handle);
        var opened = NativeFile.FinalNtPath(handle);
        if (!string.Equals(opened, device + "\\", StringComparison.OrdinalIgnoreCase))
        {
            return $"is on {typeRoot}, whose root opened as {opened} instead of {device}\\; use the real path instead.";
        }

        root = handle;
        return null;
    }

    /// <summary>Walks a source path (<c>X:\...</c>) from its drive root.</summary>
    private static string? WalkLocal(string localPath, WalkState state, bool openLastForReading, out SafeFileHandle? input)
    {
        input = null;
        var refusal = OpenRoot(ExtendedPrefix + localPath, ExtendedDriveRootLength, state, out var root);
        return refusal ?? WalkBelow(
            root!, localPath[..DriveRootLength], Names(localPath, DriveRootLength), state, openLastForReading, out input, out _);
    }

    /// <summary>
    /// Walks <paramref name="names"/> below the open folder <paramref name="folder"/> (shown as
    /// <paramref name="shownFolder"/>, ending in a separator). Each name is opened relative to the handle of the
    /// folder reached before it, without following it, and its reparse tag is read: a symbolic link is refused, a
    /// junction is followed by walking its target from that target's root, and the walk continues below the
    /// target's handle. All walked handles go to the state's list. With <paramref name="openLastForReading"/> the
    /// last name is opened for reading instead and returned in <paramref name="input"/>; otherwise
    /// <paramref name="reached"/> is the (walked) handle of the folder the last name stands for.
    /// </summary>
    private static string? WalkBelow(
        SafeFileHandle folder,
        string shownFolder,
        IReadOnlyList<string> names,
        WalkState state,
        bool openLastForReading,
        out SafeFileHandle? input,
        out SafeFileHandle reached)
    {
        input = null;
        var current = folder;
        reached = folder;
        var shown = shownFolder;
        for (var i = 0; i < names.Count; i++)
        {
            var name = names[i];
            shown = (shown.EndsWith('\\') ? shown : shown + "\\") + name;
            if (openLastForReading && i == names.Count - 1)
            {
                return OpenInput(current, name, shown, state, out input);
            }

            var entry = NativeFile.OpenChildWithoutFollowing(current, name);
            state.Walked.Add(entry);
            var tag = NativeFile.EntryInfo(entry).Tag;
            if (tag is null)
            {
                current = entry;
                continue;
            }

            var refusal = LinkTagRefusal(tag.Value, shown);
            if (refusal is not null)
            {
                return refusal;
            }

            if (tag == NativeFile.ReparseTagMountPoint)
            {
                refusal = FollowJunction(entry, shown, state, out var target);
                if (refusal is not null)
                {
                    return refusal;
                }

                current = target!;
                continue;
            }

            // Any other reparse point (cloud placeholder, deduplication, compression) holds the entry's own data
            // and names no other location.
            current = entry;
        }

        reached = current;
        return null;
    }

    /// <summary>The refusal for a symbolic link or an unsupported name-surrogate link; junctions and data reparse points pass.</summary>
    private static string? LinkTagRefusal(uint tag, string shown)
    {
        if (tag == NativeFile.ReparseTagSymlink)
        {
            return $"passes through a symbolic link ({shown}); symbolic links are refused because one can "
                + "lead to a network share. Use the real path, or a junction to a local folder, instead.";
        }

        if (tag != NativeFile.ReparseTagMountPoint && (tag & NativeFile.ReparseTagNameSurrogateBit) != 0)
        {
            return $"passes through a link of an unsupported kind (reparse tag 0x{tag:X8}) at {shown}.";
        }

        return null;
    }

    /// <summary>
    /// Reads an open junction's target once, checks it, and walks it from its root; <paramref name="target"/> is
    /// the handle of the folder the junction stands for. The junction's name is never resolved again, so
    /// retargeting it afterwards changes nothing.
    /// </summary>
    private static string? FollowJunction(SafeFileHandle junction, string shown, WalkState state, out SafeFileHandle? target)
    {
        target = null;
        if (++state.Junctions > MaxJunctions)
        {
            return $"passes through more than {MaxJunctions} junctions.";
        }

        var substituteName = NativeFile.MountPointSubstituteName(junction);
        state.Hooks?.AfterJunctionRead?.Invoke(shown);
        var resolved = JunctionTarget(substituteName);
        if (resolved is null)
        {
            return $"passes through a junction ({shown}) whose target is not a plain path to a folder on a local drive or volume.";
        }

        var (path, rootLength) = resolved.Value;
        var refusal = OpenRoot(path, rootLength, state, out var root);
        if (refusal is not null)
        {
            return refusal;
        }

        // A drive target is shown as X:\..., a volume target in its \\?\ form.
        var shownRoot = rootLength == ExtendedDriveRootLength ? path[4..7] : path[..rootLength];
        refusal = WalkBelow(root!, shownRoot, Names(path, rootLength), state, openLastForReading: false, out _, out var reached);
        if (refusal is not null)
        {
            return refusal;
        }

        target = reached;
        return null;
    }

    /// <summary>
    /// Opens the input <paramref name="name"/> relative to its folder's handle for reading, without following it,
    /// and checks what it is. A reparse point that holds the file's own data is opened a second time through the
    /// first handle (<see cref="NativeFile.ReopenForReading"/>), so its file system filter supplies the data and no
    /// name is resolved again; that handle must name the same file and the reparse tag must be unchanged. A
    /// reparse point swapped for a symbolic link in between is never followed: the reopen fails and the input is
    /// refused. Every handle opened here is closed on every path that does not return it.
    /// </summary>
    private static string? OpenInput(SafeFileHandle folder, string name, string shown, WalkState state, out SafeFileHandle? input)
    {
        input = null;
        var handle = NativeFile.OpenChildForReading(folder, name);
        SafeFileHandle? followed = null;
        try
        {
            var (isDirectory, tag) = NativeFile.EntryInfo(handle);
            if (tag is not null)
            {
                var refusal = LinkTagRefusal(tag.Value, shown);
                if (refusal is not null)
                {
                    return refusal;
                }

                if (tag == NativeFile.ReparseTagMountPoint)
                {
                    return $"is a junction ({shown}), not a file.";
                }
            }

            if (isDirectory)
            {
                return $"is a folder ({shown}), not a file.";
            }

            if (tag is null)
            {
                input = handle;
                handle = null;
                return null;
            }

            state.Hooks?.BeforeDataReopen?.Invoke(shown);
            try
            {
                followed = NativeFile.ReopenForReading(handle);
            }
            catch (IOException exception)
            {
                if (NativeFile.EntryInfo(handle).Tag == tag)
                {
                    throw;
                }

                return $"changed while it was opened ({shown}): its reparse point was replaced ({exception.Message}); pack again.";
            }

            var readIdentity = state.Hooks?.ReadIdentity ?? NativeFile.Identity;
            if (readIdentity(followed) != readIdentity(handle) || NativeFile.EntryInfo(handle).Tag != tag)
            {
                return $"changed while it was opened ({shown}); pack again.";
            }

            state.Walked.Add(handle);
            handle = null;
            input = followed;
            followed = null;
            return null;
        }
        finally
        {
            followed?.Dispose();
            handle?.Dispose();
        }
    }

    private static bool IsSeparator(char value) => value is '\\' or '/';
}
