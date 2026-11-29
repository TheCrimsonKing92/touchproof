using System.Security.Cryptography;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using static Mcg.AgentOrchestrator.Infrastructure.DriverUsageJsonLines;

namespace Mcg.AgentOrchestrator.Infrastructure;

public static class CodexSessionRolloutReader
{
    public static DriverUsageCollection Read(DriverSessionAssociation association)
    {
        var records = new List<DriverUsageObservation>();
        var limitations = new HashSet<string>(StringComparer.Ordinal);
        string? originator = null;
        string? version = null;
        string? parent = null;
        string? model = null;
        var metadataSeen = false;
        var foreignMetadata = false;
        var continuityBroken = false;
        var modelTransition = false;
        var malformed = 0;
        DriverUsageJsonLines.Read(association.SourcePath, (line, ordinal) =>
        {
            var payload = line.Field("payload");
            switch (line.String("type"))
            {
                case "session_meta":
                    var id = payload.String("id");
                    if (metadataSeen)
                    {
                        if (!string.Equals(id, association.SourceSessionId, StringComparison.OrdinalIgnoreCase)) foreignMetadata = true;
                        break;
                    }
                    metadataSeen = true;
                    originator = payload.String("originator");
                    version = payload.String("cli_version");
                    parent = payload.String("forked_from_id");
                    if (!string.Equals(id, association.SourceSessionId, StringComparison.OrdinalIgnoreCase))
                        limitations.Add("rollout header does not identify the registered source session");
                    if (!MatchesSurface(association.Surface, originator, payload))
                        limitations.Add("rollout originator or activity source does not corroborate the registered driving surface");
                    break;
                case "turn_context":
                    var nextModel = payload.String("model");
                    modelTransition |= model is not null && model != nextModel;
                    model = nextModel;
                    break;
                case "event_msg" when payload.String("type") is "thread_rolled_back" or "thread_reverted":
                    continuityBroken = true;
                    break;
                case "event_msg" when payload.String("type") is "entered_review_mode" or "exited_review_mode":
                    limitations.Add("rollout contains review activity that cannot be separated from driver counters");
                    break;
                case "event_msg" when payload.String("type") == "token_count":
                    if (!metadataSeen)
                    {
                        limitations.Add("token counts precede the rollout session header");
                        break;
                    }
                    var info = payload.Field("info");
                    if (info.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) break;
                    if (!TryReadTimestamp(line.String("timestamp"), out var timestamp, out var precision))
                    {
                        malformed++;
                        continuityBroken = true;
                        break;
                    }
                    var invalid = false;
                    var total = ReadCounts(info.Field("total_token_usage"), ref invalid);
                    var last = ReadCounts(info.Field("last_token_usage"), ref invalid);
                    var effectiveModel = payload.String("model") ?? model;
                    var key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        timestamp, precision, model = effectiveModel, total, last
                    })));
                    records.Add(new(key, ordinal, timestamp, precision, effectiveModel, total, Cumulative: true,
                        LastUsage: last, ContinuityBroken: continuityBroken,
                        Limitation: invalid ? "malformed rollout usage fields" : null, ModelTransition: modelTransition));
                    continuityBroken = false;
                    modelTransition = false;
                    break;
            }
        }, () => { malformed++; continuityBroken = true; });

        if (!metadataSeen) limitations.Add("rollout session header is unavailable");
        if (foreignMetadata) limitations.Add("additional session metadata indicates inherited or foreign history");
        if (parent is not null && association.ParentSourceSessionId is not null &&
            !string.Equals(parent, association.ParentSourceSessionId, StringComparison.OrdinalIgnoreCase))
            limitations.Add("reported and registered fork lineage disagree");
        if (limitations.Count > 0) records.Clear();
        if (malformed > 0) limitations.Add($"{malformed} malformed rollout records");
        return new(records, limitations.ToArray(), parent ?? association.ParentSourceSessionId, originator, version);
    }

    private static bool MatchesSurface(DriverSurface surface, string? originator, JsonElement metadata)
    {
        var source = metadata.Field("source");
        if (metadata.String("parent_thread_id") is not null || metadata.Field("attached_thread").ValueKind == JsonValueKind.True ||
            metadata.String("thread_source") is "subagent" or "review" || source.ValueKind == JsonValueKind.Object) return false;
        var sourceName = metadata.String("source");
        return surface switch
        {
            DriverSurface.CodexCli => originator is "codex_cli_rs" or "codex-tui" && sourceName is "cli" or "tui",
            DriverSurface.CodexDesktop => originator is "Codex Desktop" or "codex_chatgpt_desktop" or "codex_work_desktop" &&
                sourceName is not ("exec" or "cli" or "tui" or "review"),
            _ => false
        };
    }

    private static DriverTokenCounts ReadCounts(JsonElement usage, ref bool invalid) => new(
        usage.Count("input_tokens", ref invalid), usage.Count("cached_input_tokens", ref invalid),
        usage.Count("cache_write_input_tokens", ref invalid), usage.Count("output_tokens", ref invalid),
        usage.Count("reasoning_output_tokens", ref invalid));
}
