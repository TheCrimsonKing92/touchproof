using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using static Mcg.AgentOrchestrator.Infrastructure.DriverUsageJsonLines;

namespace Mcg.AgentOrchestrator.Infrastructure;

public static class ClaudeCodeDriverTranscriptReader
{
    public static DriverUsageCollection Read(DriverSessionAssociation association)
    {
        var records = new List<DriverUsageObservation>();
        var limitations = new List<string>();
        var malformed = 0;
        var excluded = 0;
        string? version = null;
        DriverUsageJsonLines.Read(association.SourcePath, (line, ordinal) =>
        {
            if (line.String("type") != "assistant") return;
            if (!string.Equals(line.String("sessionId"), association.SourceSessionId, StringComparison.OrdinalIgnoreCase) ||
                line.Field("isSidechain").ValueKind != JsonValueKind.False || line.String("agentId") is not null)
            {
                excluded++;
                return;
            }
            version ??= line.String("version");
            var message = line.Field("message");
            if (message.String("id") is not { } key || !TryReadTimestamp(line.String("timestamp"), out var timestamp, out var precision))
            {
                malformed++;
                return;
            }
            var usage = message.Field("usage");
            var invalid = usage.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined or JsonValueKind.Null);
            var counts = new DriverTokenCounts(usage.Count("input_tokens", ref invalid), usage.Count("cache_read_input_tokens", ref invalid),
                usage.Count("cache_creation_input_tokens", ref invalid), usage.Count("output_tokens", ref invalid), null);
            if (invalid) malformed++;
            records.Add(new(key, ordinal, timestamp, precision, message.String("model"), counts));
        }, () => malformed++);
        if (excluded > 0) limitations.Add($"excluded {excluded} assistant records with foreign, sidechain, or unverified activity identity");
        if (malformed > 0) limitations.Add($"{malformed} malformed transcript records or usage fields");
        return new(records, limitations, association.ParentSourceSessionId, SourceVersion: version);
    }
}
