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
    public void EveryPlanReceiptReasonResolvesToDescriptorWithOwnerAndRelease()
    {
        static void Check(string reason)
        {
            var row = Assert.IsType<ConductorHoldKindDescriptor>(ConductorHoldKindDescriptor.Find(reason));
            Assert.Equal(reason, row.Kind);
            Assert.False(string.IsNullOrWhiteSpace(row.Owner), reason);
            Assert.False(string.IsNullOrWhiteSpace(row.Release), reason);
        }

        Assert.Equal(ConductorHoldKindDescriptor.All.Count,
            ConductorHoldKindDescriptor.All.Select(row => row.Kind).Distinct().Count());
        var peer = new GoalId(new string('d', 32));
        Outcome[] outcomes =
        [
            .. Enum.GetValues<GateReadyCandidateExclusionReason>().Select(reason =>
                new Outcome.Excluded(Target, new Evidence.Upstream(reason))),
            new Outcome.Excluded(Target, new Evidence.MainRevisionMismatch(peer, "abc", "def")),
            new Outcome.Excluded(Target, new Evidence.LandingPathOverlap(peer, "a", "a")),
            new Outcome.Excluded(Target, new Evidence.SerializedResourceOverlap(peer, "resource")),
            .. Enum.GetValues<ConductorSpeculativeAcceptanceDeferralReason>().Select(reason =>
                new Outcome.Deferred(Target, reason))
        ];
        foreach (var outcome in outcomes)
        {
            var plan = new Plan(0, [], [outcome]);
            foreach (var line in new[] { plan.FormatReceipt(1), plan.FormatReceipt(1, new([], 1, ["busy"])) })
            {
                var receipt = Assert.IsType<Plan.ParsedReceipt>(Plan.ParseReceipt(line));
                Check(Assert.IsType<string>(receipt.Locate(Target.Value)?.Reason));
            }
        }
        foreach (var reason in Enum.GetValues<ConductorSpeculativeUpstreamExclusionReason>())
        {
            var line = new Plan(0, [], []).FormatReceipt(1, new([new(Target, reason)], 1, ["busy"]));
            var receipt = Assert.IsType<Plan.ParsedReceipt>(Plan.ParseReceipt(line));
            Assert.Equal(reason.ToString(), receipt.Locate(Target.Value)?.Reason);
            Check(reason.ToString());
            Check(Assert.IsType<string>(receipt.Capacity).Split('(')[0]);
        }
    }

    private static AgentOrchestratorKernel RunningGate()
    {
        var kernel = Seed();
        ConductorLandingBlockerRecorder.Observe(kernel, kernel.GetGoal(Target),
            new ConductorAdvanceOutcome.Held(GoalLifecycleState.Verified,
                "acceptance verification running in background; attempt=attempt-123")
            { Owner = ConductorHoldOwner.BackgroundAttempt }, Now.AddMinutes(-5), []);
        return kernel;
    }

    [Fact]
    public void StartedGateHoldRendersAcceptanceOwnerAndGateVerdictRelease()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var text = ExecuteReadOnly(new ProbeStateRepository(RunningGate()), workspace, "why", "abc1");
        var line = Assert.Single(text.Split(Environment.NewLine), value => value.StartsWith("blocker ", StringComparison.Ordinal));
        Assert.Contains("owner=Acceptance", line);
        Assert.Contains("release=gate verdict recorded", line);
        Assert.DoesNotContain("unmapped", line);
        Assert.DoesNotContain("owner unknown", line);
        Assert.DoesNotContain("undeclared", line);
    }

    [Fact]
    public void UnknownHoldKeepsItsMechanismAndReplacesPlaceholderActions()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var kernel = Seed(new("untyped/None", "held", "original", Now, "unmapped", "unknown"));
        var text = ExecuteReadOnly(new ProbeStateRepository(kernel), workspace, "why", "abc1");
        Assert.Contains("blocker untyped/None id=original", text);
        Assert.Contains("owner=conductor next=inspect blocker release=the recorded blocking condition is resolved", text);
    }

    [Fact]
    public void ObservedVerifyingShapeCollapsesFullGateLinesAndTimesDeferral()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        Directory.CreateDirectory(workspace.LogDirectory);
        var plan = new Plan(0, [], [new Outcome.Deferred(Target,
            ConductorSpeculativeAcceptanceDeferralReason.InsufficientCompatiblePeers)]);
        new ConductEventLogWriter(Path.Combine(workspace.LogDirectory, ConductEventLogWriter.CurrentFileName))
            .Append("speculative-cohort-plan", null, plan.FormatReceipt(3), Now.AddMinutes(-30));
        var snapshot = RunningGate().ExportSnapshot();
        var criteria = Enumerable.Range(0, 7).Select(index => $"check {index}").ToArray();
        var spec = new RefinedSpecSnapshot("Explain the gate", criteria, nameof(VerificationClass.TestVerifiable), [], []);
        var duties = criteria.Select((criterion, index) => new CriterionEvidenceObligation(
            CriterionEvidenceObligation.BuildId(1, index), index, 1, criterion, CriterionEvidenceOwner.Acceptance,
            CriterionEvidenceState.Pending, index < 6 ? CriterionEvidenceScopes.FullAcceptanceGate : "focused",
            "spec", Now.AddHours(-1))).ToArray();
        var kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with
        {
            Goals = [snapshot.Goals.Single() with
            {
                Status = GoalStatus.Verifying,
                RefinedSpecVersions = [new(1, spec, Now.AddDays(-1), 1)],
                CriterionEvidenceObligations = duties
            }]
        });
        var text = CaptureConsole(() => WhyCommand.Execute(["why", "abc1"], new ProbeStateRepository(kernel), workspace, Now));
        Assert.Contains("status=Verifying", text);
        var lines = text.Split(Environment.NewLine);
        var aggregate = Assert.Single(lines, line => line.Contains("acceptance:full-gate", StringComparison.Ordinal));
        Assert.Contains("6 acceptance:full-gate", aggregate);
        Assert.Contains("attempt-123", aggregate);
        Assert.Contains($"criterion-evidence id={duties[6].Id}", text);
        var wait = Assert.Single(lines, line => line.StartsWith("blocker InsufficientCompatiblePeers", StringComparison.Ordinal));
        Assert.Contains("owner=conductor", wait);
        Assert.Contains("release=a compatible Verified peer or the solo admission path", wait);
        Assert.Contains("wait=00:30:00", wait);
        Assert.DoesNotContain("unmapped", text);
        Assert.DoesNotContain("owner unknown", text);
        Assert.DoesNotContain("undeclared", text);
        Assert.DoesNotContain("wait unavailable", text);
    }

    private sealed class TransitionClock(DateTimeOffset at) : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = at;
    }

    [Fact]
    public void HeaderUsesLatestStatusTransitionAndFallsBack()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var clock = new TransitionClock(Now.AddHours(-3));
        Directory.CreateDirectory(workspace.GoalLifecycleEventsDirectory);
        var writer = new GoalLifecycleEventWriter(workspace.GoalLifecycleEventsDirectory, clock);
        var probe = new ProbeStateRepository(Seed());
        writer.AppendGoalStatusTransition(Target, GoalStatus.Draft, GoalStatus.Active, "test");
        clock.UtcNow = Now.AddHours(-1);
        writer.AppendGoalStatusTransition(Target, GoalStatus.Active, GoalStatus.Verified, "test");
        Assert.Contains($"status=Verified since={clock.UtcNow:O} age=01:00:00",
            CaptureConsole(() => WhyCommand.Execute(["why", "abc1"], probe, workspace, Now)));
        clock.UtcNow = Now.AddHours(-2);
        writer.AppendGoalStatusTransition(Target, GoalStatus.Verified, GoalStatus.Verifying, "test");
        var header = CaptureConsole(() => WhyCommand.Execute(["why", "abc1"], probe, workspace, Now))
            .Split(Environment.NewLine)[0];
        Assert.Contains($"status=Verified since={clock.UtcNow:O} age=02:00:00", header);
        Assert.DoesNotContain("unavailable", header);
    }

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

    [Fact]
    public void NoGoalListsOverdueGoalsOldestFirstAndOmitsUnboundedAndTerminal()
    {
        var older = new GoalId(new string('b', 32));
        var width = new GoalId(new string('c', 32));
        var completed = new GoalId(new string('d', 32));
        var kernel = new AgentOrchestratorKernel();
        foreach (var id in new[] { Target, older, width, completed })
            kernel.CreateGoal(id, "Explain the gate", [new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer)]);
        var snapshot = kernel.ExportSnapshot();
        var seeded = AgentOrchestratorKernel.FromSnapshot(snapshot with
        {
            Goals = snapshot.Goals.Select(goal => goal with
            {
                Status = goal.Id == completed.Value ? GoalStatus.Completed : GoalStatus.Verified,
                LandingBlocker = goal.Id == width.Value
                    ? new("verified-admission/acceptance-width-admission", "width", "width", Now.AddDays(-5), "conductor", "next-tick")
                    : new("dependency:deadbeef/dependency-wait", "dependency", "edge",
                        Now.AddHours(goal.Id == Target.Value ? -30 : -40), "conductor", "next-tick")
            }).ToArray()
        });
        var probe = new ProbeStateRepository(seeded);
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var text = CaptureConsole(() => WhyCommand.Execute(["why"], probe, workspace, Now));
        Assert.Collection(text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries),
            line => Assert.Contains(older.Value, line), line => Assert.Contains(Target.Value, line));
        Assert.DoesNotContain(width.Value, text);
        Assert.DoesNotContain(completed.Value, text);
    }

    [Fact]
    public void NoGoalWithNothingOverduePrintsOneLineAndEmptyJsonArray()
    {
        var probe = new ProbeStateRepository(Seed(new("dependency:deadbeef/dependency-wait", "dependency",
            "edge", Now.AddHours(-24), "conductor", "next-tick")));
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        Assert.Equal("No goal is past a declared bound." + Environment.NewLine,
            CaptureConsole(() => WhyCommand.Execute(["why"], probe, workspace, Now)));
        using var json = JsonDocument.Parse(CaptureConsole(() => WhyCommand.Execute(["why", "--json"], probe, workspace, Now)));
        Assert.Empty(json.RootElement.EnumerateArray());
    }

    [Fact]
    public void NoGoalEntriesCarryMechanismOwnerExitWaitDeadlineAndUnbudgetedNeverQualify()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        const string mechanism = "dependency:deadbeef/dependency-wait";
        var probe = new ProbeStateRepository(Seed(new(mechanism, "dependency", "edge",
            Now.AddHours(-30), "conductor", "next-tick")));
        var text = CaptureConsole(() => WhyCommand.Execute(["why"], probe, workspace, Now));
        Assert.Equal($"goal={Target.Value} status=Verified mechanism={mechanism} owner=conductor " +
            $"exit=AgedOut at 24 hours wait=1.06:00:00 deadline={Now.AddHours(-6):O}", text.TrimEnd());
        using var json = JsonDocument.Parse(CaptureConsole(() => WhyCommand.Execute(["why", "--json"], probe, workspace, Now)));
        var item = Assert.Single(json.RootElement.EnumerateArray());
        Assert.Equal(Target.Value, item.GetProperty("goalId").GetString());
        Assert.Null(item.GetProperty("goalName").GetString());
        Assert.Equal("Verified", item.GetProperty("status").GetString());
        Assert.Equal(mechanism, item.GetProperty("mechanism").GetString());
        Assert.Equal("conductor", item.GetProperty("owner").GetString());
        Assert.Equal("AgedOut at 24 hours", item.GetProperty("exit").GetString());
        Assert.Equal(108000d, item.GetProperty("wait").GetDouble());
        Assert.Equal(Now.AddHours(-6), item.GetProperty("deadline").GetDateTimeOffset());

        var unbounded = new ProbeStateRepository(Seed(new("gate/acceptance-apparatus-hold", "gate failed",
            "gate", Now.AddDays(-100), "operator", "acceptance-retry")));
        Assert.Equal("No goal is past a declared bound.",
            CaptureConsole(() => WhyCommand.Execute(["why"], unbounded, workspace, Now)).TrimEnd());
        Assert.Equal("[]", CaptureConsole(() => WhyCommand.Execute(["why", "--json"], unbounded, workspace, Now)).TrimEnd());
    }

    [Fact]
    public void NoGoalFormsUseSelectiveReadsWithoutWritesOrGit()
    {
        var kernel = Seed();
        var done = new GoalId(new string('f', 32));
        kernel.CreateGoal(done, "Finished", [new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer)]);
        var snapshot = kernel.ExportSnapshot();
        var probe = new ProbeStateRepository(AgentOrchestratorKernel.FromSnapshot(snapshot with
        {
            Goals = snapshot.Goals.Select(goal => goal.Id == done.Value
                ? goal with { Status = GoalStatus.Completed } : goal).ToArray()
        })) { ThrowOnOutbox = true };
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow("why");
        foreach (string[] args in new string[][] { ["why"], ["why", "--json"] })
        {
            Assert.Equal(CliCommandCapability.QueryOnly, CliCommandCapabilities.Classify(args));
            Assert.Equal(args.Length == 1 ? "No goal is past a declared bound." : "[]",
                ExecuteReadOnly(probe, workspace, args).TrimEnd());
        }
        Assert.Equal(0, window.Close().Total.Launches);
        Assert.Equal(2, probe.ListGoalMetadataCount);
        Assert.Equal(2, probe.LoadGoalsCount);
        Assert.Equal(new[] { Target.Value, Target.Value }, probe.RequestedGoalIds);
        Assert.Equal(probe.RequestedGoalIds, probe.LoadedGoalIds);
        Assert.Equal(0, probe.FullLoadAttempts);
        Assert.Equal(0, probe.SaveAttempts);
        Assert.Equal(0, probe.MergeSaveAttempts);
        Assert.Equal(0, probe.MutationAttempts);
        Assert.All(probe.ObservedWriteOperationTags, Assert.Null);
        Assert.Empty(Directory.EnumerateFileSystemEntries(root));
    }

    [Fact]
    public void PrefixFormsRejectExtraPositionalAndUnknownFlag()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var probe = new ProbeStateRepository(Seed());
        string[][] invalidForms =
        [
            ["why", "abc1", "def2"],
            ["why", "--bogus"],
            ["why", "abc1", "--bogus"],
            ["why", "--json", "abc1"]
        ];

        foreach (var args in invalidForms)
        {
            var error = Assert.Throws<ArgumentException>(() => WhyCommand.Execute(args, probe, workspace, Now));
            Assert.Equal("Usage: why [<goal-prefix>] [--json]", error.Message);
        }
    }
}
