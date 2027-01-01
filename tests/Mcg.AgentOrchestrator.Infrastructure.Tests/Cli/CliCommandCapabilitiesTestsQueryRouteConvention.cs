using Mcg.AgentOrchestrator.App.Cli;
using Xunit;

// Parallel-safe: these facts inspect only argv and the read-only verb set.
public sealed class CliCommandCapabilitiesTestsQueryRouteConvention
{
    internal const string BriefExportFileName = "served-brief.md";

    private static readonly IReadOnlyDictionary<string, string[][]> ServedForms =
        new Dictionary<string, string[][]>(StringComparer.OrdinalIgnoreCase)
        {
            ["tasks"] = [["tasks"], ["tasks", "abc10000"], ["tasks", "--goal", "abc10000", "role", "Developer"]],
            ["brief-export"] = [["brief-export", "abc10000", "--file", BriefExportFileName]],
            ["planner-evidence"] = [["planner-evidence", "abc10000"]],
            ["task"] = [["task", "abc10000"]],
            ["verifications"] = [["verifications", "abc10000", "1"], ["verifications", "--goal", "abc10000", "1"], ["verifications", "1"]],
            ["agents"] = [["agents"]],
            ["provider-connections"] = [["provider-connections"], ["provider-connections", "--json"]],
            ["finding"] = [["finding", "query-route-finding"]],
            ["status"] = [["status", "abc10000"], ["status"],
                ["status", "abc10000", "--tasks-only"], ["status", "--tasks-only", "abc10000"], ["status", "--tasks-only"]],
            ["readiness"] = [["readiness", "abc10000"], ["readiness"]],
            ["goals"] = [["goals"], ["goals", "--active", "--json"], ["goals", "--epic", "Board"], ["goals", "--epic=Board"],
                ["goals", "subscribe", "abc10000", "--once"], ["goals", "subscribe", "--goal-prefix", "abc10000", "--once"]],
            ["monitor-goal"] = [["monitor-goal", "abc10000", "--once"], ["monitor-goal", "abc10000", "--once", "--format", "ndjson"]],
            ["monitor"] = [["monitor", "abc10000"], ["monitor"]],
            ["failure-clusters"] = [["failure-clusters"]],
            ["storage-health"] = [["storage-health"], ["storage-health", "--json"]],
            ["gate-stats"] = [["gate-stats", "lanes"], ["gate-stats", "lanes", "--last", "5", "--json"],
                ["gate-stats", "classes"], ["gate-stats", "classes", "--last", "5", "--lane", "infrastructure-tests-remainder", "--top", "3", "--json"],
                ["gate-stats", "compare", "--before", "2026-10-01T00:00:00Z", "--after", "2026-10-02T00:00:00Z"],
                ["gate-stats", "compare", "--before", "2026-10-01T00:00:00Z", "--after", "2026-10-02T00:00:00Z", "--last", "5", "--json"],
                ["gate-stats", "flakes"], ["gate-stats", "flakes", "--last", "5", "--top", "3", "--json"]],
            ["build-attribution"] = [["build-attribution"]],
            ["intent-coverage"] = [["intent-coverage"]],
            ["remote-executors"] = [["remote-executors"]],
            ["round-value"] = [["round-value"]],
            ["logs"] = [["logs", "abc10000", "1"], ["logs", "--goal", "abc10000", "1"], ["logs", "1", "--goal", "abc10000"], ["logs", "abc10000", "1", "stdout"]],
            ["doctor"] = [["doctor"]],
            ["tenant"] = [["tenant"]],
            ["board-simulate"] = [["board-simulate", "--day", "2026-10-15"]],
            ["epic-outcome-proposals"] = [["epic-outcome-proposals"], ["epic-outcome-proposals", "--json"]],
            ["epic-plan"] = [["epic-plan", "Board"], ["epic-plan", "Board", "--json"]],
            ["architecture"] = [["architecture"]],
            ["config"] = [["config", "agents"], ["config", "profiles"], ["config", "policy"], ["config", "doctor"]],
            ["model-outcomes"] = [["model-outcomes"]],
            ["backlog-list"] = [["backlog-list"]],
            ["backlog-show"] = [["backlog-show", "abc10000"]],
            ["backlog-similar"] = [["backlog-similar", "query"]],
            ["why"] = [["why", "abc10000"], ["why", "abc10000", "--json"]],
            ["goal-events"] = [["goal-events", "abc10000"]],
            ["timeline"] = [["timeline", "abc10000"]],
            ["next"] = [["next", "--full", "abc10000"], ["next", "abc10000"], ["next"],
                ["next", "abc10000", "--autonomy", "observe"], ["next", "abc10000", "--autonomy-policy", "observe"],
                ["next", "--autonomy", "observe"], ["next", "--autonomy-policy", "observe"]],
            ["loop-health"] = [["loop-health"], ["loop-health", "--last", "5"]],
            ["operator-inbox"] = [["operator-inbox"], ["operator-inbox", "abc10000"], ["operator-inbox", "abc10000", "--show-acknowledged"]],
            ["durations"] = [["durations"], ["durations", "--by-model", "--since", "2026-10-01"]],
            ["dispatch-value"] = [["dispatch-value"], ["dispatch-value", "--since", "2026-10-01"]],
            ["provenance"] = [["provenance"]],
            ["brief"] = [["brief", "abc10000", "1"], ["brief", "--goal", "abc10000", "1"]]
        };

    private static readonly IReadOnlyDictionary<string, string> Exemptions =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["owner-digest"] = "Served at startup before the persistent runner.",
            ["branch-report"] = "Served at startup before the persistent runner.",
            ["context-usage"] = "Served at startup before the persistent runner.",
            ["impact-replay"] = "Served at startup before the persistent runner."
        };

    private static readonly (string[] Args, string Reason)[] WriterPathForms =
    [
        (["status", "abc10000", "--tasks-only", "--tasks-only"], "Repeated tasks-only flags keep the writer path."),
        (["status", "abc10000", "extra", "--tasks-only"], "Extra positional arguments keep the writer path."),
    ];

    [Fact]
    public void QueryOnlyVerbs_TableMembership_FormsAnExactPartition()
    {
        var failures = new List<string>();
        foreach (var verb in CliCommandCapabilities.QueryOnlyVerbs)
        {
            if (ServedForms.ContainsKey(verb) == Exemptions.ContainsKey(verb))
                failures.Add($"{verb}: must appear in exactly one of ServedForms and Exemptions.");
        }

        foreach (var verb in ServedForms.Keys.Concat(Exemptions.Keys))
        {
            if (!CliCommandCapabilities.QueryOnlyVerbs.Contains(verb))
                failures.Add($"{verb}: table key is outside QueryOnlyVerbs.");
        }

        AssertNoFailures(failures);
    }

    [Fact]
    public void ServedForms_ListedArguments_SelectReadOnlyRouteAndQueryComposition()
    {
        var failures = new List<string>();
        foreach (var (verb, forms) in ServedForms)
        {
            if (forms.Length == 0)
                failures.Add($"{verb}: needs at least one pure-read form.");

            foreach (var args in forms)
            {
                var form = string.Join(" ", args);
                if (args.Length == 0 || !verb.Equals(args[0], StringComparison.OrdinalIgnoreCase))
                    failures.Add($"{verb}: form '{form}' must begin with its table key.");
                if (!CliReadOnlyCommandRunner.IsReadOnlyCommand(args))
                    failures.Add($"{form}: read-only route declined ServedForms entry.");
                if (CliCommandCapabilities.Classify(args) != CliCommandCapability.QueryOnly)
                    failures.Add($"{form}: ServedForms entry must classify QueryOnly.");
            }
        }

        AssertNoFailures(failures);
    }

    [Fact]
    public void Exemptions_BareForms_PinFourReasonedQueryOnlyExceptions()
    {
        string[] expected = ["owner-digest", "context-usage", "impact-replay", "branch-report"];
        var failures = new List<string>();
        foreach (var verb in expected)
        {
            if (!Exemptions.ContainsKey(verb))
                failures.Add($"{verb}: required exemption is missing.");
        }

        foreach (var (verb, reason) in Exemptions)
        {
            if (!expected.Contains(verb, StringComparer.OrdinalIgnoreCase))
                failures.Add($"{verb}: unexpected exemption.");
            if (string.IsNullOrWhiteSpace(reason))
                failures.Add($"{verb}: exemption needs a reason.");
            if (CliReadOnlyCommandRunner.IsReadOnlyCommand([verb]))
                failures.Add($"{verb}: bare exempt form unexpectedly selects the read-only route.");
            if (CliCommandCapabilities.Classify([verb]) != CliCommandCapability.QueryOnly)
                failures.Add($"{verb}: bare exempt form must retain QueryOnly composition.");
        }

        AssertNoFailures(failures);
    }

    [Fact]
    public void StartupQueries_BareForms_MatchTheirStartupPredicates()
    {
        Assert.True(CliOwnerDigestCommand.IsCommand(["owner-digest"]));
        Assert.True(CliContextUsageCommand.IsCommand(["context-usage"]));
        Assert.True(CliImpactReplayCommand.IsCommand(["impact-replay"]));
    }

    [Fact]
    public void WriterPathForms_ListedArguments_RetainQueryOnlyComposition()
    {
        var failures = new List<string>();
        foreach (var (args, reason) in WriterPathForms)
        {
            var form = string.Join(" ", args);
            if (args.Length == 0 || !CliCommandCapabilities.QueryOnlyVerbs.Contains(args[0]) ||
                !ServedForms.ContainsKey(args[0]))
                failures.Add($"{form}: writer-path form must name a served QueryOnly verb.");
            if (string.IsNullOrWhiteSpace(reason))
                failures.Add($"{form}: writer-path form needs a reason.");
            if (CliReadOnlyCommandRunner.IsReadOnlyCommand(args))
                failures.Add($"{form}: writer-path form unexpectedly selects the read-only route.");
            if (CliCommandCapabilities.Classify(args) != CliCommandCapability.QueryOnly)
                failures.Add($"{form}: writer-path form must retain QueryOnly composition.");
        }

        string[][] required = [["status", "abc10000", "--tasks-only", "--tasks-only"]];
        foreach (var args in required)
        {
            if (!WriterPathForms.Any(form => form.Args.SequenceEqual(args, StringComparer.OrdinalIgnoreCase)))
                failures.Add($"{string.Join(" ", args)}: required writer-path form is missing.");
        }

        AssertNoFailures(failures);
    }

    [Fact]
    public void BacklogDepends_WriteForms_SelectExecutionComposition()
    {
        string[][] forms =
        [
            ["backlog-depends", "abc", "--on", "def"],
            ["backlog-depends", "abc", "--remove", "def"],
            ["backlog-depends", "abc", "--clear"]
        ];
        var failures = new List<string>();
        foreach (var args in forms)
        {
            if (CliCommandCapabilities.Classify(args) != CliCommandCapability.Execution)
                failures.Add($"{string.Join(" ", args)}: backlog dependency writes must classify Execution.");
        }

        AssertNoFailures(failures);
    }

    [Fact]
    public void BacklogReads_ExistingForms_RetainQueryOnlyComposition()
    {
        Assert.Equal(CliCommandCapability.QueryOnly, CliCommandCapabilities.Classify(["backlog-list"]));
        Assert.Equal(CliCommandCapability.QueryOnly, CliCommandCapabilities.Classify(["backlog-similar", "query"]));
    }

    private static void AssertNoFailures(List<string> failures) =>
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
}
