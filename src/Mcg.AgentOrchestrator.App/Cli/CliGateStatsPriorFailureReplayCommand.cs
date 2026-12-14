using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Replay = Mcg.AgentOrchestrator.Infrastructure.PriorFailureOrderReplay;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliGateStatsPriorFailureReplayCommand
{
    private const string Form = "prior-failure-replay";
    private const string AttemptSuffix = ".attempt.json";
    private const string ResultSuffix = ".result.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly OneLineTextOptions TextFieldOptions = new(CollapseCrLf: false, ReplaceNel: false);
    private static readonly Regex Target = new("""\btarget=(?:"(?<value>[^"]*)"|(?<value>\S+))""", RegexOptions.CultureInvariant);

    internal static void Execute(IReadOnlyList<string> args, string orchestratorDirectory, string receiptPath,
        DateTimeOffset now, TextWriter output)
    {
        var (days, json) = ParseArguments(args);
        var since = days > (now.UtcDateTime - DateTime.MinValue).TotalDays
            ? DateTimeOffset.MinValue : now.AddDays(-days);
        var attempts = FindEligibleAttempts(Path.Combine(orchestratorDirectory, AcceptanceGateOutcomeLedger.AttemptRoot),
                since, now)
            .OrderByDescending(attempt => attempt.Start).ThenBy(attempt => attempt.Id, StringComparer.Ordinal)
            .ThenBy(attempt => attempt.Goal, StringComparer.Ordinal).ToArray();
        var goals = attempts.Select(attempt => attempt.Goal).ToHashSet(StringComparer.Ordinal);
        var receipts = ReadReceipts(receiptPath, goals);
        var rows = attempts.Select(attempt => ReplayAttempt(attempt, receipts[attempt.Goal])).ToArray();
        var complete = rows.Where(row => row.SkipReason is null).ToArray();
        var window = new
        {
            WindowDays = days, Since = since, Until = now, Eligible = rows.Length, Replayed = complete.Length,
            Skipped = rows.Length - complete.Length, CpuEstimate = "uniform-accrual-through-verdict"
        };
        var failedRows = complete.Where(row => row.Outcome == "failed").ToArray();
        var passedRows = complete.Where(row => row.Outcome == "passed").ToArray();
        var failedRecordedWall = failedRows.Sum(row => row.RecordedWallMs!.Value);
        var failedPriorFirstWall = failedRows.Sum(row => row.PriorFirstWallMs!.Value);
        var failedRecordedCpu = failedRows.Sum(row => row.RecordedCpuMs!.Value);
        var failedPriorFirstCpu = failedRows.Sum(row => row.PriorFirstCpuMs!.Value);
        var failed = new
        {
            Count = failedRows.Length, RecordedWallMs = failedRecordedWall, PriorFirstWallMs = failedPriorFirstWall,
            RecordedCpuMs = failedRecordedCpu, PriorFirstCpuMs = failedPriorFirstCpu,
            WallDeltaMs = failedPriorFirstWall - failedRecordedWall, CpuDeltaMs = failedPriorFirstCpu - failedRecordedCpu
        };
        var passedRecordedWall = passedRows.Sum(row => row.RecordedWallMs!.Value);
        var passedPriorFirstWall = passedRows.Sum(row => row.PriorFirstWallMs!.Value);
        var percent = Replay.PercentChange(passedRecordedWall, passedPriorFirstWall);
        var passed = new
        {
            Count = passedRows.Length, RecordedWallMs = passedRecordedWall, PriorFirstWallMs = passedPriorFirstWall,
            WallDeltaMs = passedPriorFirstWall - passedRecordedWall, WallChangePercent = percent,
            WallChangePercentUnavailableReason = percent is not null ? null : passedRows.Length == 0 ? "no-passing-attempts" :
                passedRecordedWall == 0 ? "zero-recorded-wall" : "percentage-overflow"
        };
        var skipReasons = CountReasons(rows.Select(row => row.SkipReason).OfType<string>());
        var laneExclusionReasons = CountReasons(rows.SelectMany(row => row.LaneExclusions).Select(item => item.Reason));

        if (json)
        {
            output.WriteLine(JsonSerializer.Serialize(new { Form, Window = window, Rows = rows, Failed = failed,
                Passed = passed, SkipReasons = skipReasons, LaneExclusionReasons = laneExclusionReasons }, Json));
            return;
        }

        WriteFields(output, window);
        foreach (var row in rows)
            WriteFields(output, row);
        WriteFields(output, failed, "failed_");
        WriteFields(output, passed, "passed_");
        foreach (var reason in skipReasons)
            WriteFields(output, new { SkipReason = reason.Reason, reason.Count });
        foreach (var reason in laneExclusionReasons)
            WriteFields(output, new { LaneExclusion = reason.Reason, reason.Count });
    }

    private static (int Days, bool Json) ParseArguments(IReadOnlyList<string> args)
    {
        int? days = null;
        var json = false;
        for (var i = 2; i < args.Count; i++)
        {
            if (args[i] == "--json" && !json)
                json = true;
            else if (args[i] == "--days" && days is null && ++i < args.Count &&
                int.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count > 0)
                days = count;
            else
                throw new ArgumentException(CliCommandHelp.GateStatsUsage);
        }
        return (days ?? 14, json);
    }

    private static IEnumerable<Attempt> FindEligibleAttempts(string root, DateTimeOffset since, DateTimeOffset now)
    {
        string[] goals;
        try { goals = Directory.GetDirectories(root); }
        catch (DirectoryNotFoundException) { goals = []; }
        foreach (var goal in goals)
        {
            var history = Directory.EnumerateFiles(goal, "*" + AttemptSuffix)
                .Select(path => (Prefix: path[..^AttemptSuffix.Length], Metadata: ReadArtifact<AttemptMetadata>(path)))
                .Where(item => item.Metadata is { StartedAt: not null, Kind: null or AcceptanceAttemptResultRecord.GateDispatchKind })
                .GroupBy(item => item.Metadata!.StartedAt!.Value)
                .OrderBy(group => group.Key).ToArray();
            var lastCurrent = Array.FindLastIndex(history, group => group.Key >= since && group.Key <= now);
            if (lastCurrent < 1) continue;

            // The resolver examines every sibling. Publish history only after processing the whole
            // timestamp group so that equal-time and future attempts cannot supply a prior result.
            var mirror = Directory.CreateDirectory(Path.Combine(
                OrchestratorTempRoot.GetPurposeDirectory("gate-prior-failure-replay"), Guid.NewGuid().ToString("N")));
            try
            {
                for (var i = 0; i <= lastCurrent; i++)
                {
                    var group = history[i];
                    if (i > 0 && group.Key >= since)
                    {
                        var mirrorPrefix = Path.Combine(mirror.FullName, Path.GetFileName(group.First().Prefix));
                        var prior = PriorFailureLaneResolver.Resolve(mirrorPrefix);
                        if (prior.Count > 0)
                        {
                            var nextStart = group.Skip(1).Any() ? group.Key :
                                i + 1 < history.Length ? history[i + 1].Key : (DateTimeOffset?)null;
                            foreach (var item in group)
                                yield return new(Path.GetFileName(goal), Path.GetFileName(item.Prefix), item.Prefix,
                                    group.Key, nextStart, prior);
                        }
                    }
                    if (i == lastCurrent) break;
                    foreach (var item in group)
                    {
                        var result = ReadArtifactFile(item.Prefix + ResultSuffix, reader => reader.ReadToEnd());
                        if (result is null) continue;
                        var target = Path.Combine(mirror.FullName, Path.GetFileName(item.Prefix));
                        File.WriteAllText(target + ResultSuffix, result);
                        File.WriteAllText(target + AttemptSuffix, JsonSerializer.Serialize(item.Metadata, Json));
                    }
                }
            }
            finally { mirror.Delete(recursive: true); }
        }
    }

    private static ReplayRow ReplayAttempt(Attempt attempt, IEnumerable<Receipt> receipts)
    {
        var row = new ReplayRow(attempt.Id, attempt.Goal, attempt.Start, "unknown");
        var result = ReadArtifactFile(attempt.Prefix + ResultSuffix, reader =>
        {
            using var document = JsonDocument.Parse(reader.ReadToEnd());
            var passed = Field(Field(document.RootElement, "acceptance"), "passed");
            return passed.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? document.RootElement.Deserialize<ConductorParallelAcceptanceRunArtifact>(Json) : null;
        });
        if (result is not { Kind: "accepted", DispatchKind: AcceptanceAttemptResultRecord.GateDispatchKind, Acceptance: { } verdict } ||
            (verdict.AttemptId is { } resultId && resultId != attempt.Id) ||
            verdict.UnmetCriteria is null || verdict.UnmetCriteria.Any(check => check is null || string.IsNullOrWhiteSpace(check.Name)))
            return row with { SkipReason = "result-missing-or-not-gate-verdict" };
        row = row with { Outcome = verdict.Passed ? "passed" : "failed" };

        var plan = ReadArtifact<AcceptanceGateLanePlan>(attempt.Prefix + AcceptanceGateLanePlan.ArtifactSuffix);
        if (plan is not { Scheduled.Count: > 0 } || plan.AttemptId != attempt.Id ||
            plan.Scheduled.Any(string.IsNullOrWhiteSpace) || plan.Scheduled.Distinct(StringComparer.Ordinal).Count() != plan.Scheduled.Count)
            return row with { SkipReason = "attempt-without-valid-lane-plan" };
        if (ReadSlotCount(attempt.Prefix + ".out.log") is not { } slots)
            return row with { SkipReason = "slot-count-unrecorded" };
        row = row with { Slots = slots };

        var planned = plan.Scheduled.ToHashSet(StringComparer.Ordinal);
        var matched = receipts.Where(receipt => receipt.AttemptId is { } id ? id == attempt.Id :
            receipt.RecordedAt > attempt.Start && (attempt.NextStart is null || receipt.RecordedAt < attempt.NextStart))
            .ToLookup(receipt => planned.Contains(receipt.Lane) ? receipt.Lane : UnqualifiedLane(receipt.Lane), StringComparer.Ordinal);
        var missing = plan.Scheduled.Where(name => !matched.Contains(name))
            .Select(name => new Replay.LaneExclusion(name, "lane-receipt-missing")).ToArray();
        if (matched.Count == 0)
            return row with { SkipReason = "no-lane-receipts", LaneExclusions = missing };
        if (matched.Any(group => group.Skip(1).Any()))
            return row with { SkipReason = "lane-receipt-ambiguous", LaneExclusions = missing };
        if (matched.Any(group => !planned.Contains(group.Key)))
            return row with { SkipReason = "lane-receipt-outside-plan", LaneExclusions = missing };
        var samples = matched.Select(group => group.Single()).ToArray();
        if (samples.Any(receipt => receipt.Placement != "local" || receipt.HasOfferOutcome))
            return row with { SkipReason = "remote-eligibility-unrecorded", LaneExclusions = missing };

        // The ledger stores completion time and measured wall, while the plan stores membership.
        var ordered = samples.OrderBy(sample => (sample.RecordedAt - attempt.Start)?.TotalMilliseconds - sample.Wall.Value)
            .ThenBy(sample => sample.Lane, StringComparer.Ordinal)
            .Select(sample => new Replay.Lane(sample.Lane, sample.Wall, sample.Cpu)).ToArray();
        var absentStart = samples.Where(sample => sample.RecordedAt is null)
            .Select(sample => new Replay.LaneExclusion(sample.Lane, "receipt-completion-time-unavailable"));
        var failures = verdict.UnmetCriteria.Where(check => !check.Passed && !check.Advisory).Select(check => check.Name).ToArray();
        if (verdict.Passed && failures.Length > 0)
            return row with { SkipReason = "contradictory-gate-verdict", LaneExclusions = missing };
        var replay = Replay.Replay(ordered, slots, attempt.PriorLanes, verdict.Passed ? null : failures);
        var exclusions = missing.Concat(absentStart).Concat(replay.LaneExclusions).ToArray();
        if (exclusions.Length > 0)
            return row with { SkipReason = "incomplete-lane-samples", LaneExclusions = exclusions };
        if (replay.SkipReason is not null)
            return row with { SkipReason = replay.SkipReason };
        return row with
        {
            Lanes = replay.RecordedOrder, PriorFirstLanes = replay.PriorFirstOrder,
            PromotedLane = replay.RecordedOrder[0] != replay.PriorFirstOrder[0] ? replay.PriorFirstOrder[0] : null,
            RecordedWallMs = replay.Recorded!.WallMs, PriorFirstWallMs = replay.PriorFirst!.WallMs,
            RecordedCpuMs = replay.Recorded.CpuMs, PriorFirstCpuMs = replay.PriorFirst.CpuMs,
            WallDeltaMs = replay.WallDeltaMs, CpuDeltaMs = replay.CpuDeltaMs,
            WallChangePercent = verdict.Passed ? replay.WallChangePercent : null
        };
    }

    private static ILookup<string, Receipt> ReadReceipts(string path, HashSet<string> goals)
    {
        var receipts = new List<Receipt>();
        try
        {
            using var reader = OpenArtifact(path);
            while (goals.Count > 0 && reader.ReadLine() is { } line)
            {
                try
                {
                    using var document = JsonDocument.Parse(line);
                    var row = document.RootElement;
                    if (String(Field(row, "goal_id")) is not { } goal || !goals.Contains(goal) ||
                        String(Field(row, "lane")) is not { } lane || string.IsNullOrWhiteSpace(lane) ||
                        Field(row, "run_ordinal") is not { ValueKind: JsonValueKind.Number } run ||
                        !run.TryGetInt32(out var ordinal) || ordinal != 0)
                        continue;
                    var id = Field(row, "attempt_id");
                    if (id.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) &&
                        string.IsNullOrWhiteSpace(String(id)))
                        continue;
                    var at = Field(row, "recorded_at");
                    var placement = String(Field(row, "placement"));
                    var hasOfferOutcome = Field(row, "offer_outcome").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
                    receipts.Add(new(goal, lane, String(id),
                        at.ValueKind == JsonValueKind.String && at.TryGetDateTimeOffset(out var time) ? time : null,
                        placement, hasOfferOutcome, Sample(row, "wall_ms"), Sample(row, "cpu_ms")));
                }
                catch (JsonException) { /* An unparseable line cannot establish a receipt identity. */ }
            }
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        return receipts.ToLookup(receipt => receipt.Goal, StringComparer.Ordinal);
    }

    private static int? ReadSlotCount(string path) => ReadArtifactFile<int?>(path, reader =>
    {
        string? target = null;
        while (reader.ReadLine() is { } line)
            if (line.StartsWith("PHASE_PROGRESS ", StringComparison.Ordinal) &&
                line.Contains(" phase=gate-phase-breakdown ", StringComparison.Ordinal))
                target = Target.Match(line).Groups["value"].Value;
        const string field = "shard_concurrency_effective=";
        var value = target?.Split(';').FirstOrDefault(part => part.StartsWith(field, StringComparison.Ordinal));
        return value is not null && int.TryParse(value.AsSpan(field.Length), NumberStyles.None, CultureInfo.InvariantCulture,
            out var count) && count > 0 ? count : null;
    });

    private static T? ReadArtifact<T>(string path) where T : class =>
        ReadArtifactFile(path, reader => JsonSerializer.Deserialize<T>(reader.ReadToEnd(), Json));

    private static T? ReadArtifactFile<T>(string path, Func<StreamReader, T?> read)
    {
        try
        {
            using var reader = OpenArtifact(path);
            return read(reader);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return default;
        }
    }

    private static StreamReader OpenArtifact(string path) =>
        new(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));

    private static string UnqualifiedLane(string name)
    {
        var separator = name.LastIndexOf(": ", StringComparison.Ordinal);
        return separator < 0 ? name : name[(separator + 2)..];
    }

    private static JsonElement Field(JsonElement row, string field) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(field, out var value) ? value : default;
    private static string? String(JsonElement field) => field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private static GateLoadSample Sample(JsonElement row, string field)
    {
        var sample = Field(row, field);
        if (sample.ValueKind == JsonValueKind.Number && sample.TryGetDouble(out var value) && double.IsFinite(value))
            return GateLoadSample.Available(value);
        var reason = String(Field(row, field + "_unavailable_reason"));
        return GateLoadSample.Unavailable(sample.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            ? string.IsNullOrWhiteSpace(reason) ? "sample-missing" : reason : "invalid-sample");
    }

    private static ReasonCount[] CountReasons(IEnumerable<string> reasons) => reasons.GroupBy(reason => reason, StringComparer.Ordinal)
        .OrderBy(group => group.Key, StringComparer.Ordinal).Select(group => new ReasonCount(group.Key, group.Count())).ToArray();

    private static void WriteFields<T>(TextWriter output, T row, string prefix = "")
    {
        var fields = JsonSerializer.SerializeToElement(row, Json).EnumerateObject().Select(property =>
        {
            var value = property.Value.ValueKind == JsonValueKind.Null ? "n/a" : property.Value.ToString();
            return prefix + JsonNamingPolicy.SnakeCaseLower.ConvertName(property.Name) + "=" +
                OneLineText.Flatten(value, TextFieldOptions);
        });
        output.WriteLine($"form={Form}\t{string.Join('\t', fields)}");
    }

    private sealed record Attempt(string Goal, string Id, string Prefix, DateTimeOffset Start, DateTimeOffset? NextStart,
        IReadOnlyCollection<string> PriorLanes);
    private sealed record AttemptMetadata(DateTimeOffset? StartedAt, string? Kind);
    private sealed record Receipt(string Goal, string Lane, string? AttemptId, DateTimeOffset? RecordedAt, string? Placement,
        bool HasOfferOutcome, GateLoadSample Wall, GateLoadSample Cpu);
    private sealed record ReasonCount(string Reason, int Count);
    private sealed record ReplayRow(string Attempt, string Goal, DateTimeOffset StartedAt, string Outcome)
    {
        public int? Slots { get; init; }
        public string[] Lanes { get; init; } = [];
        public string[] PriorFirstLanes { get; init; } = [];
        public string? PromotedLane { get; init; }
        public double? RecordedWallMs { get; init; }
        public double? PriorFirstWallMs { get; init; }
        public double? RecordedCpuMs { get; init; }
        public double? PriorFirstCpuMs { get; init; }
        public double? WallDeltaMs { get; init; }
        public double? CpuDeltaMs { get; init; }
        public double? WallChangePercent { get; init; }
        public string? SkipReason { get; init; }
        public Replay.LaneExclusion[] LaneExclusions { get; init; } = [];
    }
}
