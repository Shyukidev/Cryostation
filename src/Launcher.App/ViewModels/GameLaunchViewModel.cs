using System.Globalization;
using System.Windows.Input;
using Avalonia.Threading;
using Launcher.App.Library;
using Launcher.App.Resources;
using Launcher.Core.Launching;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.ViewModels;

/// <summary>
/// Launch state and launch options of one game. The launch service validates and starts the
/// process; this class only presents its state. Without a service, launching stays unavailable.
/// </summary>
public sealed class GameLaunchViewModel : ObservableObject, IDisposable
{
    private readonly string _gameId;
    private readonly IGameLaunchService? _service;
    private readonly ILogger _logger;
    private GameInstallationState _installation;
    private bool _hasExecutable;
    private GameRunStatus _status = GameRunStatus.Stopped;
    private bool _launchPending;
    private GameLaunchError _launchError;
    private GameLaunchProfile _savedProfile;
    private bool _profileLoadStarted;
    private bool _isProfileLoaded;
    private bool _isProfileBusy;
    private bool _isStored;
    private string _argumentsText = string.Empty;
    private string _workingDirectoryText = string.Empty;
    private bool _allowMultipleInstances;
    private bool _launchThroughSteam;
    private string? _discImagePath;
    private string? _emulatorExecutablePath;
    private bool _startFullscreen;
    private bool _exitWithGame;
    private string? _optionsMessageTitle;
    private string? _optionsMessage;
    private StatusTone _optionsMessageTone;
    private bool _disposed;

    public GameLaunchViewModel(string gameId, IGameLaunchService? service, ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        _gameId = gameId;
        _service = service;
        _logger = logger ?? NullLogger.Instance;
        _savedProfile = GameLaunchProfile.CreateDefault(gameId);
        IsSupported = service is not null && service.IsLaunchSupported(gameId);

        // ADR 0014: a PS2 game starts only in PCSX2, so its panel offers the PCSX2 options and never
        // the Direct/Steam ones; which method a game uses comes from the launcher's own table.
        IsPcsx2 = Launcher.Core.EmulatedGames.UsesDiscImage(gameId);
        _startFullscreen = _savedProfile.StartFullscreen;
        _exitWithGame = _savedProfile.ExitWithGame;
        LaunchCommand = new RelayCommand(() => _ = LaunchAsync());
        SaveLaunchOptionsCommand = new RelayCommand(() => _ = SaveOptionsAsync());
        ResetLaunchOptionsCommand = new RelayCommand(() => _ = ResetOptionsAsync());
        if (service is not null)
        {
            service.StatusChanged += OnStatusChanged;
            _status = service.GetStatus(gameId);
        }
    }

    /// <summary>True when a launch service exists and supports this game.</summary>
    public bool IsSupported { get; }

    /// <summary>True for a PS2 game, which is started in PCSX2 with the disc image (ADR 0014).</summary>
    public bool IsPcsx2 { get; }

    /// <summary>The arguments, working directory, Steam and instance options of a Windows game.</summary>
    public bool ShowsDirectOptions => IsSupported && !IsPcsx2;

    /// <summary>The PCSX2 program, disc image and the two PCSX2 toggles of a PS2 game.</summary>
    public bool ShowsPcsx2Options => IsSupported && IsPcsx2;

    public ICommand LaunchCommand { get; }
    public ICommand SaveLaunchOptionsCommand { get; }
    public ICommand ResetLaunchOptionsCommand { get; }

    /// <summary>
    /// Why Launch is disabled for an App-level reason, such as a profile switch of this game that
    /// is running (ADR 0011). View-model state only: launching itself knows nothing of profiles.
    /// </summary>
    internal Func<string?>? LaunchBlockedReason { get; set; }

    /// <summary>
    /// An App-level check that runs after Launch is clicked and immediately before the game is
    /// started (fail closed): null lets the launch go ahead, any reason withholds it, and the
    /// owner of the check shows that reason. Launching itself knows nothing of what is checked
    /// (ADR 0013, O7: whether an interrupted change of the game's mods is recorded).
    /// </summary>
    internal Func<Task<string?>>? LaunchPrecheck { get; set; }

    /// <summary>The App-level availability changed: the launch bindings are read again.</summary>
    internal void RefreshLaunchAvailability()
    {
        OnPropertyChanged(nameof(CanLaunch));
        OnPropertyChanged(nameof(LaunchUnavailableReason));
        OnPropertyChanged(nameof(LaunchToolTip));
    }

    public bool CanLaunch => GetUnavailableReason() is null;
    public string LaunchUnavailableReason => GetUnavailableReason() ?? string.Empty;
    public string LaunchToolTip => GetUnavailableReason()
        ?? _savedProfile.Method switch
        {
            LaunchMethod.Steam => AppStrings.LaunchGameSteamHelp,
            LaunchMethod.Pcsx2 => AppStrings.LaunchGamePcsx2Help,
            _ => AppStrings.LaunchGameHelp
        };
    public bool IsStarting => _launchPending || _status.State == GameRunState.Starting;
    public string LaunchButtonText => IsStarting ? AppStrings.LaunchGameStarting : AppStrings.LaunchGame;

    public GameRunState RunState => _status.State;

    public string RunStatusText => _status.State switch
    {
        GameRunState.Stopped when ShowsPcsx2Options && _discImagePath is null => AppStrings.RunStatusNotConfiguredDiscImage,
        GameRunState.Stopped when ShowsPcsx2Options && _isProfileLoaded && _savedProfile.EmulatorExecutablePath is null =>
            AppStrings.RunStatusNotConfiguredPcsx2,
        GameRunState.Stopped => AppStrings.RunStatusStopped,
        GameRunState.Starting when _savedProfile.Method == LaunchMethod.Steam => AppStrings.RunStatusStartingSteam,
        GameRunState.Starting when IsPcsx2 => AppStrings.RunStatusStartingPcsx2,
        GameRunState.Starting => AppStrings.RunStatusStarting,
        GameRunState.Running when IsPcsx2 => AppStrings.RunStatusRunningPcsx2,
        GameRunState.Running when _status.RunningInstances > 1 =>
            AppStrings.Format(AppStrings.RunStatusRunningInstances, _status.RunningInstances),
        GameRunState.Running => AppStrings.RunStatusRunning,
        GameRunState.Exited when _status.ExitCode is { } exitCode =>
            AppStrings.Format(AppStrings.RunStatusExited, FormatExitCode(exitCode)),
        GameRunState.Exited => AppStrings.RunStatusExitedUnknown,
        GameRunState.Failed => AppStrings.RunStatusFailed,
        GameRunState.HandedOff => AppStrings.RunStatusHandedOff,
        _ => throw new InvalidOperationException($"Unsupported run state {_status.State}.")
    };

    public StatusTone RunStatusTone => _status.State switch
    {
        GameRunState.Stopped => StatusTone.Neutral,
        GameRunState.Starting => StatusTone.Info,
        GameRunState.Running => StatusTone.Success,
        GameRunState.Exited when _status.ExitCode is null or 0 => StatusTone.Neutral,
        GameRunState.Exited => StatusTone.Warning,
        GameRunState.Failed => StatusTone.Danger,
        GameRunState.HandedOff => StatusTone.Info,
        _ => throw new InvalidOperationException($"Unsupported run state {_status.State}.")
    };

    public string RunStatusHelp => AppStrings.RunStatusScope;
    public bool ShowQuickExitHint => _status is { State: GameRunState.Exited, ExitedQuickly: true };

    /// <summary>PCSX2 that closes at once usually lacks its BIOS setup or cannot read the image (ADR 0014, section 6).</summary>
    public string QuickExitTitle => IsPcsx2 ? AppStrings.QuickExitPcsx2Title : AppStrings.QuickExitTitle;

    public string QuickExitMessage => IsPcsx2 ? AppStrings.QuickExitPcsx2Message : AppStrings.QuickExitMessage;

    /// <summary>While Steam is asked to start the game and the launcher waits to see it (ADR 0012).</summary>
    public bool ShowSteamWaitingHint => _status.State == GameRunState.Starting && _savedProfile.Method == LaunchMethod.Steam;

    /// <summary>Steam was asked to start the game, and the game was not seen in time.</summary>
    public bool ShowHandedOffHint => _status.State == GameRunState.HandedOff;
    public bool HasLaunchError => _launchError != GameLaunchError.None;
    public string LaunchErrorMessage => HasLaunchError ? GetErrorMessage(_launchError) : string.Empty;

    public string ArgumentsText
    {
        get => _argumentsText;
        set
        {
            if (SetProperty(ref _argumentsText, value ?? string.Empty))
            {
                OnOptionsChanged();
            }
        }
    }

    public string WorkingDirectoryText
    {
        get => _workingDirectoryText;
        set
        {
            if (SetProperty(ref _workingDirectoryText, value ?? string.Empty))
            {
                OnOptionsChanged();
            }
        }
    }

    public bool AllowMultipleInstances
    {
        get => _allowMultipleInstances;
        set
        {
            if (SetProperty(ref _allowMultipleInstances, value))
            {
                OnOptionsChanged();
            }
        }
    }

    /// <summary>
    /// "Launch through Steam" (ADR 0012): Steam starts the installation it manages, so the option is
    /// offered only for that one. It can always be turned off again.
    /// </summary>
    public bool LaunchThroughSteam
    {
        get => _launchThroughSteam;
        set
        {
            if (SetProperty(ref _launchThroughSteam, value))
            {
                OnOptionsChanged();
                OnPropertyChanged(nameof(ArgumentsHelp));
                OnPropertyChanged(nameof(WorkingDirectoryHelp));
            }
        }
    }

    /// <summary>The chosen PCSX2 program in the options being edited (saved with Save).</summary>
    public string? EmulatorExecutablePath => _emulatorExecutablePath;

    public bool HasEmulator => _emulatorExecutablePath is not null;

    /// <summary>The program's file name only; the full path is never shown in a status text.</summary>
    public string EmulatorFileName => _emulatorExecutablePath is null
        ? AppStrings.Pcsx2ProgramNotChosen
        : Path.GetFileName(_emulatorExecutablePath);

    /// <summary>The registered disc image's file name; it is changed through the registration, not Save.</summary>
    public string DiscImageFileName => _discImagePath is null ? AppStrings.DiscImageNotChosen : Path.GetFileName(_discImagePath);

    /// <summary>"Start in full screen" (ADR 0014, O2): off passes nothing, so PCSX2's own setting applies.</summary>
    public bool StartFullscreen
    {
        get => _startFullscreen;
        set
        {
            if (SetProperty(ref _startFullscreen, value))
            {
                OnOptionsChanged();
            }
        }
    }

    /// <summary>"Close PCSX2 when the game shuts down" (<c>-batch</c>, ADR 0014, O1), on by default.</summary>
    public bool ExitWithGame
    {
        get => _exitWithGame;
        set
        {
            if (SetProperty(ref _exitWithGame, value))
            {
                OnOptionsChanged();
            }
        }
    }

    /// <summary>
    /// Takes the PCSX2 program the user picked into the options being edited, after the launcher's
    /// lexical rule (<c>pcsx2-qt.exe</c>, a canonical local path, not at a drive root). A refused
    /// program is reported without its path and leaves the options unchanged. Save stores it; the
    /// launch checks the file itself, by handle, immediately before every start.
    /// </summary>
    public void ChooseEmulator(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!IsPcsx2 || !CanEditOptions)
        {
            return;
        }

        var error = Pcsx2LaunchArguments.CheckExecutablePath(path);
        if (error != GameLaunchError.None)
        {
            SetOptionsMessage(StatusTone.Danger, AppStrings.LaunchOptionsPickerFailedTitle, GetErrorMessage(error));
            return;
        }

        SetOptionsMessage(StatusTone.Neutral, null, null);
        if (!string.Equals(_emulatorExecutablePath, path, StringComparison.Ordinal))
        {
            _emulatorExecutablePath = path;
            OnPropertyChanged(nameof(EmulatorExecutablePath));
            OnPropertyChanged(nameof(HasEmulator));
            OnPropertyChanged(nameof(EmulatorFileName));
            OnOptionsChanged();
        }
    }

    /// <summary>True when the registered installation is the one Steam discovery found.</summary>
    public bool IsSteamInstallation => _installation == GameInstallationState.SteamDetected;

    public bool CanEditLaunchMethod => CanEditOptions && (IsSteamInstallation || _launchThroughSteam);

    public string LaunchThroughSteamHelp => IsSteamInstallation
        ? AppStrings.LaunchThroughSteamHelp
        : AppStrings.LaunchThroughSteamNeedsSteamInstallation;

    /// <summary>Steam starts the game in its own folder, so the working directory applies to the direct launch only.</summary>
    public bool CanEditWorkingDirectory => CanEditOptions && !_launchThroughSteam;

    public string WorkingDirectoryHelp => _launchThroughSteam ? AppStrings.WorkingDirectorySteamHelp : AppStrings.WorkingDirectoryHelp;

    public string ArgumentsHelp => _launchThroughSteam
        ? AppStrings.Format(
            AppStrings.LaunchArgumentsSteamHelp, SteamLaunchArgumentRules.MaxArguments, SteamLaunchArgumentRules.MaxArgumentLength)
        : AppStrings.Format(
            AppStrings.LaunchArgumentsHelp, GameLaunchProfileRules.MaxArguments, GameLaunchProfileRules.MaxArgumentLength);

    public bool IsProfileBusy => _isProfileBusy;
    public bool CanEditOptions => IsSupported && _isProfileLoaded && !_isProfileBusy;
    public bool IsDirty => _isProfileLoaded && !BuildProfile().Equals(_savedProfile);
    public bool CanSaveOptions => CanEditOptions && IsDirty;
    public bool CanResetOptions => CanEditOptions && (_isStored || IsDirty);
    public bool HasOptionsMessage => _optionsMessage is not null;
    public string OptionsMessageTitle => _optionsMessageTitle ?? string.Empty;
    public string OptionsMessage => _optionsMessage ?? string.Empty;
    public StatusTone OptionsMessageTone => _optionsMessageTone;

    /// <summary>
    /// Splits the arguments box into exact arguments: one per line, with one trailing line break
    /// ignored. Blank lines are empty arguments; empty text means no arguments.
    /// </summary>
    public static IReadOnlyList<string> ParseArguments(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (normalized.EndsWith('\n'))
        {
            normalized = normalized[..^1];
        }

        return normalized.Split('\n');
    }

    /// <summary>The inverse of <see cref="ParseArguments"/>.</summary>
    public static string FormatArguments(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        if (arguments.Count == 0)
        {
            return string.Empty;
        }

        var text = string.Join('\n', arguments);
        return arguments[^1].Length == 0 ? text + "\n" : text;
    }

    public static string FormatExitCode(int exitCode) => exitCode < 0
        ? "0x" + exitCode.ToString("X8", CultureInfo.InvariantCulture)
        : exitCode.ToString(CultureInfo.InvariantCulture);

    public static string GetErrorMessage(GameLaunchError error) => error switch
    {
        GameLaunchError.UnknownGame => AppStrings.LaunchErrorUnknownGame,
        GameLaunchError.LaunchNotSupported => AppStrings.LaunchErrorNotSupported,
        GameLaunchError.GameNotAvailable => AppStrings.LaunchErrorGameNotAvailable,
        GameLaunchError.InvalidGameFolder => AppStrings.LaunchErrorInvalidGameFolder,
        GameLaunchError.ExecutableNotConfigured => AppStrings.LaunchErrorExecutableNotConfigured,
        GameLaunchError.InvalidExecutablePath => AppStrings.LaunchErrorInvalidExecutablePath,
        GameLaunchError.UnsupportedExecutableType => AppStrings.LaunchErrorUnsupportedExecutableType,
        GameLaunchError.ExecutableNotFound => AppStrings.LaunchErrorExecutableNotFound,
        GameLaunchError.ExecutableNotAllowed => AppStrings.LaunchErrorExecutableNotAllowed,
        GameLaunchError.ExecutableOutsideGameRoot => AppStrings.LaunchErrorExecutableOutsideGameRoot,
        GameLaunchError.ExecutableInUse => AppStrings.LaunchErrorExecutableInUse,
        GameLaunchError.InvalidWorkingDirectory => AppStrings.LaunchErrorInvalidWorkingDirectory,
        GameLaunchError.WorkingDirectoryNotFound => AppStrings.LaunchErrorWorkingDirectoryNotFound,
        GameLaunchError.WorkingDirectoryOutsideGameRoot => AppStrings.LaunchErrorWorkingDirectoryOutsideGameRoot,
        GameLaunchError.InvalidArguments => AppStrings.Format(
            AppStrings.LaunchErrorInvalidArguments, GameLaunchProfileRules.MaxArguments, GameLaunchProfileRules.MaxArgumentLength),
        GameLaunchError.InvalidProfile => AppStrings.LaunchErrorInvalidProfile,
        GameLaunchError.ProfileUnavailable => AppStrings.LaunchErrorProfileUnavailable,
        GameLaunchError.LauncherElevated => AppStrings.LaunchErrorLauncherElevated,
        GameLaunchError.PrivilegeCheckFailed => AppStrings.LaunchErrorPrivilegeCheckFailed,
        GameLaunchError.AlreadyRunning => AppStrings.LaunchErrorAlreadyRunning,
        GameLaunchError.LaunchInProgress => AppStrings.LaunchErrorLaunchInProgress,
        GameLaunchError.ElevationRequired => AppStrings.LaunchErrorElevationRequired,
        GameLaunchError.AccessDenied => AppStrings.LaunchErrorAccessDenied,
        GameLaunchError.BlockedByPolicy => AppStrings.LaunchErrorBlockedByPolicy,
        GameLaunchError.BadExecutableFormat => AppStrings.LaunchErrorBadExecutableFormat,
        GameLaunchError.StartFailed => AppStrings.LaunchErrorStartFailed,
        GameLaunchError.Cancelled => AppStrings.LaunchErrorCancelled,
        GameLaunchError.SteamLaunchNotSupported => AppStrings.LaunchErrorSteamNotSupported,
        GameLaunchError.SteamLaunchNeedsSteamInstallation => AppStrings.LaunchThroughSteamNeedsSteamInstallation,
        GameLaunchError.SteamNotFound => AppStrings.LaunchErrorSteamNotFound,
        GameLaunchError.InvalidSteamArguments => AppStrings.Format(
            AppStrings.LaunchErrorInvalidSteamArguments, SteamLaunchArgumentRules.MaxArguments, SteamLaunchArgumentRules.MaxArgumentLength),
        GameLaunchError.SteamBusy => AppStrings.LaunchErrorSteamBusy,
        GameLaunchError.SteamClientNotAllowed => AppStrings.LaunchErrorSteamClientNotAllowed,
        GameLaunchError.SteamClientNotVerified => AppStrings.LaunchErrorSteamClientNotVerified,
        GameLaunchError.LaunchMethodNotSupported => AppStrings.LaunchErrorMethodNotSupported,
        GameLaunchError.EmulatorNotConfigured => AppStrings.LaunchErrorEmulatorNotConfigured,
        GameLaunchError.EmulatorNotFound => AppStrings.LaunchErrorEmulatorNotFound,
        GameLaunchError.EmulatorNotAllowed => AppStrings.LaunchErrorEmulatorNotAllowed,
        GameLaunchError.Pcsx2Busy => AppStrings.LaunchErrorPcsx2Busy,
        GameLaunchError.EmulatorAlreadyRunning => AppStrings.LaunchErrorEmulatorAlreadyRunning,
        GameLaunchError.DiscImageNotConfigured => AppStrings.LaunchErrorDiscImageNotConfigured,
        GameLaunchError.InvalidDiscImagePath => AppStrings.LaunchErrorInvalidDiscImagePath,
        GameLaunchError.UnsupportedDiscImageType => AppStrings.LaunchErrorUnsupportedDiscImageType,
        GameLaunchError.DiscImageNotFound => AppStrings.LaunchErrorDiscImageNotFound,
        GameLaunchError.DiscImageNotAllowed => AppStrings.LaunchErrorDiscImageNotAllowed,
        GameLaunchError.DiscImageInUse => AppStrings.LaunchErrorDiscImageInUse,
        GameLaunchError.EmulatorLaunchInProgress => AppStrings.LaunchErrorEmulatorLaunchInProgress,
        _ => throw new ArgumentOutOfRangeException(nameof(error), error, "No message exists for this launch error.")
    };

    /// <summary>Called by the owning game whenever its registered installation changes.</summary>
    /// <param name="discImagePath">The registered disc image of a PS2 game, or null.</param>
    public void UpdateInstallation(GameInstallationState installation, bool hasExecutable, string? discImagePath = null)
    {
        _installation = installation;
        _hasExecutable = hasExecutable;
        _discImagePath = discImagePath;
        OnPropertyChanged(nameof(DiscImageFileName));
        OnLaunchAvailabilityChanged();
        OnPropertyChanged(nameof(IsSteamInstallation));
        OnPropertyChanged(nameof(CanEditLaunchMethod));
        OnPropertyChanged(nameof(LaunchThroughSteamHelp));
    }

    /// <summary>Reads the stored launch options once, off the UI thread, when the overview first opens.</summary>
    public void EnsureProfileLoaded()
    {
        if (_service is null || !IsSupported || _profileLoadStarted || _disposed)
        {
            return;
        }

        _profileLoadStarted = true;
        _ = LoadOptionsAsync(_service);
    }

    public void ShowOptionsPickerError(string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        SetOptionsMessage(StatusTone.Danger, AppStrings.LaunchOptionsPickerFailedTitle, message);
    }

    /// <summary>Stops observing the service. Running games are not affected.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_service is not null)
        {
            _service.StatusChanged -= OnStatusChanged;
        }
    }

    private string? GetUnavailableReason()
    {
        if (_service is null)
        {
            return AppStrings.LaunchUnavailable;
        }

        if (LaunchBlockedReason?.Invoke() is { } blocked)
        {
            return blocked;
        }

        if (!IsSupported)
        {
            return AppStrings.LaunchUnavailableNotSupported;
        }

        if (IsPcsx2)
        {
            return GetPcsx2UnavailableReason();
        }

        switch (_installation)
        {
            case GameInstallationState.NotDetected:
                return AppStrings.LaunchUnavailableNoInstallation;
            case GameInstallationState.ManualPathUnavailable:
                return AppStrings.LaunchUnavailableFolderUnavailable;
        }

        if (!_hasExecutable)
        {
            return AppStrings.LaunchUnavailableNoExecutable;
        }

        if (_savedProfile.Method == LaunchMethod.Steam && !IsSteamInstallation)
        {
            return AppStrings.LaunchThroughSteamNeedsSteamInstallation;
        }

        if (IsStarting)
        {
            return AppStrings.LaunchUnavailableStarting;
        }

        if (_status.State == GameRunState.Running && !_savedProfile.AllowMultipleInstances)
        {
            return AppStrings.LaunchUnavailableRunning;
        }

        return null;
    }

    /// <summary>
    /// ADR 0014: a PS2 game needs its disc image and a saved PCSX2 program; one PCSX2 at a time, so a
    /// running game is never started again (several instances are not offered).
    /// </summary>
    private string? GetPcsx2UnavailableReason()
    {
        switch (_installation)
        {
            case GameInstallationState.NotDetected:
                return AppStrings.LaunchUnavailableNoDiscImage;
            case GameInstallationState.ManualPathUnavailable when _discImagePath is not null:
                return AppStrings.LaunchUnavailableDiscImageUnavailable;
        }

        if (_discImagePath is null)
        {
            return AppStrings.LaunchUnavailableChooseDiscImage;
        }

        if (!_isProfileLoaded)
        {
            return AppStrings.LaunchUnavailableReadingOptions;
        }

        if (_savedProfile.EmulatorExecutablePath is null)
        {
            return AppStrings.LaunchUnavailableChoosePcsx2;
        }

        if (IsStarting)
        {
            return AppStrings.LaunchUnavailableStarting;
        }

        return _status.State == GameRunState.Running ? AppStrings.LaunchUnavailableRunningPcsx2 : null;
    }

    private async Task LaunchAsync()
    {
        if (_service is null || _disposed || !CanLaunch)
        {
            return;
        }

        // Disables the button before the first await so a double click cannot start a second launch.
        _launchPending = true;
        SetLaunchError(GameLaunchError.None);
        OnLaunchAvailabilityChanged();
        GameLaunchError error;
        try
        {
            if (LaunchPrecheck is { } precheck && await precheck() is not null)
            {
                // Withheld: the check's owner shows why, and Launch is disabled with that reason.
                _logger.LogInformation("Launching {GameId} was withheld by a check made immediately before the start", _gameId);
                return;
            }

            // The check awaited: what blocks Launch is read again before the game is started.
            if (_disposed || LaunchBlockedReason?.Invoke() is not null)
            {
                return;
            }

            error = (await _service.LaunchAsync(_gameId)).Error;
        }
        catch (ObjectDisposedException)
        {
            return;
        }
#pragma warning disable CA1031 // An unexpected launch error becomes a visible failure instead of crashing the launcher.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.LogError("Launching {GameId} failed unexpectedly with {ExceptionType}", _gameId, exception.GetType().FullName);
            error = GameLaunchError.StartFailed;
        }
        finally
        {
            _launchPending = false;
            if (!_disposed)
            {
                RefreshStatus();
            }
        }

        if (!_disposed && error != GameLaunchError.Cancelled)
        {
            SetLaunchError(error);
        }
    }

    private async Task LoadOptionsAsync(IGameLaunchService service)
    {
        SetProfileBusy(true);
        LaunchProfileLookup lookup;
        try
        {
            lookup = await Task.Run(() => service.GetProfile(_gameId));
        }
#pragma warning disable CA1031 // Unreadable launch options are reported in the options panel.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.LogError("Reading the launch options for {GameId} failed unexpectedly with {ExceptionType}", _gameId, exception.GetType().FullName);
            lookup = new LaunchProfileLookup(GameLaunchProfile.CreateDefault(_gameId), GameLaunchError.ProfileUnavailable, IsStored: false);
        }

        if (_disposed)
        {
            return;
        }

        _isProfileLoaded = true;
        ApplyProfile(lookup.Profile, lookup.IsStored);
        if (lookup.Error == GameLaunchError.InvalidProfile)
        {
            SetOptionsMessage(StatusTone.Warning, AppStrings.LaunchOptionsDamagedTitle, GetErrorMessage(lookup.Error));
        }
        else if (lookup.Error != GameLaunchError.None)
        {
            SetOptionsMessage(StatusTone.Danger, AppStrings.LaunchOptionsUnavailableTitle, GetErrorMessage(lookup.Error));
        }

        SetProfileBusy(false);
    }

    private async Task SaveOptionsAsync()
    {
        if (_service is not { } service || _disposed || !CanSaveOptions)
        {
            return;
        }

        var profile = BuildProfile();
        SetProfileBusy(true);
        SetOptionsMessage(StatusTone.Neutral, null, null);
        GameLaunchError error;
        try
        {
            error = await Task.Run(() => service.SaveProfile(profile));
        }
#pragma warning disable CA1031 // A failed save is reported in the options panel.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.LogError("Saving the launch options for {GameId} failed unexpectedly with {ExceptionType}", _gameId, exception.GetType().FullName);
            error = GameLaunchError.ProfileUnavailable;
        }

        if (_disposed)
        {
            return;
        }

        if (error == GameLaunchError.None)
        {
            _savedProfile = profile;
            _isStored = true;
            SetOptionsMessage(StatusTone.Success, AppStrings.LaunchOptionsSavedTitle, AppStrings.LaunchOptionsSavedMessage);
        }
        else
        {
            SetOptionsMessage(StatusTone.Danger, AppStrings.LaunchOptionsNotSavedTitle, GetErrorMessage(error));
        }

        SetProfileBusy(false);
        OnLaunchAvailabilityChanged();
    }

    private async Task ResetOptionsAsync()
    {
        if (_service is not { } service || _disposed || !CanResetOptions)
        {
            return;
        }

        SetProfileBusy(true);
        SetOptionsMessage(StatusTone.Neutral, null, null);
        GameLaunchError error;
        try
        {
            error = await Task.Run(() => service.ResetProfile(_gameId));
        }
#pragma warning disable CA1031 // A failed reset is reported in the options panel.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.LogError("Resetting the launch options for {GameId} failed unexpectedly with {ExceptionType}", _gameId, exception.GetType().FullName);
            error = GameLaunchError.ProfileUnavailable;
        }

        if (_disposed)
        {
            return;
        }

        if (error == GameLaunchError.None)
        {
            ApplyProfile(GameLaunchProfile.CreateDefault(_gameId), isStored: false);
            SetOptionsMessage(StatusTone.Success, AppStrings.LaunchOptionsResetTitle, AppStrings.LaunchOptionsResetMessage);
        }
        else
        {
            SetOptionsMessage(StatusTone.Danger, AppStrings.LaunchOptionsNotResetTitle, GetErrorMessage(error));
        }

        SetProfileBusy(false);
        OnLaunchAvailabilityChanged();
    }

    private GameLaunchProfile BuildProfile() => IsPcsx2
        ? new GameLaunchProfile(
            _gameId,
            method: LaunchMethod.Pcsx2,
            emulatorExecutablePath: _emulatorExecutablePath,
            startFullscreen: _startFullscreen,
            exitWithGame: _exitWithGame)
        : new GameLaunchProfile(
            _gameId,
            ParseArguments(_argumentsText),
            string.IsNullOrWhiteSpace(_workingDirectoryText) ? null : _workingDirectoryText,
            _allowMultipleInstances,
            _launchThroughSteam ? LaunchMethod.Steam : LaunchMethod.Direct);

    private void ApplyProfile(GameLaunchProfile profile, bool isStored)
    {
        _savedProfile = profile;
        _isStored = isStored;
        _argumentsText = FormatArguments(profile.Arguments);
        _workingDirectoryText = profile.WorkingDirectory ?? string.Empty;
        _allowMultipleInstances = profile.AllowMultipleInstances;
        _launchThroughSteam = profile.Method == LaunchMethod.Steam;
        _emulatorExecutablePath = profile.EmulatorExecutablePath;
        _startFullscreen = profile.StartFullscreen;
        _exitWithGame = profile.ExitWithGame;
        OnPropertyChanged(nameof(EmulatorExecutablePath));
        OnPropertyChanged(nameof(HasEmulator));
        OnPropertyChanged(nameof(EmulatorFileName));
        OnPropertyChanged(nameof(StartFullscreen));
        OnPropertyChanged(nameof(ExitWithGame));
        OnPropertyChanged(nameof(ArgumentsText));
        OnPropertyChanged(nameof(WorkingDirectoryText));
        OnPropertyChanged(nameof(AllowMultipleInstances));
        OnPropertyChanged(nameof(LaunchThroughSteam));
        OnPropertyChanged(nameof(ArgumentsHelp));
        OnPropertyChanged(nameof(WorkingDirectoryHelp));
        OnOptionsChanged();
        OnLaunchAvailabilityChanged();
    }

    private void OnStatusChanged(object? sender, GameRunStatusChangedEventArgs args)
    {
        if (!string.Equals(args.GameId, _gameId, StringComparison.Ordinal))
        {
            return;
        }

        // Each refresh reads the current status, so a late or repeated post cannot show a stale state.
        if (Dispatcher.UIThread.CheckAccess())
        {
            RefreshStatus();
        }
        else
        {
            Dispatcher.UIThread.Post(RefreshStatus);
        }
    }

    private void RefreshStatus()
    {
        if (_service is null || _disposed)
        {
            return;
        }

        _status = _service.GetStatus(_gameId);
        OnPropertyChanged(nameof(RunState));
        OnPropertyChanged(nameof(RunStatusText));
        OnPropertyChanged(nameof(RunStatusTone));
        OnPropertyChanged(nameof(ShowQuickExitHint));
        OnPropertyChanged(nameof(ShowSteamWaitingHint));
        OnPropertyChanged(nameof(ShowHandedOffHint));
        OnLaunchAvailabilityChanged();
    }

    private void SetLaunchError(GameLaunchError error)
    {
        if (_launchError == error)
        {
            return;
        }

        _launchError = error;
        OnPropertyChanged(nameof(HasLaunchError));
        OnPropertyChanged(nameof(LaunchErrorMessage));
    }

    private void SetProfileBusy(bool busy)
    {
        _isProfileBusy = busy;
        OnPropertyChanged(nameof(IsProfileBusy));
        OnOptionsChanged();
    }

    private void SetOptionsMessage(StatusTone tone, string? title, string? message)
    {
        _optionsMessageTone = tone;
        _optionsMessageTitle = title;
        _optionsMessage = message;
        OnPropertyChanged(nameof(OptionsMessageTone));
        OnPropertyChanged(nameof(OptionsMessageTitle));
        OnPropertyChanged(nameof(OptionsMessage));
        OnPropertyChanged(nameof(HasOptionsMessage));
    }

    private void OnOptionsChanged()
    {
        OnPropertyChanged(nameof(CanEditOptions));
        OnPropertyChanged(nameof(CanEditLaunchMethod));
        OnPropertyChanged(nameof(CanEditWorkingDirectory));
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(CanSaveOptions));
        OnPropertyChanged(nameof(CanResetOptions));
    }

    private void OnLaunchAvailabilityChanged()
    {
        OnPropertyChanged(nameof(IsStarting));
        OnPropertyChanged(nameof(LaunchButtonText));
        OnPropertyChanged(nameof(CanLaunch));
        OnPropertyChanged(nameof(LaunchUnavailableReason));
        OnPropertyChanged(nameof(LaunchToolTip));
        OnPropertyChanged(nameof(RunStatusText));
        OnPropertyChanged(nameof(ShowSteamWaitingHint));
    }
}
