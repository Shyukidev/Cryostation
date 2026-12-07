namespace Launcher.Installers;

public enum BepInExLoaderArchitecture
{
    X86,
    X64
}

public sealed record BepInExLoaderPackageRelease(
    BepInExLoaderArchitecture Architecture,
    string Version,
    long PackageSizeBytes,
    string PackageSha256,
    Uri DownloadUri);

/// <summary>
/// The pinned BepInEx 5 loader releases. The package size, hash, address and policy differ per
/// architecture, so they are reached only through <see cref="ForArchitecture"/> or
/// <see cref="ArchitectureForGame"/>; only the version number is shared by both builds.
/// </summary>
public static class BepInExLoaderRelease
{
    public const string Version = "5.4.23.6";

    private static readonly BepInExLoaderPackageRelease X64Release = new(
        BepInExLoaderArchitecture.X64,
        Version,
        642076,
        "6c57a714a892efb4e9e1fef63d608a3391f30ec984031c465404e4ee381a0755",
        new Uri("https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.6/BepInEx_win_x64_5.4.23.6.zip"));

    private static readonly BepInExLoaderPackageRelease X86Release = new(
        BepInExLoaderArchitecture.X86,
        Version,
        641457,
        "a4024dafaca5d3784097e34b3c2921415030c0b461e52f30053ed8914be9622d",
        new Uri("https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.6/BepInEx_win_x86_5.4.23.6.zip"));

    private static readonly string[] ArchiveEntries =
    [
        ".doorstop_version",
        "changelog.txt",
        "doorstop_config.ini",
        "winhttp.dll",
        "BepInEx/core/0Harmony.dll",
        "BepInEx/core/0Harmony.xml",
        "BepInEx/core/0Harmony20.dll",
        "BepInEx/core/BepInEx.dll",
        "BepInEx/core/BepInEx.Harmony.dll",
        "BepInEx/core/BepInEx.Harmony.xml",
        "BepInEx/core/BepInEx.Preloader.dll",
        "BepInEx/core/BepInEx.Preloader.xml",
        "BepInEx/core/BepInEx.xml",
        "BepInEx/core/HarmonyXInterop.dll",
        "BepInEx/core/Mono.Cecil.dll",
        "BepInEx/core/Mono.Cecil.Mdb.dll",
        "BepInEx/core/Mono.Cecil.Pdb.dll",
        "BepInEx/core/Mono.Cecil.Rocks.dll",
        "BepInEx/core/MonoMod.RuntimeDetour.dll",
        "BepInEx/core/MonoMod.RuntimeDetour.xml",
        "BepInEx/core/MonoMod.Utils.dll",
        "BepInEx/core/MonoMod.Utils.xml"
    ];

    private static readonly string[] InstalledFiles =
    [
        ".doorstop_version",
        "doorstop_config.ini",
        "winhttp.dll",
        "BepInEx/core/0Harmony.dll",
        "BepInEx/core/0Harmony.xml",
        "BepInEx/core/0Harmony20.dll",
        "BepInEx/core/BepInEx.dll",
        "BepInEx/core/BepInEx.Harmony.dll",
        "BepInEx/core/BepInEx.Harmony.xml",
        "BepInEx/core/BepInEx.Preloader.dll",
        "BepInEx/core/BepInEx.Preloader.xml",
        "BepInEx/core/BepInEx.xml",
        "BepInEx/core/HarmonyXInterop.dll",
        "BepInEx/core/Mono.Cecil.dll",
        "BepInEx/core/Mono.Cecil.Mdb.dll",
        "BepInEx/core/Mono.Cecil.Pdb.dll",
        "BepInEx/core/Mono.Cecil.Rocks.dll",
        "BepInEx/core/MonoMod.RuntimeDetour.dll",
        "BepInEx/core/MonoMod.RuntimeDetour.xml",
        "BepInEx/core/MonoMod.Utils.dll",
        "BepInEx/core/MonoMod.Utils.xml"
    ];

    public static BepInExLoaderArchitecture ArchitectureForGame(string gameId) => gameId switch
    {
        "inscryption" => BepInExLoaderArchitecture.X86,
        "skul" => BepInExLoaderArchitecture.X64,
        _ => throw new ArgumentOutOfRangeException(nameof(gameId), "The game is not supported by the pinned BepInEx loader.")
    };

    public static BepInExLoaderPackageRelease ForArchitecture(BepInExLoaderArchitecture architecture) =>
        architecture switch
        {
            BepInExLoaderArchitecture.X86 => X86Release,
            BepInExLoaderArchitecture.X64 => X64Release,
            _ => throw new ArgumentOutOfRangeException(nameof(architecture), architecture, "The BepInEx loader architecture is not supported.")
        };

    internal static BepInExLoaderPackagePolicy PolicyFor(BepInExLoaderArchitecture architecture)
    {
        var release = ForArchitecture(architecture);
        return new BepInExLoaderPackagePolicy(
            release.Version,
            release.PackageSizeBytes,
            release.PackageSha256,
            ArchiveEntries,
            InstalledFiles,
            release.Architecture);
    }

    internal static BepInExLoaderPackagePolicy? PolicyForPackageSha256(string packageSha256)
    {
        if (string.Equals(packageSha256, X86Release.PackageSha256, StringComparison.Ordinal))
        {
            return PolicyFor(BepInExLoaderArchitecture.X86);
        }

        return string.Equals(packageSha256, X64Release.PackageSha256, StringComparison.Ordinal)
            ? PolicyFor(BepInExLoaderArchitecture.X64)
            : null;
    }
}

internal sealed record BepInExLoaderPackagePolicy(
    string Version,
    long PackageSizeBytes,
    string PackageSha256,
    IReadOnlyList<string> ArchiveEntries,
    IReadOnlyList<string> InstalledFiles,
    BepInExLoaderArchitecture Architecture = BepInExLoaderArchitecture.X64);
