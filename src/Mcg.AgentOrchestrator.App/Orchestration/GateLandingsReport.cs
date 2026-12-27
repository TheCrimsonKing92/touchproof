using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using SoloOutcome = Mcg.AgentOrchestrator.App.Orchestration.ConductorParallelAcceptanceAttemptOutcome;

namespace Mcg.AgentOrchestrator.App.Cli;

internal sealed record GateLandingsSources(
    IReadOnlyList<string> BuildReceiptPaths, string HostSamplesPath, string SoloAttemptsRoot,
    string GroupedAttemptsRoot, string GoalEventsDirectory, string RemoteHealthPath)
{
    internal static GateLandingsSources FromWorkspace(OrchestratorWorkspace workspace) => new(
        BuildReceiptStorePaths.ReadPaths(workspace.ExecutionDirectory, workspace.OrchestratorDirectory),
        GateHostSampleLedger.ResolveStorePath(workspace.ExecutionDirectory),
        Path.Combine(workspace.OrchestratorDirectory, "acceptance-gate-attempts"),
        Path.Combine(workspace.OrchestratorDirectory, "grouped-gate-attempts"),
        workspace.GoalLifecycleEventsDirectory,
        RemoteExecutorHealthLedger.ResolveStorePath(workspace.ExecutionDirectory));
}

internal sealed record GateLandingsReport(
    IReadOnlyList<GateLandingsReport.Landing> Landings,
    IReadOnlyDictionary<string, GateLandingsReport.Statistics> Fleet)
{
    public string DurationUnit => "seconds";
    public string CpuUnit => "seconds";
    public string GateFleetTotals => "Full distinct attempts, including shares of members outside the listed landings.";

    internal sealed record Measurement(double? Value, int UnknownContributors)
    {
        public bool Partial => Value.HasValue && UnknownContributors > 0;
    }

    internal sealed record Statistics(double? Median, double? P95, double? Total, int Unknown, int UnknownContributors)
    {
        public bool Partial => Total.HasValue && UnknownContributors > 0;
    }

    internal sealed record Dispatches(int Count, int Retries);
    internal sealed record Builds(int ReceiptCount, Measurement CpuSeconds);
    internal sealed record Gates(double AttemptCount, Measurement JobCpuSeconds, Measurement ProcessesCreated);
    internal sealed record Remote(double RecordCount, Measurement CpuSeconds);
    internal sealed record Landing(
        string GoalId, DateTimeOffset? LandedAt, double? LeadTimeSeconds,
        int DispatchesWithoutRole, IReadOnlyDictionary<string, Dispatches> Dispatches,
        IReadOnlyDictionary<string, Builds> Builds, IReadOnlyDictionary<string, Gates> Gates, Remote Remote);

    private enum GateOutcome { Unclassified, Passed, Failed }

    private sealed record GoalEvent(string Kind, DateTimeOffset? At, string? Role);
    private sealed record GoalHistory(string Id, DateTimeOffset? LandedAt, DateTimeOffset? CreatedAt, GoalEvent[] Dispatches);
    private sealed record AttemptRecord(string Id, string[] Members, DateTimeOffset? StartedAt, DateTimeOffset? UpdatedAt,
        GateOutcome Outcome, GateHostHeadroomReport.Gate? Host = null);
    private sealed record Attempt(string Id, string[] Members, DateTimeOffset? StartedAt, GateOutcome Outcome, double? CpuSeconds, double? ProcessesCreated);
    private sealed record AttemptShare(Attempt Attempt, double Share);

    private static readonly JsonSerializerOptions SoloJson = new(JsonSerializerDefaults.Web);
    private static readonly GateOutcome[] GateOutcomes = [GateOutcome.Passed, GateOutcome.Failed, GateOutcome.Unclassified];

    internal static GateLandingsReport Build(GateLandingsSources sources, int last, Func<string, IEnumerable<string>> readLines)
    {
        var histories = ReadHistories(sources.GoalEventsDirectory, readLines)
            .OrderByDescending(goal => goal.LandedAt).ThenBy(goal => goal.Id, StringComparer.Ordinal)
            .Take(last).ToArray();
        var landedAtByGoal = histories.ToDictionary(goal => goal.Id, goal => goal.LandedAt, StringComparer.Ordinal);
        var builds = sources.BuildReceiptPaths.SelectMany(path => ReadOptional(path, readLines))
            .Select(line => BuildReceipt.TryParse(line, out var receipt) ? receipt : null)
            .OfType<BuildReceipt>()
            .Where(receipt => receipt.GoalId is { } id && landedAtByGoal.TryGetValue(id, out var landedAt) &&
                ThroughLanding(receipt.RecordedAt, landedAt))
            .ToLookup(receipt => receipt.GoalId!, StringComparer.Ordinal);
        var hosts = GateHostHeadroomReport.Parse(ReadOptional(sources.HostSamplesPath, readLines), int.MaxValue, Environment.ProcessorCount)
            .Gates.GroupBy(gate => gate.AttemptId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.MaxBy(gate => gate.ObservedAt)!, StringComparer.Ordinal);
        var attempts = ReadAttempts(sources, hosts, readLines).ToArray();
        var fleetAttempts = attempts
            .Where(attempt => attempt.Members.Any(id => landedAtByGoal.TryGetValue(id, out var landedAt) &&
                ThroughLanding(attempt.StartedAt, landedAt)))
            .ToArray();
        var attemptsByGoal = fleetAttempts.SelectMany(attempt => attempt.Members
                .Where(id => landedAtByGoal.TryGetValue(id, out var landedAt) && ThroughLanding(attempt.StartedAt, landedAt))
                .Select(id => (Id: id, Share: new AttemptShare(attempt, 1d / attempt.Members.Length))))
            .ToLookup(entry => entry.Id, entry => entry.Share, StringComparer.Ordinal);
        var remoteRecords = ReadOptional(sources.RemoteHealthPath, readLines)
            .Select(RemoteExecutorHealthLedger.TryParse).OfType<RemoteExecutorHealthRecord>();
        var remote = GateLandingsRemoteLanes.Join(remoteRecords,
            attempts.Select(attempt => (attempt.Id, attempt.Members, attempt.StartedAt)), landedAtByGoal);
        var roles = Dimensions(histories.SelectMany(goal => goal.Dispatches.Select(item => item.Role).OfType<string>()));
        var buildsByOrigin = builds.SelectMany(group => group).ToLookup(receipt => receipt.Origin, StringComparer.Ordinal);
        var origins = Dimensions(buildsByOrigin.Select(group => group.Key));

        var landings = histories.Select(goal =>
            BuildLanding(goal, builds[goal.Id], attemptsByGoal[goal.Id], roles, origins, remote.ByGoal[goal.Id])).ToArray();
        var fleetGates = SummarizeGates(fleetAttempts.Select(attempt => new AttemptShare(attempt, 1)));
        var totals = GateMetrics(fleetGates).Concat(RemoteMetrics(remote.Fleet))
            .ToDictionary(metric => metric.Key, metric => metric.Value, StringComparer.Ordinal);
        foreach (var origin in origins)
            totals.Add($"builds.{origin}.cpuSeconds", BuildCpuSeconds(buildsByOrigin[origin]));
        var fleet = landings.SelectMany(LandingMetrics).ToLookup(metric => metric.Key, metric => metric.Value, StringComparer.Ordinal);
        var metricNames = fleet.Select(group => group.Key).Union(
            new[] { "leadTimeSeconds", "dispatchesWithoutRole" }.Concat(totals.Keys), StringComparer.Ordinal);
        return new(landings, metricNames.ToDictionary(metric => metric, metric => Summarize(fleet[metric], totals.GetValueOrDefault(metric)),
            StringComparer.Ordinal));
    }

    private static Landing BuildLanding(GoalHistory goal, IEnumerable<BuildReceipt> receipts, IEnumerable<AttemptShare> attempts,
        string[] roles, string[] origins, Remote remote)
    {
        double? leadTime = goal.CreatedAt is { } created && goal.LandedAt is { } landed && created <= landed
            ? (landed - created).TotalSeconds : null;
        var dispatches = goal.Dispatches.ToLookup(item => item.Role, StringComparer.Ordinal);
        var builds = receipts.ToLookup(receipt => receipt.Origin, StringComparer.Ordinal);
        return new(goal.Id, goal.LandedAt, leadTime, dispatches[null].Count(),
            roles.ToDictionary(role => role, role =>
            {
                var count = dispatches[role].Count();
                return new Dispatches(count, Math.Max(0, count - 1));
            }, StringComparer.Ordinal),
            origins.ToDictionary(origin => origin, origin =>
                new Builds(builds[origin].Count(), BuildCpuSeconds(builds[origin])),
                StringComparer.Ordinal),
            SummarizeGates(attempts), remote);
    }

    private static IReadOnlyDictionary<string, Gates> SummarizeGates(IEnumerable<AttemptShare> attempts)
    {
        var buckets = attempts.ToLookup(item => item.Attempt.Outcome);
        return GateOutcomes.ToDictionary(outcome => outcome.ToString().ToLowerInvariant(), outcome =>
            new Gates(buckets[outcome].Sum(item => item.Share),
                Sum(buckets[outcome].Select(item => AsMeasurement(item.Attempt.CpuSeconds * item.Share))),
                Sum(buckets[outcome].Select(item => AsMeasurement(item.Attempt.ProcessesCreated * item.Share)))),
            StringComparer.Ordinal);
    }

    private static IEnumerable<KeyValuePair<string, Measurement>> LandingMetrics(Landing landing)
    {
        yield return new("leadTimeSeconds", AsMeasurement(landing.LeadTimeSeconds));
        yield return new("dispatchesWithoutRole", new(landing.DispatchesWithoutRole, 0));
        foreach (var (role, dispatches) in landing.Dispatches)
        {
            yield return new($"dispatches.{role}.count", new(dispatches.Count, 0));
            yield return new($"dispatches.{role}.retries", new(dispatches.Retries, 0));
        }
        foreach (var (origin, builds) in landing.Builds)
        {
            yield return new($"builds.{origin}.receiptCount", new(builds.ReceiptCount, 0));
            yield return new($"builds.{origin}.cpuSeconds", builds.CpuSeconds);
        }
        foreach (var metric in GateMetrics(landing.Gates))
            yield return metric;
        foreach (var metric in RemoteMetrics(landing.Remote))
            yield return metric;
    }

    private static IEnumerable<KeyValuePair<string, Measurement>> RemoteMetrics(Remote remote)
    {
        yield return new("remote.recordCount", new(remote.RecordCount, 0));
        yield return new("remote.cpuSeconds", remote.CpuSeconds);
    }

    private static IEnumerable<KeyValuePair<string, Measurement>> GateMetrics(IReadOnlyDictionary<string, Gates> gates)
    {
        foreach (var (outcome, bucket) in gates)
        {
            yield return new($"gates.{outcome}.attemptCount", new(bucket.AttemptCount, 0));
            yield return new($"gates.{outcome}.jobCpuSeconds", bucket.JobCpuSeconds);
            yield return new($"gates.{outcome}.processesCreated", bucket.ProcessesCreated);
        }
    }

    private static Measurement AsMeasurement(double? value) => new(value, value.HasValue ? 0 : 1);

    private static Measurement BuildCpuSeconds(IEnumerable<BuildReceipt> receipts) =>
        Sum(receipts.Select(receipt => AsMeasurement(receipt.CpuMs / 1000)));

    private static Measurement Sum(IEnumerable<Measurement> values)
    {
        double? total = null;
        var unknown = 0;
        foreach (var value in values)
        {
            if (value.Value is { } measured) total = (total ?? 0) + measured;
            unknown += value.UnknownContributors;
        }

        return new(unknown == 0 ? total ?? 0 : total, unknown);
    }

    private static Statistics Summarize(IEnumerable<Measurement> values, Measurement? distinctTotal)
    {
        var rows = values.ToArray();
        var complete = rows.Where(value => value.Value.HasValue && value.UnknownContributors == 0)
            .Select(value => value.Value!.Value).Order().ToArray();
        var total = distinctTotal ?? Sum(rows);
        var count = complete.Length;
        var middle = count / 2;
        double? median = count switch
        {
            0 => null,
            _ when count % 2 != 0 => complete[middle],
            _ => complete[middle - 1] + (complete[middle] - complete[middle - 1]) / 2
        };
        double? p95 = count == 0 ? null : complete[(int)Math.Ceiling(0.95 * count) - 1];
        return new(median, p95, total.Value, rows.Length - count, total.UnknownContributors);
    }

    private static IEnumerable<GoalHistory> ReadHistories(string root, Func<string, IEnumerable<string>> readLines)
    {
        foreach (var path in EnumerateFiles(() => Directory.EnumerateFiles(root, "*.jsonl")))
        {
            var id = Path.GetFileNameWithoutExtension(path);
            var events = new List<GoalEvent>();
            var cursors = new HashSet<long>();
            foreach (var line in readLines(path))
            {
                try
                {
                    using var document = JsonDocument.Parse(line);
                    var item = document.RootElement;
                    var kind = StringField(item, "eventType");
                    if (StringField(item, "goalId") != id ||
                        kind is not ("GoalCreated" or "GoalLanded" or "TaskDispatched") ||
                        (item.TryGetProperty("cursor", out var cursor) && cursor.ValueKind == JsonValueKind.Number &&
                            cursor.TryGetInt64(out var identity) && !cursors.Add(identity))) continue;
                    var at = item.TryGetProperty("timestamp", out var timestamp) && timestamp.ValueKind == JsonValueKind.String &&
                        timestamp.TryGetDateTimeOffset(out var time) ? time : (DateTimeOffset?)null;
                    var role = StringField(item, "role");
                    events.Add(new(kind, at, string.IsNullOrWhiteSpace(role) ? null : role));
                }
                catch (Exception error) when (error is JsonException or InvalidOperationException)
                { /* An incomplete or malformed journal line does not describe an event. */ }
            }

            var landings = events.Where(item => item.Kind == "GoalLanded").ToArray();
            if (landings.Length == 0) continue;
            var landedAt = landings.Max(item => item.At);
            yield return new(id, landedAt, events.Where(item => item.Kind == "GoalCreated").Select(item => item.At).Min(),
                events.Where(item => item.Kind == "TaskDispatched" && ThroughLanding(item.At, landedAt)).ToArray());
        }
    }

    private static IEnumerable<Attempt> ReadAttempts(GateLandingsSources sources,
        IReadOnlyDictionary<string, GateHostHeadroomReport.Gate> hosts, Func<string, IEnumerable<string>> readLines)
    {
        var solo = EnumerateFiles(() => AttemptReceiptEnumerator.Enumerate(sources.SoloAttemptsRoot))
            .Select(path => DeserializeAttempt<ConductorParallelAcceptanceAttempt>(path, readLines, SoloJson))
            .OfType<ConductorParallelAcceptanceAttempt>()
            .Where(item => item.Kind == ConductorParallelAcceptanceAttemptCoordinator.GateDispatchKind)
            .Select(item => new AttemptRecord(item.AttemptId, [item.GoalId], Usable(item.StartedAt),
                Usable(item.CompletedAt ?? item.LastHeartbeatAt) ?? Usable(item.StartedAt), ClassifySolo(item.Outcome)));
        var grouped = EnumerateFiles(() => AttemptReceiptEnumerator.Enumerate(sources.GroupedAttemptsRoot))
            .Select(path => DeserializeAttempt<ConductorGroupedGateAttempt>(path, readLines))
            .OfType<ConductorGroupedGateAttempt>()
            .Select(item =>
            {
                var members = item.Members?.OfType<ConductorGroupedGateMember>().Select(member => member.GoalId).ToArray() ?? [];
                var start = Usable(item.StartedAt);
                var host = GateLandingsHostResolver.Resolve(hosts, item.AttemptId, members, start, item.ReconciledAt);
                return new AttemptRecord(item.AttemptId, members, start, item.ReconciledAt ?? start,
                    item.Outcome == "LaunchFailed" ? GateOutcome.Failed : ClassifyHost(host?.Outcome), host);
            });

        HostAttributionSample[]? samples = null;
        foreach (var records in solo.Concat(grouped).Where(item => !string.IsNullOrWhiteSpace(item.Id))
                     .GroupBy(item => item.Id, StringComparer.Ordinal))
        {
            var members = Dimensions(records.SelectMany(item => item.Members).Where(id => !string.IsNullOrWhiteSpace(id)));
            var selected = records.OrderByDescending(item => item.UpdatedAt).ThenByDescending(item => item.Outcome != GateOutcome.Unclassified)
                .First();
            var outcome = selected.Outcome;
            var host = selected.Host ?? hosts.GetValueOrDefault(records.Key);
            var cpu = JobCpuSeconds(host);
            var processes = ProcessesCreated(host);
            if (host is { ObservedAt: { } end, WallSeconds: { } seconds } &&
                !host.Resources.ContainsKey("userTimeTicks") && !host.Resources.ContainsKey("kernelTimeTicks") &&
                !host.Resources.ContainsKey("processesCreated"))
            {
                samples ??= ReadOptional(HostAttributionStore.Beside(sources.HostSamplesPath), readLines)
                    .Select(HostAttributionStore.Parse).OfType<HostAttributionSample>().OrderBy(sample => sample.ObservedAt).ToArray();
                (cpu, processes) = GateOwnerTotals(samples, end, seconds);
            }
            yield return new(records.Key, members, records.Min(item => item.StartedAt), outcome, cpu, processes);
        }
    }

    private static (double? Cpu, double? Processes) GateOwnerTotals(
        HostAttributionSample[] samples, DateTimeOffset end, double wallSeconds)
    {
        // Match the inclusive window in GateHostOwnerSplit.
        var ticks = (long)Math.Round(wallSeconds * TimeSpan.TicksPerSecond);
        var start = end.ToUniversalTime().AddTicks(-Math.Min(end.UtcTicks, ticks));
        double? cpu = 0;
        double? processes = 0;
        var found = false;
        foreach (var sample in samples)
        {
            if (sample.ObservedAt < start) continue;
            if (sample.ObservedAt > end) break;
            var gate = sample.Owners[HostAttributionSample.Gate];
            found = true;
            cpu += gate.BusyMillicores / 1000d * HostAttributionSampler.SamplePeriod.TotalSeconds;
            processes += gate.ProcessesCreated;
        }
        return found ? (cpu, processes) : (null, null);
    }

    private static T? DeserializeAttempt<T>(string path, Func<string, IEnumerable<string>> readLines,
        JsonSerializerOptions? options = null) where T : class
    {
        var text = string.Join('\n', readLines(path));
        try { return JsonSerializer.Deserialize<T>(text, options); }
        catch (JsonException) { return null; }
    }

    private static GateOutcome ClassifySolo(SoloOutcome outcome) => outcome switch
    {
        SoloOutcome.Passed => GateOutcome.Passed,
        SoloOutcome.Running or SoloOutcome.Reconciled => GateOutcome.Unclassified,
        _ => Enum.IsDefined(outcome) ? GateOutcome.Failed : GateOutcome.Unclassified
    };

    private static GateOutcome ClassifyHost(string? outcome) => outcome switch
    {
        "completed" => GateOutcome.Passed,
        "failed" or "cancelled" or "faulted" => GateOutcome.Failed,
        _ => GateOutcome.Unclassified
    };

    private static double? JobCpuSeconds(GateHostHeadroomReport.Gate? host) =>
        host is not null && GateHostHeadroomReport.TryPeak(host, "userTimeTicks", out var user) &&
        GateHostHeadroomReport.TryPeak(host, "kernelTimeTicks", out var kernel)
            ? user / TimeSpan.TicksPerSecond + kernel / TimeSpan.TicksPerSecond : null;

    private static double? ProcessesCreated(GateHostHeadroomReport.Gate? host) =>
        host is not null && GateHostHeadroomReport.TryPeak(host, "processesCreated", out var peak) ? peak : null;

    private static DateTimeOffset? Usable(DateTimeOffset at) => at == default ? null : at;
    internal static bool ThroughLanding(DateTimeOffset? at, DateTimeOffset? landedAt) =>
        at is null || landedAt is null || at <= landedAt;

    private static string? StringField(JsonElement item, string name) => item.ValueKind == JsonValueKind.Object &&
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string[] Dimensions(IEnumerable<string> keys) => keys.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    private static string[] EnumerateFiles(Func<IEnumerable<string>> enumerate)
    {
        try { return enumerate().Order(StringComparer.Ordinal).ToArray(); }
        catch (DirectoryNotFoundException) { return []; }
    }

    private static IEnumerable<string> ReadOptional(string path, Func<string, IEnumerable<string>> readLines)
    {
        // File.Exists also returns false on some access errors. Preserve those errors.
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        if ((attributes & FileAttributes.Directory) != 0)
            throw new IOException($"Expected a ledger file at '{path}' but found a directory.");
        return readLines(path);
    }
}
