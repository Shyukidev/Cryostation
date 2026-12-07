using System.ComponentModel;
using System.Globalization;
using System.Windows.Input;
using Launcher.App.Artwork;
using Launcher.App.Library;
using Launcher.App.Resources;
using Launcher.Core;
using Launcher.Core.Launching;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.ViewModels;

/// <summary>
/// Presentation state of one library game. Steam manifests can identify installations, while
/// manually selected directories remain explicitly unverified.
/// </summary>
public sealed class GameViewModel : ObservableObject
{
    private readonly IGameLibrarySource _librarySource;
    private readonly ILogger _logger;
    private GameInstallationState _installation;
    private string? _installationPath;
    private string? _installationExecutablePath;
    private bool _executableDetected;
    private string? _discImagePath;
    private string? _pathErrorMessage;
    private bool _isCheckingDiscImage;

    /// <param name="launcher">The launch service, or null when this run cannot launch games.</param>
    /// <param name="mods">The installed mods and update status of this game, or null when none are tracked.</param>
    public GameViewModel(
        LibraryGame game,
        Action<GameViewModel> open,
        IGameLibrarySource librarySource,
        IGameLaunchService? launcher = null,
        ILogger? logger = null,
        GameModsViewModel? mods = null)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(librarySource);
        Game = game;
        _librarySource = librarySource;
        _logger = logger ?? NullLogger.Instance;
        _installation = game.Installation;
        _installationPath = game.InstallationPath;
        _installationExecutablePath = game.ExecutablePath;
        _executableDetected = game.ExecutableDetected;
        _discImagePath = game.DiscImagePath;
        OpenCommand = new RelayCommand(() => open(this));
        RemoveManualPathCommand = new RelayCommand(RemoveManualPath);
        Launch = new GameLaunchViewModel(game.Id, launcher, logger);
        Launch.UpdateInstallation(_installation, HasExecutablePath, _discImagePath);
        Launch.PropertyChanged += OnLaunchPropertyChanged;
        Mods = mods ?? GameModsViewModel.None(game.Id, game.Title);
        Mods.SummaryChanged += OnModsSummaryChanged;
    }

    public LibraryGame Game { get; }
    public string Id => Game.Id;
    public string Title => Game.Title;
    public string Developer => Game.Developer;
    public string ReleaseYear => Game.ReleaseYear.ToString(CultureInfo.InvariantCulture);
    public string Subtitle => $"{Game.Developer}  ·  {ReleaseYear}";
    public ArtworkDescriptor Artwork => Game.Artwork;
    public ICommand OpenCommand { get; }
    public ICommand RemoveManualPathCommand { get; }

    public bool IsInstallationDetected => _installation == GameInstallationState.SteamDetected;
    public bool CanRemoveManualPath => _installation is GameInstallationState.ManualPathRegistered
        or GameInstallationState.ManualPathUnavailable;
    public bool HasPathError => _pathErrorMessage is not null;
    public string PathErrorMessage => _pathErrorMessage ?? string.Empty;
    public bool CanSelectExecutable => Game.AllowsExecutableSelection;
    public bool HasExecutablePath => _installationExecutablePath is not null;
    public string InstallExecutablePath => _installationExecutablePath ?? string.Empty;
    internal string? InstallationRootPath => _installationPath;
    public bool CanInstallMods => _installationPath is not null
        && _installation is GameInstallationState.SteamDetected or GameInstallationState.ManualPathRegistered;

    /// <summary>True for a PS2 game: registered by choosing its disc image, not a folder (ADR 0014, O4).</summary>
    public bool UsesDiscImage => Game.UsesDiscImage;

    /// <summary>The folder picker ("Locate Game") is offered for games registered by folder only.</summary>
    public bool CanLocateFolder => !UsesDiscImage;

    public bool HasDiscImage => _discImagePath is not null;

    /// <summary>The chosen image's file name only; the full path is never shown in a status text.</summary>
    public string DiscImageFileName => _discImagePath is null ? AppStrings.DiscImageNotChosen : Path.GetFileName(_discImagePath);

    /// <summary>An old folder-only registration of a PS2 game: it cannot start until an image is chosen.</summary>
    public bool ShowDiscImageFolderOnlyNote => UsesDiscImage && !HasDiscImage
        && _installation is GameInstallationState.ManualPathRegistered or GameInstallationState.ManualPathUnavailable;

    /// <summary>True when the executable shown was found by the launcher rather than selected by the user.</summary>
    public bool IsExecutableDetected => _installationExecutablePath is not null && _executableDetected;

    public string InstallationShortStatus => _installation switch
    {
        GameInstallationState.ManualPathUnavailable when HasDiscImage => AppStrings.InstallationDiscImageUnavailableShort,
        GameInstallationState.NotDetected => AppStrings.InstallationNotDetectedShort,
        GameInstallationState.SteamDetected => AppStrings.InstallationSteamDetectedShort,
        GameInstallationState.ManualPathRegistered => AppStrings.InstallationManualPathShort,
        GameInstallationState.ManualPathUnavailable => AppStrings.InstallationManualPathUnavailableShort,
        _ => throw new InvalidOperationException($"Unsupported installation state {_installation}.")
    };

    public string InstallationStatus => _installation switch
    {
        GameInstallationState.ManualPathUnavailable when HasDiscImage => AppStrings.InstallationDiscImageUnavailable,
        GameInstallationState.NotDetected => AppStrings.InstallationNotDetected,
        GameInstallationState.SteamDetected => AppStrings.InstallationSteamDetected,
        GameInstallationState.ManualPathRegistered => AppStrings.InstallationManualPath,
        GameInstallationState.ManualPathUnavailable => AppStrings.InstallationManualPathUnavailable,
        _ => throw new InvalidOperationException($"Unsupported installation state {_installation}.")
    };

    public string InstallationExplanation => _installation switch
    {
        GameInstallationState.NotDetected when UsesDiscImage => AppStrings.InstallationDiscImageNotDetectedExplanation,
        GameInstallationState.ManualPathRegistered when HasDiscImage => AppStrings.InstallationDiscImageExplanation,
        GameInstallationState.ManualPathUnavailable when HasDiscImage => AppStrings.InstallationDiscImageUnavailableExplanation,
        GameInstallationState.NotDetected => AppStrings.InstallationNotDetectedExplanation,
        GameInstallationState.SteamDetected => AppStrings.InstallationSteamDetectedExplanation,
        GameInstallationState.ManualPathRegistered => AppStrings.InstallationManualPathExplanation,
        GameInstallationState.ManualPathUnavailable => AppStrings.InstallationManualPathUnavailableExplanation,
        _ => throw new InvalidOperationException($"Unsupported installation state {_installation}.")
    };

    public StatusTone InstallationTone => _installation switch
    {
        GameInstallationState.NotDetected => StatusTone.Neutral,
        GameInstallationState.SteamDetected => StatusTone.Success,
        GameInstallationState.ManualPathRegistered => StatusTone.Info,
        GameInstallationState.ManualPathUnavailable => StatusTone.Warning,
        _ => throw new InvalidOperationException($"Unsupported installation state {_installation}.")
    };

    public string InstallLocation => _installationPath ?? AppStrings.LocationUnknown;

    /// <summary>Installed mods, available updates and the update check for this game.</summary>
    public GameModsViewModel Mods { get; }

    /// <summary>Mods recorded as installed for this game by the configured ownership source.</summary>
    public int InstalledModCount => Mods.InstalledCount;
    public bool HasInstalledMods => Mods.HasInstalledMods;
    public string InstalledModsText => InstalledModCount == 0 && Mods.AreRecordsUnavailable
        ? AppStrings.ModCountUnknown
        : AppStrings.Count(InstalledModCount, AppStrings.ModCountZero, AppStrings.ModCountOne, AppStrings.ModCountMany);
    public string InstalledModsEmptyDescription => AppStrings.Format(AppStrings.InstalledModsEmptyDescription, Title);

    /// <summary>Updates for installed mods; unknown rather than zero while they cannot be compared with a catalog.</summary>
    public int UpdateCount => Mods.UpdateCount;
    public bool HasUpdates => Mods.HasUpdates;
    public string UpdatesText => Mods.UpdatesText;

    /// <summary>Launch state and options; the overview binds to it directly.</summary>
    public GameLaunchViewModel Launch { get; }
    public bool CanLaunch => Launch.CanLaunch;
    public string LaunchUnavailableReason => Launch.LaunchUnavailableReason;

    public string ArtworkCredit => Artwork.Licensed.Count > 0
        ? string.Join(", ", Artwork.Licensed.Select(artwork => artwork.License.Owner).Distinct())
        : AppStrings.ArtworkPlaceholderCredit;

    /// <summary>
    /// Says why the game's registration may not be changed right now, or null. Set by the shell:
    /// while "Remove all mods" or a repair runs, the folder a run works on is not re-registered.
    /// </summary>
    internal Func<string?>? RegistrationBlockedReason { get; set; }

    /// <summary>
    /// True while a chosen disc image is checked off the UI thread (q69 Low 2). The registration
    /// buttons are disabled meanwhile and explain why.
    /// </summary>
    public bool IsCheckingDiscImage => _isCheckingDiscImage;

    /// <summary>False while "Remove all mods" or a repair runs, or while a chosen disc image is checked.</summary>
    public bool CanChangeRegistration => RegistrationChangeBlockedReason is null;

    public string LocateGameHelp => RegistrationChangeBlockedReason ?? AppStrings.LocateGameUnavailable;
    public string RemoveGamePathHelp => RegistrationChangeBlockedReason ?? AppStrings.RemoveGamePathName;
    public string SelectExecutableHelp => RegistrationChangeBlockedReason ?? AppStrings.SelectGameExecutableHelp;
    public string ChooseDiscImageHelp => RegistrationChangeBlockedReason ?? AppStrings.ChooseDiscImageHelp;

    private string? RegistrationChangeBlockedReason =>
        RegistrationBlockedReason?.Invoke() ?? (_isCheckingDiscImage ? AppStrings.DiscImageChecking : null);

    /// <summary>The gate opened or closed: the registration buttons and their explanations change.</summary>
    internal void RefreshRegistrationAvailability()
    {
        OnPropertyChanged(nameof(CanChangeRegistration));
        OnPropertyChanged(nameof(LocateGameHelp));
        OnPropertyChanged(nameof(RemoveGamePathHelp));
        OnPropertyChanged(nameof(SelectExecutableHelp));
        OnPropertyChanged(nameof(ChooseDiscImageHelp));
    }

    /// <summary>True, with the reason shown, when a change of the registration must wait.</summary>
    private bool RefuseRegistrationChange()
    {
        if (_isCheckingDiscImage)
        {
            // The buttons are disabled while an image is checked; its result decides.
            return true;
        }

        if (RegistrationBlockedReason?.Invoke() is not { } reason)
        {
            return false;
        }

        SetPathError(reason);
        return true;
    }

    public void RegisterManualDirectory(string directoryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        if (RefuseRegistrationChange())
        {
            return;
        }

        var result = _librarySource.RegisterManualDirectory(Id, directoryPath);
        if (!result.Succeeded)
        {
            SetPathError(GetPathErrorMessage(result.Error));
            return;
        }

        SetInstallation(result.Installation);
        SetPathError(null);
    }

    public void RegisterManualExecutable(string executablePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        if (RefuseRegistrationChange())
        {
            return;
        }

        var result = _librarySource.RegisterManualExecutable(Id, executablePath);
        if (!result.Succeeded)
        {
            SetPathError(GetPathErrorMessage(result.Error));
            return;
        }

        SetInstallation(result.Installation);
        SetPathError(null);
    }

    /// <summary>
    /// Registers a PS2 game by the disc image the user chose (ADR 0014): the library source validates
    /// it and the image's folder becomes the game's root. Also used by "Change…" in the launch options.
    /// The check opens the image by handle and may wait on a slow or unresponsive volume, so it runs
    /// off the UI thread; meanwhile <see cref="IsCheckingDiscImage"/> is true and the registration
    /// buttons are disabled with an explanation. Call it on the UI thread: the result is applied there.
    /// </summary>
    public async Task RegisterManualDiscImageAsync(string discImagePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(discImagePath);
        if (RefuseRegistrationChange())
        {
            return;
        }

        SetCheckingDiscImage(true);
        GamePathOperationResult result;
        try
        {
            result = await Task.Run(() => _librarySource.RegisterManualDiscImage(Id, discImagePath));
        }
#pragma warning disable CA1031 // An unexpected failure is reported as a path error without details.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.LogError("Checking the disc image for {GameId} failed unexpectedly with {ExceptionType}", Id, exception.GetType().FullName);
            result = GamePathOperationResult.Failure(GamePathOperationError.PersistenceUnavailable);
        }
        finally
        {
            SetCheckingDiscImage(false);
        }

        if (!result.Succeeded)
        {
            SetPathError(GetPathErrorMessage(result.Error));
            return;
        }

        SetInstallation(result.Installation);
        SetPathError(null);
    }

    public void RemoveManualRegistration()
    {
        if (RefuseRegistrationChange())
        {
            return;
        }

        var result = _librarySource.RemoveManualRegistration(Id);
        if (!result.Succeeded)
        {
            SetPathError(GetPathErrorMessage(result.Error));
            return;
        }

        SetInstallation(result.Installation);
        SetPathError(null);
    }

    public void ShowPathPickerError(string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        SetPathError(message);
    }

    public event EventHandler? InstallationChanged;

    /// <summary>Raised when the installed or update counts of this game may have changed.</summary>
    public event EventHandler? ModsChanged;

    private void OnModsSummaryChanged(object? sender, EventArgs args)
    {
        OnPropertyChanged(nameof(InstalledModCount));
        OnPropertyChanged(nameof(HasInstalledMods));
        OnPropertyChanged(nameof(InstalledModsText));
        OnPropertyChanged(nameof(UpdateCount));
        OnPropertyChanged(nameof(HasUpdates));
        OnPropertyChanged(nameof(UpdatesText));
        ModsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RemoveManualPath() => RemoveManualRegistration();

    private void SetInstallation(GameInstallation? installation)
    {
        _installation = installation?.Origin switch
        {
            GameInstallationOrigin.Steam => GameInstallationState.SteamDetected,
            GameInstallationOrigin.Manual when installation is { IsAvailable: true } => GameInstallationState.ManualPathRegistered,
            GameInstallationOrigin.Manual => GameInstallationState.ManualPathUnavailable,
            null => GameInstallationState.NotDetected,
            _ => throw new InvalidOperationException($"Unsupported installation origin {installation?.Origin}.")
        };
        _installationPath = installation?.RootPath;
        _installationExecutablePath = installation?.ExecutablePath;
        _executableDetected = installation?.ExecutableSource == GameExecutableSource.Detected;
        _discImagePath = installation?.DiscImagePath;
        OnInstallationChanged();
    }

    private void OnInstallationChanged()
    {
        OnPropertyChanged(nameof(IsInstallationDetected));
        OnPropertyChanged(nameof(CanRemoveManualPath));
        OnPropertyChanged(nameof(InstallationShortStatus));
        OnPropertyChanged(nameof(InstallationStatus));
        OnPropertyChanged(nameof(InstallationExplanation));
        OnPropertyChanged(nameof(InstallationTone));
        OnPropertyChanged(nameof(InstallLocation));
        OnPropertyChanged(nameof(InstallationRootPath));
        OnPropertyChanged(nameof(CanInstallMods));
        OnPropertyChanged(nameof(HasExecutablePath));
        OnPropertyChanged(nameof(InstallExecutablePath));
        OnPropertyChanged(nameof(IsExecutableDetected));
        OnPropertyChanged(nameof(HasDiscImage));
        OnPropertyChanged(nameof(DiscImageFileName));
        OnPropertyChanged(nameof(ShowDiscImageFolderOnlyNote));
        Mods.RefreshInstallationAvailability();
        Launch.UpdateInstallation(_installation, HasExecutablePath, _discImagePath);
        InstallationChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnLaunchPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(GameLaunchViewModel.CanLaunch) or nameof(GameLaunchViewModel.LaunchUnavailableReason))
        {
            OnPropertyChanged(args.PropertyName);
        }
    }

    private void SetCheckingDiscImage(bool value)
    {
        if (_isCheckingDiscImage == value)
        {
            return;
        }

        _isCheckingDiscImage = value;
        OnPropertyChanged(nameof(IsCheckingDiscImage));
        RefreshRegistrationAvailability();
    }

    private void SetPathError(string? message)
    {
        if (string.Equals(_pathErrorMessage, message, StringComparison.Ordinal))
        {
            return;
        }

        _pathErrorMessage = message;
        OnPropertyChanged(nameof(HasPathError));
        OnPropertyChanged(nameof(PathErrorMessage));
    }

    private static string GetPathErrorMessage(GamePathOperationError error) =>
        error switch
        {
            GamePathOperationError.UnknownGame => AppStrings.GamePathErrorUnknownGame,
            GamePathOperationError.EmptyPath or GamePathOperationError.InvalidPath => AppStrings.GamePathErrorInvalid,
            GamePathOperationError.DirectoryNotFound => AppStrings.GamePathErrorMissing,
            GamePathOperationError.InvalidExecutable => AppStrings.GamePathErrorInvalidExecutable,
            GamePathOperationError.ExecutableNotFound => AppStrings.GamePathErrorExecutableMissing,
            GamePathOperationError.ExecutableNotSupported => AppStrings.GamePathErrorExecutableNotSupported,
            GamePathOperationError.PersistenceUnavailable => AppStrings.GamePathErrorPersistence,
            GamePathOperationError.NoManualRegistration => AppStrings.GamePathErrorNoRegistration,
            GamePathOperationError.DiscImageNotSupported => AppStrings.GamePathErrorDiscImageNotSupported,
            GamePathOperationError.InvalidDiscImage => AppStrings.GamePathErrorInvalidDiscImage,
            GamePathOperationError.DiscImageNotFound => AppStrings.GamePathErrorDiscImageMissing,
            GamePathOperationError.DiscImageNotOnFixedDrive => AppStrings.GamePathErrorDiscImageNotOnFixedDrive,
            GamePathOperationError.DiscImageInDriveRoot => AppStrings.GamePathErrorDiscImageInDriveRoot,
            _ => throw new InvalidOperationException($"Unsupported path operation error {error}.")
        };
}
