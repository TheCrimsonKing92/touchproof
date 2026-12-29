using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// A single SHA-1 graph uses positions in the sorted OID list for parent links.
// Never publish a partial table when a chunk or a parent position is invalid.
internal static class GoalCommitGraphReader
{
    private const int HashSize = 20;
    private const int RecordSize = HashSize + 16;
    private const uint NoParent = 0x70000000;
    private const uint ExtraEdge = 0x80000000;

    internal static Dictionary<string, IReadOnlyList<string>>? TryLoad(string commonDirectory)
    {
        try
        {
            var path = Path.Combine(commonDirectory, "objects", "info", "commit-graph");
            using var stream = File.OpenRead(path);
            if (stream.Length is < 40 or > 256 * 1024 * 1024) return null;
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            return Parse(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    private static Dictionary<string, IReadOnlyList<string>>? Parse(byte[] bytes)
    {
        var end = bytes.Length - HashSize;
        if (!bytes.AsSpan(0, 6).SequenceEqual("CGPH\x01\x01"u8) || bytes[7] != 0 ||
            !SHA1.HashData(bytes.AsSpan(0, end)).AsSpan().SequenceEqual(bytes.AsSpan(end))) return null;

        int count = bytes[6];
        var start = 8 + (count + 1) * 12;
        if (start > end || BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(12)) != (ulong)start) return null;
        var chunks = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            var entry = 8 + i * 12;
            var name = Encoding.ASCII.GetString(bytes, entry, 4);
            var next = BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(entry + 16));
            if (next < (ulong)start || next > (ulong)end || name is "BASE" or "\0\0\0\0" ||
                !chunks.TryAdd(name, bytes.AsMemory(start, (int)next - start))) return null;
            start = (int)next;
        }
        if (start != end || ReadWord(bytes.AsSpan(8 + count * 12)) != 0 ||
            !chunks.TryGetValue("OIDF", out var fanout) || fanout.Length != 1024 ||
            !chunks.TryGetValue("OIDL", out var ids) || !chunks.TryGetValue("CDAT", out var data)) return null;

        var commits = ids.Length / HashSize;
        var edges = chunks.GetValueOrDefault("EDGE").Span;
        if (ids.Length % HashSize != 0 || data.Length != commits * RecordSize || edges.Length % 4 != 0) return null;
        var names = new string[commits];
        int position = 0;
        for (int bucket = 0; bucket < 256; bucket++)
        {
            while (position < commits && ids.Span[position * HashSize] == bucket)
            {
                var oid = ids.Span.Slice(position * HashSize, HashSize);
                names[position] = Convert.ToHexStringLower(oid);
                if (position > 0 && string.CompareOrdinal(names[position - 1], names[position]) >= 0) return null;
                position++;
            }
            if (ReadWord(fanout.Span[(bucket * 4)..]) != position) return null;
        }

        var result = new Dictionary<string, IReadOnlyList<string>>(commits, StringComparer.Ordinal);
        int edgeOffset = 0;
        for (int i = 0; i < commits; i++)
        {
            var record = data.Span[(i * RecordSize + HashSize)..];
            var first = ReadWord(record);
            var second = ReadWord(record[4..]);
            if (first == NoParent)
            {
                if (second != NoParent) return null;
                result.Add(names[i], []);
                continue;
            }
            if (first >= commits || first == i) return null;
            var parents = new List<string>(2) { names[first] };
            if ((second & ExtraEdge) != 0)
            {
                // Octopus merges store all remaining parents in EDGE, high bit marks the last.
                if ((second & ~ExtraEdge) != edgeOffset / 4) return null;
                uint edge;
                do
                {
                    if (edgeOffset >= edges.Length) return null;
                    edge = ReadWord(edges[edgeOffset..]);
                    edgeOffset += 4;
                    var parent = edge & ~ExtraEdge;
                    if (parent >= commits || parent == i) return null;
                    parents.Add(names[parent]);
                } while ((edge & ExtraEdge) == 0);
            }
            else if (second != NoParent)
            {
                if (second >= commits || second == i) return null;
                parents.Add(names[second]);
            }
            result.Add(names[i], parents);
        }
        return edgeOffset == edges.Length ? result : null;
    }

    private static uint ReadWord(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32BigEndian(bytes);
}
