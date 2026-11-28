using System.Globalization;
using System.Text.Json;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class DriverUsageJsonLines
{
    internal static void Read(string path, Action<JsonElement, long> visit, Action malformed)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        long ordinal = 0;
        while (reader.ReadLine() is { } line)
        {
            ordinal++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.ValueKind == JsonValueKind.Object) visit(document.RootElement, ordinal);
                else malformed();
            }
            catch (JsonException) { malformed(); }
        }
    }

    internal static JsonElement Field(this JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) ? value : default;

    internal static string? String(this JsonElement root, string name)
    {
        var field = root.Field(name);
        return field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString() : null;
    }

    internal static long? Count(this JsonElement root, string name, ref bool invalid)
    {
        var field = root.Field(name);
        if (field.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        if (field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out var count) && count >= 0) return count;
        invalid = true;
        return null;
    }

    internal static bool TryReadTimestamp(string? value, out DateTimeOffset timestamp, out TimeSpan precision)
    {
        timestamp = default;
        precision = default;
        if (value is null || value.Length < 20 || value[10] != 'T' || value[13] != ':' || value[16] != ':' ||
            !(value.EndsWith('Z') || (value.Length >= 25 && value[^6] is '+' or '-' && value[^3] == ':')) ||
            !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out timestamp)) return false;
        var digits = 0;
        if (value[19] == '.')
            while (20 + digits < value.Length && char.IsAsciiDigit(value[20 + digits])) digits++;
        var ticks = TimeSpan.TicksPerSecond;
        for (var i = 0; i < Math.Min(digits, 7); i++) ticks /= 10;
        precision = TimeSpan.FromTicks(ticks);
        return true;
    }
}
