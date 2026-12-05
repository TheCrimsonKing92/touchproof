using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ConductEventLineCeiling
{
    private const int MaxLineBytes = 65_536;

    internal static string Serialize(ConductEventRecord record, JsonSerializerOptions options)
    {
        var line = SerializeLine(record, options);
        if (Encoding.UTF8.GetByteCount(line) <= MaxLineBytes || record.Detail is not { } detail)
            return line;

        var detailBytes = Encoding.UTF8.GetByteCount(detail);
        var bestLine = SerializePrefix(0);
        if (Encoding.UTF8.GetByteCount(bestLine) > MaxLineBytes)
            return bestLine;

        var low = 1;
        var high = Math.Min(detail.Length - 1, MaxLineBytes);
        while (low <= high)
        {
            var midpoint = low + (high - low) / 2;
            // Search UTF-16 offsets, rounding down when the offset splits a scalar.
            var prefixLength = char.IsSurrogatePair(detail, midpoint - 1) ? midpoint - 1 : midpoint;
            var candidate = SerializePrefix(prefixLength);
            if (Encoding.UTF8.GetByteCount(candidate) <= MaxLineBytes)
            {
                bestLine = candidate;
                low = midpoint + 1;
            }
            else
            {
                high = midpoint - 1;
            }
        }

        return bestLine;

        string SerializePrefix(int length)
        {
            var removedBytes = detailBytes - Encoding.UTF8.GetByteCount(detail.AsSpan(0, length));
            var marker = " detail_truncated_bytes=" + removedBytes.ToString(CultureInfo.InvariantCulture);
            return SerializeLine(record with { Detail = detail[..length] + marker }, options);
        }
    }

    private static string SerializeLine(ConductEventRecord record, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(record, options) + Environment.NewLine;
}
