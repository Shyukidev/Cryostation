using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using Launcher.App.Artwork;
using Launcher.App.Resources;
using Launcher.Core.Catalog;
using Launcher.Core.Downloads;
using Launcher.Core.Mods;
using Microsoft.Extensions.Logging;

namespace Launcher.App.ViewModels;

/// <summary>The Browse Mods page: the configured catalog's mods and their download actions.</summary>
public sealed class BrowseModsScreenViewModel : PageScreenViewModel, IDisposable
{
    private static readonly string[] StateProperties =
    [
        nameof(IsNotConfigured), nameof(IsLoading), nameof(HasCatalog), nameof(ShowLoading),
        nameof(ShowRefreshing), nameof(ShowFailure), nameof(IsCachedAfterFailure), nameof(IsFixture),
        nameof(IsUnsigned), nameof(HasMods), nameof(IsCatalogEmpty), nameof(FailureText), nameof(CachedMessage)
    ];

    private readonly ICatalogService _catalog;
    private readonly DownloadsScreenViewModel _downloads;
    private readonly ModStatusModel _status;
    private readonly Action<CatalogModItemViewModel> _openDetails;
    private readonly ILogger _logger;
    private readonly GameChangeGate? _gate;
    private readonly CancellationTokenSource _lifetime = new();
    private CatalogLoadResult? _result;
    private bool _isLoading;
    private bool _activated;
    private bool _disposed;

    /// <param name="status">The shared assessment the rows read to decide what may be downloaded.</param>
    /// <param name="openDetails">Opens the details of one row.</param>
    public BrowseModsScreenViewModel(
        NavigationPage page,
        IReadOnlyList<GameViewModel> games,
        ICatalogService catalog,
        DownloadsScreenViewModel downloads,
        ModStatusModel status,
        Action<CatalogModItemViewModel> openDetails,
        ILogger logger,
        GameChangeGate? gate = null) : base(page)
    {
        _gate = gate;
        ArgumentNullException.ThrowIfNull(games);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(downloads);
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(openDetails);
        ArgumentNullException.ThrowIfNull(logger);
        Games = games;
        _catalog = catalog;
        _downloads = downloads;
        _status = status;
        _openDetails = openDetails;
        _logger = logger;
        RefreshCommand = new RelayCommand(Refresh);
        _downloads.StateChanged += OnDownloadsChanged;
        _status.Changed += OnStatusChanged;
        _status.SetCanCheckForUpdates(!IsNotConfigured && !IsBlockedByGameChange);
    }

    /// <summary>Games the catalog can offer mods for.</summary>
    public IReadOnlyList<GameViewModel> Games { get; }

    public ObservableCollection<CatalogModItemViewModel> Mods { get; } = [];

    /// <summary>The game context used to assess multi-game mods, or null for the general browse view.</summary>
    public string? TargetGameId { get; private set; }

    /// <summary>Contacts the catalog source again. Used by both Refresh and Try again.</summary>
    public ICommand RefreshCommand { get; }

    public bool IsNotConfigured =>
        _catalog.Source.Kind == CatalogSourceKind.NotConfigured || _result?.Status == CatalogLoadStatus.NotConfigured;

    public bool IsLoading => _isLoading;

    /// <summary>
    /// False while the catalog is loading, and while "Remove all mods" or a repair runs: a
    /// repair's install is checked against the catalog this session has loaded, so the catalog
    /// is not replaced in the middle of it.
    /// </summary>
    public bool CanRefresh => !_isLoading && !IsBlockedByGameChange;

    /// <summary>What Refresh does, or why it waits. Used as tooltip and automation help text.</summary>
    public string RefreshHelp => _gate?.CurrentBlockedReason ?? AppStrings.BrowseRefreshName;

    public bool HasCatalog => _result?.Snapshot is not null;
    public bool ShowLoading => _isLoading && !HasCatalog;
    public bool ShowRefreshing => _isLoading && HasCatalog;
    public bool ShowFailure => !_isLoading && _result?.Status == CatalogLoadStatus.Failed;
    public bool IsCachedAfterFailure => _result?.Status == CatalogLoadStatus.CachedAfterFailure;
    public bool IsFixture => HasCatalog && TrustNow(_result!) == CatalogTrust.DevelopmentFixture;
    public bool IsUnsigned => HasCatalog && TrustNow(_result!) == CatalogTrust.Unsigned;
    public bool HasMods => Mods.Count > 0;
    public bool IsCatalogEmpty => HasCatalog && Mods.Count == 0;

    public string FailureText => _result is null ? string.Empty : CatalogTexts.CatalogFailureText(_result.Failure);

    public string CachedMessage => _result is { Status: CatalogLoadStatus.CachedAfterFailure, RetrievedAt: { } retrievedAt }
        ? AppStrings.Format(
            AppStrings.BrowseCachedMessage,
            FailureText,
            retrievedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture))
        : string.Empty;

    /// <summary>
    /// Loads the catalog the first time the page is shown. Later visits keep the loaded catalog but
    /// check the mods again, so a game installed in the meantime is noticed.
    /// </summary>
    public void Activate()
    {
        if (_disposed || IsNotConfigured)
        {
            return;
        }

        if (_activated)
        {
            RefreshTrust();
            _ = ReassessAsync();
            return;
        }

        _activated = true;
        _ = LoadAsync(refresh: false);
    }

    /// <summary>Raised after a load replaced the rows, so anything that holds an old row can pick up the new one.</summary>
    internal event EventHandler? RowsReplaced;

    internal void SetTargetGame(string? gameId)
    {
        if (gameId is not null && !Games.Any(game => string.Equals(game.Id, gameId, StringComparison.Ordinal)))
        {
            throw new ArgumentException("The target game must belong to this library.", nameof(gameId));
        }

        if (string.Equals(TargetGameId, gameId, StringComparison.Ordinal))
        {
            return;
        }

        TargetGameId = gameId;
        _ = ReassessAsync();
    }

    /// <summary>Contacts the catalog source again and checks the installed mods against the result.</summary>
    internal void CheckForUpdates() => Refresh();

    /// <summary>"Remove all mods" or a repair started or ended: refreshing waits for it.</summary>
    internal void OnGameChangeGateChanged()
    {
        _status.SetCanCheckForUpdates(!IsNotConfigured && !_isLoading && !IsBlockedByGameChange);
        OnPropertyChanged(nameof(CanRefresh));
        OnPropertyChanged(nameof(RefreshHelp));
    }

    // "Recover now" of one game does not block the refresh: it uses no catalog data, and that
    // game's install and update actions wait for it themselves (GameChangeGate.BlocksGameActionsFor).
    private bool IsBlockedByGameChange => _gate is { BlocksGameActions: true };

    private void Refresh()
    {
        // The button is disabled meanwhile; what counts is the gate at this moment.
        if (!IsBlockedByGameChange)
        {
            _ = LoadAsync(refresh: true);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _downloads.StateChanged -= OnDownloadsChanged;
        _status.Changed -= OnStatusChanged;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private async Task LoadAsync(bool refresh)
    {
        if (_isLoading || _disposed)
        {
            return;
        }

        var cancellationToken = _lifetime.Token;
        SetLoading(true);
        _status.MarkChecking();
        CatalogLoadResult result;
        try
        {
            result = await _catalog.LoadAsync(refresh, cancellationToken);
            await AssessAsync(result.Snapshot, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
#pragma warning disable CA1031 // An unexpected catalog error becomes a visible failure state instead of crashing the launcher.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.LogError("Loading the mod catalog failed unexpectedly with {ExceptionType}", exception.GetType().FullName);
            result = CatalogLoadResult.Failed(CatalogFailureKind.None, _catalog.Source.Trust);
            _status.MarkCatalogUnavailable();
        }

        if (_disposed)
        {
            return;
        }

        Apply(result);
        SetLoading(false);
    }

    /// <summary>Checks the loaded catalog again without contacting the catalog source.</summary>
    private async Task ReassessAsync()
    {
        if (_isLoading || _disposed || _result?.Snapshot is not { } snapshot)
        {
            return;
        }

        var cancellationToken = _lifetime.Token;
        try
        {
            await AssessAsync(snapshot, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// Works out what may be downloaded before any row exists, so a row is never shown as available
    /// by default. Without a catalog, nothing can be assessed.
    /// </summary>
    private async Task AssessAsync(CatalogSnapshot? snapshot, CancellationToken cancellationToken)
    {
        if (snapshot is null)
        {
            _status.MarkCatalogUnavailable();
            return;
        }

        await _status.AssessAsync(
            snapshot,
            Games.Select(game => game.Id).ToList(),
            cancellationToken,
            TargetGameId);
    }

    private void Apply(CatalogLoadResult result)
    {
        _result = result;
        Mods.Clear();
        if (result.Snapshot is { } snapshot)
        {
            foreach (var mod in snapshot.Mods)
            {
                Mods.Add(new CatalogModItemViewModel(
                    mod,
                    snapshot.Games,
                    Games,
                    _downloads,
                    _status,
                    _openDetails,
                    () => TrustNow(result)));
            }
        }

        RowsReplaced?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The trust of a loaded result now. The catalog service re-evaluates it each time its loaded result
    /// is read, so a signature that expired while the launcher stayed open no longer counts as signed.
    /// A loaded result of another document means these rows are about to be replaced: they are then
    /// never treated as signed. A service that keeps no loaded result leaves the trust of the load.
    /// </summary>
    private CatalogTrust TrustNow(CatalogLoadResult result)
    {
        if (_catalog.LoadedResult is not { } live)
        {
            return result.Trust;
        }

        if (ReferenceEquals(live.Snapshot, result.Snapshot))
        {
            return live.Trust;
        }

        return result.Trust == CatalogTrust.Signed ? CatalogTrust.Unsigned : result.Trust;
    }

    /// <summary>Raises the trust-dependent state again, so it is re-read from the catalog service.</summary>
    private void RefreshTrust()
    {
        OnPropertyChanged(nameof(IsFixture));
        OnPropertyChanged(nameof(IsUnsigned));
        foreach (var mod in Mods)
        {
            mod.RefreshTrust();
        }
    }

    private void SetLoading(bool isLoading)
    {
        _isLoading = isLoading;
        _status.SetCanCheckForUpdates(!IsNotConfigured && !isLoading && !IsBlockedByGameChange);
        OnPropertyChanged(nameof(CanRefresh));
        foreach (var property in StateProperties)
        {
            OnPropertyChanged(property);
        }
    }

    private void OnDownloadsChanged(object? sender, EventArgs args)
    {
        foreach (var mod in Mods)
        {
            mod.Refresh();
        }
    }

    private void OnStatusChanged(object? sender, EventArgs args)
    {
        foreach (var mod in Mods)
        {
            mod.RefreshAssessment();
        }

        OnPropertyChanged(nameof(IsFixture));
        OnPropertyChanged(nameof(IsUnsigned));
    }
}

/// <summary>One catalog mod on the Browse Mods page, offering its latest release for download.</summary>
public sealed class CatalogModItemViewModel : ObservableObject
{
    private static readonly string[] DownloadProperties =
    [
        nameof(CanDownload), nameof(DownloadText), nameof(DownloadHelp), nameof(HasDownloadFailure),
        nameof(DownloadFailureText), nameof(HasCompletedDownload), nameof(CompletedDownloadId)
    ];

    private static readonly string[] AssessmentProperties =
    [
        nameof(IsBlocked), nameof(BlockedReasons), nameof(BlockedReason), nameof(HasUpdateStatus),
        nameof(UpdateStatusText), nameof(UpdateStatusTone), nameof(InstalledVersion), nameof(DetailsText),
        nameof(GameId), nameof(Artwork), nameof(CompatibilityText), nameof(CompatibilityTone)
    ];

    private readonly DownloadsScreenViewModel _downloads;
    private readonly ModStatusModel _status;
    private readonly IReadOnlyList<CatalogGame> _catalogGames;
    private readonly IReadOnlyList<GameViewModel> _libraryGames;
    private readonly PackageDownloadRequest? _request;
    private readonly GameViewModel? _game;
    private readonly string _summaryText;
    private readonly Func<CatalogTrust> _catalogTrust;
    private DownloadItemViewModel? _download;
    private AvailableModAssessment? _assessment;
    private IReadOnlyList<string> _blockedReasons = [];
    private bool _isBlocked;

    internal CatalogModItemViewModel(
        CatalogMod mod,
        IReadOnlyList<CatalogGame> catalogGames,
        IReadOnlyList<GameViewModel> libraryGames,
        DownloadsScreenViewModel downloads,
        ModStatusModel status,
        Action<CatalogModItemViewModel> openDetails,
        Func<CatalogTrust> catalogTrust)
    {
        ArgumentNullException.ThrowIfNull(mod);
        ArgumentNullException.ThrowIfNull(catalogGames);
        ArgumentNullException.ThrowIfNull(libraryGames);
        ArgumentNullException.ThrowIfNull(downloads);
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(openDetails);
        ArgumentNullException.ThrowIfNull(catalogTrust);
        Mod = mod;
        _catalogTrust = catalogTrust;
        _downloads = downloads;
        _status = status;
        _catalogGames = catalogGames;
        _libraryGames = libraryGames;
        _game = mod.SupportedGameIds
            .Select(id => FindLibraryGame(libraryGames, id))
            .FirstOrDefault(game => game is not null);
        var release = mod.LatestRelease;
        _request = release is null ? null : PackageDownloadRequest.FromRelease(mod.Id, release);

        GamesText = string.Join(", ", mod.SupportedGameIds.Select(GameName));

        _summaryText = release is null
            ? string.Join(AppStrings.MetadataSeparator, AppStrings.ModNoRelease, GamesText)
            : string.Join(
                AppStrings.MetadataSeparator,
                AppStrings.Format(AppStrings.ModVersion, release.Version.ToString()),
                CatalogTexts.Size(release.PackageSizeBytes),
                GamesText);

        DownloadCommand = new RelayCommand(Download);
        OpenDetailsCommand = new RelayCommand(() => openDetails(this));
        _download = _request is null ? null : downloads.Find(_request);
        ApplyAssessment();
    }

    public CatalogMod Mod { get; }
    /// <summary>
    /// The catalog's trust now, read again each time: a signature that expired while the launcher
    /// stayed open no longer counts as signed, so Install and Update are disabled with the reason.
    /// </summary>
    public CatalogTrust CatalogTrust => _catalogTrust();
    public string Title => Mod.DisplayName;
    public string Description => Mod.Description;
    public ArtworkDescriptor Artwork => AssessedGame?.Artwork ?? ArtworkDescriptor.Neutral;
    public bool HasRelease => _request is not null;
    public string GamesText { get; }
    public string CompatibilityText => CatalogTexts.CompatibilityText(Compatibility);
    public StatusTone CompatibilityTone => CatalogTexts.CompatibilityTone(Compatibility);

    /// <summary>Version, size and games, followed by the installed version when the mod is installed.</summary>
    public string DetailsText => InstalledVersion is { } installed
        ? string.Join(AppStrings.MetadataSeparator, _summaryText, AppStrings.Format(AppStrings.ModInstalledVersion, installed.ToString()))
        : _summaryText;

    public string DownloadName => AppStrings.Format(AppStrings.ModDownloadName, Title);
    public string DetailsName => AppStrings.Format(AppStrings.ModDetailsName, Title);

    /// <summary>The game the assessment is for, honoring the selected browse target when supported.</summary>
    public string? GameId => _assessment?.GameId ?? _game?.Id ?? Mod.SupportedGameIds.FirstOrDefault();

    private CompatibilityStatus Compatibility
    {
        get
        {
            var release = Mod.LatestRelease;
            var gameId = GameId;
            return release is null || gameId is null
                ? CompatibilityStatus.Unknown
                : release.CompatibilityFor(gameId);
        }
    }

    private GameViewModel? AssessedGame =>
        FindLibraryGame(_libraryGames, GameId ?? string.Empty) ?? _game;

    /// <summary>What the launcher knows about this mod's newest release, or null when it could not be assessed.</summary>
    public AvailableModAssessment? Assessment => _assessment;

    /// <summary>
    /// True when the newest release must not be downloaded. A release that has not been assessed is
    /// blocked, so a missing or failed check never makes a mod available.
    /// </summary>
    public bool IsBlocked => _isBlocked;

    public IReadOnlyList<string> BlockedReasons => _blockedReasons;
    public string BlockedReason => string.Join(' ', _blockedReasons);

    public SemanticVersion? InstalledVersion => _assessment?.Update.InstalledVersion;
    public bool HasCompletedDownload => _download is { State: DownloadState.Completed, PackagePath: not null };
    public Guid? CompletedDownloadId => HasCompletedDownload ? _download!.Id : null;
    public bool HasUpdateStatus => _assessment is not null && ModTexts.ShowsUpdateStatus(_assessment.Update.State);
    public string UpdateStatusText => ModTexts.UpdateStatusText(_assessment?.Update.State ?? ModUpdateState.ReleaseUnknown);
    public StatusTone UpdateStatusTone => ModTexts.UpdateStatusTone(_assessment?.Update.State ?? ModUpdateState.ReleaseUnknown);

    public bool CanDownload => _request is not null && !_isBlocked && (_download is null || _download.CanRetry);

    public string DownloadText => _download switch
    {
        null => AppStrings.ModDownload,
        { CanRetry: true } => AppStrings.ModRetryDownload,
        _ => CatalogTexts.DownloadStateText(_download.State)
    };

    public string DownloadHelp => _download switch
    {
        null or { CanRetry: true } => _isBlocked ? BlockedReason : AppStrings.ModDownloadHelp,
        { State: DownloadState.Completed } => AppStrings.ModDownloadedHelp,
        _ => AppStrings.ModDownloadActiveHelp
    };

    public bool HasDownloadFailure => _download?.HasFailure == true;
    public string DownloadFailureText => _download?.FailureText ?? string.Empty;

    public ICommand DownloadCommand { get; }
    public ICommand OpenDetailsCommand { get; }

    /// <summary>The game's display name: its library title, else its catalog name, else its ID.</summary>
    internal string GameName(string gameId) =>
        FindLibraryGame(_libraryGames, gameId)?.Title
        ?? _catalogGames.FirstOrDefault(game => string.Equals(game.Id, gameId, StringComparison.Ordinal))?.DisplayName
        ?? gameId;

    /// <summary>Re-reads the download state after the download queue changed.</summary>
    internal void Refresh()
    {
        if (_request is not null)
        {
            _download = _downloads.Find(_request);
        }

        foreach (var property in DownloadProperties)
        {
            OnPropertyChanged(property);
        }
    }

    /// <summary>Re-reads the shared assessment after it changed, and the catalog's trust with it.</summary>
    internal void RefreshAssessment()
    {
        ApplyAssessment();
        foreach (var property in AssessmentProperties)
        {
            OnPropertyChanged(property);
        }

        foreach (var property in DownloadProperties)
        {
            OnPropertyChanged(property);
        }

        RefreshTrust();
    }

    /// <summary>Lets everything that depends on the catalog's trust (the details' Install action) read it again.</summary>
    internal void RefreshTrust() => OnPropertyChanged(nameof(CatalogTrust));

    private void ApplyAssessment()
    {
        _assessment = _status.Assessment?.Find(Mod.Id);
        _isBlocked = HasRelease && (_assessment?.Eligibility is null || _assessment.Eligibility.IsBlocked);
        _blockedReasons = _isBlocked
            ? ModTexts.BlockedReasons(_assessment?.Eligibility, GameName, _status.ModName)
            : [];
    }

    private void Download()
    {
        if (_request is null || !CanDownload)
        {
            return;
        }

        _download = _downloads.Enqueue(_request, Title, AssessedGame);
        Refresh();
    }

    private static GameViewModel? FindLibraryGame(IReadOnlyList<GameViewModel> games, string id) =>
        games.FirstOrDefault(game => string.Equals(game.Id, id, StringComparison.Ordinal));
}
