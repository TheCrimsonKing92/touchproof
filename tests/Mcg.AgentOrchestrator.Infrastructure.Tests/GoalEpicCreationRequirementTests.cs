using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Each test owns its SQLite stores, repository and console capture.
public sealed class GoalEpicCreationRequirementTests : CliCommandTestBase
{
    [Theory]
    [InlineData("simple-goal", null)]
    [InlineData("lifecycle-goal", null)]
    [InlineData("lifecycle-simple-goal", null)]
    [InlineData("lifecycle-goal", "absent-epic")]
    [InlineData("lifecycle-simple-goal", "absent-epic")]
    [InlineData("intent-template full", null)]
    [InlineData("intent-template simple", null)]
    [InlineData("goal-plan full", null)]
    [InlineData("goal-plan simple", null)]
    [InlineData("plan", null)]
    [InlineData("plan slice-batch", null)]
    [InlineData("backlog-intake full", null)]
    [InlineData("backlog-intake simple", null)]
    [InlineData("backlog-intake batch", null)]
    [InlineData("backlog-intake keyed", null)]
    [InlineData("goal --from-backlog", null)]
    [InlineData("goal-replace", null)]
    public async Task StartupWithoutEpic_LeavesStateDatabaseAbsent(string command, string? requestedEpic)
    {
        var root = CreateTempDirectory();
        var statePath = Path.Combine(root, ".orchestrator", "state.db");
        Assert.False(File.Exists(statePath));

        const string objective = "Update docs/settings.md";
        string[] args;
        if (command is "simple-goal" or "lifecycle-goal" or "lifecycle-simple-goal")
        {
            args = command == "simple-goal"
                ? [command, objective]
                : [command, objective, "--confirm-batch-start", "--confirm-large-paid-subscription-start"];
        }
        else if (command == "goal-replace")
        {
            args = [command, "absent-goal", "--confirm-goal-replace"];
        }
        else
        {
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            args = await PrepareCreationCommand(workspace, command);
        }
        if (requestedEpic is not null)
            args = [.. args, "--epic", requestedEpic];
        Assert.False(File.Exists(statePath));

        var result = RunAppCommand(root, args);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("GOAL_EPIC_REQUIRED", result.Stderr, StringComparison.Ordinal);
        if (requestedEpic is not null)
            Assert.Contains($"The epic '{requestedEpic}' was not found.", result.Stderr, StringComparison.Ordinal);
        Assert.False(File.Exists(statePath));
    }

    [Theory]
    [InlineData("plan")]
    [InlineData("plan slice-batch")]
    [InlineData("goal-plan full")]
    [InlineData("goal-plan simple")]
    [InlineData("intent-template full")]
    [InlineData("intent-template simple")]
    [InlineData("goal-replace")]
    public async Task StartupWithoutEpic_PreservesPendingStateMigration(string command)
    {
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        CreateMigratedStateRepository(workspace.SqliteStatePath);
        var args = await PrepareCreationCommand(workspace, command);
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = workspace.SqliteStatePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString()))
        {
            await connection.OpenAsync();
            await using var removeLatest = connection.CreateCommand();
            removeLatest.CommandText = """
                DELETE FROM schema_migrations
                WHERE migration_number = (SELECT MAX(migration_number) FROM schema_migrations);
                """;
            Assert.Equal(1, await removeLatest.ExecuteNonQueryAsync());
        }
        var before = StateDbMigrations.Plan(workspace.SqliteStatePath);
        Assert.True(before.RequiresMigration);

        var result = RunAppCommand(root, args);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("GOAL_EPIC_REQUIRED", result.Stderr, StringComparison.Ordinal);
        Assert.Equal(before, StateDbMigrations.Plan(workspace.SqliteStatePath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LifecycleStartup_RequiresEpicUnlessJournalPointsToStoredGoal(bool persistGoal)
    {
        const string command = "lifecycle-simple-goal";
        const string objective = "Update docs/settings.md";
        var workspace = CreateRefinedWorkspace(CreateTempDirectory());
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal(objective);
        GoalOperationJournal.RecordLifecycleGoal(workspace.ExecutionDirectory, goal, command, objective);
        if (persistGoal)
            await repository.SaveAsync(kernel);
        string[] args = [command, objective, "--confirm-batch-start", "--confirm-large-paid-subscription-start"];

        if (persistGoal)
            EpicAtCreation.ValidateCreationBeforeStartup(args, workspace);
        else
            AssertRefused(() => EpicAtCreation.ValidateCreationBeforeStartup(args, workspace));

        Assert.False(File.Exists(workspace.PortfolioStorePath));
    }

    [Fact]
    public async Task CreationWithoutEpic_PreservesPendingLifecycleOutbox()
    {
        var workspace = CreateRefinedWorkspace(CreateTempDirectory());
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        // A malformed lifecycle payload would be quarantined if startup drained the outbox.
        var message = new OrchestratorStateOutboxMessage("pending-lifecycle", GoalLifecycleEventOutbox.Kind, "{", DateTimeOffset.UtcNow);
        await repository.EnsureOutboxMessageAsync(message);
        var original = await repository.GetOutboxStateAsync(message.Id);
        Assert.NotNull(original);
        Assert.Equal(OrchestratorStateOutboxStatus.Pending, original.Status);

        AssertRefused(() => Execute(workspace, repository, ["simple-goal", "Update docs/settings.md"]));

        Assert.Equal(original, await repository.GetOutboxStateAsync(message.Id));
        Assert.Empty((await repository.LoadAsync()).Goals);
    }

    [Theory]
    [InlineData("simple-goal")]
    [InlineData("lifecycle-goal")]
    [InlineData("lifecycle-simple-goal")]
    [InlineData("backlog-intake full")]
    [InlineData("backlog-intake simple")]
    [InlineData("backlog-intake batch")]
    [InlineData("goal --from-backlog")]
    [InlineData("intent-template full")]
    [InlineData("intent-template simple")]
    [InlineData("goal-plan full")]
    [InlineData("goal-plan simple")]
    [InlineData("plan")]
    [InlineData("plan slice-batch")]
    public async Task MembershipInsertFailure_RollsBackGoalCreation(string command)
    {
        var workspace = CreateRefinedWorkspace(CreateTempDirectory());
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        var epicId = SeedCreationEpic(workspace);
        var lifecycle = command is "lifecycle-goal" or "lifecycle-simple-goal";
        var multiGoalPlan = command is "plan" or "plan slice-batch";
        // Fail the second insert in an all-or-nothing plan, after the first succeeded.
        await RejectMembershipInsert(workspace, afterFirst: multiGoalPlan);
        const string objective = "Update docs/settings.md";
        string[] args = command == "simple-goal" || lifecycle
            ? [command, objective]
            : await PrepareCreationCommand(workspace, command);
        if (lifecycle)
            args = [.. args, "--confirm-batch-start", "--confirm-large-paid-subscription-start", "--confirm-readiness-risk"];
        args = [.. args, "--epic", epicId];

        using var samples = multiGoalPlan ? UseTwoPlanNodes() : null;
        var error = Assert.Throws<InvalidOperationException>(() => Execute(workspace, repository, args));

        Assert.Contains("EPIC_ASSIGN_FAILED", error.Message, StringComparison.Ordinal);
        Assert.Contains("membership insert rejected", error.Message, StringComparison.Ordinal);
        Assert.Empty((await repository.LoadAsync()).Goals);
        Assert.Empty(await PortfolioStore.OpenReadOnly(workspace.PortfolioStorePath).ListEpicMembersAsync(epicId));
        if (lifecycle || command == "simple-goal")
        {
            Assert.Null(GoalOperationJournal.TryFindLifecycleGoal(workspace.ExecutionDirectory, command, objective));
            Assert.False(Directory.Exists(workspace.GoalLifecycleEventsDirectory));
        }
        if (CliPersistentStateRunner.IsBacklogIntakeCommand(args))
        {
            var records = new BacklogIntakeRecordStore(workspace.SqliteStatePath);
            foreach (var item in await BacklogStore.OpenReadOnly(workspace.BacklogStorePath).ListAsync())
                Assert.Null(records.Get(item.Id)?.GoalId);
        }
    }

    [Fact]
    public async Task ConfirmedPlan_RecordsMembershipForEveryNode()
    {
        var workspace = CreateRefinedWorkspace(CreateTempDirectory());
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        var epicId = SeedCreationEpic(workspace);
        using var samples = UseTwoPlanNodes();

        Execute(workspace, repository, ["plan", "Update workspace documentation", "--confirm-plan", "--epic", epicId]);

        var goals = (await repository.LoadAsync()).Goals;
        Assert.Equal(2, goals.Count);
        var portfolio = PortfolioStore.OpenReadOnly(workspace.PortfolioStorePath);
        foreach (var goal in goals)
            Assert.Equal(epicId, (await portfolio.GetGoalMembershipAsync(goal.Id.Value))?.EpicId);
    }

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
    [InlineData("replace", "insert-failure")]
    [InlineData("correction", "none")]
    [InlineData("correction", "parent")]
    [InlineData("correction", "insert-failure")]
    [InlineData("continuation", "none")]
    [InlineData("continuation", "parent")]
    [InlineData("continuation", "insert-failure")]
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

        if (source == "insert-failure")
        {
            await RejectMembershipInsert(workspace);
            var error = Assert.Throws<InvalidOperationException>(() => Execute(workspace, repository, args));
            Assert.Contains("EPIC_ASSIGN_FAILED", error.Message, StringComparison.Ordinal);
            Assert.Contains("membership insert rejected", error.Message, StringComparison.Ordinal);
            var after = await repository.LoadAsync();
            Assert.Equal(predecessor.Id, Assert.Single(after.Goals).Id);
            Assert.Equal(before, claims.ResolveClaim(after, item.Id));
            Assert.Empty(claims.ListLineage(item.Id));
            Assert.Empty(claims.ListContinuationLineage(item.Id));
            Assert.Null(requests.GetContinuation(item.Id));
            Assert.Equal(parentEpic.Id, (await portfolio.GetGoalMembershipAsync(predecessor.Id.Value))?.EpicId);
            return;
        }

        Execute(workspace, repository, args);

        var successor = Assert.Single((await repository.LoadAsync()).Goals, goal => goal.Id != predecessor.Id);
        Assert.Equal(expectedEpicId, (await portfolio.GetGoalMembershipAsync(successor.Id.Value))?.EpicId);
        Assert.Equal(source == "backlog" ? null : parentEpic.Id,
            (await portfolio.GetGoalMembershipAsync(predecessor.Id.Value))?.EpicId);
        Assert.Equal(backlogEpic.Id, (await portfolio.GetBacklogMembershipAsync(item.Id))?.EpicId);
    }

    private static async Task<string[]> PrepareCreationCommand(OrchestratorWorkspace workspace, string command)
    {
        const string direction = "Update docs/settings.md to explain workspace settings";
        if (command is "plan" or "plan slice-batch")
            return command == "plan" ? ["plan", direction, "--confirm-plan"] :
                ["plan", direction, "--confirm-plan", "--slice-batch"];
        if (command == "intent-template full")
            return ["intent-template", "feature", direction, "--create-goal"];
        if (command == "intent-template simple")
            return ["intent-template", "test-hardening", direction, "--create-simple-goal"];
        if (command == "goal-replace")
        {
            var repository = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
            var predecessorBacklog = new BacklogStore(workspace.BacklogStorePath);
            var predecessorItem = await predecessorBacklog.AddAsync(direction);
            var kernel = new AgentOrchestratorKernel();
            var plan = GoalObjectivePlanner.Build(direction, pipelineOverride: GoalIntakePipeline.DeveloperReviewer);
            var predecessor = GoalLifecycleCommands.CreateAndActivateGoal(kernel, AgentCatalog.Default().Agents, plan);
            kernel.SetGoalSourceBacklogItemLink(predecessor.Id, predecessorItem.Id, SourceBacklogCoverage.Slice);
            kernel.CancelGoal(predecessor.Id, "Fixture cancelled before work.");
            await repository.SaveAsync(kernel);
            Assert.Equal(predecessor.Id.Value,
                new SourceBacklogClaimStore(workspace.SqliteStatePath).ResolveClaim(kernel, predecessorItem.Id)?.OwnerGoalId);

            var brief = Path.Combine(workspace.OrchestratorDirectory, "replacement-brief.md");
            var reason = Path.Combine(workspace.OrchestratorDirectory, "replacement-reason.md");
            await File.WriteAllTextAsync(brief, "Correct the cancelled intake pipeline.");
            await File.WriteAllTextAsync(reason, "Use the requested successor pipeline.");
            return ["goal-replace", predecessor.Id.Value[..8], "--brief-file", brief, "--reason-file", reason,
                "--request-id", Guid.NewGuid().ToString(), "--disposition", "zero-work-correction",
                "--confirm-goal-replace", "--pipeline", "scout"];
        }

        Directory.CreateDirectory(Path.Combine(workspace.ExecutionDirectory, "docs"));
        await File.WriteAllTextAsync(Path.Combine(workspace.ExecutionDirectory, "docs", "settings.md"), "# Settings");
        var backlog = new BacklogStore(workspace.BacklogStorePath);
        var item = await backlog.AddAsync(direction, body: "Edit docs/settings.md and verify the documented defaults.");
        if (command.StartsWith("goal-plan", StringComparison.Ordinal))
        {
            var plan = GoalDependencyPlanner.Build(BacklogIntakePlanner.Build(workspace.BacklogStorePath, item.Id));
            Assert.True(plan.CompiledGraph.IsRunnable, "The fixture must reach epic selection and goal creation.");
        }
        if (command == "backlog-intake batch")
        {
            var other = await backlog.AddAsync("Add parser tests");
            return ["backlog-intake", other.Id, item.Id, "--create-simple-goal", "--backlog-coverage", "full"];
        }
        return command switch
        {
            "backlog-intake full" => ["backlog-intake", item.Id, "--create-goal", "--backlog-coverage", "full"],
            "backlog-intake simple" => ["backlog-intake", item.Id, "--create-simple-goal", "--backlog-coverage", "full"],
            "backlog-intake keyed" => ["backlog-intake", item.Id, "--create-simple-goal", "--backlog-coverage", "full", "--request-key", "startup-missing-epic"],
            "goal --from-backlog" => ["goal", item.Id, "--from-backlog", "--create-goal", "--backlog-coverage", "full"],
            "goal-plan full" => ["goal-plan", item.Id, "--create-goals", "--backlog-coverage", "full"],
            "goal-plan simple" => ["goal-plan", item.Id, "--create-simple-goals", "--backlog-coverage", "full"],
            _ => throw new ArgumentOutOfRangeException(nameof(command))
        };
    }

    private static async Task RejectMembershipInsert(OrchestratorWorkspace workspace, bool afterFirst = false)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = workspace.PortfolioStorePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        await connection.OpenAsync();
        await using var trigger = connection.CreateCommand();
        var condition = afterFirst ? "WHEN EXISTS (SELECT 1 FROM goal_epic_memberships)" : "";
        trigger.CommandText = $"""
            CREATE TRIGGER reject_goal_membership BEFORE INSERT ON goal_epic_memberships
            {condition}
            BEGIN
                SELECT RAISE(ABORT, 'membership insert rejected');
            END;
            """;
        await trigger.ExecuteNonQueryAsync();
    }

    private static IDisposable UseTwoPlanNodes()
    {
        const string output = """
            ```json
            [{"id":"settings","objective":"Update settings.\n\nTarget files/scopes:\nScope confidence: precise\nIncludes:\n- docs/settings.md","dependsOn":[]},{"id":"usage","objective":"Update usage.\n\nTarget files/scopes:\nScope confidence: precise\nIncludes:\n- docs/usage.md","dependsOn":[]}]
            ```
            """;
        return PlanDecompositionSampleRound.PushProcessRunner((_, _) =>
            Task.FromResult(new WorkerProcessRunResult(0, output, "")));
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
