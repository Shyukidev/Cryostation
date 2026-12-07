using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Launcher.Catalog;

/// <summary>A package that violates UMOD v1 or the package limits. The message is safe to log.</summary>
public sealed class PackageValidationException : Exception
{
    public PackageValidationException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Package inspection limits; <see cref="Default"/> holds the v1 engineering defaults, which are also the
/// most any caller may allow. Security review 2026-12-07 (sharp-edges L2): limits may only be tightened
/// (tests and the packer do), never raised, so they cannot turn the zip-bomb and size guards into
/// suggestions. <see cref="UmodPackageInspector"/> refuses limits outside that range.
/// </summary>
public sealed record PackageInspectionLimits
{
    public static PackageInspectionLimits Default { get; } = new();

    public long MaxPackageBytes { get; init; } = PackageLimits.MaxPackageBytes;
    public int MaxEntries { get; init; } = PackageLimits.MaxEntries;
    public long MaxEntryBytes { get; init; } = PackageLimits.MaxEntryBytes;
    public long MaxTotalUncompressedBytes { get; init; } = PackageLimits.MaxTotalUncompressedBytes;
    public int MaxCompressionRatio { get; init; } = PackageLimits.MaxCompressionRatio;
    public long CompressionRatioThresholdBytes { get; init; } = PackageLimits.CompressionRatioThresholdBytes;
    public int MaxManifestBytes { get; init; } = PackageLimits.MaxManifestBytes;

    /// <summary>
    /// Throws <see cref="ArgumentOutOfRangeException"/> unless every limit is at least 1 (the compression
    /// threshold at least 0) and at most its <see cref="PackageLimits"/> default.
    /// </summary>
    public void Validate()
    {
        Check(MaxPackageBytes, 1, PackageLimits.MaxPackageBytes, nameof(MaxPackageBytes));
        Check(MaxEntries, 1, PackageLimits.MaxEntries, nameof(MaxEntries));
        Check(MaxEntryBytes, 1, PackageLimits.MaxEntryBytes, nameof(MaxEntryBytes));
        Check(MaxTotalUncompressedBytes, 1, PackageLimits.MaxTotalUncompressedBytes, nameof(MaxTotalUncompressedBytes));
        Check(MaxCompressionRatio, 1, PackageLimits.MaxCompressionRatio, nameof(MaxCompressionRatio));
        Check(CompressionRatioThresholdBytes, 0, PackageLimits.CompressionRatioThresholdBytes, nameof(CompressionRatioThresholdBytes));
        Check(MaxManifestBytes, 1, PackageLimits.MaxManifestBytes, nameof(MaxManifestBytes));

        static void Check(long value, long min, long max, string name)
        {
            if (value < min || value > max)
            {
                throw new ArgumentOutOfRangeException(name, "A package limit may only be tightened, never raised above its default.");
            }
        }
    }
}

/// <summary>
/// Read-only UMOD v1 and v2 inspection. It validates the archive structure, the manifest, and
/// every declared file's actual size and SHA-256 by streaming. It never extracts,
/// writes, or executes anything.
/// </summary>
public sealed class UmodPackageInspector
{
    private const int BufferSize = 81920;
    private const int UnixFileTypeMask = 0xF000;
    private const int UnixRegularFile = 0x8000;
    private const int DosDirectoryAttribute = 0x10;
    private const int DosReparsePointAttribute = 0x400;

    private readonly PackageInspectionLimits limits;

    public UmodPackageInspector()
        : this(PackageInspectionLimits.Default)
    {
    }

    /// <summary>An inspector with tighter limits; limits above the defaults are refused.</summary>
    public UmodPackageInspector(PackageInspectionLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        this.limits = limits;
    }

    /// <summary>Inspects a seekable package stream; the stream is left open.</summary>
    public UmodManifest Inspect(Stream package, string expectedModId, string expectedVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentException.ThrowIfNullOrEmpty(expectedModId);
        ArgumentException.ThrowIfNullOrEmpty(expectedVersion);
        if (!package.CanRead || !package.CanSeek)
        {
            throw new ArgumentException("The package stream must be readable and seekable.", nameof(package));
        }

        if (package.Length > limits.MaxPackageBytes)
        {
            throw new PackageValidationException($"The package exceeds the {limits.MaxPackageBytes}-byte limit.");
        }

        try
        {
            ZipPreflight.Check(package, limits.MaxEntries);
            using var archive = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
            return InspectArchive(archive, expectedModId, expectedVersion, cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or NotSupportedException)
        {
            throw new PackageValidationException("The package is not a valid or supported ZIP archive.", exception);
        }
    }

    private UmodManifest InspectArchive(
        ZipArchive archive,
        string expectedModId,
        string expectedVersion,
        CancellationToken cancellationToken)
    {
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        var collisionKeys = new HashSet<string>(StringComparer.Ordinal);
        long declaredTotal = 0;
        foreach (var entry in archive.Entries)
        {
            ValidateEntryHeader(entry);
            if (!collisionKeys.Add(PackagePath.CollisionKey(entry.FullName)))
            {
                throw new PackageValidationException("The package contains duplicate entry names or names that differ only by case.");
            }

            declaredTotal += entry.Length;
            if (declaredTotal > limits.MaxTotalUncompressedBytes)
            {
                throw new PackageValidationException(
                    $"The package's uncompressed size exceeds the {limits.MaxTotalUncompressedBytes}-byte limit.");
            }

            entries.Add(entry.FullName, entry);
        }

        if (!entries.TryGetValue(PackageLimits.ManifestName, out var manifestEntry))
        {
            throw new PackageValidationException("The package has no umod.json manifest at its root.");
        }

        var manifest = ReadManifest(manifestEntry, cancellationToken);
        if (manifest.ModId != expectedModId || manifest.Version.ToString() != expectedVersion)
        {
            throw new PackageValidationException("The package manifest's mod ID or version does not match the catalog release.");
        }

        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in manifest.Files)
        {
            if (!entries.ContainsKey(file.Source))
            {
                throw new PackageValidationException("A file that the manifest declares is missing from the package.");
            }

            listed.Add(file.Source);
        }

        if (entries.Keys.Any(name => name != PackageLimits.ManifestName && !listed.Contains(name)))
        {
            throw new PackageValidationException("The package contains a file that its manifest does not declare.");
        }

        foreach (var file in manifest.Files)
        {
            var entry = entries[file.Source];
            if (entry.Length != file.SizeBytes)
            {
                throw new PackageValidationException("A package file's size differs from its manifest declaration.");
            }

            VerifyEntry(entry, file.SizeBytes, file.Sha256, cancellationToken);
        }

        return manifest;
    }

    private void ValidateEntryHeader(ZipArchiveEntry entry)
    {
        var name = entry.FullName;
        if (name.EndsWith('/'))
        {
            throw new PackageValidationException("The package contains a directory entry; UMOD v1 lists files only.");
        }

        var attributes = (uint)entry.ExternalAttributes;
        var unixType = (attributes >> 16) & UnixFileTypeMask;
        if ((unixType != 0 && unixType != UnixRegularFile)
            || (attributes & (DosDirectoryAttribute | DosReparsePointAttribute)) != 0)
        {
            throw new PackageValidationException("The package contains a link, directory, or other special entry.");
        }

        if (entry.IsEncrypted)
        {
            throw new PackageValidationException("The package contains an encrypted entry.");
        }

        if (!PackagePath.IsValid(name))
        {
            throw new PackageValidationException("The package contains an unsafe or unsupported entry name.");
        }

        if (entry.Length < 0 || entry.Length > limits.MaxEntryBytes)
        {
            throw new PackageValidationException($"A package entry exceeds the {limits.MaxEntryBytes}-byte limit.");
        }

        if (entry.Length >= limits.CompressionRatioThresholdBytes
            && (entry.CompressedLength <= 0 || entry.Length > entry.CompressedLength * limits.MaxCompressionRatio))
        {
            throw new PackageValidationException(
                $"A package entry exceeds the {limits.MaxCompressionRatio}:1 compression ratio limit.");
        }
    }

    private UmodManifest ReadManifest(ZipArchiveEntry entry, CancellationToken cancellationToken)
    {
        if (entry.Length > limits.MaxManifestBytes)
        {
            throw new PackageValidationException($"The package manifest exceeds the {limits.MaxManifestBytes}-byte limit.");
        }

        var bytes = new byte[entry.Length];
        using (var stream = entry.Open())
        {
            var total = 0;
            while (total < bytes.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = stream.Read(bytes, total, bytes.Length - total);
                if (read == 0)
                {
                    throw new PackageValidationException("The package manifest is shorter than its declared size.");
                }

                total += read;
            }

            if (stream.Read(new byte[1], 0, 1) != 0)
            {
                throw new PackageValidationException("The package manifest is larger than its declared size.");
            }
        }

        try
        {
            return UmodManifestReader.Read(
                bytes,
                limits.MaxEntries - 1,
                limits.MaxEntryBytes,
                limits.MaxTotalUncompressedBytes);
        }
        catch (DocumentValidationException exception)
        {
            throw new PackageValidationException($"The package manifest is invalid: {exception.Message}", exception);
        }
    }

    private static void VerifyEntry(ZipArchiveEntry entry, long expectedSize, string expectedSha256, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var stream = entry.Open();
            long total = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Ask for at most one byte past the declared size to detect an oversized entry.
                var request = (int)Math.Min(buffer.Length, expectedSize - total + 1);
                var read = stream.Read(buffer, 0, request);
                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > expectedSize)
                {
                    throw new PackageValidationException("A package file is larger than its declared size.");
                }

                hash.AppendData(buffer, 0, read);
            }

            if (total != expectedSize)
            {
                throw new PackageValidationException("A package file is shorter than its declared size.");
            }

            Span<byte> actual = stackalloc byte[32];
            hash.GetHashAndReset(actual);
            if (!CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(expectedSha256)))
            {
                throw new PackageValidationException("A package file's SHA-256 differs from its manifest declaration.");
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
