using System.Buffers;
using System.IO.Compression;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class SourceReaderStoredPayload
{
    internal const byte PlainMarker = 0x01;
    internal const byte BrotliMarker = 0x02;

    internal static byte[] Encode(ReadOnlySpan<byte> json)
    {
        var stored = new byte[json.Length + 1];
        if (json.Length > 1 && BrotliEncoder.TryCompress(json, stored.AsSpan(1, json.Length - 1),
                out var compressedLength, quality: 4, window: 22))
        {
            stored[0] = BrotliMarker;
            Array.Resize(ref stored, compressedLength + 1);
            return stored;
        }

        stored[0] = PlainMarker;
        json.CopyTo(stored.AsSpan(1));
        return stored;
    }

    internal static byte[]? DecodeFile(string path, long entryByteCeiling)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var length = stream.Length;
        if (length > entryByteCeiling || length > Array.MaxLength) return null;

        var stored = new byte[(int)length];
        stream.ReadExactly(stored);
        return Decode(stored, entryByteCeiling);
    }

    internal static byte[]? Decode(ReadOnlySpan<byte> stored, long maxDecodedBytes)
    {
        if (stored.Length < 2 || maxDecodedBytes <= 0) return null;

        var payload = stored[1..];
        if (stored[0] == PlainMarker)
            return payload.Length <= maxDecodedBytes ? payload.ToArray() : null;
        if (stored[0] != BrotliMarker) return null;

        using var decoder = new BrotliDecoder();
        using var decoded = new MemoryStream();
        Span<byte> buffer = stackalloc byte[8192];
        var remaining = Math.Min(maxDecodedBytes, Array.MaxLength);
        while (true)
        {
            // Allow one byte past the limit to distinguish a complete frame at the ceiling from excess output.
            var destination = buffer[..(int)(Math.Min(buffer.Length - 1, remaining) + 1)];
            var status = decoder.Decompress(payload, destination, out var consumed, out var written);
            if (written > remaining) return null;

            decoded.Write(destination[..written]);
            payload = payload[consumed..];
            remaining -= written;
            if (status == OperationStatus.Done)
                return payload.IsEmpty && decoded.Length > 0 ? decoded.ToArray() : null;
            if (status != OperationStatus.DestinationTooSmall || (consumed == 0 && written == 0)) return null;
        }
    }
}
