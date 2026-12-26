using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: in-memory kernels, unique temporary logs, and injected clipboard sinks.
public sealed class ActivityEventStructuredFieldsTests
{
    [Fact]
    public void Escalation_WriterAndReader_PreserveTypedPartsAndGoldenDetail()
    {
        var outcome = Escalation();
        const string golden = "GOAL goal=abcdef12 result=escalated state=Failed slot=slot-2 reason=Goal_is_in_Failed_state;_TaskFailed:_Dispatch_failed:_rule=worker-build-evidence-missing:_worker_build_applicability=other-dispatch;_next=supply_authorized_current-dispatch_build_evidence_|_worker_build_applicability=tree-mismatch;_next=supply_evidence_matching_the_current_candidate;_operator_action_required decision=failed-goal/6/failed-terminal-fallthrough";
        var line = ConductorBatchLoop.FormatGoalProgressLine("abcdef12", outcome, 2);
        Assert.Equal(golden, line);
        var source = WriteRead(outcome, line);
        Assert.Equal(golden, source.Detail);
        var progress = Assert.IsType<GoalProgressEventFields>(source.GoalProgress);
        Assert.Equal("abcdef1234567890", progress.GoalId);
        Assert.Equal("escalated", progress.Result);
        Assert.Equal("Failed", progress.State);
        Assert.Equal(2, progress.Slot);
        Assert.Equal(outcome.Reason, progress.Reason);
        Assert.Equal(outcome.Failure, progress.Failure);
        Assert.Equal("TaskFailed", progress.Failure!.Kind);
        Assert.Equal("worker-build-evidence-missing", progress.Failure.Rule);
        Assert.Equal(new[] { "other-dispatch", "tree-mismatch" }, progress.Failure.Evidence.Select(entry => entry.Value));
        Assert.Equal(new[] { "supply authorized current-dispatch build evidence", "supply evidence matching the current candidate" },
            progress.Failure.Evidence.Select(entry => entry.NextStep));
        Assert.Equal(outcome.Decision!.Stage, progress.Decision!.Stage);
        Assert.Equal(outcome.Decision.Facts, progress.Decision.Facts);
    }

    [Fact]
    public void Escalation_ActivityDetail_ExposesEachPartAndCopiesFullValues()
    {
        var outcome = Escalation() with { Reason = new string('x', 700) + " real spaces 日本語" };
        var source = WriteRead(outcome, ConductorBatchLoop.FormatGoalProgressLine("abcdef12", outcome, 2));
        var detail = OwnerActivityExplanation.ExplainWithFields(Assert.Single(OwnerActivityNarrator.Narrate([source], _ => "Title")));
        var original = detail.Text[detail.Text.IndexOf("\n\nOriginal event\n", StringComparison.Ordinal)..];
        Assert.Contains("\nGoal ID: abcdef1234567890\n", original);
        Assert.Contains("\nResult: escalated\nState: Failed\nSlot: 2\nReason: " + outcome.Reason, original);
        Assert.Contains("\nDecision: failed-goal/6/failed-terminal-fallthrough; action=Escalate; reason=Operator action", original);
        Assert.Contains("\nFailure kind: TaskFailed\nRule: worker-build-evidence-missing\n", original);
        Assert.Contains("\nWorker build applicability 1: other-dispatch; next=supply authorized current-dispatch build evidence\n", original);
        Assert.Contains("\nWorker build applicability 2: tree-mismatch; next=supply evidence matching the current candidate\n", original);
        Assert.EndsWith("Raw event: " + source.Detail, original);
        Assert.Equal("F2 fields  Ctrl+C copy field", detail.Structured.FooterHint);
        using var activity = new OwnerConsoleTextDialog("Activity detail", detail.Text) { Structured = detail.Structured };
        Assert.Contains(activity.SubViews.OfType<Terminal.Gui.Views.Label>(),
            label => label.Visible && label.Text == "F2 fields  Ctrl+C copy field");
        var fields = detail.Fields.Fields;
        Assert.Equal(fields.Length, fields.Select(field => field.Key).Distinct().Count());
        Assert.Equal(fields.Length, fields.Select(field => field.Label).Distinct().Count());
        Assert.All(fields, field => Assert.False(string.IsNullOrWhiteSpace(field.Value)));
        Assert.DoesNotContain(fields, field => field.Key == "detail");
        Assert.Contains(fields, field => field.Label == "Original event: Timestamp");
        Assert.Equal(outcome.Reason, fields.Single(field => field.Key == "event/0/reason").Value);
        var copies = new List<string>();
        foreach (var field in fields.Where(field => field.Key.StartsWith("event/0/", StringComparison.Ordinal)))
        {
            using var dialog = new OwnerConsoleFieldsDialog(detail.Fields, new(value => { copies.Add(value); return true; }), field.Key);
            dialog.Layout(new System.Drawing.Size(60, 24));
            Assert.True(dialog.Value.WordWrap);
            Assert.Equal(field.Value, dialog.Value.Text);
            Assert.True(dialog.HandleKey(OwnerConsoleBindings.CopyField));
            Assert.Equal(field.Value, copies[^1]);
        }
        Assert.Contains(outcome.Reason, copies);
        Assert.Contains("tree-mismatch; next=supply evidence matching the current candidate", copies);
    }

    [Fact]
    public void Builder_SetsWaitsOnFromOwnerAndAuthorEligibility()
    {
        var held = new ConductorAdvanceOutcome.Held(GoalLifecycleState.Verified, "Wait for gate");
        Assert.Equal("AcceptanceQueue", GoalProgressEventFields.From("id", held with { Owner = ConductorHoldOwner.AcceptanceQueue }, null)!.WaitsOn);
        Assert.Equal("Operator", GoalProgressEventFields.From("id", held with { Owner = ConductorHoldOwner.Operator }, null)!.WaitsOn);
        Assert.Null(GoalProgressEventFields.From("id", held, null)!.WaitsOn);
        Assert.Equal("Operator", GoalProgressEventFields.From("id", Escalation(), null)!.WaitsOn);
        Assert.Equal("Author", GoalProgressEventFields.From("id", Escalation(), null, authorEligible: true)!.WaitsOn);
        Assert.Null(GoalProgressEventFields.From("id", new ConductorAdvanceOutcome.Executed(GoalLifecycleState.Verified, "Run"), null)!.WaitsOn);
        Assert.Null(GoalProgressEventFields.From("id", new ConductorAdvanceOutcome.Done(GoalLifecycleState.Verified), null)!.WaitsOn);
    }

    [Fact]
    public void WaitsOn_RoundTripsAndParticipatesInEquality()
    {
        var source = WriteRead(Escalation(), "GOAL goal=abcdef12 result=escalated");
        Assert.Equal("Operator", source.GoalProgress!.WaitsOn);
        var only = new GoalProgressEventFields(WaitsOn: "Author");
        Assert.Equal(only, Read(source.Detail, only).GoalProgress);
        Assert.NotEqual(only, only with { WaitsOn = "Operator" });

        const string legacy = """{"timestamp":"1970-01-01T00:00:00Z","eventKind":"goal-escalation","detail":"GOAL goal=old result=escalated","goalProgress":{"result":"escalated"}}""";
        Assert.True(ConductEventFileSource.TryParse(legacy, out var stored));
        var progress = Assert.IsType<GoalProgressEventFields>(stored!.GoalProgress);
        Assert.Equal("escalated", progress.Result);
        Assert.Null(progress.WaitsOn);
    }

    [Fact]
    public void ActivityDetail_ShowsFullWaitingPartyOnlyWhenPresent()
    {
        const string raw = "GOAL goal=abcdef12 result=held";
        var value = new string('x', 700) + " review queue 日本語";
        var progress = new GoalProgressEventFields(Result: "held", WaitsOn: value);
        var source = Read(raw, progress);
        var detail = OwnerActivityExplanation.ExplainWithFields(Assert.Single(OwnerActivityNarrator.Narrate([source], _ => "Title")));
        Assert.Contains("\nWaiting on: " + value + "\n", detail.Text);
        Assert.Equal(value, detail.Fields.Fields.Single(field => field.Label == "Waiting on").Value);

        var absent = Read(raw, progress with { WaitsOn = null });
        var missing = OwnerActivityExplanation.ExplainWithFields(Assert.Single(OwnerActivityNarrator.Narrate([absent], _ => "Title")));
        Assert.DoesNotContain("Waiting on:", missing.Text);
        Assert.DoesNotContain(missing.Fields.Fields, field => field.Label == "Waiting on");
    }

    [Fact]
    public void LegacyGoal_WithoutPayload_SplitsTokensAndRetainsRawText()
    {
        const string raw = "GOAL goal=abcdef12 result=escalated state=Failed reason=Goal_is_in_Failed_state;_rule=opaque empty= token=a=b";
        var source = Read(raw);
        Assert.Null(source.GoalProgress);
        var detail = OwnerActivityExplanation.ExplainWithFields(Assert.Single(OwnerActivityNarrator.Narrate([source], _ => "Title")));
        Assert.Contains("Result: escalated\nState: Failed\nReason: Goal is in Failed state; rule=opaque", detail.Text);
        Assert.EndsWith("Raw event: " + raw, detail.Text);
        Assert.Equal("Goal is in Failed state; rule=opaque", detail.Fields.Fields.Single(field => field.Label == "Reason").Value);
        Assert.Equal("a=b", detail.Fields.Fields.Single(field => field.Label == "Token").Value);
        Assert.DoesNotContain(detail.Fields.Fields, field => field.Label is "Empty" or "Rule");
    }

    [Fact]
    public void PresentPayload_NeverFillsGapsFromRawTokens_AndOmitsEmptyFields()
    {
        var source = Read("GOAL goal=legacy result=escalated state=Failed reason=legacy_rule=wrong",
            new GoalProgressEventFields(Result: "held", Reason: "  ", Slot: 0,
                Failure: new("", null, [new("worker_build_applicability", "", " ")])));
        var detail = OwnerActivityExplanation.ExplainWithFields(Assert.Single(OwnerActivityNarrator.Narrate([source], _ => "Title")));
        Assert.Equal("held", detail.Fields.Fields.Single(field => field.Key == "event/0/result").Value);
        Assert.Equal("0", detail.Fields.Fields.Single(field => field.Key == "event/0/slot").Value);
        Assert.DoesNotContain(detail.Fields.Fields, field => field.Key is "event/0/state" or "event/0/reason" or "event/0/rule" or "event/0/failure-kind" || field.Key.StartsWith("event/0/legacy/", StringComparison.Ordinal));
        Assert.DoesNotContain(detail.Fields.Fields, field => field.Key.StartsWith("event/0/evidence/", StringComparison.Ordinal));
        Assert.All(detail.Fields.Fields, field => Assert.False(string.IsNullOrWhiteSpace(field.Value)));
    }

    [Theory]
    [InlineData("executed")]
    [InlineData("held")]
    [InlineData("done")]
    public void OutcomeKinds_Builder_PreservesAvailableValues(string result)
    {
        var decision = Escalation().Decision;
        ConductorAdvanceOutcome outcome = result switch
        {
            "executed" => new ConductorAdvanceOutcome.Executed(GoalLifecycleState.Verified, "Run") { Decision = decision },
            "held" => new ConductorAdvanceOutcome.Held(GoalLifecycleState.Verified, "Wait for gate") { Decision = decision },
            _ => new ConductorAdvanceOutcome.Done(GoalLifecycleState.Verified) { Decision = decision }
        };
        var fields = Assert.IsType<GoalProgressEventFields>(GoalProgressEventFields.From("full-id", outcome, null));
        Assert.Equal(result, fields.Result);
        Assert.Equal("Verified", fields.State);
        Assert.Equal("full-id", fields.GoalId);
        Assert.Same(decision, fields.Decision);
        Assert.Equal(result == "held" ? "Wait for gate" : null, fields.Reason);
        Assert.Null(fields.Slot);
    }

    [Theory]
    [InlineData("{\"reason\":42}")]
    [InlineData("{\"unknown\":\"value\"}")]
    [InlineData("{\"result\":\"held\",\"failure\":{\"evidence\":null}}")]
    public void MalformedPayload_Reader_KeepsLegacyEvent(string payload)
    {
        var json = "{\"timestamp\":\"1970-01-01T00:00:00Z\",\"eventKind\":\"goal-escalation\",\"detail\":\"GOAL goal=old result=escalated\",\"goalProgress\":" + payload + "}";
        Assert.True(ConductEventFileSource.TryParse(json, out var source));
        Assert.Null(source!.GoalProgress);
        Assert.Equal("GOAL goal=old result=escalated", source.Detail);
        Assert.Equal("escalated", OwnerGoalProgressDetail.Fields(source).Single(field => field.Label == "Result").Value);
    }

    [Fact]
    public void RepeatedReads_WithDecisionAndEvidence_DeduplicateByValue()
    {
        var progress = GoalProgressEventFields.From("full-id", Escalation(), 2);
        var first = Read("GOAL goal=abcdef12 result=escalated state=Failed", progress);
        var second = Read(first.Detail, progress);
        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
        Assert.Single(OwnerActivityNarrator.Narrate([first, second], _ => "Title"));
        var different = second with { GoalProgress = progress! with { Failure = progress.Failure! with { Evidence = progress.Failure.Evidence.Reverse().ToArray() } } };
        Assert.NotEqual(first, different);
    }

    [Fact]
    public void DispatchFailure_KernelAndSnapshot_PreserveFactsForEscalation()
    {
        var kernel = new AgentOrchestratorKernel();
        var task = new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer);
        var goal = kernel.CreateGoal("Structured failure", [task]);
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        const string rule = DispatchFailureDiagnosticMarker.WorkerBuildEvidenceMissing;
        const string diagnostic = "worker_build_applicability=other-dispatch; next=supply authorized current-dispatch build evidence\nworker_build_applicability=tree-mismatch; next=supply evidence matching the current candidate";
        var at = DateTimeOffset.UnixEpoch;
        kernel.RecordTaskDispatch(goal.Id, task.Id, new TaskDispatchRecord("worker", "worker.exe", "fixture", at));
        kernel.RecordDispatchExecutionResult(goal.Id, task.Id, new TaskVerificationRecord("worker.exe", "fixture", 1,
            "worker output", DispatchFailureDiagnosticMarker.Format(rule) + "\n" + diagnostic, at.AddSeconds(1), OrchestratorFailureReason: rule));
        var recorded = Assert.Single(goal.Timeline, entry => entry.Kind == ProgressKind.TaskFailed);
        Assert.Equal("Dispatch failed: rule=worker-build-evidence-missing: " + diagnostic.Replace("\n", " | ") + " Command: worker.exe", recorded.Message);
        Assert.Equal("TaskFailed", recorded.Failure!.Kind);
        Assert.Equal(rule, recorded.Failure.Rule);
        Assert.Equal(2, recorded.Failure.Evidence.Count);
        var snapshot = JsonSerializer.Deserialize<OrchestratorSnapshot>(JsonSerializer.Serialize(kernel.ExportSnapshot()))!;
        var restored = AgentOrchestratorKernel.FromSnapshot(snapshot).GetGoal(goal.Id);
        var terminal = ConductorOutcomeText.TerminalFailure(restored, GoalLifecycleState.Failed);
        Assert.Equal(recorded.Failure, terminal);
        Assert.Equal("supply evidence matching the current candidate", terminal!.Evidence[1].NextStep);
        Assert.Equal("Goal is in Failed state; TaskFailed: " + recorded.Message + "; operator action required",
            ConductorOutcomeText.BuildTerminalEscalationReason(restored, GoalLifecycleState.Failed, value => value));
    }

    [Fact]
    public void DiagnosticEvidence_HostBoundary_PreservesOrderDuplicatesAndFullValues()
    {
        const string rule = DispatchFailureDiagnosticMarker.WorkerBuildEvidenceMissing;
        var full = new string('x', 1200) + " full guidance";
        var stderr = "worker_build_applicability=worker-spoof; next=wrong\n" + DispatchFailureDiagnosticMarker.Format(rule) +
            "\nworker_build_applicability=tree-mismatch; next=" + full +
            "\nworker_build_applicability=tree-mismatch\naccounting\nworker_build_applicability=outside; next=wrong";
        var entries = DispatchContractDiagnostic.ExtractEvidence(stderr, rule);
        Assert.Equal(2, entries.Count);
        Assert.All(entries, entry => Assert.Equal("tree-mismatch", entry.Value));
        Assert.Equal(full, entries[0].NextStep);
        Assert.Null(entries[1].NextStep);
        Assert.Empty(DispatchContractDiagnostic.ExtractEvidence(stderr, "unknown"));
    }

    private static ConductorAdvanceOutcome.Escalated Escalation() => new(GoalLifecycleState.Failed,
        "Goal is in Failed state; TaskFailed: Dispatch failed: rule=worker-build-evidence-missing: worker_build_applicability=other-dispatch; next=supply authorized current-dispatch build evidence | worker_build_applicability=tree-mismatch; next=supply evidence matching the current candidate; operator action required")
    {
        Decision = new("failed-goal", "Escalate", 6, "failed-terminal-fallthrough", "Operator action", [new("state", "Failed")]),
        Failure = new("TaskFailed", "worker-build-evidence-missing", [
            new("worker_build_applicability", "other-dispatch", "supply authorized current-dispatch build evidence"),
            new("worker_build_applicability", "tree-mismatch", "supply evidence matching the current candidate")])
    };

    [Theory]
    [InlineData("HOST_HEALTH_DEGRADED", "launch_ms", "900")]
    [InlineData("HOST_HEALTH_FOREGROUND_LOCK_ARMED", "timeout_ms", "200")]
    [InlineData("HOST_HEALTH_PAGED_POOL_HIGH", "paged_pool_mb", "4096")]
    [InlineData("HOST_HEALTH_WORKER_SANDBOX_OFF", "remedy", "set MCG_WORKER_SANDBOX=1 at User scope")]
    [InlineData("HOST_HEALTH_REPOSITORY_LOW_WRITABLE", "paths", "a,b")]
    public void DecisionContext_RequiredHostHealth(string token, string name, string value)
    {
        var detail = $"{token} {name}={value}";
        var source = WriteEvent(writer => Assert.True(writer.AppendRequired("host-health", "goal", detail)), detail);
        Assert.Equal(new DecisionEventContext("Operator", [new(name, value)]), source.DecisionContext);
    }

    [Fact]
    public void DecisionContext_TrackedRemoteWarning()
    {
        const string detail = "REMOTE_EXECUTOR_WARNING executor=East reasons= last_offer_reason=No free slots";
        var source = WriteEvent(writer => Assert.True(writer.AppendTrackedRequired(new("warning"),
            "remote-executor-health", detail, DateTimeOffset.UnixEpoch)), detail);
        Assert.Equal(new DecisionEventContext("Operator", [
            new("executor", "East"), new("reasons", ""), new("last_offer_reason", "No free slots")]), source.DecisionContext);
    }

    [Theory]
    [InlineData("", "Operator")]
    [InlineData(" owner=ReleaseTeam", "ReleaseTeam")]
    public void DecisionContext_OrdinarySweep(string suffix, string party)
    {
        const string evidence = "review \"A\" + 日本語 owner=ignored";
        var detail = $"SWEEP_BLOCKER goal=abc evidence={JsonSerializer.Serialize(evidence)} command=\"run now\"" + suffix;
        var source = WriteEvent(writer => writer.Append("sweep-blocker", null, detail), detail);
        var expected = new List<DecisionEvidenceEntry> { new("goal", "abc"), new("evidence", evidence), new("command", "run now") };
        if (suffix.Length > 0) expected.Add(new("owner", party));
        Assert.Equal(new DecisionEventContext(party, expected), source.DecisionContext);
    }

    [Fact]
    public void DecisionContext_CapabilityProgramInvariantDecisions()
    {
        const string degraded = "CAPABILITY_DEGRADED capability=worker-build evidence=unevaluable: probe exited 1";
        var capability = WriteEvent(writer => Assert.True(writer.AppendTrackedRequired(new("capability-health:1"),
            CapabilityHealthMonitor.EventKind, degraded, DateTimeOffset.UnixEpoch)), degraded);
        Assert.Equal(new DecisionEventContext("Operator", [
            new("capability", "worker-build"), new("evidence", "unevaluable: probe exited 1")]), capability.DecisionContext);

        // The assignment parser keeps camelCase fields inside the preceding lowercase key's value.
        const string conditions = "held-receipt topBlocker=merge-train-receipt-1234567890 minutesSinceLanding=95 " +
            "lastLanding=2026-10-15T04:25:00Z currentReceipts=1 overThreshold=1 verifiedGoals=4";
        const string diagnosis = "Receipt held for 95 minutes";
        const string alert = $"PROGRAM_HEALTH_ALERT conditions={conditions} diagnosis={diagnosis}";
        var program = WriteEvent(writer => Assert.True(writer.AppendRequired(
            ConductorProgramHealthMonitor.EventKind, null, alert)), alert);
        Assert.Equal(new DecisionEventContext("Operator", [
            new("conditions", conditions), new("diagnosis", diagnosis)]), program.DecisionContext);

        const string breach = "INVARIANT_BREACH kind=gate-idle-while-ready record=goal-abc " +
            "since=2026-12-13T03:14:00Z evidence=gate idle 12 min with 2 ready";
        var invariant = WriteEvent(writer => Assert.True(writer.AppendRequired("invariant-breach", "goal-abc", breach)), breach);
        Assert.Equal(new DecisionEventContext("Operator", [
            new("kind", "gate-idle-while-ready"), new("record", "goal-abc"),
            new("since", "2026-12-13T03:14:00Z"), new("evidence", "gate idle 12 min with 2 ready")]), invariant.DecisionContext);
    }

    [Fact]
    public void DecisionContext_CapabilityProgramInvariantNonDecisions()
    {
        const string restored = "CAPABILITY_RESTORED capability=worker-build evidence=probe passed";
        WriteEvent(writer => Assert.True(writer.AppendTrackedRequired(new("capability-health:2"),
            CapabilityHealthMonitor.EventKind, restored, DateTimeOffset.UnixEpoch)), restored, expectContext: false);

        const string cleared = "PROGRAM_HEALTH_CLEARED previous=held-receipt minutesSinceLanding=0 currentReceipts=0 verifiedGoals=4";
        WriteEvent(writer => Assert.True(writer.AppendRequired(ConductorProgramHealthMonitor.EventKind, null, cleared)),
            cleared, expectContext: false);

        const string resolved = "INVARIANT_CLEARED kind=gate-idle-while-ready record=goal-abc";
        WriteEvent(writer => Assert.True(writer.AppendRequired("invariant-breach", "goal-abc", resolved)),
            resolved, expectContext: false);
        const string finished = "INVARIANT_BREACH kind=finished-unreconciled record=a since=2026-12-13T03:14:00Z evidence=attempt finished";
        WriteEvent(writer => Assert.True(writer.AppendRequired("invariant-breach", "a", finished)),
            finished, expectContext: false);

        const string degraded = "CAPABILITY_DEGRADED capability=worker-build evidence=unevaluable: probe exited 1";
        Assert.NotNull(DecisionEventContext.From(CapabilityHealthMonitor.EventKind, degraded));
        var progress = new GoalProgressEventFields(WaitsOn: "Author");
        var source = WriteEvent(writer => writer.AppendGoalProgress(CapabilityHealthMonitor.EventKind, "abc", degraded, progress),
            degraded, expectContext: false);
        Assert.Equal(progress, source.GoalProgress);
    }

    [Fact]
    public void DecisionContext_ProgramHealthLineLimitPreservesDetail()
    {
        var detail = "PROGRAM_HEALTH_ALERT conditions=held-receipt diagnosis=" + new string('x', 65000);
        Assert.NotNull(DecisionEventContext.From(ConductorProgramHealthMonitor.EventKind, detail));
        WriteEvent(writer => Assert.True(writer.AppendRequired(ConductorProgramHealthMonitor.EventKind, null, detail)),
            detail, expectContext: false);
    }

    [Theory]
    [InlineData("host-health", "HOST_HEALTH_RECOVERED launch_ms=12")]
    [InlineData("host-health", "HOST_HEALTH_REPOSITORY_LOW_WRITABLE_CLEARED paths=a")]
    [InlineData("host-health", "HOST_HEALTH_USER_PATH_UNHEALTHY path=test")]
    [InlineData("remote-executor-health", "REMOTE_EXECUTOR_RECOVERED executor=East")]
    [InlineData("sweep-blocker", "SWEEP_BLOCKER goal=abc owner=acceptance-queue")]
    [InlineData("goal-escalation", "GOAL goal=abc result=escalated")]
    public void DecisionContext_ExcludedKinds(string kind, string detail)
    {
        WriteEvent(writer => writer.Append(kind, null, detail), detail, expectContext: false);
    }

    [Fact]
    public void DecisionContext_GoalPayloadAndLineLimitPreserveDetail()
    {
        const string detail = "HOST_HEALTH_DEGRADED launch_ms=900";
        var progress = new GoalProgressEventFields(WaitsOn: "Author");
        var source = WriteEvent(writer => writer.AppendGoalProgress("host-health", "abc", detail, progress),
            detail, expectContext: false);
        Assert.Equal(progress, source.GoalProgress);

        var longDetail = "HOST_HEALTH_DEGRADED reason=" + new string('x', 65000);
        WriteEvent(writer => writer.Append("host-health", null, longDetail), longDetail, expectContext: false);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"waitingParty":42,"evidence":[]}""")]
    [InlineData("""{"waitingParty":"","evidence":[]}""")]
    [InlineData("""{"waitingParty":"Operator"}""")]
    [InlineData("""{"waitingParty":"Operator","evidence":{}}""")]
    [InlineData("""{"waitingParty":"Operator","evidence":[{"name":"x","value":"v"},null]}""")]
    [InlineData("""{"waitingParty":"Operator","evidence":[{"name":"","value":"v"}]}""")]
    [InlineData("""{"waitingParty":"Operator","evidence":[{"name":"x","value":1}]}""")]
    public void DecisionContext_InvalidPropertyKeepsEvent(string payload)
    {
        var line = """{"timestamp":"1970-01-01T00:00:00Z","eventKind":"host-health","detail":"HOST_HEALTH_DEGRADED","decisionContext":""" + payload + "}";
        Assert.True(ConductEventFileSource.TryParse(line, out var source));
        Assert.Equal("HOST_HEALTH_DEGRADED", source!.Detail);
        Assert.Null(source.DecisionContext);
    }

    [Fact]
    public void DecisionContext_CopyFieldsInStoredOrder()
    {
        const string raw = "SWEEP_BLOCKER kind=First kind=Second owner=BuildTeam";
        var source = WriteEvent(writer => writer.Append("sweep-blocker", null, raw), raw);
        var item = new OwnerConsoleActivityItem(source.Timestamp, source.EventKind, "tag", "", raw, Evidence: [source]);
        var detail = OwnerActivityExplanation.ExplainWithFields(item);
        var fields = detail.Fields.Fields.Where(field => field.Key == "event/0/waits-on" ||
            field.Key.StartsWith("event/0/decision-context/", StringComparison.Ordinal)).ToArray();
        Assert.Equal(new[] { "Waiting on", "kind", "Original event: kind", "owner" }, fields.Select(field => field.Label));
        var copies = new List<string>();
        foreach (var field in fields)
        {
            using var dialog = new OwnerConsoleFieldsDialog(detail.Fields, new(value => { copies.Add(value); return true; }), field.Key);
            Assert.True(dialog.HandleKey(OwnerConsoleBindings.CopyField));
        }
        Assert.Equal(new[] { "BuildTeam", "First", "Second", "BuildTeam" }, copies);
    }

    private static OwnerConductEvent WriteEvent(Action<ConductEventLogWriter> append, string detail, bool expectContext = true)
    {
        var root = Path.Combine(Path.GetTempPath(), "decision-fields-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(root, "conduct-events.log");
            append(new ConductEventLogWriter(path, utcNow: () => DateTimeOffset.UnixEpoch));
            var line = Assert.Single(File.ReadAllLines(path));
            using var document = JsonDocument.Parse(line);
            Assert.Equal(JsonSerializer.Serialize(detail, JsonSerializerOptions.Web), document.RootElement.GetProperty("detail").GetRawText());
            Assert.Equal(expectContext, document.RootElement.TryGetProperty("decisionContext", out var context));
            Assert.True(ConductEventFileSource.TryParse(line, out var source));
            Assert.Equal(detail, source!.Detail);
            Assert.Equal(expectContext, source.DecisionContext is not null);
            if (expectContext)
            {
                var parsed = Assert.IsType<DecisionEventContext>(source.DecisionContext);
                Assert.Equal(parsed.WaitingParty, context.GetProperty("waitingParty").GetString());
                Assert.Equal(parsed.Evidence.Select(entry => (entry.Name, entry.Value)),
                    context.GetProperty("evidence").EnumerateArray().Select(entry =>
                        (entry.GetProperty("name").GetString(), entry.GetProperty("value").GetString())));
            }
            Assert.True(ConductEventFileSource.TryParse(line, out var again));
            Assert.Equal(source, again);
            Assert.Equal(source.GetHashCode(), again!.GetHashCode());
            return source;
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    private static OwnerConductEvent Read(string detail, GoalProgressEventFields? progress = null)
    {
        var line = JsonSerializer.Serialize(new { timestamp = DateTimeOffset.UnixEpoch, eventKind = "goal-escalation", goalId = "abcdef1234567890", detail, goalProgress = progress }, JsonSerializerOptions.Web);
        Assert.True(ConductEventFileSource.TryParse(line, out var source));
        return source!;
    }

    private static OwnerConductEvent WriteRead(ConductorAdvanceOutcome outcome, string detail)
    {
        var root = Path.Combine(Path.GetTempPath(), "activity-fields-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(root, "conduct-events.log");
            var writer = new ConductEventLogWriter(path, utcNow: () => DateTimeOffset.UnixEpoch);
            writer.AppendGoalProgress("goal-escalation", "abcdef12", detail,
                GoalProgressEventFields.From("abcdef1234567890", outcome, 2));
            Assert.True(ConductEventFileSource.TryParse(Assert.Single(File.ReadAllLines(path)), out var source));
            return source!;
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }
}
