using System.Globalization;
using System.Windows.Input;
using Launcher.App.Artwork;
using Launcher.App.Resources;
using Launcher.Core.Catalog;
using Launcher.Core.Installations;
using Launcher.Core.Mods;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.ViewModels;

/// <summary>One line in a details section: a name, an optional status badge and optional supporting text.</summary>
public sealed record DetailRow(
    string Title,
    string? Detail = null,
    string? BadgeText = null,
    StatusTone BadgeTone = StatusTone.Neutral,
    string? Notes = null)
{
    public bool HasDetail => !string.IsNullOrEmpty(Detail);
    public bool HasBadge => !string.IsNullOrEmpty(BadgeText);
    public bool HasNotes => !string.IsNullOrEmpty(Notes);
}

/// <summary>
/// Everything the catalog and the launcher know about one mod: what it needs, what it is
/// compatible with and its releases. It shares the Browse row, so downloading from here follows
/// the same rules as downloading from the list, and it rebuilds when the shared assessment changes.
/// </summary>
public sealed class ModDetailsViewModel : ScreenViewModel, IDisposable
{
    public const int MaxReleasesShown = 10;
    public const int MaxChangelogLength = 2_000;

    private static readonly string[] RebuiltProperties =
    [
        nameof(RequiredGames), nameof(HasRequiredGames), nameof(HasNoRequiredGames), nameof(Dependencies),
        nameof(HasDependencies), nameof(Releases), nameof(HasOlderReleases), nameof(OlderReleasesText),
        nameof(IsInstalled), nameof(IsUpdateAvailable), nameof(CanRequestInstall), nameof(InstallHelp),
        nameof(InstallText), nameof(InstallTargetText)
    ];

    private readonly ModStatusModel _status;
    private readonly IModInstallationService? _installation;
    private readonly ILogger _logger;
    private readonly GameChangeGate? _gate;
    private int _olderReleaseCount;
    private bool _isConfirmingInstall;
    private bool _isCheckingInstall;
    private CancellationTokenSource? _checkCancellation;
    private ModInstallCommand? _checkedCommand;
    private InstallationResult? _check;
    private bool _isInstallationBusy;
    private string? _installationResult;
    private StatusTone _installationResultTone;
    private IReadOnlyList<VerificationFindingRow> _conflictRows = [];
    private int _hiddenConflicts;
    private bool _disposed;

    /// <param name="row">The Browse row of the mod. It owns the download state and the download rules.</param>
    /// <param name="backText">Where Back leads, such as the Browse page or a game.</param>
    internal ModDetailsViewModel(
        CatalogModItemViewModel row,
        ModStatusModel status,
        string backText,
        ICommand backCommand,
        IModInstallationService? installation = null,
        GameViewModel? targetGame = null,
        ILogger? logger = null,
        GameChangeGate? gate = null)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(status);
        ArgumentException.ThrowIfNullOrEmpty(backText);
        ArgumentNullException.ThrowIfNull(backCommand);
        Row = row;
        _status = status;
        _installation = installation;
        TargetGame = targetGame;
        _logger = logger ?? NullLogger.Instance;
        _gate = gate;
        BackText = backText;
        BackCommand = backCommand;
        Compatibility = BuildCompatibility();
        Rebuild();
        _status.Changed += OnStatusChanged;
        Row.PropertyChanged += OnRowPropertyChanged;
        if (TargetGame is not null)
        {
            TargetGame.PropertyChanged += OnTargetGamePropertyChanged;
        }
        RequestInstallCommand = new RelayCommand(() => _ = RequestInstallAsync());
        ConfirmInstallCommand = new RelayCommand(() => _ = InstallAsync());
        CancelInstallCommand = new RelayCommand(() =>
        {
            CloseInstallRequest();
            NotifyInstallationProperties();
        });
    }

    public CatalogModItemViewModel Row { get; }
    public GameViewModel? TargetGame { get; }
    public string Title => Row.Title;
    public string Description => Row.Description;
    public ArtworkDescriptor Artwork => Row.Artwork;
    public string Publisher => Row.Mod.Publisher;

    /// <summary>Publisher, newest version and supported games.</summary>
    public string MetadataText => string.Join(
        AppStrings.MetadataSeparator,
        Row.Mod.Publisher,
        Row.Mod.LatestRelease is { } latest ? AppStrings.Format(AppStrings.ModVersion, latest.Version.ToString()) : AppStrings.ModNoRelease,
        Row.GamesText);

    public string BackText { get; }
    public string BackName => AppStrings.Format(AppStrings.BackToName, BackText);
    public ICommand BackCommand { get; }
    public ICommand RequestInstallCommand { get; }
    public ICommand ConfirmInstallCommand { get; }
    public ICommand CancelInstallCommand { get; }

    public bool HasInstallPanel => _installation is not null
        && TargetGame is not null
        && _installation.SupportsGame(TargetGame.Id);

    public bool IsInstalled => FindInstalledMod() is not null;

    public bool IsUpdateAvailable => FindInstalledMod() is { } installed
        && Row.Mod.LatestRelease is { } latest
        && latest.Version.CompareTo(installed.Version) > 0;

    public bool CanRequestInstall => HasInstallPanel
        && !_isInstallationBusy
        && !_isCheckingInstall
        && !IsBlockedByRemoveAll
        && _status.CanUseOwnershipStore
        && TargetGame?.CanInstallMods == true
        && string.Equals(TargetGame.Id, Row.GameId, StringComparison.Ordinal)
        && Row.CatalogTrust == CatalogTrust.Signed
        && !Row.IsBlocked
        && Row.HasCompletedDownload
        && Row.Mod.LatestRelease is not null
        && (!IsInstalled || IsUpdateAvailable);

    public string InstallText => IsUpdateAvailable ? AppStrings.ModUpdate : AppStrings.ModInstall;

    public string ConfirmInstallText => IsUpdateAvailable
        ? AppStrings.ModConfirmUpdate
        : AppStrings.ModConfirmInstall;

    public string InstallTargetText => TargetGame is null
        ? string.Empty
        : AppStrings.Format(AppStrings.ModInstallTarget, TargetGame.Title);

    public string InstallHelp => !_status.Installed.IsAvailable
        ? AppStrings.InstallationRecordsUnavailable
        : _status.IsDevelopmentPreview
            ? AppStrings.InstallationPreviewReadOnly
            : _installation is null
                ? AppStrings.InstallationActionsUnavailable
                : TargetGame is null || !_installation.SupportsGame(TargetGame.Id)
                    ? AppStrings.InstallationUnsupportedGame
                    : TargetGame.CanInstallMods == false
                        ? AppStrings.InstallationGameUnavailable
                        : IsBlockedByRemoveAll
                            ? _gate!.BlockedReasonFor(TargetGame?.Id)
                        : !string.Equals(TargetGame.Id, Row.GameId, StringComparison.Ordinal)
                            ? AppStrings.InstallationGameAssessmentMismatch
                        : Row.CatalogTrust != CatalogTrust.Signed
                            ? AppStrings.InstallationSignedCatalogRequired
                            : Row.IsBlocked
                                ? Row.BlockedReason
                                : !Row.HasCompletedDownload
                                    ? AppStrings.InstallationDownloadRequired
                                    : IsInstalled && !IsUpdateAvailable
                                        ? AppStrings.InstallationAlreadyCurrent
                                        : AppStrings.ModInstallHelp;

    public bool IsConfirmingInstall => _isConfirmingInstall;
    public bool ShowInstallConfirmation => _isConfirmingInstall && !_isInstallationBusy;

    /// <summary>
    /// True while the advance check runs that every confirmation waits for: it reads the inspected
    /// manifest of the completed download (ADR 0015, section 9) and the game folder, and changes nothing.
    /// </summary>
    public bool IsCheckingInstall => _isCheckingInstall;

    /// <summary>The Install button gives way to the check, then to the confirmation.</summary>
    public bool IsInstallRequestOpen => _isCheckingInstall || _isConfirmingInstall;

    /// <summary>Cancel ends the check or closes the confirmation; it is never shown while installing.</summary>
    public bool ShowCancelInstall => _isCheckingInstall || ShowInstallConfirmation;

    /// <summary>
    /// ADR 0015, section 9: the confirmation names the preloader patcher, decided by the advance
    /// check of exactly the release and download that Confirm installs. Never shown otherwise.
    /// </summary>
    public bool HasPreloaderPatcherNotice => ShowInstallConfirmation && _check is { PreloaderPatcherFiles: > 0 };

    public string PreloaderPatcherNoticeText => AppStrings.PreloaderPatcherNotice;

    /// <summary>ADR 0015, O6: other unmanaged files below <c>BepInEx\patchers</c> do not block; their count is named.</summary>
    public bool HasUnmanagedPatcherNote => HasPreloaderPatcherNotice && _check is { UnmanagedPatcherEntries: > 0 };

    public string UnmanagedPatcherNoteText => _check is { UnmanagedPatcherEntries: > 0 and var count }
        ? AppStrings.Count(count, null, AppStrings.PreloaderPatcherUnmanagedOne, AppStrings.PreloaderPatcherUnmanagedMany)
        : string.Empty;

    public bool IsInstallationBusy => _isInstallationBusy;
    public bool HasInstallationResult => _installationResult is not null;
    public string InstallationResultText => _installationResult ?? string.Empty;
    public StatusTone InstallationResultTone => _installationResultTone;

    /// <summary>
    /// What stood in the way, from the advance check or the installation: the relative path, with
    /// the preloader patcher label below <c>BepInEx</c>, and the kind of conflict.
    /// </summary>
    public IReadOnlyList<VerificationFindingRow> InstallationConflicts => _conflictRows;
    public bool HasInstallationConflicts => _conflictRows.Count > 0;

    public string MoreInstallationConflictsText => _hiddenConflicts > 0
        ? AppStrings.Count(_hiddenConflicts, null, AppStrings.InstallationConflictsMoreOne, AppStrings.InstallationConflictsMoreMany)
        : string.Empty;

    public bool HasMoreInstallationConflicts => _hiddenConflicts > 0;

    public IReadOnlyList<DetailRow> RequiredGames { get; private set; } = [];
    public bool HasRequiredGames => RequiredGames.Count > 0;
    public bool HasNoRequiredGames => Row.HasRelease && !HasRequiredGames;
    public IReadOnlyList<DetailRow> Dependencies { get; private set; } = [];
    public bool HasDependencies => Dependencies.Count > 0;
    public IReadOnlyList<DetailRow> Compatibility { get; }
    public IReadOnlyList<DetailRow> Releases { get; private set; } = [];
    public bool HasOlderReleases => _olderReleaseCount > 0;

    public string OlderReleasesText => AppStrings.Count(
        _olderReleaseCount,
        null,
        AppStrings.ModOlderReleasesOne,
        AppStrings.ModOlderReleasesMany);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _checkCancellation?.Cancel();
        _status.Changed -= OnStatusChanged;
        Row.PropertyChanged -= OnRowPropertyChanged;
        if (TargetGame is not null)
        {
            TargetGame.PropertyChanged -= OnTargetGamePropertyChanged;
        }
    }

    private void OnStatusChanged(object? sender, EventArgs args)
    {
        Rebuild();
        foreach (var property in RebuiltProperties)
        {
            OnPropertyChanged(property);
        }

        NotifyInstallationProperties();
    }

    private void OnRowPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(CatalogModItemViewModel.HasCompletedDownload)
            or nameof(CatalogModItemViewModel.CompletedDownloadId)
            or nameof(CatalogModItemViewModel.IsBlocked)
            or nameof(CatalogModItemViewModel.CatalogTrust))
        {
            NotifyInstallationProperties();
        }
    }

    private void OnTargetGamePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(GameViewModel.CanInstallMods) or nameof(GameViewModel.InstallationRootPath))
        {
            NotifyInstallationProperties();
        }
    }

    /// <summary>
    /// True while "Remove all mods", a repair or a switch runs, or "Recover now" for this game: each
    /// may change this game between two of its steps.
    /// </summary>
    private bool IsBlockedByRemoveAll => _gate?.BlocksGameActionsFor(TargetGame?.Id) == true;

    /// <summary>
    /// "Remove all mods" or a repair started or ended. While one runs, Install and Update are
    /// disabled with the reason, and an open confirmation is withdrawn.
    /// </summary>
    internal void OnGameChangeGateChanged()
    {
        if (IsBlockedByRemoveAll && !_isInstallationBusy)
        {
            CloseInstallRequest();
        }

        NotifyInstallationProperties();
    }

    private InstalledModInfo? FindInstalledMod() =>
        TargetGame is null
            ? null
            : _status.Installed.ForGame(TargetGame.Id)
                .FirstOrDefault(installed => string.Equals(installed.ModId, Row.Mod.Id, StringComparison.Ordinal));

    /// <summary>
    /// Install or Update: first the advance check, which changes nothing, then the confirmation. The
    /// check inspects the completed download's manifest, so the confirmation can say whether the
    /// package has a preloader patcher (ADR 0015, section 9) and how many unmanaged entries are in
    /// <c>BepInEx\patchers</c>; a refusal or a conflict is shown instead of a confirmation.
    /// </summary>
    private async Task RequestInstallAsync()
    {
        // CanRequestInstall reads the catalog's trust now; when it changed since the button was last
        // evaluated (an expired signature), the button and its reason are updated instead.
        if (!CanRequestInstall || CurrentCommand() is not { } command)
        {
            NotifyInstallationProperties();
            return;
        }

        _installationResult = null;
        SetConflicts([]);
        _check = null;
        _checkedCommand = null;
        _isCheckingInstall = true;
        using var cancellation = new CancellationTokenSource();
        _checkCancellation = cancellation;
        NotifyInstallationProperties();
        InstallationResult? check = null;
        try
        {
            check = await _installation!.CheckInstallAsync(command, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // Cancelled, withdrawn or closed: nothing was checked and nothing is shown.
        }
        catch (Exception exception)
        {
            _logger.LogError("The installation check failed unexpectedly with {ExceptionType}", exception.GetType().FullName);
            _installationResult = AppStrings.InstallationOperationFailed;
            _installationResultTone = StatusTone.Danger;
        }
        finally
        {
            if (ReferenceEquals(_checkCancellation, cancellation))
            {
                _checkCancellation = null;
                _isCheckingInstall = false;
            }
        }

        if (cancellation.IsCancellationRequested || _disposed || check is null)
        {
            NotifyInstallationProperties();
            return;
        }

        _logger.LogInformation(
            "Installation check of {ModId} for {GameId} ended with {Outcome} (preloader patcher files {PatcherFiles}, unmanaged patcher entries {UnmanagedPatcherEntries})",
            command.ModId,
            command.GameId,
            check.Outcome,
            check.PreloaderPatcherFiles,
            check.UnmanagedPatcherEntries);
        if (!CanRequestInstall || CurrentCommand() != command)
        {
            // Withdrawn while the check ran (a signature expired, "Remove all mods" started, another
            // release or download): the reason is on the button, and no confirmation opens.
            NotifyInstallationProperties();
            return;
        }

        if (check.Succeeded)
        {
            _check = check;
            _checkedCommand = command;
            _isConfirmingInstall = true;
        }
        else
        {
            ShowResult(check);
        }

        NotifyInstallationProperties();
    }

    /// <summary>The command Install would run now, or null when something it needs is missing.</summary>
    private ModInstallCommand? CurrentCommand() =>
        _installation is not null
        && TargetGame?.InstallationRootPath is { } rootPath
        && Row.Mod.LatestRelease is { } release
        && Row.CompletedDownloadId is { } downloadId
            ? new ModInstallCommand(TargetGame.Id, rootPath, Row.Mod.Id, release.Version.ToString(), downloadId)
            : null;

    /// <summary>Ends a running check (its answer is dropped) and closes the confirmation.</summary>
    private void CloseInstallRequest()
    {
        if (_checkCancellation is { } running)
        {
            _checkCancellation = null;
            _isCheckingInstall = false;
            running.Cancel();
        }

        _isConfirmingInstall = false;
        _check = null;
        _checkedCommand = null;
    }

    private void ShowResult(InstallationResult result)
    {
        var message = InstallationPathTexts.WithPatcherConflictNotes(InstallationResultTexts.Message(result), result.Conflicts);
        if (result.Succeeded && result.UnmanagedPatcherEntries > 0)
        {
            // ADR 0015, O6: the unmanaged entries still run beside the mod; say so once more.
            message += " " + AppStrings.Count(
                result.UnmanagedPatcherEntries,
                null,
                AppStrings.InstallationUnmanagedPatcherReminderOne,
                AppStrings.InstallationUnmanagedPatcherReminderMany);
        }

        _installationResult = message;
        _installationResultTone = InstallationResultTexts.Tone(result.Outcome);
        SetConflicts(result.Conflicts);
    }

    private void SetConflicts(IReadOnlyList<InstallationConflict> conflicts)
    {
        _conflictRows = conflicts
            .Take(VerificationReportViewModel.MaxFindingsShown)
            .Select(InstallationPathTexts.ConflictRow)
            .ToList();
        _hiddenConflicts = Math.Max(0, conflicts.Count - VerificationReportViewModel.MaxFindingsShown);
    }

    private async Task InstallAsync()
    {
        if (!CanRequestInstall || !_isConfirmingInstall || _installation is null || TargetGame is null
            || CurrentCommand() is not { } command)
        {
            if (_isConfirmingInstall && !_isInstallationBusy && !CanRequestInstall)
            {
                // Withdrawn meanwhile, for example because the catalog signature expired: show why.
                CloseInstallRequest();
                NotifyInstallationProperties();
            }

            return;
        }

        if (command != _checkedCommand)
        {
            // The release, the download or the folder changed after the check: what the
            // confirmation said (the preloader patcher notice above all) may no longer be true.
            CloseInstallRequest();
            _installationResult = AppStrings.InstallationCheckOutdated;
            _installationResultTone = StatusTone.Warning;
            NotifyInstallationProperties();
            return;
        }

        _isInstallationBusy = true;
        IDisposable? operation = null;
        try
        {
            // Counted right after the check above and before the first await: from here until
            // the operation has ended, "Remove all mods" can be neither requested nor confirmed.
            operation = _gate?.BeginGameOperation(TargetGame.Id);
            NotifyInstallationProperties();
            // Bound to what the confirmation described: the package the check read and whether it
            // showed the preloader patcher notice. The service refuses anything else.
            var check = _check!;
            // And to the mod's installed state the check saw: refused (nothing changed) when another
            // window installed, updated or removed this mod in between.
            var confirmed = command with
            {
                AcknowledgedPackageSha256 = check.CheckedPackageSha256,
                AcknowledgedPreloaderPatchers = check.PreloaderPatcherFiles > 0,
                RequireNotInstalled = check.CheckedInstalled is null,
                ExpectedInstalled = check.CheckedInstalled is { } installed ? ExpectedInstalledRelease.Of(installed) : null
            };
            var result = await _installation.InstallAsync(confirmed, CancellationToken.None);
            ShowResult(result);
        }
        catch (Exception exception)
        {
            _logger.LogError("Mod installation failed unexpectedly with {ExceptionType}", exception.GetType().FullName);
            _installationResult = AppStrings.InstallationOperationFailed;
            _installationResultTone = StatusTone.Danger;
        }
        finally
        {
            _isInstallationBusy = false;
            _isConfirmingInstall = false;
            _check = null;
            _checkedCommand = null;
            try
            {
                operation?.Dispose();
            }
            finally
            {
                NotifyInstallationProperties();
            }
        }
    }

    private void NotifyInstallationProperties()
    {
        OnPropertyChanged(nameof(HasInstallPanel));
        OnPropertyChanged(nameof(IsInstalled));
        OnPropertyChanged(nameof(IsUpdateAvailable));
        OnPropertyChanged(nameof(CanRequestInstall));
        OnPropertyChanged(nameof(InstallText));
        OnPropertyChanged(nameof(ConfirmInstallText));
        OnPropertyChanged(nameof(InstallTargetText));
        OnPropertyChanged(nameof(InstallHelp));
        OnPropertyChanged(nameof(IsConfirmingInstall));
        OnPropertyChanged(nameof(ShowInstallConfirmation));
        OnPropertyChanged(nameof(IsCheckingInstall));
        OnPropertyChanged(nameof(IsInstallRequestOpen));
        OnPropertyChanged(nameof(ShowCancelInstall));
        OnPropertyChanged(nameof(HasPreloaderPatcherNotice));
        OnPropertyChanged(nameof(HasUnmanagedPatcherNote));
        OnPropertyChanged(nameof(UnmanagedPatcherNoteText));
        OnPropertyChanged(nameof(IsInstallationBusy));
        OnPropertyChanged(nameof(HasInstallationResult));
        OnPropertyChanged(nameof(InstallationResultText));
        OnPropertyChanged(nameof(InstallationResultTone));
        OnPropertyChanged(nameof(InstallationConflicts));
        OnPropertyChanged(nameof(HasInstallationConflicts));
        OnPropertyChanged(nameof(MoreInstallationConflictsText));
        OnPropertyChanged(nameof(HasMoreInstallationConflicts));
    }

    private void Rebuild()
    {
        var release = Row.Mod.LatestRelease;
        var assessment = _status.Assessment?.Find(Row.Mod.Id);
        RequiredGames = release is null ? [] : BuildRequiredGames(release, assessment?.Eligibility);
        Dependencies = release is null ? [] : BuildDependencies(release, assessment?.Eligibility);
        (Releases, _olderReleaseCount) = BuildReleases(assessment?.Update.InstalledVersion);
    }

    private List<DetailRow> BuildRequiredGames(ModRelease release, ModEligibility? eligibility)
    {
        // A release lists its required games, so they are shown even when the check itself is unavailable.
        var rows = new List<DetailRow>();
        foreach (var gameId in release.RequiredGameIds)
        {
            var status = eligibility?.RequiredGames.FirstOrDefault(entry => string.Equals(entry.GameId, gameId, StringComparison.Ordinal));
            var state = status?.State ?? RequiredGameState.Unverifiable;
            rows.Add(new DetailRow(
                status is null ? Row.GameName(gameId) : ModTexts.RequiredGameName(status),
                BadgeText: ModTexts.RequiredGameStateText(state),
                BadgeTone: ModTexts.RequiredGameStateTone(state)));
        }

        return rows;
    }

    private List<DetailRow> BuildDependencies(ModRelease release, ModEligibility? eligibility)
    {
        var rows = new List<DetailRow>();
        if (eligibility is null)
        {
            rows.AddRange(release.Dependencies.Select(dependency => new DetailRow(
                _status.ModName(dependency.ModId),
                ModTexts.ConstraintText(dependency.VersionConstraint))));
            return rows;
        }

        foreach (var dependency in eligibility.Dependencies.Dependencies)
        {
            var detail = dependency.Distribution == DependencyDistribution.Bundled
                ? AppStrings.DependencyBundledDetail
                : string.Join(
                    AppStrings.MetadataSeparator,
                    new[]
                    {
                        ModTexts.ConstraintText(dependency.Constraint),
                        dependency.Version is { } selected ? AppStrings.Format(AppStrings.DependencyUses, selected.ToString()) : null,
                        dependency.InstalledVersion is { } installed ? AppStrings.Format(AppStrings.ModInstalledVersion, installed.ToString()) : null
                    }.Where(part => part is not null));
            var requiredBy = string.Equals(dependency.RequiredBy, Row.Mod.Id, StringComparison.Ordinal)
                ? null
                : AppStrings.Format(AppStrings.DependencyRequiredBy, _status.ModName(dependency.RequiredBy));
            rows.Add(new DetailRow(
                _status.ModName(dependency.ModId),
                detail,
                ModTexts.DependencyStateText(dependency.State),
                ModTexts.DependencyStateTone(dependency.State),
                requiredBy));
        }

        // The sentence that explains each problem is part of the blocked reason, so only the dependency is listed here.
        rows.AddRange(eligibility.Dependencies.Problems.Select(problem => new DetailRow(
            _status.ModName(problem.ModId),
            problem.Constraint is null ? null : ModTexts.ConstraintText(problem.Constraint),
            AppStrings.DependencyUnresolved,
            StatusTone.Danger)));
        return rows;
    }

    private IReadOnlyList<DetailRow> BuildCompatibility()
    {
        if (Row.Mod.LatestRelease is not { } release)
        {
            return [];
        }

        var rows = new List<DetailRow>();
        foreach (var gameId in Row.Mod.SupportedGameIds)
        {
            var status = release.CompatibilityFor(gameId);
            var constraint = release.Compatibility.FirstOrDefault(entry => string.Equals(entry.GameId, gameId, StringComparison.Ordinal))
                ?.GameVersionConstraint;
            var hasConstraint = constraint is { IsAny: false };
            rows.Add(new DetailRow(
                Row.GameName(gameId),
                hasConstraint ? AppStrings.Format(AppStrings.ModGameVersion, constraint!.Text) : null,
                CatalogTexts.CompatibilityText(status),
                CatalogTexts.CompatibilityTone(status),
                hasConstraint && status == CompatibilityStatus.Verified ? AppStrings.ModGameVersionUnchecked : null));
        }

        return rows;
    }

    private (List<DetailRow> Rows, int OlderCount) BuildReleases(SemanticVersion? installedVersion)
    {
        var mod = Row.Mod;
        var ordered = mod.Releases.OrderByDescending(release => release.Version).ToList();
        var rows = new List<DetailRow>();
        foreach (var release in ordered.Take(MaxReleasesShown))
        {
            var (badgeText, badgeTone) = ReleaseBadge(release, installedVersion, mod.LatestVersion);
            var changelog = ModTexts.Truncate(release.Changelog, MaxChangelogLength);
            rows.Add(new DetailRow(
                AppStrings.Format(AppStrings.ModVersion, release.Version.ToString()),
                string.Join(
                    AppStrings.MetadataSeparator,
                    AppStrings.Format(AppStrings.ModReleasePublished, release.PublishedAt.ToLocalTime().ToString("d", CultureInfo.CurrentCulture)),
                    CatalogTexts.Size(release.PackageSizeBytes)),
                badgeText,
                badgeTone,
                changelog.Length == 0 ? AppStrings.ModChangelogNone : changelog));
        }

        return (rows, ordered.Count - rows.Count);
    }

    /// <summary>Installed wins over Latest, which wins over Pre-release.</summary>
    private static (string? Text, StatusTone Tone) ReleaseBadge(
        ModRelease release,
        SemanticVersion? installedVersion,
        SemanticVersion? latestVersion)
    {
        if (release.Version == installedVersion)
        {
            return (AppStrings.ModInstalledBadge, StatusTone.Success);
        }

        if (release.Version == latestVersion)
        {
            return (AppStrings.ModLatestBadge, StatusTone.Accent);
        }

        return release.Version.IsPrerelease ? (AppStrings.ModPrereleaseBadge, StatusTone.Neutral) : (null, StatusTone.Neutral);
    }
}
