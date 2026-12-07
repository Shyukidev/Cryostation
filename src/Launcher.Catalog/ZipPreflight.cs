using System.Buffers.Binary;

namespace Launcher.Catalog;

/// <summary>
/// Walks the ZIP end-of-central-directory record and central directory headers before
/// <see cref="System.IO.Compression.ZipArchive"/> parses them, so a hostile archive cannot
/// make the parser allocate an unbounded number of entries. Only single-disk, non-ZIP64
/// archives whose central directory ends exactly at the end record are accepted.
/// </summary>
/// <remarks>
/// <see cref="System.IO.Compression.ZipArchive"/> uses the last end record signature in the
/// final 64 KiB and does not check that the record's comment reaches the end of the file. The
/// preflight selects the same signature and rejects the archive unless that record's comment
/// ends exactly at the end of the file, so an end record hidden in the archive comment cannot
/// make the two parsers read different directories.
/// </remarks>
internal static class ZipPreflight
{
    private const uint EndOfCentralDirectorySignature = 0x06054b50;
    private const uint Zip64LocatorSignature = 0x07064b50;
    private const uint CentralDirectoryHeaderSignature = 0x02014b50;
    private const int EndOfCentralDirectoryLength = 22;
    private const int CentralDirectoryHeaderLength = 46;
    private const int Zip64LocatorLength = 20;
    private const int MaxExtraBytesPerEntry = 1024;

    /// <returns>The number of central directory entries.</returns>
    public static int Check(Stream stream, int maxEntries)
    {
        var length = stream.Length;
        if (length < EndOfCentralDirectoryLength)
        {
            throw new PackageValidationException("The package is not a valid ZIP archive.");
        }

        var tailLength = (int)Math.Min(length, EndOfCentralDirectoryLength + ushort.MaxValue);
        var tail = new byte[tailLength];
        stream.Position = length - tailLength;
        stream.ReadExactly(tail);

        var endOffset = -1;
        for (var i = tailLength - EndOfCentralDirectoryLength; i >= 0; i--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i)) == EndOfCentralDirectorySignature)
            {
                endOffset = i;
                break;
            }
        }

        if (endOffset < 0
            || endOffset + EndOfCentralDirectoryLength + BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(endOffset + 20)) != tailLength)
        {
            throw new PackageValidationException("The package is not a valid ZIP archive.");
        }

        var end = tail.AsSpan(endOffset);
        var diskNumber = BinaryPrimitives.ReadUInt16LittleEndian(end[4..]);
        var directoryDisk = BinaryPrimitives.ReadUInt16LittleEndian(end[6..]);
        var entriesOnDisk = BinaryPrimitives.ReadUInt16LittleEndian(end[8..]);
        var entries = BinaryPrimitives.ReadUInt16LittleEndian(end[10..]);
        var directorySize = BinaryPrimitives.ReadUInt32LittleEndian(end[12..]);
        var directoryOffset = BinaryPrimitives.ReadUInt32LittleEndian(end[16..]);
        var endPosition = length - tailLength + endOffset;

        if (entries == ushort.MaxValue || directorySize == uint.MaxValue || directoryOffset == uint.MaxValue
            || HasZip64Locator(tail, endOffset))
        {
            throw new PackageValidationException("ZIP64 packages are not supported.");
        }

        if (diskNumber != 0 || directoryDisk != 0 || entriesOnDisk != entries)
        {
            throw new PackageValidationException("Multi-volume ZIP packages are not supported.");
        }

        if (entries > maxEntries)
        {
            throw new PackageValidationException($"The package contains more than {maxEntries} entries.");
        }

        if ((long)directoryOffset + directorySize != endPosition)
        {
            throw new PackageValidationException("The package's ZIP directory is malformed.");
        }

        // Valid names are short; allow generous room for extra fields and comments per entry.
        if (directorySize > (long)entries * (CentralDirectoryHeaderLength + PackagePath.MaxLength + MaxExtraBytesPerEntry))
        {
            throw new PackageValidationException("The package's ZIP directory is malformed.");
        }

        var directory = new byte[directorySize];
        stream.Position = directoryOffset;
        stream.ReadExactly(directory);
        var position = 0;
        for (var i = 0; i < entries; i++)
        {
            if (position + CentralDirectoryHeaderLength > directory.Length
                || BinaryPrimitives.ReadUInt32LittleEndian(directory.AsSpan(position)) != CentralDirectoryHeaderSignature)
            {
                throw new PackageValidationException("The package's ZIP directory is malformed.");
            }

            var header = directory.AsSpan(position);
            var diskStart = BinaryPrimitives.ReadUInt16LittleEndian(header[34..]);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header[20..]) == uint.MaxValue
                || BinaryPrimitives.ReadUInt32LittleEndian(header[24..]) == uint.MaxValue
                || diskStart == ushort.MaxValue
                || BinaryPrimitives.ReadUInt32LittleEndian(header[42..]) == uint.MaxValue)
            {
                throw new PackageValidationException("ZIP64 packages are not supported.");
            }

            if (diskStart != 0)
            {
                throw new PackageValidationException("Multi-volume ZIP packages are not supported.");
            }

            position += CentralDirectoryHeaderLength
                + BinaryPrimitives.ReadUInt16LittleEndian(header[28..])
                + BinaryPrimitives.ReadUInt16LittleEndian(header[30..])
                + BinaryPrimitives.ReadUInt16LittleEndian(header[32..]);
        }

        if (position != directory.Length)
        {
            throw new PackageValidationException("The package's ZIP directory is malformed.");
        }

        stream.Position = 0;
        return entries;
    }

    private static bool HasZip64Locator(byte[] tail, int endOffset) =>
        endOffset >= Zip64LocatorLength
        && BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(endOffset - Zip64LocatorLength)) == Zip64LocatorSignature;
}
