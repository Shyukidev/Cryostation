using Launcher.Core.Catalog;

namespace Launcher.Core.Mods;

/// <summary>What the launcher knows about the newest release of one catalog mod for one game.</summary>
/// <param name="GameId">
/// The game the assessment is for: the preferred supported game when it is in the library,
/// otherwise the mod's first supported game that is in the library, then its first supported game.
/// </param>
/// <param name="Eligibility">Null when the mod has no usable latest release.</param>
/// <param name="Update">How the newest release compares with the version installed for the game.</param>
public sealed record AvailableModAssessment(
    CatalogMod Mod,
    string GameId,
    ModEligibility? Eligibility,
    ModUpdateStatus Update);

/// <summary>What the launcher knows about one installed mod.</summary>
/// <param name="Mod">The catalog entry, or null when the catalog does not list the mod.</param>
/// <param name="UnmetRequiredGames">
/// Games the installed release requires that are missing or cannot be verified. Empty when the
/// catalog does not list the installed release, because its requirements are then unknown.
/// </param>
public sealed record InstalledModAssessment(
    InstalledModInfo Installed,
    CatalogMod? Mod,
    ModUpdateStatus Update,
    IReadOnlyList<RequiredGameStatus> UnmetRequiredGames);

public sealed record ModAssessment(
    IReadOnlyList<AvailableModAssessment> Available,
    IReadOnlyList<InstalledModAssessment> Installed)
{
    public static ModAssessment Empty { get; } = new([], []);

    public AvailableModAssessment? Find(string modId) =>
        Available.FirstOrDefault(entry => string.Equals(entry.Mod.Id, modId, StringComparison.Ordinal));
}

/// <summary>
/// Evaluates every catalog mod and every installed mod once, so presentation reads finished
/// answers. Required-game checks may read the disk, so a pass should run off the UI thread; each
/// game is checked at most once per pass, and a later pass checks again.
/// </summary>
public sealed class ModAssessor(IRequiredGameDetector requiredGames)
{
    public ModAssessment Assess(
        CatalogSnapshot catalog,
        IReadOnlyCollection<string> libraryGameIds,
        InstalledModsSnapshot installed,
        string? preferredGameId = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(libraryGameIds);
        ArgumentNullException.ThrowIfNull(installed);

        var evaluator = new ModEligibilityEvaluator(new PassDetector(requiredGames));
        var available = new List<AvailableModAssessment>();
        foreach (var mod in catalog.Mods)
        {
            var gameId = preferredGameId is not null
                && mod.SupportedGameIds.Contains(preferredGameId, StringComparer.Ordinal)
                && libraryGameIds.Contains(preferredGameId, StringComparer.Ordinal)
                    ? preferredGameId
                    : mod.SupportedGameIds.FirstOrDefault(libraryGameIds.Contains) ?? mod.SupportedGameIds.FirstOrDefault();
            if (gameId is null)
            {
                continue;
            }

            var installedForGame = installed.ForGame(gameId);
            var release = mod.LatestRelease;
            var eligibility = release is null ? null : evaluator.Evaluate(catalog, mod, release, gameId, installedForGame);
            var update = ModUpdateEvaluator.Evaluate(mod, installedForGame.FirstOrDefault(entry => entry.ModId == mod.Id));
            available.Add(new AvailableModAssessment(mod, gameId, eligibility, update));
        }

        var installedMods = new List<InstalledModAssessment>();
        foreach (var info in installed.Mods)
        {
            var mod = catalog.Mods.FirstOrDefault(candidate => candidate.Id == info.ModId);
            IReadOnlyList<RequiredGameStatus> unmet = [];
            if (mod is not null && mod.Releases.FirstOrDefault(candidate => candidate.Version == info.Version) is { } release)
            {
                unmet = evaluator.Evaluate(catalog, mod, release, info.GameId, installed.ForGame(info.GameId))
                    .RequiredGames
                    .Where(status => !status.IsSatisfied)
                    .ToList();
            }

            installedMods.Add(new InstalledModAssessment(info, mod, ModUpdateEvaluator.Evaluate(mod, info), unmet));
        }

        return new ModAssessment(available, installedMods);
    }

    /// <summary>Remembers each answer for one pass so a game that many mods require is checked once.</summary>
    private sealed class PassDetector(IRequiredGameDetector inner) : IRequiredGameDetector
    {
        private readonly Dictionary<string, RequiredGameStatus> _answers = new(StringComparer.Ordinal);

        public RequiredGameStatus Check(string gameId)
        {
            if (!_answers.TryGetValue(gameId, out var status))
            {
                status = inner.Check(gameId);
                _answers[gameId] = status;
            }

            return status;
        }
    }
}

/// <summary>
/// Reports every game as unverifiable, so a mod that requires a game stays blocked when the
/// launcher has no way to detect games. Mods without required games are unaffected.
/// </summary>
public sealed class UnverifiableRequiredGameDetector : IRequiredGameDetector
{
    public RequiredGameStatus Check(string gameId)
    {
        ArgumentException.ThrowIfNullOrEmpty(gameId);
        return new RequiredGameStatus(gameId, gameId, RequiredGameState.Unverifiable);
    }
}
