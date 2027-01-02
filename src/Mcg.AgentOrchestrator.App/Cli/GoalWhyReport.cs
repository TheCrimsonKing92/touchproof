using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Plan = Mcg.AgentOrchestrator.App.Orchestration.ConductorSpeculativeAcceptancePlan;

namespace Mcg.AgentOrchestrator.App.Cli;

internal sealed record GoalWhyReport(string GoalId, string Status, DateTimeOffset ObservedAt,
    DateTimeOffset? StateSince, TimeSpan? StateAge, IReadOnlyList<GoalWhyReport.Blocker> Blockers,
    IReadOnlyList<GoalWhyReport.Intent> Intents, GoalWhyReport.CohortPosition PlanPosition)
{
    internal sealed record Blocker(string Mechanism, string Identity, string Detail, string Owner,
        string? NextAction, string Release, string BoundedExit, DateTimeOffset? Since, string Wait,
        DateTimeOffset? Deadline);

    internal sealed record Intent(string Id, string Verb, string Status, DateTimeOffset CreatedAt, string? TaskId);
    internal sealed record CohortPosition(string Description, Plan.PlanEntry? Entry = null, int? Tick = null,
        DateTimeOffset? RecordedAt = null, string? Capacity = null, int? Omitted = null);

    internal static GoalWhyReport Read(Goal goal, IEnumerable<HumanInputRequest> requests,
        OrchestratorWorkspace workspace, DateTimeOffset now)
    {
        var id = goal.Id.Value;
        var plan = LatestPlan(workspace.LogDirectory, id);
        var waits = requests.Where(item => item.GoalId == goal.Id).ToArray();
        var blockers = new List<Blocker>();

        void Add(string mechanism, string identity, string detail, DateTimeOffset? since,
            string? owner = null, string? action = null, string? release = null)
        {
            var fallback = ConductorHoldKindDescriptor.Unknown;
            var descriptor = ConductorHoldKindDescriptor.Find(mechanism) ?? fallback;
            blockers.Add(new(mechanism, identity, detail,
                Usable(owner) ?? descriptor.Owner ?? descriptor.NextAction?.Actor ?? fallback.Owner!,
                Usable(action) ?? descriptor.NextAction?.Verb ?? fallback.NextAction!.Value.Verb,
                Usable(release) ?? descriptor.Release ?? fallback.Release!,
                descriptor?.Exit ?? "no recorded exit", since,
                since.HasValue ? (now - since.Value).ToString("c") : "wait unavailable",
                since + descriptor?.Budget));
        }

        var hold = goal.LandingBlocker;
        var kind = hold is null ? null : ConductorHoldKindDescriptor.Find(hold.Kind);
        if (hold is not null)
            Add(hold.Kind, hold.Identity, hold.Detail, hold.Since, kind?.Owner ?? hold.NextActor, hold.NextVerb);

        var entry = plan.Entry;
        var matchingRequests = entry?.RequestId is { Length: > 0 } prefix
            ? waits.Where(item => item.Id.Value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray()
            : [];
        var held = matchingRequests.Length == 1 ? matchingRequests[0] : null;
        var linkedWait = entry?.Reason == nameof(GateReadyCandidateExclusionReason.LandingHeld) &&
            held is { IsCompleted: false };
        foreach (var wait in waits.Where(item => !item.IsCompleted))
        {
            var linked = linkedWait && wait == held;
            Add(linked ? entry!.Reason! : wait.Kind.ToString(), wait.Id.Value,
                linked ? $"{entry!.Token} {wait.Question}" : wait.Question, wait.RequestedAt,
                wait.EvidenceOwner ?? "operator", wait.ResumeCommand, "answer the open request");
        }

        var running = kind?.Kind == nameof(ConductorHoldOwner.BackgroundAttempt);
        var obligations = goal.OutstandingCriterionEvidenceObligations;
        var fullGate = obligations.Where(item => running && item.RequiredScope == CriterionEvidenceScopes.FullAcceptanceGate).ToArray();
        if (fullGate.Length > 0)
        {
            var attempt = RunningAttempt(hold!);
            Add("criterion-evidence", attempt,
                $"{fullGate.Length} {CriterionEvidenceScopes.FullAcceptanceGate} criteria for running attempt {attempt}",
                fullGate.Min(item => item.RecordedAt), kind!.Owner, kind.NextAction?.Verb, kind.Release);
        }
        foreach (var item in obligations.Except(fullGate))
            Add("criterion-evidence", item.Id, $"{item.DisplayLabel} {item.State} {item.RequiredScope}",
                item.RecordedAt, item.Owner.ToString(), release: $"record evidence for {item.RequiredScope}");

        if (!linkedWait && entry?.Reason is { } reason)
        {
            var since = reason == nameof(GateReadyCandidateExclusionReason.EvidenceTranscriptionPending)
                ? held?.AnsweredAt : held?.RequestedAt;
            Add(reason, held?.Id.Value ?? entry.RequestId ?? entry.Prefix, entry.Token!, since ?? plan.RecordedAt);
        }

        var started = StateStart(workspace.GoalLifecycleEventsDirectory, goal);
        return new(id, goal.Status.ToString(), now, started, now - started, blockers,
            ReadIntents(workspace, id), plan);
    }

    private static string? Usable(string? value) =>
        string.IsNullOrWhiteSpace(value) || value.Trim().ToLowerInvariant() is "unknown" or "unmapped" or "owner unknown"
            ? null : value;

    private static string RunningAttempt(GoalLandingBlocker hold)
    {
        const string marker = "attempt=";
        var index = hold.Detail.LastIndexOf(marker, StringComparison.Ordinal);
        if (index >= 0 && Usable(hold.Detail[(index + marker.Length)..].Split(' ', ';')[0]) is { } id)
            return id;

        return hold.Identity;
    }

    private static Intent[] ReadIntents(OrchestratorWorkspace workspace, string id)
    {
        if (!File.Exists(Path.Combine(workspace.OrchestratorDirectory, SqliteOperatorIntentStore.DatabaseFileName)))
            return [];
        var store = SqliteOperatorIntentStore.OpenExisting(workspace.OrchestratorDirectory, workspace.LogDirectory);
        return store.ListForGoalAsync(id, int.MaxValue).GetAwaiter().GetResult()
            .Where(item => item.Status is OperatorIntentStatus.Pending or OperatorIntentStatus.Claimed)
            .Select(item => new Intent(item.Id, item.Verb, item.Status.ToString(), item.CreatedAt, item.TaskId)).ToArray();
    }

    private static DateTimeOffset? StateStart(string directory, Goal goal)
    {
        DateTimeOffset? since = null;
        foreach (var row in Records(GoalEventFilePaths.GoalFile(directory, goal.Id.Value), "goal-status-transition"))
        {
            if (Text(row, "eventType") == "goal-status-transition" && Timestamp(row) is { } at)
                since = at;
        }
        return since ?? (goal.Status == GoalStatus.Draft
            ? goal.Timeline.FirstOrDefault(item => item.Kind == ProgressKind.GoalCreated)?.OccurredAt : null);
    }

    private static CohortPosition LatestPlan(string directory, string id)
    {
        var path = Path.Combine(directory, ConductEventLogWriter.CurrentFileName);
        var latest = new CohortPosition("no recorded plan line");
        foreach (var file in ConductEventLogGenerations.OldestFirst(path, DateTimeOffset.MinValue))
        foreach (var row in Records(file, "SPECULATIVE_COHORT_PLAN"))
        {
            if (Text(row, "eventKind") != "speculative-cohort-plan" || Timestamp(row) is not { } at ||
                Text(row, "detail") is not { } detail || Plan.ParseReceipt(detail) is not { } receipt ||
                receipt.Locate(id) is not { } entry)
                continue;
            var description = entry.Position is { } position
                ? $"member {position} of {receipt.Entries.Count(item => item.Position.HasValue)}"
                : $"{entry.Disposition} {entry.Token}";
            latest = new(description, entry, receipt.Tick, at, receipt.Capacity, receipt.Omitted);
        }
        return latest;
    }

    private static IEnumerable<JsonElement> Records(string file, string marker)
    {
        foreach (var line in ConductEventLogGenerations.ReadFileLines(file))
        {
            if (!line.Contains(marker, StringComparison.Ordinal)) continue;
            JsonDocument document;
            try { document = JsonDocument.Parse(line); }
            catch (JsonException) { continue; }
            using (document)
            {
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                    yield return document.RootElement;
            }
        }
    }

    private static string? Text(JsonElement row, string key) =>
        row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static DateTimeOffset? Timestamp(JsonElement row) =>
        row.TryGetProperty("timestamp", out var value) && value.ValueKind == JsonValueKind.String &&
        value.TryGetDateTimeOffset(out var at) ? at : null;

    internal void WriteTo(TextWriter output)
    {
        output.WriteLine($"goal {GoalId} status={Status} since={StateSince:O} age={StateAge?.ToString("c") ?? "unavailable"} at={ObservedAt:O}");
        output.WriteLine($"cohort {PlanPosition.Description}" + (PlanPosition.RecordedAt is { } at
            ? $" tick={PlanPosition.Tick} recorded={at:O} capacity={PlanPosition.Capacity} omitted={PlanPosition.Omitted}" : ""));
        foreach (var item in Blockers)
        {
            var line = $"blocker {item.Mechanism} id={item.Identity} {item.Detail} owner={item.Owner} " +
                $"next={item.NextAction ?? "unknown"} release={item.Release} exit={item.BoundedExit} wait={item.Wait} since={item.Since:O}" +
                (item.Deadline is { } deadline ? $" deadline={deadline:O}" : "");
            output.WriteLine(line.ReplaceLineEndings(" "));
        }
        foreach (var intent in Intents)
            output.WriteLine($"intent {intent.Id} {intent.Verb} {intent.Status} task={intent.TaskId} created={intent.CreatedAt:O}");
    }
}
