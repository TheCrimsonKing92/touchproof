using Timestamp = Mcg.AgentOrchestrator.Infrastructure.WorktreeChangeSetScanner.Timestamp;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class GitIndexFileReader
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal sealed record IndexEntry(string Mode, string Id, Timestamp Creation, Timestamp Write,
        uint Device, uint Inode, uint Uid, uint Gid, uint Size);

    // A null problem means the complete index passed validation.
    internal static string? ReadIndex(byte[] bytes, out Dictionary<string, IndexEntry> index, out string? cacheTreeRoot)
    {
        index = new(StringComparer.Ordinal);
        cacheTreeRoot = null;
        if (bytes.Length < 32) return "index file shape";
        var end = bytes.Length - 20;
        if (!bytes.AsSpan(0, 4).SequenceEqual("DIRC"u8)) return "index signature";
        var version = ReadUInt(bytes, 4);
        if (version is not (2 or 3)) return "index version";
        if (!SHA1.HashData(bytes.AsSpan(0, end)).AsSpan().SequenceEqual(bytes.AsSpan(end)))
            return "index checksum";
        var count = ReadUInt(bytes, 8);
        var offset = 12;
        ReadOnlySpan<byte> previous = default;
        for (uint i = 0; i < count; i++)
        {
            const int headerLength = 62;
            var start = offset;
            if (end - start < headerLength) return "truncated index entry";
            var flags = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(start + 60));
            if ((flags & 0x8000) != 0) return "assume-valid index entry";
            if ((flags & 0x3000) != 0) return "nonzero index stage";
            if ((flags & 0x4000) != 0) return "extended index entry flags";
            var mode = ReadUInt(bytes, start + 24) switch
            {
                0x81a4 => "100644",
                0x81ed => "100755",
                0xa000 => "120000",
                0xe000 => "160000",
                _ => null,
            };
            if (mode is null) return "unsupported index mode";
            var nameLength = flags & 0xfff;
            var nameStart = start + headerLength;
            offset = start + ((headerLength + nameLength + 8) & ~7);
            if (nameLength is 0 or 0xfff || offset > end ||
                bytes.AsSpan(nameStart + nameLength, offset - nameStart - nameLength).ContainsAnyExcept((byte)0))
                return "index name length or padding";
            var name = bytes.AsSpan(nameStart, nameLength);
            if (previous.SequenceCompareTo(name) >= 0) return "unsorted or duplicate index entry";
            previous = name;
            var path = Utf8.GetString(name);
            var ctime = ReadTime(bytes, start);
            var mtime = ReadTime(bytes, start + 8);
            if (ctime.Nanoseconds >= 1_000_000_000 || mtime.Nanoseconds >= 1_000_000_000)
                return "invalid index timestamp";
            var id = Convert.ToHexStringLower(bytes.AsSpan(start + 40, 20));
            index.Add(path, new(mode, id, ctime, mtime,
                ReadUInt(bytes, start + 16), ReadUInt(bytes, start + 20), ReadUInt(bytes, start + 28),
                ReadUInt(bytes, start + 32), ReadUInt(bytes, start + 36)));
        }
        if (version != 2) return "index version without extended flags";
        if (offset < end)
        {
            if (end - offset < 8) return "truncated index extension";
            if (!bytes.AsSpan(offset, 4).SequenceEqual("TREE"u8))
                return "unmodeled index extension";
            var size = ReadUInt(bytes, offset + 4);
            if (size > end - offset - 8) return "index extension length";
            var problem = ReadCacheTree(bytes.AsSpan(offset + 8, (int)size), index.Count, out cacheTreeRoot);
            if (problem is not null) return problem;
            if (offset + 8 + size != end) return "additional index extension";
        }
        return null;
    }

    private static string? ReadCacheTree(ReadOnlySpan<byte> bytes, int indexEntryCount, out string? cacheTreeRoot)
    {
        cacheTreeRoot = null;
        var pending = new Stack<int>();
        pending.Push(1);
        var rootNode = true;
        while (pending.TryPop(out var remaining))
        {
            if (remaining == 0) continue;
            var nameEnd = bytes.IndexOf((byte)0);
            if (nameEnd < 0 || (nameEnd == 0) != rootNode || bytes[..nameEnd].Contains((byte)'/'))
                return "cache tree path";
            bytes = bytes[(nameEnd + 1)..];
            var headerEnd = bytes.IndexOf((byte)'\n');
            if (headerEnd < 0) return "cache tree header";
            var header = bytes[..headerEnd];
            var separator = header.IndexOf((byte)' ');
            if (separator < 1 ||
                !System.Buffers.Text.Utf8Parser.TryParse(header[..separator], out int entries, out var entryDigits) ||
                entryDigits != separator || entries < -1 ||
                !System.Buffers.Text.Utf8Parser.TryParse(header[(separator + 1)..], out int children, out var childDigits) ||
                childDigits != header.Length - separator - 1 || children < 0)
                return "cache tree counts";
            var headerSize = headerEnd + 1 + (entries >= 0 ? 20 : 0);
            if (headerSize > bytes.Length) return "cache tree object id";
            if (rootNode && entries == indexEntryCount)
                cacheTreeRoot = Convert.ToHexStringLower(bytes.Slice(headerEnd + 1, 20));
            bytes = bytes[headerSize..];
            pending.Push(remaining - 1);
            pending.Push(children);
            rootNode = false;
        }
        return bytes.IsEmpty ? null : "trailing cache tree data";
    }

    private static uint ReadUInt(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset));

    private static Timestamp ReadTime(byte[] bytes, int offset) =>
        new(ReadUInt(bytes, offset), ReadUInt(bytes, offset + 4));
}
