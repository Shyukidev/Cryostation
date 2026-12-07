using Launcher.Core.Catalog;
using Launcher.Core.Downloads;
using Launcher.Core.Installations;
using Launcher.Core.Mods;
using Launcher.Core.Profiles;

namespace Launcher.Core.Tests.Profiles;

/// <summary>
/// A scripted world for switch tests: records that the scripted install and uninstall change as
/// the real ones would, a signed catalog, a download list, verification results per mod and an
/// in-memory profiles store. No file is touched; the folder named here does not exist.
/// </summary>
internal sealed class SwitchWorld
{
    public const string Game = "inscryption";

    public static readonly string Root = Path.Combine(Path.GetTempPath(), "cryostation-profile-fixture-not-created");

    public SwitchWorld()
    {
        Releases = new ScriptedReleases(this);
        Mods = new ScriptedMods(this);
        Verification = new ScriptedVerification(this);
        Store = new MemoryProfileStore(this);
    }

    public List<string> Calls { get; } = [];

    /// <summary>What the ownership records list for the game, by mod ID.</summary>
    public Dictionary<string, ProfileEntry> Recorded { get; } = new(StringComparer.Ordinal);

    public ScriptedReleases Releases { get; }

    public ScriptedMods Mods { get; }

    public ScriptedVerification Verification { get; }

    public ScriptedCatalog Catalog { get; } = new();

    public ScriptedQueue Queue { get; } = new();

    public MemoryProfileStore Store { get; }

    public RequiredGameState RequiredGame { get; set; } = RequiredGameState.Present;

    public ProfileSwitchService Service => new(
        Verification,
        Mods,
        Catalog,
        Queue,
        Releases,
        new ModEligibilityEvaluator(new FixedDetector(this)),
        Store)
    {
        BusyAttempts = 3,
        BusyDelay = TimeSpan.FromMilliseconds(1),
        LockAttempts = 2,
        LockDelay = TimeSpan.FromMilliseconds(1)
    };

    public static string Hash(string modId, string version, int variant = 0) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{modId}@{version}#{variant}")));

    public static ProfileEntry Entry(string modId, string version, int variant = 0) => new(modId, version, Hash(modId, version, variant));

    /// <summary>Records the entry as installed, lists its release in the catalog and as a completed download.</summary>
    public ProfileEntry Install(string modId, string version, int variant = 0)
    {
        var entry = Entry(modId, version, variant);
        Recorded[modId] = entry;
        List(entry);
        return entry;
    }

    /// <summary>Lists the release in the signed catalog and, unless told otherwise, as a completed download.</summary>
    public ModRelease List(ProfileEntry entry, bool downloaded = true, IReadOnlyList<string>? requiredGames = null)
    {
        var release = Catalog.Add(entry, requiredGames);
        if (downloaded)
        {
            Queue.AddCompleted(PackageDownloadRequest.FromRelease(entry.ModId, release));
        }

        return release;
    }

    public ProfileSwitchRequest Request(params ProfileEntry[] target) =>
        new(Game, Root, ProfileSwitchOrigin.Profile, "7f0c9b0e-0f4a-4d5e-9a51-3b9e3c7a1d20", "Challenge run", target);

    internal sealed class ScriptedReleases(SwitchWorld world) : IInstalledReleasesSource
    {
        public bool Available { get; set; } = true;

        public string RootPath { get; set; } = Root;

        public int Reads { get; private set; }

        public InstalledReleasesSnapshot GetReleases()
        {
            Reads++;
            return Available
                ? new InstalledReleasesSnapshot(true, [new GameReleases(Game, RootPath, world.Recorded.Values
                    .Select(entry => new InstalledRelease(entry.ModId, entry.Version, entry.PackageSha256)).ToList())])
                : InstalledReleasesSnapshot.Unavailable;
        }
    }

    internal sealed class ScriptedVerification(SwitchWorld world) : IInstallationVerificationService
    {
        /// <summary>A report per mod; a recorded mod without one is intact.</summary>
        public Dictionary<string, Func<InstallationVerificationReport>> Reports { get; } = new(StringComparer.Ordinal);

        /// <summary>Reports for the final check, after the switch's transaction ran.</summary>
        public Dictionary<string, InstallationVerificationReport> After { get; } = new(StringComparer.Ordinal);

        public bool SupportsGame(string gameId) => gameId == Game;

        public Task<InstallationVerificationReport> VerifyModAsync(ModVerificationCommand command, CancellationToken cancellationToken)
        {
            world.Calls.Add("verify:" + command.ModId);
            if (world.Calls.Contains("apply:batch") && After.TryGetValue(command.ModId, out var after))
            {
                return Task.FromResult(after);
            }

            if (Reports.TryGetValue(command.ModId, out var report))
            {
                return Task.FromResult(report());
            }

            return Task.FromResult(world.Recorded.TryGetValue(command.ModId, out var entry)
                ? Intact(entry)
                : InstallationVerificationReport.WithoutComparison(VerificationStatus.NotInstalled));
        }

        public Task<InstallationVerificationReport> VerifyLoaderAsync(string gameId, string gameRootPath, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A profile switch never verifies the loader.");

        public static InstallationVerificationReport Intact(ProfileEntry entry) => new(
            VerificationStatus.Intact,
            entry.Version,
            entry.PackageSha256,
            new VerificationCounts(2, 0, 0, 0),
            new VerificationCounts(1, 0, 0, 0),
            VerificationCounts.None,
            []);

        public static InstallationVerificationReport Damaged(ProfileEntry entry, VerifiedItemState state, string path) => new(
            VerificationStatus.Damaged,
            entry.Version,
            entry.PackageSha256,
            new VerificationCounts(1, state == VerifiedItemState.Modified ? 1 : 0, state == VerifiedItemState.Missing ? 1 : 0, 0),
            new VerificationCounts(1, 0, 0, 0),
            VerificationCounts.None,
            [new VerificationFinding(VerifiedItemKind.File, path, state, VerificationDetail.None)]);
    }

    /// <summary>
    /// The batch transaction as the real one behaves for the records: the advance check and the
    /// transaction refuse a removal or change whose recorded release is not the confirmed one, and
    /// an addition of a recorded mod, with <see cref="InstallationOutcome.PlanChanged"/>; a
    /// committed transaction changes every entry's record at once. The single-mod operations are
    /// never used by a switch and fail the test.
    /// </summary>
    internal sealed class ScriptedMods(SwitchWorld world) : IModInstallationService
    {
        public event EventHandler? InstalledStateChanged
        {
            add { }
            remove { }
        }

        public List<(ModBatchCommand Command, CancellationToken Token)> Checks { get; } = [];

        public List<(ModBatchCommand Command, CancellationToken Token)> Batches { get; } = [];

        /// <summary>A scripted answer for the advance check; the default checks the records and passes.</summary>
        public InstallationResult? CheckResult { get; set; }

        /// <summary>Answers for the transaction, used in order before it commits.</summary>
        public Queue<InstallationResult> BatchResults { get; } = new();

        public Exception? BatchFailure { get; set; }

        /// <summary>Runs after the advance check, before anything is recorded.</summary>
        public Action? AfterCheck { get; set; }

        /// <summary>Runs after a committed transaction.</summary>
        public Action? AfterBatch { get; set; }

        public bool SupportsGame(string gameId) => gameId == Game;

        public Task<InstallationResult> CheckBatchAsync(ModBatchCommand command, CancellationToken cancellationToken)
        {
            world.Calls.Add("check:batch");
            Checks.Add((command, cancellationToken));
            var result = CheckResult ?? Stale(command) ?? new InstallationResult(InstallationOutcome.Succeeded, "The batch can proceed.");
            AfterCheck?.Invoke();
            return Task.FromResult(result);
        }

        public Task<InstallationResult> ApplyBatchAsync(ModBatchCommand command, CancellationToken cancellationToken)
        {
            world.Calls.Add("apply:batch");
            Batches.Add((command, cancellationToken));
            if (BatchFailure is not null)
            {
                return Task.FromException<InstallationResult>(BatchFailure);
            }

            if (BatchResults.Count > 0)
            {
                return Task.FromResult(BatchResults.Dequeue());
            }

            if (Stale(command) is { } stale)
            {
                return Task.FromResult(stale);
            }

            foreach (var entry in command.Entries)
            {
                if (entry.Role == ModBatchEntryRole.Remove)
                {
                    world.Recorded.Remove(entry.ModId);
                    continue;
                }

                var download = world.Queue.GetItems().Single(item => item.Id == entry.DownloadId);
                world.Recorded[entry.ModId] = new ProfileEntry(entry.ModId, entry.Version!, download.Request.PackageSha256);
            }

            AfterBatch?.Invoke();
            return Task.FromResult(new InstallationResult(InstallationOutcome.Succeeded, "Committed.", InstallationTransactionKind.Batch));
        }

        public Task<InstallationResult> CheckInstallAsync(ModInstallCommand command, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A profile switch never uses the single-mod advance check.");

        public Task<InstallationResult> InstallAsync(ModInstallCommand command, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A profile switch never uses the single-mod install.");

        public Task<InstallationResult> UninstallAsync(ModUninstallCommand command, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A profile switch never uses the single-mod uninstall.");

        private InstallationResult? Stale(ModBatchCommand command)
        {
            foreach (var entry in command.Entries)
            {
                var recorded = world.Recorded.GetValueOrDefault(entry.ModId);
                var matches = entry.Role == ModBatchEntryRole.Install
                    ? recorded is null
                    : recorded is not null && recorded.Version == entry.ExpectedVersion && recorded.PackageSha256 == entry.ExpectedPackageSha256;
                if (!matches)
                {
                    return new InstallationResult(InstallationOutcome.PlanChanged, "The records changed.");
                }
            }

            return null;
        }
    }

    internal sealed class ScriptedCatalog : ICatalogService
    {
        private readonly List<CatalogMod> _mods = [];

        public CatalogTrust Trust { get; set; } = CatalogTrust.Signed;

        public bool Loaded { get; set; } = true;

        public long Revision { get; set; } = 7;

        public int LoadCalls { get; private set; }

        public CatalogSourceInfo Source { get; } = new(CatalogSourceKind.Remote, "catalog.example.test");

        public CatalogSnapshot Snapshot => new(1, Revision, DateTimeOffset.UnixEpoch, [], _mods);

        /// <summary>
        /// What <see cref="LoadAsync"/> gives; by default the signed snapshot. The result is then the
        /// session's loaded result, as the real catalog service keeps it.
        /// </summary>
        public Func<CatalogLoadResult>? OnLoad { get; set; }

        private CatalogLoadResult? _loadedByLoad;

        public CatalogLoadResult? LoadedResult => _loadedByLoad ?? (Loaded ? CatalogLoadResult.Loaded(Snapshot, DateTimeOffset.UnixEpoch, Trust) : null);

        public ModRelease Add(ProfileEntry entry, IReadOnlyList<string>? requiredGames)
        {
            var release = new ModRelease(
                SemanticVersion.Parse(entry.Version),
                DateTimeOffset.UnixEpoch,
                new Uri($"https://catalog.example.test/packages/{entry.ModId}-{entry.Version}-{entry.PackageSha256[..8]}.umod"),
                entry.PackageSha256,
                2048,
                string.Empty,
                [new GameCompatibility(Game, CompatibilityStatus.Verified, VersionConstraint.Any)],
                [],
                requiredGames);
            var index = _mods.FindIndex(mod => mod.Id == entry.ModId);
            if (index < 0)
            {
                _mods.Add(new CatalogMod(entry.ModId, "Mod " + entry.ModId, "A test mod.", "Test", [Game], release.Version, [release]));
            }
            else
            {
                var mod = _mods[index];
                var releases = mod.Releases.Where(existing => existing.Version.ToString() != entry.Version).Append(release).ToList();
                _mods[index] = mod with { Releases = releases };
            }

            return release;
        }

        public void Remove(string modId) => _mods.RemoveAll(mod => mod.Id == modId);

        public List<bool> Refreshes { get; } = [];

        public Task<CatalogLoadResult> LoadAsync(bool refresh, CancellationToken cancellationToken)
        {
            LoadCalls++;
            Refreshes.Add(refresh);
            var result = OnLoad is { } load ? load() : CatalogLoadResult.Loaded(Snapshot, DateTimeOffset.UnixEpoch, Trust);
            _loadedByLoad = result;
            return Task.FromResult(result);
        }
    }

    internal sealed class ScriptedQueue : IDownloadQueue
    {
        private readonly List<DownloadSnapshot> _items = [];

        public event EventHandler<DownloadQueueChangedEventArgs>? Changed;

        /// <summary>When true, a queued download finishes successfully; otherwise it fails.</summary>
        public bool Succeeds { get; set; } = true;

        /// <summary>Runs when a download is queued, before it finishes.</summary>
        public Action? OnEnqueue { get; set; }

        public int EnqueueCalls { get; private set; }

        public DownloadSnapshot AddCompleted(PackageDownloadRequest request)
        {
            var item = new DownloadSnapshot(
                Guid.NewGuid(), request, request.ModId, DownloadState.Completed, request.PackageSizeBytes, request.PackageSizeBytes,
                DownloadFailureKind.None, FromCache: true, Path.Combine(Root, "cache", request.PackageSha256 + ".umod"));
            _items.RemoveAll(existing => existing.Request == request);
            _items.Add(item);
            return item;
        }

        public IReadOnlyList<DownloadSnapshot> GetItems() => [.. _items];

        public DownloadSnapshot Enqueue(PackageDownloadRequest request, string displayName)
        {
            EnqueueCalls++;
            OnEnqueue?.Invoke();
            var queued = new DownloadSnapshot(
                Guid.NewGuid(), request, displayName, DownloadState.Downloading, 0, request.PackageSizeBytes,
                DownloadFailureKind.None, FromCache: false, PackagePath: null);
            _items.Add(queued);
            _ = Task.Run(() =>
            {
                var finished = Succeeds
                    ? queued with { State = DownloadState.Completed, BytesReceived = request.PackageSizeBytes, PackagePath = Path.Combine(Root, request.PackageSha256 + ".umod") }
                    : queued with { State = DownloadState.Failed, Failure = DownloadFailureKind.Network };
                lock (_items)
                {
                    _items[_items.FindIndex(item => item.Id == queued.Id)] = finished;
                }

                Changed?.Invoke(this, new DownloadQueueChangedEventArgs(finished, removed: false));
            });
            return queued;
        }

        public bool Cancel(Guid id) => false;

        public bool Retry(Guid id) => false;

        public bool Remove(Guid id) => false;
    }

    internal sealed class MemoryProfileStore(SwitchWorld world) : IModProfileStore
    {
        public List<ProfileSwitchRecord> Switches { get; } = [];

        /// <summary>The display names passed with each switch record, by record ID.</summary>
        public Dictionary<string, IReadOnlyDictionary<string, string>?> SwitchNames { get; } = new(StringComparer.Ordinal);

        public List<(string GameId, IReadOnlyDictionary<string, string> Names)> Remembered { get; } = [];

        public List<(string Id, ProfileSwitchState State, int Done, string? Outcome)> Updates { get; } = [];

        public bool LockHeldElsewhere { get; set; }

        public bool LockHeldHere { get; private set; }

        public Exception? BeginFailure { get; set; }

        /// <summary>Runs after the record was written, before the first step.</summary>
        public Action? AfterBegin { get; set; }

        /// <summary>The number of the update call that fails (1 = the first), or 0.</summary>
        public int FailUpdate { get; set; }

        public ProfileStoreSnapshot Load(string gameId) =>
            new(ProfileStoreState.Available, [], [], 0, Switches.LastOrDefault(record => record.IsOpen), false);

        public ProfileWriteResult Create(string gameId, string name, IReadOnlyList<ProfileEntry> entries) => throw new NotSupportedException();

        public ProfileWriteResult Rename(string profileId, long expectedRevision, string name) => throw new NotSupportedException();

        public ProfileWriteResult ReplaceEntries(string profileId, long expectedRevision, IReadOnlyList<ProfileEntry> entries) => throw new NotSupportedException();

        public ProfileWriteResult Delete(string profileId, long? expectedRevision) => throw new NotSupportedException();

        public void BeginSwitch(ProfileSwitchRecord record, IReadOnlyDictionary<string, string>? modNames = null)
        {
            world.Calls.Add("record:begin");
            if (BeginFailure is not null)
            {
                throw BeginFailure;
            }

            Switches.Add(record);
            SwitchNames[record.Id] = modNames;
            AfterBegin?.Invoke();
        }

        public void RememberModNames(string gameId, IReadOnlyDictionary<string, string> modNames) =>
            Remembered.Add((gameId, modNames));

        public void UpdateSwitch(string switchId, ProfileSwitchState state, int stepsDone, string? lastOutcome)
        {
            Updates.Add((switchId, state, stepsDone, lastOutcome));
            if (FailUpdate == Updates.Count)
            {
                throw new IOException("The profiles file cannot be written.");
            }

            var index = Switches.FindIndex(record => record.Id == switchId);
            Switches[index] = Switches[index] with { State = state, StepsDone = stepsDone, LastOutcome = lastOutcome };
        }

        public bool CloseOpenSwitches(string gameId, ProfileSwitchState state) => throw new NotSupportedException();

        public IDisposable? TryAcquireSwitchLock(string gameId)
        {
            if (LockHeldElsewhere || LockHeldHere)
            {
                return null;
            }

            LockHeldHere = true;
            return new Release(() => LockHeldHere = false);
        }

        public bool IsSwitchRunningElsewhere(string gameId) => LockHeldElsewhere;

        public bool ResetUnreadable() => false;

        private sealed class Release(Action release) : IDisposable
        {
            public void Dispose() => release();
        }
    }

    private sealed class FixedDetector(SwitchWorld world) : IRequiredGameDetector
    {
        public RequiredGameStatus Check(string gameId) => new(gameId, gameId, world.RequiredGame);
    }
}

/// <summary>Records progress reports, and runs an action on each.</summary>
internal sealed class ProgressRecorder(Action<ProfileSwitchProgress>? onReport = null) : IProgress<ProfileSwitchProgress>
{
    public List<ProfileSwitchProgress> Reports { get; } = [];

    public void Report(ProfileSwitchProgress value)
    {
        Reports.Add(value);
        onReport?.Invoke(value);
    }
}
