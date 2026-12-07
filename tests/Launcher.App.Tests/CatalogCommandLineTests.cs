using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless.XUnit;
using Launcher.Catalog;
using Launcher.Core.Catalog;
using Launcher.Infrastructure.Catalog;
using Launcher.Infrastructure.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Launcher.App.Tests;

public sealed class CatalogCommandLineTests
{
    private static readonly string DataDirectory = Path.Combine(Path.GetTempPath(), "uml-command-line-data");

    // Owner decision 2026-12-06 (ADR 0009 amendment): without a catalog option the launcher reads the
    // owner's signed production catalog. Pure parsing; nothing here contacts the network.
    [Theory]
    [InlineData]
    [InlineData("--unrelated", "value")]
    [InlineData("--dev-installed-state", "state.json", "--test-window-position", "10,20")]
    public void WithoutCatalogOptionsTheLauncherUsesTheBuiltInProductionCatalog(params string[] arguments)
    {
        var commandLine = CatalogCommandLine.Parse(arguments, DataDirectory);

        Assert.Null(commandLine.Problem);
        Assert.True(commandLine.IsBuiltInDefault);
        var options = Assert.IsType<LauncherCatalogOptions>(commandLine.Options);
        Assert.Equal(CatalogSourceKind.Remote, options.Source.Kind);
        Assert.Equal("https://shyukidev.github.io/cryostation-catalog/catalog.json", options.Source.CatalogUri!.AbsoluteUri);
        Assert.Equal("shyukidev.github.io", options.Source.Info.Host);
        Assert.Equal(CatalogTrustRoots.Production.Select(key => key.KeyId), options.Source.TrustedKeys.Select(key => key.KeyId));
        Assert.Contains(options.Source.TrustedKeys, key => key.KeyId == "cryostation-prod-1");
        Assert.Same(HttpTransferOptions.Default, options.Http);
        // Security review 2026-12-06 (M1): the built-in catalog never accepts an unsigned document.
        Assert.True(options.Source.RequiresSignature);
        // The normal data root, not the development folder.
        Assert.Equal(Path.Combine(DataDirectory, "catalog"), options.CatalogCacheRoot);
        Assert.Equal(Path.Combine(DataDirectory, "downloads"), options.DownloadsDirectory);
    }

    [Fact]
    public void TheBuiltInCatalogIsTheOneProductionAddressAndItsSignatureSitsBesideIt()
    {
        Assert.Equal("https://shyukidev.github.io/cryostation-catalog/catalog.json", ProductionCatalog.Address);
        var uri = new Uri(ProductionCatalog.Address, UriKind.Absolute);
        Assert.Equal(Uri.UriSchemeHttps, uri.Scheme);
        Assert.True(uri.IsDefaultPort);
        Assert.Empty(uri.UserInfo);
        Assert.Empty(uri.Query);
        Assert.Empty(uri.Fragment);
        // The same validation as --catalog-url accepts it.
        Assert.Equal(CatalogSourceKind.Remote, CatalogSourceConfiguration.ForAddress(uri).Kind);
        Assert.Equal(CatalogSourceConfiguration.ProductionAddress, ProductionCatalog.Address);
        Assert.Equal(
            new Uri("https://shyukidev.github.io/cryostation-catalog/catalog.json.sig"),
            CatalogService.SignatureUriFor(uri));
    }

    [Fact]
    public void TheBuiltInDefaultUsesTheSameOptionsAsTheSameAddressGivenExplicitly()
    {
        var builtIn = CatalogCommandLine.Parse([], DataDirectory);
        var explicitUrl = CatalogCommandLine.Parse([CatalogCommandLine.CatalogUrlOption, ProductionCatalog.Address], DataDirectory);

        Assert.True(builtIn.IsBuiltInDefault);
        Assert.False(explicitUrl.IsBuiltInDefault);
        var builtInOptions = Assert.IsType<LauncherCatalogOptions>(builtIn.Options);
        var explicitOptions = Assert.IsType<LauncherCatalogOptions>(explicitUrl.Options);
        Assert.Equal(explicitOptions.Source.Kind, builtInOptions.Source.Kind);
        Assert.Equal(explicitOptions.Source.CatalogUri, builtInOptions.Source.CatalogUri);
        Assert.Equal(explicitOptions.CatalogCacheRoot, builtInOptions.CatalogCacheRoot);
        Assert.Equal(explicitOptions.DownloadsDirectory, builtInOptions.DownloadsDirectory);
        Assert.Equal(
            explicitOptions.Source.TrustedKeys.Select(key => key.KeyId),
            builtInOptions.Source.TrustedKeys.Select(key => key.KeyId));
        Assert.Same(explicitOptions.Http, builtInOptions.Http);
        // Both share one cache, so the production address requires a signature either way.
        Assert.True(builtInOptions.Source.RequiresSignature);
        Assert.True(explicitOptions.Source.RequiresSignature);
    }

    [Fact]
    public void ACatalogUrlReplacesTheBuiltInCatalog()
    {
        var commandLine = CatalogCommandLine.Parse(["--catalog-url", "https://catalog.example.test/catalog.json"], DataDirectory);

        Assert.False(commandLine.IsBuiltInDefault);
        var options = Assert.IsType<LauncherCatalogOptions>(commandLine.Options);
        Assert.Equal(new Uri("https://catalog.example.test/catalog.json"), options.Source.CatalogUri);
        // Another remote catalog trusts no key and may still be read unsigned (browse and download only).
        Assert.Empty(options.Source.TrustedKeys);
        Assert.False(options.Source.RequiresSignature);
    }

    // Security review 2026-12-07 (follow-up): spellings of the production address that request the same
    // resource (host case, the default :443 port, path case) still require a signature, so they cannot be
    // used to read the production catalog unsigned; a different resource (a trailing slash, a query,
    // another port or host) is another source that never requires one and never gets the production keys.
    // An address with a fragment is refused outright.
    [Theory]
    [InlineData("https://shyukidev.github.io/cryostation-catalog/catalog.json", true)]
    [InlineData("https://SHYUKIDEV.GitHub.IO/cryostation-catalog/catalog.json", true)]
    [InlineData("https://shyukidev.github.io:443/cryostation-catalog/catalog.json", true)]
    [InlineData("https://shyukidev.github.io/Cryostation-Catalog/CATALOG.json", true)]
    [InlineData("https://shyukidev.github.io/cryostation-catalog/catalog.json/", false)]
    [InlineData("https://shyukidev.github.io/cryostation-catalog/catalog.json?", false)]
    [InlineData("https://shyukidev.github.io/cryostation-catalog/catalog.json?v=1", false)]
    [InlineData("https://shyukidev.github.io:8443/cryostation-catalog/catalog.json", false)]
    [InlineData("https://shyukidev.github.io/cryostation-catalog/", false)]
    [InlineData("https://shyukidev.github.io.example.test/cryostation-catalog/catalog.json", false)]
    public void OnlyTheProductionAddressItselfRequiresASignature(string address, bool production)
    {
        var commandLine = CatalogCommandLine.Parse([CatalogCommandLine.CatalogUrlOption, address], DataDirectory);

        var options = Assert.IsType<LauncherCatalogOptions>(commandLine.Options);
        Assert.Equal(production, options.Source.RequiresSignature);
        Assert.Equal(CatalogSourceKind.Remote, options.Source.Kind);
    }

    [Fact]
    public void TheProductionAddressWithAFragmentIsRefused()
    {
        var commandLine = CatalogCommandLine.Parse(
            [CatalogCommandLine.CatalogUrlOption, ProductionCatalog.Address + "#fragment"],
            DataDirectory);

        Assert.Null(commandLine.Options);
        Assert.NotNull(commandLine.Problem);
    }

    [Fact]
    public void AFixtureCatalogReplacesTheBuiltInCatalog()
    {
        var fixtures = Path.Combine(Path.GetTempPath(), "fixtures", "development");

        var commandLine = CatalogCommandLine.Parse(["--dev-fixture-catalog", fixtures], DataDirectory);

        Assert.False(commandLine.IsBuiltInDefault);
        var options = Assert.IsType<LauncherCatalogOptions>(commandLine.Options);
        Assert.Equal(CatalogSourceKind.DevelopmentFixture, options.Source.Kind);
        Assert.False(options.Source.RequiresSignature);
        Assert.DoesNotContain("shyukidev", options.Source.CatalogUri!.AbsoluteUri, StringComparison.OrdinalIgnoreCase);
    }

    // The headless test application never gets a desktop lifetime, so App.OnFrameworkInitializationCompleted
    // never parses an empty command line and never composes the built-in production catalog in a test run.
    [AvaloniaFact]
    public void TheHeadlessTestApplicationNeverComposesTheDesktopCatalog()
    {
        var application = Assert.IsType<App>(Application.Current);

        Assert.IsNotAssignableFrom<IClassicDesktopStyleApplicationLifetime>(application.ApplicationLifetime);
    }

    // Composition without a catalog stays offline: the built-in address is resolved only by the command line.
    [Fact]
    public void CompositionWithoutACatalogNeverDefaultsToTheProductionCatalog()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), "uml-command-line-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var services = AppComposition.Create(
                null,
                ":memory:",
                enableSteamDiscovery: false,
                installationDatabaseDirectory: Path.Combine(dataRoot, "installations"));

            var catalog = services.GetRequiredService<ICatalogService>();
            Assert.Equal(CatalogSourceKind.NotConfigured, catalog.Source.Kind);
            Assert.Null(catalog.Source.Host);
        }
        finally
        {
            if (Directory.Exists(dataRoot))
            {
                Directory.Delete(dataRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void AFixtureDirectoryUsesTheDevelopmentDataFolder()
    {
        var fixtures = Path.Combine(Path.GetTempPath(), "fixtures", "development");

        var commandLine = CatalogCommandLine.Parse(["--DEV-FIXTURE-CATALOG", fixtures], DataDirectory);

        Assert.Null(commandLine.Problem);
        var options = Assert.IsType<LauncherCatalogOptions>(commandLine.Options);
        Assert.Equal(CatalogSourceKind.DevelopmentFixture, options.Source.Kind);
        Assert.Equal(fixtures, options.Source.FixtureDirectory);
        Assert.Equal(Path.Combine(DataDirectory, "development", "catalog"), options.CatalogCacheRoot);
        Assert.Equal(Path.Combine(DataDirectory, "development", "downloads"), options.DownloadsDirectory);
    }

    [Fact]
    public void AnHttpsCatalogUrlUsesTheLauncherDataFolder()
    {
        var commandLine = CatalogCommandLine.Parse(["--catalog-url", "https://catalog.example.test/catalog.json"], DataDirectory);

        Assert.Null(commandLine.Problem);
        var options = Assert.IsType<LauncherCatalogOptions>(commandLine.Options);
        Assert.Equal(CatalogSourceKind.Remote, options.Source.Kind);
        Assert.Equal(new Uri("https://catalog.example.test/catalog.json"), options.Source.CatalogUri);
        Assert.Equal(Path.Combine(DataDirectory, "catalog"), options.CatalogCacheRoot);
        Assert.Equal(Path.Combine(DataDirectory, "downloads"), options.DownloadsDirectory);
    }

    [Theory]
    [InlineData("--dev-fixture-catalog")]
    [InlineData("--dev-fixture-catalog", "--catalog-url", "https://catalog.example.test/catalog.json")]
    [InlineData("--dev-fixture-catalog", "first-fixtures", "--dev-fixture-catalog", "second-fixtures")]
    [InlineData("--dev-fixture-catalog", "bad\0fixtures")]
    [InlineData("--catalog-url")]
    [InlineData("--catalog-url", "catalog.json")]
    [InlineData("--catalog-url", "http://catalog.example.test/catalog.json")]
    [InlineData("--catalog-url", "https://user:secret@catalog.example.test/catalog.json")]
    [InlineData("--catalog-url", "https://catalog.example.test/catalog.json#fragment")]
    [InlineData("--catalog-url", "https://fixtures.invalid/catalog.json")]
    [InlineData("--catalog-url", "https://first.example.test/catalog.json", "--catalog-url", "https://second.example.test/catalog.json")]
    // Security review 2026-12-06 (L1): a near-miss never falls back to the built-in production catalog.
    [InlineData("--catalog-url=https://user:secret@catalog.example.test/catalog.json")]
    [InlineData("--CATALOG-URL=https://catalog.example.test/catalog.json")]
    [InlineData("--dev-fixture-catalog=C:\\secret\\fixtures")]
    [InlineData("\u2014catalog-url", "https://catalog.example.test/catalog.json")]
    [InlineData("\u2013catalog-url", "https://catalog.example.test/catalog.json")]
    [InlineData("\u2212catalog-url", "https://catalog.example.test/catalog.json")]
    [InlineData("--catalog_url", "https://catalog.example.test/catalog.json")]
    [InlineData("--catalog", "https://catalog.example.test/catalog.json")]
    [InlineData("--catalogurl", "https://catalog.example.test/catalog.json")]
    [InlineData("-catalog-url=https://catalog.example.test/catalog.json")]
    [InlineData("--dev-fixture", "C:\\secret\\fixtures")]
    [InlineData("--dev_fixture_catalog", "C:\\secret\\fixtures")]
    [InlineData("--catalog-url", "https://catalog.example.test/catalog.json", "--catalog-url-backup")]
    public void InvalidCatalogOptionsAreReportedWithoutTheirValues(params string[] arguments)
    {
        var commandLine = CatalogCommandLine.Parse(arguments, DataDirectory);

        Assert.Null(commandLine.Options);
        var problem = Assert.IsType<string>(commandLine.Problem);
        Assert.False(string.IsNullOrWhiteSpace(problem));
        Assert.All(
            arguments.Where(argument => !argument.StartsWith("--", StringComparison.Ordinal)),
            value => Assert.DoesNotContain(value, problem, StringComparison.Ordinal));
        Assert.DoesNotContain("example.test", problem, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", problem, StringComparison.Ordinal);
        Assert.False(commandLine.IsBuiltInDefault);
        // A near-miss argument such as --catalog-url=<value> carries its value; it is never echoed either.
        Assert.All(
            arguments.Where(argument => argument.Contains('=', StringComparison.Ordinal)),
            argument =>
            {
                Assert.DoesNotContain(argument, problem, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(argument[(argument.IndexOf('=', StringComparison.Ordinal) + 1)..], problem, StringComparison.OrdinalIgnoreCase);
            });
    }

    // Security review q60 (Low 3): spellings of the production address that request the same resource are
    // recognised, so they require a signature; they also share its cache.
    [Theory]
    [InlineData("https://shyukidev.github.io/cryostation-catalog/catalog.json")]
    [InlineData("HTTPS://SHYUKIDEV.GITHUB.IO:443/cryostation-catalog/catalog.json")]
    [InlineData("https://ShyukiDev.GitHub.io/cryostation-catalog/catalog.json")]
    public void AnotherSpellingOfTheProductionAddressRequiresASignature(string address)
    {
        var options = Assert.IsType<LauncherCatalogOptions>(CatalogCommandLine.Parse([CatalogCommandLine.CatalogUrlOption, address], DataDirectory).Options);

        Assert.True(options.Source.RequiresSignature);
        Assert.Equal(ProductionCacheDirectory, CacheDirectory(options));
    }

    // Addresses that are not the production resource are other sources: they may be unsigned, and they
    // never share the production cache, so nothing accepted from them can reach the production source.
    [Theory]
    [InlineData("https://shyukidev.github.io/cryostation-catalog/catalog.json?x=1")]
    [InlineData("https://shyukidev.github.io./cryostation-catalog/catalog.json")]
    [InlineData("https://shyukidev.github.io:8443/cryostation-catalog/catalog.json")]
    [InlineData("https://shyukidev.github.io/cryostation-catalog/catalog.json.sig")]
    public void AnAddressThatIsNotTheProductionResourceIsAnotherSourceWithItsOwnCache(string address)
    {
        var options = Assert.IsType<LauncherCatalogOptions>(CatalogCommandLine.Parse([CatalogCommandLine.CatalogUrlOption, address], DataDirectory).Options);

        Assert.False(options.Source.RequiresSignature);
        Assert.NotEqual(ProductionCacheDirectory, CacheDirectory(options));
    }

    // Percent-encoded spellings: whatever is recognised as production requires a signature, and whatever
    // is not never shares the production cache (an unsigned copy of it can never be read as production).
    [Theory]
    [InlineData("https://shyukidev.github.io/cryostation-catalog/%63atalog.json")]
    [InlineData("https://shyukidev.github.io/cryostation-catalog/%63%61talog.json")]
    [InlineData("https://shyukidev.github.io/%63ryostation-catalog/catalog.json")]
    [InlineData("https://shyukidev.github.io/cryostation-catalog/catalog%2Ejson")]
    [InlineData("https://shyukidev.github.io/cryostation-catalog/catalog.json%3Fx=1")]
    [InlineData("https://shyukidev.github.io/cryostation-catalog/./catalog.json")]
    [InlineData("https://shyukidev.github.io/cryostation-catalog/x/../catalog.json")]
    [InlineData("https://shyukidev.github.io/cryostation-catalog/catalog.json?")]
    [InlineData("https://shyukidev.github.io/Cryostation-Catalog/CATALOG.JSON")]
    public void AnEncodedSpellingOfTheProductionAddressNeverSharesItsCacheUnsigned(string address)
    {
        var options = Assert.IsType<LauncherCatalogOptions>(CatalogCommandLine.Parse([CatalogCommandLine.CatalogUrlOption, address], DataDirectory).Options);

        if (!options.Source.RequiresSignature)
        {
            Assert.NotEqual(ProductionCacheDirectory, CacheDirectory(options));
        }
    }

    [Fact]
    public void APercentEncodedLetterInTheProductionPathIsTheProductionAddress()
    {
        // Uri decodes the unreserved %63 to "c", so this is the production resource: it requires a
        // signature and shares the production cache, exactly like the plain address.
        var options = Assert.IsType<LauncherCatalogOptions>(CatalogCommandLine.Parse(
            [CatalogCommandLine.CatalogUrlOption, "https://shyukidev.github.io/cryostation-catalog/%63atalog.json"],
            DataDirectory).Options);

        Assert.Equal(new Uri(ProductionCatalog.Address), options.Source.CatalogUri);
        Assert.True(options.Source.RequiresSignature);
        Assert.Equal(ProductionCacheDirectory, CacheDirectory(options));
    }

    [Fact]
    public void TheProductionPathInAnotherLetterCaseStillRequiresASignature()
    {
        // The production check ignores letter case in the whole address, which is stricter than needed
        // for the path: such a source requires a signature but keeps its own cache.
        var options = Assert.IsType<LauncherCatalogOptions>(CatalogCommandLine.Parse(
            [CatalogCommandLine.CatalogUrlOption, "https://shyukidev.github.io/Cryostation-Catalog/catalog.json"],
            DataDirectory).Options);

        Assert.True(options.Source.RequiresSignature);
        Assert.NotEqual(ProductionCacheDirectory, CacheDirectory(options));
    }

    // Security review q60 (Info 4): invisible characters, a leading slash, or other separators inside an
    // option name still make it a near miss, which leaves the run without a catalog.
    [Theory]
    [InlineData("--catalog\u00AD-url", "https://catalog.example.test/catalog.json")]
    [InlineData("--\u00ADcatalog-url", "https://catalog.example.test/catalog.json")]
    [InlineData("\u00AD--catalog-url", "https://catalog.example.test/catalog.json")]
    [InlineData("\u00ADcatalog-url", "https://catalog.example.test/catalog.json")]
    [InlineData("--catalog\u200B-url", "https://catalog.example.test/catalog.json")]
    [InlineData("\u200B--catalog-url", "https://catalog.example.test/catalog.json")]
    [InlineData("--catalog-url\u200D", "https://catalog.example.test/catalog.json")]
    [InlineData("\uFEFF--catalog-url", "https://catalog.example.test/catalog.json")]
    [InlineData("/catalog-url", "https://catalog.example.test/catalog.json")]
    [InlineData("/catalogurl:https://catalog.example.test/catalog.json")]
    [InlineData(" --catalog-url", "https://catalog.example.test/catalog.json")]
    [InlineData("--catalog.url", "https://catalog.example.test/catalog.json")]
    [InlineData("--catalog--url", "https://catalog.example.test/catalog.json")]
    [InlineData("--cat-alog-url", "https://catalog.example.test/catalog.json")]
    [InlineData("--use-catalog", "https://catalog.example.test/catalog.json")]
    [InlineData("--dev\u00AD-fixture-catalog", "C:\\secret\\fixtures")]
    [InlineData("/dev-fixture-catalog", "C:\\secret\\fixtures")]
    [InlineData("--dev.fixture.catalog", "C:\\secret\\fixtures")]
    [InlineData("--devfixturecatalog", "C:\\secret\\fixtures")]
    public void OptionNamesWithHiddenOrOtherSeparatorsAreNearMisses(params string[] arguments)
    {
        var commandLine = CatalogCommandLine.Parse(arguments, DataDirectory);

        Assert.Null(commandLine.Options);
        var problem = Assert.IsType<string>(commandLine.Problem);
        Assert.DoesNotContain("example.test", problem, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", problem, StringComparison.Ordinal);
        Assert.False(commandLine.IsBuiltInDefault);
    }

    // The exact options, in any letter case, and unrelated options and plain values still work.
    [Theory]
    [InlineData("--catalog-url", "https://catalog.example.test/catalog.json")]
    [InlineData("--CATALOG-URL", "https://catalog.example.test/catalog.json")]
    [InlineData("--Catalog-Url", "https://catalog.example.test/catalog.json")]
    [InlineData("--dev-fixture-catalog", "fixtures")]
    [InlineData("--DEV-FIXTURE-CATALOG", "fixtures")]
    [InlineData("--dev-installed-state", "catalog-state.json", "--catalog-url", "https://catalog.example.test/catalog.json")]
    [InlineData("--test-window-position", "-10,20", "--dev-fixture-catalog", "catalog")]
    [InlineData("--unrelated", "catalog.json")]
    [InlineData("catalog-url")]
    [InlineData("--dev-installed-state", "C:\\catalog\\state.json")]
    public void ExactCatalogOptionsAndUnrelatedArgumentsAreNotNearMisses(params string[] arguments)
    {
        var commandLine = CatalogCommandLine.Parse(arguments, DataDirectory);

        Assert.Null(commandLine.Problem);
        Assert.NotNull(commandLine.Options);
    }

    // Security re-review q62 (L1): the value of another option the launcher reads is a value, not an
    // option name, even when it starts with a dot or a separator and contains "catalog".
    [Theory]
    [InlineData("--dev-installed-state", ".\\catalog\\x.json")]
    [InlineData("--dev-installed-state", "..\\catalog\\x.json")]
    [InlineData("--dev-installed-state", "\\catalog\\x.json")]
    [InlineData("--dev-installed-state", "\\\\server\\catalog\\x.json")]
    [InlineData("--dev-installed-state", "C:\\x\\catalog\\y.json")]
    [InlineData("--dev-installed-state", "/catalog/x.json")]
    [InlineData("--dev-installed-state", "-catalog\\x.json")]
    [InlineData("--dev-installed-state", "_catalog.json")]
    [InlineData("--dev-installed-state", "catalog-url")]
    [InlineData("--DEV-INSTALLED-STATE", ".\\catalog\\x.json")]
    [InlineData("--dev-installed-state", "./devfixture/x.json", "--test-window-position", "10,20")]
    [InlineData("--test-window-position", "-10,20")]
    [InlineData("--test-window-position", "-10,-20")]
    [InlineData("--test-window-position", "10,20")]
    public void TheValuesOfOtherOptionsAreNotNearMisses(params string[] arguments)
    {
        var commandLine = CatalogCommandLine.Parse(arguments, DataDirectory);

        Assert.Null(commandLine.Problem);
        Assert.True(commandLine.IsBuiltInDefault);
        var options = Assert.IsType<LauncherCatalogOptions>(commandLine.Options);
        Assert.True(options.Source.RequiresSignature);
        Assert.Equal(new Uri(ProductionCatalog.Address), options.Source.CatalogUri);
    }

    // The skip covers exactly one value, consumed like the other parsers do: an argument after it, or a
    // near-miss option name given in place of the value (it starts with "--"), is still checked.
    [Theory]
    [InlineData("--dev-installed-state", ".\\catalog\\x.json", "/catalog-url", "https://catalog.example.test/catalog.json")]
    [InlineData("--dev-installed-state", "--catalog_url", "https://catalog.example.test/catalog.json")]
    [InlineData("--test-window-position", "10,20", "--catalog-url=https://catalog.example.test/catalog.json")]
    [InlineData("--unrelated", ".\\catalog\\x.json")]
    public void ArgumentsAfterAnotherOptionsValueAreStillChecked(params string[] arguments)
    {
        var commandLine = CatalogCommandLine.Parse(arguments, DataDirectory);

        Assert.Null(commandLine.Options);
        Assert.NotNull(commandLine.Problem);
        Assert.False(commandLine.IsBuiltInDefault);
    }

    // q68: a near-miss catalog option given where another option's value belongs is consumed as that
    // value, so it is checked there too when it looks like an option name rather than a path or a
    // position. The run must report it instead of silently using the production catalog.
    [Theory]
    [InlineData("--dev-installed-state", "\u2014catalog-url", "https://x")]
    [InlineData("--dev-installed-state", "\u2013catalog-url", "https://catalog.example.test/catalog.json")]
    [InlineData("--dev-installed-state", "\u2212catalog-url", "https://catalog.example.test/catalog.json")]
    [InlineData("--dev-installed-state", "--catalog-url=x")]
    [InlineData("--dev-installed-state", "-catalog-url", "https://catalog.example.test/catalog.json")]
    [InlineData("--dev-installed-state", "-catalog-url=https://catalog.example.test/catalog.json")]
    [InlineData("--dev-installed-state", "\u2014catalog-url=https://catalog.example.test/catalog.json")]
    [InlineData("--dev-installed-state", "/catalog-url")]
    [InlineData("--dev-installed-state", "/catalogurl:https://catalog.example.test/catalog.json")]
    [InlineData("--dev-installed-state", "\u00ADcatalog-url", "https://catalog.example.test/catalog.json")]
    [InlineData("--dev-installed-state", "/dev-fixture-catalog", "C:\\secret\\fixtures")]
    [InlineData("--dev-installed-state", "\u2014dev-fixture-catalog", "C:\\secret\\fixtures")]
    [InlineData("--test-window-position", "/catalog-url")]
    [InlineData("--test-window-position", "-catalog")]
    [InlineData("--test-window-position", "\u2014catalog-url", "https://catalog.example.test/catalog.json")]
    [InlineData("--TEST-WINDOW-POSITION", "/catalog-url", "https://catalog.example.test/catalog.json")]
    public void ANearMissGivenAsAnotherOptionsValueIsReportedWithoutItsValue(params string[] arguments)
    {
        var commandLine = CatalogCommandLine.Parse(arguments, DataDirectory);

        Assert.Null(commandLine.Options);
        Assert.False(commandLine.IsBuiltInDefault);
        // The fixed near-miss message: it names only the real options, never the value or an address.
        Assert.Equal(
            "Unrecognised catalog option. Use --catalog-url <https address> or --dev-fixture-catalog <directory>, each as a separate argument.",
            commandLine.Problem);
    }

    private static string ProductionCacheDirectory =>
        CacheDirectory(Assert.IsType<LauncherCatalogOptions>(CatalogCommandLine.Parse([], DataDirectory).Options));

    private static string CacheDirectory(LauncherCatalogOptions options) =>
        FileCatalogCache.DirectoryFor(options.CatalogCacheRoot, options.Source.CatalogUri!);
}
