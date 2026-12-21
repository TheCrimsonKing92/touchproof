using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

// Parallel-safe: per-test workspaces/databases, AsyncLocal console capture and no shared environment writes.
public sealed class CliCommandTestsEpicPlanVerbs : CliCommandTestBase
{
    private protected override bool UsesGit => false;

    private readonly string root = CreateTempDirectory();

    [Fact]
    public async Task Refusals_WriteNoBytesOrRows_RemoveKeepsMembershipAndBacklog()
    {
        var workspace = CreateRefinedWorkspace(root);
        var portfolio = new PortfolioStore(workspace.PortfolioStorePath);
        var epic = await portfolio.AddEpicAsync("Plan");
        var otherEpic = await portfolio.AddEpicAsync("Other");
        var backlog = new BacklogStore(workspace.BacklogStorePath);
        var item = await backlog.AddAsync("Own slice");
        var other = await backlog.AddAsync("Other slice");
        await portfolio.AssignBacklogItemToEpicAsync(other.Id, otherEpic.Id);
        Execute(workspace, "epic-plan-add", epic.Id, "--backlog", item.Id);
        Assert.Equal(epic.Id, (await portfolio.GetBacklogMembershipAsync(item.Id))!.EpicId);

        string[][] refusals =
        [
            ["epic-plan-add", epic.Id, "--backlog", other.Id],
            ["epic-plan-add", epic.Id, "--backlog", item.Id],
            ["epic-plan-done", epic.Id, "1"],
            ["epic-plan-add", epic.Id, "--backlog", item.Id, "--at", "3"],
            ["epic-plan-add", epic.Id, "--backlog", item.Id, "--step-file", TextFile("step")],
            ["epic-plan-add", epic.Id],
            ["epic-plan-add", epic.Id, "--backlog", "unknown"],
            ["epic-plan-add", epic.Id, "--step-file", TextFile(" ")],
            ["epic-plan-move", epic.Id, "1", "2"],
            ["epic-plan-remove", epic.Id, "2"],
            ["epic-plan-add", epic.Id, "--backlog", item.Id, "--at", "0"],
            ["epic-plan-add", epic.Id, "--backlog", item.Id, "--backlog", item.Id],
            ["epic-plan-add", epic.Id, "--backlog"],
            ["epic-plan-add", epic.Id, "--backlog", item.Id, "--unknown", "value"],
            ["epic-decide", epic.Id, "--text-file", TextFile("")],
            ["epic-bar", epic.Id, "--text-file", Path.Combine(root, "missing.txt")]
        ];
        foreach (var command in refusals)
        {
            var bytes = File.ReadAllBytes(workspace.PortfolioStorePath);
            var rows = Dump(workspace.PortfolioStorePath);
            var error = Assert.ThrowsAny<Exception>(() => Execute(workspace, command));
            Assert.True(error is ArgumentException or InvalidOperationException or IOException, error.ToString());
            Assert.Equal(bytes, File.ReadAllBytes(workspace.PortfolioStorePath));
            Assert.Equal(rows, Dump(workspace.PortfolioStorePath));
            if (command[0] == "epic-plan-done")
            {
                Assert.IsType<InvalidOperationException>(error);
                Assert.Equal("slice status follows its backlog item and goal", error.Message);
            }
            if (command.SequenceEqual(new[] { "epic-plan-add", epic.Id, "--backlog", other.Id }))
            {
                Assert.IsType<InvalidOperationException>(error);
                Assert.Contains($"belongs to epic Other ({otherEpic.Id[..8]})", error.Message);
            }
            if (command.SequenceEqual(new[] { "epic-plan-add", epic.Id, "--backlog", item.Id }))
            {
                Assert.IsType<InvalidOperationException>(error);
                Assert.Contains("already in this plan at 1", error.Message);
            }
        }

        Execute(workspace, "epic-plan-remove", epic.Id, "1");
        Assert.Empty((await EpicPlanStore.OpenReadOnly(workspace.PortfolioStorePath).LoadAsync(epic.Id)).Items);
        var retained = (await backlog.GetByIdPrefixAsync(item.Id))!;
        Assert.Equal((item.Id, item.Title, item.Body, item.Status, item.CreatedAt, item.UpdatedAt, item.SourceGoalId),
            (retained.Id, retained.Title, retained.Body, retained.Status, retained.CreatedAt, retained.UpdatedAt, retained.SourceGoalId));
        Assert.Empty(retained.Notes);
        Assert.Empty(retained.Links);
        Assert.Empty(retained.Dependencies);
        Assert.Empty(retained.Dependents);
        Assert.Equal(epic.Id, (await portfolio.GetBacklogMembershipAsync(item.Id))!.EpicId);
        Assert.Contains($"BacklogItem: {item.Id}", Execute(workspace, "epic-plan", epic.Id));
    }

    [Fact]
    public async Task PositionsStepsDecisionsAndBar_RoundTripThroughVerbs()
    {
        var workspace = CreateRefinedWorkspace(root);
        var portfolio = new PortfolioStore(workspace.PortfolioStorePath);
        var epic = await portfolio.AddEpicAsync("Plan", description: "Purpose of the plan");
        var backlog = new BacklogStore(workspace.BacklogStorePath);
        var item = await backlog.AddAsync("Slice");
        Execute(workspace, "epic-plan-add", epic.Id, "--step-file", TextFile("First step"));
        Execute(workspace, "epic-plan-add", epic.Id, "--backlog", item.Id[..8], "--at", "1");
        Execute(workspace, "epic-plan-add", epic.Id, "--step-file", TextFile("Last step"));
        Execute(workspace, "epic-plan-move", epic.Id, "3", "1");
        var store = EpicPlanStore.OpenReadOnly(workspace.PortfolioStorePath);
        var plan = await store.LoadAsync(epic.Id);
        Assert.Equal(new[] { 1, 2, 3 }, plan.Items.Select(row => row.Position));
        Assert.Equal("Last step", plan.Items[0].Text);
        Assert.Equal(item.Id, plan.Items[1].BacklogItemId);
        Assert.Equal("First step", plan.Items[2].Text);
        Execute(workspace, "epic-plan-done", epic.Id, "1");
        var afterDone = File.ReadAllBytes(workspace.PortfolioStorePath);
        Execute(workspace, "epic-plan-done", epic.Id, "1");
        Assert.Equal(afterDone, File.ReadAllBytes(workspace.PortfolioStorePath));
        Execute(workspace, "epic-plan-remove", epic.Id, "2");
        plan = await store.LoadAsync(epic.Id);
        Assert.Equal(new[] { 1, 2 }, plan.Items.Select(row => row.Position));
        Assert.True(plan.Items[0].Done);
        Assert.False(plan.Items[1].Done);
        Execute(workspace, "epic-decide", epic.Id, "--text-file", TextFile("First decision"), "--by", "Owner");
        Execute(workspace, "epic-decide", epic.Id, "--text-file", TextFile("Second decision"));
        Execute(workspace, "epic-bar", epic.Id, "--text-file", TextFile("All slices shipped"));
        plan = await store.LoadAsync(epic.Id);
        Assert.Equal("All slices shipped", plan.Bar);
        Assert.Equal(new[] { "Second decision", "First decision" }, plan.Decisions.Select(row => row.Text));
        Assert.Null(plan.Decisions[0].DecidedBy);
        Assert.Equal("Owner", plan.Decisions[1].DecidedBy);
        Assert.All(plan.Decisions, row => Assert.Equal(TimeSpan.Zero, row.DecidedAt.Offset));
        var output = Execute(workspace, "epic-plan", epic.Id);
        Assert.Contains("Purpose: Purpose of the plan", output);
        Assert.Contains("Bar: All slices shipped", output);
        Assert.Contains("1. Last step — done", output);
        Assert.Contains("Next step: 2. First step — open", output);
        Assert.True(output.IndexOf("Second decision", StringComparison.Ordinal) < output.IndexOf("First decision", StringComparison.Ordinal));
        Execute(workspace, "epic-bar", epic.Id, "--text-file", TextFile(""));
        Assert.Null((await store.LoadAsync(epic.Id)).Bar);
    }

    [Fact]
    public async Task EpicAssign_BacklogMove_RemovesSourceSliceAndRenumbers()
    {
        var (workspace, portfolio, source, destination, item) = await CreateAssignmentFixtureAsync();
        var plans = EpicPlanStore.OpenReadOnly(workspace.PortfolioStorePath);
        var beforeDestination = (await plans.LoadAsync(destination.Id)).Items.ToArray();

        Execute(workspace, "epic-assign", item.Id, destination.Id);

        Assert.Equal(destination.Id, (await portfolio.GetBacklogMembershipAsync(item.Id))!.EpicId);
        Assert.Equal(new (int, string?)[] { (1, "Source first"), (2, "Source last") },
            (await plans.LoadAsync(source.Id)).Items.Select(row => (row.Position, row.Text)));
        var destinationRows = (await plans.LoadAsync(destination.Id)).Items;
        Assert.DoesNotContain(destinationRows, row => row.BacklogItemId == item.Id);
        Assert.Equal(beforeDestination, destinationRows.ToArray());
    }

    [Fact]
    public async Task EpicAssign_PlanAt_InsertsAtPositionAndRenumbers()
    {
        var (workspace, portfolio, source, destination, item) = await CreateAssignmentFixtureAsync();
        var plans = EpicPlanStore.OpenReadOnly(workspace.PortfolioStorePath);

        Execute(workspace, "epic-assign", item.Id, destination.Id, "--plan-at", "2");

        Assert.Equal(destination.Id, (await portfolio.GetBacklogMembershipAsync(item.Id))!.EpicId);
        Assert.DoesNotContain((await plans.LoadAsync(source.Id)).Items, row => row.BacklogItemId == item.Id);
        Assert.Collection((await plans.LoadAsync(destination.Id)).Items,
            first => Assert.Equal((1, "Destination first", true), (first.Position, first.Text, first.Done)),
            slice => Assert.Equal((2, EpicPlanItemKind.Slice, item.Id), (slice.Position, slice.Kind, slice.BacklogItemId)),
            last => Assert.Equal((3, "Destination last"), (last.Position, last.Text)));
    }

    [Fact]
    public async Task EpicAssign_Refusals_LeaveMembershipAndBothPlansUnchanged()
    {
        var emptyWorkspace = CreateRefinedWorkspace(Path.Combine(root, "missing-portfolio"));
        Assert.False(File.Exists(emptyWorkspace.PortfolioStorePath));
        var unknownEpic = Assert.Throws<InvalidOperationException>(() =>
            Execute(emptyWorkspace, "epic-assign", "missing-member", "Unknown epic"));
        Assert.Contains("Epic 'Unknown epic' was not found.", unknownEpic.Message);
        Assert.False(File.Exists(emptyWorkspace.PortfolioStorePath));

        var (workspace, portfolio, source, destination, item) = await CreateAssignmentFixtureAsync();
        var goalId = await SeedGoalAsync(workspace, portfolio, source);
        var path = workspace.PortfolioStorePath;
        var before = Dump(path);
        (string[] Args, string Message)[] refusals =
        [
            (["epic-assign", item.Id, "Unknown epic"], "Epic 'Unknown epic' was not found."),
            (["epic-assign", item.Id, destination.Id, "--plan-at", "0"], "between 1 and 3"),
            (["epic-assign", item.Id, destination.Id, "--plan-at", "4"], "between 1 and 3"),
            (["epic-assign", goalId, destination.Id, "--plan-at", "1"], "only to backlog items"),
            (["epic-assign", item.Id, destination.Id, "--plan-at"], "requires one integer"),
            (["epic-assign", item.Id, destination.Id, "--plan-at", "two"], "requires one integer"),
            (["epic-assign", item.Id, destination.Id, "--plan-at", "1", "--plan-at", "2"], "Usage: epic-assign"),
            (["epic-assign", item.Id, destination.Id, "--plan-at=1"], "Usage: epic-assign"),
            (["epic-assign", item.Id, destination.Id, "--unknown", "1"], "Unknown option '--unknown'"),
            (["epic-assign", item.Id, destination.Id, "2"], "Usage: epic-assign")
        ];
        foreach (var (command, message) in refusals)
        {
            var error = Assert.ThrowsAny<Exception>(() => Execute(workspace, command));
            Assert.True(error is ArgumentException or InvalidOperationException, error.ToString());
            Assert.Contains(message, error.Message);
            Assert.Equal(before, Dump(path));
        }
    }

    [Fact]
    public async Task EpicAssign_LegacyPlan_UpgradesOnlyAfterPositionValidation()
    {
        var (workspace, portfolio, _, destination, item) = await CreateAssignmentFixtureAsync();
        var path = workspace.PortfolioStorePath;
        ExecutePortfolioSql(path, """
            DROP TABLE epic_plan_items;
            DROP TABLE epic_decisions;
            ALTER TABLE epics DROP COLUMN description;
            UPDATE store_schema_versions SET version = 1 WHERE store_name = 'portfolio';
            """);
        string[] legacyTables = ["sqlite_schema", "store_schema_versions", "backlog_epic_memberships"];
        var before = Dump(path, legacyTables);

        var error = Assert.Throws<ArgumentException>(() =>
            Execute(workspace, "epic-assign", item.Id, destination.Id, "--plan-at", "2"));
        Assert.Contains("between 1 and 1", error.Message);
        Assert.Equal(before, Dump(path, legacyTables));

        Execute(workspace, "epic-assign", item.Id, destination.Id, "--plan-at", "1");
        Assert.Equal(destination.Id, (await portfolio.GetBacklogMembershipAsync(item.Id))!.EpicId);
        var slice = Assert.Single((await EpicPlanStore.OpenReadOnly(path).LoadAsync(destination.Id)).Items);
        Assert.Equal((1, item.Id), (slice.Position, slice.BacklogItemId));
    }

    [Fact]
    public async Task EpicAssign_RepeatedMove_IsIdempotent()
    {
        var (workspace, portfolio, _, destination, item) = await CreateAssignmentFixtureAsync();
        Execute(workspace, "epic-assign", item.Id, destination.Id, "--plan-at", "1");
        Assert.Equal(destination.Id, (await portfolio.GetBacklogMembershipAsync(item.Id))!.EpicId);
        var plans = EpicPlanStore.OpenReadOnly(workspace.PortfolioStorePath);
        Assert.Equal(item.Id, (await plans.LoadAsync(destination.Id)).Items[0].BacklogItemId);
        var path = workspace.PortfolioStorePath;
        ExecutePortfolioSql(path, """
            CREATE TRIGGER reject_backlog_reassignment BEFORE INSERT ON backlog_epic_memberships
            BEGIN SELECT RAISE(ABORT, 'backlog membership was rewritten'); END;
            """);
        var afterFirstMove = Dump(path);

        Execute(workspace, "epic-assign", item.Id, destination.Id, "--plan-at", "1");
        Assert.Equal(afterFirstMove, Dump(path));
        Execute(workspace, "epic-assign", item.Id, destination.Id, "--plan-at", "3");
        Assert.Equal(afterFirstMove, Dump(path));
        var error = Assert.Throws<ArgumentException>(() =>
            Execute(workspace, "epic-assign", item.Id, destination.Id, "--plan-at", "5"));
        Assert.Contains("between 1 and 4", error.Message);
        Assert.Equal(afterFirstMove, Dump(path));
    }

    [Fact]
    public async Task EpicAssign_GoalMove_LeavesPlanRowsUnchanged()
    {
        var (workspace, portfolio, source, destination, _) = await CreateAssignmentFixtureAsync();
        var goalId = await SeedGoalAsync(workspace, portfolio, source);
        var path = workspace.PortfolioStorePath;
        var beforePlans = Dump(path, "epic_plan_items");

        Execute(workspace, "epic-assign", goalId, destination.Id);

        Assert.Equal(destination.Id, (await portfolio.GetGoalMembershipAsync(goalId))!.EpicId);
        Assert.Equal(beforePlans, Dump(path, "epic_plan_items"));
        ExecutePortfolioSql(path, """
            CREATE TRIGGER reject_goal_reassignment BEFORE INSERT ON goal_epic_memberships
            BEGIN SELECT RAISE(ABORT, 'goal membership was rewritten'); END;
            """);
        var afterFirstMove = Dump(path);
        Execute(workspace, "epic-assign", goalId, destination.Id);
        Assert.Equal(afterFirstMove, Dump(path));
    }

    [Fact]
    public async Task EpicAssignMany_BacklogMove_CleansSourcePlan_DryRunChangesNothing()
    {
        var (workspace, _, source, destination, item) = await CreateAssignmentFixtureAsync();
        var path = workspace.PortfolioStorePath;
        var second = await new BacklogStore(workspace.BacklogStorePath).AddAsync("Second slice");
        Execute(workspace, "epic-plan-add", source.Id, "--backlog", second.Id);
        var plans = EpicPlanStore.OpenReadOnly(path);
        var beforeDestination = (await plans.LoadAsync(destination.Id)).Items.ToArray();
        var backlogPath = workspace.BacklogStorePath;
        ExecutePortfolioSql(backlogPath, "UPDATE store_schema_versions SET version = 3 WHERE store_name = 'backlog';");
        var beforeBacklog = Dump(backlogPath, "backlog", "store_schema_versions");
        ExecutePortfolioSql(path, """
            UPDATE store_schema_versions SET version = 2 WHERE store_name = 'portfolio';
            CREATE TRIGGER reject_second_move BEFORE INSERT ON backlog_epic_memberships
            WHEN NEW.backlog_item_id = (
                SELECT backlog_item_id FROM epic_plan_items WHERE kind = 'slice' ORDER BY id DESC LIMIT 1
            )
            BEGIN SELECT RAISE(ABORT, 'reject second move'); END;
            """);
        var before = Dump(path);

        var preview = Execute(workspace, "epic-assign-many", destination.Id, item.Id, second.Id, "--dry-run");
        Assert.Contains("dry-run", preview);
        Assert.Contains($"moved-from {source.Id}", preview);
        Assert.Equal(before, Dump(path));
        Assert.Equal(beforeBacklog, Dump(backlogPath, "backlog", "store_schema_versions"));

        var error = Assert.Throws<SqliteException>(() =>
            Execute(workspace, "epic-assign-many", destination.Id, item.Id, second.Id));
        Assert.Contains("reject second move", error.Message);
        Assert.Equal(before, Dump(path));

        ExecutePortfolioSql(path, "DROP TRIGGER reject_second_move");
        Execute(workspace, "epic-assign-many", destination.Id, item.Id, second.Id);
        var upgradedPortfolio = PortfolioStore.OpenReadOnly(path);
        Assert.Equal(destination.Id, (await upgradedPortfolio.GetBacklogMembershipAsync(item.Id))!.EpicId);
        Assert.Equal(destination.Id, (await upgradedPortfolio.GetBacklogMembershipAsync(second.Id))!.EpicId);
        Assert.Equal(new (int, string?)[] { (1, "Source first"), (2, "Source last") },
            (await plans.LoadAsync(source.Id)).Items.Select(row => (row.Position, row.Text)));
        Assert.Equal(beforeDestination, (await plans.LoadAsync(destination.Id)).Items.ToArray());
        Assert.Equal(beforeBacklog, Dump(backlogPath, "backlog", "store_schema_versions"));
    }

    [Fact]
    public async Task EpicAssignMany_GoalDryRun_LeavesMissingBacklogStoreUncreated()
    {
        var workspace = CreateRefinedWorkspace(root);
        var portfolio = new PortfolioStore(workspace.PortfolioStorePath);
        var source = await portfolio.AddEpicAsync("Source");
        var destination = await portfolio.AddEpicAsync("Destination");
        var goalId = await SeedGoalAsync(workspace, portfolio, source);
        Assert.False(File.Exists(workspace.BacklogStorePath));

        var preview = Execute(workspace, "epic-assign-many", destination.Id, goalId, "--dry-run");

        Assert.Contains($"moved-from {source.Id}", preview);
        Assert.Equal(source.Id, (await portfolio.GetGoalMembershipAsync(goalId))!.EpicId);
        Assert.False(File.Exists(workspace.BacklogStorePath));
    }

    [Fact]
    public async Task EpicAssign_ExistingDestinationSlice_RequiresOmittingPlanAt()
    {
        var (workspace, portfolio, source, destination, item) = await CreateAssignmentFixtureAsync();
        var path = workspace.PortfolioStorePath;
        ExecutePortfolioSql(path, """
            INSERT INTO epic_plan_items (epic_id, position, kind, backlog_item_id, created_at, created_by)
            SELECT epics.id, 3, plan.kind, plan.backlog_item_id, plan.created_at, plan.created_by
            FROM epic_plan_items AS plan CROSS JOIN epics
            WHERE plan.kind = 'slice' AND epics.title = 'Destination'
            """);
        var plans = EpicPlanStore.OpenReadOnly(path);
        var beforeDestination = (await plans.LoadAsync(destination.Id)).Items.ToArray();
        Assert.Equal(item.Id, beforeDestination[2].BacklogItemId);
        var before = Dump(path);

        var error = Assert.Throws<InvalidOperationException>(() =>
            Execute(workspace, "epic-assign", item.Id, destination.Id, "--plan-at", "2"));
        Assert.Contains("already has a slice in the destination plan", error.Message);
        Assert.Equal(before, Dump(path));

        Execute(workspace, "epic-assign", item.Id, destination.Id);
        Assert.Equal(destination.Id, (await portfolio.GetBacklogMembershipAsync(item.Id))!.EpicId);
        Assert.DoesNotContain((await plans.LoadAsync(source.Id)).Items, row => row.BacklogItemId == item.Id);
        Assert.Equal(beforeDestination, (await plans.LoadAsync(destination.Id)).Items.ToArray());
    }

    [Fact]
    public async Task EpicAssign_PlanInsertFails_RollsBackMembershipAndBothPlans()
    {
        var (workspace, _, _, destination, item) = await CreateAssignmentFixtureAsync();
        var path = workspace.PortfolioStorePath;
        ExecutePortfolioSql(path, """
            CREATE TRIGGER reject_slice_insert BEFORE INSERT ON epic_plan_items
            WHEN NEW.kind = 'slice' BEGIN SELECT RAISE(ABORT, 'reject slice insert'); END;
            """);
        var before = Dump(path);

        var error = Assert.Throws<SqliteException>(() =>
            Execute(workspace, "epic-assign", item.Id, destination.Id, "--plan-at", "2"));

        Assert.Contains("reject slice insert", error.Message);
        Assert.Equal(before, Dump(path));
    }

    [Theory]
    [InlineData("epic-assign")]
    [InlineData("epic-plan")]
    [InlineData("epic-plan-add")]
    [InlineData("epic-plan-move")]
    [InlineData("epic-plan-remove")]
    [InlineData("epic-plan-done")]
    [InlineData("epic-decide")]
    [InlineData("epic-bar")]
    public void HelpAndUnknownFlags_AreRegistered(string command)
    {
        var workspace = CreateRefinedWorkspace(root);
        Assert.Contains(command, CliArgumentParser.RecognizedCommands);
        Assert.Contains($"Usage: {command}", Execute(workspace, command, "--help"));
        Assert.Throws<ArgumentException>(() => Execute(workspace, command, "--unknown-epic-option"));
        Assert.False(File.Exists(workspace.PortfolioStorePath));
    }

    private string TextFile(string text)
    {
        var path = Path.Combine(root, Guid.NewGuid().ToString("n") + ".txt");
        File.WriteAllText(path, text);
        return path;
    }
    private string Execute(OrchestratorWorkspace workspace, params string[] args) =>
        ExecuteCliAndCapture(args, new AgentOrchestratorKernel(), workspace);

    private async Task<(OrchestratorWorkspace, PortfolioStore, PortfolioEpic, PortfolioEpic, BacklogItem)> CreateAssignmentFixtureAsync()
    {
        var workspace = CreateRefinedWorkspace(root);
        var portfolio = new PortfolioStore(workspace.PortfolioStorePath);
        var source = await portfolio.AddEpicAsync("Source");
        var destination = await portfolio.AddEpicAsync("Destination");
        var item = await new BacklogStore(workspace.BacklogStorePath).AddAsync("Moving slice");
        Execute(workspace, "epic-plan-add", source.Id, "--step-file", TextFile("Source first"));
        Execute(workspace, "epic-plan-add", source.Id, "--backlog", item.Id);
        Execute(workspace, "epic-plan-add", source.Id, "--step-file", TextFile("Source last"));
        Execute(workspace, "epic-plan-add", destination.Id, "--step-file", TextFile("Destination first"));
        Execute(workspace, "epic-plan-add", destination.Id, "--step-file", TextFile("Destination last"));
        Execute(workspace, "epic-plan-done", destination.Id, "1");
        Assert.Equal(source.Id, (await portfolio.GetBacklogMembershipAsync(item.Id))!.EpicId);
        return (workspace, portfolio, source, destination, item);
    }

    private static async Task<string> SeedGoalAsync(OrchestratorWorkspace workspace, PortfolioStore portfolio, PortfolioEpic source)
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal(new GoalId("aaaaaaaa111111111111111111111111"), "Moving goal");
        await new SqliteOrchestratorStateRepository(workspace.SqliteStatePath).SaveAsync(kernel);
        await portfolio.AssignGoalToEpicAsync(goal.Id.Value, source.Id);
        return goal.Id.Value;
    }

    private static void ExecutePortfolioSql(string path, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static string Dump(string path, params string[] tables)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        var rows = new List<string>();
        if (tables.Length == 0)
            tables = ["projects", "epics", "backlog_epic_memberships", "goal_epic_memberships", "cluster_suggestions", "epic_plan_items", "epic_decisions", "store_schema_versions", "sqlite_sequence"];
        foreach (var table in tables)
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM {table} ORDER BY 1";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                rows.Add(table + ":" + string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(reader.GetValue)));
        }
        return string.Join("\n", rows);
    }

    public override async ValueTask DisposeAsync()
    {
        try { Directory.Delete(root, recursive: true); }
        finally { await base.DisposeAsync(); }
    }
}
