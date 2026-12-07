using System.IO.Compression;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Launcher.Core.Installations;
using Launcher.Infrastructure.Installations;
using Microsoft.Data.Sqlite;

namespace Launcher.Installers.Tests;

internal sealed record TestPackage(string Path, string ModId, string Version, string Sha256, long Size);

internal sealed record EntrySnapshot(string Kind, string? Sha256, string Id);

/// <summary>
/// A temporary Windows Unity Mono game with BepInEx 5, a same-volume workspace, and the
/// real handle-based file system and SQLite store. Nothing outside the temporary directory is used.
/// </summary>
internal sealed class InstallerHarness : IDisposable
{
    public const string GameId = "inscryption";
    public const string ModId = "sample-mod";

    // Generated assemblies get a random module ID, so one image is shared to keep fixture games identical.
    private static readonly Lazy<byte[]> DefaultLoader = new(() => CreateAssembly("BepInEx", new Version(5, 4, 21, 0)));

    private readonly TemporaryDirectory _temporary = new();
    private int _packageCount;

    public InstallerHarness()
    {
        GameRoot = System.IO.Path.Combine(_temporary.Path, "game");
        Workspace = System.IO.Path.Combine(_temporary.Path, "workspace");
        PackageDirectory = System.IO.Path.Combine(_temporary.Path, "packages");
        CreateGame(GameRoot);
        Directory.CreateDirectory(Workspace);
        Directory.CreateDirectory(PackageDirectory);
        Store = new SqliteInstallationStore(Workspace);
    }

    public string Root => _temporary.Path;

    public string GameRoot { get; }

    public string Workspace { get; }

    public string PackageDirectory { get; }

    public string Plugins => System.IO.Path.Combine(GameRoot, "BepInEx", "plugins");

    public SqliteInstallationStore Store { get; }

    public string TargetId => TargetIdFor(GameRoot);

    /// <summary>A target is the game root's file identity, whichever game ID a request names.</summary>
    public static string TargetIdFor(string gameRoot)
    {
        using var root = new WindowsInstallationFileSystem().OpenRoot(gameRoot);
        return root.Id.ToString();
    }

    public static void CreateGame(string gameRoot, Version? loaderVersion = null)
    {
        Directory.CreateDirectory(System.IO.Path.Combine(gameRoot, "MonoBleedingEdge"));
        Directory.CreateDirectory(System.IO.Path.Combine(gameRoot, "BepInEx", "core"));
        Directory.CreateDirectory(System.IO.Path.Combine(gameRoot, "BepInEx", "plugins"));
        File.WriteAllBytes(System.IO.Path.Combine(gameRoot, "UnityPlayer.dll"), [0x4D, 0x5A, 0x00]);
        File.WriteAllBytes(
            System.IO.Path.Combine(gameRoot, "BepInEx", "core", "BepInEx.dll"),
            loaderVersion is null ? DefaultLoader.Value : CreateAssembly("BepInEx", loaderVersion));
    }

    /// <summary>Generates a minimal managed assembly with the given identity.</summary>
    public static byte[] CreateAssembly(string name, Version version)
    {
        var builder = new PersistedAssemblyBuilder(new AssemblyName(name) { Version = version }, typeof(object).Assembly);
        var module = builder.DefineDynamicModule(name);
        module.DefineType("Marker", TypeAttributes.Public | TypeAttributes.Class).CreateType();
        using var stream = new MemoryStream();
        builder.Save(stream);
        return stream.ToArray();
    }

    public static byte[] Content(string text) => Encoding.UTF8.GetBytes(text);

    public static string Sha256(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    /// <summary>Builds a package whose files are declared at the given plugin-relative destinations.</summary>
    public TestPackage Package(
        string version,
        IReadOnlyDictionary<string, byte[]> files,
        Action<JsonObject>? editManifest = null,
        string modId = ModId,
        IReadOnlyDictionary<string, byte[]>? undeclared = null)
    {
        var manifest = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["modId"] = modId,
            ["version"] = version,
            ["installer"] = new JsonObject { ["type"] = "bepinex-plugin" },
            ["games"] = new JsonArray(new JsonObject { ["gameId"] = GameId, ["versionConstraint"] = "*" }),
            ["dependencies"] = new JsonArray(),
            ["files"] = new JsonArray(files.Select(file => (JsonNode)new JsonObject
            {
                ["source"] = "payload/" + file.Key,
                ["destination"] = file.Key,
                ["sizeBytes"] = file.Value.Length,
                ["sha256"] = Sha256(file.Value)
            }).ToArray())
        };
        editManifest?.Invoke(manifest);

        var path = System.IO.Path.Combine(PackageDirectory, $"{modId}-{version}-{++_packageCount}.umod");
        using (var stream = File.Create(path))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            Write(archive, "umod.json", Encoding.UTF8.GetBytes(manifest.ToJsonString()));
            foreach (var file in files)
            {
                Write(archive, "payload/" + file.Key, file.Value);
            }

            foreach (var entry in undeclared ?? new Dictionary<string, byte[]>())
            {
                Write(archive, entry.Key, entry.Value);
            }
        }

        var bytes = File.ReadAllBytes(path);
        return new TestPackage(path, modId, version, Sha256(bytes), bytes.Length);
    }

    public ModInstallationRequest Request(TestPackage package, string? gameRoot = null) =>
        new(GameId, gameRoot ?? GameRoot, package.Path, package.ModId, package.Version, package.Sha256, package.Size);

    public BepInExInstaller Installer(IInstallationCheckpointObserver? observer = null) =>
        new(new WindowsInstallationFileSystem(), Store, TestWorkspace.Verify(Workspace), observer);

    public InstallationResult Install(TestPackage package, IInstallationCheckpointObserver? observer = null) =>
        Installer(observer).Install(Request(package), TestContext.Current.CancellationToken);

    public InstallationResult Uninstall(string modId = ModId, IInstallationCheckpointObserver? observer = null) =>
        Installer(observer).Uninstall(new ModUninstallationRequest(GameId, GameRoot, modId), TestContext.Current.CancellationToken);

    public string PluginPath(string relative) =>
        System.IO.Path.Combine(Plugins, relative.Replace('/', System.IO.Path.DirectorySeparatorChar));

    /// <summary>Every entry below the game root with its kind, content hash, and file-system identity.</summary>
    public SortedDictionary<string, EntrySnapshot> SnapshotGame() => Snapshot(GameRoot);

    /// <summary>Kinds and identities only, for use while the installer holds files exclusively.</summary>
    public SortedDictionary<string, EntrySnapshot> SnapshotGameIdentities() => Walk(GameRoot, hashContent: false, []);

    public static SortedDictionary<string, EntrySnapshot> Snapshot(string root, params string[] excluded) =>
        Walk(root, hashContent: true, excluded);

    private static SortedDictionary<string, EntrySnapshot> Walk(string root, bool hashContent, string[] excluded)
    {
        var fileSystem = new WindowsInstallationFileSystem();
        var result = new SortedDictionary<string, EntrySnapshot>(StringComparer.Ordinal);
        Visit(root, string.Empty);
        return result;

        void Visit(string directory, string relative)
        {
            using var handle = fileSystem.OpenRoot(directory);
            foreach (var child in new DirectoryInfo(directory).EnumerateFileSystemInfos().OrderBy(child => child.Name, StringComparer.Ordinal))
            {
                var path = relative.Length == 0 ? child.Name : relative + "/" + child.Name;
                if (excluded.Contains(path, StringComparer.Ordinal))
                {
                    continue;
                }

                var entry = handle.Inspect(child.Name)!;
                if (entry.IsReparsePoint)
                {
                    result.Add(path, new EntrySnapshot("link", null, entry.Id.ToString()));
                }
                else if (entry.Kind == FileSystemEntryKind.Directory)
                {
                    result.Add(path, new EntrySnapshot("directory", null, entry.Id.ToString()));
                    Visit(child.FullName, path);
                }
                else if (!hashContent)
                {
                    result.Add(path, new EntrySnapshot("file", null, entry.Id.ToString()));
                }
                else
                {
                    using var stream = new FileStream(child.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    result.Add(path, new EntrySnapshot("file", Convert.ToHexStringLower(SHA256.HashData(stream)), entry.Id.ToString()));
                }
            }
        }
    }

    /// <summary>The workspace holds no staged files, backups, or transaction directories.</summary>
    public void AssertWorkspaceClean()
    {
        var transactions = System.IO.Path.Combine(Workspace, "transactions");
        Assert.True(!Directory.Exists(transactions) || !Directory.EnumerateFileSystemEntries(transactions).Any());
        Assert.Empty(Store.LoadUnfinishedTransactions(TargetId));
    }

    public void Dispose()
    {
        Store.Dispose();
        SqliteConnection.ClearAllPools();
        _temporary.Dispose();
    }

    private static void Write(ZipArchive archive, string name, byte[] data)
    {
        using var stream = archive.CreateEntry(name).Open();
        stream.Write(data);
    }
}

/// <summary>Runs an action at one checkpoint, for fault injection and concurrent changes.</summary>
internal sealed class CheckpointAction(
    InstallationCheckpointKind kind,
    Action<InstallationCheckpoint> action,
    int? sequence = null,
    bool once = true) : IInstallationCheckpointObserver
{
    private bool _done;

    public List<InstallationCheckpoint> Seen { get; } = [];

    public void OnCheckpoint(InstallationCheckpoint checkpoint)
    {
        Seen.Add(checkpoint);
        if (checkpoint.Kind != kind || (sequence is { } expected && checkpoint.Sequence != expected) || (once && _done))
        {
            return;
        }

        _done = true;
        action(checkpoint);
    }
}

internal sealed class RecordingObserver : IInstallationCheckpointObserver
{
    public List<InstallationCheckpoint> Seen { get; } = [];

    public void OnCheckpoint(InstallationCheckpoint checkpoint) => Seen.Add(checkpoint);
}
