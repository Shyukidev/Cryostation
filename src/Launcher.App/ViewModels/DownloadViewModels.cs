using System.Collections.ObjectModel;
using System.Windows.Input;
using Avalonia.Threading;
using Launcher.App.Artwork;
using Launcher.App.Resources;
using Launcher.Core.Downloads;

namespace Launcher.App.ViewModels;

/// <summary>The Downloads page: packages downloaded and verified during this session.</summary>
public sealed class DownloadsScreenViewModel : PageScreenViewModel, IDisposable
{
    private readonly IDownloadQueue _queue;
    private readonly GameChangeGate? _gate;
    private readonly Dictionary<Guid, DownloadItemViewModel> _rows = [];
    private int _synchronizationPending;
    private bool _disposed;

    /// <param name="gate">
    /// While "Remove all mods" or a repair runs, a finished download is not removed from the
    /// list: a repair installs from the download it found before its uninstall.
    /// </param>
    public DownloadsScreenViewModel(NavigationPage page, IDownloadQueue queue, GameChangeGate? gate = null) : base(page)
    {
        ArgumentNullException.ThrowIfNull(queue);
        _queue = queue;
        _gate = gate;
        _queue.Changed += OnQueueChanged;
        foreach (var snapshot in _queue.GetItems())
        {
            AddRow(snapshot, null);
        }
    }

    /// <summary>Raised on the UI thread after rows are added, updated, or removed.</summary>
    public event EventHandler? StateChanged;

    public ObservableCollection<DownloadItemViewModel> Items { get; } = [];

    public bool HasItems => Items.Count > 0;

    /// <summary>Queues a release, or returns its existing row. Must be called on the UI thread.</summary>
    public DownloadItemViewModel Enqueue(PackageDownloadRequest request, string displayName, GameViewModel? game)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var snapshot = _queue.Enqueue(request, displayName);
        if (_rows.TryGetValue(snapshot.Id, out var row))
        {
            row.Apply(snapshot);
        }
        else
        {
            row = AddRow(snapshot, game);
        }

        RaiseStateChanged();
        return row;
    }

    public DownloadItemViewModel? Find(PackageDownloadRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Items.FirstOrDefault(item =>
            string.Equals(item.Request.ModId, request.ModId, StringComparison.Ordinal)
            && item.Request.Version == request.Version
            && string.Equals(item.Request.PackageSha256, request.PackageSha256, StringComparison.Ordinal));
    }

    /// <summary>"Remove all mods" or a repair started or ended: removing a download waits for it.</summary>
    internal void OnGameChangeGateChanged()
    {
        foreach (var row in Items)
        {
            row.RefreshRemoveAvailability();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _queue.Changed -= OnQueueChanged;
    }

    private void OnQueueChanged(object? sender, DownloadQueueChangedEventArgs args)
    {
        // The queue raises events on worker threads. One pending pass reads the latest state for all of them.
        if (Interlocked.Exchange(ref _synchronizationPending, 1) == 0)
        {
            Dispatcher.UIThread.Post(Synchronize);
        }
    }

    private void Synchronize()
    {
        Interlocked.Exchange(ref _synchronizationPending, 0);
        if (_disposed)
        {
            return;
        }

        var snapshots = _queue.GetItems();
        var present = new HashSet<Guid>();
        foreach (var snapshot in snapshots)
        {
            present.Add(snapshot.Id);
            if (_rows.TryGetValue(snapshot.Id, out var row))
            {
                row.Apply(snapshot);
            }
            else
            {
                AddRow(snapshot, null);
            }
        }

        for (var index = Items.Count - 1; index >= 0; index--)
        {
            var row = Items[index];
            if (!present.Contains(row.Id))
            {
                _rows.Remove(row.Id);
                Items.RemoveAt(index);
            }
        }

        RaiseStateChanged();
    }

    private DownloadItemViewModel AddRow(DownloadSnapshot snapshot, GameViewModel? game)
    {
        var row = new DownloadItemViewModel(snapshot, _queue, game, _gate);
        _rows.Add(snapshot.Id, row);
        Items.Add(row);
        return row;
    }

    private void RaiseStateChanged()
    {
        OnPropertyChanged(nameof(HasItems));
        StateChanged?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>One row on the Downloads page, backed by the queue's latest snapshot.</summary>
public sealed class DownloadItemViewModel : ObservableObject
{
    private static readonly string[] SnapshotProperties =
    [
        nameof(State), nameof(Failure), nameof(PackagePath), nameof(CanCancel), nameof(CanRetry),
        nameof(CanRemove), nameof(IsRemoveEnabled), nameof(ShowProgress), nameof(IsIndeterminate), nameof(ProgressPercent),
        nameof(StatusText), nameof(Tone), nameof(DetailText), nameof(HasFailure), nameof(FailureText)
    ];

    private readonly GameChangeGate? _gate;
    private DownloadSnapshot _snapshot;

    internal DownloadItemViewModel(DownloadSnapshot snapshot, IDownloadQueue queue, GameViewModel? game, GameChangeGate? gate = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(queue);
        _snapshot = snapshot;
        _gate = gate;
        Artwork = game?.Artwork ?? ArtworkDescriptor.Neutral;
        GameTitle = game?.Title;
        CancelCommand = new RelayCommand(() => queue.Cancel(Id));
        RetryCommand = new RelayCommand(() => queue.Retry(Id));
        RemoveCommand = new RelayCommand(() =>
        {
            // The button is disabled meanwhile; what counts is the gate at this moment.
            if (IsRemoveEnabled)
            {
                queue.Remove(Id);
            }
        });
    }

    public Guid Id => _snapshot.Id;
    public PackageDownloadRequest Request => _snapshot.Request;
    public DownloadState State => _snapshot.State;
    public DownloadFailureKind Failure => _snapshot.Failure;

    /// <summary>The verified package in the launcher's download cache, once completed.</summary>
    public string? PackagePath => _snapshot.PackagePath;

    public string Title => _snapshot.DisplayName;
    public ArtworkDescriptor Artwork { get; }
    public string? GameTitle { get; }

    public bool CanCancel => _snapshot.IsActive;
    public bool CanRetry => State is DownloadState.Failed or DownloadState.Cancelled;
    public bool CanRemove => !_snapshot.IsActive;

    /// <summary>False while "Remove all mods" or a repair runs; the button stays visible and says why.</summary>
    public bool IsRemoveEnabled => CanRemove && _gate is not { BlocksGameActions: true };

    public string RemoveHelp => _gate?.CurrentBlockedReason ?? AppStrings.DownloadRemoveHelp;
    public bool ShowProgress => State is DownloadState.Downloading or DownloadState.Verifying;
    public bool IsIndeterminate => State == DownloadState.Verifying || _snapshot.TotalBytes <= 0;

    public double ProgressPercent => _snapshot.TotalBytes > 0
        ? Math.Clamp(100.0 * _snapshot.BytesReceived / _snapshot.TotalBytes, 0, 100)
        : 0;

    public string StatusText => CatalogTexts.DownloadStateText(State);
    public StatusTone Tone => CatalogTexts.DownloadStateTone(State);

    public string DetailText
    {
        get
        {
            var parts = new List<string>(3) { AppStrings.Format(AppStrings.ModVersion, Request.Version.ToString()) };
            if (GameTitle is not null)
            {
                parts.Add(GameTitle);
            }

            parts.Add(State == DownloadState.Downloading && _snapshot.TotalBytes > 0
                ? AppStrings.Format(
                    AppStrings.DownloadProgress,
                    CatalogTexts.Size(_snapshot.BytesReceived),
                    CatalogTexts.Size(_snapshot.TotalBytes))
                : CatalogTexts.Size(Request.PackageSizeBytes));
            return string.Join(AppStrings.MetadataSeparator, parts);
        }
    }

    public bool HasFailure => State == DownloadState.Failed;
    public string FailureText => HasFailure ? CatalogTexts.DownloadFailureText(Failure) : string.Empty;

    public string CancelName => AppStrings.Format(AppStrings.DownloadCancelName, Title);
    public string RetryName => AppStrings.Format(AppStrings.DownloadRetryName, Title);
    public string RemoveName => AppStrings.Format(AppStrings.DownloadRemoveName, Title);

    public ICommand CancelCommand { get; }
    public ICommand RetryCommand { get; }
    public ICommand RemoveCommand { get; }

    internal void RefreshRemoveAvailability()
    {
        OnPropertyChanged(nameof(IsRemoveEnabled));
        OnPropertyChanged(nameof(RemoveHelp));
    }

    internal void Apply(DownloadSnapshot snapshot)
    {
        if (snapshot.Id != _snapshot.Id || snapshot == _snapshot)
        {
            return;
        }

        _snapshot = snapshot;
        foreach (var property in SnapshotProperties)
        {
            OnPropertyChanged(property);
        }
    }
}
