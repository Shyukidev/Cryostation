using Launcher.Core;
using Launcher.Core.Launching;
using Launcher.Infrastructure.Launching;

namespace Launcher.Infrastructure.Tests.Launching;

public sealed class WindowsGameLaunchPlannerTests : IDisposable
{
    private readonly TemporaryDirectory _directory = new();
    private readonly WindowsGameLaunchPlanner _planner = new();
    private readonly string _root;
    private readonly string _bin;
    private readonly string _executable;

    public WindowsGameLaunchPlannerTests()
    {
        _root = Path.Combine(_directory.Path, "Game Root é");
        _bin = Path.Combine(_root, "Bin Folder");
        Directory.CreateDirectory(_bin);
        _executable = Path.Combine(_bin, "Game ✓.exe");
        File.WriteAllText(_executable, "not a real program; never started by these tests");
    }

    public void Dispose() => _directory.Dispose();

    private string Outside => Directory.CreateDirectory(Path.Combine(_directory.Path, "Outside")).FullName;

    [Fact]
    public void AValidLaunchResolvesFinalPathsAndKeepsTheArguments()
    {
        string[] arguments = ["", "with space", "%PATH%"];
        using var plan = Plan(executable: _executable, profile: new GameLaunchProfile("inscryption", arguments, _root));

        Assert.Equal(_executable, plan.ExecutablePath);
        Assert.Equal(_executable, plan.ResolvedExecutablePath, ignoreCase: true);
        Assert.Equal(_root, plan.WorkingDirectory, ignoreCase: true);
        Assert.Equal(arguments, plan.Arguments);
    }

    [Fact]
    public void TheDefaultWorkingDirectoryIsTheExecutableFolder()
    {
        using var plan = Plan();
        Assert.Equal(_bin, plan.WorkingDirectory, ignoreCase: true);
    }

    [Fact]
    public void AGameFolderWithATrailingSeparatorIsAccepted()
    {
        using var plan = Plan(root: _root + "\\");
        Assert.Equal(_executable, plan.ResolvedExecutablePath, ignoreCase: true);
    }

    [Fact]
    public void AnUnavailableOrUnconfiguredGameIsRejected()
    {
        AssertRejected(GameLaunchError.GameNotAvailable, new GameInstallation("skul", _root, GameInstallationOrigin.Manual, false, _executable));
        AssertRejected(GameLaunchError.ExecutableNotConfigured, new GameInstallation("skul", _root, GameInstallationOrigin.Steam, true));
    }

    [Fact]
    public void AMissingGameFolderOrExecutableIsReported()
    {
        AssertRejected(GameLaunchError.ExecutableNotFound, executable: Path.Combine(_bin, "Missing.exe"));
        AssertRejected(GameLaunchError.ExecutableNotFound, executable: Path.Combine(_root, "Missing Folder", "Game.exe"));
        var missingRoot = Path.Combine(_directory.Path, "Missing Root");
        AssertRejected(GameLaunchError.GameNotAvailable, root: missingRoot, executable: Path.Combine(missingRoot, "Game.exe"));
    }

    [Theory]
    [InlineData("Game.bat")]
    [InlineData("Game.cmd")]
    [InlineData("Game.com")]
    [InlineData("Game.lnk")]
    [InlineData("Game.ps1")]
    [InlineData("Game.url")]
    [InlineData("Game")]
    public void OnlyExeFilesAreAccepted(string name)
    {
        var path = Path.Combine(_bin, name);
        File.WriteAllText(path, "echo never run");
        AssertRejected(GameLaunchError.UnsupportedExecutableType, executable: path);
    }

    [Theory]
    [InlineData("\\\\server\\share\\Game.exe")]
    [InlineData("\\\\?\\{root}\\Bin Folder\\Game ✓.exe")]
    [InlineData("\\\\.\\{root}\\Bin Folder\\Game ✓.exe")]
    [InlineData("{root}\\Bin Folder\\Game ✓.exe:hidden.exe")]
    [InlineData("{root}\\Bin Folder\\..\\Bin Folder\\Game ✓.exe")]
    [InlineData("{root}\\Bin Folder\\.\\Game ✓.exe")]
    [InlineData("{root}\\Bin Folder\\CON.exe")]
    [InlineData("{root}\\Bin Folder\\Game ✓.exe.")]
    [InlineData("{root}\\Bin Folder\\Game ✓.exe ")]
    [InlineData("{root}\\Bin Folder\\\\Game ✓.exe")]
    public void DeviceUncStreamAndNonCanonicalPathsAreRejected(string template)
    {
        AssertRejected(GameLaunchError.InvalidExecutablePath, executable: template.Replace("{root}", _root, StringComparison.Ordinal));
    }

    [Fact]
    public void AnExecutableOutsideTheGameFolderIsRejected()
    {
        var outside = Path.Combine(Outside, "Other.exe");
        File.WriteAllText(outside, "x");
        AssertRejected(GameLaunchError.ExecutableOutsideGameRoot, executable: outside);
        AssertRejected(GameLaunchError.ExecutableOutsideGameRoot, root: _bin + " Sibling", executable: _executable);
    }

    [Fact]
    public void AFolderNamedLikeAnExecutableIsRejected()
    {
        var folder = Path.Combine(_bin, "Folder.exe");
        Directory.CreateDirectory(folder);
        AssertRejected(GameLaunchError.ExecutableNotAllowed, executable: folder);
    }

    [Fact]
    public void AnExecutableSymbolicLinkIsRejectedEvenWhenItPointsInsideTheGame()
    {
        var link = Path.Combine(_bin, "Link.exe");
        if (!FileSystemLinks.TryCreateFileLink(link, _executable))
        {
            Assert.Skip("Creating file symbolic links requires Developer Mode or the symbolic-link privilege.");
        }

        AssertRejected(GameLaunchError.ExecutableNotAllowed, executable: link);
        var outsideTarget = Path.Combine(Outside, "Target.exe");
        File.WriteAllText(outsideTarget, "x");
        var escape = Path.Combine(_bin, "Escape.exe");
        Assert.True(FileSystemLinks.TryCreateFileLink(escape, outsideTarget));
        AssertRejected(GameLaunchError.ExecutableNotAllowed, executable: escape);
    }

    [Fact]
    public void ADirectoryLinkInsideTheGameThatLeadsOutsideIsRejected()
    {
        var outsideExecutable = Path.Combine(Outside, "Game ✓.exe");
        File.WriteAllText(outsideExecutable, "x");
        var link = Path.Combine(_root, "Linked Folder");
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(link, Outside));

        AssertRejected(GameLaunchError.ExecutableOutsideGameRoot, executable: Path.Combine(link, "Game ✓.exe"));
        AssertRejected(
            GameLaunchError.WorkingDirectoryOutsideGameRoot,
            profile: new GameLaunchProfile("inscryption", workingDirectory: link));
    }

    [Fact]
    public void AGameFolderThatIsALinkIsResolvedToItsTarget()
    {
        var alias = Path.Combine(_directory.Path, "Alias Root");
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(alias, _root));

        using var plan = Plan(root: alias, executable: Path.Combine(alias, "Bin Folder", "Game ✓.exe"));
        Assert.Equal(_executable, plan.ResolvedExecutablePath, ignoreCase: true);
        Assert.Equal(_bin, plan.WorkingDirectory, ignoreCase: true);
    }

    [Fact]
    public void AGameFolderThatResolvesToADriveRootIsRejected()
    {
        AssertRejected(GameLaunchError.InvalidGameFolder, root: Path.GetPathRoot(_root)!, executable: _executable);
        var alias = Path.Combine(_directory.Path, "Drive Alias");
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(alias, Path.GetPathRoot(_root)!));
        AssertRejected(GameLaunchError.InvalidGameFolder, root: alias, executable: Path.Combine(alias, "Game.exe"));
    }

    [Fact]
    public void AGameFolderThatIsAFileIsRejected()
    {
        var file = Path.Combine(_directory.Path, "Root File");
        File.WriteAllText(file, "x");
        AssertRejected(GameLaunchError.InvalidGameFolder, root: file, executable: Path.Combine(file, "Game.exe"));
    }

    [Fact]
    public void AHardLinkedExecutableInsideTheGameIsAllowed()
    {
        // Documented: a hard link is an ordinary file name inside the game folder.
        var original = Path.Combine(Outside, "Original.exe");
        File.WriteAllText(original, "x");
        var link = Path.Combine(_bin, "Hard Linked.exe");
        Assert.True(FileSystemLinks.TryCreateHardLink(link, original));

        using var plan = Plan(executable: link);
        Assert.Equal(link, plan.ResolvedExecutablePath, ignoreCase: true);
    }

    [Fact]
    public void WorkingDirectoryProblemsAreReported()
    {
        AssertRejected(GameLaunchError.WorkingDirectoryNotFound, profile: new GameLaunchProfile("skul", workingDirectory: Path.Combine(_root, "Missing")));
        AssertRejected(GameLaunchError.WorkingDirectoryNotFound, profile: new GameLaunchProfile("skul", workingDirectory: _executable));
        AssertRejected(GameLaunchError.WorkingDirectoryOutsideGameRoot, profile: new GameLaunchProfile("skul", workingDirectory: Outside));
        AssertRejected(GameLaunchError.WorkingDirectoryOutsideGameRoot, profile: new GameLaunchProfile("skul", workingDirectory: _directory.Path));
        AssertRejected(GameLaunchError.InvalidWorkingDirectory, profile: new GameLaunchProfile("skul", workingDirectory: "Bin Folder"));
        AssertRejected(GameLaunchError.InvalidWorkingDirectory, profile: new GameLaunchProfile("skul", workingDirectory: _root + "\\..\\Outside"));
    }

    [Fact]
    public void InvalidArgumentsAreRejectedBeforeAnyFileIsOpened()
    {
        AssertRejected(GameLaunchError.InvalidArguments, profile: new GameLaunchProfile("skul", ["line\nbreak"]));
        AssertRejected(GameLaunchError.InvalidArguments, profile: new GameLaunchProfile("skul", [new string('a', 257)]));
        AssertRejected(GameLaunchError.InvalidArguments, profile: new GameLaunchProfile("skul", [.. Enumerable.Repeat("a", 33)]));
    }

    [Fact]
    public void ThePlanPreventsReplacingTheExecutableAndItsFolderUntilDisposed()
    {
        var renamed = Path.Combine(_bin, "Renamed.exe");
        var movedFolder = Path.Combine(_root, "Moved Folder");
        var movedRoot = Path.Combine(_directory.Path, "Moved Root");
        using (Plan())
        {
            Assert.ThrowsAny<IOException>(() => File.Move(_executable, renamed));
            Assert.ThrowsAny<Exception>(() => File.Delete(_executable));
            Assert.ThrowsAny<IOException>(() => File.OpenWrite(_executable).Dispose());
            Assert.ThrowsAny<Exception>(() => Directory.Move(_bin, movedFolder));
            Assert.ThrowsAny<Exception>(() => Directory.Move(_root, movedRoot));
            Assert.True(File.Exists(_executable));
            Assert.True(Directory.Exists(_bin));
        }

        File.Move(_executable, renamed);
        Directory.Move(_bin, movedFolder);
        Assert.True(File.Exists(Path.Combine(movedFolder, "Renamed.exe")));
    }

    [Fact]
    public void ThePlanPreventsReplacingAConfiguredWorkingDirectoryUntilDisposed()
    {
        var data = Path.Combine(_root, "Data");
        Directory.CreateDirectory(data);
        using (Plan(profile: new GameLaunchProfile("skul", workingDirectory: data)))
        {
            Assert.ThrowsAny<Exception>(() => Directory.Move(data, Path.Combine(_root, "Data Moved")));
            Assert.ThrowsAny<Exception>(() => Directory.Delete(data));
        }

        Directory.Move(data, Path.Combine(_root, "Data Moved"));
    }

    [Fact]
    public void ARejectedPlanReleasesEveryHandle()
    {
        AssertRejected(GameLaunchError.WorkingDirectoryNotFound, profile: new GameLaunchProfile("skul", workingDirectory: Path.Combine(_root, "Missing")));

        File.Move(_executable, Path.Combine(_bin, "Renamed.exe"));
    }

    private GameLaunchPlan Plan(string? root = null, string? executable = null, GameLaunchProfile? profile = null) =>
        _planner.Plan(
            new GameInstallation("skul", root ?? _root, GameInstallationOrigin.Manual, true, executable ?? _executable),
            profile ?? new GameLaunchProfile("skul"));

    private void AssertRejected(GameLaunchError expected, string? root = null, string? executable = null, GameLaunchProfile? profile = null)
    {
        var exception = Assert.Throws<GameLaunchException>(() => Plan(root, executable, profile).Dispose());
        Assert.Equal(expected, exception.Error);
        Assert.DoesNotContain(_directory.Path, exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    private void AssertRejected(GameLaunchError expected, GameInstallation installation)
    {
        var exception = Assert.Throws<GameLaunchException>(() => _planner.Plan(installation, new GameLaunchProfile("skul")).Dispose());
        Assert.Equal(expected, exception.Error);
    }
}
