using Launcher.Infrastructure.Catalog;

namespace Launcher.App;

/// <summary>
/// Reads the catalog source from the launcher's command line. Without a catalog option the launcher
/// reads the built-in <see cref="ProductionCatalog"/> through the same remote path as
/// <c>--catalog-url</c>; <c>--catalog-url</c> replaces it and <c>--dev-fixture-catalog</c> selects
/// the unsigned local fixture. The production address always requires a signature
/// (<see cref="CatalogSourceConfiguration.RequiresSignature"/>), and only that address trusts the
/// built-in signing keys (<see cref="CatalogSourceConfiguration.ForAddress"/>): any other
/// <c>--catalog-url</c> address can be browsed and downloaded from but never grants installation
/// authority (security review 2026-12-07, M2). An invalid or repeated option, or an
/// argument that looks like a catalog option but is not exactly one (<c>--catalog-url=...</c>,
/// <c>--catalog_url</c>, a typographic dash), is reported and leaves the run without a catalog: it
/// never falls back to another source. The value after another option the launcher reads
/// (<c>--dev-installed-state</c>, <c>--test-window-position</c>) is checked only when it looks like an
/// option name (such as <c>/catalog-url</c> or an em-dash <c>catalog-url</c>), so a relative path such
/// as <c>.\catalog\state.json</c> stays a path. Problems never include paths, addresses or the argument,
/// because they are logged.
/// </summary>
public sealed record CatalogCommandLine(LauncherCatalogOptions? Options, string? Problem)
{
    /// <summary>True when no catalog option was given and the built-in production catalog is used.</summary>
    public bool IsBuiltInDefault { get; private init; }

    public const string DevelopmentFixtureOption = "--dev-fixture-catalog";
    public const string CatalogUrlOption = "--catalog-url";

    public static CatalogCommandLine Parse(IReadOnlyList<string> arguments, string applicationDataDirectory)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationDataDirectory);

        string? fixtureDirectory = null;
        string? catalogUrl = null;
        var fixtureCount = 0;
        var urlCount = 0;
        var nearMiss = false;
        for (var index = 0; index < arguments.Count; index++)
        {
            var isFixture = string.Equals(arguments[index], DevelopmentFixtureOption, StringComparison.OrdinalIgnoreCase);
            var isUrl = string.Equals(arguments[index], CatalogUrlOption, StringComparison.OrdinalIgnoreCase);
            if (!isFixture && !isUrl)
            {
                if (IsOtherValueOption(arguments[index]))
                {
                    // The value of another option (a relative path such as .\catalog\state.json) is
                    // consumed the way that option's own parser consumes it. It is still checked when
                    // it looks like an option name rather than a path or a position, so a mistyped
                    // catalog option given in its place never falls back to production silently.
                    if (HasValue(arguments, index))
                    {
                        var otherValue = arguments[++index];
                        nearMiss |= IsOptionLikeValue(otherValue) && IsNearMiss(otherValue);
                    }

                    continue;
                }

                nearMiss |= IsNearMiss(arguments[index]);
                continue;
            }

            var value = HasValue(arguments, index) ? arguments[++index] : null;
            if (isFixture)
            {
                fixtureCount++;
                fixtureDirectory = value;
            }
            else
            {
                urlCount++;
                catalogUrl = value;
            }
        }

        if (nearMiss)
        {
            return Fail($"Unrecognised catalog option. Use {CatalogUrlOption} <https address> or {DevelopmentFixtureOption} <directory>, each as a separate argument.");
        }

        if (fixtureCount + urlCount == 0)
        {
            return ParseUrl(ProductionCatalog.Address, applicationDataDirectory) with { IsBuiltInDefault = true };
        }

        if (fixtureCount + urlCount > 1)
        {
            return Fail($"Use {DevelopmentFixtureOption} or {CatalogUrlOption} once, not both or repeated.");
        }

        return fixtureCount == 1
            ? ParseFixture(fixtureDirectory, applicationDataDirectory)
            : ParseUrl(catalogUrl, applicationDataDirectory);
    }

    private static CatalogCommandLine ParseFixture(string? directory, string applicationDataDirectory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return Fail($"{DevelopmentFixtureOption} needs the fixture catalog directory.");
        }

        CatalogSourceConfiguration source;
        try
        {
            source = CatalogSourceConfiguration.DevelopmentFixture(Path.GetFullPath(directory));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Fail($"The {DevelopmentFixtureOption} directory is not a valid path.");
        }

        return Create(source, Path.Combine(applicationDataDirectory, "development"));
    }

    private static CatalogCommandLine ParseUrl(string? url, string applicationDataDirectory)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return Fail($"{CatalogUrlOption} needs an absolute HTTPS address.");
        }

        CatalogSourceConfiguration source;
        try
        {
            // The built-in production address must always be signed, also when it is given explicitly:
            // both share one cache, so an unsigned copy accepted one way must never reach the other.
            // It is also the only address whose signatures grant installation authority. Both rules are
            // enforced by the source type itself.
            source = CatalogSourceConfiguration.ForAddress(uri);
        }
        catch (Exception exception) when (exception is ArgumentException or UriFormatException)
        {
            return Fail($"The {CatalogUrlOption} address must use HTTPS without credentials or a fragment.");
        }

        return Create(source, applicationDataDirectory);
    }

    /// <summary>
    /// The other options the launcher reads that take a value (<see cref="InstalledStateCommandLine"/>,
    /// <see cref="TestWindowCommandLine"/>). Matched exactly as their parsers match them.
    /// </summary>
    private static bool IsOtherValueOption(string argument) =>
        string.Equals(argument, InstalledStateCommandLine.Option, StringComparison.OrdinalIgnoreCase)
        || string.Equals(argument, TestWindowCommandLine.Option, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the option at <paramref name="index"/> has a value: a following argument that does not
    /// start with <c>--</c>, the rule every launcher option parser uses.
    /// </summary>
    private static bool HasValue(IReadOnlyList<string> arguments, int index) =>
        index + 1 < arguments.Count && !arguments[index + 1].StartsWith("--", StringComparison.Ordinal);

    /// <summary>
    /// Whether the value of another option looks like an option name rather than a path or a window
    /// position: it starts with a character that is not a letter, digit, <c>.</c> or <c>\</c> (a dash,
    /// <c>/</c>, an invisible character), and its name part, up to the first <c>=</c> or <c>:</c>, has no
    /// further <c>\</c>, <c>/</c> or <c>.</c>. So <c>.\catalog\x.json</c>, <c>..\catalog\x.json</c>,
    /// <c>\catalog\x.json</c>, <c>C:\x\catalog\y.json</c>, <c>/catalog/x.json</c> and <c>-10,20</c> stay
    /// values, while <c>/catalog-url</c>, an em-dash <c>catalog-url</c> or <c>-catalog-url=...</c> are
    /// checked by <see cref="IsNearMiss"/>.
    /// </summary>
    private static bool IsOptionLikeValue(string value)
    {
        if (value.Length == 0 || char.IsLetterOrDigit(value[0]) || value[0] is '.' or '\\')
        {
            return false;
        }

        var nameEnd = value.IndexOfAny(['=', ':'], 1);
        var name = nameEnd < 0 ? value.AsSpan(1) : value.AsSpan(1, nameEnd - 1);
        return name.IndexOfAny('\\', '/', '.') < 0;
    }

    /// <summary>
    /// True for an argument that looks like a catalog option but is not exactly one, such as
    /// <c>--catalog-url=...</c>, <c>--catalog_url</c>, an em-dash <c>catalog-url</c>, <c>/catalog-url</c>,
    /// <c>--dev-fixture</c>, or a name with an invisible soft hyphen or zero-width character. Such a run
    /// must not silently fall back to the built-in catalog. Only an argument that starts like an option
    /// (with a character that is not a letter or digit) is considered, so a plain value is never flagged;
    /// its letters alone, ignoring case and every other character, must then not start with
    /// <c>catalog</c> or <c>devfixture</c>, and an argument that starts with a dash must not contain
    /// <c>catalog</c> anywhere. The exact options are matched before this check.
    /// </summary>
    private static bool IsNearMiss(string argument)
    {
        if (argument.Length == 0 || char.IsLetterOrDigit(argument[0]))
        {
            return false;
        }

        var letters = new string([.. argument.Where(char.IsLetter)]).ToUpperInvariant();
        return letters.StartsWith("CATALOG", StringComparison.Ordinal)
            || letters.StartsWith("DEVFIXTURE", StringComparison.Ordinal)
            || (IsDash(argument[0]) && letters.Contains("CATALOG", StringComparison.Ordinal));

        static bool IsDash(char character) =>
            character == '\u2212' || char.GetUnicodeCategory(character) == System.Globalization.UnicodeCategory.DashPunctuation;
    }

    private static CatalogCommandLine Create(CatalogSourceConfiguration source, string dataRoot) =>
        new(new LauncherCatalogOptions
        {
            Source = source,
            CatalogCacheRoot = Path.Combine(dataRoot, "catalog"),
            DownloadsDirectory = Path.Combine(dataRoot, "downloads")
        }, null);

    private static CatalogCommandLine Fail(string problem) => new(null, problem);
}
