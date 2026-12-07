using System.Security.Cryptography;
using Launcher.Catalog;
using Launcher.Core.Catalog;
using Launcher.Core.Downloads;
using Launcher.Core.Installations;
using Launcher.Core.Mods;
using Launcher.Core.Profiles;
using Launcher.Infrastructure.Catalog;

namespace Launcher.Infrastructure.Tests.Profiles;

/// <summary>
/// Owner decision D4 with the real <see cref="CatalogService"/>: a profile switch that installs and
/// finds no catalog in the session loads it through the service, with the same download, signature
/// verification and trust roots as Browse Mods. The catalog server is an in-process stub (no
/// network); the game, the records and the installer are scripted and never changed.
/// </summary>
public sealed class ProfileSwitchCatalogLoadTests : IDisposable
{
    private const string KeyId = "cryo-test-1";
    private static readonly Uri CatalogUri = new("https://catalog.example.test/private-path/catalog.json");
    private static readonly DateTimeOffset Start = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "uml-switch-catalog-load-never-created");

    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly ECDsa _impostor = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] _catalog = TestFixtures.CatalogBytes();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _key.Dispose();
        _impostor.Dispose();
    }

    /// <summary>
    /// A signature that does not verify (another key, expired, missing while signatures are
    /// required) gives no signed catalog, so the switch is refused before anything: no check, no
    /// download, no switch record, no transaction.
    /// </summary>
    [Theory]
    [InlineData("impostor")]
    [InlineData("expired")]
    [InlineData("malformed")]
    [InlineData("offline")]
    public async Task ASwitchWhoseCatalogDoesNotVerifyIsRefusedAndChangesNothing(string variant)
    {
        var (gameId, target) = ListedRelease();
        var signature = variant switch
        {
            "impostor" => CatalogSignatures.Sign(_catalog, KeyId, _impostor, Start, Start.AddDays(90)),
            "expired" => CatalogSignatures.Sign(_catalog, KeyId, _key, Start.AddDays(-30), Start.AddDays(-1)),
            "malformed" => "{}"u8.ToArray(),
            _ => null
        };
        using var world = new World(this, gameId, signature, offline: variant == "offline");

        var plan = await world.Switch.PlanAsync(world.Request(target), Token);
        var result = await world.Switch.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchAvailability.SignedCatalogRequired, plan.Availability);
        var load = Assert.IsType<CatalogLoadResult>(plan.CatalogLoad);
        Assert.Equal(CatalogLoadStatus.Failed, load.Status);
        Assert.Equal(variant == "offline" ? CatalogFailureKind.Network : CatalogFailureKind.SignatureInvalid, load.Failure);
        Assert.False(load.Trust.GrantsInstallAuthority());
        Assert.Equal(ProfileSwitchOutcome.NotOffered, result.Outcome);
        Assert.Equal(0, world.Mods.Calls);
        Assert.Equal(0, world.Downloads.Enqueued);
        Assert.Equal(0, world.Store.Writes);
        Assert.True(world.Handler.Requests.Count > 0);
        Assert.All(world.Handler.Requests, request => Assert.Equal(CatalogUri.Host, request.Uri.Host));
    }

    /// <summary>
    /// The same switch with a catalog the trusted key signed: the switch loads it, the release is
    /// listed exactly, and the plan offers the switch with the package to download.
    /// </summary>
    [Fact]
    public async Task ASwitchLoadsAndVerifiesTheSignedCatalogItselfAndThenPlans()
    {
        var (gameId, target) = ListedRelease();
        using var world = new World(this, gameId, CatalogSignatures.Sign(_catalog, KeyId, _key, Start, Start.AddDays(90)), offline: false);
        Assert.Null(world.Catalog.LoadedResult);

        var plan = await world.Switch.PlanAsync(world.Request(target), Token);

        Assert.Equal(ProfileSwitchAvailability.Available, plan.Availability);
        Assert.Equal(CatalogTrust.Signed, world.Catalog.LoadedResult!.Trust);
        Assert.Equal(target.ModId, Assert.Single(plan.Downloads).ModId);
        Assert.Equal(0, world.Store.Writes);
        Assert.Equal(0, world.Mods.Calls);
    }

    /// <summary>A mod of the fixture catalog with the first game it supports and one of its releases as a profile entry.</summary>
    private static (string GameId, ProfileEntry Entry) ListedRelease()
    {
        var mod = TestFixtures.Catalog.Mods.First(candidate => candidate.SupportedGameIds.Count > 0 && candidate.Releases.Count > 0);
        var release = mod.Releases[0];
        return (mod.SupportedGameIds[0], new ProfileEntry(mod.Id, release.Version.ToString(), release.PackageSha256));
    }

    private sealed class World : IDisposable
    {
        private readonly string _gameId;

        public World(ProfileSwitchCatalogLoadTests owner, string gameId, byte[]? signature, bool offline)
        {
            _gameId = gameId;
            Handler = new StubHttpHandler((request, _) =>
            {
                if (offline)
                {
                    throw new HttpRequestException("The stub server is offline.");
                }

                return request.RequestUri!.AbsolutePath.EndsWith(".sig", StringComparison.Ordinal)
                    ? signature is null ? StubResponses.Status(404) : StubResponses.Ok(signature)
                    : StubResponses.Ok(owner._catalog);
            });
            Http = new HttpClientHarness(Handler, timeProvider: new ManualTimeProvider(Start));
            Catalog = new CatalogService(
                CatalogSourceConfiguration.Remote(
                    CatalogUri,
                    CatalogSignaturePolicy.Optional,
                    [new CatalogSigningKey(KeyId, owner._key.ExportSubjectPublicKeyInfo())]),
                Http.Client,
                new InMemoryCatalogCache(),
                new RecordingLogger<CatalogService>(),
                new ManualTimeProvider(Start),
                new InMemoryCatalogRevisionStore());
            Switch = new ProfileSwitchService(
                new NoVerification(),
                Mods,
                Catalog,
                Downloads,
                new NoRecords(gameId),
                new ModEligibilityEvaluator(new PresentGames()),
                Store);
        }

        public StubHttpHandler Handler { get; }

        public HttpClientHarness Http { get; }

        public CatalogService Catalog { get; }

        public CountingMods Mods { get; } = new();

        public EmptyDownloads Downloads { get; } = new();

        public UntouchedStore Store { get; } = new();

        public ProfileSwitchService Switch { get; }

        public ProfileSwitchRequest Request(params ProfileEntry[] target) =>
            new(_gameId, Root, ProfileSwitchOrigin.Profile, "7f0c9b0e-0f4a-4d5e-9a51-3b9e3c7a1d20", "Run", target);

        public void Dispose()
        {
            Catalog.Dispose();
            Http.Dispose();
        }
    }

    /// <summary>Nothing is installed, so nothing is verified.</summary>
    private sealed class NoVerification : IInstallationVerificationService
    {
        public bool SupportsGame(string gameId) => true;

        public Task<InstallationVerificationReport> VerifyModAsync(ModVerificationCommand command, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Nothing is installed in this test.");

        public Task<InstallationVerificationReport> VerifyLoaderAsync(string gameId, string gameRootPath, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Nothing is installed in this test.");
    }

    private sealed class NoRecords(string gameId) : IInstalledReleasesSource
    {
        public InstalledReleasesSnapshot GetReleases() => new(true, [new GameReleases(gameId, Root, [])]);
    }

    private sealed class PresentGames : IRequiredGameDetector
    {
        public RequiredGameStatus Check(string gameId) => new(gameId, gameId, RequiredGameState.Present);
    }

    /// <summary>Counts every call that could change or check the game; the tests expect none.</summary>
    private sealed class CountingMods : IModInstallationService
    {
        public event EventHandler? InstalledStateChanged
        {
            add { }
            remove { }
        }

        public int Calls { get; private set; }

        public bool SupportsGame(string gameId) => true;

        public Task<InstallationResult> InstallAsync(ModInstallCommand command, CancellationToken cancellationToken) => Count();

        public Task<InstallationResult> UninstallAsync(ModUninstallCommand command, CancellationToken cancellationToken) => Count();

        public Task<InstallationResult> CheckBatchAsync(ModBatchCommand command, CancellationToken cancellationToken) => Count();

        public Task<InstallationResult> ApplyBatchAsync(ModBatchCommand command, CancellationToken cancellationToken) => Count();

        private Task<InstallationResult> Count()
        {
            Calls++;
            return Task.FromResult(new InstallationResult(InstallationOutcome.Rejected, "Not in this test."));
        }
    }

    private sealed class EmptyDownloads : IDownloadQueue
    {
        public event EventHandler<DownloadQueueChangedEventArgs>? Changed
        {
            add { }
            remove { }
        }

        public int Enqueued { get; private set; }

        public IReadOnlyList<DownloadSnapshot> GetItems() => [];

        public DownloadSnapshot Enqueue(PackageDownloadRequest request, string displayName)
        {
            Enqueued++;
            throw new InvalidOperationException("Nothing is downloaded in this test.");
        }

        public bool Cancel(Guid id) => false;

        public bool Retry(Guid id) => false;

        public bool Remove(Guid id) => false;
    }

    /// <summary>A profiles store that counts every write; the tests expect none (no switch record).</summary>
    private sealed class UntouchedStore : IModProfileStore
    {
        public int Writes { get; private set; }

        public ProfileStoreSnapshot Load(string gameId) => new(ProfileStoreState.Available, [], [], 0, null, false);

        public ProfileWriteResult Create(string gameId, string name, IReadOnlyList<ProfileEntry> entries) => Write();

        public ProfileWriteResult Rename(string profileId, long expectedRevision, string name) => Write();

        public ProfileWriteResult ReplaceEntries(string profileId, long expectedRevision, IReadOnlyList<ProfileEntry> entries) => Write();

        public ProfileWriteResult Delete(string profileId, long? expectedRevision) => Write();

        public void BeginSwitch(ProfileSwitchRecord record, IReadOnlyDictionary<string, string>? modNames = null) => Write();

        public void RememberModNames(string gameId, IReadOnlyDictionary<string, string> modNames) => Write();

        public void UpdateSwitch(string switchId, ProfileSwitchState state, int stepsDone, string? lastOutcome) => Write();

        public bool CloseOpenSwitches(string gameId, ProfileSwitchState state)
        {
            Write();
            return false;
        }

        public IDisposable? TryAcquireSwitchLock(string gameId) => new Released();

        public bool IsSwitchRunningElsewhere(string gameId) => false;

        public bool ResetUnreadable()
        {
            Write();
            return false;
        }

        private ProfileWriteResult Write()
        {
            Writes++;
            return new ProfileWriteResult(ProfileWriteOutcome.StoreUnavailable);
        }

        private sealed class Released : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }
}
