namespace Launcher.Infrastructure.Tests;

internal sealed class TemporaryDirectory : IDisposable
{
    public TemporaryDirectory()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), $"UniversalModLauncher.Tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
        RemoveLinks(new DirectoryInfo(Path));
        Directory.Delete(Path, recursive: true);
    }

    // A recursive delete cannot remove a junction without administrator rights, so links
    // are removed first, one by one, without following them.
    private static void RemoveLinks(DirectoryInfo directory)
    {
        foreach (var child in directory.EnumerateDirectories())
        {
            if (child.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                child.Delete();
            }
            else
            {
                RemoveLinks(child);
            }
        }
    }
}
