using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;
using static OperatorIntentVerbWaitTests;

// Parallel-safe: each row owns its store and workspace, and console capture and polling are async-local.
public sealed class HintPrintingVerbWaitTests : CliTaskQueryTestSupport
{
    private const string HintFragment = "or add --wait";
    private const string AttentionAnswer = "attention answer";
    private const string Outcome = "Recorded wait test outcome";
    private const string ClaimOwner = "hint-wait-test";
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> PathsByHintFile =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["OperatorIntentSubmissionOutput.cs"] = [.. SubmissionPaths, AttentionAnswer],
            ["CliClaudeUsageBackfillCommand.cs"] = [OperatorIntentVerbs.ClaudeUsageBackfill]
        };

    [Fact]
    public void Every_hint_printing_file_has_submission_paths()
    {
        var cliRoot = Path.Combine(VerifiedRepositoryRoot.Find(), "src", "Mcg.AgentOrchestrator.App", "Cli");
        Assert.True(Directory.Exists(cliRoot), $"CLI source directory does not exist: {cliRoot}");
        var hintFiles = Directory.EnumerateFiles(cliRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => File.ReadAllText(path).Contains(HintFragment, StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(cliRoot, path).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.NotEmpty(hintFiles);
        foreach (var file in hintFiles)
            Assert.True(PathsByHintFile.TryGetValue(file, out var paths) && paths.Count > 0,
                $"No submission paths mapped for CLI hint file '{file}'.");
        Assert.Equal(PathsByHintFile.Keys.Order(StringComparer.Ordinal), hintFiles);
    }

    public static TheoryData<string, string, OperatorIntentStatus> WaitRows
    {
        get
        {
            var rows = new TheoryData<string, string, OperatorIntentStatus>();
            foreach (var path in PathsByHintFile.Values.SelectMany(paths => paths))
            {
                rows.Add(path, "--wait", OperatorIntentStatus.Applied);
                rows.Add(path, "--wait=45", OperatorIntentStatus.Applied);
                if (path == OperatorIntentVerbs.ClaudeUsageBackfill)
                {
                    rows.Add(path, "--wait", OperatorIntentStatus.Rejected);
                    rows.Add(path, "--wait=45", OperatorIntentStatus.Rejected);
                }
            }
            return rows;
        }
    }

    [Theory]
    [MemberData(nameof(WaitRows))]
    public async Task Mapped_submission_waits_and_prints_its_outcome(string path, string flag, OperatorIntentStatus status)
    {
        var command = Command(path).Split(' ');
        string[] args = [.. command, flag];
        CliCommandHelp.ThrowIfInvalidFlags(args);
        Assert.Equal(command, OperatorIntentSubmissionWait.Strip(args, out var seconds));
        Assert.Equal(flag == "--wait" ? 300 : 45, seconds);
        Assert.Contains("[--wait[=<seconds>]]", CliCommandHelp.GetUsage(command), StringComparison.Ordinal);

        switch (path)
        {
            case OperatorIntentVerbs.ClaudeUsageBackfill:
                await AssertBackfillWait(flag, status);
                break;
            case AttentionAnswer:
                await AssertAttentionAnswerWait(flag);
                break;
            default:
                using (var fixture = new Fixture(path))
                {
                    await fixture.Initialize();
                    using var polling = CompleteOnPoll(fixture.Store, fixture.ReadIntents, status);
                    var result = fixture.Run(flag);
                    Assert.True(result.Error.Length == 0, result.Error);
                    Assert.Equal(0, result.ExitCode);
                    var intents = await fixture.ReadIntents();
                    fixture.AssertIntents(intents, status);
                    AssertWaitOutput(result.Output, intents, status);
                }
                break;
        }
    }

    [Theory]
    [InlineData("--wait", null, null)]
    [InlineData("--wait=45", null, null)]
    [InlineData("--apply", "--json", "--wait")]
    [InlineData("--wait", "--apply", "--json")]
    [InlineData("--json", "--wait=45", "--apply")]
    public void Backfill_rejects_wait_without_apply_or_with_json(string first, string? second, string? third)
    {
        string[] args = [OperatorIntentVerbs.ClaudeUsageBackfill, first];
        if (second is not null && third is not null)
            args = [.. args, second, third];
        CliCommandHelp.ThrowIfInvalidFlags(args);
        using var output = new StringWriter();
        using var error = new StringWriter();
        using var polling = OperatorIntentSubmissionWait.Push(new PollClock(), PollInterval,
            _ => throw new InvalidOperationException("An invalid backfill reached polling."));

        var exitCode = CliClaudeUsageBackfillCommand.Run(args,
            () => throw new InvalidOperationException("An invalid backfill loaded goals."), new ClaudeTranscriptUsageReader([]),
            () => throw new InvalidOperationException("An invalid backfill opened an intent store."), output, error);

        Assert.Equal(1, exitCode);
        Assert.Equal($"Error: {CliCommandHelp.ClaudeUsageBackfillUsage}{Environment.NewLine}", error.ToString());
        Assert.Empty(output.ToString());
    }

    private static async Task AssertBackfillWait(string flag, OperatorIntentStatus status)
    {
        var store = new BackfillIntentStore();
        Task<IReadOnlyList<OperatorIntentRecord>> ReadIntents() => store.ListForGoalAsync(OperatorIntentScopes.Workspace);
        using var polling = CompleteOnPoll(store, ReadIntents, status);
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = CliClaudeUsageBackfillCommand.Run([OperatorIntentVerbs.ClaudeUsageBackfill, "--apply", flag],
            () => [], new ClaudeTranscriptUsageReader([]), () => store, output, error);

        Assert.True(error.GetStringBuilder().Length == 0, error.ToString());
        Assert.Equal(status == OperatorIntentStatus.Applied ? 0 : 2, exitCode);
        var intent = Assert.Single(await ReadIntents());
        Assert.Equal(OperatorIntentVerbs.ClaudeUsageBackfill, intent.Verb);
        AssertWaitOutput(output.ToString(), [intent], status);
    }

    private static async Task AssertAttentionAnswerWait(string flag)
    {
        var root = CreateTempDirectory();
        try
        {
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            var kernel = new AgentOrchestratorKernel();
            var goal = kernel.CreateGoal("Wait for an attention answer");
            var item = await CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory).RaiseAsync(
                CollaborationItemType.Clarification, goal.Id.Value, "Scope", "Which scope?",
                $"spec-clarification:{goal.Id.Value}:scope:hint-wait");
            var store = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
            Task<IReadOnlyList<OperatorIntentRecord>> ReadIntents() => store.ListForGoalAsync(goal.Id.Value);
            var textPath = Path.Combine(root, "answer.txt");
            await File.WriteAllTextAsync(textPath, "Use the selected scope.");
            using var polling = CompleteOnPoll(store, ReadIntents, OperatorIntentStatus.Applied);

            var output = CaptureConsole(() => Assert.Empty(AsyncLocalConsoleRouter.CaptureError(() =>
            {
                IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
                var workers = WorkerProfileCatalog.Default();
                Goal? current = null;
                var args = CliArgumentParser.NormalizeArgs(
                    ["attention", "answer", goal.Id.Value[..8], item.Id[..8], "--text-file", textPath, flag]);
                Assert.False(CliCommandDispatcher.ExecuteCommand(args, kernel, workspace, ref agents,
                    new InMemoryModelProviderRegistry([]), ref workers, ref current));
            })));

            var intent = Assert.Single(await ReadIntents());
            Assert.Equal(OperatorIntentVerbs.Answer, intent.Verb);
            AssertWaitOutput(output, [intent], OperatorIntentStatus.Applied);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static IDisposable CompleteOnPoll(IOperatorIntentStore store,
        Func<Task<IReadOnlyList<OperatorIntentRecord>>> readIntents, OperatorIntentStatus status)
    {
        var clock = new PollClock();
        var started = clock.GetUtcNow();
        return OperatorIntentSubmissionWait.Push(clock, PollInterval, delay =>
        {
            Assert.Equal(started, clock.GetUtcNow());
            var pending = readIntents().GetAwaiter().GetResult();
            Assert.NotEmpty(pending);
            foreach (var intent in pending)
            {
                Assert.Equal(OperatorIntentStatus.Pending, intent.Status);
                var claimed = Assert.IsType<OperatorIntentRecord>(
                    store.ClaimNextAsync(intent.GoalId, ClaimOwner).GetAwaiter().GetResult());
                Assert.Contains(pending, candidate => candidate.Id == claimed.Id);
                store.CompleteAsync(claimed.Id, ClaimOwner, status, Outcome, started + delay).GetAwaiter().GetResult();
            }
            clock.Advance(delay);
        });
    }

    private static void AssertWaitOutput(string output, IReadOnlyList<OperatorIntentRecord> intents, OperatorIntentStatus status)
    {
        var lines = output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        foreach (var intent in intents)
        {
            Assert.Equal(status, intent.Status);
            var queued = Assert.Single(lines, line => line.StartsWith($"Operator intent queued: id={intent.Id} ", StringComparison.Ordinal));
            Assert.EndsWith($"poll with operator-intent-status {intent.Id} ({HintFragment}).", queued, StringComparison.Ordinal);
            var terminal = Assert.Single(lines, line => line.StartsWith($"Operator intent {intent.Id}: verb={intent.Verb} ", StringComparison.Ordinal));
            Assert.True(Array.IndexOf(lines, terminal) > Array.IndexOf(lines, queued), output);
            Assert.Contains($"status={status} ", terminal, StringComparison.Ordinal);
            Assert.EndsWith($"outcome={Outcome}", terminal, StringComparison.Ordinal);
        }
    }

    private sealed class BackfillIntentStore : IOperatorIntentStore
    {
        private OperatorIntentRecord? _intent;

        public Task<OperatorIntentRecord> EnqueueAsync(OperatorIntentRecord intent, CancellationToken cancellationToken = default)
        {
            Assert.Null(_intent);
            _intent = intent;
            return Task.FromResult(intent);
        }

        public Task<OperatorIntentRecord?> ClaimNextAsync(string goalId, string claimOwner, CancellationToken cancellationToken = default)
        {
            var intent = Assert.IsType<OperatorIntentRecord>(_intent);
            Assert.Equal(goalId, intent.GoalId);
            Assert.Equal(OperatorIntentStatus.Pending, intent.Status);
            _intent = intent with { Status = OperatorIntentStatus.Claimed, ClaimOwner = claimOwner };
            return Task.FromResult<OperatorIntentRecord?>(_intent);
        }

        public Task CompleteAsync(string intentId, string claimOwner, OperatorIntentStatus status, string outcome,
            DateTimeOffset completedAt, CancellationToken cancellationToken = default)
        {
            var intent = Assert.IsType<OperatorIntentRecord>(_intent);
            Assert.Equal(intentId, intent.Id);
            Assert.Equal(claimOwner, intent.ClaimOwner);
            _intent = intent with { Status = status, Outcome = outcome, CompletedAt = completedAt };
            return Task.CompletedTask;
        }

        public Task<OperatorIntentRecord?> GetAsync(string intentId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_intent?.Id == intentId ? _intent : null);

        public Task<IReadOnlyList<OperatorIntentRecord>> ListForGoalAsync(string goalId, int limit = 20,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OperatorIntentRecord>>(_intent is { } intent && intent.GoalId == goalId ? [intent] : []);

        public Task<OperatorIntentRecord?> ClaimNextPendingAsync(string goalId, string claimOwner,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<OperatorIntentRecord?> ClaimNextByVerbAsync(string goalId, string verb, string claimOwner,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> ListActionableGoalIdsAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyDictionary<string, ActionableOperatorIntentSummary>> ListActionableSummariesAsync(
            IReadOnlyCollection<string> goalIds, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public void AcknowledgeWake(string intentId) => throw new NotSupportedException();
    }
}
