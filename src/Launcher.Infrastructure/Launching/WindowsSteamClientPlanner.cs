using Launcher.Core;
using Launcher.Core.Launching;
using Launcher.Infrastructure.GameLibrary;

namespace Launcher.Infrastructure.Launching;

/// <summary>
/// Plans <c>steam.exe -applaunch &lt;appid&gt; [arguments]</c> (ADR 0012). The Steam folder comes
/// from the read-only <see cref="ISteamRootLocator"/>; <c>steam.exe</c> in it is validated through
/// open handles exactly like a game executable (<see cref="WindowsGameLaunchPlanner"/>): a regular
/// local file on a fixed drive, not a link, strictly inside the Steam folder's final path, named
/// <c>steam.exe</c>, held without write or delete sharing until the process has started. Its
/// publisher signature is then checked through that same held handle (O7,
/// <see cref="ISteamClientPublisherVerifier"/>): only a client signed by Valve Corp. is planned. Nothing
/// about Steam is written. The app ID and the arguments are checked again here, so no caller can
/// pass anything the rules do not allow.
/// </summary>
public sealed class WindowsSteamClientPlanner(ISteamRootLocator rootLocator, ISteamClientPublisherVerifier publisherVerifier) : ISteamClientPlanner
{
    public const string ClientFileName = "steam.exe";

    public GameLaunchPlan Plan(string appId, IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(rootLocator);
        ArgumentNullException.ThrowIfNull(publisherVerifier);
        ArgumentNullException.ThrowIfNull(arguments);
        if (!SteamApps.IsValidAppId(appId) || !SteamApps.LibraryGames.ContainsKey(appId))
        {
            throw new GameLaunchException(GameLaunchError.SteamLaunchNotSupported);
        }

        if (!SteamLaunchArgumentRules.AreValid(arguments))
        {
            throw new GameLaunchException(GameLaunchError.InvalidSteamArguments);
        }

        IReadOnlyList<string> roots;
        try
        {
            roots = rootLocator.FindRoots().Roots;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw new GameLaunchException(GameLaunchError.SteamNotFound);
        }

        string[] steamArguments = ["-applaunch", appId, .. arguments];
        var failure = GameLaunchError.SteamNotFound;
        foreach (var candidate in roots)
        {
            var plan = TryPlan(candidate, steamArguments, publisherVerifier, out var error);
            if (plan is not null)
            {
                return plan;
            }

            failure = MoreSpecific(failure, error);
        }

        throw new GameLaunchException(failure);
    }

    /// <summary>
    /// Why no client could be planned: busy wins (trying again helps), then a client that passed the
    /// file checks but not the publisher check (repairing Steam helps), then a client that was found
    /// but refused, then "not found", which is said only when no candidate had a client at all.
    /// </summary>
    private static GameLaunchError MoreSpecific(GameLaunchError current, GameLaunchError next) =>
        Rank(current) >= Rank(next) ? current : next;

    private static int Rank(GameLaunchError error) => error switch
    {
        GameLaunchError.SteamBusy => 3,
        GameLaunchError.SteamClientNotVerified => 2,
        GameLaunchError.SteamClientNotAllowed => 1,
        _ => 0
    };

    /// <summary>Maps a planner refusal of <c>steam.exe</c> or its folder to a Steam error.</summary>
    private static GameLaunchError Classify(GameLaunchError error) => error switch
    {
        GameLaunchError.ExecutableNotFound or GameLaunchError.GameNotAvailable => GameLaunchError.SteamNotFound,
        GameLaunchError.ExecutableInUse => GameLaunchError.SteamBusy,
        _ => GameLaunchError.SteamClientNotAllowed
    };

    /// <summary>A plan for <c>steam.exe</c> in this folder, or null with the reason it did not pass.</summary>
    private static GameLaunchPlan? TryPlan(
        string candidateRoot,
        IReadOnlyList<string> steamArguments,
        ISteamClientPublisherVerifier publisherVerifier,
        out GameLaunchError error)
    {
        error = GameLaunchError.SteamClientNotAllowed;
        if (string.IsNullOrEmpty(candidateRoot))
        {
            error = GameLaunchError.SteamNotFound;
            return null;
        }

        var root = candidateRoot.Length > 3 ? candidateRoot.TrimEnd('\\') : candidateRoot;
        if (!LaunchPathRules.IsCanonicalLocalPath(root, LaunchPathRules.MaxExecutablePathLength, allowDriveRoot: false))
        {
            return null;
        }

        var executable = Path.Combine(root, ClientFileName);
        if (LaunchPathRules.CheckExecutablePath(executable) != GameLaunchError.None)
        {
            return null;
        }

        var hold = new WindowsGameLaunchPlanner.HandleHold();
        try
        {
            var rootFinalPath = WindowsGameLaunchPlanner.ResolveRoot(root);
            var finalPath = WindowsGameLaunchPlanner.OpenExecutable(executable, rootFinalPath, hold, requireSingleLink: true, out var handle);
            if (!string.Equals(Path.GetFileName(finalPath), ClientFileName, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(Path.GetDirectoryName(finalPath), rootFinalPath, StringComparison.OrdinalIgnoreCase))
            {
                hold.Dispose();
                return null;
            }

            // O7: the publisher check reads the file through the held handle (read access, read
            // sharing only), so the file that is checked is the file that is started. A check that
            // fails unexpectedly counts as "not verified" for this folder only: fail closed, release
            // the client and try the next folder.
            if (VerifyPublisher(publisherVerifier, handle, finalPath) != SteamClientSignatureCheck.SignedByValve)
            {
                hold.Dispose();
                error = GameLaunchError.SteamClientNotVerified;
                return null;
            }

            // Steam's own folder as working directory, as when it is started from its shortcut.
            error = GameLaunchError.None;
            return new GameLaunchPlan(executable, finalPath, steamArguments, rootFinalPath, hold);
        }
        catch (GameLaunchException exception)
        {
            hold.Dispose();
            error = Classify(exception.Error);
            return null;
        }
        catch
        {
            hold.Dispose();
            throw;
        }
    }

    /// <summary>The verifier's result; any exception it throws is treated as <see cref="SteamClientSignatureCheck.NotTrusted"/>.</summary>
    private static SteamClientSignatureCheck VerifyPublisher(ISteamClientPublisherVerifier publisherVerifier, Microsoft.Win32.SafeHandles.SafeFileHandle handle, string finalPath)
    {
        try
        {
            return publisherVerifier.Verify(handle, finalPath);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return SteamClientSignatureCheck.NotTrusted;
        }
    }
}
