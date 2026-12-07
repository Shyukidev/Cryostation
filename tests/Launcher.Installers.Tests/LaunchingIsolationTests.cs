using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Launcher.Installers.Tests;

public sealed class LaunchingIsolationTests
{
    [Fact]
    public void TheInstallerBackendDoesNotReferenceGameLaunching()
    {
        var assembly = typeof(BepInExInstaller).Assembly;
        using var stream = File.OpenRead(assembly.Location);
        using var reader = new PEReader(stream);
        var metadata = reader.GetMetadataReader();
        var referenced = metadata.TypeReferences
            .Select(handle => metadata.GetString(metadata.GetTypeReference(handle).Namespace))
            .ToHashSet(StringComparer.Ordinal);
        var defined = metadata.TypeDefinitions
            .Select(handle => metadata.GetString(metadata.GetTypeDefinition(handle).Namespace))
            .ToHashSet(StringComparer.Ordinal);

        Assert.Contains("Launcher.Core.Installations", referenced);
        Assert.DoesNotContain(referenced, IsLaunching);
        Assert.DoesNotContain(defined, IsLaunching);
        Assert.DoesNotContain(
            metadata.TypeReferences,
            handle => metadata.GetString(metadata.GetTypeReference(handle).Namespace) == "System.Diagnostics" &&
                metadata.GetString(metadata.GetTypeReference(handle).Name) is "Process" or "ProcessStartInfo");
    }

    private static bool IsLaunching(string name) =>
        name.EndsWith(".Launching", StringComparison.Ordinal) || name.Contains(".Launching.", StringComparison.Ordinal);
}
