using Launcher.App.Resources;
using Launcher.Core.Catalog;
using Launcher.Core.Mods;

namespace Launcher.App.ViewModels;

/// <summary>Maps mod eligibility, update and dependency outcomes to user-facing text and status tones.</summary>
public static class ModTexts
{
    private const string Ellipsis = "…";

    /// <summary>
    /// The sentences that explain why a release cannot be downloaded, most important first: required
    /// games, then support and compatibility, then dependencies. A null eligibility means the
    /// requirements could not be checked at all. Empty when nothing blocks the release.
    /// </summary>
    public static IReadOnlyList<string> BlockedReasons(
        ModEligibility? eligibility,
        Func<string, string> gameName,
        Func<string, string> modName)
    {
        ArgumentNullException.ThrowIfNull(gameName);
        ArgumentNullException.ThrowIfNull(modName);
        if (eligibility is null)
        {
            return [AppStrings.ModBlockedUnchecked];
        }

        if (!eligibility.IsBlocked)
        {
            return [];
        }

        var reasons = new List<string>();
        reasons.AddRange(eligibility.RequiredGames
            .Where(status => status.State == RequiredGameState.Missing)
            .Select(status => AppStrings.Format(AppStrings.ModBlockedRequiredMissing, RequiredGameName(status))));
        reasons.AddRange(eligibility.RequiredGames
            .Where(status => status.State == RequiredGameState.Unverifiable)
            .Select(status => AppStrings.Format(AppStrings.ModBlockedRequiredUnverifiable, RequiredGameName(status))));
        foreach (var issue in eligibility.BlockingIssues)
        {
            switch (issue.Kind)
            {
                case ModIssueKind.GameNotSupported:
                    reasons.Add(AppStrings.Format(AppStrings.ModBlockedGameNotSupported, gameName(issue.SubjectId)));
                    break;
                case ModIssueKind.MarkedIncompatible:
                    reasons.Add(AppStrings.Format(AppStrings.ModBlockedIncompatible, gameName(issue.SubjectId)));
                    break;
            }
        }

        reasons.AddRange(eligibility.Dependencies.Problems.Select(problem => DependencyProblemText(problem, gameName, modName)));

        // A future blocking issue kind must still explain itself instead of blocking silently.
        if (reasons.Count == 0)
        {
            reasons.Add(AppStrings.ModBlockedUnchecked);
        }

        return reasons;
    }

    public static string DependencyProblemText(DependencyProblem problem, Func<string, string> gameName, Func<string, string> modName)
    {
        ArgumentNullException.ThrowIfNull(problem);
        ArgumentNullException.ThrowIfNull(gameName);
        ArgumentNullException.ThrowIfNull(modName);
        var dependency = modName(problem.ModId);
        var constraint = problem.Constraint is null ? AppStrings.ModAnyVersion : ConstraintText(problem.Constraint);
        return problem.Kind switch
        {
            DependencyProblemKind.MissingFromCatalog => AppStrings.Format(AppStrings.ModBlockedDependencyMissing, dependency),
            DependencyProblemKind.UnsupportedGame => AppStrings.Format(AppStrings.ModBlockedDependencyUnsupported, dependency),
            DependencyProblemKind.NoMatchingRelease => AppStrings.Format(AppStrings.ModBlockedDependencyNoRelease, dependency, constraint),
            DependencyProblemKind.VersionConflict => AppStrings.Format(
                AppStrings.ModBlockedDependencyConflict,
                dependency,
                problem.Selected?.ToString() ?? string.Empty,
                modName(problem.RequiredBy),
                constraint),
            DependencyProblemKind.Cycle => AppStrings.Format(AppStrings.ModBlockedDependencyCycle, dependency),
            _ => AppStrings.ModBlockedDependencyLimit
        };
    }

    /// <summary>The name a detector reported for a required game, falling back to its ID.</summary>
    public static string RequiredGameName(RequiredGameStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        return string.IsNullOrWhiteSpace(status.DisplayName) ? status.GameId : status.DisplayName;
    }

    public static string RequiredGameStateText(RequiredGameState state) => state switch
    {
        RequiredGameState.Present => AppStrings.RequiredGameFound,
        RequiredGameState.Missing => AppStrings.RequiredGameNotFound,
        _ => AppStrings.RequiredGameCannotBeChecked
    };

    public static StatusTone RequiredGameStateTone(RequiredGameState state) => state switch
    {
        RequiredGameState.Present => StatusTone.Success,
        _ => StatusTone.Warning
    };

    /// <summary>True when the status is worth a badge: an installed mod compared with the catalog.</summary>
    public static bool ShowsUpdateStatus(ModUpdateState state) =>
        state is ModUpdateState.UpdateAvailable or ModUpdateState.UpToDate or ModUpdateState.NewerThanCatalog;

    public static string UpdateStatusText(ModUpdateState state) => state switch
    {
        ModUpdateState.UpdateAvailable => AppStrings.ModUpdateAvailable,
        ModUpdateState.UpToDate => AppStrings.ModUpToDate,
        ModUpdateState.NewerThanCatalog => AppStrings.ModNewerThanCatalog,
        _ => AppStrings.ModUpdateUnknown
    };

    public static StatusTone UpdateStatusTone(ModUpdateState state) => state switch
    {
        ModUpdateState.UpdateAvailable => StatusTone.Accent,
        ModUpdateState.UpToDate => StatusTone.Success,
        ModUpdateState.NewerThanCatalog => StatusTone.Info,
        _ => StatusTone.Neutral
    };

    public static string DependencyStateText(DependencyInstallState state) => state switch
    {
        DependencyInstallState.Bundled => AppStrings.DependencyIncluded,
        DependencyInstallState.NotInstalled => AppStrings.DependencyNotInstalled,
        DependencyInstallState.Installed => AppStrings.DependencyInstalled,
        DependencyInstallState.UpdateRequired => AppStrings.DependencyUpdateRequired,
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null)
    };

    public static StatusTone DependencyStateTone(DependencyInstallState state) => state switch
    {
        DependencyInstallState.Installed => StatusTone.Success,
        DependencyInstallState.UpdateRequired => StatusTone.Warning,
        _ => StatusTone.Neutral
    };

    public static string ConstraintText(VersionConstraint constraint)
    {
        ArgumentNullException.ThrowIfNull(constraint);
        return constraint.IsAny ? AppStrings.ModAnyVersion : constraint.Text;
    }

    /// <summary>Trims whitespace and cuts text that is longer than <paramref name="maxLength"/> characters.</summary>
    public static string Truncate(string text, int maxLength)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLength, 1);
        var trimmed = text.Trim();
        if (trimmed.Length <= maxLength)
        {
            return trimmed;
        }

        // Do not cut a surrogate pair in half.
        var length = char.IsHighSurrogate(trimmed[maxLength - 1]) ? maxLength - 1 : maxLength;
        return trimmed[..length].TrimEnd() + Ellipsis;
    }
}
