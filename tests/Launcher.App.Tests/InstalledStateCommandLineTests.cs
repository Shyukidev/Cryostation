using Launcher.Core.Catalog;
using Launcher.Core.Mods;
using Launcher.Infrastructure.GameLibrary;
using Launcher.Infrastructure.Mods;
using Microsoft.Extensions.DependencyInjection;

namespace Launcher.App.Tests;

public sealed class InstalledStateCommandLineTests
{
    [Fact]
    public void WithoutTheOptionNoInstalledStateIsRequested()
    {
        var commandLine = InstalledStateCommandLine.Parse(["--unrelated", "value", "--dev-fixture-catalog", "fixtures"]);

        Assert.Null(commandLine.FilePath);
        Assert.Null(commandLine.Problem);
    }

    [Fact]
    public void AnAbsolutePathIsKept()
    {
        var path = Path.Combine(Path.GetTempPath(), "installed-state.json");

        var commandLine = InstalledStateCommandLine.Parse([InstalledStateCommandLine.Option, path]);

        Assert.Null(commandLine.Problem);
        Assert.Equal(path, commandLine.FilePath);
    }

    [Fact]
    public void ARelativePathIsMadeAbsolute()
    {
        var commandLine = InstalledStateCommandLine.Parse([InstalledStateCommandLine.Option, "state.json"]);

        Assert.Null(commandLine.Problem);
        Assert.Equal(Path.GetFullPath("state.json"), commandLine.FilePath);
    }

    [Fact]
    public void TheOptionNameIsCaseInsensitive()
    {
        var commandLine = InstalledStateCommandLine.Parse(["--DEV-Installed-STATE", "state.json"]);

        Assert.Null(commandLine.Problem);
        Assert.Equal(Path.GetFullPath("state.json"), commandLine.FilePath);
    }

    [Fact]
    public void TheOptionWorksAlongsideTheCatalogOptionInEitherOrder()
    {
        var fixtures = Path.Combine(Path.GetTempPath(), "fixtures", "development");
        var state = Path.Combine(fixtures, "installed-state.json");
        string[][] orders =
        [
            ["--dev-fixture-catalog", fixtures, InstalledStateCommandLine.Option, state],
            [InstalledStateCommandLine.Option, state, "--dev-fixture-catalog", fixtures]
        ];

        foreach (var arguments in orders)
        {
            var installed = InstalledStateCommandLine.Parse(arguments);
            var catalog = CatalogCommandLine.Parse(arguments, Path.Combine(Path.GetTempPath(), "uml-command-line-data"));

            Assert.Null(installed.Problem);
            Assert.Equal(state, installed.FilePath);
            Assert.Null(catalog.Problem);
            Assert.NotNull(catalog.Options);
        }
    }

    [Theory]
    [InlineData("--dev-installed-state")]
    [InlineData("--dev-installed-state", "--dev-fixture-catalog", "fixtures")]
    [InlineData("--dev-installed-state", "first-state.json", "--dev-installed-state", "second-state.json")]
    [InlineData("--dev-installed-state", "bad\0state.json")]
    [InlineData("--dev-installed-state", "")]
    [InlineData("--dev-installed-state", "   ")]
    public void InvalidOptionsAreReportedWithoutTheirValues(params string[] arguments)
    {
        var commandLine = InstalledStateCommandLine.Parse(arguments);

        Assert.Null(commandLine.FilePath);
        var problem = Assert.IsType<string>(commandLine.Problem);
        Assert.False(string.IsNullOrWhiteSpace(problem));
        Assert.All(
            arguments.Where(argument => argument.Length > 0 && !argument.StartsWith("--", StringComparison.Ordinal)),
            value => Assert.DoesNotContain(value, problem, StringComparison.Ordinal));
    }
}

/// <summary>The launcher always composes the mod services; only the installed-mods source differs.</summary>
public sealed class ModServicesCompositionTests
{
    [Fact]
    public void TheLauncherReportsNoInstalledModsByDefault()
    {
        using var services = AppComposition.Create(null, ":memory:", enableSteamDiscovery: false);

        var snapshot = services.GetRequiredService<IInstalledModsSource>().GetSnapshot();

        Assert.IsType<EmptyInstalledModsSource>(services.GetRequiredService<IInstalledModsSource>());
        Assert.Empty(snapshot.Mods);
        Assert.False(snapshot.IsDevelopmentPreview);
    }

    [Fact]
    public void ADevelopmentPreviewReplacesTheEmptySourceAndIsLabelled()
    {
        var preview = new DevelopmentInstalledModsSource(
            [new InstalledModInfo("inscryption", "fixture-inscryption-sample", SemanticVersion.Parse("1.0.0"))]);
        using var services = AppComposition.Create(null, ":memory:", enableSteamDiscovery: false, installedMods: preview);

        var snapshot = services.GetRequiredService<IInstalledModsSource>().GetSnapshot();

        Assert.True(snapshot.IsDevelopmentPreview);
        Assert.Single(snapshot.Mods);
    }

    [Fact]
    public void RequiredGameDetectionAndTheAssessorAreComposedAndFailClosed()
    {
        using var services = AppComposition.Create(null, ":memory:", enableSteamDiscovery: false);

        var detector = services.GetRequiredService<IRequiredGameDetector>();

        Assert.IsType<RequiredGameDetector>(detector);
        Assert.NotNull(services.GetRequiredService<ModAssessor>());
        Assert.Equal(RequiredGameState.Missing, detector.Check("cloverpit").State);
        Assert.Equal(RequiredGameState.Unverifiable, detector.Check("some-unknown-game").State);
    }
}
