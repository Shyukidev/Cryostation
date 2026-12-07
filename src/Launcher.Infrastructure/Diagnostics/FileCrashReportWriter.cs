using System.Reflection;

namespace Launcher.Infrastructure.Diagnostics;

public sealed class FileCrashReportWriter : ICrashReportStatus
{
    public const int MaximumReports = 20;
    private readonly string? _directory;
    private readonly Assembly _application;
    private readonly object _gate = new();
    private int _unavailable;

    public FileCrashReportWriter(string? directory, Assembly application)
    {
        ArgumentNullException.ThrowIfNull(application);
        if (directory is not null &&
            (!Path.IsPathFullyQualified(directory) || directory.StartsWith(@"\\", StringComparison.Ordinal)))
        {
            throw new ArgumentException("Crash reports require an absolute local directory.", nameof(directory));
        }

        _directory = directory;
        _application = application;
        try
        {
            PrepareDirectory();
            using var lease = AcquireWriter();
            if (StorageIsFull())
            {
                MarkUnavailable();
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            MarkUnavailable();
        }
    }

    public bool IsUnavailable => Volatile.Read(ref _unavailable) != 0;
    public event EventHandler? BecameUnavailable;

    public CrashReportResult Write(Exception? exception, CrashOrigin origin)
    {
        if (!Enum.IsDefined(origin))
        {
            throw new ArgumentOutOfRangeException(nameof(origin));
        }

        lock (_gate)
        {
            return WriteCore(exception, origin);
        }
    }

    private CrashReportResult WriteCore(Exception? exception, CrashOrigin origin)
    {
        // This is a last-chance reporting boundary: any failure becomes an explicit failed-save result.
        try
        {
            var document = CrashReportDocument.Create(exception, origin, _application);
            PrepareDirectory();
            using var lease = AcquireWriter();
            if (StorageIsFull())
            {
                MarkUnavailable();
                return CrashReportResult.StorageFull;
            }

            var name = "crash-" + Guid.NewGuid().ToString("N");
            var temporary = Path.Combine(_directory!, name + ".tmp");
            var destination = Path.Combine(_directory!, name + ".json");
            using (var file = new FileStream(
                temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                file.Write(document);
                file.Flush(flushToDisk: true);
            }

            File.Move(temporary, destination, overwrite: false);
            return CrashReportResult.Saved;
        }
        catch (Exception)
        {
            MarkUnavailable();
            return CrashReportResult.Unavailable;
        }
    }

    private void PrepareDirectory()
    {
        if (_directory is null)
        {
            throw new IOException("The report directory is unavailable.");
        }

        if (OperatingSystem.IsWindows() && !IsLocalWritableDrive(new DriveInfo(Path.GetPathRoot(_directory)!).DriveType))
        {
            throw new IOException("Crash reports require local storage.");
        }

        RejectLinkedAncestors();
        Directory.CreateDirectory(_directory);
        RejectLinkedAncestors();
    }

    private void RejectLinkedAncestors()
    {
        for (var current = new DirectoryInfo(_directory!); current is not null; current = current.Parent)
        {
            try
            {
                if ((File.GetAttributes(current.FullName) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new IOException("Linked report directories are not supported.");
                }
            }
            catch (FileNotFoundException)
            {
                // Missing ancestors will be created only after all existing ancestors have been checked.
            }
            catch (DirectoryNotFoundException)
            {
            }
        }
    }

    internal static bool IsLocalWritableDrive(DriveType type) =>
        type is DriveType.Fixed or DriveType.Removable or DriveType.Ram;

    private FileStream AcquireWriter() => new(
        Path.Combine(_directory!, ".writer.lock"),
        FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);

    private bool StorageIsFull() => Directory.EnumerateFileSystemEntries(_directory!)
        .Where(path => Path.GetFileName(path) != ".writer.lock")
        .Take(MaximumReports).Count() >= MaximumReports;

    private void MarkUnavailable()
    {
        if (Interlocked.Exchange(ref _unavailable, 1) == 0)
        {
            try
            {
                BecameUnavailable?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception)
            {
                // A failed status subscriber must not escape this last-chance reporting boundary.
                // IsUnavailable and the failed-save result still expose the storage failure.
            }
        }
    }
}
