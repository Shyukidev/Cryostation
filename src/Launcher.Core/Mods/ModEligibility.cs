using Launcher.Core.Catalog;

namespace Launcher.Core.Mods;

public enum RequiredGameState
{
    Present,

    /// <summary>The launcher can detect this game and did not find it on this PC.</summary>
    Missing,

    /// <summary>The launcher cannot tell: it does not know the game ID, or detection failed.</summary>
    Unverifiable
}

public sealed record RequiredGameStatus(string GameId, string DisplayName, RequiredGameState State)
{
    public bool IsSatisfied => State == RequiredGameState.Present;
}

/// <summary>
/// Decides whether a game that a mod requires is installed on this PC. The launcher owns the
/// answer: nothing in a catalog or package says how to detect a game or whether it is present.
/// Implementations fail closed, so an ID they do not know is never reported as present.
/// </summary>
public interface IRequiredGameDetector
{
    RequiredGameStatus Check(string gameId);
}

public enum ModIssueSeverity
{
    /// <summary>Shown to the user; does not stop the action.</summary>
    Warning,

    /// <summary>Stops downloading and installing the release.</summary>
    Blocking
}

public enum ModIssueKind
{
    RequiredGameMissing,
    RequiredGameUnverifiable,
    GameNotSupported,
    MarkedIncompatible,
    CompatibilityUnknown,

    /// <summary>Verified only for some game versions, which the launcher cannot read from an installation.</summary>
    GameVersionUnverifiable
}

/// <param name="SubjectId">The game the issue concerns.</param>
/// <param name="Detail">Data for display, such as a game-version constraint; never a sentence.</param>
public sealed record ModIssue(ModIssueKind Kind, ModIssueSeverity Severity, string SubjectId, string? Detail = null);

/// <summary>
/// What the launcher knows about acting on one release for one game. It is advisory metadata
/// for the user plus a convenience gate, and it never grants installation authority.
/// </summary>
public sealed record ModEligibility(
    IReadOnlyList<RequiredGameStatus> RequiredGames,
    IReadOnlyList<ModIssue> Issues,
    DependencyResolution Dependencies)
{
    public IReadOnlyList<ModIssue> BlockingIssues =>
        Issues.Where(issue => issue.Severity == ModIssueSeverity.Blocking).ToList();

    public IReadOnlyList<ModIssue> Warnings =>
        Issues.Where(issue => issue.Severity == ModIssueSeverity.Warning).ToList();

    /// <summary>
    /// True when the release must not be downloaded or installed: a required game is missing or
    /// unverifiable, the release is unsupported or marked incompatible, or a dependency cannot
    /// be resolved. Every download and installation path must honour this.
    /// </summary>
    public bool IsBlocked => Issues.Any(issue => issue.Severity == ModIssueSeverity.Blocking) || !Dependencies.IsResolved;
}

/// <summary>
/// The central rule that decides whether a catalog release may be downloaded or installed for
/// a game. It lives in Core so that presentation code and any later installation preflight
/// share one answer. A required-game check proves only that the game is installed on this PC,
/// not that the user owns it, so it is a convenience gate and not copy protection.
/// </summary>
public sealed class ModEligibilityEvaluator(IRequiredGameDetector requiredGames)
{
    public ModEligibility Evaluate(
        CatalogSnapshot catalog,
        CatalogMod mod,
        ModRelease release,
        string gameId,
        IReadOnlyList<InstalledModInfo> installed,
        IReadOnlyCollection<string>? additionalRequiredGameIds = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(mod);
        ArgumentNullException.ThrowIfNull(release);
        ArgumentException.ThrowIfNullOrEmpty(gameId);
        ArgumentNullException.ThrowIfNull(installed);

        var statuses = new List<RequiredGameStatus>();
        var issues = new List<ModIssue>();
        foreach (var requiredId in release.RequiredGameIds
                     .Concat(additionalRequiredGameIds ?? [])
                     .Distinct(StringComparer.Ordinal))
        {
            var status = requiredGames.Check(requiredId);
            statuses.Add(status);
            if (status.State == RequiredGameState.Missing)
            {
                issues.Add(new ModIssue(ModIssueKind.RequiredGameMissing, ModIssueSeverity.Blocking, requiredId));
            }
            else if (status.State == RequiredGameState.Unverifiable)
            {
                issues.Add(new ModIssue(ModIssueKind.RequiredGameUnverifiable, ModIssueSeverity.Blocking, requiredId));
            }
        }

        if (!mod.SupportedGameIds.Contains(gameId))
        {
            issues.Add(new ModIssue(ModIssueKind.GameNotSupported, ModIssueSeverity.Blocking, gameId));
            return new ModEligibility(statuses, issues, DependencyResolution.Empty);
        }

        AddCompatibilityIssues(release, gameId, issues);
        var dependencies = DependencyResolver.Resolve(catalog, mod, release, gameId, installed);
        return new ModEligibility(statuses, issues, dependencies);
    }

    private static void AddCompatibilityIssues(ModRelease release, string gameId, List<ModIssue> issues)
    {
        var entry = release.Compatibility.FirstOrDefault(candidate => candidate.GameId == gameId);
        switch (entry?.Status ?? CompatibilityStatus.Unknown)
        {
            case CompatibilityStatus.Incompatible:
                issues.Add(new ModIssue(ModIssueKind.MarkedIncompatible, ModIssueSeverity.Blocking, gameId));
                break;
            case CompatibilityStatus.Verified when entry is { GameVersionConstraint.IsAny: false }:
                // An installation does not reveal the game's version, so a range cannot be confirmed.
                issues.Add(new ModIssue(
                    ModIssueKind.GameVersionUnverifiable, ModIssueSeverity.Warning, gameId, entry.GameVersionConstraint.Text));
                break;
            case CompatibilityStatus.Verified:
                break;
            default:
                issues.Add(new ModIssue(ModIssueKind.CompatibilityUnknown, ModIssueSeverity.Warning, gameId));
                break;
        }
    }
}
