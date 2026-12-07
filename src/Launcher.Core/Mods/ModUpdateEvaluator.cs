using Launcher.Core.Catalog;

namespace Launcher.Core.Mods;

public enum ModUpdateState
{
    /// <summary>The mod is not installed for the game.</summary>
    NotInstalled,

    UpToDate,

    /// <summary>The catalog's latest release has higher SemVer precedence than the installed version.</summary>
    UpdateAvailable,

    /// <summary>The installed version has higher precedence than the catalog's latest release.</summary>
    NewerThanCatalog,

    /// <summary>The catalog has no usable latest release for the mod, so nothing can be compared.</summary>
    ReleaseUnknown
}

public sealed record ModUpdateStatus(ModUpdateState State, SemanticVersion? InstalledVersion, SemanticVersion? AvailableVersion)
{
    public bool IsUpdateAvailable => State == ModUpdateState.UpdateAvailable;
}

/// <summary>
/// Compares an installed version with the catalog's latest release using SemVer precedence
/// (build metadata is ignored; a prerelease is lower than its release). The catalog's own
/// <c>latestVersion</c> decides what is "latest": the evaluator never picks the highest listed
/// version by itself, so the owner controls whether a prerelease is offered.
/// </summary>
public static class ModUpdateEvaluator
{
    public static ModUpdateStatus Evaluate(CatalogMod? mod, InstalledModInfo? installed)
    {
        var latest = mod?.LatestRelease?.Version;
        if (installed is null)
        {
            return new ModUpdateStatus(ModUpdateState.NotInstalled, null, latest);
        }

        if (latest is null)
        {
            return new ModUpdateStatus(ModUpdateState.ReleaseUnknown, installed.Version, null);
        }

        var order = latest.CompareTo(installed.Version);
        var state = order > 0
            ? ModUpdateState.UpdateAvailable
            : order == 0 ? ModUpdateState.UpToDate : ModUpdateState.NewerThanCatalog;
        return new ModUpdateStatus(state, installed.Version, latest);
    }
}
