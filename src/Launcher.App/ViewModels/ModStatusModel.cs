using Launcher.Core.Catalog;
using Launcher.Core.Mods;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Launcher.App.ViewModels;

public enum ModStatusState
{
    /// <summary>An assessment is being worked out.</summary>
    Checking,

    /// <summary>There is no assessment: the catalog is not available or the assessment failed.</summary>
    Unavailable,

    /// <summary>The assessment reflects the catalog that was loaded.</summary>
    Ready
}

/// <summary>
/// The launcher's shared answer to "may this catalog mod be downloaded, and what is installed?".
/// The Browse page, mod details and the game pages all read it, so they cannot disagree. A pass
/// runs off the UI thread because required-game checks read the disk, and only the newest pass
/// publishes. When no assessment exists, every mod stays blocked.
/// </summary>
public sealed class ModStatusModel
{
    private readonly ModAssessor _assessor;
    private readonly ILogger _logger;
    private readonly IInstalledModsSource? _installedMods;
    private IReadOnlyDictionary<string, string> _modNames = new Dictionary<string, string>(StringComparer.Ordinal);
    private CatalogSnapshot? _catalog;
    private IReadOnlyCollection<string> _libraryGameIds = [];
    private string? _preferredGameId;
    private int _generation;
    private bool _canCheckForUpdates;

    public ModStatusModel(IInstalledModsSource? installedMods, ModAssessor assessor, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(assessor);
        ArgumentNullException.ThrowIfNull(logger);
        _installedMods = installedMods;
        _assessor = assessor;
        _logger = logger;
        Installed = installedMods?.GetSnapshot() ?? InstalledModsSnapshot.Empty;
    }

    /// <summary>The latest installed-mod snapshot.</summary>
    public InstalledModsSnapshot Installed { get; private set; }

    public bool HasInstalledMods => Installed.Mods.Count > 0;

    /// <summary>True when the installed mods come from a development file and not from real installations.</summary>
    public bool IsDevelopmentPreview => Installed.IsDevelopmentPreview;

    public bool CanUseOwnershipStore => _installedMods is not null
        && Installed.IsAvailable
        && !Installed.IsDevelopmentPreview;

    public ModStatusState State { get; private set; } = ModStatusState.Unavailable;

    /// <summary>The newest assessment, or null while the catalog is unavailable or an assessment failed.</summary>
    public ModAssessment? Assessment { get; private set; }

    /// <summary>True when the catalog is configured and not loading, so an update check can start.</summary>
    public bool CanCheckForUpdates => _canCheckForUpdates;

    /// <summary>Raised when the assessment or its state changed.</summary>
    public event EventHandler? Changed;

    /// <summary>Raised when <see cref="CanCheckForUpdates"/> changed.</summary>
    public event EventHandler? CheckAvailabilityChanged;

    /// <summary>The display name of a catalog mod, or its ID when the loaded catalog does not list it.</summary>
    public string ModName(string modId) => _modNames.TryGetValue(modId, out var name) ? name : modId;

    /// <summary>
    /// Assesses the catalog on a worker thread and publishes the result on the calling thread.
    /// An assessment that is superseded by a newer call is dropped. A failure is logged by type
    /// only and leaves every mod blocked.
    /// </summary>
    public async Task AssessAsync(
        CatalogSnapshot catalog,
        IReadOnlyCollection<string> libraryGameIds,
        CancellationToken cancellationToken,
        string? preferredGameId = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(libraryGameIds);
        _catalog = catalog;
        _libraryGameIds = libraryGameIds.ToArray();
        _preferredGameId = preferredGameId;
        var assessmentGameId = _preferredGameId;
        var generation = ++_generation;
        ModAssessment? assessment = null;
        try
        {
            assessment = await Task.Run(
                () => _assessor.Assess(catalog, _libraryGameIds, Installed, assessmentGameId),
                cancellationToken);
        }
#pragma warning disable CA1031 // A failed assessment blocks every mod instead of crashing the launcher.
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            _logger.LogError("Assessing mods failed unexpectedly with {ExceptionType}", exception.GetType().FullName);
        }

        if (generation != _generation)
        {
            return;
        }

        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var mod in catalog.Mods)
        {
            names.TryAdd(mod.Id, mod.DisplayName);
        }

        _modNames = names;
        Publish(assessment, assessment is null ? ModStatusState.Unavailable : ModStatusState.Ready);
    }

    /// <summary>Reloads installed state after an install or uninstall, then reassesses the loaded catalog.</summary>
    public async Task RefreshInstalledStateAsync(CancellationToken cancellationToken)
    {
        var generation = ++_generation;
        InstalledModsSnapshot installed;
        try
        {
            installed = _installedMods is null
                ? InstalledModsSnapshot.Empty
                : await Task.Run(_installedMods.GetSnapshot, cancellationToken);
        }
        catch (Exception exception) when (exception is SqliteException or IOException
            or UnauthorizedAccessException or InvalidDataException or FormatException or InvalidOperationException)
        {
            _logger.LogError("Refreshing installed-mod records failed with {ExceptionType}", exception.GetType().FullName);
            installed = new InstalledModsSnapshot([], IsDevelopmentPreview: false, IsAvailable: false);
        }

        if (generation != _generation)
        {
            return;
        }

        Installed = installed;
        if (_catalog is { } catalog)
        {
            await AssessAsync(catalog, _libraryGameIds, cancellationToken, _preferredGameId);
        }
        else
        {
            _generation++;
            Publish(Assessment, State);
        }
    }

    /// <summary>
    /// Shows that a check is under way and drops any pass in flight. An existing assessment stays in
    /// use until the check publishes its result.
    /// </summary>
    public void MarkChecking()
    {
        _generation++;
        if (State != ModStatusState.Checking)
        {
            Publish(Assessment, ModStatusState.Checking);
        }
    }

    /// <summary>Records that no catalog is available, which blocks every mod and ends any pass in flight.</summary>
    public void MarkCatalogUnavailable()
    {
        _generation++;
        if (Assessment is not null || State != ModStatusState.Unavailable)
        {
            _modNames = new Dictionary<string, string>(StringComparer.Ordinal);
            Publish(null, ModStatusState.Unavailable);
        }
    }

    public void SetCanCheckForUpdates(bool value)
    {
        if (_canCheckForUpdates == value)
        {
            return;
        }

        _canCheckForUpdates = value;
        CheckAvailabilityChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Publish(ModAssessment? assessment, ModStatusState state)
    {
        Assessment = assessment;
        State = state;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
