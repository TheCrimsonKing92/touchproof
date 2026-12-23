using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record StorageRetentionPartialStop(
    string Family,
    string Reason,
    int DecisionCount,
    string? CursorFamily,
    string? LastCompletedGoalDirectoryName,
    bool? CursorFamilyComplete,
    int ConsecutivePartialPasses)
{
    internal const int RepeatedPartialEscalationPasses = 3;
    private const string PayloadKey = "partialStop";
    private const string PassCountKey = "partialPassCount";
    private const string EscalatedKey = "partialEscalated";
    private const string MissingComponent = "<none>";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public bool Escalated => IsEscalated(ConsecutivePartialPasses);

    internal static bool IsDeferred(EvidenceRetentionDecision decision) => decision.Action is
        EvidenceRetentionAction.DeferredLease or EvidenceRetentionAction.DeferredLive or EvidenceRetentionAction.DeferredLocked;

    internal static StorageRetentionPartialStop Select(StorageRetentionResult result, Previous? previous)
    {
        var selected = result.Decisions
            .Where(decision => decision.Action == EvidenceRetentionAction.RetainedUndecidable || IsDeferred(decision))
            .GroupBy(decision => (Family: FamilyName(decision.Family), decision.Reason))
            .Select(group => (ArtifactFamily: group.First().Family,
                group.Key.Family, group.Key.Reason, Count: group.Count()))
            .OrderByDescending(group => group.Count)
            .ThenBy(group => group.Family, StringComparer.Ordinal)
            .ThenBy(group => group.Reason, StringComparer.Ordinal)
            .First();
        var cursorFamily = result.InterruptedCursorFamily ?? StorageRetentionMaintenance.AttemptCursorFamily(selected.ArtifactFamily);
        var progress = result.CursorProgress.FirstOrDefault(entry =>
            string.Equals(entry.Family, cursorFamily, StringComparison.Ordinal));
        var count = previous is not null && previous.HasIdentity(selected.Family, selected.Reason)
            ? int.CreateSaturating((long)previous.Count + 1)
            : 1;
        return new(selected.Family, selected.Reason, selected.Count, cursorFamily,
            progress?.LastCompletedGoalDirectoryName, progress?.Complete, count);

        string FamilyName(EvidenceArtifactFamily family) => Enum.IsDefined(family)
            ? family.ToString()
            : result.InterruptedCursorFamily ?? "unknown";
    }

    internal static string FormatDetail(StorageRetentionPartialStop? stop)
    {
        var position = stop is null
            ? "none"
            : $"{Encode(stop.Family)}/{Encode(stop.Reason)}/{Encode(stop.CursorFamily)}:{Encode(stop.LastCompletedGoalDirectoryName)}";
        var count = (stop?.ConsecutivePartialPasses ?? 0).ToString(CultureInfo.InvariantCulture);
        return $"{PayloadKey}={position} {PassCountKey}={count} {EscalatedKey}={(stop?.Escalated == true ? "true" : "false")}";
    }

    internal static void WritePayload(JsonObject payload, StorageRetentionPartialStop? stop)
    {
        payload[PayloadKey] = JsonSerializer.SerializeToNode(stop, JsonOptions);
        payload[PassCountKey] = stop?.ConsecutivePartialPasses ?? 0;
        payload[EscalatedKey] = stop?.Escalated ?? false;
    }

    internal static Previous? ReadPrevious(RunEventRecord receipt)
    {
        // The store uses this status for both partial and deferred passes. Require positive stop evidence too.
        if (!string.Equals(receipt.Status, "Partial", StringComparison.OrdinalIgnoreCase))
            return null;

        var detail = receipt.Detail?.Split(" actions=", 2, StringSplitOptions.None)[0] ?? "";
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var token in detail.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = token.IndexOf('=');
            if (separator > 0 && !fields.TryAdd(token[..separator], token[(separator + 1)..]))
                return null;
        }

        if (fields.TryGetValue("status", out var status) && status != "partial")
            return null;

        Previous? fromDetail = null;
        if (fields.ContainsKey(PayloadKey) || fields.ContainsKey(PassCountKey) || fields.ContainsKey(EscalatedKey))
        {
            fromDetail = ReadDetail(fields);
            if (fromDetail is null)
                return null;
        }

        if (string.IsNullOrEmpty(receipt.PayloadJson))
            return fromDetail;

        try
        {
            using var payload = JsonDocument.Parse(receipt.PayloadJson);
            var root = payload.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            var previous = root.TryGetProperty(PayloadKey, out var stop) ? ReadStructured(stop) : fromDetail;
            if (previous is null || (fromDetail is not null && fromDetail != previous) ||
                !MatchesCount(root, PassCountKey, previous.Count) || !MatchesEscalation(root, EscalatedKey, previous.Count))
                return null;

            return previous;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static Previous? ReadStructured(JsonElement stop)
    {
        if (stop.ValueKind != JsonValueKind.Object ||
            !stop.TryGetProperty("family", out var family) || family.ValueKind != JsonValueKind.String ||
            !stop.TryGetProperty("reason", out var reason) || reason.ValueKind != JsonValueKind.String ||
            !stop.TryGetProperty("consecutivePartialPasses", out var count) || count.ValueKind != JsonValueKind.Number ||
            !count.TryGetInt32(out var value) || value <= 0 ||
            !MatchesEscalation(stop, "escalated", value))
            return null;

        return family.GetString() is { Length: > 0 } name && reason.GetString() is { Length: > 0 } why
            ? new(name, why, value)
            : null;
    }

    private static Previous? ReadDetail(IReadOnlyDictionary<string, string> fields)
    {
        if (fields.GetValueOrDefault("status") != "partial" ||
            !fields.TryGetValue(PayloadKey, out var stop) ||
            !int.TryParse(fields.GetValueOrDefault(PassCountKey), NumberStyles.None, CultureInfo.InvariantCulture, out var count) ||
            count <= 0 || fields.GetValueOrDefault(EscalatedKey) != (IsEscalated(count) ? "true" : "false"))
            return null;

        var parts = stop.Split('/');
        if (parts.Length != 3 || Decode(parts[0]) is not { } family || Decode(parts[1]) is not { } reason)
            return null;

        var cursor = parts[2].Split(':');
        return cursor.Length == 2 && cursor.All(part => part == MissingComponent || Decode(part) is not null)
            ? new(family, reason, count)
            : null;
    }

    private static bool MatchesCount(JsonElement root, string key, int expected) =>
        !root.TryGetProperty(key, out var count) ||
        (count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var value) && value == expected);

    private static bool MatchesEscalation(JsonElement root, string key, int count) =>
        !root.TryGetProperty(key, out var flag) ||
        flag.ValueKind == (IsEscalated(count) ? JsonValueKind.True : JsonValueKind.False);

    private static bool IsEscalated(int count) => count >= RepeatedPartialEscalationPasses;

    private static string Encode(string? component) => component is null ? MissingComponent : Uri.EscapeDataString(component);

    private static string? Decode(string encoded)
    {
        var decoded = Uri.UnescapeDataString(encoded);
        return decoded.Length > 0 && string.Equals(Encode(decoded), encoded, StringComparison.Ordinal) ? decoded : null;
    }

    internal sealed record Previous(string Family, string Reason, int Count)
    {
        internal bool HasIdentity(string family, string reason) =>
            string.Equals(Family, family, StringComparison.Ordinal) &&
            string.Equals(Reason, reason, StringComparison.Ordinal);
    }
}
