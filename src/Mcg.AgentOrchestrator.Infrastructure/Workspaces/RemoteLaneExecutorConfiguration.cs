using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record RemoteLaneExecutorEntry(string Id, int LeaseSeconds,
    string? Transport = null, string? RunnerAlias = null, string? AdminAlias = null,
    string? RemoteRepository = null, string? RunRoot = null, int PollSeconds = 10, int Slots = 1,
    bool OccupancyProbe = false, bool ToolsDigestCheck = false, bool AdmissionEnabled = true,
    double? CostBudget = null, int? MemoryBudgetMb = null)
{
    internal const string InvalidTestSettings = "invalid-test-settings";
    internal IReadOnlyDictionary<string, string>? TestSettings { get; init; }
    internal string? DisabledReason { get; init; }
}

internal sealed record RemoteFocusedEvidenceSettings(
    string Mode = "off", int SampleEvery = 4, int GraceSeconds = 300, string? FaultReason = null,
    string ShadowPreemption = "cancellable");

// Operator-owned, immutable for a single gate attempt. Invalid input always disables dispatch.
internal sealed record RemoteLaneExecutorConfiguration(
    IReadOnlyList<RemoteLaneExecutorEntry> Executors, IReadOnlyList<string> Lanes, string? DisabledReason)
{
    internal const int MinimumSlots = 1;
    internal const int MaximumSlots = 16;
    internal const int MinimumSampleEvery = 1;
    internal IReadOnlyDictionary<string, string>? LocalTestSettings { get; init; }
    internal string? LocalTestSettingsFault { get; init; }
    internal IReadOnlyList<string> MachineLocalResourceKeys { get; init; } = [];
    internal IReadOnlyList<string> ExecutorSerializedResourceKeys { get; init; } = [];
    internal RemoteFocusedEvidenceSettings FocusedEvidence { get; init; } = new();
    internal RemoteWorkerBuildCheckSettings WorkerBuildCheck { get; init; } = new();
    internal ExecutorScreeningSettings Screening { get; init; } = new();
    internal double GateWallGrowthThreshold { get; init; } = RemoteLaneOfferPolicy.DefaultGateWallGrowthThreshold;
    internal bool AllInfrastructureLanes { get; init; }
    internal RemoteLaneExecutorConfiguration ResolveLanes(IEnumerable<string> infrastructureLaneNames) =>
        AllInfrastructureLanes ? this with { Lanes = infrastructureLaneNames.Distinct(StringComparer.Ordinal).ToArray() } : this;
    internal bool Enabled => DisabledReason is null;
    internal static string ResolveStorePath(string worktreePath) => Path.Combine(
        AcceptancePartitionVerdictCache.ResolveHostStateRoot(worktreePath), ".orchestrator", "remote-lane-executors.json");

    internal static RemoteLaneExecutorConfiguration Load(string path)
    {
        var parsed = Parse(path);
        return parsed.DisabledReason is null && (parsed.Executors.Count == 0 || parsed.Lanes.Count == 0)
            ? Disabled("empty") with { LocalTestSettings = parsed.LocalTestSettings,
                LocalTestSettingsFault = parsed.LocalTestSettingsFault } : parsed;
    }

    internal static IReadOnlyList<RemoteLaneExecutorEntry> LoadExecutors(string path) => Parse(path).Executors;

    internal static RemoteLaneExecutorConfiguration LoadForFocusedEvidence(string path) => Parse(path);
    internal static RemoteLaneExecutorConfiguration LoadForWorkerBuildCheck(string path) => Parse(path);

    private static RemoteLaneExecutorConfiguration Parse(string path)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("executors", out var executors) || executors.ValueKind != JsonValueKind.Array ||
                !root.TryGetProperty("lanes", out var lanes) || lanes.ValueKind != JsonValueKind.Array)
                return Disabled("invalid");
            var gateWallGrowthThreshold = RemoteLaneOfferPolicy.DefaultGateWallGrowthThreshold;
            if (root.TryGetProperty("gateWallGrowthThreshold", out var growth) &&
                (growth.ValueKind != JsonValueKind.Number || !growth.TryGetDouble(out gateWallGrowthThreshold) ||
                 !double.IsFinite(gateWallGrowthThreshold) || gateWallGrowthThreshold < 0))
                return Disabled("invalid");
            var entries = new List<RemoteLaneExecutorEntry>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var executor in executors.EnumerateArray())
            {
                if (executor.ValueKind != JsonValueKind.Object ||
                    !executor.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(id.GetString()) || !ids.Add(id.GetString()!))
                    return Disabled("invalid");
                var seconds = 60;
                if (executor.TryGetProperty("leaseSeconds", out var lease))
                {
                    if (lease.ValueKind != JsonValueKind.Number || !lease.TryGetInt32(out var value))
                        return Disabled("invalid");
                    if (value > 0) seconds = value;
                }
                var slots = 1;
                var admissionEnabled = true;
                var enabledProperties = executor.EnumerateObject().Where(property => property.NameEquals("enabled")).ToArray();
                if (enabledProperties.Length > 1) return Disabled("invalid");
                if (enabledProperties.Length == 1)
                {
                    if (enabledProperties[0].Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        return Disabled("invalid");
                    admissionEnabled = enabledProperties[0].Value.GetBoolean();
                }
                if (executor.TryGetProperty("slots", out var slotCount))
                {
                    if (slotCount.ValueKind != JsonValueKind.Number || !slotCount.TryGetInt32(out slots) ||
                        slots is < MinimumSlots or > MaximumSlots)
                        return Disabled("invalid");
                }
                double? costBudget = null;
                if (executor.TryGetProperty("costBudget", out var budget))
                {
                    if (budget.ValueKind != JsonValueKind.Number || !budget.TryGetDouble(out var value) ||
                        !double.IsFinite(value) || value <= 0)
                        return Disabled("invalid");
                    costBudget = value;
                }
                int? memoryBudgetMb = null;
                if (executor.TryGetProperty("memoryBudgetMb", out var memoryBudget) &&
                    memoryBudget.ValueKind != JsonValueKind.Null)
                {
                    if (memoryBudget.ValueKind != JsonValueKind.Number || !memoryBudget.TryGetInt32(out var value) ||
                        value <= 0)
                        return Disabled("invalid");
                    memoryBudgetMb = value;
                }
                IReadOnlyDictionary<string, string>? testSettings = null;
                string? disabledReason = null;
                try
                {
                    if (executor.TryGetProperty("testSettings", out _))
                        testSettings = AcceptanceDeclaredTestSettings.Read(executor,
                            description: $"Executor '{id.GetString()}' testSettings");
                }
                catch (InvalidDataException)
                {
                    admissionEnabled = false;
                    disabledReason = RemoteLaneExecutorEntry.InvalidTestSettings;
                }
                if (!executor.TryGetProperty("transport", out var transport))
                {
                    entries.Add(new(id.GetString()!, seconds, Slots: slots, AdmissionEnabled: admissionEnabled,
                        CostBudget: costBudget, MemoryBudgetMb: memoryBudgetMb)
                        { TestSettings = testSettings, DisabledReason = disabledReason });
                    continue;
                }
                if (transport.ValueKind != JsonValueKind.String || transport.GetString() != "ssh")
                    return Disabled("invalid");
                var runner = ReadString(executor, "runnerAlias");
                var admin = ReadString(executor, "adminAlias");
                var repository = ReadString(executor, "remoteRepository");
                var runRoot = executor.TryGetProperty("runRoot", out _) ? ReadString(executor, "runRoot") : "C:/mcg-executor";
                if (!Matches(runner, "^[A-Za-z0-9][A-Za-z0-9._-]*$") ||
                    !Matches(admin, "^[A-Za-z0-9][A-Za-z0-9._-]*$") ||
                    !Matches(repository, "^[A-Za-z]:/[A-Za-z0-9._/-]+$") ||
                    !Matches(runRoot, "^[A-Za-z]:/[A-Za-z0-9._/-]+$"))
                    return Disabled("invalid");
                var pollSeconds = 10;
                if (executor.TryGetProperty("pollSeconds", out var poll))
                {
                    if (poll.ValueKind != JsonValueKind.Number || !poll.TryGetInt32(out var value))
                        return Disabled("invalid");
                    if (value > 0) pollSeconds = value;
                }
                var occupancyProbe = false;
                if (executor.TryGetProperty("occupancyProbe", out var probe))
                {
                    if (probe.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        return Disabled("invalid");
                    occupancyProbe = probe.GetBoolean();
                }
                var toolsDigestCheck = false;
                if (executor.TryGetProperty("toolsDigestCheck", out var digestCheck))
                {
                    if (digestCheck.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        return Disabled("invalid");
                    toolsDigestCheck = digestCheck.GetBoolean();
                }
                entries.Add(new(id.GetString()!, seconds, "ssh", runner, admin, repository, runRoot,
                    pollSeconds, slots, occupancyProbe, toolsDigestCheck, admissionEnabled, costBudget, memoryBudgetMb)
                    { TestSettings = testSettings, DisabledReason = disabledReason });
            }
            var names = new List<string>();
            foreach (var lane in lanes.EnumerateArray())
            {
                if (lane.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(lane.GetString()))
                    return Disabled("invalid");
                names.Add(lane.GetString()!);
            }
            var allInfrastructureLanes = names.Contains("*", StringComparer.Ordinal);
            if (allInfrastructureLanes && names.Count != 1) return Disabled("invalid");
            var keys = new List<string>();
            if (root.TryGetProperty("machineLocalResourceKeys", out var keyArray))
            {
                if (keyArray.ValueKind != JsonValueKind.Array) return Disabled("invalid");
                foreach (var key in keyArray.EnumerateArray())
                {
                    if (key.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(key.GetString()))
                        return Disabled("invalid");
                    keys.Add(key.GetString()!);
                }
            }
            var serializedKeys = new List<string>();
            if (root.TryGetProperty("executorSerializedResourceKeys", out var serializedKeyArray))
            {
                if (serializedKeyArray.ValueKind != JsonValueKind.Array) return Disabled("invalid");
                foreach (var key in serializedKeyArray.EnumerateArray())
                {
                    if (key.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(key.GetString()))
                        return Disabled("invalid");
                    serializedKeys.Add(key.GetString()!);
                }
            }
            IReadOnlyDictionary<string, string>? localTestSettings = null;
            string? localFault = null;
            try { localTestSettings = AcceptanceDeclaredTestSettings.Read(root, "localTestSettings", "localTestSettings"); }
            catch (InvalidDataException error) { localFault = error.Message; }
            return new(entries.ToArray(), names.ToArray(), null)
            {
                LocalTestSettings = localTestSettings, LocalTestSettingsFault = localFault,
                MachineLocalResourceKeys = keys.ToArray(), AllInfrastructureLanes = allInfrastructureLanes,
                ExecutorSerializedResourceKeys = serializedKeys.ToArray(),
                FocusedEvidence = ParseFocusedEvidence(root), Screening = ExecutorScreeningSettings.Parse(root),
                WorkerBuildCheck = ParseWorkerBuildCheck(root), GateWallGrowthThreshold = gateWallGrowthThreshold
            };        }
        catch (FileNotFoundException) { return Disabled("missing"); }
        catch (DirectoryNotFoundException) { return Disabled("missing"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { return Disabled("invalid"); }
    }
    private static RemoteFocusedEvidenceSettings ParseFocusedEvidence(JsonElement root)
    {
        if (!root.TryGetProperty("focusedEvidence", out var block)) return new();
        var mode = "off";
        var sampleEvery = 4;
        var graceSeconds = 300;
        var shadowPreemption = "cancellable";
        if (block.ValueKind != JsonValueKind.Object ||
            (block.TryGetProperty("shadowPreemption", out var p) &&
                (p.ValueKind != JsonValueKind.String || (shadowPreemption = p.GetString()!) is not ("cancellable" or "idle-only"))) ||
            (block.TryGetProperty("mode", out var m) &&
                (m.ValueKind != JsonValueKind.String || (mode = m.GetString()!) is not ("off" or "shadow" or "remote-first"))) ||
            (block.TryGetProperty("sampleEvery", out var s) &&
                (s.ValueKind != JsonValueKind.Number || !s.TryGetInt32(out sampleEvery) || sampleEvery < MinimumSampleEvery)) ||
            (block.TryGetProperty("graceSeconds", out var g) &&
                (g.ValueKind != JsonValueKind.Number || !g.TryGetInt32(out graceSeconds) || graceSeconds < 0)))
            return new(FaultReason: "invalid");
        return new(mode, sampleEvery, graceSeconds, ShadowPreemption: shadowPreemption);
    }
    private static RemoteWorkerBuildCheckSettings ParseWorkerBuildCheck(JsonElement root)
    {
        if (!root.TryGetProperty("workerBuildCheck", out var block)) return new();
        var mode = "off";
        var seconds = 600;
        if (block.ValueKind != JsonValueKind.Object ||
            (block.TryGetProperty("mode", out var m) &&
                (m.ValueKind != JsonValueKind.String || (mode = m.GetString()!) is not ("off" or "remote-first"))) ||
            (block.TryGetProperty("remoteSeconds", out var s) &&
                (s.ValueKind != JsonValueKind.Number || !s.TryGetInt32(out seconds) || seconds is < 60 or > 1800)))
            return new(FaultReason: "invalid");
        return new(mode, seconds);
    }
    private static RemoteLaneExecutorConfiguration Disabled(string reason) => new([], [], reason);
    private static string? ReadString(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static bool Matches(string? value, string pattern) =>
        value is not null && Regex.IsMatch(value, pattern, RegexOptions.CultureInvariant) && !value.Contains('\n');
}
