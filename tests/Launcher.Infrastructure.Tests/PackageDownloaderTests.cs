using Launcher.Catalog;
using Launcher.Core.Downloads;
using Launcher.Infrastructure.Catalog;
using Launcher.Infrastructure.Downloads;
using Launcher.Infrastructure.Http;

namespace Launcher.Infrastructure.Tests;

public sealed class PackageDownloaderTests
{
    private const string ModId = "fixture-sta-sample";
    private const string Version = "1.0.0";

    public static TheoryData<string> InvalidRequests => new()
    {
        "mod-id-with-space",
        "empty-mod-id",
        "traversal-mod-id",
        "missing-version",
        "http-url",
        "url-with-user-info",
        "relative-url",
        "missing-url",
        "uppercase-hash",
        "short-hash",
        "non-hex-hash",
        "missing-hash",
        "zero-size",
        "negative-size"
    };

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DownloadsVerifiesAndStoresAPackage()
    {
        using var harness = new DownloaderHarness();
        var request = TestFixtures.Request(ModId, Version);
        var size = request.PackageSizeBytes;
        var progress = new RecordingProgress<DownloadProgress>();

        var result = await harness.Downloader.DownloadAsync(request, progress, Token);

        Assert.Equal(PackageDownloadResult.Success(harness.PackagePath(request), fromCache: false), result);
        Assert.Equal(File.ReadAllBytes(TestFixtures.PackageFile(request)), File.ReadAllBytes(result.PackagePath!));
        DownloadProgress[] expected =
        [
            new(DownloadStage.Downloading, 0, size),
            new(DownloadStage.Downloading, size, size),
            new(DownloadStage.Verifying, size, size)
        ];
        Assert.Equal(expected, progress.Values);
        Assert.Empty(harness.StagingFiles());
        Assert.Equal(1, harness.Handler.Count);
        Assert.Contains(harness.Logger.Entries, entry => entry.Contains("Downloaded and verified", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UsesAVerifiedCachedPackageWithoutARequest()
    {
        using var harness = new DownloaderHarness();
        var request = TestFixtures.Request(ModId, Version);
        var size = request.PackageSizeBytes;
        harness.SeedPackage(request, File.ReadAllBytes(TestFixtures.PackageFile(request)));
        var progress = new RecordingProgress<DownloadProgress>();

        var result = await harness.Downloader.DownloadAsync(request, progress, Token);

        Assert.Equal(PackageDownloadResult.Success(harness.PackagePath(request), fromCache: true), result);
        DownloadProgress[] expected = [new(DownloadStage.Verifying, size, size)];
        Assert.Equal(expected, progress.Values);
        Assert.Equal(0, harness.Handler.Count);
        Assert.False(Directory.Exists(harness.Downloader.StagingDirectory));
    }

    [Theory]
    [InlineData("truncated", DownloadFailureKind.SizeMismatch)]
    [InlineData("altered", DownloadFailureKind.HashMismatch)]
    public async Task ReplacesADamagedCachedPackage(string damage, DownloadFailureKind detected)
    {
        using var harness = new DownloaderHarness();
        var request = TestFixtures.Request(ModId, Version);
        var package = File.ReadAllBytes(TestFixtures.PackageFile(request));
        var damaged = damage == "truncated" ? package[..^1] : [.. package[..^1], (byte)(package[^1] ^ 0xFF)];
        harness.SeedPackage(request, damaged);

        var result = await harness.Downloader.DownloadAsync(request, null, Token);

        Assert.Equal(PackageDownloadResult.Success(harness.PackagePath(request), fromCache: false), result);
        Assert.Equal(package, File.ReadAllBytes(result.PackagePath!));
        Assert.Equal(1, harness.Handler.Count);
        Assert.Contains(harness.Logger.Entries, entry => entry.Contains($"failed verification ({detected})", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("fixture-bad-checksum", DownloadFailureKind.HashMismatch)]
    [InlineData("fixture-bad-manifest", DownloadFailureKind.InvalidPackage)]
    [InlineData("fixture-missing-package", DownloadFailureKind.HttpStatus)]
    public async Task KeepsNothingFromAPackageThatFailsVerification(string modId, DownloadFailureKind expected)
    {
        using var harness = new DownloaderHarness();

        var result = await harness.Downloader.DownloadAsync(TestFixtures.Request(modId, Version), null, Token);

        Assert.Equal(PackageDownloadResult.Fail(expected), result);
        Assert.Empty(harness.StoredPackages());
        Assert.Empty(harness.StagingFiles());
        Assert.Equal(1, harness.Handler.Count);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task RejectsAPackageOfTheWrongSize(int difference)
    {
        using var harness = new DownloaderHarness();
        var request = TestFixtures.Request(ModId, Version);

        var result = await harness.Downloader.DownloadAsync(
            request with { PackageSizeBytes = request.PackageSizeBytes + difference },
            null,
            Token);

        Assert.Equal(PackageDownloadResult.Fail(DownloadFailureKind.SizeMismatch), result);
        Assert.Empty(harness.StoredPackages());
        Assert.Empty(harness.StagingFiles());
    }

    [Fact]
    public async Task ReportsANetworkFailureAfterRetrying()
    {
        using var harness = new DownloaderHarness(new StubHttpHandler((_, _) => throw new HttpRequestException("The network is unavailable.")));

        var result = await harness.Downloader.DownloadAsync(TestFixtures.Request(ModId, Version), null, Token);

        Assert.Equal(PackageDownloadResult.Fail(DownloadFailureKind.Network), result);
        Assert.Equal(harness.Http.Options.MaxAttempts, harness.Handler.Count);
        Assert.Empty(harness.StoredPackages());
        Assert.Empty(harness.StagingFiles());
    }

    [Fact]
    public async Task ReportsATimeoutWhenTheBodyStalls()
    {
        var request = TestFixtures.Request(ModId, Version);
        var package = File.ReadAllBytes(TestFixtures.PackageFile(request));
        using var harness = new DownloaderHarness(
            StubHttpHandler.Always(() => StubResponses.Body(new ScriptedBodyStream(package, 100, BodyEnding.Stall), package.Length)),
            options => options with { BodyInactivityTimeout = TimeSpan.FromMilliseconds(100) });

        var result = await harness.Downloader.DownloadAsync(request, null, Token);

        Assert.Equal(PackageDownloadResult.Fail(DownloadFailureKind.Timeout), result);
        Assert.Empty(harness.StoredPackages());
        Assert.Empty(harness.StagingFiles());
    }

    [Theory]
    [MemberData(nameof(InvalidRequests))]
    public async Task RejectsAnInvalidRequestBeforeAnyTransfer(string defect)
    {
        using var harness = new DownloaderHarness();
        var request = TestFixtures.Request(ModId, Version);
        var invalid = defect switch
        {
            "mod-id-with-space" => request with { ModId = "fixture sta-sample" },
            "empty-mod-id" => request with { ModId = string.Empty },
            "traversal-mod-id" => request with { ModId = "..\\..\\secret-mod" },
            "missing-version" => request with { Version = null! },
            "http-url" => request with { PackageUri = new Uri("http://fixtures.invalid/packages/secret-package.umod") },
            "url-with-user-info" => request with { PackageUri = new Uri("https://user:secret-password@fixtures.invalid/packages/x.umod") },
            "relative-url" => request with { PackageUri = new Uri("packages/secret-package.umod", UriKind.Relative) },
            "missing-url" => request with { PackageUri = null! },
            "uppercase-hash" => request with { PackageSha256 = request.PackageSha256.ToUpperInvariant() },
            "short-hash" => request with { PackageSha256 = request.PackageSha256[..63] },
            "non-hex-hash" => request with { PackageSha256 = "g" + request.PackageSha256[1..] },
            "missing-hash" => request with { PackageSha256 = null! },
            "zero-size" => request with { PackageSizeBytes = 0 },
            "negative-size" => request with { PackageSizeBytes = -1 },
            _ => throw new ArgumentOutOfRangeException(nameof(defect), defect, null)
        };

        var result = await harness.Downloader.DownloadAsync(invalid, null, Token);

        Assert.Equal(PackageDownloadResult.Fail(DownloadFailureKind.Unexpected), result);
        Assert.Equal(0, harness.Handler.Count);
        Assert.False(Directory.Exists(harness.DownloadsDirectory));
        var entry = Assert.Single(harness.Logger.Entries);
        Assert.Contains("Rejected a package download request", entry, StringComparison.Ordinal);
        harness.Logger.AssertNoEntryContains("secret", "fixture sta-sample");
    }

    [Fact]
    public async Task RejectsAPackageLargerThanTheLimitWithoutARequest()
    {
        using var harness = new DownloaderHarness();
        var request = TestFixtures.Request(ModId, Version);

        // At the limit the request is allowed; the server then reports a different size.
        var atLimit = await harness.Downloader.DownloadAsync(
            request with { PackageSizeBytes = PackageLimits.MaxPackageBytes },
            null,
            Token);
        var overLimit = await harness.Downloader.DownloadAsync(
            request with { PackageSizeBytes = PackageLimits.MaxPackageBytes + 1 },
            null,
            Token);

        Assert.Equal(PackageDownloadResult.Fail(DownloadFailureKind.SizeMismatch), atLimit);
        Assert.Equal(PackageDownloadResult.Fail(DownloadFailureKind.TooLarge), overLimit);
        Assert.Equal(1, harness.Handler.Count);
    }

    [Fact]
    public async Task RequiresARequest()
    {
        using var harness = new DownloaderHarness();

        await Assert.ThrowsAsync<ArgumentNullException>(() => harness.Downloader.DownloadAsync(null!, null, Token));
    }

    [Fact]
    public async Task DoesNothingWhenAlreadyCancelled()
    {
        using var harness = new DownloaderHarness();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => harness.Downloader.DownloadAsync(TestFixtures.Request(ModId, Version), null, cancellation.Token));

        Assert.Equal(0, harness.Handler.Count);
        Assert.False(Directory.Exists(harness.DownloadsDirectory));
    }

    [Fact]
    public async Task CancellingADownloadRemovesItsStagingFile()
    {
        var request = TestFixtures.Request(ModId, Version);
        var package = File.ReadAllBytes(TestFixtures.PackageFile(request));
        var body = new ScriptedBodyStream(package, 100, BodyEnding.Stall);
        using var harness = new DownloaderHarness(StubHttpHandler.Always(() => StubResponses.Body(body, package.Length)));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var download = harness.Downloader.DownloadAsync(request, null, cancellation.Token);
        await body.Stalled.WaitAsync(Token);
        var active = Assert.Single(harness.StagingFiles());
        Assert.EndsWith(PackageDownloader.StagingExtension, active, StringComparison.Ordinal);

        // An unfinished download in this session is not cleaned up underneath itself.
        Assert.Equal(0, harness.Downloader.CleanStaging());
        Assert.Single(harness.StagingFiles());
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        Assert.Empty(harness.StagingFiles());
        Assert.Empty(harness.StoredPackages());
        Assert.Contains(harness.Logger.Entries, entry => entry.Contains("Cancelled the download", StringComparison.Ordinal));
    }

    [Fact]
    public void CleaningAMissingStagingFolderDoesNothing()
    {
        using var harness = new DownloaderHarness();

        Assert.Equal(0, harness.Downloader.CleanStaging());
        Assert.False(Directory.Exists(harness.DownloadsDirectory));
    }

    [Fact]
    public void CleaningStagingRemovesOnlyUnusedPartialFiles()
    {
        using var harness = new DownloaderHarness();
        var staging = harness.Downloader.StagingDirectory;
        var nested = Path.Combine(staging, "folder.partial", "inner.partial");
        Directory.CreateDirectory(Path.GetDirectoryName(nested)!);
        File.WriteAllText(nested, "x");
        foreach (var name in new[] { "first.partial", "SECOND.PARTIAL", "keep.txt", "locked.partial" })
        {
            File.WriteAllText(Path.Combine(staging, name), "x");
        }

        int removed;
        using (new FileStream(Path.Combine(staging, "locked.partial"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            removed = harness.Downloader.CleanStaging();
        }

        Assert.Equal(2, removed);
        string[] remaining = ["folder.partial", "keep.txt", "locked.partial"];
        Assert.Equal(remaining, harness.StagingFiles());
        Assert.True(File.Exists(nested));
        Assert.Contains(harness.Logger.Entries, entry => entry.Contains("Removed 2 unfinished download(s)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReportsAStorageFailureWithoutARequest()
    {
        using var harness = new DownloaderHarness();
        Directory.CreateDirectory(harness.DownloadsDirectory);
        File.WriteAllText(harness.Downloader.PackagesDirectory, "a file where the packages folder belongs");

        var result = await harness.Downloader.DownloadAsync(TestFixtures.Request(ModId, Version), null, Token);

        Assert.Equal(PackageDownloadResult.Fail(DownloadFailureKind.Storage), result);
        Assert.Equal(0, harness.Handler.Count);
        Assert.Contains(harness.Logger.Entries, entry => entry.Contains("Could not store the package", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConcurrentDownloadsOfOnePackageShareOneTransfer()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var harness = new DownloaderHarness(holdFirst: release);
        var request = TestFixtures.Request(ModId, Version);

        var first = harness.Downloader.DownloadAsync(request, null, Token);
        var second = harness.Downloader.DownloadAsync(request, null, Token);
        await harness.Handler.FirstEntered.WaitAsync(Token);
        release.SetResult();
        var results = await Task.WhenAll(first, second);

        Assert.Equal(PackageDownloadResult.Success(harness.PackagePath(request), fromCache: false), results[0]);
        Assert.Equal(PackageDownloadResult.Success(harness.PackagePath(request), fromCache: true), results[1]);
        Assert.Equal(1, harness.Handler.Count);
    }

    [Fact]
    public async Task ReplacesACachedPackageThatIsALink()
    {
        using var harness = new DownloaderHarness();
        var request = TestFixtures.Request(ModId, Version);
        var package = File.ReadAllBytes(TestFixtures.PackageFile(request));
        var target = Path.Combine(harness.Root, "elsewhere.umod");
        File.WriteAllBytes(target, package);
        Directory.CreateDirectory(harness.Downloader.PackagesDirectory);
        var link = harness.PackagePath(request);
        if (!FileSystemLinks.TryCreateFileLink(link, target))
        {
            Assert.Skip("Creating a file symbolic link needs Developer Mode or administrator rights.");
        }

        var result = await harness.Downloader.DownloadAsync(request, null, Token);

        Assert.Equal(PackageDownloadResult.Success(link, fromCache: false), result);
        Assert.False(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint));
        Assert.Equal(package, File.ReadAllBytes(target));
        Assert.Equal(1, harness.Handler.Count);
        Assert.Contains(harness.Logger.Entries, entry => entry.Contains("failed verification (Storage)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LimitsProgressReportsWhileTheIntervalHasNotPassed()
    {
        var request = TestFixtures.Request(ModId, Version);
        var package = File.ReadAllBytes(TestFixtures.PackageFile(request));
        var size = request.PackageSizeBytes;
        using var harness = new DownloaderHarness(
            StubHttpHandler.Always(() => StubResponses.Body(new TrickleStream(package), package.Length)),
            clock: new SteppingClock(TimeSpan.Zero));
        var progress = new RecordingProgress<DownloadProgress>();

        var result = await harness.Downloader.DownloadAsync(request, progress, Token);

        Assert.True(result.Succeeded);
        DownloadProgress[] expected =
        [
            new(DownloadStage.Downloading, 0, size),
            new(DownloadStage.Downloading, size, size),
            new(DownloadStage.Verifying, size, size)
        ];
        Assert.Equal(expected, progress.Values);
    }

    [Fact]
    public async Task ReportsEveryReadOnceTheIntervalHasPassed()
    {
        var request = TestFixtures.Request(ModId, Version);
        var package = File.ReadAllBytes(TestFixtures.PackageFile(request));
        var size = request.PackageSizeBytes;
        using var harness = new DownloaderHarness(
            StubHttpHandler.Always(() => StubResponses.Body(new TrickleStream(package), package.Length)),
            clock: new SteppingClock(TimeSpan.FromMilliseconds(100)));
        var progress = new RecordingProgress<DownloadProgress>();

        var result = await harness.Downloader.DownloadAsync(request, progress, Token);

        Assert.True(result.Succeeded);
        DownloadProgress[] expected =
        [
            .. Enumerable.Range(0, package.Length + 1).Select(received => new DownloadProgress(DownloadStage.Downloading, received, size)),
            new(DownloadStage.Verifying, size, size)
        ];
        Assert.Equal(expected, progress.Values);
    }

    [Theory]
    [InlineData("downloads")]
    [InlineData("relative\\downloads")]
    [InlineData("\\downloads")]
    [InlineData("C:downloads")]
    [InlineData(" ")]
    public void RequiresAFullyQualifiedDownloadsDirectory(string directory)
    {
        using var http = new HttpClientHarness(StubHttpHandler.Always(() => StubResponses.Status(404)));

        Assert.Throws<ArgumentException>(() =>
            new PackageDownloader(directory, http.Client, new UmodPackageInspector(), new RecordingLogger<PackageDownloader>()));
    }

    [Fact]
    public void RequiresEveryDependency()
    {
        using var http = new HttpClientHarness(StubHttpHandler.Always(() => StubResponses.Status(404)));
        var directory = Path.Combine(Path.GetTempPath(), "downloads");
        var inspector = new UmodPackageInspector();
        var logger = new RecordingLogger<PackageDownloader>();

        Assert.Throws<ArgumentNullException>(() => new PackageDownloader(null!, http.Client, inspector, logger));
        Assert.Throws<ArgumentNullException>(() => new PackageDownloader(directory, null!, inspector, logger));
        Assert.Throws<ArgumentNullException>(() => new PackageDownloader(directory, http.Client, null!, logger));
        Assert.Throws<ArgumentNullException>(() => new PackageDownloader(directory, http.Client, inspector, null!));
    }

    private sealed class DownloaderHarness : IDisposable
    {
        private readonly TemporaryDirectory _temp = new();

        public DownloaderHarness(
            HttpMessageHandler? handler = null,
            Func<HttpTransferOptions, HttpTransferOptions>? configure = null,
            TimeProvider? clock = null,
            TaskCompletionSource? holdFirst = null)
        {
            Handler = new CountingHandler(handler ?? new FixtureCatalogHandler(TestFixtures.FixtureDirectory)) { HoldFirst = holdFirst };
            Http = new HttpClientHarness(Handler, configure);
            DownloadsDirectory = Path.Combine(_temp.Path, "downloads");
            Downloader = new PackageDownloader(DownloadsDirectory, Http.Client, new UmodPackageInspector(), Logger, clock);
        }

        public string Root => _temp.Path;

        public string DownloadsDirectory { get; }

        public CountingHandler Handler { get; }

        public HttpClientHarness Http { get; }

        public RecordingLogger<PackageDownloader> Logger { get; } = new();

        public PackageDownloader Downloader { get; }

        public string PackagePath(PackageDownloadRequest request) =>
            Path.Combine(Downloader.PackagesDirectory, request.PackageSha256 + PackageDownloader.PackageExtension);

        /// <summary>Places a file in the package cache, as an earlier session would have.</summary>
        public void SeedPackage(PackageDownloadRequest request, byte[] content)
        {
            Directory.CreateDirectory(Downloader.PackagesDirectory);
            File.WriteAllBytes(PackagePath(request), content);
        }

        public string[] StoredPackages() => Names(Downloader.PackagesDirectory);

        public string[] StagingFiles() => Names(Downloader.StagingDirectory);

        public void Dispose()
        {
            Http.Dispose();
            _temp.Dispose();
        }

        private static string[] Names(string directory) =>
            Directory.Exists(directory)
                ? [.. Directory.EnumerateFileSystemEntries(directory).Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal)]
                : [];
    }

    /// <summary>A response body that returns one byte per read.</summary>
    private sealed class TrickleStream(byte[] data) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty || _position == data.Length)
            {
                return 0;
            }

            buffer[0] = data[_position++];
            return 1;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A clock whose timestamp moves forward by <c>step</c> every time it is read.</summary>
    private sealed class SteppingClock(TimeSpan step) : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Add(ref _ticks, step.Ticks);
    }
}
