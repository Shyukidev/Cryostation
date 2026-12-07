using Launcher.Core.Launching;
using Launcher.Infrastructure.GameLibrary;
using Launcher.Infrastructure.Launching;

namespace Launcher.Infrastructure.Tests.Launching;

/// <summary>
/// The Steam client plan of ADR 0012 against temporary folders: an empty file named
/// <c>steam.exe</c> stands in for the client. Nothing is started; the planner only opens files.
/// </summary>
public sealed class WindowsSteamClientPlannerTests : IDisposable
{
    private readonly TemporaryDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    private string SteamFolder(string name = "Steam")
    {
        var folder = Path.Combine(_directory.Path, name);
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "steam.exe"), []);
        return folder;
    }

    private static WindowsSteamClientPlanner Planner(params string[] roots) => new(new FixedRoots(roots));

    [Fact]
    public void TheClientInTheSteamFolderIsPlannedWithApplaunchTheAppIdAndTheArgumentsAndHeldUntilDisposed()
    {
        var folder = SteamFolder();

        var plan = Planner(folder).Plan("1092790", ["-windowed", "-screen-width", "1920"]);

        Assert.Equal(Path.Combine(folder, "steam.exe"), plan.ResolvedExecutablePath, ignoreCase: true);
        Assert.Equal(["-applaunch", "1092790", "-windowed", "-screen-width", "1920"], plan.Arguments);
        Assert.Equal(folder, plan.WorkingDirectory, ignoreCase: true);
        // Held without write or delete sharing until the process has started.
        Assert.ThrowsAny<IOException>(() => File.OpenWrite(plan.ResolvedExecutablePath).Dispose());
        Assert.ThrowsAny<IOException>(() => File.Delete(plan.ResolvedExecutablePath));
        plan.Dispose();
        File.OpenWrite(Path.Combine(folder, "steam.exe")).Dispose();
    }

    [Fact]
    public void TheClientIsStartedLikeAGameWithoutAShellAndWithEachArgumentPassedAlone()
    {
        var folder = SteamFolder();
        using var plan = Planner(folder).Plan("1092790", ["-windowed", @"C:\x"]);

        var start = WindowsGameProcessLauncher.CreateStartInfo(plan);

        Assert.False(start.UseShellExecute);
        Assert.Equal(string.Empty, start.Verb);
        Assert.Equal(string.Empty, start.Arguments);
        Assert.Equal(["-applaunch", "1092790", "-windowed", @"C:\x"], start.ArgumentList);
        Assert.Equal(plan.ResolvedExecutablePath, start.FileName);
        Assert.DoesNotContain("steam:", start.FileName, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AClientTheLauncherStartsGetsTheSameEnvironmentScrubAsAGame()
    {
        // Unique names, so tests running at the same time are not affected. When Steam starts with the
        // game, the game inherits this environment; an already running Steam keeps its own (ADR 0012).
        var suffix = Guid.NewGuid().ToString("N");
        var runtimeRoot = "DOTNET_ROOT_CRYO_TEST_" + suffix;
        var doorstop = "DOORSTOP_CRYO_TEST_" + suffix;
        var kept = "CRYO_TEST_KEEP_" + suffix;
        Environment.SetEnvironmentVariable(runtimeRoot, @"C:\evil-runtime");
        Environment.SetEnvironmentVariable(doorstop, "evil.dll");
        Environment.SetEnvironmentVariable(kept, "value");
        try
        {
            var folder = SteamFolder();
            using var plan = Planner(folder).Plan("1092790", []);

            var start = WindowsGameProcessLauncher.CreateStartInfo(plan);

            Assert.False(start.Environment.ContainsKey(runtimeRoot));
            Assert.False(start.Environment.ContainsKey(doorstop));
            Assert.Equal("value", start.Environment[kept]);
            Assert.DoesNotContain(start.Environment.Keys, WindowsGameProcessLauncher.IsInjectionVariable);
        }
        finally
        {
            Environment.SetEnvironmentVariable(runtimeRoot, null);
            Environment.SetEnvironmentVariable(doorstop, null);
            Environment.SetEnvironmentVariable(kept, null);
        }
    }

    [Fact]
    public void TheFirstFolderThatPassesEveryCheckIsUsed()
    {
        var empty = Directory.CreateDirectory(Path.Combine(_directory.Path, "NoClient")).FullName;
        var folder = SteamFolder("Second");

        using var plan = Planner("relative\\Steam", @"\\server\share\Steam", empty, folder).Plan("1147560", []);

        Assert.Equal(Path.Combine(folder, "steam.exe"), plan.ResolvedExecutablePath, ignoreCase: true);
        Assert.Equal(["-applaunch", "1147560"], plan.Arguments);
    }

    [Fact]
    public void OnlyAMissingClientIsReportedAsNotFound()
    {
        var empty = Directory.CreateDirectory(Path.Combine(_directory.Path, "NoClient")).FullName;

        Assert.Equal(GameLaunchError.SteamNotFound, Refusal(() => Planner().Plan("1092790", [])));
        Assert.Equal(GameLaunchError.SteamNotFound, Refusal(() => Planner(empty, Path.Combine(_directory.Path, "Missing"), "").Plan("1092790", [])));
    }

    [Fact]
    public void AClientThatExistsButCannotBeUsedIsReportedAsNotAllowed()
    {
        var folderInstead = Directory.CreateDirectory(Path.Combine(_directory.Path, "Folder")).FullName;
        Directory.CreateDirectory(Path.Combine(folderInstead, "steam.exe"));
        var empty = Directory.CreateDirectory(Path.Combine(_directory.Path, "NoClient")).FullName;

        Assert.Equal(GameLaunchError.SteamClientNotAllowed, Refusal(() => Planner(empty, folderInstead).Plan("1092790", [])));
        // A Steam folder that is a share or not a canonical local path is never opened.
        Assert.Equal(GameLaunchError.SteamClientNotAllowed, Refusal(() => Planner(@"\\server\share\Steam").Plan("1092790", [])));
        Assert.Equal(GameLaunchError.SteamClientNotAllowed, Refusal(() => Planner(@"C:\Steam\..\Windows").Plan("1092790", [])));
    }

    [Fact]
    public void AClientWithASecondHardLinkIsRefused()
    {
        var folder = SteamFolder();
        var outside = Path.Combine(_directory.Path, "outside.exe");
        Assert.True(FileSystemLinks.TryCreateHardLink(outside, Path.Combine(folder, "steam.exe")), "A hard link could not be created here.");

        Assert.Equal(GameLaunchError.SteamClientNotAllowed, Refusal(() => Planner(folder).Plan("1092790", [])));

        File.Delete(outside);
        using var plan = Planner(folder).Plan("1092790", []);
        Assert.Equal(Path.Combine(folder, "steam.exe"), plan.ResolvedExecutablePath, ignoreCase: true);
    }

    [Fact]
    public void AClientInUseIsReportedAsBusyEvenWhenAnotherFolderHasNoClient()
    {
        var empty = Directory.CreateDirectory(Path.Combine(_directory.Path, "NoClient")).FullName;
        var folder = SteamFolder();

        using (new FileStream(Path.Combine(folder, "steam.exe"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(GameLaunchError.SteamBusy, Refusal(() => Planner(folder, empty).Plan("1092790", [])));
        }

        using var plan = Planner(folder, empty).Plan("1092790", []);
        Assert.NotNull(plan);
    }

    [Fact]
    public void TheMachineWideSteamFolderComesBeforeThePerUserOne()
    {
        var asked = new List<string>();
        var locator = new WindowsSteamRootLocator((hive, view, key, value) =>
        {
            asked.Add($"{hive}/{view}/{value}");
            return hive.ToString() == "CurrentUser" ? @"D:\UserSteam" : view.ToString() == "Registry32" ? @"C:\Program Files (x86)\Steam" : null;
        });

        var result = locator.FindRoots();

        Assert.Equal(["LocalMachine/Registry32/InstallPath", "LocalMachine/Registry64/InstallPath", "CurrentUser/Default/SteamPath"], asked);
        Assert.Equal([@"C:\Program Files (x86)\Steam", @"D:\UserSteam"], result.Roots);
        Assert.Equal(0, result.WarningCount);
    }

    [Fact]
    public void DuplicateAndUnreadableSteamFoldersAreDroppedInOrder()
    {
        var locator = new WindowsSteamRootLocator((hive, view, _, _) => view.ToString() switch
        {
            "Registry32" => throw new UnauthorizedAccessException("denied"),
            "Registry64" => @"C:\Steam",
            _ => @"c:\steam"
        });

        var result = locator.FindRoots();

        Assert.Equal([@"C:\Steam"], result.Roots);
        Assert.Equal(1, result.WarningCount);
    }

    [Fact]
    public void AClientThatIsALinkIsRefused()
    {
        var target = SteamFolder("Target");
        var linked = Directory.CreateDirectory(Path.Combine(_directory.Path, "Linked")).FullName;
        if (!FileSystemLinks.TryCreateFileLink(Path.Combine(linked, "steam.exe"), Path.Combine(target, "steam.exe")))
        {
            Assert.Skip("A file symbolic link cannot be created here (needs Developer Mode or elevation).");
        }

        Assert.Equal(GameLaunchError.SteamClientNotAllowed, Refusal(() => Planner(linked).Plan("1092790", [])));
    }

    [Fact]
    public void AFolderThatIsAJunctionToTheClientsFolderIsResolvedAndTheClientStaysInsideIt()
    {
        var folder = SteamFolder();
        var junction = Path.Combine(_directory.Path, "SteamJunction");
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(junction, folder), "A junction could not be created here.");

        using var plan = Planner(junction).Plan("1092790", []);

        // The final path is the real folder; the client is strictly inside it.
        Assert.Equal(Path.Combine(folder, "steam.exe"), plan.ResolvedExecutablePath, ignoreCase: true);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("01092790")]
    [InlineData("abc")]
    [InlineData("3314790")]
    [InlineData("123")]
    [InlineData("")]
    public void OnlyTheAppIdOfALibraryGameIsAccepted(string appId)
    {
        var folder = SteamFolder();

        Assert.Equal(GameLaunchError.SteamLaunchNotSupported, Refusal(() => Planner(folder).Plan(appId, [])));
    }

    [Theory]
    [InlineData("two words")]
    [InlineData("\"quoted\"")]
    [InlineData("a&b")]
    [InlineData("-applaunch")]
    [InlineData("STEAM://open/console")]
    [InlineData("")]
    [InlineData("ünïcode")]
    public void ArgumentsOutsideTheAllowListAreRefused(string argument)
    {
        var folder = SteamFolder();

        Assert.Equal(GameLaunchError.InvalidSteamArguments, Refusal(() => Planner(folder).Plan("1092790", [argument])));
    }

    private static GameLaunchError Refusal(Func<GameLaunchPlan> plan)
    {
        var exception = Assert.Throws<GameLaunchException>(() => plan().Dispose());
        return exception.Error;
    }

    private sealed class FixedRoots(string[] roots) : ISteamRootLocator
    {
        public SteamRootSearchResult FindRoots() => new(roots, 0);
    }
}
