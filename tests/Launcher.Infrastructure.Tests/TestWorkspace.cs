using Launcher.Core.Installations;
using Launcher.Infrastructure.Installations;

namespace Launcher.Infrastructure.Tests;

/// <summary>
/// Stands in for the workspace provider in tests: records the identity of an existing temporary
/// folder as a checked workspace. Production code gets one only from the provider.
/// </summary>
internal static class TestWorkspace
{
    public static VerifiedWorkspace Verify(string path)
    {
        using var root = new WindowsInstallationFileSystem().OpenRoot(path);
        return new VerifiedWorkspace(path, root.Id);
    }
}
