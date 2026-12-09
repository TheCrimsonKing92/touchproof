using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;

// Parallel-safe: each test owns its workspace, writers and clock.
public sealed class StandingRulingCommandTests
{
    private const string Decision = "Use the complete decision text, including the final sentence. Keep this sentence visible.";
    private const string FileIdentityId = "standing-ruling-file-identity-cache-key";
    private const string SeedSourceAnswer = "d7662ee805674bac92a66f3c9171ae8d";
    private static readonly DateTimeOffset RecordedAt = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task RecordPersistsSuppliedFields()
    {
        using var workspace = new TestWorkspace();

        var result = workspace.Run("standing-ruling", "record", "--id", "supplied-id",
            "--question-pattern", "Keep  this pattern", "--decision", Decision, "--scope", "Cache decisions",
            "--fork-kind", "external-contract", "--fork-kind", "observable-behavior",
            "--topic-key", "cache-identity", "--topic-key", "file-length",
            "--source-answer", "answer-1", "--source-goal", "goal-1", "--decider", "workspace-owner");

        AssertSuccess(result);
        var ruling = Assert.Single(await workspace.Store.ListAllAsync());
        Assert.Equal("supplied-id", ruling.Id);
        Assert.Equal("Keep  this pattern", ruling.QuestionPattern);
        Assert.Equal(Decision, ruling.Decision);
        Assert.Equal("Cache decisions", ruling.Scope.Description);
        Assert.Equal(["external-contract", "observable-behavior"], ruling.Scope.ForkKinds);
        Assert.Equal(["cache-identity", "file-length"], ruling.Scope.TopicKeys);
        Assert.Equal("answer-1", ruling.SourceAnswerId);
        Assert.Equal("goal-1", ruling.SourceGoalId);
        Assert.Equal("workspace-owner", ruling.DecidedBy);
        Assert.Equal(RecordedAt, ruling.RecordedAt);
        Assert.Equal(StandingRulingStatus.Active, ruling.Status);
        Assert.Null(ruling.StatusReason);
        Assert.Null(ruling.SupersededById);
        Assert.Null(ruling.StatusChangedAt);
    }

    [Fact]
    public async Task RecordGeneratesIdAndAllowsAnUnrestrictedTopic()
    {
        using var workspace = new TestWorkspace();
        AssertSuccess(workspace.Record());

        var ruling = Assert.Single(await workspace.Store.ListAllAsync());
        Assert.True(Guid.TryParseExact(ruling.Id, "N", out _));
        Assert.Null(ruling.Scope.TopicKeys);
    }

    [Theory]
    [InlineData("supersede", false)]
    [InlineData("supersede", true)]
    [InlineData("retire", false)]
    [InlineData("retire", true)]
    public async Task StatusChangesRequireNonBlankReason(string action, bool blankReason)
    {
        using var workspace = new TestWorkspace();
        AssertSuccess(workspace.Record("current"));
        AssertSuccess(workspace.Record("replacement"));
        List<string> args = ["standing-ruling", action, "current"];
        if (action == "supersede") args.AddRange(["--by", "replacement"]);
        if (blankReason) args.AddRange(["--reason", " "]);

        var result = workspace.Run(args.ToArray());

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("Error: --reason requires non-empty text.", result.Error.TrimEnd());
        var ruling = Assert.Single(await workspace.Store.ListAllAsync(), ruling => ruling.Id == "current");
        Assert.Equal(StandingRulingStatus.Active, ruling.Status);
        Assert.Null(ruling.StatusReason);
    }

    [Fact]
    public async Task ListsActiveByDefaultAndFullRecordsWithAll()
    {
        using var workspace = new TestWorkspace();
        AssertSuccess(workspace.Record("old"));
        AssertSuccess(workspace.Record("replacement"));
        AssertSuccess(workspace.Record("obsolete"));
        AssertSuccess(workspace.Run("standing-ruling", "supersede", "old", "--by", "replacement",
            "--reason", "Updated decision"));
        AssertSuccess(workspace.Run("standing-ruling", "retire", "obsolete", "--reason", "Scope expired"));

        var persisted = await workspace.Store.ListAllAsync();
        var superseded = Assert.Single(persisted, ruling => ruling.Id == "old");
        Assert.Equal(StandingRulingStatus.Superseded, superseded.Status);
        Assert.Equal("replacement", superseded.SupersededById);
        Assert.Equal("Updated decision", superseded.StatusReason);
        Assert.Equal(RecordedAt, superseded.StatusChangedAt);
        var retired = Assert.Single(persisted, ruling => ruling.Id == "obsolete");
        Assert.Equal(StandingRulingStatus.Retired, retired.Status);
        Assert.Equal("Scope expired", retired.StatusReason);
        Assert.Equal(RecordedAt, retired.StatusChangedAt);

        var active = workspace.Run("standing-rulings");
        AssertSuccess(active);
        Assert.Equal([RulingLine("replacement", "active")], OutputLines(active));

        var all = workspace.Run("standing-rulings", "--all");
        AssertSuccess(all);
        Assert.Equal([RulingLine("old", "superseded"), RulingLine("replacement", "active"),
            RulingLine("obsolete", "retired")], OutputLines(all));

        var activeJson = workspace.Run("standing-rulings", "--json");
        AssertSuccess(activeJson);
        using var activeDocument = JsonDocument.Parse(activeJson.Output);
        AssertJsonRuling(Assert.Single(activeDocument.RootElement.EnumerateArray()), "replacement", "active");

        var allJson = workspace.Run("standing-rulings", "--all", "--json");
        AssertSuccess(allJson);
        using var allDocument = JsonDocument.Parse(allJson.Output);
        Assert.Collection(allDocument.RootElement.EnumerateArray(),
            ruling => AssertJsonRuling(ruling, "old", "superseded"),
            ruling => AssertJsonRuling(ruling, "replacement", "active"),
            ruling => AssertJsonRuling(ruling, "obsolete", "retired"));
    }

    [Fact]
    public async Task RefusalsPrintExactStoreText()
    {
        using var workspace = new TestWorkspace();
        AssertSuccess(workspace.Record("current"));

        var missing = workspace.Run("standing-ruling", "retire", "missing", "--reason", "Obsolete");
        var duplicate = workspace.Record("current");
        var wrongReplacement = workspace.Run("standing-ruling", "supersede", "current", "--by", "missing",
            "--reason", "Updated");

        AssertRefusal(missing, "Standing ruling 'missing' does not exist or is inactive.");
        AssertRefusal(duplicate, "Standing ruling 'current' already exists.");
        AssertRefusal(wrongReplacement, "Supersession requires a distinct, existing active replacement ruling.");
        Assert.Equal(StandingRulingStatus.Active, Assert.Single(await workspace.Store.ListAllAsync()).Status);
    }

    [Fact]
    public void RecordRequiresForkKind()
    {
        using var workspace = new TestWorkspace();
        var result = workspace.Run("standing-ruling", "record", "--question-pattern", "cache-identity",
            "--decision", Decision, "--scope", "Cache decisions", "--source-answer", "answer-1",
            "--source-goal", "goal-1", "--decider", "workspace-owner");

        AssertRefusal(result, "Error: --fork-kind requires at least one value.");
        Assert.False(File.Exists(workspace.RulingsPath));
    }

    [Fact]
    public async Task SeedIsIdempotentAndCoversFileIdentity()
    {
        using var workspace = new TestWorkspace();
        workspace.UtcNow = RecordedAt.AddDays(-1);

        var first = workspace.Run("standing-ruling", "seed");
        AssertSuccess(first);
        var before = await workspace.Store.ListAllAsync();
        AssertSeedSet(before, workspace.UtcNow);
        var bytes = await File.ReadAllBytesAsync(workspace.RulingsPath);
        var modified = File.GetLastWriteTimeUtc(workspace.RulingsPath);

        workspace.UtcNow = RecordedAt;
        var second = workspace.Run("standing-ruling", "seed");
        AssertSuccess(second);
        Assert.Equal(before.Select(ruling => $"unchanged {ruling.Id}"), OutputLines(second));
        AssertSeedSet(await workspace.Store.ListAllAsync(), RecordedAt.AddDays(-1));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(workspace.RulingsPath));
        Assert.Equal(modified, File.GetLastWriteTimeUtc(workspace.RulingsPath));

        var covered = await workspace.Store.FindCoveringAsync("external-contract", "file-identity-cache-key",
            "Which fields identify files in an in-process cache?");
        Assert.Equal(FileIdentityId, Assert.Single(covered).Id);
        Assert.Empty(await workspace.Store.FindCoveringAsync("external-contract", "unrelated-file-question",
            "Which fields identify files in an in-process cache?"));
    }

    [Fact]
    public async Task SeedPreservesRetirement()
    {
        using var workspace = new TestWorkspace();
        AssertSuccess(workspace.Run("standing-ruling", "seed"));
        AssertSuccess(workspace.Run("standing-ruling", "retire", FileIdentityId, "--reason", "Retired by owner"));

        AssertSuccess(workspace.Run("standing-ruling", "seed"));

        var rulings = await workspace.Store.ListAllAsync();
        var retired = Assert.Single(rulings, ruling => ruling.Id == FileIdentityId);
        Assert.Equal(StandingRulingStatus.Retired, retired.Status);
        Assert.Equal("Retired by owner", retired.StatusReason);
        Assert.Equal(2, rulings.Count(ruling => ruling.Status == StandingRulingStatus.Active));
    }

    [Fact]
    public async Task SeedRefusesConflictingIdentity()
    {
        using var workspace = new TestWorkspace();
        AssertSuccess(workspace.Record(FileIdentityId));

        var result = workspace.Run("standing-ruling", "seed");

        AssertRefusal(result, $"conflict {FileIdentityId}: existing standing ruling differs from the seed.");
        var ruling = Assert.Single(await workspace.Store.ListAllAsync());
        Assert.Equal(FileIdentityId, ruling.Id);
        Assert.Equal(Decision, ruling.Decision);
    }

    [Fact]
    public void VerbsAreRecognizedAndDocumented()
    {
        foreach (var verb in new[] { "standing-ruling", "standing-rulings" })
        {
            Assert.Contains(verb, CliArgumentParser.RecognizedCommands);
            Assert.True(CliHandledVerbRegistry.IsHandled(verb));
            Assert.True(CliStandingRulingCommands.IsCommand([verb]));
            Assert.True(CliCommandHelp.IsCommandSpecificHelp([verb, "--help"]));
        }

        var usage = CliCommandHelp.GetUsage(["standing-ruling"]);
        Assert.Contains("standing-ruling record", usage);
        Assert.Contains("standing-ruling supersede", usage);
        Assert.Contains("standing-ruling retire", usage);
        Assert.Contains("standing-ruling seed", usage);
        Assert.Contains("standing-rulings [--all] [--json]", usage);
        Assert.Contains("standing-rulings --activity [--all] [--json]", usage);
        Assert.Equal("Usage: standing-rulings [--all] [--json] | standing-rulings --activity [--all] [--json]",
            CliCommandHelp.GetUsage(["standing-rulings"]));

        var help = AsyncLocalConsoleRouter.Capture(() =>
            Assert.True(CliCommandHelp.TryPrintStartupHelp(["standing-rulings", "--help"])));
        Assert.Contains("Use --activity to report clarification, application, and correction counts.", help);
    }

    private static string RulingLine(string id, string status) =>
        $"{id} | {status} | scope=Cache decisions | decider=workspace-owner | source-goal=goal-1 | {Decision}";

    private static string[] OutputLines(CommandResult result) =>
        result.Output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

    private static void AssertJsonRuling(JsonElement ruling, string id, string status)
    {
        Assert.Equal(id, ruling.GetProperty("id").GetString());
        Assert.Equal(status, ruling.GetProperty("status").GetString());
        Assert.Equal("Cache decisions", ruling.GetProperty("scopeDescription").GetString());
        Assert.Equal("workspace-owner", ruling.GetProperty("decidedBy").GetString());
        Assert.Equal("goal-1", ruling.GetProperty("sourceGoalId").GetString());
        Assert.Equal(Decision, ruling.GetProperty("decision").GetString());
    }

    private static void AssertSeedSet(IReadOnlyList<StandingRuling> rulings, DateTimeOffset recordedAt)
    {
        Assert.Collection(rulings,
            ruling => AssertSeed(ruling, FileIdentityId, "fb49f5ab",
                "File identity for an in-process cache is the resolved path, file length and last-write time. " +
                "The cache never reads file content to establish identity.", recordedAt),
            ruling => AssertSeed(ruling, "standing-ruling-outcome-metric-not-gate", "be651e6f",
                "An outcome metric is judged after landing and is never an acceptance gate.", recordedAt),
            ruling => AssertSeed(ruling, "standing-ruling-test-lane-placement", "c72dda60",
                "A test class's lane placement carries an explicit manifest filter and a coverage pin.", recordedAt));
    }

    private static void AssertSeed(StandingRuling ruling, string id, string sourceGoal, string decision,
        DateTimeOffset recordedAt)
    {
        Assert.Equal(id, ruling.Id);
        Assert.Equal(StandingRulingStatus.Active, ruling.Status);
        Assert.Equal(sourceGoal, ruling.SourceGoalId);
        Assert.Equal(SeedSourceAnswer, ruling.SourceAnswerId);
        Assert.Equal("owner", ruling.DecidedBy);
        Assert.Equal(decision, ruling.Decision);
        Assert.Equal(recordedAt, ruling.RecordedAt);
        Assert.All(ruling.Scope.ForkKinds, kind => Assert.Contains(kind,
            new[] { "external-contract", "observable-behavior", "ownership-lifecycle", "reversibility", "other" }));
    }

    private static void AssertSuccess(CommandResult result)
    {
        Assert.True(result.ExitCode == 0, result.Error);
        Assert.Empty(result.Error);
    }

    private static void AssertRefusal(CommandResult result, string failure)
    {
        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Output);
        Assert.Equal(failure + Environment.NewLine, result.Error);
    }

    private sealed record CommandResult(int ExitCode, string Output, string Error);

    private sealed class TestWorkspace : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("standing-ruling-cli-");
        private readonly OrchestratorWorkspace _workspace;

        public TestWorkspace()
        {
            _workspace = OrchestratorWorkspace.ForDirectory(_root.FullName);
            Store = new StandingRulingStore(RulingsPath);
        }

        public DateTimeOffset UtcNow { get; set; } = RecordedAt;
        public string RulingsPath => _workspace.StandingRulingsPath;
        public StandingRulingStore Store { get; }

        public CommandResult Run(params string[] args)
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            var exitCode = CliStandingRulingCommands.Run(args, _workspace, output, error, () => UtcNow);
            return new(exitCode, output.ToString(), error.ToString());
        }

        public CommandResult Record(string? id = null)
        {
            List<string> args = ["standing-ruling", "record", "--question-pattern", "cache-identity",
                "--decision", Decision, "--scope", "Cache decisions", "--fork-kind", "external-contract",
                "--source-answer", "answer-1", "--source-goal", "goal-1", "--decider", "workspace-owner"];
            if (id is not null) args.AddRange(["--id", id]);
            return Run(args.ToArray());
        }

        public void Dispose() => _root.Delete(recursive: true);
    }
}
