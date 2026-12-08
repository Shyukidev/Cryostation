using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using static Launcher.Catalog.Tests.JsonEdits;
using static Launcher.Catalog.Tests.PackageErrors;

namespace Launcher.Catalog.Tests;

public sealed class UmodPackageInspectorTests
{
    // Entry order in TestPackages.Build: umod.json, Sample.dll, readme.txt, empty.cfg.
    private const int SampleEntry = 1;
    private const int ReadmeEntry = 2;

    private static readonly Dictionary<string, (Func<byte[]> Build, string Message)> PreflightCases = new(StringComparer.Ordinal)
    {
        ["empty-file"] = (() => [], NotZip),
        ["shorter-than-an-end-record"] = (() => new byte[21], NotZip),
        ["random-bytes"] = (() => TestPackages.Content(4096), NotZip),
        ["truncated-end-record"] = (() => TestPackages.Build()[..^1], NotZip),
        ["trailing-byte"] = (() => [.. TestPackages.Build(), 0], NotZip),
        ["comment-length-past-the-end"] = (() => Patched(End16(ZipLayout.EndCommentLength, 1)), NotZip),
        ["zip64-entry-count"] = (
            () => Patched(End16(ZipLayout.EndEntriesOnDisk, ushort.MaxValue), End16(ZipLayout.EndEntries, ushort.MaxValue)),
            Zip64),
        ["zip64-directory-size"] = (() => Patched(End32(ZipLayout.EndDirectorySize, uint.MaxValue)), Zip64),
        ["zip64-directory-offset"] = (() => Patched(End32(ZipLayout.EndDirectoryOffset, uint.MaxValue)), Zip64),
        ["zip64-locator"] = (WithZip64Locator, Zip64),
        ["zip64-entry-compressed-size"] = (() => Patched(Central32(SampleEntry, ZipLayout.CentralCompressedSize, uint.MaxValue)), Zip64),
        ["zip64-entry-uncompressed-size"] = (() => Patched(Central32(SampleEntry, ZipLayout.CentralUncompressedSize, uint.MaxValue)), Zip64),
        ["zip64-entry-disk"] = (() => Patched(Central16(SampleEntry, ZipLayout.CentralDiskStart, ushort.MaxValue)), Zip64),
        ["zip64-entry-offset"] = (() => Patched(Central32(SampleEntry, ZipLayout.CentralLocalHeaderOffset, uint.MaxValue)), Zip64),
        ["zip64-before-multi-volume"] = (() => Patched(End16(ZipLayout.EndEntries, ushort.MaxValue)), Zip64),
        ["second-disk"] = (() => Patched(End16(ZipLayout.EndDisk, 1)), MultiVolume),
        ["directory-on-another-disk"] = (() => Patched(End16(ZipLayout.EndDirectoryDisk, 1)), MultiVolume),
        ["entry-counts-differ"] = (() => Patched(End16(ZipLayout.EndEntriesOnDisk, 3)), MultiVolume),
        ["entry-on-another-disk"] = (() => Patched(Central16(SampleEntry, ZipLayout.CentralDiskStart, 1)), MultiVolume),
        ["prepended-bytes"] = (() => [0, 0, 0, 0, .. TestPackages.Build()], Malformed),
        ["directory-size-too-small"] = (() => Patched(AddToEnd(ZipLayout.EndDirectorySize, -1)), Malformed),
        ["directory-starts-late"] = (
            () => Patched(AddToEnd(ZipLayout.EndDirectoryOffset, 1), AddToEnd(ZipLayout.EndDirectorySize, -1)),
            Malformed),
        ["fewer-entries-than-headers"] = (() => Patched(End16(ZipLayout.EndEntriesOnDisk, 3), End16(ZipLayout.EndEntries, 3)), Malformed),
        ["more-entries-than-headers"] = (() => Patched(End16(ZipLayout.EndEntriesOnDisk, 5), End16(ZipLayout.EndEntries, 5)), Malformed),
        ["header-signature"] = (() => Patched(Central32(SampleEntry, 0, 0x02014b51)), Malformed),
        ["name-past-the-directory"] = (() => Patched(Central16(3, ZipLayout.CentralNameLength, 18)), Malformed),
        ["oversized-directory"] = (OversizedDirectory, Malformed)
    };

    private static readonly Dictionary<string, (Func<byte[]> Build, PackageInspectionLimits? Limits, string Message)> EntryCases =
        new(StringComparer.Ordinal)
        {
            ["directory-entry"] = (() => Leading(new ZipItem("payload/", [])), null, DirectoryEntry),
            ["directory-name-before-attributes"] = (
                () => Leading(new ZipItem("payload/", []) { ExternalAttributes = 0x41ED0000 }), null, DirectoryEntry),
            ["unix-symbolic-link"] = (() => Leading(Item(attributes: 0xA1FF0000)), null, SpecialEntry),
            ["unix-directory"] = (() => Leading(Item(attributes: 0x41ED0000)), null, SpecialEntry),
            ["unix-fifo"] = (() => Leading(Item(attributes: 0x11A40000)), null, SpecialEntry),
            ["unix-character-device"] = (() => Leading(Item(attributes: 0x21A40000)), null, SpecialEntry),
            ["unix-block-device"] = (() => Leading(Item(attributes: 0x61A40000)), null, SpecialEntry),
            ["unix-socket"] = (() => Leading(Item(attributes: 0xC1ED0000)), null, SpecialEntry),
            ["dos-directory"] = (() => Leading(Item(attributes: 0x10)), null, SpecialEntry),
            ["dos-reparse-point"] = (() => Leading(Item(attributes: 0x420)), null, SpecialEntry),
            ["unix-file-with-dos-directory-bit"] = (() => Leading(Item(attributes: 0x81A40010)), null, SpecialEntry),
            ["special-before-encrypted"] = (() => Leading(Item(attributes: 0xA1FF0000) with { Flags = 1 }), null, SpecialEntry),
            ["encrypted"] = (() => Leading(Item() with { Flags = 1 }), null, Encrypted),
            ["encrypted-before-name"] = (() => Leading(Item("bad\\name.bin") with { Flags = 1 }), null, Encrypted),
            ["backslash"] = (() => Leading(Item("bad\\name.bin")), null, UnsafeName),
            ["parent-component"] = (() => Leading(Item("../escape.bin")), null, UnsafeName),
            ["absolute"] = (() => Leading(Item("/root.bin")), null, UnsafeName),
            ["drive-letter"] = (() => Leading(Item("C:/root.bin")), null, UnsafeName),
            ["device-name"] = (() => Leading(Item("payload/NUL.txt")), null, UnsafeName),
            ["non-ascii"] = (() => Leading(Item("payload/caf\u00E9.bin")), null, UnsafeName),
            ["invalid-utf8"] = (InvalidUtf8Name, null, UnsafeName),
            ["name-before-size"] = (() => Leading(Item("bad\\name.bin", length: 11)), new() { MaxEntryBytes = 10 }, UnsafeName),
            ["entry-too-large"] = (() => Leading(Item(length: 11)), new() { MaxEntryBytes = 10 }, EntryTooLarge(10)),
            ["size-before-ratio"] = (
                () => Leading(Zeros(64)),
                new() { MaxEntryBytes = 63, MaxCompressionRatio = 1, CompressionRatioThresholdBytes = 1 },
                EntryTooLarge(63)),
            ["compression-ratio"] = (
                () => Leading(Zeros(64)), new() { MaxCompressionRatio = 2, CompressionRatioThresholdBytes = 64 }, RatioTooHigh(2)),
            ["zero-compressed-size"] = (
                ZeroCompressedSize, new() { CompressionRatioThresholdBytes = 64 }, RatioTooHigh(PackageLimits.MaxCompressionRatio)),
            ["exact-duplicate"] = (() => TestPackages.Build(undeclared: [Item("payload/readme.txt")]), null, Duplicate),
            ["case-duplicate"] = (() => TestPackages.Build(undeclared: [Item("PAYLOAD/README.TXT")]), null, Duplicate),
            ["manifest-case-duplicate"] = (() => TestPackages.Build(undeclared: [Item("UMOD.JSON")]), null, Duplicate),
            ["header-before-duplicate"] = (
                () => TestPackages.Build(undeclared: [Item("PAYLOAD/README.TXT", attributes: 0xA1FF0000)]), null, SpecialEntry),
            ["duplicate-before-total"] = (
                () => TestPackages.Build(undeclared: [Item("PAYLOAD/README.TXT", length: 4096)]),
                new() { MaxTotalUncompressedBytes = 4096 },
                Duplicate)
        };

    private static readonly Dictionary<string, (Func<byte[]> Build, string Message)> ContentCases = new(StringComparer.Ordinal)
    {
        ["declared-file-missing"] = (() => TestPackages.Build(editManifest: Set("files.3", Declaration("payload/absent.bin", 1))), Missing),
        ["declared-source-differs-by-case"] = (() => TestPackages.Build(editManifest: Set("files.1.source", "payload/README.txt")), Missing),
        ["undeclared-file"] = (() => TestPackages.Build(undeclared: [Item()]), Undeclared),
        ["undeclared-nested-manifest"] = (() => TestPackages.Build(undeclared: [Item("payload/umod.json")]), Undeclared),
        ["missing-before-undeclared"] = (
            () => TestPackages.Build(editManifest: Set("files.3", Declaration("payload/absent.bin", 1)), undeclared: [Item()]),
            Missing),
        ["size-differs"] = (() => TestPackages.Build(editManifest: Set("files.1.sizeBytes", 16)), SizeDiffers),
        ["hash-differs"] = (() => TestPackages.Build(editManifest: Set("files.0.sha256", TestDocuments.HashA)), HashDiffers),
        ["empty-file-hash-differs"] = (() => TestPackages.Build(editManifest: Set("files.2.sha256", TestDocuments.HashA)), HashDiffers)
    };

    public static TheoryData<string> PreflightCaseNames => TestData.Names(PreflightCases.Keys);

    public static TheoryData<string> EntryCaseNames => TestData.Names(EntryCases.Keys);

    public static TheoryData<string> ContentCaseNames => TestData.Names(ContentCases.Keys);

    [Fact]
    public void Returns_the_validated_manifest_of_a_valid_package()
    {
        var payload = TestPackages.Payload();

        var manifest = Inspect(TestPackages.Build(payload));

        Assert.Equal(TestPackages.ModId, manifest.ModId);
        Assert.Equal(TestPackages.Version, manifest.Version.ToString());
        Assert.Equal(new UmodInstaller(UmodInstallerType.BepInExPlugin, null), manifest.Installer);
        Assert.Equal(
            payload.Select(item => new UmodFile(item.Name, "SampleMod/" + item.Name, item.Data.Length, TestPackages.Sha256(item.Data))),
            manifest.Files);
    }

    [Theory]
    [InlineData(ZipBuilder.Stored)]
    [InlineData(ZipBuilder.Deflate)]
    public void Accepts_a_stored_or_deflated_manifest(ushort method) =>
        Assert.Equal(3, Inspect(TestPackages.Build(manifestMethod: method)).Files.Count);

    [Fact]
    public void Accepts_the_manifest_after_the_payload()
    {
        var payload = TestPackages.Payload();

        var package = ZipBuilder.Build([.. payload, TestPackages.Manifest(TestPackages.ManifestFor(payload))]);

        Assert.Equal(3, Inspect(package).Files.Count);
    }

    [Fact]
    public void Accepts_entry_comments_and_the_longest_archive_comment()
    {
        var payload = TestPackages.Payload();
        payload[0] = payload[0] with { CentralComment = Encoding.ASCII.GetBytes(new string('c', 1000)) };

        var package = TestPackages.Build(payload, archiveComment: Encoding.ASCII.GetBytes(new string('z', ushort.MaxValue)));

        Assert.Equal(3, Inspect(package).Files.Count);
    }

    [Theory]
    [InlineData((ushort)0x0314, 0x81A40000u)]
    [InlineData((ushort)0x0314, 0x81ED0000u)]
    [InlineData((ushort)0x0014, 0x00000020u)]
    [InlineData((ushort)0x0014, 0x00000001u)]
    [InlineData((ushort)0x0014, 0x00000000u)]
    public void Accepts_regular_file_attributes(ushort versionMadeBy, uint attributes)
    {
        var payload = TestPackages.Payload()
            .Select(item => item with { VersionMadeBy = versionMadeBy, ExternalAttributes = attributes })
            .ToArray();

        Assert.Equal(3, Inspect(TestPackages.Build(payload)).Files.Count);
    }

    [Fact]
    public void Accepts_a_file_overlay_package()
    {
        var package = TestPackages.Build(
            editManifest: Set("installer", new JsonObject { ["type"] = "file-overlay", ["root"] = "managed-profile" }));

        Assert.Equal(new UmodInstaller(UmodInstallerType.FileOverlay, FileOverlayRoot.ManagedProfile), Inspect(package).Installer);
    }

    [Fact]
    public void Accepts_the_default_maximum_number_of_entries_and_rejects_one_more()
    {
        var payload = Enumerable.Range(0, PackageLimits.MaxEntries - 1)
            .Select(i => new ZipItem($"payload/f{i:D4}.bin", [(byte)i]) { Method = ZipBuilder.Stored })
            .ToArray();

        Assert.Equal(PackageLimits.MaxEntries - 1, Inspect(TestPackages.Build(payload)).Files.Count);
        AssertRejected(
            TestPackages.Build(payload, undeclared: [new ZipItem("payload/extra.bin", [1])]),
            TooManyEntries(PackageLimits.MaxEntries));
    }

    [Fact]
    public void Leaves_the_stream_open_and_reads_it_from_any_position()
    {
        var package = TestPackages.Build();
        using var stream = new MemoryStream(package, writable: false);
        var inspector = new UmodPackageInspector();

        stream.Position = package.Length / 2;
        inspector.Inspect(stream, TestPackages.ModId, TestPackages.Version, TestContext.Current.CancellationToken);
        stream.Position = package.Length;
        var manifest = inspector.Inspect(stream, TestPackages.ModId, TestPackages.Version, TestContext.Current.CancellationToken);

        Assert.Equal(3, manifest.Files.Count);
        Assert.True(stream.CanRead);
    }

    [Fact]
    public void Leaves_the_stream_open_after_rejecting_it()
    {
        using var stream = new MemoryStream(TestPackages.Build(), writable: false);

        Assert.Throws<PackageValidationException>(() => new UmodPackageInspector().Inspect(
            stream, "other-mod", TestPackages.Version, TestContext.Current.CancellationToken));

        Assert.True(stream.CanRead);
    }

    [Fact]
    public void Validates_its_arguments()
    {
        var inspector = new UmodPackageInspector();
        var token = TestContext.Current.CancellationToken;
        using var stream = new MemoryStream(TestPackages.Build(), writable: false);

        Assert.Equal("package", Assert.Throws<ArgumentNullException>(
            () => inspector.Inspect(null!, TestPackages.ModId, TestPackages.Version, token)).ParamName);
        Assert.Equal("expectedModId", Assert.Throws<ArgumentNullException>(
            () => inspector.Inspect(stream, null!, TestPackages.Version, token)).ParamName);
        Assert.Equal("expectedModId", Assert.Throws<ArgumentException>(
            () => inspector.Inspect(stream, "", TestPackages.Version, token)).ParamName);
        Assert.Equal("expectedVersion", Assert.Throws<ArgumentNullException>(
            () => inspector.Inspect(stream, TestPackages.ModId, null!, token)).ParamName);
        Assert.Equal("expectedVersion", Assert.Throws<ArgumentException>(
            () => inspector.Inspect(stream, TestPackages.ModId, "", token)).ParamName);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Rejects_a_stream_that_is_not_readable_and_seekable(bool canRead, bool canSeek)
    {
        using var stream = new RestrictedStream(TestPackages.Build(), canRead, canSeek);

        var error = Assert.Throws<ArgumentException>(() => new UmodPackageInspector().Inspect(
            stream, TestPackages.ModId, TestPackages.Version, TestContext.Current.CancellationToken));

        Assert.Equal("package", error.ParamName);
        Assert.StartsWith("The package stream must be readable and seekable.", error.Message, StringComparison.Ordinal);
    }

    // Sharp-edges L2: limits may be tightened but never raised above the defaults, nor set to zero.
    [Theory]
    [InlineData("package")]
    [InlineData("entries")]
    [InlineData("entry")]
    [InlineData("total")]
    [InlineData("ratio")]
    [InlineData("threshold")]
    [InlineData("manifest")]
    public void Refuses_limits_above_the_defaults_or_below_their_minimum(string limit)
    {
        var d = PackageInspectionLimits.Default;
        var (raised, zeroed) = limit switch
        {
            "package" => (d with { MaxPackageBytes = PackageLimits.MaxPackageBytes + 1 }, d with { MaxPackageBytes = 0 }),
            "entries" => (d with { MaxEntries = PackageLimits.MaxEntries + 1 }, d with { MaxEntries = 0 }),
            "entry" => (d with { MaxEntryBytes = PackageLimits.MaxEntryBytes + 1 }, d with { MaxEntryBytes = 0 }),
            "total" => (d with { MaxTotalUncompressedBytes = PackageLimits.MaxTotalUncompressedBytes + 1 }, d with { MaxTotalUncompressedBytes = 0 }),
            "ratio" => (d with { MaxCompressionRatio = PackageLimits.MaxCompressionRatio + 1 }, d with { MaxCompressionRatio = 0 }),
            "threshold" => (d with { CompressionRatioThresholdBytes = PackageLimits.CompressionRatioThresholdBytes + 1 }, d with { CompressionRatioThresholdBytes = -1 }),
            _ => (d with { MaxManifestBytes = PackageLimits.MaxManifestBytes + 1 }, d with { MaxManifestBytes = 0 })
        };

        Assert.Throws<ArgumentOutOfRangeException>(() => new UmodPackageInspector(raised));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UmodPackageInspector(zeroed));
        Assert.Throws<ArgumentNullException>(() => new UmodPackageInspector(null!));
        _ = new UmodPackageInspector(d);
        _ = new UmodPackageInspector(d with { CompressionRatioThresholdBytes = 0, MaxEntries = 1 });
    }

    [Fact]
    public void Enforces_the_package_size_limit_exactly()
    {
        var package = TestPackages.Build();

        Assert.Equal(3, Inspect(package, new PackageInspectionLimits { MaxPackageBytes = package.Length }).Files.Count);
        AssertRejected(
            package, PackageTooLarge(package.Length - 1), new PackageInspectionLimits { MaxPackageBytes = package.Length - 1 });
    }

    [Theory]
    [MemberData(nameof(PreflightCaseNames))]
    public void Rejects_archives_that_fail_the_structural_preflight(string name)
    {
        var (build, message) = PreflightCases[name];

        AssertRejected(build(), message);
    }

    [Fact]
    public void Enforces_the_entry_limit_before_opening_the_archive()
    {
        var package = TestPackages.Build();

        Assert.Equal(3, Inspect(package, new PackageInspectionLimits { MaxEntries = 4 }).Files.Count);
        AssertRejected(package, TooManyEntries(3), new PackageInspectionLimits { MaxEntries = 3 });
    }

    [Fact]
    public void Rejects_an_end_record_hidden_in_the_archive_comment()
    {
        const int hiddenEntries = 9;
        var package = HiddenEndRecord(hiddenEntries);

        // ZipArchive follows the last end record signature, here the hidden one, to a
        // directory that a preflight of the real end record would never walk.
        using (var stream = new MemoryStream(package, writable: false))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
        {
            Assert.Equal(hiddenEntries, archive.Entries.Count);
        }

        AssertRejected(package, NotZip, new PackageInspectionLimits { MaxEntries = hiddenEntries - 1 });
    }

    [Theory]
    [MemberData(nameof(EntryCaseNames))]
    public void Rejects_unsafe_entries_with_the_first_rule_they_break(string name)
    {
        var (build, limits, message) = EntryCases[name];

        AssertRejected(build(), message, limits);
    }

    [Fact]
    public void Enforces_the_entry_size_limit_exactly()
    {
        var payload = TestPackages.Payload();
        var largest = TestPackages.EntrySizes(payload).Max();
        var package = TestPackages.Build(payload);

        Assert.Equal(3, Inspect(package, new PackageInspectionLimits { MaxEntryBytes = largest }).Files.Count);
        AssertRejected(package, EntryTooLarge(largest - 1), new PackageInspectionLimits { MaxEntryBytes = largest - 1 });
    }

    [Fact]
    public void Enforces_the_total_size_limit_exactly()
    {
        var payload = TestPackages.Payload();
        var total = TestPackages.EntrySizes(payload).Sum();
        var package = TestPackages.Build(payload);

        Assert.Equal(3, Inspect(package, new PackageInspectionLimits { MaxTotalUncompressedBytes = total }).Files.Count);
        AssertRejected(package, TotalTooLarge(total - 1), new PackageInspectionLimits { MaxTotalUncompressedBytes = total - 1 });
    }

    [Fact]
    public void Applies_the_compression_ratio_limit_from_its_threshold()
    {
        var below = Zeros((int)PackageLimits.CompressionRatioThresholdBytes - 1);
        var at = Zeros((int)PackageLimits.CompressionRatioThresholdBytes);

        Assert.Equal(4, Inspect(TestPackages.Build([.. TestPackages.Payload(), below])).Files.Count);
        AssertRejected(TestPackages.Build([.. TestPackages.Payload(), at]), RatioTooHigh(PackageLimits.MaxCompressionRatio));
    }

    [Fact]
    public void Accepts_a_large_entry_that_does_not_compress()
    {
        var random = new ZipItem("payload/random.bin", TestPackages.Content((int)PackageLimits.CompressionRatioThresholdBytes));

        Assert.Equal(4, Inspect(TestPackages.Build([.. TestPackages.Payload(), random])).Files.Count);
    }

    [Fact]
    public void Accepts_a_compression_ratio_equal_to_the_limit()
    {
        var payload = TestPackages.Payload().Select(item => item with { Method = ZipBuilder.Stored }).ToArray();
        var limits = new PackageInspectionLimits { MaxCompressionRatio = 1, CompressionRatioThresholdBytes = 1 };
        var package = TestPackages.Build(payload, manifestMethod: ZipBuilder.Stored);

        Assert.Equal(3, Inspect(package, limits).Files.Count);

        // One byte less of declared compressed data puts the stored readme above 1:1.
        var compressedSize = ZipLayout.Central(package, ReadmeEntry) + ZipLayout.CentralCompressedSize;
        ZipLayout.WriteUInt32(package, compressedSize, ZipLayout.ReadUInt32(package, compressedSize) - 1);
        AssertRejected(package, RatioTooHigh(1), limits);
    }

    [Fact]
    public void Requires_the_manifest_at_the_archive_root_with_its_exact_name()
    {
        var payload = TestPackages.Payload();
        var manifest = TestPackages.Manifest(TestPackages.ManifestFor(payload));

        AssertRejected(ZipBuilder.Build(payload), NoManifest);
        AssertRejected(ZipBuilder.Build([.. payload, manifest with { Name = "payload/umod.json" }]), NoManifest);
        AssertRejected(ZipBuilder.Build([manifest with { Name = "UMOD.JSON" }, .. payload]), NoManifest);
        AssertRejected(ZipBuilder.Build([]), NoManifest);
    }

    [Fact]
    public void Enforces_the_manifest_size_limit_exactly()
    {
        var payload = TestPackages.Payload();
        var manifestSize = (int)TestPackages.EntrySizes(payload)[0];
        var package = TestPackages.Build(payload);

        Assert.Equal(3, Inspect(package, new PackageInspectionLimits { MaxManifestBytes = manifestSize }).Files.Count);
        AssertRejected(
            package, ManifestTooLarge(manifestSize - 1), new PackageInspectionLimits { MaxManifestBytes = manifestSize - 1 });
    }

    [Theory]
    [InlineData(ZipBuilder.Stored, -1, ManifestLarger)]
    [InlineData(ZipBuilder.Stored, 1, ManifestShorter)]
    [InlineData(ZipBuilder.Deflate, 1, ManifestShorter)]
    public void Detects_a_manifest_whose_data_differs_from_its_declared_size(ushort method, int delta, string message)
    {
        var package = TestPackages.Build(manifestMethod: method);
        var size = ZipLayout.ReadUInt32(package, ZipLayout.Central(package, 0) + ZipLayout.CentralUncompressedSize);

        ZipLayout.SetUncompressedSize(package, 0, (uint)(size + delta));

        if (method == ZipBuilder.Stored && delta < 0)
        {
            AssertRejectedBeforeOrAfterStoredReadBound(
                package, message, runtimeBounded => runtimeBounded.StartsWith(InvalidManifestPrefix, StringComparison.Ordinal));
            return;
        }

        AssertRejected(package, message);
    }

    [Fact]
    public void Inflates_a_manifest_no_further_than_its_declared_size()
    {
        var package = TestPackages.Build();
        var size = ZipLayout.ReadUInt32(package, ZipLayout.Central(package, 0) + ZipLayout.CentralUncompressedSize);
        ZipLayout.SetUncompressedSize(package, 0, size - 1);

        // Inflation stops at the declared size, so the reader sees the JSON without its closing brace.
        var error = Assert.Throws<PackageValidationException>(() => Inspect(package));

        var inner = Assert.IsType<DocumentValidationException>(error.InnerException);
        Assert.Equal("$", inner.Location);
        Assert.StartsWith("is not valid JSON", inner.Reason, StringComparison.Ordinal);
        Assert.Equal(InvalidManifestPrefix + inner.Message, error.Message);
    }

    [Fact]
    public void Wraps_manifest_errors_with_their_location_and_reason()
    {
        var error = AssertRejected(
            TestPackages.Build(editManifest: Set("extra", true)), InvalidManifest("$", Reasons.Unsupported("extra")));

        var inner = Assert.IsType<DocumentValidationException>(error.InnerException);
        Assert.Equal("$", inner.Location);
        Assert.Equal(Reasons.Unsupported("extra"), inner.Reason);
    }

    [Fact]
    public void Limits_the_declared_file_count_to_the_entry_limit_without_the_manifest() =>
        AssertRejected(
            TestPackages.Build(editManifest: Set("files.3", Declaration("payload/absent.bin", 1))),
            InvalidManifest("$.files", Reasons.Items(1, 3)),
            new PackageInspectionLimits { MaxEntries = 4 });

    [Fact]
    public void Limits_each_declared_file_to_the_entry_size_limit() =>
        AssertRejected(
            TestPackages.Build(editManifest: Set("files.3", Declaration("payload/absent.bin", 100_001))),
            InvalidManifest("$.files[3].sizeBytes", Reasons.Between(0, 100_000)),
            new PackageInspectionLimits { MaxEntryBytes = 100_000 });

    [Fact]
    public void Limits_the_declared_total_to_the_uncompressed_size_limit() =>
        AssertRejected(
            TestPackages.Build(editManifest: Set("files.3", Declaration("payload/absent.bin", 100_000))),
            InvalidManifest("$.files[3].sizeBytes", "makes the declared files exceed 100000 bytes in total"),
            new PackageInspectionLimits { MaxTotalUncompressedBytes = 100_000 });

    [Theory]
    [InlineData("other-mod", TestPackages.Version)]
    [InlineData("Sample-Mod", TestPackages.Version)]
    [InlineData(TestPackages.ModId, "1.2.4")]
    [InlineData(TestPackages.ModId, "1.2.3-rc.1")]
    [InlineData(TestPackages.ModId, "1.2.3+build.1")]
    [InlineData(TestPackages.ModId, "v1.2.3")]
    public void Rejects_a_manifest_of_another_mod_or_release(string modId, string version) =>
        AssertRejected(TestPackages.Build(), Mismatch, modId: modId, version: version);

    [Fact]
    public void Compares_the_release_version_including_build_metadata()
    {
        var package = TestPackages.Build(editManifest: Set("version", "1.2.3+build.5"));

        Assert.Equal("1.2.3+build.5", Inspect(package, version: "1.2.3+build.5").Version.ToString());
        AssertRejected(package, Mismatch);
    }

    [Theory]
    [MemberData(nameof(ContentCaseNames))]
    public void Rejects_packages_whose_files_differ_from_the_manifest(string name)
    {
        var (build, message) = ContentCases[name];

        AssertRejected(build(), message);
    }

    [Theory]
    [InlineData(ZipBuilder.Stored, -1, FileLarger)]
    [InlineData(ZipBuilder.Stored, 1, FileShorter)]
    [InlineData(ZipBuilder.Deflate, -1, HashDiffers)]
    [InlineData(ZipBuilder.Deflate, 1, FileShorter)]
    public void Verifies_the_actual_data_behind_each_declared_size(ushort method, int delta, string message)
    {
        var target = new ZipItem("payload/target.bin", TestPackages.Content(64)) { Method = method };
        var package = TestPackages.Build([target], editManifest: Set("files.0.sizeBytes", 64 + delta));

        // Both headers declare the manifest's size; only the data behind them differs.
        ZipLayout.SetUncompressedSize(package, 1, (uint)(64 + delta));

        if (method == ZipBuilder.Stored && delta < 0)
        {
            AssertRejectedBeforeOrAfterStoredReadBound(
                package, message, runtimeBounded => runtimeBounded == HashDiffers);
            return;
        }

        AssertRejected(package, message);
    }

    [Theory]
    [InlineData((ushort)12)]
    [InlineData((ushort)14)]
    [InlineData((ushort)99)]
    public void Rejects_an_unsupported_compression_method(ushort method)
    {
        var payload = TestPackages.Payload();
        payload[1] = payload[1] with { Method = method };

        var error = AssertRejected(TestPackages.Build(payload), NotSupportedZip);

        Assert.IsType<InvalidDataException>(error.InnerException, exactMatch: false);
    }

    [Fact]
    public void Rejects_corrupt_compressed_data()
    {
        var package = TestPackages.Build();

        // A first byte of 0xFF starts a deflate block of the reserved type 3.
        package[ZipLayout.Data(package, SampleEntry)] = 0xFF;

        var error = AssertRejected(package, NotSupportedZip);
        Assert.IsType<InvalidDataException>(error.InnerException, exactMatch: false);
    }

    [Fact]
    public void Rejects_a_corrupt_local_header()
    {
        var package = TestPackages.Build();
        package[ZipLayout.Local(package, ReadmeEntry)] = 0;

        AssertRejected(package, NotSupportedZip);
    }

    [Fact]
    public void Observes_cancellation()
    {
        using var stream = new MemoryStream(TestPackages.Build(), writable: false);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => new UmodPackageInspector().Inspect(
            stream, TestPackages.ModId, TestPackages.Version, cancellation.Token));
    }

    private static UmodManifest Inspect(
        byte[] package,
        PackageInspectionLimits? limits = null,
        string modId = TestPackages.ModId,
        string version = TestPackages.Version)
    {
        using var stream = new MemoryStream(package, writable: false);
        return new UmodPackageInspector(limits ?? PackageInspectionLimits.Default)
            .Inspect(stream, modId, version, TestContext.Current.CancellationToken);
    }

    private static PackageValidationException AssertRejected(
        byte[] package,
        string message,
        PackageInspectionLimits? limits = null,
        string modId = TestPackages.ModId,
        string version = TestPackages.Version)
    {
        var error = Assert.Throws<PackageValidationException>(() => Inspect(package, limits, modId, version));
        Assert.Equal(message, error.Message);
        return error;
    }

    /// <summary>
    /// A stored entry whose data is longer than its declared size must be refused on every runtime.
    /// Up to .NET 10.0.15 the entry stream yields the extra bytes and the inspector reports the
    /// precise "larger than its declared size" reason. From 10.0.16 the runtime stops a stored
    /// entry's stream at the declared size, so the extra bytes are never read; the inspector then
    /// refuses the package through the next check (hash or manifest parse). Both outcomes are
    /// rejections. This accepts exactly those two, nothing else.
    /// </summary>
    private static void AssertRejectedBeforeOrAfterStoredReadBound(
        byte[] package, string precise, Func<string, bool> isRuntimeBoundedOutcome)
    {
        var error = Assert.Throws<PackageValidationException>(
            () => Inspect(package, null, TestPackages.ModId, TestPackages.Version));
        Assert.True(
            error.Message == precise || isRuntimeBoundedOutcome(error.Message),
            $"Unexpected rejection reason: {error.Message}");
    }

    private static ZipItem Item(string name = "payload/extra.bin", int length = 1, uint attributes = 0) =>
        new(name, TestPackages.Content(length)) { Method = ZipBuilder.Stored, ExternalAttributes = attributes };

    private static ZipItem Zeros(int length) => new("payload/zeros.bin", new byte[length]);

    private static JsonObject Declaration(string source, long sizeBytes) => new()
    {
        ["source"] = source,
        ["destination"] = "SampleMod/" + source,
        ["sizeBytes"] = sizeBytes,
        ["sha256"] = TestDocuments.HashA
    };

    /// <summary>A valid package with <paramref name="item"/> first, so its header is validated first.</summary>
    private static byte[] Leading(ZipItem item)
    {
        var payload = TestPackages.Payload();
        return ZipBuilder.Build([item, TestPackages.Manifest(TestPackages.ManifestFor(payload)), .. payload]);
    }

    private static byte[] Patched(params Action<byte[]>[] patches)
    {
        var package = TestPackages.Build();
        foreach (var patch in patches)
        {
            patch(package);
        }

        return package;
    }

    private static Action<byte[]> End16(int field, ushort value) =>
        zip => ZipLayout.WriteUInt16(zip, ZipLayout.End(zip) + field, value);

    private static Action<byte[]> End32(int field, uint value) =>
        zip => ZipLayout.WriteUInt32(zip, ZipLayout.End(zip) + field, value);

    private static Action<byte[]> AddToEnd(int field, int delta) => zip =>
    {
        var offset = ZipLayout.End(zip) + field;
        ZipLayout.WriteUInt32(zip, offset, (uint)(ZipLayout.ReadUInt32(zip, offset) + delta));
    };

    private static Action<byte[]> Central16(int index, int field, ushort value) =>
        zip => ZipLayout.WriteUInt16(zip, ZipLayout.Central(zip, index) + field, value);

    private static Action<byte[]> Central32(int index, int field, uint value) =>
        zip => ZipLayout.WriteUInt32(zip, ZipLayout.Central(zip, index) + field, value);

    private static byte[] WithZip64Locator()
    {
        var package = TestPackages.Build();
        var end = ZipLayout.End(package);
        var locator = new byte[20];
        ZipLayout.WriteUInt32(locator, 0, 0x07064b50);
        return [.. package[..end], .. locator, .. package[end..]];
    }

    private static byte[] OversizedDirectory()
    {
        // The preflight allows 1310 directory bytes per entry; this comment alone uses them all.
        var payload = TestPackages.Payload();
        payload[0] = payload[0] with { CentralComment = new byte[4 * 1310] };
        return TestPackages.Build(payload);
    }

    private static byte[] InvalidUtf8Name()
    {
        var package = Leading(Item("payload/x.bin"));
        package[ZipLayout.Central(package, 0) + ZipLayout.CentralName + "payload/".Length] = 0xFF;
        return package;
    }

    private static byte[] ZeroCompressedSize()
    {
        var package = Leading(Item(length: 64));
        ZipLayout.WriteUInt32(package, ZipLayout.Central(package, 0) + ZipLayout.CentralCompressedSize, 0);
        return package;
    }

    /// <summary>
    /// A valid package whose archive comment holds a second end record that does not reach the
    /// end of the file. It points at <paramref name="hiddenEntries"/> directory headers stored
    /// inside a declared payload file.
    /// </summary>
    private static byte[] HiddenEndRecord(int hiddenEntries)
    {
        using var directory = new MemoryStream();
        using (var writer = new BinaryWriter(directory, Encoding.ASCII, leaveOpen: true))
        {
            for (var i = 0; i < hiddenEntries; i++)
            {
                var name = Encoding.ASCII.GetBytes($"hidden{i}.txt");
                writer.Write(0x02014b50u);
                writer.Write((ushort)20);
                writer.Write((ushort)20);
                writer.Write(new byte[20]);
                writer.Write((ushort)name.Length);
                writer.Write(new byte[16]);
                writer.Write(name);
            }

            // Four zero bytes end ZipArchive's directory scan.
            writer.Write(0u);
        }

        var blob = new ZipItem("payload/blob.bin", directory.ToArray()) { Method = ZipBuilder.Stored };
        ZipItem[] payload = [.. TestPackages.Payload(), blob];
        var plain = TestPackages.Build(payload);

        var hidden = new byte[22];
        ZipLayout.WriteUInt32(hidden, 0, 0x06054b50);
        ZipLayout.WriteUInt16(hidden, ZipLayout.EndEntriesOnDisk, (ushort)hiddenEntries);
        ZipLayout.WriteUInt16(hidden, ZipLayout.EndEntries, (ushort)hiddenEntries);
        ZipLayout.WriteUInt32(hidden, ZipLayout.EndDirectorySize, (uint)(directory.Length - 4));
        ZipLayout.WriteUInt32(hidden, ZipLayout.EndDirectoryOffset, (uint)ZipLayout.Data(plain, payload.Length));

        // The archive comment does not move any earlier record, so the offsets above stay valid.
        return TestPackages.Build(payload, archiveComment: [.. hidden, 1, 2, 3, 4]);
    }

    private sealed class RestrictedStream(byte[] data, bool canRead, bool canSeek) : MemoryStream(data, writable: false)
    {
        public override bool CanRead => canRead && base.CanRead;

        public override bool CanSeek => canSeek && base.CanSeek;
    }
}
