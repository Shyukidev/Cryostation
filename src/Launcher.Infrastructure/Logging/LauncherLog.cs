using System.Security;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Json;

namespace Launcher.Infrastructure.Logging;

public sealed class LauncherLog : ILoggingStatus, ILoggingFailureListener, IDisposable
{
    private const long MaximumFileSizeBytes = 1_048_576;
    /// <summary>The number of log files kept; the diagnostics export bundles at most this many.</summary>
    internal const int RetainedFileCount = 7;

    private readonly Logger _logger;
    private int _unavailable;
    private int _disposed;

    public LauncherLog(string? directory)
    {
        if (directory is not null && !Path.IsPathFullyQualified(directory))
        {
            throw new ArgumentException("The log directory must be an absolute path.", nameof(directory));
        }

        if (directory is null)
        {
            ReportUnavailable();
            _logger = new LoggerConfiguration().CreateLogger();
            return;
        }

        try
        {
            Directory.CreateDirectory(directory);
            _logger = new LoggerConfiguration()
                .MinimumLevel.Information()
                .WriteTo.Fallible(
                    sink => sink.File(
                        new JsonFormatter(),
                        Path.Combine(directory, "launcher-.jsonl"),
                        rollingInterval: RollingInterval.Day,
                        fileSizeLimitBytes: MaximumFileSizeBytes,
                        rollOnFileSizeLimit: true,
                        retainedFileCountLimit: RetainedFileCount,
                        shared: true),
                    this)
                .CreateLogger();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            ReportUnavailable();
            _logger = new LoggerConfiguration().CreateLogger();
        }
    }

    public bool IsUnavailable => Volatile.Read(ref _unavailable) != 0;

    public event EventHandler? BecameUnavailable;

    internal Serilog.ILogger Logger => _logger;

    void ILoggingFailureListener.OnLoggingFailed(
        object sender,
        LoggingFailureKind kind,
        string message,
        IReadOnlyCollection<LogEvent>? events,
        Exception? exception)
    {
        ReportUnavailable();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _logger.Dispose();
        }
    }

    private void ReportUnavailable()
    {
        if (Interlocked.Exchange(ref _unavailable, 1) == 0)
        {
            BecameUnavailable?.Invoke(this, EventArgs.Empty);
        }
    }
}
