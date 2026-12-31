using Mcg.AgentOrchestrator.Core;
using System.Text.Json;

public sealed class GoalBriefRevisionTests
{
    [Xunit.Theory]
    [Xunit.InlineData("owner")]
    [Xunit.InlineData("phase and scope")]
    [Xunit.InlineData("declaration count")]
    [Xunit.InlineData("criterion count")]
    public void DeclarationFailureNamesCriterionAndRule(string rule)
    {
        const string criterion = "Observe the revised service";
        var scope = new CriterionObservationScope(CriterionObservationKind.Runtime, "healthy", "service");
        var declaration = rule == "owner"
            ? new CriterionEvidenceDeclaration(criterion, CriterionEvidencePhase.PostLanding, scope, Atomic: true)
            : new CriterionEvidenceDeclaration(criterion, ObservationScope: rule == "phase and scope" ? scope : null);
        var spec = new RefinedSpec("Contract", [rule == "criterion count" ? "Another criterion" : criterion],
            VerificationClass.TestVerifiable, [], [])
        {
            CriterionEvidenceDeclarations = rule == "declaration count" ? [declaration, declaration] : [declaration],
            AcceptanceGateOwnedAcceptanceCriteria = [criterion]
        };

        var failure = Xunit.Assert.Throws<ArgumentException>(() => CriterionEvidenceLifecycle.Validate(spec));

        Xunit.Assert.StartsWith(CriterionEvidenceLifecycle.AtomicDeclarationRequired, failure.Message, StringComparison.Ordinal);
        Xunit.Assert.Contains($"Offending criterion: '{criterion}'", failure.Message, StringComparison.Ordinal);
        Xunit.Assert.Contains($"failed rule: {rule}.", failure.Message, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void FailedRefinementRevisionDiscardsSpecAndDeclarations()
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Original brief");
        kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec("Contract", ["Old criterion"],
            VerificationClass.TestVerifiable, [], [])
        {
            CriterionEvidenceDeclarations = [new("Old criterion")],
            AcceptanceGateOwnedAcceptanceCriteria = ["Old criterion"]
        });
        Xunit.Assert.Single(goal.CriterionEvidenceObligations);

        kernel.ReviseGoalBrief(goal.Id, "Revised brief", discardFailedRefinement: true);

        Xunit.Assert.Null(goal.RefinedSpec);
        Xunit.Assert.Empty(goal.RefinedSpecVersions);
        Xunit.Assert.Empty(goal.CriterionEvidenceObligations);
        var restored = AgentOrchestratorKernel.FromSnapshot(kernel.ExportSnapshot());
        Xunit.Assert.Null(restored.GetGoal(goal.Id).RefinedSpec);
        Xunit.Assert.Empty(restored.GetGoal(goal.Id).CriterionEvidenceObligations);
    }

    [Xunit.Fact]
    public void FailedRefinementResetRefusesEvidencedObligationsBeforeRevising()
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Original brief");
        kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec("Contract", ["Operator check"],
            VerificationClass.TestVerifiable, [], [])
        {
            OperatorOwnedAcceptanceCriteria = ["Operator check"]
        });
        var obligation = Xunit.Assert.Single(goal.CriterionEvidenceObligations);
        kernel.RecordCriterionEvidence(goal.Id, obligation.Id, obligation.Owner, new string('a', 40),
            "operator-proof", obligation.RequiredScope, true, "Verified operator check");
        var before = JsonSerializer.Serialize(kernel.ExportSnapshot());

        var failure = Xunit.Assert.Throws<InvalidOperationException>(() =>
            kernel.ReviseGoalBrief(goal.Id, "Revised brief", discardFailedRefinement: true));

        Xunit.Assert.Contains("cannot be discarded", failure.Message, StringComparison.Ordinal);
        Xunit.Assert.Equal(before, JsonSerializer.Serialize(kernel.ExportSnapshot()));
    }

    [Xunit.Fact]
    public void ReviseGoalBrief_PlannerMustReplan_ResetsExhaustedRetryBudget()
    {
        var kernel = new AgentOrchestratorKernel();
        var planner = new TaskSpec(TaskId.New(), "Plan", AgentRole.Planner);
        var developer = new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer);
        var goal = kernel.CreateGoal("Original brief", [planner, developer]);
        kernel.ActivateGoal(goal.Id, DefaultAgents());
        kernel.ReportTaskProgress(goal.Id, developer.Id, WorkTaskStatus.Failed, "Implementation failed.");
        var maximum = Mcg.AgentOrchestrator.Core.Conductor.ConductorAutonomyPolicy.Permissive.MaxCriterionRetries;
        for (var attempt = 0; attempt < maximum; attempt++)
            kernel.RecordCriterionRetryFeedback(goal.Id, developer.Id, ["Criterion unmet"]);
        Assert.True(maximum > 0);
        Assert.Equal(maximum, goal.AutomaticAcceptanceRetryCount);
        Assert.Equal(WorkTaskStatus.Assigned, planner.Status);

        var result = kernel.ReviseGoalBrief(goal.Id, "Revised brief");

        Assert.Equal(0, goal.AutomaticAcceptanceRetryCount);
        Assert.Contains(planner.Id, result.NotYetStartedTaskIds);
        Assert.Equal(WorkTaskStatus.Assigned, planner.Status);
        Assert.Equal(WorkTaskStatus.Failed, developer.Status);
    }

    [Xunit.Fact]
    public void ReviseGoalBrief_NoPlannerToReplan_KeepsRetryCount()
    {
        var kernel = new AgentOrchestratorKernel();
        var tester = new TaskSpec(TaskId.New(), "Verify", AgentRole.Tester);
        var goal = kernel.CreateGoal("Original brief", [tester]);
        kernel.ActivateGoal(goal.Id, DefaultAgents());
        kernel.RecordCriterionRetryFeedback(goal.Id, tester.Id, ["Criterion unmet"]);
        Assert.Equal(1, goal.AutomaticAcceptanceRetryCount);

        var result = kernel.ReviseGoalBrief(goal.Id, "Revised brief");

        Assert.Contains(tester.Id, result.NotYetStartedTaskIds);
        Assert.Equal(1, goal.AutomaticAcceptanceRetryCount);
        Assert.DoesNotContain("retryBudgetReset=", goal.Timeline[^1].Message, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void ReviseGoalBrief_RetryBudgetReset_RecordsPreviousCount()
    {
        var kernel = new AgentOrchestratorKernel();
        var planner = new TaskSpec(TaskId.New(), "Plan", AgentRole.Planner);
        var goal = kernel.CreateGoal("Original brief", [planner]);
        kernel.RecordCriterionRetryFeedback(goal.Id, planner.Id, ["Criterion unmet"]);
        Assert.Equal(1, goal.AutomaticAcceptanceRetryCount);

        kernel.ReviseGoalBrief(goal.Id, "Revised brief", "Scope changed");

        var revision = goal.Timeline[^1];
        Assert.Equal(ProgressKind.GoalBriefRevised, revision.Kind);
        Assert.StartsWith("Goal brief revised: v1 superseded by v2; notYetStarted=", revision.Message, StringComparison.Ordinal);
        Assert.Contains("; retryBudgetReset=1. reason=Scope changed", revision.Message, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void ReviseGoalBriefPreservesIdentityHistoryAnswersAndCompletedTaskSnapshot()
    {
        var clock = new FakeClock();
        var kernel = new AgentOrchestratorKernel(clock);
        var completedTask = new TaskSpec(TaskId.New(), "Complete before revision", AgentRole.Developer);
        var pendingTask = new TaskSpec(TaskId.New(), "Dispatch after revision", AgentRole.Tester);
        var goal = kernel.CreateGoal("Original brief", [completedTask, pendingTask]);
        kernel.ActivateGoal(goal.Id, DefaultAgents());
        var clarification = kernel.RequestHumanInput(goal.Id, null, "Which contract applies?");
        kernel.SubmitHumanInput(clarification.Id, "Keep the stable contract");
        kernel.RecordTaskDispatch(
            goal.Id,
            completedTask.Id,
            new TaskDispatchRecord("worker", "worker run", "C:\\repo", clock.UtcNow));
        kernel.RecordDispatchExecutionResult(
            goal.Id,
            completedTask.Id,
            new TaskVerificationRecord(
                "worker run",
                "C:\\repo",
                0,
                "WORKER_RESULT:\nfiles: src/feature.cs\ncommands: build\ntests: pass - focused\ncommit: abc123\nblockers: none\nEND_WORKER_RESULT",
                string.Empty,
                clock.UtcNow,
                WorkerResultPresent: true,
                HasCommittedChanges: true));
        var completedBefore = JsonSerializer.Serialize(
            kernel.ExportGoalSnapshot(goal.Id).Tasks.Single(task => task.Id == completedTask.Id.Value));
        var timelineBefore = goal.Timeline.ToArray();

        clock.Advance();
        var result = kernel.ReviseGoalBrief(
            goal.Id,
            "Narrow revised brief",
            "Cut deferred scope",
            [new GoalBriefAnswerSupersession(clarification.Id, "Use the narrowed contract")]);

        Assert.Equal(goal.Id, result.GoalId);
        Assert.Equal("Narrow revised brief", goal.Objective);
        Assert.Equal([pendingTask.Id], result.NotYetStartedTaskIds);
        Assert.Equal([completedTask.Id], result.CompletedTaskIds);
        Assert.Equal(timelineBefore, goal.Timeline.Take(timelineBefore.Length));
        Assert.Equal(ProgressKind.GoalBriefRevised, goal.Timeline[^1].Kind);
        Assert.Contains("Cut deferred scope", goal.Timeline[^1].Message, StringComparison.Ordinal);
        Assert.Equal("Use the narrowed contract", clarification.Answer);
        Assert.Collection(
            clarification.AnswerHistory,
            original =>
            {
                Assert.Equal("Keep the stable contract", original.Text);
                Assert.Equal(1, original.BriefVersion);
                Assert.True(original.IsRetracted);
            },
            replacement =>
            {
                Assert.Equal("Use the narrowed contract", replacement.Text);
                Assert.Equal(2, replacement.BriefVersion);
                Assert.False(replacement.IsRetracted);
            });
        Assert.Equal(
            completedBefore,
            JsonSerializer.Serialize(kernel.ExportGoalSnapshot(goal.Id).Tasks.Single(task => task.Id == completedTask.Id.Value)));

        Assert.Collection(
            goal.BriefVersions,
            first =>
            {
                Assert.Equal(1, first.Version);
                Assert.Equal("Original brief", first.Text);
                Assert.Equal(2, first.SupersededByVersion);
                Assert.True(first.IsSuperseded);
            },
            second =>
            {
                Assert.Equal(2, second.Version);
                Assert.Equal("Narrow revised brief", second.Text);
                Assert.Equal("Cut deferred scope", second.Reason);
                Assert.True(second.IsAuthoritative);
            });

        var pendingBrief = kernel.BuildTaskBrief(goal.Id, pendingTask.Id);
        Assert.Contains("Narrow revised brief", pendingBrief.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("Original brief", pendingBrief.Content, StringComparison.Ordinal);
        Assert.Contains("Use the narrowed contract", pendingBrief.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("Keep the stable contract", pendingBrief.Content, StringComparison.Ordinal);
        Assert.Contains("answered under brief v2; current brief v2", pendingBrief.Content, StringComparison.Ordinal);
        kernel.RecordTaskDispatch(
            goal.Id,
            pendingTask.Id,
            new TaskDispatchRecord("worker", "worker run revised", "C:\\repo", clock.UtcNow));
        Assert.Equal(2, pendingTask.LastDispatch!.BriefVersion);
        Assert.Equal("Narrow revised brief", pendingTask.LastDispatch.BriefSnapshot);
    }

    [Xunit.Fact]
    public void ReviseGoalBriefChainsVersionsAndRoundTripsSnapshot()
    {
        var clock = new FakeClock();
        var kernel = new AgentOrchestratorKernel(clock);
        var goal = kernel.CreateGoal("v1 brief", [new TaskSpec(TaskId.New(), "work", AgentRole.Developer)]);

        clock.Advance();
        kernel.ReviseGoalBrief(goal.Id, "v2 brief");
        clock.Advance();
        kernel.ReviseGoalBrief(goal.Id, "  v3 brief\r\n", "second narrowing");
        var restoredKernel = AgentOrchestratorKernel.FromSnapshot(kernel.ExportSnapshot(), clock);
        var restored = restoredKernel.GetGoal(goal.Id);

        Assert.Equal([1, 2, 3], restored.BriefVersions.Select(version => version.Version));
        Assert.Equal([2, 3, null], restored.BriefVersions.Select(version => version.SupersededByVersion));
        Assert.Equal("v3 brief", restored.AuthoritativeBrief.Text);
        Assert.Single(restored.BriefVersions.Where(version => version.IsAuthoritative));
    }

    [Xunit.Fact]
    public void ReviseGoalBrief_RenderedPromptCriteriaOnly_ThrowsWithoutMutation()
    {
        var kernel = new AgentOrchestratorKernel(new FakeClock());
        var goal = kernel.CreateGoal("Original brief");
        var before = JsonSerializer.Serialize(kernel.ExportGoalSnapshot(goal.Id));
        const string brief = """
            ## Acceptance criteria
            1. See current specification, acceptance criterion 1.
            2. See current specification, acceptance criterion 2.
            """;

        var exception = Assert.Throws<RenderedPromptPlaceholderBriefException>(() => kernel.ReviseGoalBrief(goal.Id, brief));

        Assert.Contains("rendered-prompt placeholder criteria", exception.Message, StringComparison.Ordinal);
        Assert.Contains("brief-export <goal-prefix> --file <path>", exception.Message, StringComparison.Ordinal);
        Assert.Equal(before, JsonSerializer.Serialize(kernel.ExportGoalSnapshot(goal.Id)));
        Assert.Single(goal.BriefVersions);
        Assert.Equal(1, goal.AuthoritativeBrief.Version);
    }

    [Xunit.Theory]
    [Xunit.InlineData("1. ", "2")]
    [Xunit.InlineData("- ", "2")]
    [Xunit.InlineData("- ", "999999999999999999999999999999")]
    public void ReviseGoalBrief_OneRenderedPromptCriterion_RejectsForListPrefix(string prefix, string ordinal)
    {
        var kernel = new AgentOrchestratorKernel(new FakeClock());
        var goal = kernel.CreateGoal("Original brief");
        var brief = $"""
            ## Acceptance criteria
            - Confirm the revised scope.
            {prefix}See current specification, acceptance criterion {ordinal}.
            - Record the outcome.
            """;

        Assert.Throws<RenderedPromptPlaceholderBriefException>(() => kernel.ReviseGoalBrief(goal.Id, brief));
    }

    [Xunit.Theory]
    [Xunit.InlineData("Confirm the revised scope.")]
    [Xunit.InlineData("Keep the note \"See current specification, acceptance criterion 2.\" in the rendered prompt.")]
    [Xunit.InlineData("See current specification, acceptance criterion 0.")]
    [Xunit.InlineData("See current specification, acceptance criterion 01.")]
    [Xunit.InlineData("See current specification, acceptance criterion +1.")]
    [Xunit.InlineData("See current specification, acceptance criterion 1,000.")]
    [Xunit.InlineData("See current specification, acceptance criterion 1\u0662.")]
    [Xunit.InlineData("see current specification, acceptance criterion 1.")]
    [Xunit.InlineData("See current specification, acceptance criterion 1")]
    public void ReviseGoalBrief_OrdinaryOrMentioningCriteria_RevisesToNextVersion(string criterion)
    {
        var kernel = new AgentOrchestratorKernel(new FakeClock());
        var goal = kernel.CreateGoal("Original brief");
        var brief = $"## Acceptance criteria\n- {criterion}";

        var result = kernel.ReviseGoalBrief(goal.Id, brief);

        Assert.Equal(2, result.AuthoritativeVersion.Version);
        Assert.Equal(brief, goal.AuthoritativeBrief.Text);
    }

    [Xunit.Fact]
    public void ReviseGoalBriefForCriterionOwnerMapping_RenderedPromptCriteria_SkipsGuardAndExistingRejectionsHold()
    {
        var kernel = new AgentOrchestratorKernel(new FakeClock());
        var goal = kernel.CreateGoal("Original brief");
        const string brief = """
            ## Acceptance criteria
            - See current specification, acceptance criterion 1.
            """;

        var result = kernel.ReviseGoalBriefForCriterionOwnerMapping(goal.Id, brief, "Map criterion owner");

        Assert.Equal(2, result.AuthoritativeVersion.Version);
        Assert.Equal(brief, goal.AuthoritativeBrief.Text);

        const string ordinaryBrief = "## Acceptance criteria\n- Confirm the revised scope.";
        kernel.ReviseGoalBrief(goal.Id, ordinaryBrief);
        var before = JsonSerializer.Serialize(kernel.ExportGoalSnapshot(goal.Id));
        Assert.Throws<GoalBriefRevisionNoChangeException>(() => kernel.ReviseGoalBrief(goal.Id, ordinaryBrief));
        Assert.Equal(before, JsonSerializer.Serialize(kernel.ExportGoalSnapshot(goal.Id)));

        kernel.CancelGoal(goal.Id, "terminal test");
        var terminalBefore = JsonSerializer.Serialize(kernel.ExportGoalSnapshot(goal.Id));
        Assert.Throws<GoalBriefRevisionNotAllowedException>(() => kernel.ReviseGoalBrief(goal.Id, "Different brief"));
        Assert.Equal(terminalBefore, JsonSerializer.Serialize(kernel.ExportGoalSnapshot(goal.Id)));
    }

    [Xunit.Fact]
    public void ReviseGoalBriefRejectsTerminalAndIdenticalBriefsWithoutMutation()
    {
        var kernel = new AgentOrchestratorKernel(new FakeClock());
        var goal = kernel.CreateGoal("Same\nbrief", [new TaskSpec(TaskId.New(), "work", AgentRole.Developer)]);
        var before = JsonSerializer.Serialize(kernel.ExportGoalSnapshot(goal.Id));

        var noChange = Assert.Throws<GoalBriefRevisionNoChangeException>(
            () => kernel.ReviseGoalBrief(goal.Id, "Same\r\nbrief"));
        Assert.Contains("v1", noChange.Message, StringComparison.Ordinal);
        Assert.Equal(before, JsonSerializer.Serialize(kernel.ExportGoalSnapshot(goal.Id)));

        kernel.CancelGoal(goal.Id, "terminal test");
        var terminalBefore = JsonSerializer.Serialize(kernel.ExportGoalSnapshot(goal.Id));
        Assert.Throws<GoalBriefRevisionNotAllowedException>(() => kernel.ReviseGoalBrief(goal.Id, "Different brief"));
        Assert.Equal(terminalBefore, JsonSerializer.Serialize(kernel.ExportGoalSnapshot(goal.Id)));
        Assert.Throws<KeyNotFoundException>(
            () => kernel.ReviseGoalBrief(new GoalId(Guid.NewGuid().ToString("n")), "Different brief"));
    }

    [Xunit.Fact]
    public void ReviseGoalBriefDoesNotInvokeOrDispatchAnyRole()
    {
        var kernel = new AgentOrchestratorKernel(new FakeClock());
        var goal = kernel.CreateGoal("Original brief", [
            new TaskSpec(TaskId.New(), "pending developer work", AgentRole.Developer),
            new TaskSpec(TaskId.New(), "pending tester work", AgentRole.Tester)
        ]);
        var taskRecordsBefore = JsonSerializer.Serialize(kernel.ExportGoalSnapshot(goal.Id).Tasks);
        var timelineCountBefore = goal.Timeline.Count;

        kernel.ReviseGoalBrief(goal.Id, "Revised brief");

        Assert.Equal(taskRecordsBefore, JsonSerializer.Serialize(kernel.ExportGoalSnapshot(goal.Id).Tasks));
        var revisionEvents = goal.Timeline.Skip(timelineCountBefore).ToArray();
        Assert.Single(revisionEvents);
        Assert.Equal(ProgressKind.GoalBriefRevised, revisionEvents[0].Kind);
        Assert.DoesNotContain(revisionEvents, progress => progress.TaskId is not null);
        Assert.DoesNotContain(revisionEvents, progress => progress.Kind == ProgressKind.TaskDispatchRecorded);
        Assert.All(goal.Tasks, task =>
        {
            Assert.Null(task.LastDispatch);
            Assert.Null(task.LastExecution);
            Assert.Equal(WorkTaskStatus.Pending, task.Status);
        });
    }

    [Xunit.Fact]
    public void InvalidSupersessionLeavesGoalAndAnswersUnchanged()
    {
        var kernel = new AgentOrchestratorKernel(new FakeClock());
        var goal = kernel.CreateGoal("Original brief");
        var clarification = kernel.RequestHumanInput(goal.Id, null, "Which contract?");
        kernel.SubmitHumanInput(clarification.Id, "Original answer");
        var before = JsonSerializer.Serialize(kernel.ExportSnapshot());

        Assert.Throws<KeyNotFoundException>(() => kernel.ReviseGoalBrief(
            goal.Id,
            "Revised brief",
            answerSupersessions:
            [
                new GoalBriefAnswerSupersession(clarification.Id, "Replacement answer"),
                new GoalBriefAnswerSupersession(
                    new HumanInputRequestId(Guid.NewGuid().ToString("n")),
                    "Missing answer")
            ]));

        Assert.Equal(before, JsonSerializer.Serialize(kernel.ExportSnapshot()));
    }

    [Xunit.Fact]
    public void ExplicitReRefinementSupersedesPriorOutputAndRoundTripsHistory()
    {
        var clock = new FakeClock();
        var kernel = new AgentOrchestratorKernel(clock);
        var task = new TaskSpec(TaskId.New(), "consume authoritative refinement", AgentRole.Developer);
        var goal = kernel.CreateGoal("Original brief", [task]);
        var original = new RefinedSpec(
            "Original role output",
            ["Original finding"],
            VerificationClass.TestVerifiable,
            [],
            []);
        kernel.RecordGoalRefinement(goal.Id, original);
        clock.Advance();
        kernel.ReviseGoalBrief(goal.Id, "Revised brief");
        clock.Advance();
        var replacement = new RefinedSpec(
            "Replacement role output",
            ["Replacement finding"],
            VerificationClass.TestVerifiable,
            [],
            []);

        kernel.RecordGoalRefinement(goal.Id, replacement);
        var restoredKernel = AgentOrchestratorKernel.FromSnapshot(kernel.ExportSnapshot(), clock);
        var restored = restoredKernel.GetGoal(goal.Id);

        Assert.Collection(
            restored.RefinedSpecVersions,
            first =>
            {
                Assert.Equal("Original role output", first.Spec.BehavioralContract);
                Assert.Equal(["Original finding"], first.Spec.AcceptanceCriteria);
                Assert.Equal(2, first.SupersededByVersion);
                Assert.True(first.IsSuperseded);
            },
            second =>
            {
                Assert.Equal("Replacement role output", second.Spec.BehavioralContract);
                Assert.Equal(["Replacement finding"], second.Spec.AcceptanceCriteria);
                Assert.Equal(2, second.BriefVersion);
                Assert.True(second.IsAuthoritative);
            });
        var roleContext = restored.RefinedSpec!;
        Assert.Equal("Replacement role output", roleContext.BehavioralContract);
        Assert.DoesNotContain("Original finding", roleContext.AcceptanceCriteria);
        Assert.Contains("Replacement finding", roleContext.AcceptanceCriteria);
        var renderedRoleContext = restoredKernel.BuildTaskBrief(goal.Id, task.Id).Content;
        Assert.Contains("Replacement role output", renderedRoleContext, StringComparison.Ordinal);
        Assert.Contains("Replacement finding", renderedRoleContext, StringComparison.Ordinal);
        Assert.DoesNotContain("Original role output", renderedRoleContext, StringComparison.Ordinal);
        Assert.DoesNotContain("Original finding", renderedRoleContext, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void ReviseGoalBriefReDerivesRefinedCriteriaFromTheNewAuthoritativeBrief()
    {
        var clock = new FakeClock();
        var kernel = new AgentOrchestratorKernel(clock);
        var goal = kernel.CreateGoal("""
            Original brief.

            ## Acceptance criteria

            1. Original criterion.
            """);
        kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec(
            "Original behavior.",
            ["Original criterion."],
            VerificationClass.TestVerifiable,
            [],
            []));

        clock.Advance();
        var result = kernel.ReviseGoalBrief(goal.Id, """
            Revised brief.

            ## Acceptance criteria

            1. First revised criterion.
            2. Second revised criterion.
            """);

        Assert.True(result.RefinedCriteriaReDerived);
        Assert.Equal(2, result.RefinedCriteriaCount);
        Assert.Equal(
            ["First revised criterion.", "Second revised criterion."],
            goal.RefinedSpec!.AcceptanceCriteria);
        Assert.Equal(2, goal.RefinedSpecVersions.Count);
        Assert.Equal(2, goal.AuthoritativeRefinedSpecVersion!.BriefVersion);
    }

    [Xunit.Fact]
    public void ReviseGoalBrief_ReDerivingRevision_ReplacesStaleNumericBarInContractDecisionsAndWorkerText()
    {
        var kernel = new AgentOrchestratorKernel(new FakeClock());
        var task = new TaskSpec(TaskId.New(), "Consume the revised specification", AgentRole.Developer);
        var goal = kernel.CreateGoal("Original coverage brief.", [task]);
        kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec(
            "Require at least 40 percent coverage.",
            ["Coverage reaches 40 percent."],
            VerificationClass.TestVerifiable,
            [
                new("What coverage is needed?", "40 percent", "Use the initial bar."),
                new("When does the gate pass?", "At 40%", "Apply the initial bar.")
            ],
            []));

        var result = kernel.ReviseGoalBrief(goal.Id, """
            Require at least 60 percent coverage.

            ## Acceptance criteria

            1. Coverage reaches 60 percent.

            ## Reporting

            Record the measured coverage.
            """);

        Assert.True(result.RefinedCriteriaReDerived);
        var spec = goal.RefinedSpec!;
        Assert.Equal("Require at least 60 percent coverage.\n\n## Reporting\n\nRecord the measured coverage.",
            spec.BehavioralContract);
        Assert.Empty(spec.Decisions);
        Assert.Equal(["Coverage reaches 60 percent."], spec.AcceptanceCriteria);

        var renderedSpec = Assert.Single(kernel.BuildTaskBriefSource(goal.Id, task.Id).Segments,
            segment => segment.TypedProjectionIdentity == new LogicalArtifactIdentity("goal/refined-spec.json"));
        var renderedText = string.Join("\n", renderedSpec.Lines);
        Assert.Contains("Behavioral contract: Require at least 60 percent coverage.", renderedText,
            StringComparison.Ordinal);
        Assert.Contains("Coverage reaches 60 percent.", renderedText, StringComparison.Ordinal);
        Assert.DoesNotContain("40 percent", renderedText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("40%", renderedText, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void ReviseGoalBrief_UnchangedCriteria_KeepsPriorContractAndDecisions()
    {
        var kernel = new AgentOrchestratorKernel(new FakeClock());
        var goal = kernel.CreateGoal("""
            Original brief.

            ## Acceptance criteria

            1. Measure coverage.
            """);
        var decision = new RefinedSpecDecision("What coverage is needed?", "60 percent", "Use the agreed bar.");
        var original = new RefinedSpec("Measure coverage against the agreed bar.", ["Measure coverage."],
            VerificationClass.TestVerifiable, [decision], []);
        kernel.SetGoalRefinedSpec(goal.Id, original);

        var result = kernel.ReviseGoalBrief(goal.Id, """
            Revised brief prose.

            ## Acceptance criteria

            1. Measure coverage.
            """);

        Assert.False(result.RefinedCriteriaReDerived);
        Assert.Equal(original.BehavioralContract, goal.RefinedSpec!.BehavioralContract);
        Assert.Equal(decision, Assert.Single(goal.RefinedSpec.Decisions));
        Assert.Single(goal.RefinedSpecVersions);
    }

    [Xunit.Fact]
    public void ReviseGoalBrief_ReDerivingRevision_KeepsClarificationHistoryAndNonOwnershipQuestions()
    {
        const string retainedCriterion = "Record the measured coverage.";
        var kernel = new AgentOrchestratorKernel(new FakeClock());
        var goal = kernel.CreateGoal("Original brief.");
        var question = new RefinedSpecOpenQuestion("report-label", "What label should the report use?",
            "behavior", "Open", NormalizedQuestionKey: "report-label");
        var answer = new HumanInputAnswerRecord("report-format", "Keep the report in plain text.",
            DateTimeOffset.UnixEpoch, BriefVersion: 1);
        var declaration = new CriterionEvidenceDeclaration(retainedCriterion);
        kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec("Original behavior.",
            [retainedCriterion, "Use the old reporting destination."],
            VerificationClass.TestVerifiable, [], [question])
        {
            ClarificationAnswerHistory = [answer],
            CriterionEvidenceDeclarations = [declaration]
        });

        var result = kernel.ReviseGoalBrief(goal.Id, $"""
            Revised reporting behavior.

            ## Acceptance criteria

            1. {retainedCriterion}
            2. Deliver the report to the new destination.
            """);

        Assert.True(result.RefinedCriteriaReDerived);
        var spec = goal.RefinedSpec!;
        Assert.Equal(question, Assert.Single(spec.OpenQuestions));
        Assert.Equal(answer, Assert.Single(spec.ClarificationAnswerHistory));
        Assert.Equal(declaration, Assert.Single(spec.CriterionEvidenceDeclarations));
    }

    [Xunit.Fact]
    public void ReviseGoalBrief_StandaloneAcceptanceLabel_ReDerivesFourCriteriaWithoutRewritingBrief()
    {
        var clock = new FakeClock();
        var kernel = new AgentOrchestratorKernel(clock);
        var goal = kernel.CreateGoal("Original brief.");
        kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec(
            "Original behavior.",
            ["The objective is achieved."],
            VerificationClass.TestVerifiable,
            [],
            []));
        var plainLabel = "  aCcEpTaNcE cRiTeRiA:  ";
        var revisedBrief = $"""
            Revised brief.

            {plainLabel}
            1. First revised criterion.
            2. Second revised criterion.
            3. Third revised criterion.
            4. Fourth revised criterion.
            """;

        clock.Advance();
        var result = kernel.ReviseGoalBrief(goal.Id, revisedBrief);

        Assert.True(result.RefinedCriteriaReDerived);
        Assert.Equal(4, result.RefinedCriteriaCount);
        Assert.Equal(
            [
                "First revised criterion.",
                "Second revised criterion.",
                "Third revised criterion.",
                "Fourth revised criterion."
            ],
            goal.RefinedSpec!.AcceptanceCriteria);
        Assert.Equal(revisedBrief, goal.Objective);
        Assert.Equal(2, goal.BriefVersions.Count);
        Assert.Equal(2, goal.AuthoritativeRefinedSpecVersion!.BriefVersion);
    }

    [Xunit.Fact]
    public void FromSnapshot_PlainLabelBrief_DoesNotReDeriveExistingFallbackCriteria()
    {
        var clock = new FakeClock();
        var kernel = new AgentOrchestratorKernel(clock);
        var goal = kernel.CreateGoal("""
            Existing brief.

            Acceptance criteria:
            1. Explicit criterion that was not yet revised.
            """);
        kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec(
            "Existing behavior.",
            ["The objective is achieved."],
            VerificationClass.TestVerifiable,
            [],
            []));

        var restored = AgentOrchestratorKernel.FromSnapshot(kernel.ExportSnapshot(), clock).GetGoal(goal.Id);

        Assert.Equal(["The objective is achieved."], restored.RefinedSpec!.AcceptanceCriteria);
        Assert.Single(restored.RefinedSpecVersions);
        Assert.Single(restored.BriefVersions);
    }

    [Xunit.Fact]
    public void RoleContextLabelsUnstampedLegacyAnswerVersionAsUnknown()
    {
        var kernel = new AgentOrchestratorKernel(new FakeClock());
        var task = new TaskSpec(TaskId.New(), "consume clarification", AgentRole.Developer);
        var goal = kernel.CreateGoal("Original brief", [task]);
        kernel.ReviseGoalBrief(goal.Id, "Revised brief");
        kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec(
            "Contract",
            ["Criterion"],
            VerificationClass.TestVerifiable,
            [],
            [])
        {
            ClarificationAnswerHistory =
            [
                new HumanInputAnswerRecord(
                    "legacy-answer",
                    "Keep the legacy contract",
                    DateTimeOffset.UtcNow)
            ]
        });

        var roleContext = kernel.BuildTaskBrief(goal.Id, task.Id).Content;

        Assert.Contains("answered under an unknown brief version; current brief v2", roleContext, StringComparison.Ordinal);
        Assert.DoesNotContain("answered under brief v1", roleContext, StringComparison.Ordinal);
    }
}
