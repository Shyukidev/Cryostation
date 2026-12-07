namespace Launcher.Infrastructure.Logging;

public interface ILoggingStatus
{
    bool IsUnavailable { get; }

    event EventHandler? BecameUnavailable;
}
