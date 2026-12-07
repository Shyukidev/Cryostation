using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Launcher.Core.Mods;
using Launcher.Infrastructure.Logging;

namespace Launcher.Infrastructure.Diagnostics;

public enum DiagnosticsExportOutcome
{
    /// <summary>The bundle was written to the chosen file.</summary>
    Exported,

    /// <summary>The chosen file exists and replacing it was not confirmed. Nothing was written.</summary>
    DestinationExists,

    /// <summary>The chosen location cannot be used. Nothing was written.</summary>
    DestinationUnavailable,

    /// <summary>The export was cancelled. No partial file was left.</summary>
    Cancelled,

    /// <summary>Writing failed. No partial file was left.</summary>
    Failed
}

/// <param name="IncludedFileCount">Log and crash-report files in the bundle.</param>
/// <param name="OmittedFileCount">Log and crash-report files left out, each with a reason in the manifest.</param>
/// <param name="Truncated">True when the size or retention limit left files out.</param>
public sealed record DiagnosticsExportResult(
    DiagnosticsExportOutcome Outcome,
    int IncludedFileCount = 0,
    int OmittedFileCount = 0,
    bool Truncated = false,
    long BundleBytes = 0);

/// <summary>The size and count limits of one bundle. The defaults are the product limits.</summary>
public sealed record DiagnosticsExportLimits
{
    /// <summary>Uncompressed bytes of everything in the bundle, including the generated documents.</summary>
    public long MaxBundleBytes { get; init; } = 10 * 1024 * 1024;

    /// <summary>A log is rolled at 1 MiB; a larger file is not one of the launcher's and is left out.</summary>
    public int MaxSourceFileBytes { get; init; } = 2 * 1024 * 1024;

    public int MaxLogFiles { get; init; } = LauncherLog.RetainedFileCount;

    public int MaxCrashReports { get; init; } = FileCrashReportWriter.MaximumReports;
}

/// <summary>
/// Writes one local zip with the launcher's logs and crash reports, the application and runtime
/// versions, and the installed mod list. It never opens a network connection.
/// </summary>
public interface IDiagnosticsExporter
{
    /// <param name="destinationPath">The file the user chose in the save dialog.</param>
    /// <param name="overwrite">True only when the user confirmed replacing an existing file.</param>
    Task<DiagnosticsExportResult> ExportAsync(string destinationPath, bool overwrite, CancellationToken cancellationToken);
}

/// <summary>
/// Sources are only the files directly inside the log and crash-report directories whose names
/// the launcher itself produces. Databases, downloads, the catalog cache and game files are
/// never read. Text is redacted before it is stored, entry names are flat and generated here,
/// and the bundle is written to a temporary file beside the destination and then moved. The
/// destination may be anywhere the user chooses, including a network share of another computer,
/// except inside the launcher's own data folder and except a network share of this PC.
/// </summary>
public sealed partial class DiagnosticsExporter : IDiagnosticsExporter
{
    public const string ManifestEntryName = "manifest.json";
    public const string EnvironmentEntryName = "environment.json";
    public const string InstalledModsEntryName = "installed-mods.json";
    public const string LogEntryPrefix = "logs-";
    public const string CrashEntryPrefix = "crashes-";

    private const int ScanLimit = 4096;
    private const int ManifestReserveBytes = 64 * 1024;
    private const int MaxEntryNameLength = 96;
    private const int MaxListedMods = 2000;

    // The bundle is a local file read as plain text, so placeholders such as <path> stay readable.
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string? _logDirectory;
    private readonly string? _crashDirectory;
    private readonly string? _applicationDataDirectory;
    private readonly Func<InstalledModsSnapshot> _installedMods;
    private readonly DiagnosticsRedactor _redactor;
    private readonly Assembly _application;
    private readonly DiagnosticsExportLimits _limits;
    private readonly TimeProvider _time;

    /// <param name="applicationDataDirectory">
    /// The launcher's own data folder (<c>%LOCALAPPDATA%\UniversalModLauncher</c>). A bundle is never
    /// written into it; null protects only the log and crash-report folders.
    /// </param>
    public DiagnosticsExporter(
        string? logDirectory,
        string? crashDirectory,
        Func<InstalledModsSnapshot> installedMods,
        Assembly application,
        DiagnosticsIdentity? identity = null,
        DiagnosticsExportLimits? limits = null,
        TimeProvider? time = null,
        string? applicationDataDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(installedMods);
        ArgumentNullException.ThrowIfNull(application);
        _logDirectory = logDirectory;
        _crashDirectory = crashDirectory;
        _applicationDataDirectory = applicationDataDirectory;
        _installedMods = installedMods;
        _application = application;
        _redactor = new DiagnosticsRedactor(identity ?? DiagnosticsIdentity.FromEnvironment());
        _limits = limits ?? new DiagnosticsExportLimits();
        _time = time ?? TimeProvider.System;
        ArgumentOutOfRangeException.ThrowIfLessThan(_limits.MaxBundleBytes, 2L * ManifestReserveBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_limits.MaxSourceFileBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(_limits.MaxLogFiles);
        ArgumentOutOfRangeException.ThrowIfNegative(_limits.MaxCrashReports);
    }

    public Task<DiagnosticsExportResult> ExportAsync(string destinationPath, bool overwrite, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destinationPath);
        return Task.Run(() => Export(destinationPath, overwrite, cancellationToken), CancellationToken.None);
    }

    private DiagnosticsExportResult Export(string destinationPath, bool overwrite, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new DiagnosticsExportResult(DiagnosticsExportOutcome.Cancelled);
        }

        if (!TryResolveDestination(destinationPath, out var destination, out var directory))
        {
            return new DiagnosticsExportResult(DiagnosticsExportOutcome.DestinationUnavailable);
        }

        if (!overwrite && File.Exists(destination))
        {
            return new DiagnosticsExportResult(DiagnosticsExportOutcome.DestinationExists);
        }

        // The temporary file is created beside the destination so that the final move stays on one volume.
        var temporary = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".cryostation-diagnostics.tmp");
        var created = false;
        try
        {
            Bundle bundle;
            long bundleBytes;
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                bundle = Collect(cancellationToken);
                using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
                {
                    foreach (var entry in bundle.Entries)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var zipEntry = archive.CreateEntry(entry.Name, CompressionLevel.Optimal);
                        zipEntry.LastWriteTime = bundle.Created;
                        using var output = zipEntry.Open();
                        output.Write(entry.Content);
                    }
                }

                stream.Flush(flushToDisk: true);
                // The size is read here: once the bundle has been moved into place, nothing that
                // can fail runs any more, so a written bundle is never reported as failed.
                bundleBytes = stream.Length;
            }

            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                File.Move(temporary, destination, overwrite);
            }
            catch (IOException) when (!overwrite && File.Exists(destination))
            {
                return new DiagnosticsExportResult(DiagnosticsExportOutcome.DestinationExists);
            }

            created = false;
            return new DiagnosticsExportResult(
                DiagnosticsExportOutcome.Exported,
                bundle.IncludedFiles,
                bundle.OmittedFiles,
                bundle.Truncated,
                bundleBytes);
        }
        catch (OperationCanceledException)
        {
            return new DiagnosticsExportResult(DiagnosticsExportOutcome.Cancelled);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or System.Security.SecurityException or NotSupportedException or InvalidDataException)
        {
            return new DiagnosticsExportResult(DiagnosticsExportOutcome.Failed);
        }
#pragma warning disable CA1031 // Anything unexpected is a failed export without a partial file, never a crash.
        catch (Exception)
#pragma warning restore CA1031
        {
            return new DiagnosticsExportResult(DiagnosticsExportOutcome.Failed);
        }
        finally
        {
            if (created)
            {
                TryDelete(temporary);
            }
        }
    }

    /// <summary>
    /// Accepts an absolute path to a file in an existing directory. The launcher's data folder
    /// with its log and crash-report directories is refused, so a bundle can never count as a
    /// log, use up report storage or sit beside the databases. The folder is compared as written
    /// and by the final path of its open handle, so a junction or another alias that leads
    /// into those folders is refused as well; a folder that cannot be resolved is refused.
    /// A network name of this PC keeps a network final path, so two more checks apply: the
    /// identity (volume and file ID) of the folder and of every folder above it is compared
    /// with the protected folders, and a share whose host is this PC is refused altogether.
    /// </summary>
    private bool TryResolveDestination(string destinationPath, out string destination, out string directory)
    {
        destination = string.Empty;
        directory = string.Empty;
        try
        {
            if (string.IsNullOrWhiteSpace(destinationPath) || !Path.IsPathFullyQualified(destinationPath)
                || destinationPath.StartsWith(@"\\?\", StringComparison.Ordinal)
                || destinationPath.StartsWith(@"\\.\", StringComparison.Ordinal))
            {
                return false;
            }

            destination = Path.GetFullPath(destinationPath);
            var parent = Path.GetDirectoryName(destination);
            var name = Path.GetFileName(destination);
            if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(name)
                || !Directory.Exists(parent) || Directory.Exists(destination))
            {
                return false;
            }

            directory = parent;
            var finalParent = DiagnosticsSourceDirectory.TryGetFinalDirectoryPath(parent);
            if (finalParent is null || DiagnosticsLocalShare.IsShareOfThisComputer(finalParent, Environment.MachineName))
            {
                return false;
            }

            var above = IdentitiesAtAndAbove(parent);
            foreach (var source in new[] { _applicationDataDirectory, _logDirectory, _crashDirectory })
            {
                if (string.IsNullOrWhiteSpace(source) || !Path.IsPathFullyQualified(source))
                {
                    continue;
                }

                var root = Path.GetFullPath(source);
                // A protected folder that does not exist yet has no final path; its spelling still counts.
                var rootLocation = DiagnosticsSourceDirectory.TryLocateDirectory(root);
                var finalRoot = rootLocation?.FinalPath;
                if (IsInside(parent, root) || IsInside(finalParent, root)
                    || (finalRoot is not null && (IsInside(parent, finalRoot) || IsInside(finalParent, finalRoot)))
                    || (rootLocation?.Identity is { } identity && above.Contains(identity)))
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException
            or NotSupportedException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>
    /// The identities of a folder and of every folder above it on the path as written, each
    /// with its links followed. A destination is inside a protected folder when that folder is
    /// among them, whatever the path is called: a share of this PC under another host name or
    /// address has a network final path that no text comparison can match. A folder that
    /// cannot be opened or reports no file ID contributes nothing.
    /// </summary>
    internal static HashSet<DiagnosticsFolderIdentity> IdentitiesAtAndAbove(string directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        var identities = new HashSet<DiagnosticsFolderIdentity>();
        for (var current = directory; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            if (DiagnosticsSourceDirectory.TryLocateDirectory(current)?.Identity is { } identity)
            {
                identities.Add(identity);
            }
        }

        return identities;
    }

    /// <summary>True when <paramref name="directory"/> is <paramref name="root"/> or lies below it.</summary>
    internal static bool IsInside(string directory, string root)
    {
        var parent = Path.TrimEndingDirectorySeparator(root);
        var candidate = Path.TrimEndingDirectorySeparator(directory);
        return candidate.Equals(parent, StringComparison.OrdinalIgnoreCase)
            || candidate.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private Bundle Collect(CancellationToken cancellationToken)
    {
        var created = _time.GetUtcNow();
        var entries = new List<BundleEntry>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ManifestEntryName };
        var budget = _limits.MaxBundleBytes - ManifestReserveBytes;

        var environment = Generated(DescribeEnvironment(created));
        var mods = Generated(DescribeInstalledMods());
        entries.Add(new BundleEntry(UniqueName(names, EnvironmentEntryName), environment, null, 0));
        entries.Add(new BundleEntry(UniqueName(names, InstalledModsEntryName), mods, null, 0));
        budget -= environment.Length + mods.Length;

        var sources = new Dictionary<string, object?>(StringComparer.Ordinal);
        var omitted = new List<Dictionary<string, object?>>();
        var candidates = new List<Candidate>();
        using var logs = OpenSource("logs", _logDirectory, LogFileName(), _limits.MaxLogFiles, LogEntryPrefix, sources, candidates);
        using var crashes = OpenSource("crashes", _crashDirectory, CrashFileName(), _limits.MaxCrashReports, CrashEntryPrefix, sources, candidates);

        // Newest first; once a file does not fit, every older file is left out as well.
        var full = false;
        var included = 0;
        foreach (var candidate in candidates.OrderByDescending(candidate => candidate.LastWriteTimeUtc)
            .ThenBy(candidate => candidate.Name, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entryName = UniqueName(names, candidate.Prefix + SanitizeEntryName(candidate.Name));
            if (full)
            {
                omitted.Add(Omitted(entryName, candidate.Source, "size-limit"));
                continue;
            }

            var bytes = candidate.Directory.TryRead(candidate.Name, _limits.MaxSourceFileBytes, out var problem);
            if (bytes is null)
            {
                omitted.Add(Omitted(entryName, candidate.Source, Reason(problem)));
                continue;
            }

            byte[] content;
            try
            {
                content = Utf8.GetBytes(_redactor.RedactDocument(Utf8.GetString(bytes)));
            }
#pragma warning disable CA1031 // Whatever went wrong, text that could not be redacted is never stored.
            catch (Exception exception) when (exception is not OperationCanceledException)
#pragma warning restore CA1031
            {
                // A time-out or malformed content leaves this one file out; the others are still bundled.
                omitted.Add(Omitted(entryName, candidate.Source, "redaction-failed"));
                continue;
            }

            if (content.Length > budget)
            {
                full = true;
                omitted.Add(Omitted(entryName, candidate.Source, "size-limit"));
                continue;
            }

            budget -= content.Length;
            included++;
            entries.Add(new BundleEntry(entryName, content, candidate.Source, candidate.LastWriteTimeUtc.Ticks));
        }

        // A source that turned into a link while it was read is not trusted after the fact.
        foreach (var (source, directory) in new[] { ("logs", logs), ("crashes", crashes) })
        {
            if (directory is not null && !directory.IsStillUnlinked())
            {
                throw new IOException($"The {source} source changed while it was read.");
            }
        }

        var truncated = omitted.Any(entry => (string?)entry["reason"] == "size-limit")
            || sources.Values.OfType<Dictionary<string, object?>>().Any(
                source => source.TryGetValue("beyondRetentionLimit", out var beyond) && beyond is int and > 0);
        var manifest = new Dictionary<string, object?>
        {
            ["format"] = "cryostation-diagnostics",
            ["formatVersion"] = 1,
            ["createdUtc"] = created.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            ["note"] = "Local export. The paths, the user name and the machine name that were recognised were "
                + "replaced with placeholders; this is best effort. Review the contents before sharing; "
                + "nothing was sent by Cryostation.",
            ["truncated"] = truncated,
            ["limits"] = new Dictionary<string, object?>
            {
                ["maxBundleBytes"] = _limits.MaxBundleBytes,
                ["maxSourceFileBytes"] = _limits.MaxSourceFileBytes,
                ["maxLogFiles"] = _limits.MaxLogFiles,
                ["maxCrashReports"] = _limits.MaxCrashReports
            },
            ["redactionPlaceholders"] = DiagnosticsRedactor.Placeholders,
            ["sources"] = sources,
            ["entries"] = entries.Select(entry => new Dictionary<string, object?>
            {
                ["name"] = entry.Name,
                ["source"] = entry.Source ?? "generated",
                ["bytes"] = entry.Content.Length
            }).ToList(),
            ["omitted"] = omitted
        };
        // The manifest holds only fixed words, numbers and the generated entry names.
        var manifestBytes = Generated(manifest);
        if (manifestBytes.Length > ManifestReserveBytes)
        {
            throw new InvalidDataException("The diagnostics manifest exceeded its reserved size.");
        }

        entries.Insert(0, new BundleEntry(ManifestEntryName, manifestBytes, null, 0));
        return new Bundle(entries, created, included, omitted.Count, truncated);
    }

    /// <summary>
    /// Opens one source directory and lists its newest allowlisted files. A missing or refused
    /// directory is recorded in the manifest and contributes nothing. When listing fails after
    /// the directory was opened, its handle is closed here, because the caller never receives it.
    /// </summary>
    internal static DiagnosticsSourceDirectory? OpenSource(
        string source,
        string? path,
        Regex allowedName,
        int retentionLimit,
        string prefix,
        Dictionary<string, object?> sources,
        List<Candidate> candidates)
    {
        var directory = DiagnosticsSourceDirectory.TryOpen(path, out var problem);
        if (directory is null)
        {
            sources[source] = new Dictionary<string, object?>
            {
                ["status"] = problem == DiagnosticsSourceProblem.Missing ? "missing" : "refused-" + Reason(problem)
            };
            return null;
        }

        try
        {
            var matching = directory.ListFiles(ScanLimit, out var scanLimitReached)
                .Where(file => allowedName.IsMatch(file.Name))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .ThenBy(file => file.Name, StringComparer.Ordinal)
                .ToList();
            candidates.AddRange(matching.Take(retentionLimit)
                .Select(file => new Candidate(directory, source, prefix, file.Name, file.LastWriteTimeUtc)));
            sources[source] = new Dictionary<string, object?>
            {
                ["status"] = "read",
                ["beyondRetentionLimit"] = Math.Max(0, matching.Count - retentionLimit),
                ["scanLimitReached"] = scanLimitReached
            };
            return directory;
        }
        catch
        {
            // The handle denies renaming and deleting the folder; it must not outlive a failed export.
            directory.Dispose();
            throw;
        }
    }

    private Dictionary<string, object?> DescribeEnvironment(DateTimeOffset created) => new()
    {
        ["application"] = "Cryostation",
        ["applicationVersion"] = _application.GetName().Version?.ToString() ?? "unknown",
        ["informationalVersion"] = RedactValue(
            _application.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown"),
        ["operatingSystem"] = RedactValue(RuntimeInformation.OSDescription),
        ["operatingSystemArchitecture"] = RuntimeInformation.OSArchitecture.ToString(),
        ["processArchitecture"] = RuntimeInformation.ProcessArchitecture.ToString(),
        ["runtime"] = RedactValue(RuntimeInformation.FrameworkDescription),
        ["createdUtc"] = created.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
    };

    private Dictionary<string, object?> DescribeInstalledMods()
    {
        InstalledModsSnapshot? snapshot = null;
        try
        {
            snapshot = _installedMods();
        }
#pragma warning disable CA1031 // An unreadable mod list is reported in the bundle; it must not stop the export.
        catch (Exception)
#pragma warning restore CA1031
        {
        }

        var mods = (snapshot?.Mods ?? [])
            .OrderBy(mod => mod.GameId, StringComparer.Ordinal)
            .ThenBy(mod => mod.ModId, StringComparer.Ordinal)
            .Take(MaxListedMods)
            .Select(mod => new Dictionary<string, object?>
            {
                ["gameId"] = RedactValue(mod.GameId),
                ["modId"] = RedactValue(mod.ModId),
                ["version"] = RedactValue(mod.Version.ToString()),
                // ADR 0015, section 9: one boolean per mod, nothing about the files themselves.
                ["hasPreloaderPatcher"] = mod.HasPreloaderPatcher
            })
            .ToList();
        return new Dictionary<string, object?>
        {
            ["available"] = snapshot is { IsAvailable: true },
            ["developmentPreview"] = snapshot?.IsDevelopmentPreview ?? false,
            ["count"] = snapshot?.Mods.Count ?? 0,
            ["mods"] = mods
        };
    }

    /// <summary>
    /// Serializes a document the exporter builds itself. Its property names and fixed words are
    /// the launcher's own vocabulary and are written as they are: replacing a name inside them
    /// would only give the name away. Values that come from the system or the ownership records
    /// are redacted one by one with <see cref="RedactValue"/> before they are put in.
    /// </summary>
    private static byte[] Generated(Dictionary<string, object?> document) =>
        Utf8.GetBytes(JsonSerializer.Serialize(document, JsonOptions));

    private string RedactValue(string value) => _redactor.Redact(value);

    private static Dictionary<string, object?> Omitted(string name, string source, string reason) => new()
    {
        ["name"] = name,
        ["source"] = source,
        ["reason"] = reason
    };

    private static string Reason(DiagnosticsSourceProblem problem) => problem switch
    {
        DiagnosticsSourceProblem.Missing => "missing",
        DiagnosticsSourceProblem.ReparsePoint => "reparse-point",
        DiagnosticsSourceProblem.NotARegularFile => "not-a-regular-file",
        DiagnosticsSourceProblem.HardLinked => "hard-linked",
        DiagnosticsSourceProblem.Relocated => "outside-source-directory",
        DiagnosticsSourceProblem.Locked => "locked",
        DiagnosticsSourceProblem.TooLarge => "too-large",
        _ => "unreadable"
    };

    /// <summary>
    /// Maps any file name to a flat entry name of ASCII letters, digits, '.', '_' and '-'. It
    /// cannot contain a separator, a drive, a parent reference or a leading dot.
    /// </summary>
    internal static string SanitizeEntryName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var builder = new StringBuilder(Math.Min(name.Length, MaxEntryNameLength));
        foreach (var character in name)
        {
            if (builder.Length == MaxEntryNameLength)
            {
                break;
            }

            builder.Append(char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-' ? character : '_');
        }

        var sanitized = builder.ToString().Replace("..", "_", StringComparison.Ordinal).TrimStart('.').TrimEnd('.', ' ');
        return sanitized.Length == 0 ? "file" : sanitized;
    }

    private static string UniqueName(HashSet<string> names, string name)
    {
        var candidate = name;
        for (var suffix = 2; !names.Add(candidate); suffix++)
        {
            var extension = Path.GetExtension(name);
            candidate = string.Create(
                CultureInfo.InvariantCulture,
                $"{name[..^extension.Length]}-{suffix}{extension}");
        }

        return candidate;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Nothing else can be done here; the outcome already reports that the export failed.
        }
    }

    // launcher-20261127.jsonl and the size-rolled launcher-20261127_001.jsonl, as LauncherLog writes them.
    [GeneratedRegex(@"\Alauncher-[0-9]{8}(?:_[0-9]{3,5})?\.jsonl\z", RegexOptions.CultureInvariant)]
    private static partial Regex LogFileName();

    // crash-<32 hex digits>.json, as FileCrashReportWriter writes them.
    [GeneratedRegex(@"\Acrash-[0-9a-f]{32}\.json\z", RegexOptions.CultureInvariant)]
    private static partial Regex CrashFileName();

    internal sealed record Candidate(
        DiagnosticsSourceDirectory Directory,
        string Source,
        string Prefix,
        string Name,
        DateTime LastWriteTimeUtc);

    private sealed record BundleEntry(string Name, byte[] Content, string? Source, long Order);

    private sealed record Bundle(
        IReadOnlyList<BundleEntry> Entries,
        DateTimeOffset Created,
        int IncludedFiles,
        int OmittedFiles,
        bool Truncated);
}

/// <summary>
/// Recognises a network path that leads back to this PC from its host name alone. Nothing is
/// resolved or contacted: the host is compared as text.
/// </summary>
internal static class DiagnosticsLocalShare
{
    /// <summary>
    /// True when the final path of a folder (<c>UNC\host\share\...</c>) names this PC as its
    /// host: the machine name, alone or as the first label of a full name; <c>localhost</c> or
    /// a name below it; the WSL share; or a loopback address in a spelling that a network
    /// path accepts. Such a share is another way to a local folder, and its final path does
    /// not say which one, so it is not used as a destination. A host that cannot be read fails
    /// closed. Another address or DNS alias of this PC is not recognised here.
    /// </summary>
    internal static bool IsShareOfThisComputer(string finalPath, string? machineName)
    {
        ArgumentNullException.ThrowIfNull(finalPath);
        const string prefix = @"UNC\";
        if (!finalPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var host = finalPath.AsSpan(prefix.Length);
        var end = host.IndexOf('\\');
        host = end < 0 ? host : host[..end];
        // host@SSL and host@8080 are the WebDAV spellings of a host.
        var at = host.IndexOf('@');
        host = (at < 0 ? host : host[..at]).TrimEnd('.');
        if (host.IsEmpty)
        {
            return true;
        }

        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || host.Equals("wsl$", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var machine = machineName.AsSpan().Trim();
        if (!machine.IsEmpty
            && host.StartsWith(machine, StringComparison.OrdinalIgnoreCase)
            && (host.Length == machine.Length || host[machine.Length] == '.'))
        {
            return true;
        }

        return IsLoopbackAddress(host);
    }

    private static bool IsLoopbackAddress(ReadOnlySpan<char> host)
    {
        if (TryReadIPv4(host, out var address))
        {
            return address >> 24 == 127;
        }

        // An IPv6 address in a network path is written in brackets, or with '-' for ':' and
        // 's' before a zone index in front of ".ipv6-literal.net".
        const string literalSuffix = ".ipv6-literal.net";
        string text;
        if (host.Length > 2 && host[0] == '[' && host[^1] == ']')
        {
            text = host[1..^1].ToString();
        }
        else if (host.EndsWith(literalSuffix, StringComparison.OrdinalIgnoreCase))
        {
            text = host[..^literalSuffix.Length].ToString().Replace('-', ':').Replace('s', '%').Replace('S', '%');
        }
        else
        {
            return false;
        }

        var zone = text.IndexOf('%', StringComparison.Ordinal);
        if (zone >= 0)
        {
            text = text[..zone];
        }

        Span<ushort> groups = stackalloc ushort[8];
        if (!TryReadIPv6(text, groups))
        {
            return false;
        }

        if ((groups[0] | groups[1] | groups[2] | groups[3] | groups[4]) != 0)
        {
            return false;
        }

        // ::1, or 127.x.x.x as an IPv4-mapped (::ffff:a.b.c.d) or IPv4-compatible (::a.b.c.d) address.
        return (groups[5] == 0 && groups[6] == 0 && groups[7] == 1)
            || ((groups[5] == 0xFFFF || groups[5] == 0) && groups[6] >> 8 == 127);
    }

    /// <summary>Four decimal numbers of at most 255, as a network path spells an IPv4 address.</summary>
    private static bool TryReadIPv4(ReadOnlySpan<char> text, out uint address)
    {
        address = 0;
        var parts = 0;
        while (true)
        {
            var dot = text.IndexOf('.');
            var part = dot < 0 ? text : text[..dot];
            if (part.Length is 0 or > 3 || part.ContainsAnyExceptInRange('0', '9'))
            {
                return false;
            }

            var value = uint.Parse(part, NumberStyles.None, CultureInfo.InvariantCulture);
            if (value > 255 || ++parts > 4)
            {
                return false;
            }

            address = (address << 8) | value;
            if (dot < 0)
            {
                return parts == 4;
            }

            text = text[(dot + 1)..];
        }
    }

    /// <summary>Reads an IPv6 address with at most one "::" and an optional IPv4 ending into eight groups.</summary>
    private static bool TryReadIPv6(string text, Span<ushort> groups)
    {
        groups.Clear();
        var gap = text.IndexOf("::", StringComparison.Ordinal);
        if (gap != text.LastIndexOf("::", StringComparison.Ordinal))
        {
            return false;
        }

        Span<ushort> head = stackalloc ushort[8];
        Span<ushort> tail = stackalloc ushort[8];
        int headCount;
        var tailCount = 0;
        if (gap < 0)
        {
            if (!TryReadGroups(text, head, out headCount) || headCount != 8)
            {
                return false;
            }
        }
        else if (!TryReadGroups(text.AsSpan(0, gap), head, out headCount)
            || !TryReadGroups(text.AsSpan(gap + 2), tail, out tailCount)
            || headCount + tailCount > 7)
        {
            return false;
        }

        head[..headCount].CopyTo(groups);
        tail[..tailCount].CopyTo(groups[(8 - tailCount)..]);
        return true;
    }

    private static bool TryReadGroups(ReadOnlySpan<char> text, Span<ushort> groups, out int count)
    {
        count = 0;
        if (text.IsEmpty)
        {
            return true;
        }

        while (true)
        {
            var colon = text.IndexOf(':');
            var part = colon < 0 ? text : text[..colon];
            if (colon < 0 && part.Contains('.'))
            {
                // Only the last part may be an IPv4 address; it fills two groups.
                if (count > 6 || !TryReadIPv4(part, out var address))
                {
                    return false;
                }

                groups[count++] = (ushort)(address >> 16);
                groups[count++] = (ushort)address;
                return true;
            }

            if (count == 8
                || part.Length is 0 or > 4
                || !ushort.TryParse(part, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var group))
            {
                return false;
            }

            groups[count++] = group;
            if (colon < 0)
            {
                return true;
            }

            text = text[(colon + 1)..];
        }
    }
}
