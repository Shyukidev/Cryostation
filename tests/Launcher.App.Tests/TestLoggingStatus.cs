using Launcher.Infrastructure.Logging;

namespace Launcher.App.Tests;

internal sealed class TestLoggingStatus : ILoggingStatus
{
    public bool IsUnavailable { get; private set; }

    public event EventHandler? BecameUnavailable;

    public void Fail()
    {
        IsUnavailable = true;
        BecameUnavailable?.Invoke(this, EventArgs.Empty);
    }
}
