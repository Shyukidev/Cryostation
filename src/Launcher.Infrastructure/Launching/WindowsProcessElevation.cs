using Launcher.Core.Launching;

namespace Launcher.Infrastructure.Launching;

/// <summary>Reports whether the launcher runs with an elevated (administrator) token.</summary>
public sealed class WindowsProcessElevation : IProcessElevation
{
    /// <summary>Throws when the token cannot be queried; callers must then refuse to launch.</summary>
    public bool IsElevated() => Environment.IsPrivilegedProcess;
}
