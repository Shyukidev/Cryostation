using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using Launcher.Catalog;
using Launcher.Core.Installations;

namespace Launcher.Installers;

/// <summary>Helpers for plugin-relative paths, which use <c>/</c> and are already validated.</summary>
internal static class RelativePaths
{
    public static string Parent(string path)
    {
        var separator = path.LastIndexOf('/');
        return separator < 0 ? string.Empty : path[..separator];
    }

    public static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];

    public static string Key(string path) => path.Length == 0 ? string.Empty : PackagePath.CollisionKey(path);

    public static int Depth(string path) => path.Count(character => character == '/');

    /// <summary>The path's proper ancestors, shallowest first, excluding the root.</summary>
    public static IEnumerable<string> Ancestors(string path)
    {
        for (var index = path.IndexOf('/'); index >= 0; index = path.IndexOf('/', index + 1))
        {
            yield return path[..index];
        }
    }

    public static bool IsUnder(string path, string directory) =>
        Key(path).StartsWith(Key(directory) + "/", StringComparison.Ordinal);
}

/// <summary>
/// Mod paths inside the held <c>BepInEx</c> folder (ADR 0015, section 5). Records and the journal
/// keep a path with its base; the planner, the transactions and the resolver address it as a
/// <em>located</em> path below <c>BepInEx</c>: a plugins path as <c>plugins/&lt;path&gt;</c>, a
/// <c>bepinex</c> path (always in <c>patchers</c>) as stored. The two bases never map to the same
/// located path, so the collision key of a located path compares <c>(base, path)</c> pairs.
/// Located paths are built only from validated parts and are never re-validated against the package
/// path limits (they can be one component and nine characters longer).
/// </summary>
internal static class ModLayout
{
    public const string PluginsFolder = "plugins";
    public const string PatchersFolder = "patchers";

    private const string PluginsPrefix = PluginsFolder + "/";
    private const string PatchersPrefix = PatchersFolder + "/";

    /// <summary>
    /// The located path of a recorded path. A plugins path must not be empty; a <c>bepinex</c> path
    /// must be <c>patchers</c> or start with <c>patchers/</c> (ordinal). Anything else is refused,
    /// never guessed.
    /// </summary>
    public static string Locate(InstallationPathBase pathBase, string path) => pathBase switch
    {
        InstallationPathBase.Plugins when path.Length > 0 => PluginsPrefix + path,
        InstallationPathBase.BepInEx when IsPatchersPath(path) => path,
        _ => throw new InvalidDataException("A mod path has an unsupported base.")
    };

    public static string Locate(OwnedFile file) => Locate(file.Base, file.Path);

    public static string Locate(CreatedDirectory directory) => Locate(directory.Base, directory.Path);

    /// <summary>
    /// The located path of a package file, by its declared root. Each root is handled explicitly: a
    /// <c>patchers</c> file is never resolved below <c>plugins</c>, and an unknown root is refused.
    /// </summary>
    public static string Locate(UmodFile file) => file.Root switch
    {
        UmodFileRoot.Plugins => PluginsPrefix + file.Destination,
        UmodFileRoot.Patchers => PatchersPrefix + file.Destination,
        _ => throw new InstallationRejectedException("The package declares a file root that the installer does not support.")
    };

    /// <summary>The base and base-relative path that the records and the journal keep for a located path.</summary>
    public static (InstallationPathBase Base, string Path) Unlocate(string located) =>
        located.StartsWith(PluginsPrefix, StringComparison.Ordinal) ? (InstallationPathBase.Plugins, located[PluginsPrefix.Length..])
        : IsPatchersPath(located) ? (InstallationPathBase.BepInEx, located)
        : throw new InvalidOperationException("A located mod path is outside the plugins and patchers folders.");

    public static bool IsPatchersPath(string path) =>
        string.Equals(path, PatchersFolder, StringComparison.Ordinal) || path.StartsWith(PatchersPrefix, StringComparison.Ordinal);

    /// <summary>A mod's own patcher folder: <c>patchers/&lt;modId&gt;</c>, exactly one level below <c>patchers</c>.</summary>
    public static bool IsModPatcherFolder(string located) =>
        located.StartsWith(PatchersPrefix, StringComparison.Ordinal) && RelativePaths.Depth(located) == 1;
}

/// <summary>
/// Held directory handles below a root, keyed by collision key. Every directory is opened
/// through its held parent, so no ancestor can be swapped while held. A borrowed handle (for a mod
/// layout, <c>plugins</c> held by <see cref="BepInExPluginDirectory"/>) is returned for its path but
/// is never released or disposed here.
/// </summary>
internal sealed class DirectoryHandles(ISecureDirectory root) : IDisposable
{
    private readonly Dictionary<string, ISecureDirectory> _handles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ISecureDirectory> _borrowed = new(StringComparer.Ordinal);

    /// <summary>
    /// The handles of a mod operation: rooted at the held <c>BepInEx</c> folder, with the held
    /// <c>plugins</c> handle borrowed, so located paths (<see cref="ModLayout"/>) resolve through it.
    /// </summary>
    public static DirectoryHandles ForMods(BepInExPluginDirectory layout)
    {
        var handles = new DirectoryHandles(layout.BepInEx);
        handles._borrowed.Add(RelativePaths.Key(ModLayout.PluginsFolder), layout.Plugins);
        return handles;
    }

    /// <summary>Opens an existing directory; <see langword="null"/> when a component is missing.</summary>
    public ISecureDirectory? Open(string path)
    {
        if (path.Length == 0)
        {
            return root;
        }

        var key = RelativePaths.Key(path);
        if (_borrowed.TryGetValue(key, out var borrowed) || _handles.TryGetValue(key, out borrowed))
        {
            return borrowed;
        }

        var parent = Open(RelativePaths.Parent(path));
        if (parent is null)
        {
            return null;
        }

        ISecureDirectory handle;
        try
        {
            handle = parent.OpenDirectory(RelativePaths.Name(path));
        }
        catch (InstallationFileSystemException exception) when (exception.Kind == FileSystemErrorKind.NotFound)
        {
            return null;
        }

        _handles.Add(key, handle);
        return handle;
    }

    public ISecureDirectory Get(string path) =>
        Open(path) ?? throw new InstallationFileSystemException(FileSystemErrorKind.NotFound, "A planned directory is missing.");

    public void Add(string path, ISecureDirectory handle) => _handles.Add(RelativePaths.Key(path), handle);

    /// <summary>Closes the handles of a directory and its descendants so it can be removed; borrowed handles stay open.</summary>
    public void Release(string path)
    {
        var key = RelativePaths.Key(path);
        foreach (var held in _handles.Keys.Where(candidate => candidate == key || candidate.StartsWith(key + "/", StringComparison.Ordinal)).ToArray())
        {
            _handles[held].Dispose();
            _handles.Remove(held);
        }
    }

    public void Dispose()
    {
        foreach (var handle in _handles.Values)
        {
            handle.Dispose();
        }

        _handles.Clear();
        _borrowed.Clear();
    }
}

/// <summary>
/// A verified plan: journaled operations plus the held handles that keep the verified
/// state from changing until the transaction finishes. A mod plan (<see cref="IsModLayout"/>) is
/// rooted at the held <c>BepInEx</c> folder and addresses located paths (<see cref="ModLayout"/>);
/// the loader's plan is rooted at the game folder and uses its paths as they are.
/// </summary>
internal sealed class InstallationPlan : IDisposable
{
    public InstallationPlan(ISecureDirectory root)
    {
        Directories = new DirectoryHandles(root);
    }

    public InstallationPlan(BepInExPluginDirectory layout)
    {
        Directories = DirectoryHandles.ForMods(layout);
        IsModLayout = true;
    }

    public DirectoryHandles Directories { get; }

    /// <summary>True for a mod plan, whose directory paths are located paths below <c>BepInEx</c>.</summary>
    public bool IsModLayout { get; }

    public List<InstallationOperation> Operations { get; } = [];

    public List<InstallationConflict> Conflicts { get; } = [];

    /// <summary>Verified owned files to move into the backup area, by operation sequence.</summary>
    public Dictionary<int, ISecureFile> Backups { get; } = [];

    /// <summary>Original files retained outside the target until a matching uninstall.</summary>
    public Dictionary<int, ISecureFile> Restores { get; } = [];

    /// <summary>Package files to stage, by operation sequence.</summary>
    public Dictionary<int, UmodFile> Placements { get; } = [];

    /// <summary>Owned files that stay in place with unchanged content and ownership.</summary>
    public List<OwnedFile> Kept { get; } = [];

    /// <summary>Kept files stay open so they cannot change before the commit.</summary>
    public List<ISecureFile> KeptHandles { get; } = [];

    /// <summary>
    /// Repair path only: owned files that were provably absent when the uninstall was planned.
    /// No operation exists for them; the uninstall's commit releases their ownership records,
    /// after their absence has been proved once more against the directories that are still held.
    /// </summary>
    public List<OwnedFile> ReleasedAbsent { get; } = [];

    /// <summary>
    /// ADR 0015, O6: other <c>.dll</c> files and links below <c>BepInEx\patchers</c> that no record lists,
    /// counted when a planned package has a preloader patcher. They do not block.
    /// </summary>
    public int UnmanagedPatcherEntries { get; set; }

    /// <summary>
    /// ADR 0015, section 8 (q81 L1): the fixed message with which the check of <c>BepInEx\patchers</c>
    /// refused the change while the plan already had conflicts, so that the refusal was not thrown.
    /// A caller that drops some conflicts (the advance check drops those at the mod's own paths)
    /// must still refuse with this message; <see cref="UnmanagedPatcherEntries"/> is incomplete then.
    /// </summary>
    public string? ListingRefusal { get; set; }

    /// <summary>Where an operation's path is below this plan's root.</summary>
    public string Locate(InstallationOperation operation) => Locate(operation.Base, operation.Path);

    public string Locate(InstallationPathBase pathBase, string path) =>
        IsModLayout ? ModLayout.Locate(pathBase, path)
        : pathBase == InstallationPathBase.Plugins ? path
        : throw new InvalidDataException("A loader path has an unsupported base.");

    /// <summary>The base and path that the journal keeps for a path below this plan's root.</summary>
    public (InstallationPathBase Base, string Path) Unlocate(string path) =>
        IsModLayout ? ModLayout.Unlocate(path) : (InstallationPathBase.Plugins, path);

    /// <summary>The located path of a package file of this plan.</summary>
    public string Locate(UmodFile file) => IsModLayout ? ModLayout.Locate(file) : file.Destination;

    public void Dispose()
    {
        foreach (var file in Backups.Values.Concat(Restores.Values).Concat(KeptHandles))
        {
            file.Dispose();
        }

        Directories.Dispose();
    }
}

/// <summary>One entry of a batch plan; <see cref="Manifest"/> is null only for a removal.</summary>
internal sealed record BatchPlanEntry(ModBatchEntryRole Role, string ModId, UmodManifest? Manifest);

internal static class InstallationPlanner
{
    /// <summary>ADR 0015, O5/O6: at most this many entries are read below <c>BepInEx\patchers</c>.</summary>
    internal const int MaxPatcherListingEntries = 4096;

    /// <summary>ADR 0015, O5/O6: folders below <c>BepInEx\patchers</c> are listed at most this deep.</summary>
    internal const int MaxPatcherListingDepth = 16;

    private const int BufferSize = 81920;
    private const string DllExtension = ".dll";

    /// <summary>
    /// ADR 0015, O5/O6 (q81 L2): whether BepInEx 5 may load a file of this name as a patcher.
    /// Its <c>Directory.GetFiles(dir, "*.dll", AllDirectories)</c> also matches 8.3 short names, so
    /// <c>Foo.dllx</c> (short name <c>FOO~1.DLL</c>) is loaded too. A short name's extension is the
    /// first three characters of the long extension (after the last dot) with spaces left out and
    /// characters outside the OEM code page replaced; so a name counts when the first three of those
    /// characters are each the matching letter of <c>dll</c> (ASCII case-insensitive) or a non-ASCII
    /// character, which the conversion might map to one. Short names themselves are not read: they
    /// can be missing on one volume and generated or changed later, and Cryostation never relies on them.
    /// </summary>
    internal static bool IsLoadablePatcherName(string name)
    {
        var dot = name.LastIndexOf('.');
        if (dot < 0)
        {
            return false;
        }

        var matched = 0;
        foreach (var character in name.AsSpan(dot + 1))
        {
            if (character == ' ')
            {
                continue;
            }

            if (Ascii.IsValid(character) && char.ToLowerInvariant(character) != DllExtension[matched + 1])
            {
                return false;
            }

            if (++matched == 3)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The name a listed or planned file is compared by for O5: a loadable patcher name
    /// (<see cref="IsLoadablePatcherName"/>) as its stem plus <c>.dll</c>, so a user's
    /// <c>Foo.dll_old</c> is the same patcher as a planned <c>Foo.dll</c>; any other name as it is.
    /// Compared ASCII case-insensitively.
    /// </summary>
    internal static string PatcherNameKey(string name) =>
        IsLoadablePatcherName(name) ? string.Concat(name.AsSpan(0, name.LastIndexOf('.')), DllExtension) : name;

    /// <summary>
    /// Installs or updates one mod (ADR 0006; ADR 0015 for <c>patchers</c> files). Every path is a
    /// located path below the held <c>BepInEx</c> folder, chosen explicitly by each file's root.
    /// <paramref name="leaving"/> is used only by the advance check: the mod's own recorded files,
    /// which the check leaves out of <paramref name="state"/> because the uninstall removes them first.
    /// </summary>
    public static InstallationPlan PlanInstall(
        BepInExPluginDirectory layout,
        InstallationTargetState state,
        string modId,
        UmodManifest manifest,
        CancellationToken cancellationToken,
        IReadOnlyCollection<OwnedFile>? leaving = null)
    {
        var files = manifest.Files.Select(file => (File: file, Located: ModLayout.Locate(file))).ToList();
        var fileKeys = files.Select(item => RelativePaths.Key(item.Located)).ToHashSet(StringComparer.Ordinal);
        if (files.Any(item => RelativePaths.Ancestors(item.Located).Any(ancestor => fileKeys.Contains(RelativePaths.Key(ancestor)))))
        {
            throw new InstallationRejectedException("The package declares a file at a path that it also uses as a directory.");
        }

        var plan = new InstallationPlan(layout);
        try
        {
            var owned = state.Files.ToDictionary(file => RelativePaths.Key(ModLayout.Locate(file)), StringComparer.Ordinal);
            var blocked = new HashSet<string>(StringComparer.Ordinal);
            var missing = new HashSet<string>(StringComparer.Ordinal);
            var creates = new List<string>();
            var directories = files
                .SelectMany(item => RelativePaths.Ancestors(item.Located))
                .DistinctBy(RelativePaths.Key, StringComparer.Ordinal)
                .OrderBy(RelativePaths.Depth)
                .ThenBy(RelativePaths.Key, StringComparer.Ordinal);
            foreach (var directory in directories)
            {
                var parentKey = RelativePaths.Key(RelativePaths.Parent(directory));
                if (blocked.Contains(parentKey))
                {
                    blocked.Add(RelativePaths.Key(directory));
                    continue;
                }

                var conflictCount = plan.Conflicts.Count;
                var opened = missing.Contains(parentKey) ? null : OpenDirectory(plan, directory);
                if (opened is null)
                {
                    if (plan.Conflicts.Count > conflictCount)
                    {
                        blocked.Add(RelativePaths.Key(directory));
                        continue;
                    }

                    missing.Add(RelativePaths.Key(directory));
                    creates.Add(directory);
                }
                else if (!IsUsablePatcherFolder(state, directory, opened))
                {
                    plan.Conflicts.Add(new InstallationConflict(directory, InstallationConflictKind.UnmanagedPatcherFolder));
                    blocked.Add(RelativePaths.Key(directory));
                }
            }

            var backups = new List<(OwnedFile Owner, ISecureFile Handle)>();
            var places = new List<UmodFile>();
            foreach (var (file, located) in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var key = RelativePaths.Key(located);
                var parent = RelativePaths.Parent(located);
                if (blocked.Contains(RelativePaths.Key(parent)))
                {
                    continue;
                }

                if (owned.TryGetValue(key, out var owner))
                {
                    if (owner.ModId != modId)
                    {
                        plan.Conflicts.Add(new InstallationConflict(located, InstallationConflictKind.OwnedByOtherMod, owner.ModId));
                        continue;
                    }

                    var handle = VerifyOwnedFile(plan, owner, cancellationToken);
                    if (handle is null)
                    {
                        continue;
                    }

                    if (owner.Sha256 == file.Sha256 && owner.SizeBytes == file.SizeBytes)
                    {
                        plan.Kept.Add(owner);
                        plan.KeptHandles.Add(handle);
                        continue;
                    }

                    backups.Add((owner, handle));
                    places.Add(file);
                    continue;
                }

                if (!missing.Contains(RelativePaths.Key(parent)))
                {
                    var entry = plan.Directories.Get(parent).Inspect(RelativePaths.Name(located));
                    if (entry is not null)
                    {
                        plan.Conflicts.Add(new InstallationConflict(
                            located,
                            entry.IsReparsePoint ? InstallationConflictKind.ReparsePoint
                                : entry.Kind == FileSystemEntryKind.Directory ? InstallationConflictKind.UnexpectedDirectory
                                : InstallationConflictKind.UnmanagedFile));
                        continue;
                    }
                }

                places.Add(file);
            }

            foreach (var owner in state.Files.Where(file => file.ModId == modId && !fileKeys.Contains(RelativePaths.Key(ModLayout.Locate(file)))))
            {
                var handle = VerifyOwnedFile(plan, owner, cancellationToken);
                if (handle is not null)
                {
                    backups.Add((owner, handle));
                }
            }

            // The plan owns every held handle before the listing, which may refuse by throwing.
            AddOperations(plan, creates, backups, places);
            CheckPatchersFolder(
                plan,
                state.Files,
                files.Where(item => item.File.Root == UmodFileRoot.Patchers).Select(item => (modId, item.Located)).ToList(),
                leaving ?? [],
                blocked,
                missing,
                inBatch: false);
            RootConflicts(plan);
            return plan;
        }
        catch
        {
            plan.Dispose();
            throw;
        }
    }

    /// <summary>
    /// A normal uninstall with the strict rules: a missing owned file is a
    /// <see cref="InstallationConflictKind.MissingOwnedFile"/> conflict. The repair-path exception
    /// of ADR 0006 exists only for a batch repair entry (<see cref="PlanBatch"/>, ADR 0013 phase 2).
    /// </summary>
    public static InstallationPlan PlanUninstall(
        BepInExPluginDirectory layout,
        InstallationTargetState state,
        string modId,
        CancellationToken cancellationToken)
    {
        var plan = new InstallationPlan(layout);
        try
        {
            var backups = CollectUninstall(plan, state, modId, cancellationToken, releaseAbsentFiles: false);
            AddOperations(plan, [], backups, []);
            RootConflicts(plan);
            return plan;
        }
        catch
        {
            plan.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The uninstall rules for one mod, into an existing plan: every owned file is proven
    /// unchanged and held for its backup. <paramref name="releaseAbsentFiles"/> is the repair-only
    /// rule of ADR 0006 (an owned file that is provably absent gets no operation instead of a
    /// <see cref="InstallationConflictKind.MissingOwnedFile"/> conflict; every file that exists in
    /// any form is checked exactly as without it); a batch passes it only for a repair entry.
    /// </summary>
    private static List<(OwnedFile Owner, ISecureFile Handle)> CollectUninstall(
        InstallationPlan plan,
        InstallationTargetState state,
        string modId,
        CancellationToken cancellationToken,
        bool releaseAbsentFiles)
    {
        var backups = new List<(OwnedFile Owner, ISecureFile Handle)>();
        foreach (var owner in state.Files.Where(file => file.ModId == modId))
        {
            if (releaseAbsentFiles && IsProvablyAbsent(plan, ModLayout.Locate(owner)))
            {
                // Nothing is there, so nothing is moved or deleted for this file.
                plan.ReleasedAbsent.Add(owner);
                continue;
            }

            var handle = VerifyOwnedFile(plan, owner, cancellationToken);
            if (handle is not null)
            {
                backups.Add((owner, handle));
            }
        }

        return backups;
    }

    /// <summary>
    /// The combined plan of a batch (ADR 0013): every entry's moved-away files proven and held,
    /// every destination checked against the records, the folder and the batch itself, the
    /// directories opened once and held, and the operations of every entry in one sequence (all
    /// directory creations, then all backups, then all placements). Any conflict in any entry is
    /// reported in <see cref="InstallationPlan.Conflicts"/> with the entry it was found for; the
    /// caller then refuses the whole batch before anything is journaled. Destinations are compared
    /// as located paths, that is by <c>(root, key)</c> (ADR 0015).
    /// </summary>
    public static InstallationPlan PlanBatch(
        BepInExPluginDirectory layout,
        InstallationTargetState state,
        IReadOnlyList<BatchPlanEntry> entries,
        CancellationToken cancellationToken)
    {
        foreach (var entry in entries.Where(entry => entry.Manifest is not null))
        {
            var located = entry.Manifest!.Files.Select(ModLayout.Locate).ToList();
            var keys = located.Select(RelativePaths.Key).ToHashSet(StringComparer.Ordinal);
            if (located.Any(path => RelativePaths.Ancestors(path).Any(ancestor => keys.Contains(RelativePaths.Key(ancestor)))))
            {
                throw new InstallationRejectedException("A package declares a file at a path that it also uses as a directory.");
            }
        }

        var plan = new InstallationPlan(layout);
        try
        {
            var owned = state.Files.ToDictionary(file => RelativePaths.Key(ModLayout.Locate(file)), StringComparer.Ordinal);
            var backups = new List<(string ModId, OwnedFile Owner, ISecureFile Handle)>();
            var freed = new HashSet<string>(StringComparer.Ordinal);
            var kept = new HashSet<string>(StringComparer.Ordinal);

            // 1. Everything the batch moves away, proven unchanged and held, exactly as today.
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var conflictCount = plan.Conflicts.Count;
                switch (entry.Role)
                {
                    case ModBatchEntryRole.Remove:
                    case ModBatchEntryRole.Repair:
                        foreach (var (owner, handle) in CollectUninstall(
                            plan,
                            state,
                            entry.ModId,
                            cancellationToken,
                            releaseAbsentFiles: entry.Role == ModBatchEntryRole.Repair))
                        {
                            backups.Add((entry.ModId, owner, handle));
                            freed.Add(RelativePaths.Key(ModLayout.Locate(owner)));
                        }

                        break;

                    case ModBatchEntryRole.Change:
                    {
                        var next = entry.Manifest!.Files.ToDictionary(file => RelativePaths.Key(ModLayout.Locate(file)), StringComparer.Ordinal);
                        foreach (var owner in state.Files.Where(file => file.ModId == entry.ModId))
                        {
                            var handle = VerifyOwnedFile(plan, owner, cancellationToken);
                            if (handle is null)
                            {
                                continue;
                            }

                            var key = RelativePaths.Key(ModLayout.Locate(owner));
                            if (next.TryGetValue(key, out var file) && owner.Sha256 == file.Sha256 && owner.SizeBytes == file.SizeBytes)
                            {
                                plan.Kept.Add(owner);
                                plan.KeptHandles.Add(handle);
                                kept.Add(key);
                                continue;
                            }

                            backups.Add((entry.ModId, owner, handle));
                            freed.Add(key);
                        }

                        break;
                    }
                }

                TagConflicts(plan, conflictCount, entry.ModId);
            }

            var released = plan.ReleasedAbsent.Select(owner => RelativePaths.Key(ModLayout.Locate(owner))).ToHashSet(StringComparer.Ordinal);

            // 2. Destinations of every installing entry, against each other first.
            var destinations = entries
                .Where(entry => entry.Manifest is not null)
                .SelectMany(entry => entry.Manifest!.Files.Select(file => (Entry: entry, File: file, Located: ModLayout.Locate(file))))
                .ToList();
            var placers = destinations
                .GroupBy(item => RelativePaths.Key(item.Located), StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Select(item => item.Entry.ModId).Distinct(StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
            var refused = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (entry, _, located) in destinations)
            {
                var key = RelativePaths.Key(located);
                if (placers[key].Count > 1)
                {
                    plan.Conflicts.Add(new InstallationConflict(
                        located,
                        InstallationConflictKind.DuplicateDestinationInBatch,
                        placers[key].First(modId => modId != entry.ModId),
                        entry.ModId));
                    refused.Add(key);
                    continue;
                }

                // A file of one entry where another entry needs a directory (owner decision O9).
                if (RelativePaths.Ancestors(located).Any(ancestor => placers.ContainsKey(RelativePaths.Key(ancestor))))
                {
                    plan.Conflicts.Add(new InstallationConflict(located, InstallationConflictKind.PathKindChangeInBatch, null, entry.ModId));
                    refused.Add(key);
                }
            }

            // Directories: each opened once and held, or planned once for the whole batch.
            var blocked = new HashSet<string>(StringComparer.Ordinal);
            var missing = new HashSet<string>(StringComparer.Ordinal);
            var creates = new List<(string ModId, string Path)>();
            var directories = destinations
                .SelectMany(item => RelativePaths.Ancestors(item.Located).Select(ancestor => (item.Entry.ModId, Path: ancestor)))
                .DistinctBy(item => RelativePaths.Key(item.Path), StringComparer.Ordinal)
                .OrderBy(item => RelativePaths.Depth(item.Path))
                .ThenBy(item => RelativePaths.Key(item.Path), StringComparer.Ordinal)
                .ToList();
            foreach (var (modId, directory) in directories)
            {
                var key = RelativePaths.Key(directory);
                var parentKey = RelativePaths.Key(RelativePaths.Parent(directory));
                if (blocked.Contains(parentKey))
                {
                    blocked.Add(key);
                    continue;
                }

                if (freed.Contains(key) || released.Contains(key))
                {
                    // An owned file that this batch removes, where another entry needs a directory (O9).
                    plan.Conflicts.Add(new InstallationConflict(directory, InstallationConflictKind.PathKindChangeInBatch, owned[key].ModId, modId));
                    blocked.Add(key);
                    continue;
                }

                var conflictCount = plan.Conflicts.Count;
                var opened = missing.Contains(parentKey) ? null : OpenDirectory(plan, directory);
                if (opened is null)
                {
                    if (plan.Conflicts.Count > conflictCount)
                    {
                        TagConflicts(plan, conflictCount, modId);
                        blocked.Add(key);
                        continue;
                    }

                    missing.Add(key);
                    creates.Add((modId, directory));
                }
                else if (!IsUsablePatcherFolder(state, directory, opened))
                {
                    plan.Conflicts.Add(new InstallationConflict(directory, InstallationConflictKind.UnmanagedPatcherFolder, null, modId));
                    blocked.Add(key);
                }
            }

            var places = new List<(string ModId, UmodFile File)>();
            foreach (var (entry, file, located) in destinations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var key = RelativePaths.Key(located);
                var parent = RelativePaths.Parent(located);
                if (refused.Contains(key) || blocked.Contains(RelativePaths.Key(parent)))
                {
                    continue;
                }

                if (owned.TryGetValue(key, out var owner))
                {
                    if (owner.ModId == entry.ModId && kept.Contains(key))
                    {
                        continue;
                    }

                    // A currently owned destination is accepted only when this batch moves that
                    // file away first, or released it as absent for this very repair.
                    if (freed.Contains(key) || (released.Contains(key) && owner.ModId == entry.ModId))
                    {
                        places.Add((entry.ModId, file));
                        continue;
                    }

                    if (owner.ModId != entry.ModId)
                    {
                        plan.Conflicts.Add(new InstallationConflict(located, InstallationConflictKind.OwnedByOtherMod, owner.ModId, entry.ModId));
                    }

                    // An own file that could not be proven is already reported.
                    continue;
                }

                if (!missing.Contains(RelativePaths.Key(parent)))
                {
                    var found = plan.Directories.Get(parent).Inspect(RelativePaths.Name(located));
                    if (found is not null)
                    {
                        var kind = found.IsReparsePoint ? InstallationConflictKind.ReparsePoint
                            : found.Kind != FileSystemEntryKind.Directory ? InstallationConflictKind.UnmanagedFile
                            : freed.Concat(released).Any(path => path.StartsWith(key + "/", StringComparison.Ordinal))
                                ? InstallationConflictKind.PathKindChangeInBatch
                                : InstallationConflictKind.UnexpectedDirectory;
                        plan.Conflicts.Add(new InstallationConflict(located, kind, null, entry.ModId));
                        continue;
                    }
                }

                places.Add((entry.ModId, file));
            }

            // The plan owns every held handle before the listing, which may refuse by throwing.
            AddBatchOperations(plan, creates, backups, places);
            CheckPatchersFolder(
                plan,
                state.Files,
                destinations.Where(item => item.File.Root == UmodFileRoot.Patchers).Select(item => (item.Entry.ModId, item.Located)).ToList(),
                [],
                blocked,
                missing,
                inBatch: true);
            RootConflicts(plan);
            return plan;
        }
        catch
        {
            plan.Dispose();
            throw;
        }
    }

    /// <summary>
    /// ADR 0015, section 3 (O4): an existing <c>patchers/&lt;modId&gt;</c> is used only when the records
    /// list it as a folder Cryostation created for this target, with the identity of the folder that
    /// is there now. Every other existing directory, including <c>patchers</c> itself and the folders
    /// below <c>plugins</c>, is used as it is.
    /// </summary>
    private static bool IsUsablePatcherFolder(InstallationTargetState state, string located, ISecureDirectory opened) =>
        !ModLayout.IsModPatcherFolder(located)
        || state.Directories.Any(directory =>
            directory.Base == InstallationPathBase.BepInEx
            && string.Equals(RelativePaths.Key(directory.Path), RelativePaths.Key(located), StringComparison.Ordinal)
            && string.Equals(directory.ObjectId, opened.Id.ToString(), StringComparison.Ordinal));

    /// <summary>
    /// ADR 0015, section 8: when planned packages place preloader patchers, <c>BepInEx\patchers</c> is
    /// listed read-only through held, link-rejecting handles (bounded). A file of the same name as one
    /// of the planned patcher DLLs (ASCII case-insensitive) anywhere else below it is a
    /// <see cref="InstallationConflictKind.DuplicatePatcherElsewhere"/> conflict (O5), because BepInEx
    /// would load both; so is the same name twice among the planned files. Other <c>.dll</c> files and
    /// links that no record lists are counted (O6). Links are reported, never followed.
    /// </summary>
    /// <remarks>
    /// A listed entry is "not elsewhere" only when it is one of the objects this plan holds (a file it
    /// keeps or moves away), proven by its file ID and found at that object's own location compared
    /// ordinally; for the advance check, also a file the preceding uninstall removes, by its recorded
    /// file ID and location. Collision keys are never used for this: on a case-sensitive folder two
    /// entries with equal keys are two files that BepInEx loads. A name with a non-ASCII character is
    /// always elsewhere. A case-sensitive folder, or an entry that cannot be listed, inspected or
    /// opened, refuses the change (<see cref="InstallationRejectedException"/>); when the plan already
    /// has conflicts it is refused by them and they are reported instead, and the refusal is kept in
    /// <see cref="InstallationPlan.ListingRefusal"/> for a caller that drops conflicts (q81 L1). A
    /// missing <c>patchers</c> inside a case-sensitive <c>BepInEx</c> refuses the same way (q81).
    /// Names are compared by <see cref="PatcherNameKey"/>, so every file BepInEx may load counts (q81 L2).
    /// </remarks>
    /// <param name="planned">The located paths of every planned patcher file, with the mod that places it.</param>
    /// <param name="leaving">
    /// Advance check only: the mod's own recorded files, which the uninstall that precedes the
    /// installation removes; the plan does not hold them.
    /// </param>
    private static void CheckPatchersFolder(
        InstallationPlan plan,
        IReadOnlyList<OwnedFile> recorded,
        List<(string ModId, string Located)> planned,
        IReadOnlyCollection<OwnedFile> leaving,
        HashSet<string> blocked,
        HashSet<string> missing,
        bool inBatch)
    {
        if (planned.Count == 0)
        {
            return;
        }

        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (modId, located) in planned)
        {
            var name = PatcherNameKey(RelativePaths.Name(located));
            if (!names.TryAdd(name, modId))
            {
                plan.Conflicts.Add(new InstallationConflict(
                    located,
                    InstallationConflictKind.DuplicatePatcherElsewhere,
                    names[name],
                    inBatch ? modId : null));
            }
        }

        var patchersKey = RelativePaths.Key(ModLayout.PatchersFolder);
        if (blocked.Contains(patchersKey))
        {
            // A refused patchers entry is already a conflict.
            return;
        }

        List<(string Located, FileSystemEntry? Entry)> listed;
        try
        {
            if (missing.Contains(patchersKey))
            {
                // A missing folder has nothing in it; it would be created inside BepInEx and take over
                // BepInEx's letter-case handling, which the listing of every later change refuses.
                RequireCaseInsensitiveBepInEx(plan.Directories.Get(string.Empty));
                return;
            }

            listed = ListPatchers(plan.Directories.Get(ModLayout.PatchersFolder));
        }
        catch (InstallationRejectedException exception) when (plan.Conflicts.Count > 0)
        {
            // The plan is refused by its conflicts already; nothing is changed either way. The refusal
            // is kept, because a caller may drop conflicts (q81 L1).
            plan.ListingRefusal = exception.Message;
            return;
        }

        var held = HeldObjects(plan);
        var unmanaged = 0;
        foreach (var (located, entry) in listed)
        {
            var id = entry is { IsReparsePoint: false } ? entry.Id.ToString() : null;
            if (id is not null && Ascii.IsValid(located)
                && (held.Contains((id, located)) || leaving.Any(file => IsRecordedAt(file, id, located))))
            {
                continue;
            }

            var owner = id is null ? null : recorded.FirstOrDefault(file => IsRecordedAt(file, id, located));
            if (names.TryGetValue(PatcherNameKey(RelativePaths.Name(located)), out var placer))
            {
                // Reported even beside another conflict at an equal key: a caller may drop that one
                // (the advance check drops the mod's own files), never this.
                plan.Conflicts.Add(new InstallationConflict(
                    located,
                    InstallationConflictKind.DuplicatePatcherElsewhere,
                    owner?.ModId,
                    inBatch ? placer : null));
            }

            if (owner is null)
            {
                unmanaged++;
            }
        }

        plan.UnmanagedPatcherEntries = unmanaged;
    }

    /// <summary>
    /// A missing <c>patchers</c> is created inside the held <c>BepInEx</c> folder and takes over its
    /// letter-case handling; on a case-sensitive <c>BepInEx</c> the mod could be installed but never
    /// checked again, so the change is refused before anything is created (q81). A failed query
    /// refuses as well.
    /// </summary>
    private static void RequireCaseInsensitiveBepInEx(ISecureDirectory bepInEx)
    {
        bool caseSensitive;
        try
        {
            caseSensitive = bepInEx.IsCaseSensitive();
        }
        catch (InstallationFileSystemException)
        {
            throw new InstallationRejectedException(
                "The BepInEx folder could not be checked for how it treats letter case, so a folder for preloader patchers cannot be created safely; nothing was changed.");
        }

        if (caseSensitive)
        {
            throw new InstallationRejectedException(
                "The BepInEx folder treats letter case as significant, so preloader patchers placed in it could not be checked reliably; nothing was changed.");
        }
    }

    /// <summary>The file IDs and located paths of the files this plan holds: kept, and moved away.</summary>
    private static HashSet<(string Id, string Located)> HeldObjects(InstallationPlan plan)
    {
        var held = new HashSet<(string Id, string Located)>();
        for (var index = 0; index < plan.Kept.Count; index++)
        {
            held.Add((plan.KeptHandles[index].Describe().Id.ToString(), ModLayout.Locate(plan.Kept[index])));
        }

        foreach (var operation in plan.Operations.Where(operation => plan.Backups.ContainsKey(operation.Sequence)))
        {
            held.Add((plan.Backups[operation.Sequence].Describe().Id.ToString(), plan.Locate(operation)));
        }

        return held;
    }

    /// <summary>A record names this very file: the same file ID, at the same located path (ordinal).</summary>
    private static bool IsRecordedAt(OwnedFile file, string id, string located) =>
        string.Equals(file.ObjectId, id, StringComparison.Ordinal)
        && string.Equals(ModLayout.Locate(file), located, StringComparison.Ordinal);

    /// <summary>
    /// Every file BepInEx may load as a patcher (<see cref="IsLoadablePatcherName"/>) and every link
    /// below the held <c>patchers</c> handle, as located paths
    /// with what was inspected there (null for a folder that changed into a link or a file after it
    /// was inspected). Each folder is opened relative to its held parent; a link is never opened.
    /// More than <see cref="MaxPatcherListingEntries"/> entries, folders deeper than
    /// <see cref="MaxPatcherListingDepth"/>, a case-sensitive folder, or an entry that cannot be
    /// listed, inspected or opened refuse the operation, since the check could not be complete.
    /// </summary>
    private static List<(string Located, FileSystemEntry? Entry)> ListPatchers(ISecureDirectory patchers)
    {
        var found = new List<(string Located, FileSystemEntry? Entry)>();
        var opened = new List<ISecureDirectory>();
        var pending = new Stack<(ISecureDirectory Directory, string Located, int Depth)>();
        pending.Push((patchers, ModLayout.PatchersFolder, 0));
        var seen = 0;
        try
        {
            while (pending.Count > 0)
            {
                var (directory, located, depth) = pending.Pop();
                if (directory.IsCaseSensitive())
                {
                    // Two names that differ only in letter case would be two files BepInEx loads.
                    throw new InstallationRejectedException(
                        "BepInEx\\patchers or a folder in it treats letter case as significant, so other preloader patchers cannot be checked reliably; nothing was changed.");
                }

                var names = directory.ListNames(MaxPatcherListingEntries - seen);
                seen += names.Count;
                if (seen > MaxPatcherListingEntries)
                {
                    throw new InstallationRejectedException(
                        "BepInEx\\patchers holds too many entries to check for other preloader patchers; nothing was changed.");
                }

                foreach (var name in names)
                {
                    var path = located + "/" + name;
                    var entry = directory.Inspect(name);
                    if (entry is null)
                    {
                        continue;
                    }

                    if (entry.IsReparsePoint)
                    {
                        found.Add((path, entry));
                    }
                    else if (entry.Kind == FileSystemEntryKind.Directory)
                    {
                        if (depth + 1 > MaxPatcherListingDepth)
                        {
                            throw new InstallationRejectedException(
                                "BepInEx\\patchers is nested too deeply to check for other preloader patchers; nothing was changed.");
                        }

                        ISecureDirectory child;
                        try
                        {
                            child = directory.OpenDirectory(name);
                        }
                        catch (InstallationFileSystemException exception)
                            when (exception.Kind is FileSystemErrorKind.ReparsePoint or FileSystemErrorKind.WrongKind)
                        {
                            // It changed into a link or a file since it was inspected; never followed.
                            found.Add((path, null));
                            continue;
                        }

                        opened.Add(child);
                        pending.Push((child, path, depth + 1));
                    }
                    else if (IsLoadablePatcherName(name))
                    {
                        found.Add((path, entry));
                    }
                }
            }

            return found;
        }
        catch (InstallationFileSystemException)
        {
            // Access denied, in use, deletion pending, an unsafe name or a malformed listing: the check
            // could not be complete, so the change is refused. The message names no path.
            throw new InstallationRejectedException(
                "An entry in BepInEx\\patchers could not be read safely, so other preloader patchers cannot be checked; nothing was changed.");
        }
        finally
        {
            foreach (var directory in opened)
            {
                directory.Dispose();
            }
        }
    }

    /// <summary>A mod plan reports every conflict relative to its root: base and base-relative path.</summary>
    private static void RootConflicts(InstallationPlan plan)
    {
        for (var index = 0; index < plan.Conflicts.Count; index++)
        {
            var (pathBase, path) = plan.Unlocate(plan.Conflicts[index].Path);
            plan.Conflicts[index] = plan.Conflicts[index] with { Path = path, Base = pathBase };
        }
    }

    private static void TagConflicts(InstallationPlan plan, int from, string modId)
    {
        for (var index = from; index < plan.Conflicts.Count; index++)
        {
            plan.Conflicts[index] = plan.Conflicts[index] with { EntryModId = modId };
        }
    }

    /// <summary>One sequence for the whole batch, so workspace names never collide; every operation names its mod.</summary>
    private static void AddBatchOperations(
        InstallationPlan plan,
        List<(string ModId, string Path)> creates,
        List<(string ModId, OwnedFile Owner, ISecureFile Handle)> backups,
        List<(string ModId, UmodFile File)> places)
    {
        var sequence = 0;
        foreach (var (modId, directory) in creates)
        {
            var nextSequence = ++sequence;
            var (pathBase, path) = plan.Unlocate(directory);
            plan.Operations.Add(new InstallationOperation(
                nextSequence,
                InstallationOperationKind.CreateDirectory,
                path,
                $"d{nextSequence}.dir",
                null,
                null,
                0,
                InstallationOperationStatus.Pending,
                ModId: modId,
                Base: pathBase));
        }

        foreach (var (modId, owner, handle) in backups)
        {
            plan.Operations.Add(new InstallationOperation(
                ++sequence,
                InstallationOperationKind.BackupFile,
                owner.Path,
                $"b{sequence}.bak",
                owner.ObjectId,
                owner.Sha256,
                owner.SizeBytes,
                InstallationOperationStatus.Pending,
                ModId: modId,
                Base: owner.Base));
            plan.Backups.Add(sequence, handle);
        }

        foreach (var (modId, file) in places)
        {
            var (pathBase, path) = plan.Unlocate(plan.Locate(file));
            plan.Operations.Add(new InstallationOperation(
                ++sequence,
                InstallationOperationKind.PlaceFile,
                path,
                $"s{sequence}.stage",
                null,
                file.Sha256,
                file.SizeBytes,
                InstallationOperationStatus.Pending,
                ModId: modId,
                Base: pathBase));
            plan.Placements.Add(sequence, file);
        }
    }

    /// <summary>Hashes exactly <paramref name="length"/> bytes and requires the file to end there.</summary>
    public static string Hash(ISecureFile file, long length, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long offset = 0;
            while (offset < length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = file.Read(buffer.AsSpan(0, (int)Math.Min(BufferSize, length - offset)), offset);
                if (read == 0)
                {
                    throw new InvalidDataException("The file is shorter than expected.");
                }

                hash.AppendData(buffer, 0, read);
                offset += read;
            }

            if (file.Read(buffer.AsSpan(0, 1), offset) != 0)
            {
                throw new InvalidDataException("The file is longer than expected.");
            }

            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static void AddOperations(
        InstallationPlan plan,
        List<string> creates,
        List<(OwnedFile Owner, ISecureFile Handle)> backups,
        List<UmodFile> places,
        bool retainBackups = false)
    {
        var sequence = 0;
        foreach (var directory in creates)
        {
            var nextSequence = ++sequence;
            var (pathBase, path) = plan.Unlocate(directory);
            plan.Operations.Add(new InstallationOperation(
                nextSequence,
                InstallationOperationKind.CreateDirectory,
                path,
                $"d{nextSequence}.dir",
                null,
                null,
                0,
                InstallationOperationStatus.Pending,
                Base: pathBase));
        }

        foreach (var (owner, handle) in backups)
        {
            plan.Operations.Add(new InstallationOperation(
                ++sequence,
                InstallationOperationKind.BackupFile,
                owner.Path,
                $"b{sequence}.bak",
                owner.ObjectId,
                owner.Sha256,
                owner.SizeBytes,
                InstallationOperationStatus.Pending,
                RetainBackup: retainBackups,
                Base: owner.Base));
            plan.Backups.Add(sequence, handle);
        }

        foreach (var file in places)
        {
            var (pathBase, path) = plan.Unlocate(plan.Locate(file));
            plan.Operations.Add(new InstallationOperation(
                ++sequence,
                InstallationOperationKind.PlaceFile,
                path,
                $"s{sequence}.stage",
                null,
                file.Sha256,
                file.SizeBytes,
                InstallationOperationStatus.Pending,
                Base: pathBase));
            plan.Placements.Add(sequence, file);
        }
    }

    /// <summary>Opens an existing directory, recording a conflict when the path is not a plain directory.</summary>
    private static ISecureDirectory? OpenDirectory(InstallationPlan plan, string path)
    {
        try
        {
            return plan.Directories.Open(path);
        }
        catch (InstallationFileSystemException exception) when (ConflictKind(exception.Kind, InstallationConflictKind.UnexpectedFile) is { } kind)
        {
            plan.Conflicts.Add(new InstallationConflict(path, kind));
            return null;
        }
    }

    /// <summary>
    /// Repair path only. The released files of a planned uninstall at whose path something
    /// exists by now, or whose absence can no longer be proved. The commit must not release an
    /// ownership record over an entry that is there; the caller rolls the uninstall back.
    /// </summary>
    /// <param name="placedAgain">
    /// Batch only (ADR 0013 section 4 step 5): the files the same batch placed, with the mod that
    /// placed each and its staged file ID. A released path that its own mod placed again holds
    /// that staged file by now (the placing move never replaces an existing entry); instead of
    /// its absence, <see cref="HoldsOnlyThePlacedFile"/> proves that the held parent has that file
    /// at the name and nothing else at a letter-case variant of it. A placement by another mod
    /// never stands in for the proof.
    /// </param>
    public static IReadOnlyList<OwnedFile> FindNoLongerAbsent(InstallationPlan plan, IReadOnlyCollection<OwnedFile>? placedAgain = null)
    {
        var found = new List<OwnedFile>();
        foreach (var owner in plan.ReleasedAbsent)
        {
            var located = plan.Locate(owner.Base, owner.Path);
            var key = RelativePaths.Key(located);
            var again = placedAgain?.FirstOrDefault(file =>
                string.Equals(file.ModId, owner.ModId, StringComparison.Ordinal)
                && string.Equals(RelativePaths.Key(plan.Locate(file.Base, file.Path)), key, StringComparison.Ordinal));
            var proved = again is null
                ? IsProvablyAbsent(plan, located)
                : HoldsOnlyThePlacedFile(plan, owner, again);
            if (!proved)
            {
                found.Add(owner);
            }
        }

        return found;
    }

    /// <summary>
    /// Batch only. The held parent of a released path that its own mod placed again has the
    /// placed file (a plain file with the staged file ID) at the placed name, and every letter-case
    /// variant asked for (the recorded name and the upper- and lower-case forms of both names) is
    /// either absent or that same file. In a directory that distinguishes letter case, another
    /// entry at such a variant is not the placed file and fails the proof. An entry that cannot be
    /// inspected fails it as well.
    /// </summary>
    private static bool HoldsOnlyThePlacedFile(InstallationPlan plan, OwnedFile released, OwnedFile placed)
    {
        try
        {
            var parent = plan.Directories.Get(RelativePaths.Parent(plan.Locate(placed.Base, placed.Path)));
            var name = RelativePaths.Name(placed.Path);
            if (parent.Inspect(name) is not { Kind: FileSystemEntryKind.File, IsReparsePoint: false } entry
                || entry.Id.ToString() != placed.ObjectId)
            {
                return false;
            }

            var recordedName = RelativePaths.Name(released.Path);
            string[] variants =
            [
                recordedName,
                name.ToUpperInvariant(),
                name.ToLowerInvariant(),
                recordedName.ToUpperInvariant(),
                recordedName.ToLowerInvariant()
            ];
            foreach (var variant in variants.Where(variant => !string.Equals(variant, name, StringComparison.Ordinal)).Distinct(StringComparer.Ordinal))
            {
                if (parent.Inspect(variant) is { } other && other.Id.ToString() != placed.ObjectId)
                {
                    return false;
                }
            }

            return true;
        }
        catch (InstallationFileSystemException)
        {
            return false;
        }
    }

    /// <summary>
    /// Repair path only. <paramref name="path"/> is a path below the plan's root (a located path
    /// for a mod). True only when nothing exists at the path: every folder above it is a
    /// held, plain directory, or is itself absent below one, and the held parent has no entry
    /// of that name. A link or junction anywhere above the file, a file where a folder is
    /// expected, an entry that exists in any form (a directory, a link, a hard-linked or
    /// changed file, a file whose deletion is pending), a name that differs only in letter
    /// case, and any entry that cannot be inspected are not proof of absence; the caller then
    /// applies the unchanged conflict rules, which refuse.
    /// </summary>
    private static bool IsProvablyAbsent(InstallationPlan plan, string path)
    {
        try
        {
            var current = plan.Directories.Get(string.Empty);
            foreach (var ancestor in RelativePaths.Ancestors(path))
            {
                if (HasNoEntry(current, RelativePaths.Name(ancestor)))
                {
                    return true;
                }

                // Opening fails for a link and for a file; a folder that vanished since the
                // inspection is ambiguous, so it proves nothing either.
                var next = plan.Directories.Open(ancestor);
                if (next is null)
                {
                    return false;
                }

                current = next;
            }

            return HasNoEntry(current, RelativePaths.Name(path));
        }
        catch (InstallationFileSystemException)
        {
            return false;
        }
    }

    /// <summary>
    /// No entry of this name in the held directory. The upper- and lower-case forms are asked
    /// for as well, so that an entry differing only in letter case counts as present even in
    /// a directory that distinguishes case.
    /// </summary>
    private static bool HasNoEntry(ISecureDirectory directory, string name) =>
        directory.Inspect(name) is null
        && directory.Inspect(name.ToUpperInvariant()) is null
        && directory.Inspect(name.ToLowerInvariant()) is null;

    /// <summary>
    /// Opens an owned file and proves it is the unchanged object that the launcher placed:
    /// same identity, a single link, and the recorded size and SHA-256. The handle stays
    /// open, so the file cannot be written, renamed, or deleted afterwards.
    /// </summary>
    /// <remarks>Conflicts carry the located path; the mod plan roots them before it returns.</remarks>
    private static ISecureFile? VerifyOwnedFile(InstallationPlan plan, OwnedFile owner, CancellationToken cancellationToken)
    {
        var located = plan.Locate(owner.Base, owner.Path);
        ISecureDirectory? parent;
        try
        {
            parent = plan.Directories.Open(RelativePaths.Parent(located));
        }
        catch (InstallationFileSystemException exception) when (ConflictKind(exception.Kind, InstallationConflictKind.MissingOwnedFile) is { } kind)
        {
            plan.Conflicts.Add(new InstallationConflict(located, kind, owner.ModId));
            return null;
        }

        if (parent is null)
        {
            plan.Conflicts.Add(new InstallationConflict(located, InstallationConflictKind.MissingOwnedFile, owner.ModId));
            return null;
        }

        ISecureFile file;
        try
        {
            file = parent.OpenFile(RelativePaths.Name(located));
        }
        catch (InstallationFileSystemException exception) when (ConflictKind(exception.Kind, InstallationConflictKind.UnexpectedDirectory) is { } kind)
        {
            plan.Conflicts.Add(new InstallationConflict(located, kind, owner.ModId));
            return null;
        }

        try
        {
            var entry = file.Describe();
            InstallationConflictKind? conflict = null;
            if (entry.Id.ToString() != owner.ObjectId)
            {
                conflict = InstallationConflictKind.ModifiedOwnedFile;
            }
            else if (entry.LinkCount != 1)
            {
                conflict = InstallationConflictKind.HardLinkedFile;
            }
            else if (entry.Length != owner.SizeBytes || Hash(file, owner.SizeBytes, cancellationToken) != owner.Sha256)
            {
                conflict = InstallationConflictKind.ModifiedOwnedFile;
            }

            if (conflict is { } kind)
            {
                plan.Conflicts.Add(new InstallationConflict(located, kind, owner.ModId));
                file.Dispose();
                return null;
            }

            return file;
        }
        catch (InvalidDataException)
        {
            plan.Conflicts.Add(new InstallationConflict(located, InstallationConflictKind.ModifiedOwnedFile, owner.ModId));
            file.Dispose();
            return null;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private static InstallationConflictKind? ConflictKind(FileSystemErrorKind kind, InstallationConflictKind wrongKind) => kind switch
    {
        FileSystemErrorKind.NotFound => InstallationConflictKind.MissingOwnedFile,
        FileSystemErrorKind.ReparsePoint => InstallationConflictKind.ReparsePoint,
        FileSystemErrorKind.WrongKind => wrongKind,
        FileSystemErrorKind.InUse => InstallationConflictKind.InUse,
        _ => null
    };
}
