using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Launcher.Core.Catalog;
using Launcher.Core.Installations;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Installations;

/// <summary>
/// The repair notes of UML-F5a: one small file per running repair in <c>repairs</c> beside the
/// installation database, never in a game folder. The file name is derived from hashes of the game
/// and mod IDs, so it carries no ID, name or path. The running repair holds its file open without
/// sharing, so a note that can be opened is one that no repair holds: the launcher that wrote it
/// ended before the repair reported back. The content is one JSON line followed by its SHA-256, so
/// a torn or edited file is reported as damaged instead of being read; it detects accidents, not a
/// deliberate edit, and a note grants nothing either way. Every name is resolved through held,
/// link-free directory handles. Logs carry types and counts only.
/// </summary>
public sealed partial class FileRepairRecordStore : IRepairRecordStore
{
    public const string DirectoryName = "repairs";
    public const string Extension = ".repair";
    public const int MaxFileBytes = 4096;
    public const int MaxNotesPerGame = 32;
    /// <summary>Note format 1: written by the two-step repair before ADR 0013 phase 2; still read.</summary>
    private const int TwoStepFormat = 1;

    /// <summary>Note format 2: a repair that runs as one batch transaction (ADR 0013, O6).</summary>
    private const int OneTransactionFormat = 2;

    private static readonly string[] Properties = ["format", "game", "mod", "version", "package", "name", "started"];
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly string _directory;
    private readonly IInstallationFileSystem _fileSystem;
    private readonly ILogger<FileRepairRecordStore> _logger;
    private readonly Lock _sync = new();
    private readonly ConcurrentDictionary<string, byte> _held = new(StringComparer.Ordinal);

    public FileRepairRecordStore(string directory, IInstallationFileSystem fileSystem, ILogger<FileRepairRecordStore> logger)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentNullException.ThrowIfNull(logger);
        if (!Path.IsPathFullyQualified(directory))
        {
            throw new ArgumentException("The repair notes directory must be a fully qualified path.", nameof(directory));
        }

        _directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        _fileSystem = fileSystem;
        _logger = logger;
    }

    /// <summary>The note's file name: the first 128 bits of SHA-256 of the game ID, then of game and mod ID.</summary>
    public static string NameFor(string gameId, string modId) =>
        GamePrefix(gameId) + "-" + Hash(gameId + "\n" + modId) + Extension;

    public IRepairRecordScope? Begin(RepairRecord record)
    {
        if (!RepairRecordRules.IsValid(record))
        {
            throw new ArgumentException("The repair note is not valid.", nameof(record));
        }

        var name = NameFor(record.GameId, record.ModId);
        var content = Serialize(record);
        lock (_sync)
        {
            Directory.CreateDirectory(_directory);
            var root = _fileSystem.OpenRoot(_directory);
            ISecureFile? file = null;
            try
            {
                if (root.Inspect(name) is not null)
                {
                    // A note of an earlier repair of this mod that nobody holds is replaced by this
                    // repair's note. One that is held belongs to a repair in another window.
                    ISecureFile stale;
                    try
                    {
                        stale = root.OpenFile(name);
                    }
                    catch (InstallationFileSystemException exception) when (exception.Kind == FileSystemErrorKind.InUse)
                    {
                        root.Dispose();
                        return null;
                    }

                    using (stale)
                    {
                        if (stale.Describe() is not { Kind: FileSystemEntryKind.File, IsReparsePoint: false, LinkCount: 1 })
                        {
                            throw new InstallationFileSystemException(FileSystemErrorKind.WrongKind, "A repair note is not a plain file.");
                        }

                        stale.Delete();
                    }
                }

                file = root.CreateFile(name);
                _held[name] = 0;
                file.Write(content, 0);
                file.Flush();
                _logger.LogInformation("Repair note written for {GameId} and {ModId}", record.GameId, record.ModId);
                return new Scope(this, root, file, record.GameId, record.ModId, name);
            }
            catch
            {
                if (file is not null)
                {
                    // Nothing has been changed yet, so a note that was only partly written is removed.
                    TryDelete(file);
                    file.Dispose();
                    _held.TryRemove(name, out _);
                }

                root.Dispose();
                throw;
            }
        }
    }

    public InterruptedRepairScan FindInterrupted(string gameId)
    {
        if (!StableId.IsValid(gameId))
        {
            return InterruptedRepairScan.None;
        }

        try
        {
            lock (_sync)
            {
                if (!Directory.Exists(_directory))
                {
                    return InterruptedRepairScan.None;
                }

                using var root = _fileSystem.OpenRoot(_directory);
                var names = NoteNames(gameId);
                var found = new List<InterruptedRepair>();
                foreach (var name in names)
                {
                    if (Inspect(root, name, gameId) is { } note)
                    {
                        found.Add(note);
                    }
                }

                if (found.Count > 0)
                {
                    _logger.LogWarning(
                        "{Count} repair notes of {GameId} were left by an earlier run ({Damaged} damaged)",
                        found.Count,
                        gameId,
                        found.Count(note => note.IsDamaged));
                }

                return new InterruptedRepairScan(true, found);
            }
        }
        catch (Exception exception) when (IsStoreFailure(exception))
        {
            _logger.LogWarning("Looking for repair notes of {GameId} failed with {ExceptionType}", gameId, exception.GetType().FullName);
            return InterruptedRepairScan.Unavailable;
        }
    }

    public bool IsRunningElsewhere(string gameId)
    {
        if (!StableId.IsValid(gameId))
        {
            return false;
        }

        try
        {
            if (!Directory.Exists(_directory))
            {
                return false;
            }

            using var root = _fileSystem.OpenRoot(_directory);
            foreach (var name in NoteNames(gameId))
            {
                if (_held.ContainsKey(name) || root.Inspect(name) is not { Kind: FileSystemEntryKind.File, IsReparsePoint: false })
                {
                    continue;
                }

                try
                {
                    // Opened for reading, shared, and closed at once; a running repair holds its note
                    // without sharing, so the open fails with a sharing violation.
                    using var probe = root.OpenFileForRead(name);
                }
                catch (InstallationFileSystemException exception) when (exception.Kind == FileSystemErrorKind.InUse)
                {
                    return true;
                }
                catch (InstallationFileSystemException)
                {
                    // Gone or not a note: shown as damaged on the overview, not a running repair.
                }
            }

            return false;
        }
        catch (Exception exception) when (IsStoreFailure(exception))
        {
            _logger.LogWarning("Checking for a running repair of {GameId} failed with {ExceptionType}", gameId, exception.GetType().FullName);
            return true;
        }
    }

    public bool Dismiss(string gameId, InterruptedRepair shown)
    {
        ArgumentNullException.ThrowIfNull(shown);
        if (!StableId.IsValid(gameId)
            || !NotePattern().IsMatch(shown.Key)
            || !shown.Key.StartsWith(GamePrefix(gameId) + "-", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            lock (_sync)
            {
                if (!Directory.Exists(_directory))
                {
                    return true;
                }

                using var root = _fileSystem.OpenRoot(_directory);
                if (root.Inspect(shown.Key) is null)
                {
                    return true;
                }

                // Opened without write or delete sharing: a repair that starts now cannot take the
                // note over while it is read again and removed.
                using var file = root.OpenFile(shown.Key);
                if (file.Describe() is not { Kind: FileSystemEntryKind.File, IsReparsePoint: false, LinkCount: 1 })
                {
                    return false;
                }

                // The same checks as when it was found: valid content, of this game, under its own name.
                var current = Read(file, out var damaged);
                var valid = !damaged
                    && current is not null
                    && string.Equals(current.GameId, gameId, StringComparison.Ordinal)
                    && string.Equals(NameFor(current.GameId, current.ModId), shown.Key, StringComparison.Ordinal);

                // Only the note that was shown is removed: a valid note that replaced a damaged one,
                // or a newer note of the same mod, stays.
                if (shown.Record is { } expected ? !valid || current != expected : valid)
                {
                    return false;
                }

                file.Delete();
                _logger.LogInformation("A repair note of {GameId} was dismissed", gameId);
                return true;
            }
        }
        catch (Exception exception) when (IsStoreFailure(exception))
        {
            _logger.LogWarning("Dismissing a repair note of {GameId} failed with {ExceptionType}", gameId, exception.GetType().FullName);
            return false;
        }
    }

    /// <summary>The note's bytes: one JSON line, a line break and the lowercase SHA-256 of the JSON line.</summary>
    internal static byte[] Serialize(RepairRecord record)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("format", record.IsOneTransaction ? OneTransactionFormat : TwoStepFormat);
            writer.WriteString("game", record.GameId);
            writer.WriteString("mod", record.ModId);
            writer.WriteString("version", record.Version);
            writer.WriteString("package", record.PackageSha256);
            if (record.ModName is null)
            {
                writer.WriteNull("name");
            }
            else
            {
                writer.WriteString("name", record.ModName);
            }

            writer.WriteString("started", record.StartedUtc.UtcDateTime.ToString(RepairRecordRules.TimeFormat, CultureInfo.InvariantCulture));
            writer.WriteEndObject();
        }

        var json = buffer.ToArray();
        var hash = Encoding.ASCII.GetBytes(Convert.ToHexStringLower(SHA256.HashData(json)));
        var content = new byte[json.Length + 1 + hash.Length];
        json.CopyTo(content, 0);
        content[json.Length] = (byte)'\n';
        hash.CopyTo(content, json.Length + 1);
        if (content.Length > MaxFileBytes)
        {
            throw new ArgumentException("The repair note is too large.", nameof(record));
        }

        return content;
    }

    /// <summary>Parses and checks a note; null when anything about it is not exactly as written.</summary>
    internal static RepairRecord? Parse(ReadOnlySpan<byte> content)
    {
        var split = content.LastIndexOf((byte)'\n');
        if (content.Length > MaxFileBytes || split <= 0 || content.Length - split - 1 != 64)
        {
            return null;
        }

        var json = content[..split];
        var expected = Convert.ToHexStringLower(SHA256.HashData(json));
        if (!content[(split + 1)..].SequenceEqual(Encoding.ASCII.GetBytes(expected)))
        {
            return null;
        }

        try
        {
            Utf8.GetString(json);
            using var document = JsonDocument.Parse(json.ToArray(), new JsonDocumentOptions { MaxDepth = 2 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (!Properties.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name))
                {
                    return null;
                }
            }

            if (seen.Count != Properties.Length
                || root.GetProperty("format") is not { ValueKind: JsonValueKind.Number } format
                || !format.TryGetInt32(out var formatVersion) || formatVersion is not (TwoStepFormat or OneTransactionFormat)
                || Text(root, "game") is not { } game
                || Text(root, "mod") is not { } mod
                || Text(root, "version") is not { } version
                || Text(root, "package") is not { } package
                || Text(root, "started") is not { } startedText
                || !DateTimeOffset.TryParseExact(
                    startedText,
                    RepairRecordRules.TimeFormat,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var started))
            {
                return null;
            }

            var nameElement = root.GetProperty("name");
            string? name = nameElement.ValueKind switch
            {
                JsonValueKind.Null => null,
                JsonValueKind.String => nameElement.GetString(),
                _ => throw new FormatException("The name is not text.")
            };
            var record = new RepairRecord(game, mod, version, package, name, started)
            {
                IsOneTransaction = formatVersion == OneTransactionFormat
            };
            return RepairRecordRules.IsValid(record) ? record : null;
        }
        catch (Exception exception) when (exception is JsonException or FormatException or DecoderFallbackException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// The names of this game's notes in the folder: every entry, not only files, so a folder or link
    /// under a note's name is reported. Sorted and bounded.
    /// </summary>
    private List<string> NoteNames(string gameId)
    {
        var prefix = GamePrefix(gameId) + "-";
        return Directory.EnumerateFileSystemEntries(_directory)
            .Select(Path.GetFileName)
            .OfType<string>()
            .Where(name => name.StartsWith(prefix, StringComparison.Ordinal) && NotePattern().IsMatch(name))
            .Order(StringComparer.Ordinal)
            .Take(MaxNotesPerGame)
            .ToList();
    }

    private static string? Text(JsonElement root, string name) =>
        root.GetProperty(name) is { ValueKind: JsonValueKind.String } element ? element.GetString() : null;

    /// <summary>A note that a repair holds is skipped; anything else that cannot be read is damaged.</summary>
    private static InterruptedRepair? Inspect(ISecureRootDirectory root, string name, string gameId)
    {
        if (root.Inspect(name) is not { } entry)
        {
            return null;
        }

        if (entry is not { Kind: FileSystemEntryKind.File, IsReparsePoint: false, LinkCount: 1 })
        {
            return new InterruptedRepair(name, null, IsUnexpectedEntry: true);
        }

        ISecureFile file;
        try
        {
            file = root.OpenFileForRead(name);
        }
        catch (InstallationFileSystemException exception) when (exception.Kind == FileSystemErrorKind.InUse)
        {
            // Held without sharing: the repair that wrote it is still running, here or in another window.
            return null;
        }
        catch (InstallationFileSystemException exception) when (exception.Kind == FileSystemErrorKind.NotFound)
        {
            return null;
        }
        catch (InstallationFileSystemException)
        {
            return new InterruptedRepair(name, null);
        }

        using (file)
        {
            var record = Read(file, out var damaged);
            return damaged || record is null
                || !string.Equals(record.GameId, gameId, StringComparison.Ordinal)
                || !string.Equals(NameFor(record.GameId, record.ModId), name, StringComparison.Ordinal)
                    ? new InterruptedRepair(name, null)
                    : new InterruptedRepair(name, record);
        }
    }

    /// <summary>
    /// Reads and checks a note through the handle that is open: the file actually read must be a
    /// plain file with one link, whatever the name looked like a moment before.
    /// </summary>
    internal static RepairRecord? Read(ISecureFile file, out bool damaged)
    {
        var described = file.Describe();
        if (described is not { Kind: FileSystemEntryKind.File, IsReparsePoint: false, LinkCount: 1 })
        {
            damaged = true;
            return null;
        }

        var length = described.Length;
        if (length is <= 0 or > MaxFileBytes)
        {
            damaged = true;
            return null;
        }

        var buffer = new byte[(int)length];
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = file.Read(buffer.AsSpan(offset), offset);
            if (read == 0)
            {
                damaged = true;
                return null;
            }

            offset += read;
        }

        var record = Parse(buffer);
        damaged = record is null;
        return record;
    }

    private static void TryDelete(ISecureFile file)
    {
        try
        {
            file.Delete();
        }
        catch (InstallationFileSystemException)
        {
        }
    }

    private static string GamePrefix(string gameId) => Hash(gameId);

    private static string Hash(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, 16);

    private static bool IsStoreFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException
            or PlatformNotSupportedException;

    [GeneratedRegex("^[0-9a-f]{32}-[0-9a-f]{32}\\.repair$", RegexOptions.CultureInvariant)]
    private static partial Regex NotePattern();

    private sealed class Scope(
        FileRepairRecordStore owner,
        ISecureRootDirectory root,
        ISecureFile file,
        string gameId,
        string modId,
        string name) : IRepairRecordScope
    {
        private bool _disposed;

        public void Complete()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            lock (owner._sync)
            {
                // Marked for deletion through the handle that holds it; the name is gone when it closes.
                file.Delete();
            }

            owner._logger.LogInformation("Repair note removed for {GameId} and {ModId}", gameId, modId);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            file.Dispose();
            root.Dispose();
            owner._held.TryRemove(name, out _);
        }
    }
}
