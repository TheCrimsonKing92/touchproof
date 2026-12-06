using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each scenario has its own workspace and stores.
public sealed class OperatorCriterionOwnerMappingAnswerTests : CliCommandTestBase
{
    private const string AcceptanceLine = "Developer owns; Acceptance executes. TEST-VERIFIABLE.";
    private const string OperatorLine = "Operator owns; Operator executes. REAL-WORLD-DEPENDENT.";
    private const string ConflictingLine = "Operator owns; Acceptance executes. TEST-VERIFIABLE.";
    private const string ConflictingExecutionLine =
        "Operator owns execution; Acceptance owns execution. TEST-VERIFIABLE.";
    private const string Brief = "# Goal\r\nPreserve evidence ownership.\r\n\r\n## Acceptance criteria\r\n" +
        "1. Check the first result. " + AcceptanceLine + "\r\n" +
        "2. Check the second result. " + ConflictingLine + "\r\n" +
        "3. Retain the third result.\r\n\r\n## Scope\r\n- `src/Existing.cs`";
    private const string Answer = "Use the declared evidence owner.";
    private const string OwnershipBlocker = "ownership answer cannot take effect until the brief is revised";
    private const string GrantedFile = "tests/OwnershipCheck.cs";
    private const string GrantPurpose = "Verify the ownership mapping";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mapping_flags_parse_into_structured_mapping(bool inline)
    {
        var scenario = await CreateScenarioAsync();
        Submit(scenario, inline ? ["--map-criterion=2", "--map-owner=Operator"] : ["--map-criterion", "2", "--map-owner", "operator"]);

        var intent = Assert.Single(await scenario.Intents.ListForGoalAsync(scenario.Goal.Id.Value));
        var payload = JsonSerializer.Deserialize<AnswerOperatorIntentPayload>(intent.PayloadJson, OperatorIntentJson.Options);
        Assert.NotNull(payload);
        Assert.Equal(scenario.Item.Id, payload.TargetId);
        Assert.Equal(Answer, payload.Text);
        Assert.Equal(new OperatorCriterionOwnerMapping(2, "operator"), payload.CriterionOwnerMapping);
    }

    [Theory]
    [InlineData(true, "mapping-incomplete", "--map-criterion", "2")]
    [InlineData(true, "mapping-incomplete", "--map-owner", "acceptance")]
    [InlineData(true, "mapping-criterion-out-of-range", "--map-criterion", "0", "--map-owner", "acceptance")]
    [InlineData(true, "mapping-criterion-out-of-range", "--map-criterion", "4", "--map-owner", "acceptance")]
    [InlineData(true, "mapping-owner-unsupported", "--map-criterion", "2", "--map-owner", "reviewer")]
    [InlineData(false, "mapping-target-ineligible", "--map-criterion", "2", "--map-owner", "acceptance")]
    [InlineData(true, "mapping-owner-sentence-missing", "--map-criterion", "3", "--map-owner", "acceptance")]
    [InlineData(true, "mapping-repeated", "--map-criterion", "2", "--map-owner", "acceptance", "--map-owner=operator")]
    public async Task Invalid_mapping_leaves_answer_unqueued(bool ownership, string reason, params string[] flags)
    {
        var scenario = await CreateScenarioAsync(ownership);

        var error = Assert.Throws<ArgumentException>(() => Submit(scenario, flags));
        Assert.StartsWith(reason + ":", error.Message);
        Assert.Empty(await scenario.Intents.ListForGoalAsync(scenario.Goal.Id.Value));
        Assert.Equal(1, scenario.Goal.AuthoritativeBrief.Version);
        Assert.Equal(CollaborationItemStatus.Raised, (await ReadClarificationAsync(scenario)).Status);
    }

    [Theory]
    [InlineData(ConflictingLine, "acceptance", AcceptanceLine)]
    [InlineData(ConflictingLine, "operator", OperatorLine)]
    [InlineData(ConflictingExecutionLine, "acceptance", AcceptanceLine)]
    [InlineData(ConflictingExecutionLine, "operator", OperatorLine)]
    [InlineData("OPERATOR-OWNED; ACCEPTANCE-GATE-OWNED. TEST-VERIFIABLE.", "acceptance", AcceptanceLine)]
    [InlineData("Operator owns execution. executed by the acceptance gate. TEST-VERIFIABLE.", "operator", OperatorLine)]
    public void Editor_rewrites_only_named_criterion_owner_sentence(string declarations, string owner, string expected)
    {
        var brief = Brief.Replace("2. Check the second result. " + ConflictingLine,
            "2. Check the second result.\r\n   - Verify the details. It executes. " + declarations + "\t  ",
            StringComparison.Ordinal);

        var revised = BriefCriterionOwnerEditor.Rewrite(brief, new(2, owner));

        Assert.Equal(brief.Replace(declarations, expected, StringComparison.Ordinal), revised);
    }

    [Fact]
    public void Editor_requires_an_owner_declaration_before_verification_marker()
    {
        var brief = Brief.Replace(ConflictingLine, "It executes. TEST-VERIFIABLE.", StringComparison.Ordinal);

        var error = Assert.Throws<InvalidOperationException>(() => BriefCriterionOwnerEditor.Rewrite(brief, new(2, "operator")));

        Assert.StartsWith("mapping-owner-sentence-missing:", error.Message);
    }

    [Fact]
    public async Task Mapping_that_leaves_conflicting_ownership_is_unqueued()
    {
        var text = Brief.Replace(ConflictingLine,
            "Operator owns runtime evidence. Acceptance owns execution. TEST-VERIFIABLE.", StringComparison.Ordinal);
        var scenario = await CreateScenarioAsync(text: text);

        var error = Assert.Throws<ArgumentException>(() => Submit(scenario,
            ["--map-criterion", "2", "--map-owner", "acceptance"]));

        Assert.StartsWith("mapping-owner-sentence-missing:", error.Message);
        Assert.Empty(await scenario.Intents.ListForGoalAsync(scenario.Goal.Id.Value));
        Assert.Equal(1, scenario.Goal.AuthoritativeBrief.Version);
        Assert.Equal(CollaborationItemStatus.Raised, (await ReadClarificationAsync(scenario)).Status);
    }

    [Theory]
    [InlineData("acceptance", AcceptanceLine, true)]
    [InlineData("acceptance", AcceptanceLine, false)]
    [InlineData("operator", OperatorLine, true)]
    [InlineData("operator", OperatorLine, false)]
    public async Task Ownership_answer_with_mapping_revises_brief_once_and_clears_gate(
        string owner, string expected, bool revisionPersisted)
    {
        var text = Brief.Replace(ConflictingLine, ConflictingExecutionLine, StringComparison.Ordinal);
        var scenario = await CreateScenarioAsync(text: text);
        Assert.True(AcceptanceCriterionOwnershipMarker.HasConflictingDeclaredEvidenceOwners(
            AcceptanceCriteriaParser.ParseDeclared(scenario.Goal.AuthoritativeBrief.Text)[1]));
        var initialSnapshot = scenario.Kernel.ExportSnapshot();
        Submit(scenario, ["--map-criterion", "2", "--map-owner", owner]);
        var intent = Assert.Single(await scenario.Intents.ListForGoalAsync(scenario.Goal.Id.Value));

        var coordinator = OperatorIntentCoordinator.CreateDefault(scenario.Workspace);
        Assert.True(coordinator.ExecutePending(scenario.Kernel, scenario.Goal).MutatedGoalState);

        var brief = scenario.Goal.AuthoritativeBrief;
        Assert.Equal(2, brief.Version);
        Assert.Contains(intent.Id, brief.Reason);
        Assert.Contains(scenario.Item.Id, brief.Reason);
        Assert.Contains("criterion 2", brief.Reason);
        Assert.Equal(text.Replace(ConflictingExecutionLine, expected, StringComparison.Ordinal), brief.Text);
        Assert.False(AcceptanceCriterionOwnershipMarker.HasConflictingDeclaredEvidenceOwners(
            scenario.Goal.RefinedSpec!.AcceptanceCriteria[1]));
        var item = await ReadClarificationAsync(scenario);
        Assert.Equal(Answer, item.AuthoritativeAnswer?.Text);
        Assert.DoesNotContain(OwnershipBlocker, GoalRefinementGate.Evaluate(scenario.Goal, null, new([item])).Detail);

        Assert.Equal(OperatorIntentStatus.Claimed, (await scenario.Intents.GetAsync(intent.Id))!.Status);
        Assert.NotNull((await scenario.Collaboration.GetDecisionStateAsync($"answer-{intent.Id}"))?.Receipt);
        var snapshot = revisionPersisted ? scenario.Kernel.ExportSnapshot() : initialSnapshot;
        var storedGoal = Assert.Single(snapshot.Goals);
        var recovered = AgentOrchestratorKernel.FromSnapshot(snapshot with { Goals = [storedGoal with
        {
            Timeline = storedGoal.Timeline.Where(entry => entry.OperatorIntentApplied?.IntentId != intent.Id).ToArray()
        }] });
        var goal = recovered.GetGoal(scenario.Goal.Id);
        Assert.Equal(revisionPersisted ? 2 : 1, goal.AuthoritativeBrief.Version);
        var replay = OperatorIntentCoordinator.CreateDefault(scenario.Workspace);
        Assert.True(replay.ExecutePending(recovered, goal).MutatedGoalState);

        Assert.Equal(2, goal.AuthoritativeBrief.Version);
        Assert.Equal(brief.Text, goal.AuthoritativeBrief.Text);
        Assert.Equal(brief.Reason, goal.AuthoritativeBrief.Reason);
        Assert.Single(goal.Timeline, entry => entry.Kind == ProgressKind.GoalBriefRevised);
        Assert.Single(goal.Timeline, entry => entry.OperatorIntentApplied?.IntentId == intent.Id);
        Assert.DoesNotContain(OwnershipBlocker, GoalRefinementGate.Evaluate(goal, null, new([item])).Detail);
    }

    [Fact]
    public async Task Grant_and_mapping_answer_records_one_combined_version()
    {
        var scenario = await CreateScenarioAsync();
        var path = Path.Combine(scenario.Workspace.ResolveExecutionDirectory(scenario.Goal.Id), GrantedFile);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "// focused test");
        Submit(scenario, ["--map-criterion", "2", "--map-owner", "acceptance",
            "--grant-file", GrantedFile, "--grant-purpose", GrantPurpose]);
        var intent = Assert.Single(await scenario.Intents.ListForGoalAsync(scenario.Goal.Id.Value));

        var coordinator = OperatorIntentCoordinator.CreateDefault(scenario.Workspace);
        Assert.True(coordinator.ExecutePending(scenario.Kernel, scenario.Goal).MutatedGoalState);

        var brief = scenario.Goal.AuthoritativeBrief;
        Assert.Equal(2, brief.Version);
        Assert.Equal(Brief.Replace(ConflictingLine, AcceptanceLine, StringComparison.Ordinal) +
            $"\r\n- `{GrantedFile}` — {GrantPurpose}", brief.Text);
        Assert.Contains(intent.Id, brief.Reason);
        Assert.Contains(scenario.Item.Id, brief.Reason);
        Assert.Contains("criterion 2", brief.Reason);
        Assert.Contains(GrantPurpose, brief.Reason);
        Assert.Single(scenario.Goal.Timeline, entry => entry.Kind == ProgressKind.GoalBriefRevised);
    }

    [Fact]
    public async Task Answer_without_grant_or_mapping_keeps_brief_version()
    {
        var scenario = await CreateScenarioAsync();
        Submit(scenario, []);

        var coordinator = OperatorIntentCoordinator.CreateDefault(scenario.Workspace);
        Assert.True(coordinator.ExecutePending(scenario.Kernel, scenario.Goal).MutatedGoalState);

        var item = await ReadClarificationAsync(scenario);
        Assert.Equal(Answer, item.AuthoritativeAnswer?.Text);
        Assert.Equal(1, scenario.Goal.AuthoritativeBrief.Version);
        Assert.DoesNotContain(scenario.Goal.Timeline, entry => entry.Kind == ProgressKind.GoalBriefRevised);
        Assert.Contains(OwnershipBlocker, GoalRefinementGate.Evaluate(scenario.Goal, null, new([item])).Detail);
    }

    [Fact]
    public async Task Matching_owner_line_still_records_a_brief_version()
    {
        var text = Brief.Replace(ConflictingLine, AcceptanceLine, StringComparison.Ordinal);
        var scenario = await CreateScenarioAsync(text: text);
        Submit(scenario, ["--map-criterion", "2", "--map-owner", "acceptance"]);

        var coordinator = OperatorIntentCoordinator.CreateDefault(scenario.Workspace);
        Assert.True(coordinator.ExecutePending(scenario.Kernel, scenario.Goal).MutatedGoalState);

        var brief = scenario.Goal.AuthoritativeBrief;
        Assert.Equal(2, brief.Version);
        Assert.Equal(text, brief.Text);
        Assert.Single(scenario.Goal.Timeline, entry => entry.Kind == ProgressKind.GoalBriefRevised);
    }

    private async Task<Scenario> CreateScenarioAsync(bool ownership = true, string text = Brief)
    {
        var workspace = CreateRefinedWorkspace(CreateTempDirectory());
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal(text);
        var topic = ownership ? "ownership-v1-0123456789abcdef" : "api-version";
        var key = $"spec-clarification:{goal.Id.Value}:{topic}";
        kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec("Resolve ownership.", AcceptanceCriteriaParser.ParseDeclared(text),
            VerificationClass.TestVerifiable, [],
            [new RefinedSpecOpenQuestion(key, "Which owner gathers criterion evidence?",
                ownership ? "ownership-lifecycle" : "external-contract", "Open", TopicKey: topic)]));

        var collaboration = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var item = await collaboration.RaiseAsync(CollaborationItemType.Clarification, goal.Id.Value,
            "Ownership", "Choose the evidence owner.", key);
        var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        return new Scenario(kernel, goal, item, workspace, collaboration, intents);
    }

    private void Submit(Scenario scenario, IReadOnlyList<string> flags) =>
        ExecuteCliAndCapture(["attention", "answer", scenario.Goal.Id.Value[..8], scenario.Item.Id[..8], Answer, .. flags],
            scenario.Kernel, scenario.Workspace);

    private static async Task<CollaborationItem> ReadClarificationAsync(Scenario scenario) =>
        Assert.Single(await scenario.Collaboration.ListAsync(scenario.Goal.Id.Value), item => item.Id == scenario.Item.Id);

    private sealed record Scenario(AgentOrchestratorKernel Kernel, Goal Goal, CollaborationItem Item,
        OrchestratorWorkspace Workspace, CollaborationItemStore Collaboration, SqliteOperatorIntentStore Intents);
}
