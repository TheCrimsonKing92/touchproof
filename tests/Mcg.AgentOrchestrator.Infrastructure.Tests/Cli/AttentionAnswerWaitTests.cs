using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel-safe: isolated data roots and async-local polling and console capture.
public sealed class AttentionAnswerWaitTests : CliTaskQueryTestSupport
{
    [Theory]
    [InlineData("--wait", 300)]
    [InlineData("--wait=45", 45)]
    [InlineData("--WAIT=0045", 45)]
    [InlineData("--wait=2147483647", int.MaxValue)]
    public void Wait_flag_validates_and_is_removed(string flag, int expectedSeconds)
    {
        string[] answer = ["attention", "answer", "goal", "id", "--text-file", "answer.txt"];
        string[] args = [.. answer, flag];

        CliCommandHelp.ThrowIfInvalidFlags(args);
        Assert.Equal(answer, OperatorIntentSubmissionWait.Strip(args, out var seconds));
        Assert.Equal(expectedSeconds, seconds);
        Assert.Contains("[--wait[=<seconds>]]", CliCommandHelp.AttentionUsage);
    }

    [Fact]
    public void Bare_wait_preserves_a_following_numeric_answer()
    {
        var remaining = OperatorIntentSubmissionWait.Strip(
            ["attention", "answer", "goal", "id", "--wait", "45"], out var seconds);

        Assert.Equal(300, seconds);
        Assert.Equal(["attention", "answer", "goal", "id", "45"], remaining);
    }

    [Theory]
    [InlineData("show", "--wait")]
    [InlineData("dismiss", "--wait")]
    [InlineData("list", "--wait=45")]
    [InlineData("answer", "--wait-extra")]
    public void Other_options_and_attention_subcommands_still_reject_unknown_flags(string command, string flag)
    {
        var error = Assert.Throws<ArgumentException>(() =>
            CliCommandHelp.ThrowIfInvalidFlags(["attention", command, flag]));

        Assert.StartsWith($"Unknown option '{flag}'.", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--wait=0", null)]
    [InlineData("--wait=-5", null)]
    [InlineData("--wait=abc", null)]
    [InlineData("--wait=+5", null)]
    [InlineData("--wait= 5", null)]
    [InlineData("--wait=5 ", null)]
    [InlineData("--wait=1.5", null)]
    [InlineData("--wait=\u0665", null)]
    [InlineData("--wait=", null)]
    [InlineData("--wait=2147483648", null)]
    [InlineData("--wait", "--wait")]
    [InlineData("--wait=10", "--wait=10")]
    [InlineData("--wait", "--wait=10")]
    public async Task Invalid_wait_is_rejected_before_answer_resolution(string flag, string? repeated)
    {
        using var fixture = await CreateAnswerFixtureAsync();
        string[] flags = repeated is null ? [flag] : [flag, repeated];

        var output = AsyncLocalConsoleRouter.Capture(() =>
        {
            var error = Assert.Throws<ArgumentException>(() => fixture.Execute(
                ["--text-file", fixture.TextPath, .. flags]));
            Assert.StartsWith(repeated is null ? "--wait=<seconds> requires" : "Specify --wait only once",
                error.Message, StringComparison.Ordinal);
        });

        Assert.Empty(output);
        Assert.Empty(await fixture.Intents.ListForGoalAsync(fixture.Goal.Id.Value));
    }

    [Theory]
    [InlineData("--wait")]
    [InlineData("--wait=10")]
    public async Task Wait_with_json_prints_usage_error_before_enqueue(string flag)
    {
        using var fixture = await CreateAnswerFixtureAsync();

        var output = AsyncLocalConsoleRouter.Capture(() =>
        {
            var error = Assert.Throws<ArgumentException>(() => fixture.Execute(
                ["--text-file", fixture.TextPath, flag, "--json"]));
            Assert.Equal(CliCommandHelp.AttentionUsage, error.Message);
        });

        Assert.Empty(output);
        Assert.Empty(await fixture.Intents.ListForGoalAsync(fixture.Goal.Id.Value));
    }

    [Theory]
    [InlineData(OperatorIntentStatus.Applied, 0)]
    [InlineData(OperatorIntentStatus.Rejected, 2)]
    public async Task Wait_prints_the_recorded_terminal_outcome(OperatorIntentStatus status, int expectedExitCode)
    {
        using var fixture = await CreateAnswerFixtureAsync();
        var coordinator = OperatorIntentCoordinator.CreateDefault(fixture.Workspace);
        if (status == OperatorIntentStatus.Rejected)
        {
            Assert.Equal(0, fixture.CaptureAnswer("Use the original scope.").ExitCode);
            Assert.True(coordinator.ExecutePending(fixture.Kernel, fixture.Goal).MutatedGoalState);
            coordinator.CompletePersisted([fixture.Goal.Id]);
            var first = Assert.Single(await fixture.Intents.ListForGoalAsync(fixture.Goal.Id.Value));
            Assert.Equal(OperatorIntentStatus.Applied, first.Status);
        }

        const string answer = "Use the selected scope.\r\n--wait\r\nKeep this line.\r\n";
        await File.WriteAllTextAsync(fixture.TextPath, answer);
        var clock = new ManualClock();
        var pollInterval = TimeSpan.FromSeconds(1);
        using var polling = OperatorIntentSubmissionWait.Push(clock, pollInterval, delay =>
        {
            Assert.Equal(DateTimeOffset.UnixEpoch, clock.GetUtcNow());
            Assert.Equal(pollInterval, delay);
            clock.Advance(delay);
            coordinator.ExecutePending(fixture.Kernel, fixture.Goal);
            coordinator.CompletePersisted([fixture.Goal.Id]);
        });

        var (output, exitCode) = fixture.CaptureAnswer(
            "--wait", "--text-file", fixture.TextPath, "--idempotency-key", "wait-for-this-answer");

        var intent = Assert.Single(await fixture.Intents.ListForGoalAsync(fixture.Goal.Id.Value),
            intent => intent.IdempotencyKey == "wait-for-this-answer");
        var payload = JsonSerializer.Deserialize<AnswerOperatorIntentPayload>(intent.PayloadJson, OperatorIntentJson.Options);
        Assert.Equal(answer, payload!.Text);
        Assert.Equal(expectedExitCode, exitCode);
        Assert.Equal(DateTimeOffset.UnixEpoch + pollInterval, clock.GetUtcNow());
        Assert.Equal(status, intent.Status);
        if (status == OperatorIntentStatus.Rejected)
            Assert.Contains("already answered", intent.Outcome, StringComparison.Ordinal);
        else
            Assert.StartsWith("Applied answer to goal ", intent.Outcome, StringComparison.Ordinal);
        AssertWaitOutput(output, intent);
    }

    [Fact]
    public async Task Wait_at_deadline_prints_pending_and_exits_three()
    {
        using var fixture = await CreateAnswerFixtureAsync();
        await File.WriteAllTextAsync(fixture.TextPath, "Use selected scope.");
        var clock = new ManualClock();
        var delays = new List<TimeSpan>();
        using var polling = OperatorIntentSubmissionWait.Push(clock, TimeSpan.FromSeconds(2), delay =>
        {
            Assert.True(delays.Count < 3, "The intent was still being polled after the five-second deadline.");
            delays.Add(delay);
            clock.Advance(delay);
        });

        var (output, exitCode) = fixture.CaptureAnswer("--text-file", fixture.TextPath, "--wait=5");

        Assert.Equal(3, exitCode);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1)], delays);
        var intent = Assert.Single(await fixture.Intents.ListForGoalAsync(fixture.Goal.Id.Value));
        Assert.Equal(OperatorIntentStatus.Pending, intent.Status);
        AssertWaitOutput(output, intent);
    }

    [Fact]
    public async Task Without_wait_prints_queued_and_returns_without_polling()
    {
        using var fixture = await CreateAnswerFixtureAsync();
        using var polling = OperatorIntentSubmissionWait.Push(new ManualClock(), TimeSpan.FromSeconds(1),
            _ => throw new InvalidOperationException("Polling ran without --wait."));

        var (output, exitCode) = fixture.CaptureAnswer("Use the selected scope.");

        Assert.Equal(0, exitCode);
        var intent = Assert.Single(await fixture.Intents.ListForGoalAsync(fixture.Goal.Id.Value));
        Assert.Equal(OperatorIntentStatus.Pending, intent.Status);
        Assert.Equal([QueuedLine(intent), ConductorLoopLease.InactiveWarning], OutputLines(output));
    }

    private static async Task<AnswerFixture> CreateAnswerFixtureAsync()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(CreateTempDirectory());
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Wait for an attention answer");
        var collaboration = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var item = await collaboration.RaiseAsync(CollaborationItemType.Clarification, goal.Id.Value,
            "Scope", "Which scope?", $"spec-clarification:{goal.Id.Value}:scope:answer-wait");
        var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        return new AnswerFixture(kernel, workspace, goal, item.Id, intents);
    }

    private static string[] OutputLines(string output) =>
        output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

    private static string QueuedLine(OperatorIntentRecord intent) =>
        $"Operator intent queued: id={intent.Id} verb=answer goal={intent.GoalId} status=Pending; " +
        $"poll with operator-intent-status {intent.Id} (or add --wait).";

    private static void AssertWaitOutput(string output, OperatorIntentRecord intent)
    {
        var lines = OutputLines(output);
        Assert.Equal(3, lines.Length);
        Assert.Equal(QueuedLine(intent), lines[0]);
        Assert.Equal(ConductorLoopLease.InactiveWarning, lines[1]);
        Assert.StartsWith($"Operator intent {intent.Id}: verb=answer ", lines[2], StringComparison.Ordinal);
        Assert.Contains($" status={intent.Status} ", lines[2], StringComparison.Ordinal);
        Assert.EndsWith($" outcome={intent.Outcome ?? "pending"}", lines[2], StringComparison.Ordinal);
    }

    private sealed record AnswerFixture(AgentOrchestratorKernel Kernel, OrchestratorWorkspace Workspace,
        Goal Goal, string ItemId, SqliteOperatorIntentStore Intents) : IDisposable
    {
        internal string TextPath => Path.Combine(Workspace.OrchestratorDirectory, "answer.txt");

        internal bool Execute(IReadOnlyList<string> answerArgs)
        {
            IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
            var workers = WorkerProfileCatalog.Default();
            Goal? currentGoal = null;
            var parts = CliArgumentParser.NormalizeArgs(
                ["attention", "answer", Goal.Id.Value[..8], ItemId[..8], .. answerArgs]);
            return CliCommandDispatcher.ExecuteCommand(parts, Kernel, Workspace, ref agents,
                new InMemoryModelProviderRegistry([]), ref workers, ref currentGoal);
        }

        internal (string Output, int ExitCode) CaptureAnswer(params string[] args)
        {
            var exitCode = 0;
            var output = AsyncLocalConsoleRouter.Capture(() =>
            {
                try
                {
                    Assert.False(Execute(args));
                }
                catch (CliExitException ex)
                {
                    exitCode = ex.ExitCode;
                }
            });
            return (output, exitCode);
        }

        public void Dispose() => Directory.Delete(Workspace.RootDirectory, recursive: true);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => _now;

        internal void Advance(TimeSpan delay) => _now += delay;
    }
}
