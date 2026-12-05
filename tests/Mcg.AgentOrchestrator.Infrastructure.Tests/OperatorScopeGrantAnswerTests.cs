using System.Diagnostics;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class OperatorScopeGrantAnswerTests : CliCommandTestBase
{
    private const string Brief = "# Goal\r\nUse the selected scope.\r\n\r\n## Scope\r\n" +
        "- `src/Existing.cs`\r\n\r\n## Verification\r\nRun the focused checks.";
    private const string Answer = "Use the selected scope.";
    private const string Purpose = "Cover the focused behavior";
    private const string PathInScope = "tests/ScopedAnswer.cs";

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
    [InlineData(false, "human-input")]
    [InlineData(true, "Planner amendment")]
    public async Task Unsupported_answer_category_is_refused_before_enqueue(bool amendment, string category)
    {
        var planner = amendment ? new TaskSpec(TaskId.New(), "Plan", AgentRole.Planner) : null;
        var scenario = await CreateScenario(planner);
        var request = amendment
            ? scenario.Kernel.RequestHumanInputDeduplicated(scenario.Goal.Id, planner!.Id, "Amend a criterion",
                kind: HumanWaitKind.PlannerBriefAmendment, amendmentCriterionIndex: 1).Request
            : scenario.Kernel.RequestHumanInput(scenario.Goal.Id, null, "Answer an ordinary request");
        var error = Assert.Throws<ArgumentException>(() => ExecuteCliAndCapture(
            ["attention", "answer", request.Id.Value, Answer, "--grant-file", PathInScope,
                "--grant-purpose", Purpose, "--grant-new"], scenario.Kernel, scenario.Workspace));
        Assert.Contains("grant-category-unsupported: " + category, error.Message);
        Assert.Empty(await scenario.Intents.ListForGoalAsync(scenario.Goal.Id.Value));
        Assert.Equal(1, scenario.Goal.AuthoritativeBrief.Version);
        Assert.False(request.IsCompleted);
    }

    private async Task<Scenario> CreateScenario(TaskSpec? planner = null, string? root = null)
    {
        root ??= CreateTempDirectory();
        var workspace = CreateRefinedWorkspace(root);
        Directory.CreateDirectory(Path.Combine(root, "tests"));
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal(Brief, planner is null ? null : [planner]);
        if (planner is not null) kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        var collaboration = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var item = await collaboration.RaiseAsync(CollaborationItemType.Clarification, goal.Id.Value,
            "Scope", "Which scope?", $"spec-clarification:{goal.Id.Value}:scope:scope-grant");
        var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        return new Scenario(kernel, goal, item, workspace, collaboration, intents);
    }

    private void Submit(Scenario scenario, IReadOnlyList<string> flags) =>
        ExecuteCliAndCapture(["attention", "answer", scenario.Goal.Id.Value[..8], scenario.Item.Id[..8], Answer, .. flags],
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
