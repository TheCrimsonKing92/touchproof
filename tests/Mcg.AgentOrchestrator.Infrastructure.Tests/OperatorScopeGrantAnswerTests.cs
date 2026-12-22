using System.Diagnostics;
using System.Text.Json;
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
