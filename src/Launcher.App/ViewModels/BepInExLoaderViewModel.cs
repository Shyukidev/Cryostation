using System.Windows.Input;
using Launcher.App.Resources;
using Launcher.Core.Installations;
using Microsoft.Extensions.Logging;

namespace Launcher.App.ViewModels;

public sealed class BepInExLoaderViewModel : ObservableObject
{
    private readonly GameViewModel _game;
    private readonly IBepInExLoaderService? _service;
    private readonly ILogger _logger;
    private readonly GameChangeGate? _gate;
    private readonly IInstallationVerificationService? _verification;
    private BepInExLoaderStatus _status = new(BepInExLoaderState.Unavailable);
    private bool _isVerifying;
    private VerificationReportViewModel? _verificationReport;
    private bool _isBusy;
    private bool _isConfirmingInstall;
    private bool _isConfirmingUninstall;
    private bool _isInstalling;
    private bool _isUninstalling;
    private string? _resultMessage;

    /// <param name="gate">Says whether "Remove all mods" or a repair is running; the loader actions are disabled then.</param>
    /// <param name="verification">Compares the managed loader's files with the records, or null when unavailable.</param>
    public BepInExLoaderViewModel(
        GameViewModel game,
        IBepInExLoaderService? service,
        ILogger logger,
        GameChangeGate? gate = null,
        IInstallationVerificationService? verification = null)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(logger);
        _game = game;
        _service = service;
        _logger = logger;
        _gate = gate;
        _verification = verification;
        VerifyFilesCommand = new RelayCommand(() => _ = VerifyFilesAsync());
        RequestInstallCommand = new RelayCommand(RequestInstall);
        ConfirmInstallCommand = new RelayCommand(() => _ = InstallAsync());
        CancelInstallCommand = new RelayCommand(() => SetInstallConfirmation(false));
        RequestUninstallCommand = new RelayCommand(RequestUninstall);
        ConfirmUninstallCommand = new RelayCommand(() => _ = UninstallAsync());
        CancelUninstallCommand = new RelayCommand(() => SetUninstallConfirmation(false));

        // While "Remove all mods" or a repair runs, nothing else asks the loader service about
        // this game: the status read takes the game's lock and can make a step of the run "busy".
        // The state is read when the gate opens (OnGameChangeGateChanged).
        if (IsVisible && !IsBlockedByRemoveAll)
        {
            _ = RefreshAsync();
        }
    }

    public ICommand RequestInstallCommand { get; }
    public ICommand ConfirmInstallCommand { get; }
    public ICommand CancelInstallCommand { get; }
    public ICommand RequestUninstallCommand { get; }
    public ICommand ConfirmUninstallCommand { get; }
    public ICommand CancelUninstallCommand { get; }

    /// <summary>Compares the Cryostation-managed loader's files with the ownership records. Changes nothing.</summary>
    public ICommand VerifyFilesCommand { get; }

    /// <summary>Only a loader that Cryostation installed has records to compare with.</summary>
    public bool ShowVerifyFiles => IsVisible && IsManagedState;

    public bool CanVerifyFiles => ShowVerifyFiles
        && _verification?.SupportsGame(_game.Id) == true
        && _game.CanInstallMods
        && !_isBusy
        && !_isVerifying
        && !IsBlockedByRemoveAll;

    /// <summary>What the action does, or why it is unavailable. Used as tooltip and automation help text.</summary>
    public string VerifyFilesHelp => _verification?.SupportsGame(_game.Id) != true
        ? AppStrings.VerifyUnavailable
        : !_game.CanInstallMods
            ? AppStrings.LoaderGameUnavailable
            : IsBlockedByRemoveAll
                ? _gate!.BlockedReasonFor(_game.Id)
                : _isBusy || _isVerifying
                    ? AppStrings.VerifyBusyHelp
                    : AppStrings.LoaderVerifyFilesHelp;

    public bool IsVerifyingFiles => _isVerifying;
    public VerificationReportViewModel? VerificationReport => _verificationReport;
    public bool HasVerificationReport => _verificationReport is not null;

    public bool IsVisible => _service?.SupportsGame(_game.Id) == true;
    public bool IsBusy => _isBusy;
    public bool IsInstalling => _isInstalling;
    public bool IsUninstalling => _isUninstalling;
    public bool IsChecking => _isBusy && !_isInstalling && !_isUninstalling;
    public bool CanRequestInstall => IsVisible
        && _game.CanInstallMods
        && !_isBusy
        && !IsBlockedByRemoveAll
        && _status.State == BepInExLoaderState.NotInstalled;
    public bool CanRequestUninstall => IsVisible
        && _game.CanInstallMods
        && !_isBusy
        && !IsBlockedByRemoveAll
        && (_status.State == BepInExLoaderState.InstalledByCryostation
            || _status.State == BepInExLoaderState.InstalledByCryostationIncompatible);
    public bool ShowInstallConfirmation => _isConfirmingInstall && !_isBusy;
    public bool ShowUninstallConfirmation => _isConfirmingUninstall && !_isBusy;
    public bool HasResultMessage => !string.IsNullOrWhiteSpace(_resultMessage);
    public string ResultMessage => _resultMessage ?? string.Empty;

    public string StatusText => _isBusy
        ? _isInstalling ? AppStrings.LoaderStatusInstalling
            : _isUninstalling ? AppStrings.LoaderStatusRemoving
            : AppStrings.LoaderStatusChecking
        : _status.State switch
        {
            BepInExLoaderState.UnsupportedGame => AppStrings.LoaderStatusUnsupported,
            BepInExLoaderState.Unavailable => AppStrings.LoaderStatusUnavailable,
            BepInExLoaderState.NotInstalled => AppStrings.LoaderStatusNotInstalled,
            BepInExLoaderState.InstalledExternally => AppStrings.LoaderStatusExternal,
            BepInExLoaderState.InstalledByCryostation => AppStrings.LoaderStatusManaged,
            BepInExLoaderState.InstalledByCryostationIncompatible => AppStrings.LoaderStatusManagedIncompatible,
            BepInExLoaderState.Modified => AppStrings.LoaderStatusModified,
            BepInExLoaderState.Incompatible => AppStrings.LoaderStatusIncompatible,
            BepInExLoaderState.RecoveryRequired => AppStrings.LoaderStatusRecovery,
            _ => throw new InvalidOperationException($"Unsupported loader state {_status.State}.")
        };

    public StatusTone StatusTone => _status.State switch
    {
        BepInExLoaderState.InstalledByCryostation => StatusTone.Success,
        BepInExLoaderState.InstalledExternally => StatusTone.Info,
        BepInExLoaderState.InstalledByCryostationIncompatible
            or BepInExLoaderState.Modified
            or BepInExLoaderState.Incompatible
            or BepInExLoaderState.RecoveryRequired
            => StatusTone.Warning,
        _ => StatusTone.Neutral
    };

    public string Description => !_game.CanInstallMods
        ? AppStrings.LoaderGameUnavailable
        : IsBlockedByRemoveAll
            ? _gate!.BlockedReasonFor(_game.Id)
        : _status.State switch
        {
            BepInExLoaderState.NotInstalled => AppStrings.LoaderDescription,
            BepInExLoaderState.InstalledExternally => AppStrings.LoaderExternalDescription,
            BepInExLoaderState.InstalledByCryostation => AppStrings.LoaderManagedDescription,
            BepInExLoaderState.InstalledByCryostationIncompatible => AppStrings.LoaderManagedIncompatibleDescription,
            BepInExLoaderState.Modified => AppStrings.LoaderModifiedDescription,
            BepInExLoaderState.Incompatible => AppStrings.LoaderIncompatibleDescription,
            BepInExLoaderState.RecoveryRequired => AppStrings.LoaderRecoveryDescription,
            _ => AppStrings.LoaderUnavailableDescription
        };

    public string InstallConfirmationText => AppStrings.LoaderInstallConfirmation;
    public string UninstallConfirmationText => AppStrings.LoaderUninstallConfirmation;
    public string InstallButtonText => _isBusy && _isInstalling
        ? AppStrings.LoaderStatusInstalling
        : AppStrings.LoaderInstall;
    public string UninstallButtonText => _isBusy && _isUninstalling
        ? AppStrings.LoaderStatusRemoving
        : AppStrings.LoaderUninstall;

    /// <summary>
    /// True while "Remove all mods", a repair or a switch runs, or "Recover now" for this game: each
    /// may change this game between two of its steps.
    /// </summary>
    private bool IsBlockedByRemoveAll => _gate?.BlocksGameActionsFor(_game.Id) == true;

    /// <summary>
    /// "Remove all mods" or a repair started or ended. While one runs, the loader actions are
    /// disabled with the reason and an open confirmation is withdrawn; afterwards the loader
    /// state is read again.
    /// </summary>
    internal void OnGameChangeGateChanged()
    {
        if (IsBlockedByRemoveAll)
        {
            _isConfirmingInstall = false;
            _isConfirmingUninstall = false;
            NotifyStateChanged();
        }
        else if (IsVisible && !_isBusy)
        {
            _ = RefreshAsync();
        }
        else
        {
            NotifyStateChanged();
        }
    }

    private bool IsManagedState => _status.State is BepInExLoaderState.InstalledByCryostation
        or BepInExLoaderState.InstalledByCryostationIncompatible
        or BepInExLoaderState.Modified;

    private async Task VerifyFilesAsync()
    {
        if (!CanVerifyFiles || _verification is null || _game.InstallationRootPath is not { } rootPath)
        {
            return;
        }

        _isVerifying = true;
        _verificationReport = null;
        IDisposable? operation = null;
        try
        {
            // Counted before the first await: "Remove all mods" cannot start while the files are compared.
            operation = _gate?.BeginGameOperation(_game.Id);
            NotifyStateChanged();
            var report = await _verification.VerifyLoaderAsync(_game.Id, rootPath, CancellationToken.None);
            _verificationReport = VerificationReportViewModel.For(report, isLoader: true);
        }
        catch (Exception exception)
        {
            _logger.LogError("Verifying the loader files failed with {ExceptionType}", exception.GetType().FullName);
            _verificationReport = VerificationReportViewModel.Failed();
        }
        finally
        {
            _isVerifying = false;
            EndGameOperation(operation);
        }
    }

    private void RequestInstall()
    {
        if (!CanRequestInstall)
        {
            return;
        }

        _resultMessage = null;
        SetInstallConfirmation(true);
    }

    private void RequestUninstall()
    {
        if (!CanRequestUninstall)
        {
            return;
        }

        _resultMessage = null;
        SetUninstallConfirmation(true);
    }

    private async Task InstallAsync()
    {
        if (!CanRequestInstall || !_isConfirmingInstall || _service is null || _game.InstallationRootPath is not { } rootPath)
        {
            return;
        }

        _isInstalling = true;
        _isBusy = true;
        _isConfirmingInstall = false;
        _resultMessage = null;
        IDisposable? operation = null;
        try
        {
            // Counted right after the check above and before the first await: from here until
            // the operation has ended, "Remove all mods" can be neither requested nor confirmed.
            operation = _gate?.BeginGameOperation(_game.Id);
            NotifyStateChanged();
            var result = await _service.InstallAsync(_game.Id, rootPath, CancellationToken.None);
            _resultMessage = result.Message;
            _status = await _service.GetStatusAsync(_game.Id, rootPath, CancellationToken.None);
        }
        catch (Exception exception)
        {
            _logger.LogError("Loader installation UI operation failed with {ExceptionType}", exception.GetType().FullName);
            _resultMessage = AppStrings.LoaderOperationFailed;
            _status = new BepInExLoaderStatus(BepInExLoaderState.Unavailable);
        }
        finally
        {
            _isBusy = false;
            _isInstalling = false;
            EndGameOperation(operation);
        }
    }

    private async Task UninstallAsync()
    {
        if (!CanRequestUninstall || !_isConfirmingUninstall || _service is null || _game.InstallationRootPath is not { } rootPath)
        {
            return;
        }

        _isBusy = true;
        _isUninstalling = true;
        _isConfirmingUninstall = false;
        _resultMessage = null;
        IDisposable? operation = null;
        try
        {
            // Counted like an installation: see InstallAsync.
            operation = _gate?.BeginGameOperation(_game.Id);
            NotifyStateChanged();
            var result = await _service.UninstallAsync(_game.Id, rootPath, CancellationToken.None);
            _resultMessage = result.Message;
            _status = await _service.GetStatusAsync(_game.Id, rootPath, CancellationToken.None);
        }
        catch (Exception exception)
        {
            _logger.LogError("Loader removal UI operation failed with {ExceptionType}", exception.GetType().FullName);
            _resultMessage = AppStrings.LoaderOperationFailed;
            _status = new BepInExLoaderStatus(BepInExLoaderState.Unavailable);
        }
        finally
        {
            _isBusy = false;
            _isUninstalling = false;
            EndGameOperation(operation);
        }
    }

    /// <summary>Ends the counted operation and refreshes the bindings, also when a gate listener fails.</summary>
    private void EndGameOperation(IDisposable? operation)
    {
        try
        {
            operation?.Dispose();
        }
        finally
        {
            NotifyStateChanged();
        }
    }

    internal async Task RefreshAsync()
    {
        if (_service is null || _game.InstallationRootPath is not { } rootPath)
        {
            return;
        }

        _isBusy = true;
        NotifyStateChanged();
        try
        {
            _status = await _service.GetStatusAsync(_game.Id, rootPath, CancellationToken.None);
        }
        catch (Exception exception)
        {
            _logger.LogError("Loader status refresh failed with {ExceptionType}", exception.GetType().FullName);
            _status = new BepInExLoaderStatus(BepInExLoaderState.Unavailable);
        }
        finally
        {
            _isBusy = false;
            NotifyStateChanged();
        }
    }

    private void SetInstallConfirmation(bool value)
    {
        _isConfirmingInstall = value;
        NotifyStateChanged();
    }

    private void SetUninstallConfirmation(bool value)
    {
        _isConfirmingUninstall = value;
        NotifyStateChanged();
    }

    private void NotifyStateChanged()
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(IsInstalling));
        OnPropertyChanged(nameof(IsUninstalling));
        OnPropertyChanged(nameof(IsChecking));
        OnPropertyChanged(nameof(CanRequestInstall));
        OnPropertyChanged(nameof(CanRequestUninstall));
        OnPropertyChanged(nameof(ShowInstallConfirmation));
        OnPropertyChanged(nameof(ShowUninstallConfirmation));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusTone));
        OnPropertyChanged(nameof(Description));
        OnPropertyChanged(nameof(InstallButtonText));
        OnPropertyChanged(nameof(UninstallButtonText));
        OnPropertyChanged(nameof(HasResultMessage));
        OnPropertyChanged(nameof(ResultMessage));
        OnPropertyChanged(nameof(ShowVerifyFiles));
        OnPropertyChanged(nameof(CanVerifyFiles));
        OnPropertyChanged(nameof(VerifyFilesHelp));
        OnPropertyChanged(nameof(IsVerifyingFiles));
        OnPropertyChanged(nameof(VerificationReport));
        OnPropertyChanged(nameof(HasVerificationReport));
    }
}
