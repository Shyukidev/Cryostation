using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Launcher.Catalog.Tests;

/// <summary>One archive entry for <see cref="ZipBuilder"/>.</summary>
internal sealed record ZipItem(string Name, byte[] Data)
{
    public ushort Method { get; init; } = ZipBuilder.Deflate;

    public ushort Flags { get; init; }

    public uint ExternalAttributes { get; init; }

    public ushort VersionMadeBy { get; init; } = 20;

    public byte[] CentralComment { get; init; } = [];
}

/// <summary>
/// Writes ZIP archives byte by byte, so tests control every header field that
/// <see cref="System.IO.Compression.ZipArchive"/> would normalize or refuse to write.
/// </summary>
internal static class ZipBuilder
{
    public const ushort Stored = 0;
    public const ushort Deflate = 8;
    public const ushort Utf8NameFlag = 0x800;

    private static readonly uint[] CrcTable = CreateCrcTable();

    public static byte[] Build(IEnumerable<ZipItem> items, byte[]? archiveComment = null)
    {
        using var output = new MemoryStream();
        using var directory = new MemoryStream();
        var count = 0;
        foreach (var item in items)
        {
            var name = Encoding.UTF8.GetBytes(item.Name);
            var flags = item.Name.Any(c => c > '\u007F') ? (ushort)(item.Flags | Utf8NameFlag) : item.Flags;
            var data = item.Method == Deflate ? Compress(item.Data) : item.Data;
            var crc = Crc32(item.Data);
            var offset = (uint)output.Position;

            WriteUInt32(output, 0x04034b50);
            WriteUInt16(output, 20);
            WriteUInt16(output, flags);
            WriteUInt16(output, item.Method);
            WriteUInt16(output, 0);
            WriteUInt16(output, 0x21);
            WriteUInt32(output, crc);
            WriteUInt32(output, (uint)data.Length);
            WriteUInt32(output, (uint)item.Data.Length);
            WriteUInt16(output, (ushort)name.Length);
            WriteUInt16(output, 0);
            output.Write(name);
            output.Write(data);

            WriteUInt32(directory, 0x02014b50);
            WriteUInt16(directory, item.VersionMadeBy);
            WriteUInt16(directory, 20);
            WriteUInt16(directory, flags);
            WriteUInt16(directory, item.Method);
            WriteUInt16(directory, 0);
            WriteUInt16(directory, 0x21);
            WriteUInt32(directory, crc);
            WriteUInt32(directory, (uint)data.Length);
            WriteUInt32(directory, (uint)item.Data.Length);
            WriteUInt16(directory, (ushort)name.Length);
            WriteUInt16(directory, 0);
            WriteUInt16(directory, (ushort)item.CentralComment.Length);
            WriteUInt16(directory, 0);
            WriteUInt16(directory, 0);
            WriteUInt32(directory, item.ExternalAttributes);
            WriteUInt32(directory, offset);
            directory.Write(name);
            directory.Write(item.CentralComment);
            count++;
        }

        var directoryOffset = (uint)output.Position;
        directory.Position = 0;
        directory.CopyTo(output);
        var comment = archiveComment ?? [];
        WriteUInt32(output, 0x06054b50);
        WriteUInt16(output, 0);
        WriteUInt16(output, 0);
        WriteUInt16(output, (ushort)count);
        WriteUInt16(output, (ushort)count);
        WriteUInt32(output, (uint)directory.Length);
        WriteUInt32(output, directoryOffset);
        WriteUInt16(output, (ushort)comment.Length);
        output.Write(comment);
        return output.ToArray();
    }

    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in data)
        {
            crc = CrcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
        }

        return ~crc;
    }

    private static byte[] Compress(byte[] data)
    {
        using var buffer = new MemoryStream();
        using (var deflate = new DeflateStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
        {
            deflate.Write(data);
        }

        return buffer.ToArray();
    }

    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];
        for (var i = 0u; i < table.Length; i++)
        {
            var value = i;
            for (var bit = 0; bit < 8; bit++)
            {
                value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
            }

            table[i] = value;
        }

        return table;
    }

    private static void WriteUInt16(Stream stream, ushort value)
    {
        Span<byte> bytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void WriteUInt32(Stream stream, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        stream.Write(bytes);
    }
}

/// <summary>Offsets of ZIP records in a built archive, for patching individual fields.</summary>
internal static class ZipLayout
{
    public const int EndDisk = 4;
    public const int EndDirectoryDisk = 6;
    public const int EndEntriesOnDisk = 8;
    public const int EndEntries = 10;
    public const int EndDirectorySize = 12;
    public const int EndDirectoryOffset = 16;
    public const int EndCommentLength = 20;
    public const int CentralCompressedSize = 20;
    public const int CentralUncompressedSize = 24;
    public const int CentralNameLength = 28;
    public const int CentralDiskStart = 34;
    public const int CentralLocalHeaderOffset = 42;
    public const int CentralName = 46;
    public const int LocalUncompressedSize = 22;

    public static int End(byte[] zip)
    {
        for (var i = zip.Length - 22; i >= 0; i--)
        {
            if (ReadUInt32(zip, i) == 0x06054b50 && i + 22 + ReadUInt16(zip, i + 20) == zip.Length)
            {
                return i;
            }
        }

        throw new InvalidOperationException("The test archive has no end of central directory record.");
    }

    public static int Central(byte[] zip, int index)
    {
        var position = (int)ReadUInt32(zip, End(zip) + EndDirectoryOffset);
        for (var i = 0; i < index; i++)
        {
            position += 46 + ReadUInt16(zip, position + 28) + ReadUInt16(zip, position + 30) + ReadUInt16(zip, position + 32);
        }

        return position;
    }

    public static int Local(byte[] zip, int index) => (int)ReadUInt32(zip, Central(zip, index) + CentralLocalHeaderOffset);

    /// <summary>The offset of an entry's stored or compressed data.</summary>
    public static int Data(byte[] zip, int index)
    {
        var local = Local(zip, index);
        return local + 30 + ReadUInt16(zip, local + 26) + ReadUInt16(zip, local + 28);
    }

    /// <summary>Declares a different uncompressed size in both headers without changing the data.</summary>
    public static void SetUncompressedSize(byte[] zip, int index, uint size)
    {
        WriteUInt32(zip, Central(zip, index) + CentralUncompressedSize, size);
        WriteUInt32(zip, Local(zip, index) + LocalUncompressedSize, size);
    }

    public static ushort ReadUInt16(byte[] zip, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(offset));

    public static uint ReadUInt32(byte[] zip, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(offset));

    public static void WriteUInt16(byte[] zip, int offset, ushort value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(zip.AsSpan(offset), value);

    public static void WriteUInt32(byte[] zip, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(zip.AsSpan(offset), value);
}
