using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class GitObjectStoreReader(string commonDirectory)
{
    private const int ObjectIdBytes = 20;
    private const int MaximumObjectBytes = 64 * 1024 * 1024;
    private const int MaximumDeltaDepth = 64;
    private string[]? objectStores;
    private readonly Dictionary<string, string[]> packIndexes = new(StringComparer.Ordinal);

    internal byte[] Read(string id, string type) => Read(id, type, 0);

    internal byte[] ReadCommit(string id)
    {
        try
        {
            return Read(id, "commit");
        }
        catch (FileNotFoundException ex) when (objectStores?.Any(store =>
            File.Exists(Path.Combine(store, id[..2], id[2..]))) == true)
        {
            // The loose reader also reports a miss for a different object type.
            throw new InvalidDataException("Expected a readable Git commit.", ex);
        }
    }

    private byte[] Read(string id, string type, int depth)
    {
        // The raw ancestry reader and the previous train identity use SHA-1 repositories.
        if (id.Length != ObjectIdBytes * 2 || !id.All(Uri.IsHexDigit) || depth > MaximumDeltaDepth)
            throw new InvalidDataException("Invalid Git object id or delta chain.");
        var idBytes = Convert.FromHexString(id);
        foreach (var store in objectStores ??= ReadObjectStores(Path.Combine(commonDirectory, "objects")))
        {
            if (File.Exists(Path.Combine(store, id[..2], id[2..])) &&
                GitRefFileResolver.TryReadLooseObjectInStore(store, id, type, MaximumObjectBytes, out var contents))
                return contents;

            if (!packIndexes.TryGetValue(store, out var indexes))
            {
                var packDirectory = Path.Combine(store, "pack");
                indexes = Directory.Exists(packDirectory) ? Directory.GetFiles(packDirectory, "*.idx") : [];
                packIndexes.Add(store, indexes);
            }
            foreach (var indexPath in indexes)
            {
                using var index = File.OpenRead(indexPath);
                if (FindPackOffset(index, idBytes) is not { } offset) continue;
                using var pack = File.OpenRead(Path.ChangeExtension(indexPath, ".pack"));
                if (ReadUInt32(pack) != 0x5041434b || ReadUInt32(pack) is not (2 or 3))
                    throw new InvalidDataException("Invalid Git pack header.");
                var data = ReadPackedObject(pack, offset, type, depth);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                hash.AppendData(Encoding.ASCII.GetBytes(type + " " + data.Length.ToString(CultureInfo.InvariantCulture) + "\0"));
                hash.AppendData(data);
                if (!hash.GetHashAndReset().AsSpan().SequenceEqual(idBytes))
                    throw new InvalidDataException("Git packed object hash mismatch.");
                return data;
            }
        }
        throw new FileNotFoundException("Git object is unavailable.", id);
    }

    private static string[] ReadObjectStores(string primary)
    {
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var stores = new List<string>();
        var pending = new Queue<string>();
        pending.Enqueue(primary);
        while (pending.TryDequeue(out var store))
        {
            if (!seen.Add(store)) continue;
            if (!Directory.Exists(store)) continue;
            stores.Add(store);
            var alternates = Path.Combine(store, "info", "alternates");
            if (!File.Exists(alternates)) continue;
            foreach (var alternate in File.ReadLines(alternates))
                if (!string.IsNullOrWhiteSpace(alternate)) pending.Enqueue(Path.GetFullPath(alternate, store));
        }
        return stores.ToArray();
    }

    private static long? FindPackOffset(Stream index, ReadOnlySpan<byte> id)
    {
        const uint packIndexMagic = 0xff744f63;
        var version2 = ReadUInt32(index) == packIndexMagic;
        if (version2 && ReadUInt32(index) != 2)
            throw new InvalidDataException("Unsupported Git pack index.");
        var fanout = version2 ? 8L : 0L;
        var names = fanout + 256 * sizeof(uint);
        index.Position = names - sizeof(uint);
        var objectCount = ReadUInt32(index);
        var firstByte = id[0];
        var low = 0L;
        if (firstByte != 0)
        {
            index.Position = fanout + (firstByte - 1) * sizeof(uint);
            low = ReadUInt32(index);
        }
        index.Position = fanout + firstByte * sizeof(uint);
        var high = (long)ReadUInt32(index);
        if (high < low || high > objectCount)
            throw new InvalidDataException("Invalid Git pack index fanout.");
        Span<byte> indexedId = stackalloc byte[ObjectIdBytes];
        while (low < high)
        {
            var row = low + (high - low) / 2;
            index.Position = version2 ? names + row * ObjectIdBytes : names + row * (ObjectIdBytes + 4) + 4;
            index.ReadExactly(indexedId);
            var order = indexedId.SequenceCompareTo(id);
            if (order < 0) low = row + 1;
            else if (order > 0) high = row;
            else
            {
                if (!version2)
                {
                    index.Position = names + row * (ObjectIdBytes + 4);
                    return ReadUInt32(index);
                }
                var offsetTable = names + (long)objectCount * (ObjectIdBytes + sizeof(uint));
                index.Position = offsetTable + row * sizeof(uint);
                var offset = ReadUInt32(index);
                if ((offset & 0x80000000) == 0) return offset;
                index.Position = offsetTable + (long)objectCount * sizeof(uint)
                    + (long)(offset & 0x7fffffff) * sizeof(ulong);
                Span<byte> largeOffset = stackalloc byte[sizeof(long)];
                index.ReadExactly(largeOffset);
                return BinaryPrimitives.ReadInt64BigEndian(largeOffset);
            }
        }
        return null;
    }

    private byte[] ReadPackedObject(Stream pack, long offset, string type, int depth)
    {
        if (offset < 12 || offset >= pack.Length - ObjectIdBytes || depth > MaximumDeltaDepth)
            throw new InvalidDataException("Invalid Git packed object offset or delta chain.");
        pack.Position = offset;
        var header = ReadByte(pack);
        var kind = (header >> 4) & 7;
        var size = (long)(header & 15);
        for (var shift = 4; (header & 128) != 0; shift += 7)
        {
            if (shift >= 32) throw new InvalidDataException("Invalid Git packed object size.");
            header = ReadByte(pack);
            size |= (long)(header & 127) << shift;
        }
        if (size > MaximumObjectBytes) throw new InvalidDataException("Git packed object is too large.");

        long? baseOffset = null;
        string? baseId = null;
        if (kind == 6)
        {
            var digit = ReadByte(pack);
            var distance = (long)(digit & 127);
            while ((digit & 128) != 0)
            {
                if (distance >= offset >> 7) throw new InvalidDataException("Invalid Git delta offset.");
                digit = ReadByte(pack);
                distance = ((distance + 1) << 7) | (uint)(digit & 127);
            }
            if (distance <= 0 || distance >= offset) throw new InvalidDataException("Invalid Git delta offset.");
            baseOffset = offset - distance;
        }
        else if (kind == 7)
        {
            Span<byte> reference = stackalloc byte[ObjectIdBytes];
            pack.ReadExactly(reference);
            baseId = Convert.ToHexStringLower(reference);
        }
        else if (type != (kind switch { 1 => "commit", 2 => "tree", 3 => "blob", _ => null }))
        {
            throw new InvalidDataException("Unexpected Git packed object type.");
        }

        var data = GC.AllocateUninitializedArray<byte>((int)size);
        using (var compressed = new ZLibStream(pack, CompressionMode.Decompress, leaveOpen: true))
        {
            compressed.ReadExactly(data);
            if (compressed.ReadByte() != -1) throw new InvalidDataException("Git packed object size mismatch.");
        }
        if (baseOffset is { } previous) return ApplyDelta(ReadPackedObject(pack, previous, type, depth + 1), data);
        if (baseId is not null) return ApplyDelta(Read(baseId, type, depth + 1), data);
        return data;
    }

    private static byte[] ApplyDelta(byte[] basis, byte[] instructions)
    {
        using var delta = new MemoryStream(instructions, writable: false);
        var oldSize = ReadDeltaSize(delta);
        var newSize = ReadDeltaSize(delta);
        if (oldSize != basis.Length) throw new InvalidDataException("Git delta base size mismatch.");
        var data = GC.AllocateUninitializedArray<byte>(newSize);
        var written = 0;
        while (delta.Position < delta.Length)
        {
            var instruction = ReadByte(delta);
            if (instruction == 0) throw new InvalidDataException("Invalid Git delta instruction.");
            if ((instruction & 128) == 0)
            {
                if (instruction > data.Length - written) throw new InvalidDataException("Git delta exceeds object size.");
                delta.ReadExactly(data.AsSpan(written, instruction));
                written += instruction;
                continue;
            }

            var source = ReadDeltaOperand(delta, instruction, 0, 4);
            var length = ReadDeltaOperand(delta, instruction, 4, 3);
            if (length == 0) length = 65536;
            if (source < 0 || source > basis.Length - length || length > data.Length - written)
                throw new InvalidDataException("Invalid Git delta copy range.");
            basis.AsSpan(source, length).CopyTo(data.AsSpan(written));
            written += length;
        }
        if (written != data.Length) throw new InvalidDataException("Incomplete Git delta.");
        return data;
    }

    private static int ReadDeltaSize(Stream delta)
    {
        var size = 0L;
        for (var shift = 0; shift <= 28; shift += 7)
        {
            var digit = ReadByte(delta);
            size |= (long)(digit & 127) << shift;
            if ((digit & 128) == 0 && size <= MaximumObjectBytes) return (int)size;
            if ((digit & 128) == 0) break;
        }
        throw new InvalidDataException("Invalid Git delta size.");
    }

    private static int ReadDeltaOperand(Stream delta, int instruction, int start, int count)
    {
        var value = 0;
        for (var digit = 0; digit < count; digit++)
            if ((instruction & (1 << (start + digit))) != 0)
                value |= ReadByte(delta) << (digit * 8);
        return value;
    }

    private static int ReadByte(Stream stream) =>
        stream.ReadByte() is var value and >= 0 ? value : throw new EndOfStreamException();

    private static uint ReadUInt32(Stream stream)
    {
        Span<byte> bytes = stackalloc byte[sizeof(uint)];
        stream.ReadExactly(bytes);
        return BinaryPrimitives.ReadUInt32BigEndian(bytes);
    }
}
