using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Each test owns its SQLite stores, repository and console capture.
public sealed class GoalEpicCreationRequirementTests : CliCommandTestBase
{
    [Theory]
    [InlineData("goal")]
    [InlineData("simple-goal")]
    [InlineData("goal --simple")]
    [InlineData("goal --run")]
    [InlineData("goal --from-backlog")]
    [InlineData("lifecycle-goal")]
    [InlineData("lifecycle-simple-goal")]
    [InlineData("backlog-intake full")]
    [InlineData("backlog-intake simple")]
    [InlineData("backlog-intake batch")]
    [InlineData("intent-template full")]
    [InlineData("intent-template simple")]
    [InlineData("goal-plan full")]
    [InlineData("goal-plan simple")]
    [InlineData("plan")]
    [InlineData("plan slice-batch")]
    public async Task CreationWithoutEpic_RefusesBeforeWrites(string surface)
    {
        var root = CreateTempDirectory();
        var workspace = CreateRefinedWorkspace(root);
        var backlog = new BacklogStore(workspace.BacklogStorePath);
        var fromPlan = surface is "goal-plan full" or "goal-plan simple";
        if (fromPlan)
        {
            Directory.CreateDirectory(Path.Combine(root, "docs"));
            await File.WriteAllTextAsync(Path.Combine(root, "docs", "settings.md"), "# Settings");
        }
        var item = await backlog.AddAsync("Update docs/settings.md to explain workspace settings",
            body: fromPlan ? "Edit docs/settings.md and verify the documented defaults." : "");
        if (fromPlan)
        {
            var plan = GoalDependencyPlanner.Build(BacklogIntakePlanner.Build(workspace.BacklogStorePath, item.Id));
            Assert.True(plan.CompiledGraph.IsRunnable, "The fixture must reach epic selection.");
        }
        if (surface == "backlog-intake batch")
        {
            var first = await backlog.AddAsync("Add parser tests");
            var epic = SeedCreationEpic(workspace);
            await new PortfolioStore(workspace.PortfolioStorePath).AssignBacklogItemToEpicAsync(first.Id, epic);
        }

        string[] args = surface switch
        {
            "goal" => ["goal", item.Title],
            "simple-goal" => ["simple-goal", item.Title],
            "goal --simple" => ["goal", item.Title, "--simple"],
            "goal --run" => ["goal", item.Title, "--run", "--confirm-batch-start"],
            "goal --from-backlog" => ["goal", item.Id, "--from-backlog", "--create-goal", "--backlog-coverage", "full"],
            "lifecycle-goal" or "lifecycle-simple-goal" =>
                [surface, item.Title, "--confirm-batch-start", "--confirm-large-paid-subscription-start"],
            "backlog-intake full" => ["backlog-intake", item.Id, "--create-goal", "--backlog-coverage", "full"],
            "backlog-intake simple" => ["backlog-intake", item.Id, "--create-simple-goal", "--backlog-coverage", "full"],
            "backlog-intake batch" => ["backlog-intake", "Add parser tests", item.Id, "--create-simple-goal", "--backlog-coverage", "full"],
            "intent-template full" => ["intent-template", "feature", item.Title, "--create-goal"],
            "intent-template simple" => ["intent-template", "test-hardening", item.Title, "--create-simple-goal"],
            "goal-plan full" => ["goal-plan", item.Id, "--create-goals", "--backlog-coverage", "full"],
            "goal-plan simple" => ["goal-plan", item.Id, "--create-simple-goals", "--backlog-coverage", "full"],
            "plan" => ["plan", item.Title, "--confirm-plan"],
            "plan slice-batch" => ["plan", item.Title, "--confirm-plan", "--slice-batch"],
            _ => throw new ArgumentOutOfRangeException(nameof(surface))
        };
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        var files = DurableFiles(root);

        AssertRefused(() => Execute(workspace, repository, args));

        Assert.Empty(await repository.ListGoalMetadataAsync());
        var records = new BacklogIntakeRecordStore(workspace.SqliteStatePath);
        Assert.Null(records.Get(item.Id));
        if (surface == "backlog-intake batch")
            Assert.Null(records.Get((await backlog.ListAsync()).Single(row => row.Id != item.Id).Id));
        Assert.Equal(files, DurableFiles(root));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KeyedIntakeWithoutEpic_LeavesNoReservation(bool fromBacklog)
    {
        var workspace = CreateRefinedWorkspace(CreateTempDirectory());
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        var item = await new BacklogStore(workspace.BacklogStorePath).AddAsync("Update keyed documentation");
        const string key = "missing-epic-key";
        string[] args = fromBacklog
            ? ["backlog-intake", item.Id, "--create-simple-goal", "--backlog-coverage", "full", "--request-key", key]
            : ["goal", $"(backlog {item.Id}) Update keyed documentation", "--request-key", key];

        AssertRefused(() => Execute(workspace, repository, args));

        Assert.Null(new GoalIntakeRequestStore(workspace.SqliteStatePath).Get(key));
        Assert.Null(new BacklogIntakeRecordStore(workspace.SqliteStatePath).Get(item.Id));
        Assert.Empty(await repository.ListGoalMetadataAsync());
        Assert.False(File.Exists(workspace.PortfolioStorePath));
    }

    [Fact]
    public async Task BoardFillWithoutEpic_ReportsFailureAndLeavesNoReservation()
    {
        var root = CreateTempDirectory();
        var workspace = CreateRefinedWorkspace(root);
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        var item = await new BacklogStore(workspace.BacklogStorePath).AddAsync("File this board slice");
        var path = Path.Combine(root, "draft.md");
        await File.WriteAllTextAsync(path, BoardFillAssessmentTestFixture.Brief);
        var request = new BoardFillIntakeRequest("missing-board-epic", path, item.Id);

        var result = new BoardFillCliGoalIntake(workspace).File(request, CancellationToken.None);

        Assert.Equal("failed", result.Kind);
        Assert.Contains("GOAL_EPIC_REQUIRED", result.Stderr);
        Assert.Null(new GoalIntakeRequestStore(workspace.SqliteStatePath).Get(request.RequestKey));
        Assert.Empty(await repository.ListGoalMetadataAsync());
        Assert.False(File.Exists(workspace.PortfolioStorePath));
    }

    [Fact]
    public async Task KeyedGoal_InheritsBacklogEpicFromOpeningReference()
    {
        var workspace = CreateRefinedWorkspace(CreateTempDirectory());
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        var item = await new BacklogStore(workspace.BacklogStorePath).AddAsync("Implement keyed settings");
        var portfolio = new PortfolioStore(workspace.PortfolioStorePath);
        var epic = await portfolio.AddEpicAsync("Source board");
        await portfolio.AssignBacklogItemToEpicAsync(item.Id, epic.Id);

        Execute(workspace, repository, ["goal", $"(backlog {item.Id[..8]}) Implement keyed settings",
            "--backlog-coverage", "slice", "--request-key", "opening-reference"]);
        var newBacklogEpic = await portfolio.AddEpicAsync("Updated backlog board");
        await portfolio.AssignBacklogItemToEpicAsync(item.Id, newBacklogEpic.Id);
        Assert.Contains("result=applied", KeyedGoalCreationIntentTests.ApplyWorkspace(workspace));

        var goal = Assert.Single((await repository.LoadAsync()).Goals);
        Assert.Equal(item.Id, goal.SourceBacklogItemId);
        Assert.Equal(epic.Id, (await portfolio.GetGoalMembershipAsync(goal.Id.Value))?.EpicId);
    }

    [Theory]
    [InlineData("replace", "none")]
    [InlineData("replace", "parent")]
    [InlineData("replace", "explicit")]
    [InlineData("replace", "backlog")]
    [InlineData("correction", "none")]
    [InlineData("correction", "parent")]
    [InlineData("continuation", "none")]
    [InlineData("continuation", "parent")]
    public async Task Successor_RequiresEpicAndResolvesPrecedence(string path, string source)
    {
        var root = CreateAcceptanceRepository();
        var workspace = CreateRefinedWorkspace(root);
        await File.WriteAllTextAsync(Path.Combine(root, ".gitignore"), ".agents/\n.orchestrator/\n");
        RunGit(root, "add", ".gitignore");
        RunGit(root, "commit", "-m", "Ignore fixture state");
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        var backlog = new BacklogStore(workspace.BacklogStorePath);
        var item = await backlog.AddAsync("Update successor settings");
        var kernel = new AgentOrchestratorKernel();
        var agents = AgentCatalog.Default().Agents;
        var plan = GoalObjectivePlanner.Build(item.Title, pipelineOverride: GoalIntakePipeline.DeveloperReviewer);
        var predecessor = GoalLifecycleCommands.CreateAndActivateGoal(kernel, agents, plan);
        kernel.SetGoalSourceBacklogItemLink(predecessor.Id, item.Id, SourceBacklogCoverage.Slice);
        if (path == "continuation")
        {
            foreach (var task in predecessor.Tasks)
                kernel.ReportTaskProgress(predecessor.Id, task.Id, WorkTaskStatus.Completed, "Fixture task complete.");
            kernel.CompleteGoalFromMergeEvidence(predecessor.Id, RunGitOutput(root, "rev-parse", "HEAD").Trim(), "Fixture landed.");
            GoalOperationJournal.Completed(root, predecessor, "conductor:land", "Fixture landed.");
        }
        else
        {
            kernel.CancelGoal(predecessor.Id, "Fixture cancelled.");
        }
        await repository.SaveAsync(kernel);
        var claims = new SourceBacklogClaimStore(workspace.SqliteStatePath);
        var before = claims.ResolveClaim(kernel, item.Id);
        var requests = new BacklogIntakeRecordStore(workspace.SqliteStatePath);
        var requestId = Guid.NewGuid();
        var brief = Path.Combine(workspace.OrchestratorDirectory, "successor-brief.md");
        var reason = Path.Combine(workspace.OrchestratorDirectory, "successor-reason.md");
        await File.WriteAllTextAsync(brief, "Correct the cancelled zero-work intake pipeline.");
        await File.WriteAllTextAsync(reason, "Use the requested successor pipeline.");
        string[] args = path == "replace"
            ? ["goal-replace", predecessor.Id.Value, "--brief-file", brief, "--reason-file", reason,
                "--request-id", requestId.ToString(), "--disposition", "zero-work-correction", "--confirm-goal-replace", "--pipeline", "scout"]
            : ["backlog-intake", item.Id, "--create-goal", "--force-reclaim", "--pipeline", "scout", "--backlog-coverage", "slice"];

        if (source == "none")
        {
            var files = DurableFiles(root);
            AssertRefused(() => Execute(workspace, repository, args));
            Assert.Equal(files, DurableFiles(root));

            var after = await repository.LoadAsync();
            Assert.Equal(predecessor.Id, Assert.Single(after.Goals).Id);
            Assert.Equal(before, claims.ResolveClaim(after, item.Id));
            Assert.Null(claims.FindAudit(requestId));
            Assert.Empty(claims.ListLineage(item.Id));
            Assert.Empty(claims.ListContinuationLineage(item.Id));
            Assert.Null(requests.Get(item.Id));
            Assert.Null(requests.GetContinuation(item.Id));
            Assert.False(File.Exists(workspace.PortfolioStorePath));
            return;
        }

        var portfolio = new PortfolioStore(workspace.PortfolioStorePath);
        var parentEpic = await portfolio.AddEpicAsync("Recorded parent board");
        var backlogEpic = await portfolio.AddEpicAsync("Current backlog board");
        if (source != "backlog")
            await portfolio.AssignGoalToEpicAsync(predecessor.Id.Value, parentEpic.Id);
        await portfolio.AssignBacklogItemToEpicAsync(item.Id, backlogEpic.Id);
        var expectedEpicId = source == "backlog" ? backlogEpic.Id : parentEpic.Id;
        if (source == "explicit")
        {
            var explicitEpic = await portfolio.AddEpicAsync("Explicit successor board");
            args = [..args, "--epic", explicitEpic.Title];
            expectedEpicId = explicitEpic.Id;
        }

        Execute(workspace, repository, args);

        var successor = Assert.Single((await repository.LoadAsync()).Goals, goal => goal.Id != predecessor.Id);
        Assert.Equal(expectedEpicId, (await portfolio.GetGoalMembershipAsync(successor.Id.Value))?.EpicId);
        Assert.Equal(source == "backlog" ? null : parentEpic.Id,
            (await portfolio.GetGoalMembershipAsync(predecessor.Id.Value))?.EpicId);
        Assert.Equal(backlogEpic.Id, (await portfolio.GetBacklogMembershipAsync(item.Id))?.EpicId);
    }

    private string[] DurableFiles(string root) =>
        SnapshotFiles(root).Where(path => !path.EndsWith("-wal", StringComparison.Ordinal) &&
            !path.EndsWith("-shm", StringComparison.Ordinal)).ToArray();

    private static void AssertRefused(Action action)
    {
        var refusal = Assert.Throws<GoalEpicRequiredException>(action);
        Assert.StartsWith("GOAL_EPIC_REQUIRED ", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("--epic", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("epic-assign", refusal.Message, StringComparison.Ordinal);
    }

    private static void Execute(OrchestratorWorkspace workspace, ITransactionalOrchestratorStateRepository repository, string[] args)
    {
        IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
        var profiles = WorkerProfileCatalog.Default();
        Goal? current = null;
        CaptureConsole(() => CliPersistentStateRunner.ExecuteCommand(args, repository, workspace, ref agents,
            new InMemoryModelProviderRegistry([]), ref profiles, ref current));
    }
}
