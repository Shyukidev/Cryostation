namespace Launcher.Infrastructure.Diagnostics;

public interface ICrashReportStatus
{
    bool IsUnavailable { get; }
    event EventHandler? BecameUnavailable;
}

public enum CrashOrigin
{
    MainLoop,
    Dispatcher,
    BackgroundThread,
    UnobservedTask
}

public enum CrashReportResult
{
    Saved,
    Unavailable,
    StorageFull
}
