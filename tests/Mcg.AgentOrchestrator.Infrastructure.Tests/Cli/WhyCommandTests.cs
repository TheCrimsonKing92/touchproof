using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;
using Evidence = Mcg.AgentOrchestrator.App.Orchestration.ConductorSpeculativeAcceptanceExclusionEvidence;
using Outcome = Mcg.AgentOrchestrator.App.Orchestration.ConductorSpeculativeAcceptanceDisposition;
using Plan = Mcg.AgentOrchestrator.App.Orchestration.ConductorSpeculativeAcceptancePlan;

public sealed class WhyCommandTests : CliTaskQueryTestSupport, IDisposable
{
    private static readonly GoalId Target = new("abc10000aaaaaaaaaaaaaaaaaaaaaaaa");
    private static readonly DateTimeOffset Now = new(2026, 12, 31, 18, 0, 0, TimeSpan.Zero);
    private readonly string root = CreateTempDirectory();

    public void Dispose() => Directory.Delete(root, recursive: true);

    private static AgentOrchestratorKernel Seed(GoalLandingBlocker? blocker = null,
        params HumanInputRequestSnapshot[] requests)
    {
        var kernel = new AgentOrchestratorKernel();
        kernel.CreateGoal(Target, "Explain the gate", [new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer)]);
        var snapshot = kernel.ExportSnapshot();
        return AgentOrchestratorKernel.FromSnapshot(snapshot with
        {
            Goals = [snapshot.Goals.Single() with { Status = GoalStatus.Verified, LandingBlocker = blocker }],
            HumanInputRequests = requests
        });
    }

    private static GateReadyCandidateProjection Member(GoalId id) =>
        new(id, GoalLifecycleState.Verified, GateReadyVerificationState.Satisfied, ChangeRiskTier.Behavior,
            ConductorTransitionDecision.Auto, ["example.cs"], ["resource"],
            new GateReadyMergeEvidence(new string('b', 40), new string('a', 40),
                GateReadyMergeStatus.Clean, GateReadyMergeReason.NoConflictsDetected));

    private static Outcome.Excluded Transcription() => new(Target,
        new Evidence.Upstream(GateReadyCandidateExclusionReason.EvidenceTranscriptionPending, "face1234bbbbbbbbbbbbbbbbbbbbbbbb"));

    [Fact]
    public void TranscriptionUsesAnswerTimeAndLatestExplicitReceiptInTextAndJson()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var kernel = Seed(null, new HumanInputRequestSnapshot("face1234bbbbbbbbbbbbbbbbbbbbbbbb", Target.Value,
            null, "provide evidence", Now.AddHours(-6), HumanWaitKind.ProspectiveAcceptanceEvidence,
            IsCompleted: true, Answer: "receipt", AnsweredAt: Now.AddMinutes(-75)));
        var path = Path.Combine(workspace.LogDirectory, ConductEventLogWriter.CurrentFileName);
        Directory.CreateDirectory(workspace.LogDirectory);
        var log = new ConductEventLogWriter(path);
        log.Append("speculative-cohort-plan", null, new Plan(0, [], [Transcription()]).FormatReceipt(3), Now.AddMinutes(-2));
        File.Move(path, Path.Combine(workspace.LogDirectory, "conduct-events-20261231175900.log"));
        log.Append("speculative-cohort-plan", null, new Plan(0, [], []).FormatReceipt(4), Now);
        File.AppendAllText(path, "{");
        var queries = new ProbeStateRepository(kernel);
        var text = CaptureConsole(() => WhyCommand.Execute(["why", "abc1"], queries, workspace, Now));
        var line = Assert.Single(text.Split(Environment.NewLine), line => line.StartsWith("blocker ", StringComparison.Ordinal));
        Assert.Contains("EvidenceTranscriptionPending(request=face1234)", line);
        Assert.Contains("owner=conductor", line);
        Assert.Contains("target task completes a dispatch", line);
        Assert.Contains("criterion obligation closes", line);
        Assert.Contains("wait=01:15:00", line);
        var json = CaptureConsole(() => WhyCommand.Execute(["why", "abc1", "--json"], queries, workspace, Now));
        using var document = JsonDocument.Parse(json);
        var report = document.RootElement;
        Assert.Equal("Verified", report.GetProperty("status").GetString());
        var item = Assert.Single(report.GetProperty("blockers").EnumerateArray());
        Assert.Equal("EvidenceTranscriptionPending", item.GetProperty("mechanism").GetString());
        Assert.Equal("conductor", item.GetProperty("owner").GetString());
        Assert.Equal("01:15:00", item.GetProperty("wait").GetString());
        Assert.Contains("target task completes a dispatch", item.GetProperty("release").GetString()!);
        var plan = report.GetProperty("planPosition");
        Assert.Equal("face1234", plan.GetProperty("entry").GetProperty("requestId").GetString());
        Assert.Equal(Now.AddMinutes(-2), plan.GetProperty("recordedAt").GetDateTimeOffset());
    }

    [Fact]
    public void WidthShowsMemberOrderAndDependencyShowsPersistedDeadline()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        Directory.CreateDirectory(workspace.LogDirectory);
        var plan = new Plan(2, [new([Member(new GoalId(new string('d', 32))), Member(Target)])], []);
        new ConductEventLogWriter(Path.Combine(workspace.LogDirectory, ConductEventLogWriter.CurrentFileName))
            .Append("speculative-cohort-plan", null, plan.FormatReceipt(7), Now);
        var width = Seed(new("verified-admission/acceptance-width-admission", "acceptance width 1 reached",
            "width", Now.AddHours(-2), "conductor", "next-tick"));
        var text = ExecuteReadOnly(new ProbeStateRepository(width), workspace, "why", "abc1");
        Assert.Contains("member 2 of 2", text);
        Assert.Contains("acceptance-width-admission id=width acceptance width 1 reached", text);
        Assert.Contains("occupancy falls below", text);
        Assert.Contains("no recorded exit", text);

        var dependency = Seed(new("dependency:deadbeef/dependency-wait", "waiting on dependency deadbeef",
            "edge", Now.AddHours(-3), "conductor", "next-tick"));
        var explanation = ExecuteReadOnly(new ProbeStateRepository(dependency), workspace, "why", "abc1");
        Assert.Contains("dependency:deadbeef/dependency-wait", explanation);
        Assert.Contains("AgedOut at 24 hours", explanation);
        Assert.Contains($"deadline={Now.AddHours(21):O}", explanation);
    }

    [Fact]
    public async Task MissingExitAndPlanAreExplicitAndPendingIntentIsVisible()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var store = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        await store.EnqueueAsync(new OperatorIntentRecord("pending-id", "unique-key", "retry", Target.Value, null,
            "{}", [], "operator", "cli", "local", Now));
        var kernel = Seed(new("gate/acceptance-apparatus-hold", "gate failed", "gate", Now,
            "operator", "acceptance-retry"), new HumanInputRequestSnapshot("open1234", Target.Value, null,
            "which branch?", Now));
        var text = ExecuteReadOnly(new ProbeStateRepository(kernel), workspace, "why", "abc1");
        Assert.Contains("gate/acceptance-apparatus-hold", text);
        Assert.Contains("no recorded exit", text);
        Assert.Contains("no recorded plan line", text);
        Assert.Contains("intent pending-id retry Pending", text);
        Assert.Contains("which branch?", text);
    }

    [Fact]
    public void BothReceiptWritersPreserveVisibleOutcomesAndOmissions()
    {
        var ids = Enumerable.Range(1, 9).Select(index => new GoalId(index.ToString("x8") + new string('c', 24))).ToArray();
        var plan = new Plan(0, [], [Transcription(), new Outcome.Deferred(ids[0],
            ConductorSpeculativeAcceptanceDeferralReason.CohortCapacity),
            .. ids.Skip(1).Select(id => new Outcome.Excluded(id,
                new Evidence.Upstream(GateReadyCandidateExclusionReason.GateNotReady)))]);
        foreach (var line in new[] { plan.FormatReceipt(5), plan.FormatReceipt(5, new([], 1, ["busy"])) })
        {
            var parsed = Assert.IsType<Plan.ParsedReceipt>(Plan.ParseReceipt(line));
            Assert.Equal(2, parsed.Omitted);
            var held = Assert.IsType<Plan.PlanEntry>(parsed.Locate(Target.Value));
            Assert.Equal("abc10000", held.Prefix);
            Assert.Equal("EvidenceTranscriptionPending", held.Reason);
            Assert.Equal("face1234", held.RequestId);
            Assert.Equal("CohortCapacity", parsed.Locate(ids[0].Value)?.Reason);
            foreach (var id in ids[1..7])
            {
                var item = Assert.IsType<Plan.PlanEntry>(parsed.Locate(id.Value));
                Assert.Equal(id.Value[..8], item.Prefix);
                Assert.Equal("GateNotReady", item.Reason);
            }
            Assert.Null(parsed.Locate(ids[7].Value));
            Assert.Null(parsed.Locate(ids[8].Value));
            Assert.Equal(line.Contains(" capacity=") ? "AcceptanceWidthOccupied(width=1,occupants=busy)" : null,
                parsed.Capacity);
        }
    }

    [Fact]
    public void PartialAndAmbiguousTokensCannotEstablishPosition()
    {
        var plan = new Plan(0, [], [Transcription(), new Outcome.Excluded(
            new GoalId(new string('d', 32)), new Evidence.Upstream(GateReadyCandidateExclusionReason.GateNotReady))]);
        var receipt = plan.FormatReceipt(6);
        var cut = receipt[..receipt.IndexOf("GateNotReady", StringComparison.Ordinal)] + "GateNot truncated=true";
        var parsed = Assert.IsType<Plan.ParsedReceipt>(Plan.ParseReceipt(cut));
        Assert.True(parsed.Truncated);
        Assert.Null(parsed.Locate(new string('d', 32)));
        Assert.Equal("face1234", parsed.Locate(Target.Value)?.RequestId);
        var duplicate = new Plan(0, [], [Transcription(), Transcription()]).FormatReceipt(6);
        Assert.Null(Plan.ParseReceipt(duplicate)!.Locate(Target.Value));
    }

    [Fact]
    public void BothFormsUseSelectiveReadsWithoutWritesOrGit()
    {
        Assert.Contains("why", CliArgumentParser.RecognizedCommands);
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var probe = new ProbeStateRepository(Seed()) { ThrowOnOutbox = true };
        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("why");
        foreach (string[] args in new string[][] { ["why", "abc1"], ["why", "abc1", "--json"] })
        {
            Assert.Equal(CliCommandCapability.QueryOnly, CliCommandCapabilities.Classify(args));
            Assert.Contains(Target.Value, ExecuteReadOnly(probe, workspace, args));
        }
        Assert.Equal(0, window.Close().Total.Launches);
        Assert.Equal(2, probe.LoadGoalsCount);
        Assert.Equal(0, probe.FullLoadAttempts);
        Assert.Equal(0, probe.SaveAttempts);
        Assert.Equal(0, probe.MergeSaveAttempts);
        Assert.Equal(0, probe.MutationAttempts);
        Assert.Equal(0, probe.ListOutboxMessagesCount);
        Assert.Equal(0, probe.OutboxClaimAttempts);
        Assert.All(probe.ObservedWriteOperationTags, Assert.Null);
        Assert.Empty(Directory.EnumerateFileSystemEntries(root));
    }
}
