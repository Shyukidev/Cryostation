namespace Launcher.Core.Launching;

/// <summary>How a game is started (ADR 0012). Only the user chooses it, per game.</summary>
public enum LaunchMethod
{
    /// <summary>The game's executable is started directly (ADR 0007).</summary>
    Direct,

    /// <summary>Steam is asked to start the game: <c>steam.exe -applaunch &lt;appid&gt;</c>.</summary>
    Steam,

    /// <summary>
    /// A PS2 game is started in PCSX2 with its disc image (ADR 0014): the user's chosen
    /// <c>pcsx2-qt.exe</c> with the launcher-owned argument vector of <see cref="Pcsx2LaunchArguments"/>.
    /// </summary>
    Pcsx2
}

/// <summary>
/// The user's launch options for one game. Only the user edits a profile; catalog metadata,
/// packages, and mods never supply executable paths or arguments. A stored profile is
/// untrusted and is revalidated before every launch.
/// </summary>
public sealed record GameLaunchProfile
{
    public GameLaunchProfile(
        string gameId,
        IReadOnlyList<string>? arguments = null,
        string? workingDirectory = null,
        bool allowMultipleInstances = false,
        LaunchMethod method = LaunchMethod.Direct,
        string? emulatorExecutablePath = null,
        bool startFullscreen = false,
        bool exitWithGame = true)
    {
        ArgumentNullException.ThrowIfNull(gameId);
        GameId = gameId;
        Arguments = arguments is null ? [] : [.. arguments];
        WorkingDirectory = workingDirectory;
        AllowMultipleInstances = allowMultipleInstances;
        Method = method;
        EmulatorExecutablePath = emulatorExecutablePath;
        StartFullscreen = startFullscreen;
        ExitWithGame = exitWithGame;
    }

    public string GameId { get; }

    /// <summary>Each element is passed to the game as one exact argument; nothing is parsed or expanded.</summary>
    public IReadOnlyList<string> Arguments { get; }

    /// <summary>Null means the executable's folder.</summary>
    public string? WorkingDirectory { get; }

    public bool AllowMultipleInstances { get; }

    /// <summary>
    /// Direct by default. Through Steam, the arguments must also pass
    /// <see cref="SteamLaunchArgumentRules"/> and the working directory is not used.
    /// </summary>
    public LaunchMethod Method { get; }

    /// <summary>
    /// The PCSX2 program the user chose for this game (<see cref="LaunchMethod.Pcsx2"/> only; null
    /// for every other method). Null in a PCSX2 profile means "not configured yet".
    /// </summary>
    public string? EmulatorExecutablePath { get; }

    /// <summary>PCSX2 only: pass <c>-fullscreen</c>. Off passes nothing, so PCSX2's own setting applies.</summary>
    public bool StartFullscreen { get; }

    /// <summary>PCSX2 only: pass <c>-batch</c>, so PCSX2 closes when the game shuts down. On by default.</summary>
    public bool ExitWithGame { get; }

    /// <summary>
    /// The game's default profile: no arguments, no working directory, one instance, the default
    /// method of <see cref="EmulatedGames"/> (<see cref="LaunchMethod.Pcsx2"/> for a PS2 game) and
    /// the emulator defaults (no PCSX2 chosen, no full screen, close PCSX2 with the game).
    /// </summary>
    public static GameLaunchProfile CreateDefault(string gameId) =>
        new(gameId, method: EmulatedGames.GetDefaultMethod(gameId));

    public bool Equals(GameLaunchProfile? other) =>
        other is not null &&
        string.Equals(GameId, other.GameId, StringComparison.Ordinal) &&
        Arguments.SequenceEqual(other.Arguments, StringComparer.Ordinal) &&
        string.Equals(WorkingDirectory, other.WorkingDirectory, StringComparison.Ordinal) &&
        AllowMultipleInstances == other.AllowMultipleInstances &&
        Method == other.Method &&
        string.Equals(EmulatorExecutablePath, other.EmulatorExecutablePath, StringComparison.Ordinal) &&
        StartFullscreen == other.StartFullscreen &&
        ExitWithGame == other.ExitWithGame;

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(GameId, StringComparer.Ordinal);
        foreach (var argument in Arguments)
        {
            hash.Add(argument, StringComparer.Ordinal);
        }

        hash.Add(WorkingDirectory, StringComparer.Ordinal);
        hash.Add(AllowMultipleInstances);
        hash.Add(Method);
        hash.Add(EmulatorExecutablePath, StringComparer.Ordinal);
        hash.Add(StartFullscreen);
        hash.Add(ExitWithGame);
        return hash.ToHashCode();
    }
}

/// <summary>Bounds and character rules for launch profiles, applied on save and again before launch.</summary>
public static class GameLaunchProfileRules
{
    public const int MaxArguments = 32;
    public const int MaxArgumentLength = 256;
    public const int MaxGameIdLength = 64;

    public static GameLaunchError Validate(GameLaunchProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (!IsValidGameId(profile.GameId))
        {
            return GameLaunchError.UnknownGame;
        }

        if (!AreValidArguments(profile.Arguments))
        {
            return GameLaunchError.InvalidArguments;
        }

        if (!Enum.IsDefined(profile.Method))
        {
            return GameLaunchError.InvalidProfile;
        }

        // A game without a launch entry is refused by the launch policy, not here; a launchable game
        // takes only the methods its entry allows (ADR 0014: PCSX2 only for a PS2 game, never for a
        // Windows game).
        if (EmulatedGames.IsLaunchable(profile.GameId) && !EmulatedGames.IsMethodAllowed(profile.GameId, profile.Method))
        {
            return GameLaunchError.LaunchMethodNotSupported;
        }

        if (profile.Method == LaunchMethod.Pcsx2)
        {
            return ValidatePcsx2(profile);
        }

        // The emulator fields belong to a PCSX2 profile only.
        if (profile.EmulatorExecutablePath is not null || profile.StartFullscreen || !profile.ExitWithGame)
        {
            return GameLaunchError.InvalidProfile;
        }

        if (profile.Method == LaunchMethod.Steam && !SteamLaunchArgumentRules.AreValid(profile.Arguments))
        {
            return GameLaunchError.InvalidSteamArguments;
        }

        if (profile.WorkingDirectory is not null &&
            LaunchPathRules.CheckWorkingDirectory(profile.WorkingDirectory) != GameLaunchError.None)
        {
            return GameLaunchError.InvalidWorkingDirectory;
        }

        return GameLaunchError.None;
    }

    /// <summary>
    /// ADR 0014: a PCSX2 profile has no free arguments, no working directory and one instance (all
    /// PS2 games share the owner's PCSX2 profile). A chosen PCSX2 program must be a canonical local
    /// <c>.exe</c> path named <c>pcsx2-qt.exe</c>; the planner checks the file itself before every start.
    /// </summary>
    private static GameLaunchError ValidatePcsx2(GameLaunchProfile profile)
    {
        if (profile.Arguments.Count != 0 || profile.WorkingDirectory is not null || profile.AllowMultipleInstances)
        {
            return GameLaunchError.InvalidProfile;
        }

        return profile.EmulatorExecutablePath is null
            ? GameLaunchError.None
            : Pcsx2LaunchArguments.CheckExecutablePath(profile.EmulatorExecutablePath);
    }

    public static bool AreValidArguments(IReadOnlyList<string?>? arguments) =>
        arguments is not null &&
        arguments.Count <= MaxArguments &&
        arguments.All(IsValidArgument);

    /// <summary>
    /// Empty arguments are allowed. Control characters other than tab and unpaired UTF-16
    /// surrogates are rejected because they cannot be passed or stored faithfully.
    /// </summary>
    public static bool IsValidArgument(string? argument)
    {
        if (argument is null || argument.Length > MaxArgumentLength)
        {
            return false;
        }

        for (var i = 0; i < argument.Length; i++)
        {
            var c = argument[i];
            if (char.IsControl(c) && c != '\t')
            {
                return false;
            }

            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= argument.Length || !char.IsLowSurrogate(argument[i + 1]))
                {
                    return false;
                }

                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Lowercase ASCII words separated by single hyphens, as used for registered game IDs.</summary>
    public static bool IsValidGameId(string? gameId)
    {
        if (string.IsNullOrEmpty(gameId) || gameId.Length > MaxGameIdLength)
        {
            return false;
        }

        var afterHyphen = true;
        foreach (var c in gameId)
        {
            if (c == '-')
            {
                if (afterHyphen)
                {
                    return false;
                }

                afterHyphen = true;
            }
            else if (c is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                afterHyphen = false;
            }
            else
            {
                return false;
            }
        }

        return !afterHyphen;
    }
}

/// <summary>
/// The allow-list for arguments passed through Steam (ADR 0012, section 3). Steam re-parses its own
/// command line before it forwards the rest to the game, so only arguments that mean the same
/// thing however they are quoted again are allowed: no white space, no quote and no character a
/// command line treats specially, and nothing Steam itself could read as an instruction.
/// The characters are an allow-list; the argument names cannot be one, because each game defines
/// its own switches (<c>-screen-width</c>, <c>+map</c>, ...). Only the two known Steam instructions
/// are refused by name, so a Steam client switch such as <c>-silent</c> after
/// <c>-applaunch &lt;appid&gt;</c> passes. That is accepted because the arguments are the user's own
/// (profiles are not imported or shared); if profiles ever become shareable, refuse Steam client
/// switch names and a leading <c>+</c> as well (ADR 0012, section 3).
/// </summary>
public static class SteamLaunchArgumentRules
{
    public const int MaxArguments = 16;
    public const int MaxArgumentLength = 256;

    /// <summary>The characters allowed besides ASCII letters and digits.</summary>
    public const string AllowedPunctuation = "-_.,:=+/\\@#%";

    public static bool AreValid(IReadOnlyList<string?>? arguments) =>
        arguments is not null && arguments.Count <= MaxArguments && arguments.All(IsValid);

    public static bool IsValid(string? argument)
    {
        if (argument is not { Length: >= 1 and <= MaxArgumentLength }
            || string.Equals(argument, "-applaunch", StringComparison.OrdinalIgnoreCase)
            || argument.StartsWith("steam:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (var c in argument)
        {
            if (!char.IsAsciiLetterOrDigit(c) && !AllowedPunctuation.Contains(c, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}
