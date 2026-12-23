using System.Diagnostics;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using AmendmentFixture = PlannerBriefAmendmentAnswerRoutingTests.Fixture;

public sealed class OperatorScopeGrantAnswerTests : CliCommandTestBase
{
    private const string Brief = "# Goal\r\nUse the selected scope.\r\n\r\n## Scope\r\n" +
        "- `src/Existing.cs`\r\n\r\n## Verification\r\nRun the focused checks.";
    private const string Answer = "Use the selected scope.";
    private const string Purpose = "Cover the focused behavior";
    private const string PathInScope = "tests/ScopedAnswer.cs";
    private const string SecondListedPath = "tests/OtherAnswer.cs";
    private const string ThirdListedPath = "tests/ThirdAnswer.cs";
    private const string ScopeLine = "- `" + PathInScope + "` — " + Purpose;
    private const string AmendmentBrief = "# Goal\nPreserve existing behavior.\n\n## Acceptance Criteria\n" +
        "1. Preserve the legacy behavior.\n2. Verify the focused behavior.\n\n## Scope\n" +
        "- `src/Existing.cs`\n\n## Verification\nRun the focused checks.";
    private const string ProposedCriterion =
        "Preserve the existing behavior for every caller. Developer owns; Acceptance executes. TEST-VERIFIABLE.";
    private const string AmendmentNote = "Apply the proposed criterion with this focused coverage.";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Clarification_grant_adds_one_scope_line_and_replay_keeps_version(bool isNew)
    {
        using var repository = new GoalRepositoryWorktreeProvisionerFixture();
        var scenario = await CreateScenario(root: repository.CheckoutPath);
        var checkout = GoalWorktrees.Ensure(repository.CheckoutPath, scenario.Goal.Id,
            trunkBranch: repository.IntegrationBranch);
        var grantPath = Path.Combine(checkout, PathInScope);
        Assert.NotEqual(repository.CheckoutPath, checkout);
        Assert.False(File.Exists(scenario.GrantPath));
        if (!isNew)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(grantPath)!);
            File.WriteAllText(grantPath, "// focused test");
        }
        Assert.DoesNotContain(GoalFileScopeInference.FromText(scenario.Goal.Objective), scope => scope.Path == PathInScope);

        const string suppliedPath = @"./tests\.\ScopedAnswer.cs";
        var args = new List<string> { "--grant-file", suppliedPath, "--grant-purpose", " " + Purpose + " " };
        if (isNew) args.Add("--grant-new");
        Submit(scenario, args);

        var pending = Assert.Single(await scenario.Intents.ListForGoalAsync(scenario.Goal.Id.Value));
        var payload = JsonSerializer.Deserialize<AnswerOperatorIntentPayload>(pending.PayloadJson, OperatorIntentJson.Options);
        Assert.Equal(Answer, payload!.Text);
        Assert.Equal(new OperatorScopeGrant(suppliedPath, " " + Purpose + " ", isNew), payload.ScopeGrant);
        Assert.Equal(1, scenario.Goal.AuthoritativeBrief.Version);
        var coordinator = OperatorIntentCoordinator.CreateDefault(scenario.Workspace);
        Assert.True(coordinator.ExecutePending(scenario.Kernel, scenario.Goal).MutatedGoalState);

        var brief = scenario.Goal.AuthoritativeBrief;
        var expectedLine = $"- {(isNew ? "new file " : "")}`{PathInScope}` — {Purpose}";
        Assert.Equal(2, brief.Version);
        Assert.Equal(Brief.Replace("- `src/Existing.cs`\r\n", $"- `src/Existing.cs`\r\n{expectedLine}\r\n"), brief.Text);
        Assert.Contains(scenario.Item.Id, brief.Reason);
        Assert.Contains(Purpose, brief.Reason);
        var scopes = GoalFileScopeInference.FromText(brief.Text);
        Assert.Contains(scopes, scope => scope.Path == PathInScope);
        Assert.Equal(!isNew, File.Exists(grantPath));
        Assert.Contains(BriefScopeSectionSelector.KeepResolvable(brief.Text, scopes, checkout),
            scope => scope.Path == PathInScope);

        // Keep the stored brief and decision, then recover the same claimed intent without its timeline marker.
        Assert.Equal(OperatorIntentStatus.Claimed, (await scenario.Intents.GetAsync(pending.Id))!.Status);
        Assert.NotNull((await scenario.Collaboration.GetDecisionStateAsync($"answer-{pending.Id}"))?.Receipt);
        var snapshot = scenario.Kernel.ExportSnapshot();
        var storedGoal = Assert.Single(snapshot.Goals);
        var recovered = AgentOrchestratorKernel.FromSnapshot(snapshot with { Goals = [storedGoal with
        {
            Timeline = storedGoal.Timeline.Where(entry => entry.OperatorIntentApplied?.IntentId != pending.Id).ToArray()
        }] });
        var goal = recovered.GetGoal(scenario.Goal.Id);
        Assert.Equal(2, goal.AuthoritativeBrief.Version);
        var recoveryCoordinator = OperatorIntentCoordinator.CreateDefault(scenario.Workspace);
        Assert.True(recoveryCoordinator.ExecutePending(recovered, goal).MutatedGoalState);
        Assert.Equal(brief, goal.AuthoritativeBrief);
        Assert.Single(goal.Timeline, entry => entry.Kind == ProgressKind.GoalBriefRevised);
        Assert.Single(goal.Timeline, entry => entry.OperatorIntentApplied?.IntentId == pending.Id);

        recoveryCoordinator.CompletePersisted([goal.Id]);
        Assert.Equal(OperatorIntentStatus.Applied, (await scenario.Intents.GetAsync(pending.Id))!.Status);
        Assert.Equal(2, goal.AuthoritativeBrief.Version);
    }

    [Theory]
    [InlineData("C:/src/Test.cs", Purpose, false, "absolute")]
    [InlineData("/src/Test.cs", Purpose, false, "absolute")]
    [InlineData(@"\\server\share\Test.cs", Purpose, false, "absolute")]
    [InlineData("tests/../src/Test.cs", Purpose, true, "parent-segment")]
    [InlineData("./.git/./hooks/Test.cs", Purpose, true, "outside-checkout")]
    [InlineData("tests", Purpose, true, "directory-target")]
    [InlineData("tests/directory.cs", Purpose, false, "directory-target")]
    [InlineData("tests/directory.cs", Purpose, true, "directory-target")]
    [InlineData("tests/ancestor.cs/Test.cs", Purpose, true, "directory-target")]
    [InlineData(PathInScope, Purpose, false, "missing-not-new")]
    [InlineData(PathInScope, "  ", true, "empty-purpose")]
    [InlineData("tests/Bad`Path.cs", Purpose, true, "invalid-characters")]
    [InlineData("tests/Bad\nPath.cs", Purpose, true, "invalid-characters")]
    [InlineData(PathInScope, "purpose\n## Scope", true, "invalid-characters")]
    [InlineData(PathInScope, "Also grant `src/Another.cs`", true, "invalid-characters")]
    public async Task Unsafe_grant_leaves_answer_unqueued(string path, string purpose, bool isNew, string reason)
    {
        var scenario = await CreateScenario();
        Directory.CreateDirectory(Path.Combine(scenario.Workspace.ExecutionDirectory, "tests", "directory.cs"));
        File.WriteAllText(Path.Combine(scenario.Workspace.ExecutionDirectory, "tests", "ancestor.cs"), "// file");
        var args = new List<string> { "--grant-file", path, "--grant-purpose", purpose };
        if (isNew) args.Add("--grant-new");
        await AssertRefused(scenario, reason, args);
    }

    [Theory]
    [InlineData("grant-incomplete", "--grant-new")]
    [InlineData("grant-incomplete", "--grant-file", PathInScope)]
    [InlineData("grant-incomplete", "--grant-purpose", Purpose, "--grant-file")]
    [InlineData("grant-repeated", "--grant-file", PathInScope, "--grant-file", PathInScope, "--grant-purpose", Purpose)]
    [InlineData("grant-repeated", "--grant-purpose", Purpose, "--grant-purpose", Purpose, "--grant-file", PathInScope)]
    [InlineData("grant-repeated", "--grant-file", PathInScope, "--grant-purpose", Purpose, "--grant-new", "--grant-new")]
    public async Task Invalid_flag_combinations_leave_answer_unqueued(string reason, params string[] flags) =>
        await AssertRefused(await CreateScenario(), reason, flags);

    [Fact]
    public async Task New_file_under_an_escaping_directory_link_leaves_answer_unqueued()
    {
        var scenario = await CreateScenario();
        var external = CreateTempDirectory();
        var link = Path.Combine(scenario.Workspace.ExecutionDirectory, "tests", "linked");
        if (OperatingSystem.IsWindows())
        {
            var result = TestChildProcessCapture.Run(new ProcessStartInfo
            {
                FileName = "cmd.exe", WorkingDirectory = scenario.Workspace.ExecutionDirectory,
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { "/d", "/c", "mklink", "/J", link, external }
            });
            Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        }
        else
        {
            Directory.CreateSymbolicLink(link, external);
        }

        try
        {
            Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
            await AssertRefused(scenario, "link-escape",
                ["--grant-file", "tests/linked/nested/Test.cs", "--grant-purpose", Purpose, "--grant-new"]);
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public async Task Grant_file_removed_after_enqueue_rejects_before_resolving_answer()
    {
        var scenario = await CreateScenario();
        File.WriteAllText(scenario.GrantPath, "// focused test");
        Submit(scenario, ["--grant-file", PathInScope, "--grant-purpose", Purpose]);
        var intent = Assert.Single(await scenario.Intents.ListForGoalAsync(scenario.Goal.Id.Value));
        File.Delete(scenario.GrantPath);

        OperatorIntentCoordinator.CreateDefault(scenario.Workspace).ExecutePending(scenario.Kernel, scenario.Goal);
        var rejected = await scenario.Intents.GetAsync(intent.Id);
        Assert.Equal(OperatorIntentStatus.Rejected, rejected!.Status);
        Assert.Contains("missing-not-new", rejected.Outcome);
        Assert.Equal(1, scenario.Goal.AuthoritativeBrief.Version);
        Assert.Equal(CollaborationItemStatus.Raised, (await ReadClarification(scenario)).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Accepted_amendment_grant_adds_criterion_and_scope_line_in_one_revision(bool held)
    {
        using var fixture = new AmendmentFixture(objective: AmendmentBrief, proposedText: ProposedCriterion);
        var workspace = CreateRefinedWorkspace(fixture.Root);
        var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        CreateAmendmentGrantFile(workspace);
        if (held)
        {
            fixture.Kernel.SubmitHumanInput(fixture.Request.Id, "Resolve the amendment in the brief.");
            Assert.Equal(fixture.Request.Id, fixture.Kernel.GetPlannerBriefAmendmentRevisionPending(fixture.Goal.Id)?.RequestId);
        }
        Assert.DoesNotContain(GoalFileScopeInference.FromText(fixture.Goal.AuthoritativeBrief.Text), scope => scope.Path == PathInScope);

        SubmitAmendmentGrant(fixture, workspace, "accept");

        var pending = Assert.Single(await intents.ListForGoalAsync(fixture.Goal.Id.Value));
        Assert.Equal(OperatorIntentStatus.Pending, pending.Status);
        Assert.Equal(1, fixture.Goal.AuthoritativeBrief.Version);
        var coordinator = OperatorIntentCoordinator.CreateDefault(workspace);
        Assert.True(coordinator.ExecutePending(fixture.Kernel, fixture.Goal).MutatedGoalState);
        coordinator.CompletePersisted([fixture.Goal.Id]);
        Assert.Equal(OperatorIntentStatus.Applied, (await intents.GetAsync(pending.Id))!.Status);
        Assert.Equal(PlannerBriefAmendmentDisposition.Accept, fixture.Request.AuthoritativeAnswer!.AmendmentDisposition);

        var brief = fixture.Goal.AuthoritativeBrief;
        Assert.Equal(2, brief.Version);
        Assert.Equal(new[] { ProposedCriterion, "Verify the focused behavior." }, AcceptanceCriteriaParser.ParseDeclared(brief.Text));
        Assert.Single(brief.Text.Split('\n'), line => line == $"- `{PathInScope}` — {Purpose}");
        Assert.Equal(AmendmentNote, brief.Reason);
        Assert.Single(fixture.Goal.Timeline, entry => entry.Kind == ProgressKind.GoalBriefRevised);
        Assert.Contains(GoalFileScopeInference.FromText(brief.Text),
            scope => scope.Path == PathInScope && scope.Provenance == FileScopeProvenance.Explicit);
    }

    [Theory]
    [InlineData("decline", "grant-category-unsupported")]
    [InlineData("accept", "missing-not-new")]
    public async Task Amendment_grant_is_refused_before_enqueue(string disposition, string reason)
    {
        using var fixture = new AmendmentFixture(objective: AmendmentBrief, proposedText: ProposedCriterion);
        var workspace = CreateRefinedWorkspace(fixture.Root);
        var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        if (disposition == "decline") CreateAmendmentGrantFile(workspace);
        var originalBrief = fixture.Goal.AuthoritativeBrief;

        var error = Assert.Throws<ArgumentException>(() => SubmitAmendmentGrant(fixture, workspace, disposition));

        Assert.StartsWith(reason + ":", error.Message);
        Assert.Empty(await intents.ListForGoalAsync(fixture.Goal.Id.Value));
        Assert.Equal(1, fixture.Goal.AuthoritativeBrief.Version);
        Assert.Equal(originalBrief, fixture.Goal.AuthoritativeBrief);
        Assert.False(fixture.Request.IsCompleted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Accepted_amendment_grant_replay_keeps_version_and_scope(bool kernelPersisted)
    {
        using var fixture = new AmendmentFixture(objective: AmendmentBrief, proposedText: ProposedCriterion);
        var workspace = CreateRefinedWorkspace(fixture.Root);
        var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        var collaboration = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        CreateAmendmentGrantFile(workspace);
        SubmitAmendmentGrant(fixture, workspace, "accept");
        var pending = Assert.Single(await intents.ListForGoalAsync(fixture.Goal.Id.Value));
        var beforeApply = fixture.Kernel.ExportSnapshot();
        Assert.True(OperatorIntentCoordinator.CreateDefault(workspace).ExecutePending(fixture.Kernel, fixture.Goal).MutatedGoalState);
        var appliedBrief = fixture.Goal.AuthoritativeBrief;
        Assert.Equal(2, appliedBrief.Version);
        Assert.Equal(OperatorIntentStatus.Claimed, (await intents.GetAsync(pending.Id))!.Status);
        Assert.NotNull((await collaboration.GetDecisionStateAsync($"answer-{pending.Id}"))?.Receipt);

        var snapshot = kernelPersisted ? fixture.Kernel.ExportSnapshot() : beforeApply;
        var storedGoal = Assert.Single(snapshot.Goals);
        fixture.Kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with { Goals = [storedGoal with
        {
            Timeline = storedGoal.Timeline.Where(entry => entry.OperatorIntentApplied?.IntentId != pending.Id).ToArray()
        }] });
        Assert.Equal(kernelPersisted, fixture.Request.IsCompleted);
        Assert.Equal(kernelPersisted ? 2 : 1, fixture.Goal.AuthoritativeBrief.Version);
        Assert.DoesNotContain(fixture.Goal.Timeline, entry => entry.OperatorIntentApplied?.IntentId == pending.Id);
        var recoveryCoordinator = OperatorIntentCoordinator.CreateDefault(workspace);
        Assert.True(recoveryCoordinator.ExecutePending(fixture.Kernel, fixture.Goal).MutatedGoalState);
        recoveryCoordinator.CompletePersisted([fixture.Goal.Id]);

        var recoveredBrief = fixture.Goal.AuthoritativeBrief;
        Assert.Equal(appliedBrief.Version, recoveredBrief.Version);
        Assert.Equal(appliedBrief.Text, recoveredBrief.Text);
        Assert.Equal(appliedBrief.Reason, recoveredBrief.Reason);
        if (kernelPersisted) Assert.Equal(appliedBrief.RecordedAt, recoveredBrief.RecordedAt);
        Assert.Single(recoveredBrief.Text.Split('\n'), line => line == $"- `{PathInScope}` — {Purpose}");
        Assert.Single(fixture.Goal.Timeline, entry => entry.Kind == ProgressKind.GoalBriefRevised);
        Assert.Single(fixture.Goal.Timeline, entry => entry.OperatorIntentApplied?.IntentId == pending.Id);
        Assert.Equal(OperatorIntentStatus.Applied, (await intents.GetAsync(pending.Id))!.Status);
    }

    [Fact]
    public void Amendment_grant_for_declared_path_preserves_scope()
    {
        var objective = AmendmentBrief.Replace("src/Existing.cs", PathInScope, StringComparison.Ordinal);
        using var fixture = new AmendmentFixture(objective: objective, proposedText: ProposedCriterion);
        var workspace = CreateRefinedWorkspace(fixture.Root);
        CreateAmendmentGrantFile(workspace);
        SubmitAmendmentGrant(fixture, workspace, "accept");

        Assert.True(OperatorIntentCoordinator.CreateDefault(workspace).ExecutePending(fixture.Kernel, fixture.Goal).MutatedGoalState);

        var brief = fixture.Goal.AuthoritativeBrief;
        Assert.Equal(2, brief.Version);
        Assert.Equal(AmendmentNote, brief.Reason);
        Assert.Equal(objective.Replace("Preserve the legacy behavior.", ProposedCriterion, StringComparison.Ordinal), brief.Text);
    }

    [Fact]
    public async Task Ordinary_human_input_grant_adds_one_scope_line_in_answer_intent()
    {
        var scenario = await CreateScenario();
        File.WriteAllText(scenario.GrantPath, "// focused test");
        var request = scenario.Kernel.RequestHumanInput(scenario.Goal.Id, null, "Answer an ordinary request", HumanWaitKind.Other);
        var originalBrief = scenario.Goal.AuthoritativeBrief;
        Assert.DoesNotContain(GoalFileScopeInference.FromText(originalBrief.Text), scope => scope.Path == PathInScope);

        SubmitHumanInputGrant(scenario, request);

        var pending = Assert.Single(await scenario.Intents.ListForGoalAsync(scenario.Goal.Id.Value));
        Assert.Equal(OperatorIntentStatus.Pending, pending.Status);
        Assert.False(request.IsCompleted);
        Assert.Equal(originalBrief, scenario.Goal.AuthoritativeBrief);
        var coordinator = OperatorIntentCoordinator.CreateDefault(scenario.Workspace);
        Assert.True(coordinator.ExecutePending(scenario.Kernel, scenario.Goal).MutatedGoalState);
        coordinator.CompletePersisted([scenario.Goal.Id]);

        Assert.Equal(OperatorIntentStatus.Applied, (await scenario.Intents.GetAsync(pending.Id))!.Status);
        Assert.True(request.IsCompleted);
        Assert.Equal(Answer, request.Answer);
        var brief = scenario.Goal.AuthoritativeBrief;
        Assert.Equal(originalBrief.Version + 1, brief.Version);
        Assert.Equal(Brief.Replace("- `src/Existing.cs`\r\n", $"- `src/Existing.cs`\r\n{ScopeLine}\r\n"), brief.Text);
        Assert.Equal($"Scope grant from human-input request {request.Id.Value} for {Purpose}", brief.Reason);
        Assert.Contains(GoalFileScopeInference.FromText(brief.Text),
            scope => scope.Path == PathInScope && scope.Provenance == FileScopeProvenance.Explicit);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ordinary_human_input_grant_replay_keeps_version_and_scope(bool kernelPersisted)
    {
        var scenario = await CreateScenario();
        File.WriteAllText(scenario.GrantPath, "// focused test");
        var request = scenario.Kernel.RequestHumanInput(scenario.Goal.Id, null, "Answer an ordinary request", HumanWaitKind.Other);
        SubmitHumanInputGrant(scenario, request);
        var pending = Assert.Single(await scenario.Intents.ListForGoalAsync(scenario.Goal.Id.Value));
        var beforeApply = scenario.Kernel.ExportSnapshot();
        Assert.True(OperatorIntentCoordinator.CreateDefault(scenario.Workspace)
            .ExecutePending(scenario.Kernel, scenario.Goal).MutatedGoalState);
        var appliedBrief = scenario.Goal.AuthoritativeBrief;
        Assert.Equal(2, appliedBrief.Version);
        Assert.Equal(OperatorIntentStatus.Claimed, (await scenario.Intents.GetAsync(pending.Id))!.Status);
        Assert.NotNull((await scenario.Collaboration.GetDecisionStateAsync($"answer-{pending.Id}"))?.Receipt);

        var snapshot = kernelPersisted ? scenario.Kernel.ExportSnapshot() : beforeApply;
        var storedGoal = Assert.Single(snapshot.Goals);
        var recovered = AgentOrchestratorKernel.FromSnapshot(snapshot with { Goals = [storedGoal with
        {
            Timeline = storedGoal.Timeline.Where(entry => entry.OperatorIntentApplied?.IntentId != pending.Id).ToArray()
        }] });
        var goal = recovered.GetGoal(scenario.Goal.Id);
        var recoveredRequest = Assert.Single(recovered.HumanInputRequests, candidate => candidate.Id == request.Id);
        Assert.Equal(kernelPersisted, recoveredRequest.IsCompleted);
        Assert.Equal(kernelPersisted ? 2 : 1, goal.AuthoritativeBrief.Version);
        Assert.DoesNotContain(goal.Timeline, entry => entry.OperatorIntentApplied?.IntentId == pending.Id);
        var coordinator = OperatorIntentCoordinator.CreateDefault(scenario.Workspace);
        Assert.True(coordinator.ExecutePending(recovered, goal).MutatedGoalState);
        coordinator.CompletePersisted([goal.Id]);

        Assert.True(recoveredRequest.IsCompleted);
        Assert.Equal(Answer, recoveredRequest.Answer);
        var brief = goal.AuthoritativeBrief;
        Assert.Equal(appliedBrief.Version, brief.Version);
        Assert.Equal(appliedBrief.Text, brief.Text);
        Assert.Equal(appliedBrief.Reason, brief.Reason);
        if (kernelPersisted) Assert.Equal(appliedBrief.RecordedAt, brief.RecordedAt);
        Assert.Single(brief.Text.Split("\r\n"), line => line == ScopeLine);
        Assert.Single(goal.Timeline, entry => entry.Kind == ProgressKind.GoalBriefRevised);
        Assert.Single(goal.Timeline, entry => entry.OperatorIntentApplied?.IntentId == pending.Id);
        Assert.Equal(OperatorIntentStatus.Applied, (await scenario.Intents.GetAsync(pending.Id))!.Status);
    }

    [Fact]
    public async Task Ordinary_human_input_grant_for_missing_file_is_refused_before_enqueue()
    {
        var scenario = await CreateScenario();
        var request = scenario.Kernel.RequestHumanInput(scenario.Goal.Id, null, "Answer an ordinary request", HumanWaitKind.Other);
        var originalBrief = scenario.Goal.AuthoritativeBrief;
        Assert.False(File.Exists(scenario.GrantPath));

        var error = Assert.Throws<ArgumentException>(() => SubmitHumanInputGrant(scenario, request));

        Assert.StartsWith("missing-not-new:", error.Message);
        Assert.Empty(await scenario.Intents.ListForGoalAsync(scenario.Goal.Id.Value));
        Assert.Equal(originalBrief, scenario.Goal.AuthoritativeBrief);
        Assert.False(request.IsCompleted);
    }

    [Fact]
    public async Task Integration_scope_answer_with_grant_requires_typed_command()
    {
        var scenario = await CreateScenario();
        File.WriteAllText(scenario.GrantPath, "// focused test");
        var request = scenario.Kernel.RequestHumanInputDeduplicated(scenario.Goal.Id, null, "Resolve integration scope.",
            kind: HumanWaitKind.Other, isAutoDefaultable: false, isDismissible: false,
            questionFingerprint: "integration-scope:" + Guid.NewGuid().ToString("N")).Request;
        var originalBrief = scenario.Goal.AuthoritativeBrief;
        SubmitHumanInputGrant(scenario, request);
        var pending = Assert.Single(await scenario.Intents.ListForGoalAsync(scenario.Goal.Id.Value));
        Assert.Equal(OperatorIntentStatus.Pending, pending.Status);

        OperatorIntentCoordinator.CreateDefault(scenario.Workspace).ExecutePending(scenario.Kernel, scenario.Goal);

        var rejected = await scenario.Intents.GetAsync(pending.Id);
        Assert.Equal(OperatorIntentStatus.Rejected, rejected!.Status);
        Assert.Contains("Use the typed integration-scope command to resolve this requirement.", rejected.Outcome);
        Assert.Equal(originalBrief, scenario.Goal.AuthoritativeBrief);
        Assert.False(request.IsCompleted);
    }

    [Fact]
    public async Task Amendment_grant_without_disposition_is_refused_before_enqueue()
    {
        using var fixture = new AmendmentFixture(objective: AmendmentBrief, proposedText: ProposedCriterion);
        var workspace = CreateRefinedWorkspace(fixture.Root);
        var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        var originalBrief = fixture.Goal.AuthoritativeBrief;
        var args = new[] { "attention", "answer", fixture.Request.Id.Value, Answer, "--grant-file", PathInScope,
            "--grant-purpose", Purpose, "--grant-new" };

        var error = Assert.Throws<ArgumentException>(() => ExecuteCliAndCapture(args, fixture.Kernel, workspace));

        Assert.StartsWith("grant-category-unsupported: Planner amendment", error.Message);
        Assert.Empty(await intents.ListForGoalAsync(fixture.Goal.Id.Value));
        Assert.Equal(originalBrief, fixture.Goal.AuthoritativeBrief);
        Assert.False(fixture.Request.IsCompleted);
    }

    [Fact]
    public async Task Single_grant_over_multi_path_amendment_is_refused_before_enqueue()
    {
        string[] paths = [PathInScope, SecondListedPath, ThirdListedPath];
        using var fixture = new AmendmentFixture(objective: AmendmentBrief, proposedText: ScopeList(paths), kind: "scope_grant");
        var workspace = CreateRefinedWorkspace(fixture.Root);
        CreateListedFiles(workspace, paths);
        var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        var before = fixture.Goal.AuthoritativeBrief;

        var error = Assert.Throws<ArgumentException>(() => SubmitAmendmentGrant(fixture, workspace, "accept"));

        AssertIncompleteListedGrant(error.Message);
        Assert.Empty(await intents.ListForGoalAsync(fixture.Goal.Id.Value));
        Assert.Equal(before, fixture.Goal.AuthoritativeBrief);
        Assert.False(fixture.Request.IsCompleted);
        Assert.Empty(fixture.Request.AnswerHistory);
    }

    [Fact]
    public async Task Queued_single_grant_over_multi_path_amendment_is_rejected_by_coordinator()
    {
        string[] paths = [PathInScope, SecondListedPath, ThirdListedPath];
        using var fixture = new AmendmentFixture(objective: AmendmentBrief, proposedText: ScopeList(paths), kind: "scope_grant");
        var workspace = CreateRefinedWorkspace(fixture.Root);
        CreateListedFiles(workspace, paths);
        var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        var before = fixture.Goal.AuthoritativeBrief;
        var payload = new AnswerOperatorIntentPayload(OperatorAnswerTargetKind.HumanInput, fixture.Request.Id.Value,
            fixture.Goal.Id.Value, AmendmentNote, OperatorActorKind.Human,
            AmendmentDisposition: PlannerBriefAmendmentDisposition.Accept,
            ScopeGrant: new OperatorScopeGrant("./" + PathInScope, Purpose, false));
        var pending = await intents.EnqueueAsync(new OperatorIntentRecord(Guid.NewGuid().ToString("N"),
            Guid.NewGuid().ToString("N"), OperatorIntentVerbs.Answer, fixture.Goal.Id.Value, null,
            JsonSerializer.Serialize(payload, OperatorIntentJson.Options), [], "operator", "cli", "local-process",
            DateTimeOffset.UtcNow, ActorKind: OperatorActorKind.Human));
        Assert.Equal(OperatorIntentStatus.Pending, pending.Status);

        var coordinator = OperatorIntentCoordinator.CreateDefault(workspace);
        coordinator.ExecutePending(fixture.Kernel, fixture.Goal);
        coordinator.CompletePersisted([fixture.Goal.Id]);

        var rejected = Assert.IsType<OperatorIntentRecord>(await intents.GetAsync(pending.Id));
        Assert.Equal(OperatorIntentStatus.Rejected, rejected.Status);
        const string rejectionPrefix = "Rejected answer: ";
        var outcome = Assert.IsType<string>(rejected.Outcome);
        Assert.StartsWith(rejectionPrefix, outcome, StringComparison.Ordinal);
        AssertIncompleteListedGrant(outcome[rejectionPrefix.Length..]);
        Assert.Equal(before, fixture.Goal.AuthoritativeBrief);
        Assert.False(fixture.Request.IsCompleted);
        Assert.Empty(fixture.Request.AnswerHistory);
    }

    [Fact]
    public async Task Single_grant_for_single_listed_path_adds_it_in_one_revision_and_completes()
    {
        using var fixture = new AmendmentFixture(objective: AmendmentBrief, proposedText: ScopeList([PathInScope]), kind: "scope_grant");
        var workspace = CreateRefinedWorkspace(fixture.Root);
        CreateAmendmentGrantFile(workspace);
        var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        var before = fixture.Goal.AuthoritativeBrief;

        SubmitAmendmentGrant(fixture, workspace, "accept");

        var pending = Assert.Single(await intents.ListForGoalAsync(fixture.Goal.Id.Value));
        Assert.Equal(OperatorIntentStatus.Pending, pending.Status);
        var coordinator = OperatorIntentCoordinator.CreateDefault(workspace);
        Assert.True(coordinator.ExecutePending(fixture.Kernel, fixture.Goal).MutatedGoalState);
        coordinator.CompletePersisted([fixture.Goal.Id]);

        Assert.Equal(OperatorIntentStatus.Applied, (await intents.GetAsync(pending.Id))!.Status);
        Assert.True(fixture.Request.IsCompleted);
        var answer = Assert.IsType<HumanInputAnswerRecord>(fixture.Request.AuthoritativeAnswer);
        Assert.Equal(PlannerBriefAmendmentDisposition.Accept, answer.AmendmentDisposition);
        Assert.Contains($"Scope additions granted: {PathInScope}; remaining: none", answer.Text, StringComparison.Ordinal);
        var brief = fixture.Goal.AuthoritativeBrief;
        Assert.Equal(before.Version + 1, brief.Version);
        Assert.Single(fixture.Goal.Timeline, entry => entry.Kind == ProgressKind.GoalBriefRevised);
        Assert.Equal(before.Text.Replace("\n\n## Verification", $"\n{ScopeLine}\n\n## Verification", StringComparison.Ordinal), brief.Text);
        Assert.True(PlannerBriefAmendmentBriefEditor.HasSameDeclaredSection(before.Text, brief.Text));
    }

    [Fact]
    public async Task Accept_with_all_listed_grants_fifteen_paths_in_one_revision()
    {
        var paths = Enumerable.Range(1, 15).Select(index => $"tests/Focused{index}.cs").ToArray();
        using var fixture = new AmendmentFixture(objective: AmendmentBrief, proposedText: ScopeList(paths), kind: "scope_grant");
        var workspace = CreateRefinedWorkspace(fixture.Root);
        CreateListedFiles(workspace, paths);
        var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        var before = fixture.Goal.AuthoritativeBrief;
        Assert.Equal(paths, PlannerBriefAmendmentBriefEditor.GetScopeOnlyAdditions(fixture.Request.Amendment!));

        SubmitAllListed(fixture, workspace);

        var pending = Assert.Single(await intents.ListForGoalAsync(fixture.Goal.Id.Value));
        Assert.Equal(OperatorIntentStatus.Pending, pending.Status);
        Assert.Equal(before, fixture.Goal.AuthoritativeBrief);
        var coordinator = OperatorIntentCoordinator.CreateDefault(workspace);
        Assert.True(coordinator.ExecutePending(fixture.Kernel, fixture.Goal).MutatedGoalState);
        coordinator.CompletePersisted([fixture.Goal.Id]);

        var brief = fixture.Goal.AuthoritativeBrief;
        Assert.Equal(OperatorIntentStatus.Applied, (await intents.GetAsync(pending.Id))!.Status);
        Assert.Equal(PlannerBriefAmendmentDisposition.Accept, fixture.Request.AuthoritativeAnswer!.AmendmentDisposition);
        Assert.Equal(before.Version + 1, brief.Version);
        Assert.Single(fixture.Goal.Timeline, entry => entry.Kind == ProgressKind.GoalBriefRevised);
        var scopeLines = string.Join('\n', paths.Select(path => $"- `{path}` — {Purpose}"));
        Assert.Equal(before.Text.Replace("\n\n## Verification", $"\n{scopeLines}\n\n## Verification", StringComparison.Ordinal), brief.Text);
        Assert.True(PlannerBriefAmendmentBriefEditor.HasSameDeclaredSection(before.Text, brief.Text));
        Assert.Contains($"Scope additions granted: {string.Join(", ", paths)}; remaining: none",
            fixture.Request.AuthoritativeAnswer.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("grant-conflict", "--amendment", "accept", "--grant-purpose", Purpose, "--grant-file", PathInScope)]
    [InlineData("grant-conflict", "--amendment", "accept", "--grant-purpose", Purpose, "--grant-new")]
    [InlineData("grant-incomplete", "--amendment", "accept")]
    [InlineData("empty-purpose", "--amendment", "accept", "--grant-purpose", "  ")]
    [InlineData("grant-repeated", "--amendment", "accept", "--grant-purpose", Purpose, "--grant-purpose", Purpose)]
    [InlineData("grant-repeated", "--amendment", "accept", "--grant-purpose", Purpose, "--grant-all-listed")]
    [InlineData("grant-all-listed-ineligible", "--amendment", "decline", "--grant-purpose", Purpose)]
    [InlineData("grant-all-listed-ineligible", "--grant-purpose", Purpose)]
    public async Task Invalid_all_listed_options_leave_answer_unqueued(string reason, params string[] options)
    {
        using var fixture = new AmendmentFixture(objective: AmendmentBrief, proposedText: ScopeList([PathInScope]), kind: "scope_grant");
        var workspace = CreateRefinedWorkspace(fixture.Root);
        CreateAmendmentGrantFile(workspace);

        await AssertAllListedRefused(fixture, workspace, reason, options);
    }

    [Theory]
    [InlineData("scope_grant", "Add the focused tests to Scope.")]
    [InlineData("criterion_replacement", "Replace criterion 1 and add `tests/ScopedAnswer.cs` to Scope.")]
    public async Task All_listed_requires_nonempty_scope_only_additions(string kind, string proposal)
    {
        using var fixture = new AmendmentFixture(objective: AmendmentBrief, proposedText: proposal, kind: kind);
        var workspace = CreateRefinedWorkspace(fixture.Root);
        CreateAmendmentGrantFile(workspace);

        await AssertAllListedRefused(fixture, workspace, "grant-all-listed-ineligible",
            ["--amendment", "accept", "--grant-purpose", Purpose]);
    }

    [Fact]
    public async Task All_listed_requires_a_planner_amendment_target()
    {
        var scenario = await CreateScenario();
        var request = scenario.Kernel.RequestHumanInput(scenario.Goal.Id, null, "Answer an ordinary request", HumanWaitKind.Other);
        var before = scenario.Goal.AuthoritativeBrief;

        var error = Assert.Throws<ArgumentException>(() => ExecuteCliAndCapture(
            ["attention", "answer", request.Id.Value, Answer, "--amendment", "accept", "--grant-all-listed", "--grant-purpose", Purpose],
            scenario.Kernel, scenario.Workspace));

        Assert.StartsWith("grant-all-listed-ineligible:", error.Message);
        Assert.Empty(await scenario.Intents.ListForGoalAsync(scenario.Goal.Id.Value));
        Assert.Equal(before, scenario.Goal.AuthoritativeBrief);
        Assert.False(request.IsCompleted);
    }

    [Fact]
    public async Task All_listed_with_a_missing_path_leaves_scope_unchanged_and_answer_unqueued()
    {
        const string missingPath = "tests/MissingAnswer.cs";
        using var fixture = new AmendmentFixture(objective: AmendmentBrief,
            proposedText: ScopeList([PathInScope, missingPath]), kind: "scope_grant");
        var workspace = CreateRefinedWorkspace(fixture.Root);
        CreateAmendmentGrantFile(workspace);
        Assert.False(File.Exists(Path.Combine(workspace.ExecutionDirectory, missingPath)));

        await AssertAllListedRefused(fixture, workspace, "missing-not-new", ["--amendment", "accept", "--grant-purpose", Purpose]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task All_listed_replay_keeps_brief_version_and_scope(bool briefPersisted, bool answerPersisted)
    {
        string[] paths = ["src/Existing.cs", PathInScope, "tests/OtherAnswer.cs"];
        var proposal = $"Criterion 1 unchanged. Scope adds {ScopeList([.. paths, "./" + PathInScope])}.";
        using var fixture = new AmendmentFixture(objective: AmendmentBrief, proposedText: proposal);
        var workspace = CreateRefinedWorkspace(fixture.Root);
        CreateListedFiles(workspace, paths);
        var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        var collaboration = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        SubmitAllListed(fixture, workspace);
        var pending = Assert.Single(await intents.ListForGoalAsync(fixture.Goal.Id.Value));
        var before = fixture.Kernel.ExportSnapshot();
        Assert.True(OperatorIntentCoordinator.CreateDefault(workspace).ExecutePending(fixture.Kernel, fixture.Goal).MutatedGoalState);
        var applied = fixture.Kernel.ExportSnapshot();
        var appliedBrief = fixture.Goal.AuthoritativeBrief;
        Assert.Equal(2, appliedBrief.Version);
        Assert.Equal(OperatorIntentStatus.Claimed, (await intents.GetAsync(pending.Id))!.Status);
        Assert.NotNull((await collaboration.GetDecisionStateAsync($"answer-{pending.Id}"))?.Receipt);

        var storedGoal = Assert.Single(answerPersisted ? applied.Goals : before.Goals);
        if (briefPersisted)
        {
            var revisedGoal = Assert.Single(applied.Goals);
            storedGoal = storedGoal with
            {
                Objective = revisedGoal.Objective,
                BriefVersions = revisedGoal.BriefVersions,
                Timeline = answerPersisted
                    ? revisedGoal.Timeline.Where(entry => entry.OperatorIntentApplied?.IntentId != pending.Id).ToArray()
                    : [.. storedGoal.Timeline, Assert.Single(revisedGoal.Timeline, entry => entry.Kind == ProgressKind.GoalBriefRevised)]
            };
        }
        fixture.Kernel = AgentOrchestratorKernel.FromSnapshot(before with
        {
            Goals = [storedGoal],
            HumanInputRequests = answerPersisted ? applied.HumanInputRequests : before.HumanInputRequests
        });
        Assert.Equal(briefPersisted ? 2 : 1, fixture.Goal.AuthoritativeBrief.Version);
        Assert.Equal(answerPersisted, fixture.Request.IsCompleted);

        var coordinator = OperatorIntentCoordinator.CreateDefault(workspace);
        Assert.True(coordinator.ExecutePending(fixture.Kernel, fixture.Goal).MutatedGoalState);
        coordinator.CompletePersisted([fixture.Goal.Id]);

        var recovered = fixture.Goal.AuthoritativeBrief;
        Assert.Equal(appliedBrief.Version, recovered.Version);
        Assert.Equal(appliedBrief.Reason, recovered.Reason);
        Assert.Equal(appliedBrief.Text, recovered.Text);
        if (briefPersisted) Assert.Equal(appliedBrief.RecordedAt, recovered.RecordedAt);
        var scopeLines = recovered.Text.Split('\n').Where(line => line.StartsWith("- `", StringComparison.Ordinal));
        Assert.Equal(["- `src/Existing.cs`", ScopeLine, $"- `tests/OtherAnswer.cs` — {Purpose}"], scopeLines);
        Assert.Single(fixture.Goal.Timeline, entry => entry.Kind == ProgressKind.GoalBriefRevised);
        Assert.Equal(PlannerBriefAmendmentDisposition.Accept, fixture.Request.AuthoritativeAnswer!.AmendmentDisposition);
        Assert.Contains($"Scope additions granted: {string.Join(", ", paths)}; remaining: none",
            fixture.Request.AuthoritativeAnswer.Text, StringComparison.Ordinal);
        Assert.Equal(OperatorIntentStatus.Applied, (await intents.GetAsync(pending.Id))!.Status);
    }

    [Fact]
    public void Attention_answer_help_lists_all_listed_grant()
    {
        var output = CaptureConsole(() => Assert.True(CliCommandHelp.TryPrintStartupHelp(["attention", "answer", "--help"])));

        Assert.Contains("--grant-all-listed --grant-purpose <text>", CliCommandHelp.AttentionUsage, StringComparison.Ordinal);
        Assert.Contains("--grant-all-listed --grant-purpose <text>", output, StringComparison.Ordinal);
    }

    private static void AssertIncompleteListedGrant(string error)
    {
        Assert.StartsWith("grant-listed-incomplete:", error, StringComparison.Ordinal);
        Assert.Contains(SecondListedPath, error, StringComparison.Ordinal);
        Assert.Contains(ThirdListedPath, error, StringComparison.Ordinal);
        Assert.DoesNotContain(PathInScope, error, StringComparison.Ordinal);
        Assert.Contains("--grant-all-listed --grant-purpose <text>", error, StringComparison.Ordinal);
    }

    private static string ScopeList(IEnumerable<string> paths) => string.Join(", ", paths.Select(path => $"`{path}`"));

    private static void CreateListedFiles(OrchestratorWorkspace workspace, IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            var target = Path.Combine(workspace.ExecutionDirectory, path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, "// focused test");
        }
    }

    private static void SubmitAllListed(AmendmentFixture fixture, OrchestratorWorkspace workspace) =>
        PlannerBriefAmendmentAnswerRoutingTests.ExecuteAttentionAnswer(fixture, workspace,
            [AmendmentNote, "--amendment", "accept", "--grant-all-listed", "--grant-purpose", Purpose]);

    private static async Task AssertAllListedRefused(AmendmentFixture fixture, OrchestratorWorkspace workspace,
        string reason, string[] options)
    {
        var before = fixture.Goal.AuthoritativeBrief;
        var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        var error = Assert.Throws<ArgumentException>(() => PlannerBriefAmendmentAnswerRoutingTests.ExecuteAttentionAnswer(
            fixture, workspace, [AmendmentNote, "--grant-all-listed", .. options]));

        Assert.StartsWith(reason + ":", error.Message);
        Assert.Empty(await intents.ListForGoalAsync(fixture.Goal.Id.Value));
        Assert.Equal(before, fixture.Goal.AuthoritativeBrief);
        Assert.False(fixture.Request.IsCompleted);
    }

    private static void CreateAmendmentGrantFile(OrchestratorWorkspace workspace)
    {
        var path = Path.Combine(workspace.ExecutionDirectory, PathInScope);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "// focused test");
    }

    private static void SubmitAmendmentGrant(AmendmentFixture fixture, OrchestratorWorkspace workspace, string disposition) =>
        PlannerBriefAmendmentAnswerRoutingTests.ExecuteAttentionAnswer(fixture, workspace,
            [AmendmentNote, "--amendment", disposition, "--grant-file", PathInScope, "--grant-purpose", Purpose]);

    private async Task<Scenario> CreateScenario(string? root = null)
    {
        root ??= CreateTempDirectory();
        var workspace = CreateRefinedWorkspace(root);
        Directory.CreateDirectory(Path.Combine(root, "tests"));
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal(Brief);
        var collaboration = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var item = await collaboration.RaiseAsync(CollaborationItemType.Clarification, goal.Id.Value,
            "Scope", "Which scope?", $"spec-clarification:{goal.Id.Value}:scope:scope-grant");
        var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        return new Scenario(kernel, goal, item, workspace, collaboration, intents);
    }

    private void Submit(Scenario scenario, IReadOnlyList<string> flags) =>
        ExecuteCliAndCapture(["attention", "answer", scenario.Goal.Id.Value[..8], scenario.Item.Id[..8], Answer, .. flags],
            scenario.Kernel, scenario.Workspace);

    private void SubmitHumanInputGrant(Scenario scenario, HumanInputRequest request) =>
        ExecuteCliAndCapture(["attention", "answer", request.Id.Value, Answer, "--grant-file", PathInScope, "--grant-purpose", Purpose],
            scenario.Kernel, scenario.Workspace);

    private async Task AssertRefused(Scenario scenario, string reason, IReadOnlyList<string> flags)
    {
        var error = Assert.Throws<ArgumentException>(() => Submit(scenario, flags));
        Assert.StartsWith(reason + ":", error.Message);
        Assert.Empty(await scenario.Intents.ListForGoalAsync(scenario.Goal.Id.Value));
        Assert.Equal(1, scenario.Goal.AuthoritativeBrief.Version);
        Assert.Equal(CollaborationItemStatus.Raised, (await ReadClarification(scenario)).Status);
    }

    private static async Task<CollaborationItem> ReadClarification(Scenario scenario) =>
        (await scenario.Collaboration.ListAsync(scenario.Goal.Id.Value)).Single(item => item.Id == scenario.Item.Id);

    private sealed record Scenario(AgentOrchestratorKernel Kernel, Goal Goal, CollaborationItem Item,
        OrchestratorWorkspace Workspace, CollaborationItemStore Collaboration, SqliteOperatorIntentStore Intents)
    {
        internal string GrantPath => Path.Combine(Workspace.ExecutionDirectory, PathInScope);
    }
}
