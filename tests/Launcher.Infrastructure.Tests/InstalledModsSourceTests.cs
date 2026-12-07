using Launcher.Catalog;
using Launcher.Core.Catalog;
using Launcher.Core.Mods;
using Launcher.Infrastructure.Mods;

namespace Launcher.Infrastructure.Tests;

/// <summary>
/// Production reports no installed mods. Only the development preview reads a file, and a bad
/// file never produces partial state or a problem that exposes a path.
/// </summary>
public sealed class InstalledModsSourceTests : IDisposable
{
    private const string ValidDocument =
        "{\"schemaVersion\":1,\"installedMods\":[{\"gameId\":\"inscryption\",\"modId\":\"sample-mod\",\"version\":\"1.2.3\"}]}";

    private readonly TemporaryDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    [Fact]
    public void TheProductionSourceReportsNoInstalledMods()
    {
        var snapshot = new EmptyInstalledModsSource().GetSnapshot();

        Assert.Empty(snapshot.Mods);
        Assert.False(snapshot.IsDevelopmentPreview);
    }

    [Fact]
    public void ADevelopmentFileIsReadAsAnInstalledStatePreview()
    {
        var result = DevelopmentInstalledModsSource.Load(Write(ValidDocument));

        Assert.Null(result.Problem);
        var snapshot = result.Source.GetSnapshot();
        Assert.True(snapshot.IsDevelopmentPreview);
        var mod = Assert.Single(snapshot.Mods);
        Assert.Equal(new InstalledModInfo("inscryption", "sample-mod", SemanticVersion.Parse("1.2.3")), mod);
        Assert.Single(snapshot.ForGame("inscryption"));
        Assert.Empty(snapshot.ForGame("skul"));
    }

    [Fact]
    public void TheGeneratedFixtureFileLoadsAndMatchesTheFixtureCatalog()
    {
        var result = DevelopmentInstalledModsSource.Load(Path.Combine(TestFixtures.FixtureDirectory, "installed-state.json"));

        Assert.Null(result.Problem);
        var snapshot = result.Source.GetSnapshot();
        Assert.True(snapshot.IsDevelopmentPreview);
        Assert.Equal(2, snapshot.Mods.Count);
        foreach (var installed in snapshot.Mods)
        {
            var mod = Assert.Single(TestFixtures.Catalog.Mods, candidate => candidate.Id == installed.ModId);
            Assert.Contains(installed.GameId, mod.SupportedGameIds);
            Assert.Contains(mod.Releases, release => release.Version == installed.Version);
        }
    }

    [Fact]
    public void ALoadedPreviewIsStableAndNeverReadsTheFileAgain()
    {
        var path = Write(ValidDocument);
        var result = DevelopmentInstalledModsSource.Load(path);
        File.WriteAllText(path, "not json any more");

        Assert.Same(result.Source.GetSnapshot(), result.Source.GetSnapshot());
        Assert.Single(result.Source.GetSnapshot().Mods);
    }

    [Fact]
    public void LoadingDoesNotChangeTheFile()
    {
        var path = Write(ValidDocument);
        var before = File.ReadAllBytes(path);

        _ = DevelopmentInstalledModsSource.Load(path);

        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"schemaVersion\":2,\"installedMods\":[]}")]
    [InlineData("{\"schemaVersion\":1}")]
    [InlineData("{\"schemaVersion\":1,\"installedMods\":[],\"extra\":true}")]
    [InlineData("{\"schemaVersion\":1,\"installedMods\":[{\"gameId\":\"Bad Id\",\"modId\":\"m\",\"version\":\"1.0.0\"}]}")]
    [InlineData("{\"schemaVersion\":1,\"installedMods\":[{\"gameId\":\"g\",\"modId\":\"m\",\"version\":\"1.0\"}]}")]
    [InlineData("{\"schemaVersion\":1,\"installedMods\":[{\"gameId\":\"g\",\"modId\":\"m\",\"version\":\"1.0.0\"},{\"gameId\":\"g\",\"modId\":\"m\",\"version\":\"1.1.0\"}]}")]
    public void AnInvalidFileProducesAProblemAndNoMods(string content)
    {
        var path = Write(content);

        var result = DevelopmentInstalledModsSource.Load(path);

        AssertFailedWithoutPaths(result);
    }

    [Fact]
    public void AMissingFileProducesAProblemAndNoMods()
    {
        var result = DevelopmentInstalledModsSource.Load(Path.Combine(_directory.Path, "missing-state.json"));

        AssertFailedWithoutPaths(result);
    }

    [Fact]
    public void ADirectoryIsNotAnInstalledStateFile()
    {
        var folder = Path.Combine(_directory.Path, "state.json");
        Directory.CreateDirectory(folder);

        AssertFailedWithoutPaths(DevelopmentInstalledModsSource.Load(folder));
    }

    [Fact]
    public void AnOversizedFileIsRejectedBeforeItIsParsed()
    {
        var path = Path.Combine(_directory.Path, "large-state.json");
        File.WriteAllText(path, new string(' ', InstalledStateLimits.MaxDocumentBytes + 1));

        var result = DevelopmentInstalledModsSource.Load(path);

        AssertFailedWithoutPaths(result);
        Assert.Contains("size limit", result.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void AFileThatIsALinkIsNotRead()
    {
        var target = Write(ValidDocument);
        var link = Path.Combine(_directory.Path, "linked-state.json");
        if (!FileSystemLinks.TryCreateFileLink(link, target))
        {
            Assert.Skip("Creating file symbolic links requires Developer Mode or the symbolic-link privilege.");
        }

        AssertFailedWithoutPaths(DevelopmentInstalledModsSource.Load(link));
    }

    [Fact]
    public void ALockedFileIsReportedWithoutPartialState()
    {
        var path = Write(ValidDocument);
        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        AssertFailedWithoutPaths(DevelopmentInstalledModsSource.Load(path));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void ABlankPathIsRejected(string path) =>
        Assert.Throws<ArgumentException>(() => DevelopmentInstalledModsSource.Load(path));

    private void AssertFailedWithoutPaths(DevelopmentInstalledModsLoadResult result)
    {
        Assert.NotNull(result.Problem);
        Assert.DoesNotContain(_directory.Path, result.Problem, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Path.GetFileName(_directory.Path), result.Problem, StringComparison.OrdinalIgnoreCase);
        var snapshot = result.Source.GetSnapshot();
        Assert.Empty(snapshot.Mods);
        Assert.False(snapshot.IsDevelopmentPreview);
    }

    private string Write(string content)
    {
        var path = Path.Combine(_directory.Path, $"state-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, content);
        return path;
    }
}
