using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using Launcher.Catalog;

namespace Launcher.UmodPacker;

internal sealed record PackResult(string OutputPath, long SizeBytes, string Sha256, UmodManifest Manifest);

/// <summary>
/// Writes a UMOD package (docs/MOD_FORMAT.md) from a <see cref="PackSpec"/>:
/// <list type="bullet">
/// <item><c>schemaVersion</c> 2 only when a file uses the <c>patchers</c> root (ADR 0015), otherwise 1;</item>
/// <item>a reproducible ZIP: <c>umod.json</c> first, then the files ordered by entry name (ordinal), stored
/// without compression, a fixed timestamp, no directory entries and no extra attributes. The bytes are the
/// same for the same inputs on the same OS and .NET version (global.json pins the SDK): System.IO.Compression
/// chooses the header fields, and its "version made by" names the OS it runs on;</item>
/// <item>no local path: entry names are <c>plugins/&lt;destination&gt;</c> or <c>patchers/&lt;destination&gt;</c>.</item>
/// </list>
/// Inputs must lie in the spec's folder unless allowed otherwise (<see cref="InputLocation"/>) and are read
/// through one handle each that no one else may write. The manifest is checked by the launcher's
/// <see cref="UmodManifestReader"/> before any payload byte is read. The package is written, inspected by the
/// launcher's <see cref="UmodPackageInspector"/> and hashed through one handle that shares nothing, renamed
/// into place through that same handle, and re-read afterwards to confirm the digest; a refused package is
/// deleted. The packer never weakens or replaces the launcher's checks.
/// </summary>
internal sealed class UmodPacker(PackageInspectionLimits limits)
{
    /// <summary>The fixed entry timestamp (the earliest ZIP/DOS date), so the bytes do not depend on when or where the package was built.</summary>
    internal static readonly DateTimeOffset EntryTimestamp = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private const int BufferSize = 81920;
    private const string BepInExRequirementId = "bepinex";
    private const string PlaceholderSha256 = "0000000000000000000000000000000000000000000000000000000000000000";

    public UmodPacker()
        : this(PackageInspectionLimits.Default)
    {
    }

    /// <summary>Test hook: runs after the inspector accepted the partial package, with its path and the packer's own stream on it.</summary>
    internal Action<string, FileStream>? AfterInspection { get; init; }

    /// <summary>Test hook: runs after the package was moved into place and before it is re-read.</summary>
    internal Action<string>? AfterMove { get; init; }

    /// <summary>Test hook: runs with a junction's path after its target was read and before the target is opened (<see cref="InputLocation"/>).</summary>
    internal Action<string>? AfterJunctionRead { get; init; }

    /// <summary>Test hook: runs with an input's path before a data reparse point (cloud, deduplication) is reopened (<see cref="InputLocation"/>).</summary>
    internal Action<string>? BeforeDataReopen { get; init; }

    /// <summary>Test hook: replaces the identity read of a reopened data reparse point (<see cref="InputLocation"/>).</summary>
    internal Func<Microsoft.Win32.SafeHandles.SafeFileHandle, FileIdentity>? ReadInputIdentity { get; init; }

    public PackResult Pack(
        PackSpec spec, string outputPath, bool force, bool allowOutsideInputs, TextWriter log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentException.ThrowIfNullOrEmpty(outputPath);
        ArgumentNullException.ThrowIfNull(log);

        if (!OperatingSystem.IsWindows())
        {
            throw new PackingException("The packer runs on Windows only.");
        }

        if (spec.Files.Count == 0)
        {
            throw new PackingException("The pack spec lists no files.");
        }

        if (spec.Files.Count + 1 > limits.MaxEntries)
        {
            throw new PackingException($"A package holds at most {limits.MaxEntries - 1} files besides umod.json.");
        }

        var fullOutputPath = Path.GetFullPath(outputPath);
        var inputs = InputLocation.Open(
            spec,
            allowOutsideInputs,
            log,
            new InputHooks { AfterJunctionRead = AfterJunctionRead, BeforeDataReopen = BeforeDataReopen, ReadIdentity = ReadInputIdentity });
        try
        {
            var refusal = OutputLocation.Refusal(fullOutputPath, force, inputs.Select(input => input.Identity).ToHashSet());
            if (refusal is not null)
            {
                throw new PackingException(refusal);
            }

            return Pack(spec, inputs, fullOutputPath, force, log, cancellationToken);
        }
        finally
        {
            foreach (var input in inputs)
            {
                input.Dispose();
            }
        }
    }

    private PackResult Pack(
        PackSpec spec, List<PackInput> unordered, string fullOutputPath, bool force, TextWriter log, CancellationToken cancellationToken)
    {
        var inputs = unordered.OrderBy(input => input.File.EntryName, StringComparer.Ordinal).ToList();
        var files = inputs.Select(input => input.File).ToList();
        var patcherFiles = files.Count(file => file.Root == UmodFileRoot.Patchers);
        if (patcherFiles > 0 && !spec.Requirements.Any(requirement => requirement.Id == BepInExRequirementId))
        {
            throw new PackingException(
                "A package with a patchers file must declare the bepinex requirement, for example \">=5.4.21 <6.0.0\".");
        }

        var sizes = MeasureFiles(inputs);

        // Every manifest rule (IDs, versions, constraints, paths, the patchers rules of ADR 0015, uniqueness,
        // limits) is checked by the launcher's own reader before any payload byte is read.
        Validate(BuildManifest(spec, files, sizes, null), files);

        var hashes = inputs.Select(input => HashFile(input, sizes[input.File], cancellationToken)).ToList();
        var manifestBytes = BuildManifest(spec, files, sizes, hashes);
        var manifest = Validate(manifestBytes, files);

        var directory = Path.GetDirectoryName(fullOutputPath)!;
        var partialPath = Path.Combine(directory, $".{Path.GetFileName(fullOutputPath)}.{Guid.NewGuid():N}.partial");
        string digest;
        long length;
        var handle = NativeFile.CreateExclusive(partialPath);
        try
        {
            FileStream? stream = null;
            try
            {
                stream = new FileStream(handle, FileAccess.ReadWrite, BufferSize);
                WriteArchive(stream, manifestBytes, inputs, sizes, hashes, cancellationToken);
                stream.Flush(flushToDisk: true);
                var written = HashFrom(stream);
                Inspect(stream, manifest, cancellationToken);
                AfterInspection?.Invoke(partialPath, stream);

                // Nothing else can open the file while this handle is held; hashing again through the same handle
                // proves that the inspected bytes are the bytes that are moved and printed.
                stream.Flush(flushToDisk: true);
                digest = HashFrom(stream);
                length = stream.Length;
                if (digest != written)
                {
                    throw new PackingException("The partial package changed after it was written; no package was moved into place.");
                }

                NativeFile.Rename(handle, fullOutputPath, replace: force);
            }
            catch
            {
                // The handle is still open here unless the cleanup has to fall back to deleting by name.
                DeletePartial(handle, stream, partialPath, log);
                throw;
            }
            finally
            {
                // On success the buffer is already empty, and the re-read after the move confirms the bytes
                // either way. The handle is closed below.
                CloseQuietly(stream);
            }
        }
        finally
        {
            handle.Dispose();
        }

        AfterMove?.Invoke(fullOutputPath);
        Confirm(fullOutputPath, digest, length);
        return new PackResult(fullOutputPath, length, digest, manifest);
    }

    /// <summary>Re-reads the package in place: the printed digest must be the digest of the bytes now under the output name.</summary>
    private static void Confirm(string fullOutputPath, string digest, long length)
    {
        string reread;
        long rereadLength;
        try
        {
            using var final = new FileStream(fullOutputPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            reread = Convert.ToHexStringLower(SHA256.HashData(final));
            rereadLength = final.Length;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PackingException(
                $"The package was moved to {fullOutputPath}, but it could not be re-read to confirm its SHA-256 "
                + $"({exception.Message}). Do not publish this file; pack it again.",
                exception);
        }

        if (reread != digest || rereadLength != length)
        {
            throw new PackingException(
                $"The package was moved to {fullOutputPath}, but re-reading it gave a different SHA-256 ({reread}) "
                + $"than the inspected package ({digest}). Do not publish this file; pack it again.");
        }
    }

    /// <summary>
    /// Deletes the partial file after a failure; a cleanup failure never replaces the original error. When the
    /// file cannot be marked for deletion through its handle, the stream is closed before the handle it wraps
    /// (so its final flush never runs on a closed handle) and the file is deleted by name.
    /// </summary>
    internal static void DeletePartial(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle, FileStream? stream, string partialPath, TextWriter log)
    {
        try
        {
            NativeFile.DeleteOnClose(handle);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            try
            {
                CloseQuietly(stream);
                handle.Dispose();
                File.Delete(partialPath);
            }
            catch (Exception second) when (second is IOException or UnauthorizedAccessException)
            {
                log.WriteLine($"warning: the partial file {partialPath} could not be deleted ({second.Message}); delete it by hand.");
            }
        }
    }

    /// <summary>
    /// Closes the stream; a failed final flush never replaces an error that is already propagating, and a
    /// stream whose handle is already closed is not an error either.
    /// </summary>
    internal static void CloseQuietly(FileStream? stream)
    {
        try
        {
            stream?.Dispose();
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
        }
    }

    private static string HashFrom(FileStream stream)
    {
        stream.Seek(0, SeekOrigin.Begin);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private Dictionary<PackSpecFile, long> MeasureFiles(List<PackInput> inputs)
    {
        var sizes = new Dictionary<PackSpecFile, long>(ReferenceEqualityComparer.Instance);
        long total = 0;
        foreach (var input in inputs)
        {
            var file = input.File;
            if (input.Length > limits.MaxEntryBytes)
            {
                throw new PackingException($"The input file for {file.EntryName} exceeds the {limits.MaxEntryBytes}-byte per-file limit.");
            }

            total += input.Length;
            if (total > limits.MaxPackageBytes || total > limits.MaxTotalUncompressedBytes)
            {
                throw new PackingException(
                    $"The input files exceed the {Math.Min(limits.MaxPackageBytes, limits.MaxTotalUncompressedBytes)}-byte package limit "
                    + "(files are stored uncompressed).");
            }

            sizes.Add(file, input.Length);
        }

        return sizes;
    }

    private static byte[] BuildManifest(
        PackSpec spec,
        List<PackSpecFile> files,
        Dictionary<PackSpecFile, long> sizes,
        List<string>? hashes)
    {
        var schemaVersion = files.Any(file => file.Root == UmodFileRoot.Patchers)
            ? PackageLimits.FileRootSchemaVersion
            : PackageLimits.SchemaVersion;
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(
            buffer,
            new JsonWriterOptions { Indented = true, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", schemaVersion);
            writer.WriteString("modId", spec.ModId);
            writer.WriteString("version", spec.Version);
            writer.WriteStartObject("installer");
            writer.WriteString("type", "bepinex-plugin");
            writer.WriteEndObject();
            writer.WriteStartArray("games");
            foreach (var game in spec.Games)
            {
                writer.WriteStartObject();
                writer.WriteString("gameId", game.GameId);
                writer.WriteString("versionConstraint", game.VersionConstraint);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteStartArray("dependencies");
            foreach (var dependency in spec.Dependencies)
            {
                writer.WriteStartObject();
                writer.WriteString("modId", dependency.ModId);
                writer.WriteString("versionConstraint", dependency.VersionConstraint);
                writer.WriteString("distribution", dependency.Distribution);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            if (spec.Requirements.Count > 0)
            {
                writer.WriteStartArray("requirements");
                foreach (var requirement in spec.Requirements)
                {
                    writer.WriteStartObject();
                    writer.WriteString("id", requirement.Id);
                    writer.WriteString("versionConstraint", requirement.VersionConstraint);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            if (spec.RequiredGameIds.Count > 0)
            {
                writer.WriteStartArray("requiredGameIds");
                foreach (var gameId in spec.RequiredGameIds)
                {
                    writer.WriteStringValue(gameId);
                }

                writer.WriteEndArray();
            }

            writer.WriteStartArray("files");
            for (var i = 0; i < files.Count; i++)
            {
                var file = files[i];
                writer.WriteStartObject();
                writer.WriteString("source", file.EntryName);

                // A plugins file omits root (its default); v1 has no root property at all.
                if (file.Root == UmodFileRoot.Patchers)
                {
                    writer.WriteString("root", "patchers");
                }

                writer.WriteString("destination", file.Destination);
                writer.WriteNumber("sizeBytes", sizes[file]);
                writer.WriteString("sha256", hashes?[i] ?? PlaceholderSha256);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        buffer.WriteByte((byte)'\n');
        return buffer.ToArray();
    }

    private static UmodManifest Validate(byte[] manifestBytes, List<PackSpecFile> files)
    {
        try
        {
            return UmodManifestReader.Read(manifestBytes);
        }
        catch (DocumentValidationException exception)
        {
            var index = string.Join(
                Environment.NewLine,
                files.Select((file, i) => $"  $.files[{i}] = {file.EntryName}"));
            throw new PackingException(
                $"The launcher's manifest reader refuses the package: {exception.Message}{Environment.NewLine}"
                + $"Manifest files (ordered by entry name):{Environment.NewLine}{index}",
                exception);
        }
    }

    private static string HashFile(PackInput input, long expectedSize, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var length = Copy(input, null, hash, expectedSize, cancellationToken);
        if (length != expectedSize)
        {
            throw new PackingException($"The input file for {input.File.EntryName} changed while it was being packed.");
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static void WriteArchive(
        FileStream output,
        byte[] manifestBytes,
        List<PackInput> inputs,
        Dictionary<PackSpecFile, long> sizes,
        List<string> hashes,
        CancellationToken cancellationToken)
    {
        using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        using (var entryStream = CreateEntry(archive, PackageLimits.ManifestName).Open())
        {
            entryStream.Write(manifestBytes);
        }

        for (var i = 0; i < inputs.Count; i++)
        {
            var input = inputs[i];
            var expected = sizes[input.File];
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var entryStream = CreateEntry(archive, input.File.EntryName).Open();
            var length = Copy(input, entryStream, hash, expected, cancellationToken);
            if (length != expected || Convert.ToHexStringLower(hash.GetHashAndReset()) != hashes[i])
            {
                throw new PackingException($"The input file for {input.File.EntryName} changed while it was being packed.");
            }
        }
    }

    private static ZipArchiveEntry CreateEntry(ZipArchive archive, string name)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
        entry.LastWriteTime = EntryTimestamp;
        entry.ExternalAttributes = 0;
        return entry;
    }

    private void Inspect(FileStream package, UmodManifest manifest, CancellationToken cancellationToken)
    {
        package.Seek(0, SeekOrigin.Begin);
        try
        {
            new UmodPackageInspector(limits).Inspect(package, manifest.ModId, manifest.Version.ToString(), cancellationToken);
        }
        catch (PackageValidationException exception)
        {
            throw new PackingException($"The launcher's package inspector refuses the package: {exception.Message}", exception);
        }
    }

    /// <summary>
    /// Reads the input through its held handle from the start, at most one byte more than
    /// <paramref name="expectedSize"/>, so a grown file is detected without reading it all.
    /// </summary>
    private static long Copy(
        PackInput input, Stream? output, IncrementalHash hash, long expectedSize, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long total = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var request = (int)Math.Min(buffer.Length, expectedSize - total + 1);
                int read;
                try
                {
                    read = RandomAccess.Read(input.Handle, buffer.AsSpan(0, request), total);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    throw new PackingException($"The input file for {input.File.EntryName} cannot be read.", exception);
                }

                if (read == 0)
                {
                    return total;
                }

                total += read;
                if (total > expectedSize)
                {
                    throw new PackingException($"The input file for {input.File.EntryName} changed while it was being packed.");
                }

                hash.AppendData(buffer, 0, read);
                output?.Write(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
