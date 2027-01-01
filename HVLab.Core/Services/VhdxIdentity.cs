using System.Buffers.Binary;
using System.Text;

namespace HVLab.Services;

/// <summary>
/// The identity of a VHDX file, read from the file itself ([MS-VHDX]; no Hyper-V call, nothing is written): the
/// identifier that changes whenever its data is written, and for a differencing disk the one its parent must have.
/// Two bases of the same name built separately differ here, and only here.
/// </summary>
/// <param name="Data">DataWriteGuid of the current header. A differencing disk nobody wrote to yet has the one of its parent.</param>
/// <param name="Parent">parent_linkage of the parent locator; null when the disk has no parent.</param>
/// <param name="ParentPath">Where the disk says its parent is (absolute_win32_path); null when it has none.</param>
public sealed record VhdxIdentity(Guid Data, Guid? Parent, string? ParentPath = null)
{
    private const int HeaderSize = 4096, TableSize = 64 * 1024;
    private static readonly long[] HeaderOffsets = [64 * 1024, 128 * 1024], RegionTableOffsets = [192 * 1024, 256 * 1024];
    private static readonly Guid MetadataRegion = new("8B7CA206-4790-4B9A-B8FE-575F050F886E");
    private static readonly Guid ParentLocator  = new("A8D35F2D-B30B-454D-ABF7-D3D84834AB0C");

    /// <summary>Null when the file cannot be read or is not a VHDX (a .vhd, a damaged file, a disk in use).</summary>
    public static VhdxIdentity? Read(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096);
            if (Encoding.ASCII.GetString(ReadAt(file, 0, 8)) != "vhdxfile") return null;
            // Two headers, written in turn: the valid one with the highest sequence number is current
            var header = HeaderOffsets.Select(o => ReadAt(file, o, HeaderSize)).Where(IsHeader)
                                      .MaxBy(h => BinaryPrimitives.ReadUInt64LittleEndian(h.AsSpan(8)));
            if (header is null) return null;
            var locator = ReadLocator(file);
            return new(new Guid(header.AsSpan(32, 16)),
                       Guid.TryParse(locator.GetValueOrDefault("parent_linkage"), out var parent) ? parent : null,
                       locator.GetValueOrDefault("absolute_win32_path") is { Length: > 0 } named ? named : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether <paramref name="candidate"/> is the disk <paramref name="child"/> was made from; null when one of the two
    /// cannot tell (Hyper-V then decides when the link is made).
    /// </summary>
    public static bool? IsParentOf(string candidate, string child)
        => Read(child)?.Parent is { } wanted && Read(candidate) is { } found ? found.Data == wanted : null;

    private static byte[] ReadAt(FileStream file, long offset, int count)
    {
        var buffer = new byte[count];
        file.Position = offset;
        file.ReadExactly(buffer);
        return buffer;
    }

    /// <summary>"head", and a CRC-32C of the 4 KB with its own field at zero: a header torn by a crash is not current.</summary>
    private static bool IsHeader(byte[] h)
    {
        if (Encoding.ASCII.GetString(h, 0, 4) != "head") return false;
        var expected = BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(4));
        var crc = uint.MaxValue;
        for (var i = 0; i < h.Length; i++) crc = System.Numerics.BitOperations.Crc32C(crc, i is >= 4 and < 8 ? (byte)0 : h[i]);
        return ~crc == expected;
    }

    /// <summary>The entries of the parent locator; empty when the disk has no parent.</summary>
    private static Dictionary<string, string> ReadLocator(FileStream file)
    {
        foreach (var table in RegionTableOffsets.Select(o => ReadAt(file, o, TableSize)).Where(t => Encoding.ASCII.GetString(t, 0, 4) == "regi"))
            if (Entry(table, 16, 32, BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(8)), MetadataRegion) is { } region)
            {
                var start = BinaryPrimitives.ReadInt64LittleEndian(region.AsSpan(16));
                var metadata = ReadAt(file, start, TableSize);
                if (Encoding.ASCII.GetString(metadata, 0, 8) != "metadata") return [];
                if (Entry(metadata, 32, 32, BinaryPrimitives.ReadUInt16LittleEndian(metadata.AsSpan(10)), ParentLocator) is not { } item) return [];
                var length = BinaryPrimitives.ReadInt32LittleEndian(item.AsSpan(20));
                if (length is < 20 or > 1024 * 1024) return [];
                return Pairs(ReadAt(file, start + BinaryPrimitives.ReadUInt32LittleEndian(item.AsSpan(16)), length));
            }
        return [];
    }

    /// <summary>The entry of a table whose first 16 bytes are <paramref name="id"/>.</summary>
    private static byte[]? Entry(byte[] table, int first, int size, uint count, Guid id)
    {
        for (var i = 0; i < count && first + (i + 1) * size <= table.Length; i++)
            if (new Guid(table.AsSpan(first + i * size, 16)) == id) return table.AsSpan(first + i * size, size).ToArray();
        return null;
    }

    /// <summary>The parent locator: key/value pairs in UTF-16, such as parent_linkage = "{identifier of the parent}".</summary>
    private static Dictionary<string, string> Pairs(byte[] locator)
    {
        var pairs = new Dictionary<string, string>();
        var count = BinaryPrimitives.ReadUInt16LittleEndian(locator.AsSpan(18));
        for (var i = 0; i < count && 20 + (i + 1) * 12 <= locator.Length; i++)
        {
            var e = locator.AsSpan(20 + i * 12, 12);
            pairs[Text(BinaryPrimitives.ReadInt32LittleEndian(e), BinaryPrimitives.ReadUInt16LittleEndian(e[8..]))]
                = Text(BinaryPrimitives.ReadInt32LittleEndian(e[4..]), BinaryPrimitives.ReadUInt16LittleEndian(e[10..]));
        }
        return pairs;

        string Text(int offset, int length) => Encoding.Unicode.GetString(locator, offset, length);
    }
}
