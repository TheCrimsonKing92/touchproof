using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class CliCommandTestsHumanInputSupersede : CliCommandTestBase
{
    private protected override bool UsesGit => false;

    [Xunit.Fact]
    public void SupersedeCommand_ReportsAuthoritativeAnswer_AndMapperReturnsAuditHistory()
    {
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var kernel = new AgentOrchestratorKernel();
        var task = new TaskSpec(TaskId.New(), "Wait for a choice.", AgentRole.Planner);
        var goal = kernel.CreateGoal("Correct a clarification.", [task]);
        var request = kernel.RequestHumanInput(goal.Id, task.Id, "Which value?");
        kernel.SubmitHumanInput(request.Id, "Use one second.");

        var output = ExecuteCliAndCapture(
            ["supersede", goal.Id.Value[..8], request.Id.Value[..8], "Use five seconds."],
            kernel,
            workspace);

        Assert.Contains("Authoritative answer: Use five seconds.", output, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void SupersedeCommand_ScopesRequestLookupToOwningGoal()
    {
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var kernel = new AgentOrchestratorKernel();
        var owner = kernel.CreateGoal("Owner", [new TaskSpec(TaskId.New(), "Plan.", AgentRole.Planner)]);
        var other = kernel.CreateGoal("Other", [new TaskSpec(TaskId.New(), "Plan.", AgentRole.Planner)]);
        var request = kernel.RequestHumanInput(owner.Id, owner.Tasks.Single().Id, "Which value?");
        kernel.SubmitHumanInput(request.Id, "A");

        var error = Assert.ThrowsAny<KeyNotFoundException>(() => ExecuteCliAndCapture(
            ["supersede", other.Id.Value[..8], request.Id.Value[..8], "B"],
            kernel,
            workspace));

        Assert.Contains("was not found on goal", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("belongs to a different goal", error.Message, StringComparison.Ordinal);
        Assert.Equal("A", request.Answer);
    }

    [Xunit.Fact]
    public async Task SupersedeCommand_CorrectsClosedSpecClarification_AndPreservesAuditHistory()
    {
        var root = CreateTempDirectory();
        var workspace = CreateRefinedWorkspace(root);
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        var kernel = new AgentOrchestratorKernel();
        var task = new TaskSpec(TaskId.New(), "Implement Use 5 seconds without changing Notice text.", AgentRole.Developer);
        var goal = kernel.CreateGoal("Prior artifact says Use 5 seconds. Notice text remains.", [task]);
        var correlationKey = $"spec-clarification:{goal.Id.Value}:minimum-backoff-values";
        kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec(
            "Use the selected backoff.",
            ["The selected backoff is applied."],
            VerificationClass.TestVerifiable,
            [new RefinedSpecDecision(
                "Which backoff?",
                "Use 5 seconds",
                $"Answered by operator (key: {correlationKey}).")],
            [new RefinedSpecOpenQuestion(
                correlationKey,
                "Which backoff?",
                "minimum-backoff-values",
                "Answered",
                "Use 5 seconds") ]));
        var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var item = await store.RaiseAsync(
            CollaborationItemType.Clarification,
            goal.Id.Value,
            "Minimum backoff values",
            "Which backoff?",
            correlationKey);
        Assert.True(await store.TryResolveAsync(correlationKey, "Use 5 seconds"));

        var ordinaryAnswer = ExecuteCliAndCapture(
            ["attention", "answer", goal.Id.Value[..8], "minimum-backoff-values", "5 seconds"],
            kernel,
            workspace);
        var answerIntentStore = SqliteOperatorIntentStore.ForDirectories(
            workspace.OrchestratorDirectory, workspace.LogDirectory);
        var answerIntent = Assert.Single(await answerIntentStore.ListForGoalAsync(goal.Id.Value));
        OperatorIntentCoordinator.CreateDefault(workspace).ExecutePending(kernel, goal);
        var rejectedAnswer = await answerIntentStore.GetAsync(answerIntent.Id);
        Assert.Equal(OperatorIntentStatus.Rejected, rejectedAnswer!.Status);
        var output = ExecuteCliAndCapture(
            ["supersede", goal.Id.Value[..8], "minimum-backoff-values", "5 seconds"],
            kernel,
            workspace);
        await repository.SaveAsync(kernel);
        var providers = new InMemoryModelProviderRegistry([]);
        var pending = Xunit.Assert.Throws<InvalidOperationException>(() =>
            GoalDispatchOperations.EnsureRefinedForSpecConsumer(
                kernel,
                workspace,
                providers,
                goal));
        Xunit.Assert.StartsWith("SPEC_REFINEMENT_PENDING", pending.Message, StringComparison.Ordinal);
        _ = await GoalRefinementWorkCoordinator.ProcessAsync(
            repository,
            workspace,
            providers,
            WorkerProfileCatalog.Default(),
            goal.Id);
        kernel = await repository.LoadAsync();
        var updated = Assert.Single((await store.ListAsync(goal.Id.Value)).Where(candidate => candidate.Id == item.Id));
        var historyOutput = ExecuteCliAndCapture(
            ["attention", "show", "--all", goal.Id.Value[..8]],
            kernel,
            workspace);
        var brief = kernel.BuildTaskBrief(goal.Id, task.Id).Content;

        Assert.Contains("verb=answer", ordinaryAnswer, StringComparison.Ordinal);
        Assert.Contains("already answered — use supersede", rejectedAnswer.Outcome, StringComparison.Ordinal);
        Assert.Contains("Authoritative answer: 5 seconds", output, StringComparison.Ordinal);
        Assert.Equal("5 seconds", updated.Resolution);
        Assert.Equal(2, updated.AnswerHistory?.Count);
        Assert.True(updated.AnswerHistory![0].IsRetracted);
        Assert.Equal(updated.AnswerHistory[1].Id, updated.AnswerHistory[0].SupersededByAnswerId);
        Assert.False(updated.AnswerHistory[1].IsRetracted);
        Assert.Contains("retracted supersededBy=", historyOutput, StringComparison.Ordinal);
        Assert.Contains("authoritative: 5 seconds", historyOutput, StringComparison.Ordinal);
        Assert.Contains("5 seconds", brief, StringComparison.Ordinal);
        Assert.DoesNotContain("Use 5 seconds", brief, StringComparison.Ordinal);
        Assert.Contains("Notice text remains", brief, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public async Task SupersedeCommand_RefreshesLinkedPrecedentCompatibilitySnapshot()
    {
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Choose a billing provider.");
        var correlationKey = $"spec-clarification:{goal.Id.Value}:billing-provider";
        var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var raised = await store.RaiseAsync(
            CollaborationItemType.Clarification,
            goal.Id.Value,
            "Billing provider",
            "Stripe or Paddle?",
            correlationKey);
        Assert.True(await store.TryResolveAsync(
            correlationKey,
            "A",
            briefVersion: goal.AuthoritativeBrief.Version));
        var resolved = Assert.Single(await store.ListAsync(goal.Id.Value));
        Assert.NotNull(resolved.AuthoritativeAnswer);
        var firstAnswer = resolved.AuthoritativeAnswer!;
        var precedents = new SpecRefinerPrecedentStore(workspace.SpecRefinerPrecedentsPath);
        await precedents.RecordPrecedentAsync(
            "billing-provider",
            firstAnswer.Text,
            "Operator clarification answer.",
            originItemId: resolved.Id,
            originGoalId: resolved.GoalId,
            originAnswerId: firstAnswer.Id,
            originBriefVersion: firstAnswer.BriefVersion);

        ExecuteCliAndCapture(
            ["supersede", goal.Id.Value[..8], raised.Id[..8], "B"],
            kernel,
            workspace);

        var updated = Assert.Single(await store.ListAsync(goal.Id.Value));
        Assert.NotNull(updated.AuthoritativeAnswer);
        var current = updated.AuthoritativeAnswer!;
        var precedent = await precedents.TryGetPrecedentAsync("billing-provider");
        Assert.NotNull(precedent);
        Assert.Equal("B", current.Text);
        Assert.Equal("B", precedent!.Choice);
        Assert.Equal(updated.Id, precedent.OriginItemId);
        Assert.Equal(current.Id, precedent.OriginAnswerId);
        Assert.Equal(current.BriefVersion, precedent.OriginBriefVersion);
    }

    [Xunit.Theory]
    [Xunit.InlineData(true)]
    [Xunit.InlineData(false)]
    public async Task SupersedeCommand_RecordsCorrectionsForMatchingApplications(bool hasMatchingApplication)
    {
        var workspace = OrchestratorWorkspace.ForDirectory(CreateTempDirectory());
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Choose a billing provider.");
        var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var key = $"spec-clarification:{goal.Id.Value}:billing-provider";
        var item = await store.RaiseAsync(CollaborationItemType.Clarification, goal.Id.Value,
            "Billing provider", "Stripe or Paddle?", key);
        Assert.True(await store.TryResolveAsync(key, "Stripe", briefVersion: goal.AuthoritativeBrief.Version));

        var log = new StandingRulingActivityLog(workspace.StandingRulingActivityPath);
        var appliedKey = hasMatchingApplication ? key : $"{key}-other";
        var seeded = await log.AppendAsync([
            StandingRulingActivity.Applied(goal.Id.Value, "ruling-a", appliedKey, "Author answer."),
            StandingRulingActivity.Applied(goal.Id.Value, "ruling-b", appliedKey, "Author answer."),
            StandingRulingActivity.Applied(goal.Id.Value, "ruling-a", appliedKey, "Another Author answer."),
            StandingRulingActivity.Applied("other-goal", "ruling-c", key, "Another goal."),
            StandingRulingActivity.Applied(goal.Id.Value, "ruling-refiner", null, "Refiner answer.")]);
        Assert.True(seeded.Succeeded, seeded.Failure);
        var originalActivity = await log.ListAllAsync();
        const string replacement = "Use Paddle.\nKeep Stripe for existing subscriptions.";

        ExecuteCliAndCapture(["supersede", goal.Id.Value[..8], item.Id[..8], replacement], kernel, workspace);

        var updated = Assert.Single(await store.ListAsync(goal.Id.Value));
        Assert.Equal(replacement, updated.AuthoritativeAnswer?.Text);
        var history = await log.ListAllAsync();
        Assert.Equal(originalActivity, history.Take(originalActivity.Count));
        var corrections = history.Skip(originalActivity.Count).ToArray();
        string[] expectedRulings = hasMatchingApplication ? ["ruling-a", "ruling-b"] : [];
        Assert.Equal(expectedRulings, corrections.Select(entry => entry.RulingId));
        Assert.All(corrections, entry =>
        {
            Assert.Equal(StandingRulingActivityKind.Corrected, entry.Kind);
            Assert.Equal(goal.Id.Value, entry.GoalId);
            Assert.Equal(key, entry.CorrelationKey);
            Assert.Equal(replacement, entry.Detail);
        });
    }

    [Xunit.Fact]
    public async Task ReviseCommand_RecordsRefinerCorrectionAndReportsIt()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(CreateTempDirectory());
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Use Stripe.");
        var goalId = goal.Id.Value;
        var log = new StandingRulingActivityLog(workspace.StandingRulingActivityPath);
        var seeded = await log.AppendAsync([
            StandingRulingActivity.Applied(goalId, "ruling-a", null, "Refiner settled a fork.")]);
        Assert.True(seeded.Succeeded, seeded.Failure);
        const string replacement = "Use Paddle = monthly";

        var output = ExecuteCliAndCapture(
            ["revise", goalId[..8], "Use Paddle.", "--correct-ruling", $"ruling-a={replacement}"],
            kernel, workspace);

        Assert.Equal("Use Paddle.", goal.AuthoritativeBrief.Text);
        var correction = Assert.Single(await log.ListAllAsync(), entry => entry.Kind == StandingRulingActivityKind.Corrected);
        Assert.Equal(goalId, correction.GoalId);
        Assert.Equal("ruling-a", correction.RulingId);
        Assert.Null(correction.CorrelationKey);
        Assert.Equal(replacement, correction.Detail);
        Assert.Equal($"Recorded standing ruling correction: goal={goalId} ruling=ruling-a.",
            Assert.Single(output.Split(Environment.NewLine).Where(line =>
                line.StartsWith("Recorded standing ruling correction:", StringComparison.Ordinal))));

        using var report = new StringWriter();
        using var errors = new StringWriter();
        Assert.Equal(0, CliStandingRulingCommands.Run(["standing-rulings", "--activity"], workspace, report, errors));
        var lines = report.ToString().Split(Environment.NewLine);
        Assert.Contains($"goalId={goalId} | clarificationsBefore=0 | clarificationsAfter=0 | applied=1 | corrected=1", lines);
        Assert.Contains("rulingId=ruling-a | corrected=1", lines);
    }

    [Xunit.Theory]
    [Xunit.InlineData("unknown=Use Paddle", "standing ruling unknown")]
    [Xunit.InlineData("keyed-only=Use Paddle", "standing ruling keyed-only")]
    [Xunit.InlineData("other-goal=Use Paddle", "standing ruling other-goal")]
    [Xunit.InlineData("ruling-a", "--correct-ruling requires")]
    [Xunit.InlineData("=Use Paddle", "--correct-ruling requires")]
    [Xunit.InlineData("ruling-a=", "--correct-ruling requires")]
    [Xunit.InlineData("ruling-a=   ", "--correct-ruling requires")]
    [Xunit.InlineData(null, "--correct-ruling requires")]
    [Xunit.InlineData("ruling-a=Keep Stripe", "different replacements for standing ruling ruling-a")]
    public async Task ReviseCommand_InvalidRulingCorrectionDoesNotChangeBriefOrActivity(string? value, string diagnostic)
    {
        var workspace = OrchestratorWorkspace.ForDirectory(CreateTempDirectory());
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Use Stripe.");
        var goalId = goal.Id.Value;
        var log = new StandingRulingActivityLog(workspace.StandingRulingActivityPath);
        var seeded = await log.AppendAsync([
            StandingRulingActivity.Applied(goalId, "ruling-a", null, "Refiner settled a fork."),
            StandingRulingActivity.Applied(goalId, "keyed-only", "clarification", "Clarification answer."),
            StandingRulingActivity.Applied("another-goal", "other-goal", null, "Refiner on another goal.")]);
        Assert.True(seeded.Succeeded, seeded.Failure);
        var originalActivity = await log.ListAllAsync();
        var originalVersion = goal.AuthoritativeBrief.Version;
        var originalVersionCount = goal.BriefVersions.Count;
        List<string> args = ["revise", goalId[..8], "Use Paddle.", "--correct-ruling", "ruling-a=Use Paddle", "--correct-ruling"];
        if (value is not null)
            args.Add(value);

        var error = Assert.Throws<ArgumentException>(() => ExecuteCliAndCapture(args, kernel, workspace));

        Assert.Contains(diagnostic, error.Message, StringComparison.Ordinal);
        Assert.Equal(originalVersion, goal.AuthoritativeBrief.Version);
        Assert.Equal(originalVersionCount, goal.BriefVersions.Count);
        Assert.Equal("Use Stripe.", goal.AuthoritativeBrief.Text);
        Assert.Equal(originalActivity, await log.ListAllAsync());
    }

    [Xunit.Fact]
    public async Task ReviseCommand_RecordsEachDistinctRulingOncePerRevision()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(CreateTempDirectory());
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Use Stripe.");
        var goalId = goal.Id.Value;
        var log = new StandingRulingActivityLog(workspace.StandingRulingActivityPath);
        var seeded = await log.AppendAsync([
            StandingRulingActivity.Applied(goalId, "ruling-a", null, "First fork."),
            StandingRulingActivity.Applied(goalId, "ruling-a", null, "Second fork."),
            StandingRulingActivity.Applied(goalId, "ruling-b", null, "Another ruling.")]);
        Assert.True(seeded.Succeeded, seeded.Failure);

        ExecuteCliAndCapture(
            ["revise", goalId[..8], "Use monthly billing.", "--correct-ruling", "ruling-a=Monthly",
                "--correct-ruling", "ruling-a=Monthly", "--correct-ruling", "ruling-b=Use Paddle"], kernel, workspace);

        var firstCorrections = (await log.ListAllAsync()).Where(entry => entry.Kind == StandingRulingActivityKind.Corrected).ToArray();
        Assert.Equal(2, firstCorrections.Length);
        Assert.Equal("Monthly", Assert.Single(firstCorrections, entry => entry.RulingId == "ruling-a").Detail);
        Assert.Equal("Use Paddle", Assert.Single(firstCorrections, entry => entry.RulingId == "ruling-b").Detail);

        ExecuteCliAndCapture(
            ["revise", goalId[..8], "Use annual billing.", "--correct-ruling", "ruling-a=Annual"], kernel, workspace);

        var corrections = (await log.ListAllAsync()).Where(entry => entry.Kind == StandingRulingActivityKind.Corrected).ToArray();
        Assert.Equal(firstCorrections, corrections[..2]);
        var added = Assert.Single(corrections[2..]);
        Assert.Equal("ruling-a", added.RulingId);
        Assert.Equal("Annual", added.Detail);
        using var report = new StringWriter();
        Assert.Equal(0, CliStandingRulingCommands.Run(["standing-rulings", "--activity"], workspace, report));
        Assert.Contains("rulingId=ruling-a | corrected=2", report.ToString(), StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public async Task ReviseCommand_WhenCorrectionAppendFails_KeepsRevisionAndReportsFailure()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(CreateTempDirectory());
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Use Stripe.");
        var path = workspace.StandingRulingActivityPath;
        var log = new StandingRulingActivityLog(path);
        var seeded = await log.AppendAsync([
            StandingRulingActivity.Applied(goal.Id.Value, "ruling-a", null, "Refiner settled a fork.")]);
        Assert.True(seeded.Succeeded, seeded.Failure);
        var originalActivity = await log.ListAllAsync();
        using var heldLease = new FileStream(path + ".bak.lock", FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None, bufferSize: 1, FileOptions.DeleteOnClose);

        var output = string.Empty;
        var warnings = CaptureConsoleError(() => output = ExecuteCliAndCapture(
            ["revise", goal.Id.Value[..8], "Use Paddle.", "--correct-ruling", "ruling-a=Use Paddle"], kernel, workspace));

        Assert.Equal("Use Paddle.", goal.AuthoritativeBrief.Text);
        Assert.Contains("Could not persist standing ruling activity", warnings, StringComparison.Ordinal);
        Assert.DoesNotContain("Recorded standing ruling correction:", output, StringComparison.Ordinal);
        Assert.Equal(originalActivity, await log.ListAllAsync());
    }

    [Xunit.Fact]
    public async Task SupersedeCommand_WhenPrecedentSnapshotRefreshFails_LiveConsumptionUsesAuthoritativeAnswer()
    {
        const string matchingJson = """
            ```json
            {
              "behavioralContract": "Integrates with billing.",
              "acceptanceCriteria": ["Charge applied"],
              "verificationClass": "TestVerifiable",
              "decisions": [],
              "forks": [{"kind": "external-contract", "topicKey": "billing-provider", "refinerConfidence": "low", "blastRadius": "high", "question": "Stripe or Paddle?", "choice": "", "rationale": "No prior art."}]
            }
            ```
            """;
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Choose a billing provider.");
        var correlationKey = $"spec-clarification:{goal.Id.Value}:billing-provider";
        var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var raised = await store.RaiseAsync(
            CollaborationItemType.Clarification,
            goal.Id.Value,
            "Spec clarification needed: Stripe or Paddle?",
            "Fork kind: external-contract\nQuestion: Stripe or Paddle?",
            correlationKey);
        Assert.True(await store.TryResolveAsync(
            correlationKey,
            "A",
            briefVersion: goal.AuthoritativeBrief.Version));
        var resolved = Assert.Single(await store.ListAsync(goal.Id.Value));
        Assert.NotNull(resolved.AuthoritativeAnswer);
        var firstAnswer = resolved.AuthoritativeAnswer!;
        var precedents = new SpecRefinerPrecedentStore(workspace.SpecRefinerPrecedentsPath);
        await precedents.RecordPrecedentAsync(
            "billing-provider",
            firstAnswer.Text,
            "Operator clarification answer.",
            originItemId: resolved.Id,
            originGoalId: resolved.GoalId,
            originAnswerId: firstAnswer.Id,
            originBriefVersion: firstAnswer.BriefVersion);

        string warning;
        using (File.Open(
            workspace.SpecRefinerPrecedentsPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read))
        {
            warning = CaptureConsoleError(() => ExecuteCliAndCapture(
                ["supersede", goal.Id.Value[..8], raised.Id[..8], "B"],
                kernel,
                workspace));
        }

        var stalePrecedent = await precedents.TryGetPrecedentAsync("billing-provider");
        Assert.NotNull(stalePrecedent);
        Assert.Equal("A", stalePrecedent.Choice);
        Assert.Equal(firstAnswer.Id, stalePrecedent.OriginAnswerId);
        Assert.Contains("could not be refreshed", warning, StringComparison.Ordinal);
        ModelFunctionCatalogStore.Save(workspace.ModelFunctionCatalogPath, new ModelFunctionCatalog([
            new ModelFunctionBinding(
                ModelFunctionPurposes.SpecRefiner,
                ModelLane.CheapApi,
                new ModelProfile("fake-refiner", "fake-model", ModelCapability.Text, SubscriptionMode.ApiKey))
        ]));
        var providers = new InMemoryModelProviderRegistry([
            new FakeSmokeProvider(text: matchingJson, providerName: "fake-refiner")
        ]);
        var service = new GoalRefinementService(
            providers,
            ModelFunctionCatalogStore.Load(workspace.ModelFunctionCatalogPath),
            store,
            precedents,
            WorkerProfileCatalog.Default());
        var laterGoal = kernel.CreateGoal("Choose the same billing provider again.");

        var result = await service.RefineAsync(kernel, laterGoal.Id);

        var decision = Assert.Single(result.Spec.Decisions);
        var authoritativeAnswer = Assert.Single(await store.ListAsync(goal.Id.Value)).AuthoritativeAnswer;
        Assert.NotNull(authoritativeAnswer);
        Assert.Equal("B", authoritativeAnswer.Text);
        Assert.Equal("B", decision.Choice);
        Assert.Contains(authoritativeAnswer.Id, decision.Rationale, StringComparison.Ordinal);
    }
}
