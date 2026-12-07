namespace Launcher.Catalog.Tests;

/// <summary>Repository files that the test project copies next to its output.</summary>
internal static class TestFiles
{
    public static string FixtureDirectory { get; } = Path.Combine(AppContext.BaseDirectory, "fixtures", "development");

    public static string FixtureCatalog => Path.Combine(FixtureDirectory, "catalog.json");

    public static string InstalledState => Path.Combine(FixtureDirectory, "installed-state.json");

    public static string PackageDirectory => Path.Combine(FixtureDirectory, "packages");

    public static string FixturePackage(string fileName) => Path.Combine(PackageDirectory, fileName);

    public static string Schema(string fileName) => Path.Combine(AppContext.BaseDirectory, "schemas", fileName);
}
