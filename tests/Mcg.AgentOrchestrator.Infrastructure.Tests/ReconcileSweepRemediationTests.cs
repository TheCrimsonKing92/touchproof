using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;

public sealed class ReconcileSweepRemediationTests
{
    // Independent copy of the schema at base commit c3c949a3f5adf0858dae804238f6d4ebea673239.
    private static readonly string[] BaselineSchemaStatements =
    [
        """
        CREATE TABLE IF NOT EXISTS reconcile_sweep_remediation (
            state_key TEXT PRIMARY KEY,
            goal_id TEXT NOT NULL,
            blocker_kind TEXT NOT NULL,
            evidence TEXT NOT NULL,
            remedy TEXT NOT NULL,
            attempt_count INTEGER NOT NULL,
            blocker_emitted INTEGER NOT NULL,
            escalation_emitted INTEGER NOT NULL,
            in_flight_owner TEXT NULL,
            in_flight_at TEXT NULL,
            last_exit_status INTEGER NULL,
            last_output TEXT NULL,
            updated_at TEXT NOT NULL
        );
        """,
        "CREATE INDEX IF NOT EXISTS ix_reconcile_sweep_goal ON reconcile_sweep_remediation(goal_id, blocker_kind);",
        """
        CREATE TABLE IF NOT EXISTS reconcile_acceptance_leases (
            goal_id TEXT PRIMARY KEY,
            owner TEXT NOT NULL,
            acquired_at TEXT NOT NULL
        );
        """
    ];

    private const string ReconcileSweepSchemaQuery = """
        SELECT sql FROM sqlite_schema
        WHERE name IN ('reconcile_sweep_remediation', 'reconcile_acceptance_leases', 'ix_reconcile_sweep_goal')
        ORDER BY CASE name WHEN 'reconcile_sweep_remediation' THEN 0 WHEN 'ix_reconcile_sweep_goal' THEN 1 ELSE 2 END
        """;

    // These database contract tests use unique temporary roots and no shared state.
    [Xunit.Fact]
    public void Setup_FreshDatabase_RecordsStep15AndPreservesBaselineDefinitions()
    {
        var dbPath = NewDatabasePath();
        try
        {
            SetUpStateDatabase(dbPath);

            var expected = BaselineSchemaStatements.Select(statement => statement
                .Replace(" IF NOT EXISTS", "", StringComparison.Ordinal).TrimEnd(';'));
            Xunit.Assert.Equal(expected, ReadSchemaValues(dbPath, ReconcileSweepSchemaQuery));
            AssertStep15RecordedAndPlanCurrent(dbPath);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(dbPath)!, recursive: true);
        }
    }

    [Xunit.Fact]
    public void Constructor_MissingFile_RequiresSetupWithoutCreatingDirectory()
    {
        var root = Path.GetDirectoryName(NewDatabasePath())!;
        var dbPath = Path.Combine(root, "uncreated", "state.db");
        try
        {
            AssertRequiresSetup(dbPath);

            Xunit.Assert.False(File.Exists(dbPath));
            Xunit.Assert.False(Directory.Exists(Path.GetDirectoryName(dbPath)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Theory]
    [Xunit.InlineData(true, true)]
    [Xunit.InlineData(true, false)]
    [Xunit.InlineData(false, true)]
    public void Constructor_OnlyRequiresRemediationTableWithoutWriting(bool dropRemediation, bool dropLeases)
    {
        var dbPath = SetUpStateDatabase(NewDatabasePath());
        try
        {
            using (var connection = new SqliteConnection($"Data Source={dbPath};Mode=ReadWrite;Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = (dropRemediation ? "DROP TABLE reconcile_sweep_remediation;" : "") +
                    (dropLeases ? "DROP TABLE reconcile_acceptance_leases;" : "");
                command.ExecuteNonQuery();
            }
            var tables = ReadSchemaValues(dbPath, "SELECT name FROM sqlite_schema WHERE type = 'table' ORDER BY name");
            var bytes = File.ReadAllBytes(dbPath);

            if (dropRemediation)
                AssertRequiresSetup(dbPath);
            else
                Xunit.Assert.Null(new ReconcileSweepRemediationStore(dbPath).TryGetAcceptanceLeaseOwner("goal"));

            Xunit.Assert.Equal(bytes, File.ReadAllBytes(dbPath));
            Xunit.Assert.Equal(tables, ReadSchemaValues(dbPath,
                "SELECT name FROM sqlite_schema WHERE type = 'table' ORDER BY name"));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(dbPath)!, recursive: true);
        }
    }

    [Xunit.Fact]
    public void Constructor_SetupDatabase_ObservesAndReopensWithoutSchemaChanges()
    {
        var dbPath = SetUpStateDatabase(NewDatabasePath());
        try
        {
            var store = new ReconcileSweepRemediationStore(dbPath);
            var state = store.Observe("state-1", "goal-1", "blocked", "evidence", "remedy");
            Xunit.Assert.Equal(0, state.AttemptCount);
            var schema = ReadSchemaValues(dbPath, "SELECT type || ':' || name || ':' || COALESCE(sql, '') FROM sqlite_schema ORDER BY type, name");
            var migrations = ReadSchemaValues(dbPath, "SELECT COUNT(*) FROM schema_migrations");

            _ = new ReconcileSweepRemediationStore(dbPath);

            Xunit.Assert.Equal(schema, ReadSchemaValues(dbPath,
                "SELECT type || ':' || name || ':' || COALESCE(sql, '') FROM sqlite_schema ORDER BY type, name"));
            Xunit.Assert.Equal(migrations, ReadSchemaValues(dbPath, "SELECT COUNT(*) FROM schema_migrations"));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(dbPath)!, recursive: true);
        }
    }

    [Xunit.Fact]
    public void Setup_LiveStep14Schema_RecordsStep15WithoutChangingDefinitionsOrRows()
    {
        var dbPath = NewDatabasePath();
        try
        {
            CreateHistoricalReconcileSweepSchema(dbPath, BaselineSchemaStatements);
            var pending = StateDbMigrations.Plan(dbPath);
            Xunit.Assert.Equal(14, pending.RecordedVersion);
            Xunit.Assert.True(pending.RequiredVersion >= 15);
            Xunit.Assert.True(pending.RequiresMigration);
            var store = new ReconcileSweepRemediationStore(dbPath);
            var state = store.Observe("historical", "goal-1", "blocked", "evidence", "remedy");
            Xunit.Assert.True(store.TryClaimAcceptanceLease("goal-1", "historical-owner", TimeSpan.FromMinutes(30)));
            var schema = ReadSchemaValues(dbPath, ReconcileSweepSchemaQuery);
            const string remediationRows = """
                SELECT json_array(state_key, goal_id, blocker_kind, evidence, remedy, attempt_count,
                    blocker_emitted, escalation_emitted, in_flight_owner, in_flight_at,
                    last_exit_status, last_output, updated_at)
                FROM reconcile_sweep_remediation ORDER BY state_key
                """;
            var rows = ReadSchemaValues(dbPath, remediationRows);
            var leases = ReadSchemaValues(dbPath, "SELECT goal_id || ':' || owner || ':' || acquired_at FROM reconcile_acceptance_leases");

            SetUpStateDatabase(dbPath);

            AssertStep15RecordedAndPlanCurrent(dbPath);
            Xunit.Assert.Equal(schema, ReadSchemaValues(dbPath, ReconcileSweepSchemaQuery));
            Xunit.Assert.Equal(rows, ReadSchemaValues(dbPath, remediationRows));
            Xunit.Assert.Equal(leases, ReadSchemaValues(dbPath,
                "SELECT goal_id || ':' || owner || ':' || acquired_at FROM reconcile_acceptance_leases"));
            Xunit.Assert.Equal(state, new ReconcileSweepRemediationStore(dbPath)
                .Observe("historical", "goal-1", "blocked", "evidence", "remedy"));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(dbPath)!, recursive: true);
        }
    }

    [Xunit.Fact]
    public void Constructor_WriterHeldWithoutStepOrIndex_ChecksOnlyTables()
    {
        var dbPath = SetUpStateDatabase(NewDatabasePath());
        try
        {
            using var connection = new SqliteConnection($"Data Source={dbPath};Mode=ReadWrite;Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM schema_migrations WHERE migration_number = 15; DROP INDEX ix_reconcile_sweep_goal; BEGIN IMMEDIATE;";
            command.ExecuteNonQuery();

            _ = new ReconcileSweepRemediationStore(dbPath);

            command.CommandText = "ROLLBACK";
            command.ExecuteNonQuery();
            Xunit.Assert.Equal(["0"], ReadSchemaValues(dbPath,
                "SELECT COUNT(*) FROM sqlite_schema WHERE name = 'ix_reconcile_sweep_goal'"));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(dbPath)!, recursive: true);
        }
    }

    private static void AssertRequiresSetup(string dbPath)
    {
        var error = Xunit.Assert.Throws<InvalidOperationException>(() => new ReconcileSweepRemediationStore(dbPath));
        Xunit.Assert.Contains("run setup", error.Message, StringComparison.Ordinal);
        Xunit.Assert.Contains(nameof(ReconcileSweepRemediationStore), error.Message, StringComparison.Ordinal);
        Xunit.Assert.Contains(Path.GetFullPath(dbPath), error.Message, StringComparison.Ordinal);
    }

    private static void AssertStep15RecordedAndPlanCurrent(string dbPath)
    {
        var plan = StateDbMigrations.Plan(dbPath);
        Xunit.Assert.Equal(plan.RequiredVersion, plan.RecordedVersion);
        Xunit.Assert.Equal("current", plan.Action);
        Xunit.Assert.Equal(["reconcile-sweep-remediation"], ReadSchemaValues(dbPath,
            "SELECT name FROM schema_migrations WHERE migration_number = 15"));
    }

    private static string[] ReadSchemaValues(string dbPath, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var values = new List<string>();
        while (reader.Read())
            values.Add(reader.IsDBNull(0) ? "" : reader.GetValue(0).ToString()!.Replace("\r\n", "\n", StringComparison.Ordinal));
        return values.ToArray();
    }

    [Xunit.Fact]
    public void DescriptorRendersOperatorCommandAndBuildsTypedInvocationFromSameGoal()
    {
        var goalId = GoalId.New();
        var remedy = TerminalGoalRemedy.Acceptance(
            goalId,
            goalId.Value[..8],
            new TerminalGoalGateArtifact("gate-1", "abc123", "gate-passed"));

        Xunit.Assert.Equal($"acceptance {goalId.Value[..8]}", remedy.RenderCommand());
        Xunit.Assert.Equal(["acceptance", goalId.Value], remedy.BuildInvocationArguments());
        Xunit.Assert.Equal(TerminalGoalRemedyVerb.Acceptance, remedy.Verb);
    }

    [Xunit.Fact]
    public void EmptyAllowlistEmitsBlockerAndEscalationOnceWithoutExecution()
    {
        var dbPath = NewDatabasePath();
        var calls = 0;
        var blocker = NewAcceptanceBlocker("same evidence");
        var sweep = Sweep(blocker);
        var options = new ReconcileSweepOptions(
            new HashSet<string>(StringComparer.Ordinal),
            3,
            TimeSpan.FromMinutes(5));

        var first = NewCoordinator(dbPath, options, blocker.Remedy.GateArtifact!.CandidateBranchSha, () => calls++).Process(sweep);
        var second = NewCoordinator(dbPath, options, blocker.Remedy.GateArtifact!.CandidateBranchSha, () => calls++).Process(sweep);

        Xunit.Assert.Equal(0, calls);
        Xunit.Assert.Single(first.Events, line => line.StartsWith("SWEEP_BLOCKER", StringComparison.Ordinal));
        Xunit.Assert.Single(first.Events, line => line.StartsWith("SWEEP_ESCALATION", StringComparison.Ordinal));
        Xunit.Assert.Empty(second.Events);
    }

    [Xunit.Fact]
    public void FailedRemedyConsumesBoundedBudgetAndEscalatesOnce()
    {
        var dbPath = NewDatabasePath();
        var calls = 0;
        var blocker = NewAcceptanceBlocker("persistent failure");
        var sweep = Sweep(blocker);
        var options = ReconcileSweepOptions.Default;
        var coordinator = new ReconcileSweepRemediationCoordinator(
            new ReconcileSweepRemediationStore(SetUpStateDatabase(dbPath)),
            options,
            _ =>
            {
                calls++;
                return new TerminalGoalRemedyExecutionResult(17, $"failure {calls}");
            },
            _ => blocker.Remedy.GateArtifact!.CandidateBranchSha);
        var events = new List<string>();

        for (var i = 0; i < 6; i++)
        {
            events.AddRange(coordinator.Process(sweep).Events);
        }

        Xunit.Assert.Equal(3, calls);
        Xunit.Assert.Equal(3, events.Count(line => line.StartsWith("SWEEP_REMEDY_ATTEMPT", StringComparison.Ordinal)));
        Xunit.Assert.Equal(3, events.Count(line => line.StartsWith("SWEEP_REMEDY_RESULT", StringComparison.Ordinal)));
        Xunit.Assert.Single(events, line => line.StartsWith("SWEEP_BLOCKER", StringComparison.Ordinal));
        Xunit.Assert.Single(events, line => line.StartsWith("SWEEP_ESCALATION", StringComparison.Ordinal));
        Xunit.Assert.Contains(events, line => line.Contains("exit=17", StringComparison.Ordinal) && line.Contains("failure 3", StringComparison.Ordinal));
    }

    [Xunit.Fact]
    public void TransientSlotUnavailabilityDoesNotConsumeRemedyBudget()
    {
        var dbPath = NewDatabasePath();
        var calls = 0;
        var blocker = NewAcceptanceBlocker("slot contention then terminal failure");
        var coordinator = new ReconcileSweepRemediationCoordinator(
            new ReconcileSweepRemediationStore(SetUpStateDatabase(dbPath)),
            ReconcileSweepOptions.Default,
            _ => ++calls <= 5
                ? TerminalGoalRemedyExecutionResult.Retryable(75, $"slot unavailable {calls}")
                : new TerminalGoalRemedyExecutionResult(17, $"terminal failure {calls}"),
            _ => blocker.Remedy.GateArtifact!.CandidateBranchSha);
        var events = new List<string>();

        for (var i = 0; i < 10; i++)
        {
            events.AddRange(coordinator.Process(Sweep(blocker)).Events);
        }

        Xunit.Assert.Equal(8, calls);
        Xunit.Assert.Equal(8, events.Count(line => line.StartsWith("SWEEP_REMEDY_ATTEMPT", StringComparison.Ordinal)));
        Xunit.Assert.Equal(8, events.Count(line => line.StartsWith("SWEEP_REMEDY_RESULT", StringComparison.Ordinal)));
        Xunit.Assert.Equal(5, events.Count(line => line.Contains("retryable=true", StringComparison.Ordinal)));
        Xunit.Assert.Single(events, line => line.StartsWith("SWEEP_ESCALATION", StringComparison.Ordinal));
    }

    [Xunit.Fact]
    public void Process_DrainObserved_ReportsBlockerWithoutClaimingRemedyOrLease()
    {
        var blocker = NewAcceptanceBlocker("verified goal still has an unmerged branch");
        var store = new ReconcileSweepRemediationStore(SetUpStateDatabase(NewDatabasePath()));
        var executorCalls = 0;
        var coordinator = new ReconcileSweepRemediationCoordinator(
            store, ReconcileSweepOptions.Default,
            _ =>
            {
                executorCalls++;
                return TerminalGoalRemedyExecutionResult.Pending("started", "gate-1");
            },
            _ => blocker.Remedy.GateArtifact!.CandidateBranchSha);
        var sweep = Sweep(blocker);
        var goalId = blocker.Remedy.GoalId.Value;
        var stateKey = ReconcileSweepRemediationCoordinator.BuildStateKey(
            goalId, blocker.Kind, blocker.Evidence, blocker.Remedy);

        var draining = coordinator.Process(sweep, admitRemedies: false);

        Xunit.Assert.StartsWith("SWEEP_BLOCKER", Xunit.Assert.Single(draining.Events));
        Xunit.Assert.Equal(0, executorCalls);
        var state = store.Observe(stateKey, goalId, blocker.Kind, blocker.Evidence, blocker.Remedy.RenderCommand());
        Xunit.Assert.Equal(0, state.AttemptCount);
        Xunit.Assert.Null(state.InFlightOwner);
        Xunit.Assert.Null(store.TryGetAcceptanceLeaseOwner(goalId));

        var open = coordinator.Process(sweep);

        Xunit.Assert.StartsWith("SWEEP_REMEDY_ATTEMPT", Xunit.Assert.Single(open.Events));
        Xunit.Assert.Equal(1, executorCalls);
        Xunit.Assert.NotNull(store.TryGetAcceptanceLeaseOwner(goalId));
    }

    [Xunit.Fact]
    public void ReconcileDrainedAttempts_ReleasesLeaseOnlyAfterTheAdmittedGateSettles()
    {
        const string attemptId = "admitted-gate";
        var blocker = NewAcceptanceBlocker("background acceptance in progress");
        var store = new ReconcileSweepRemediationStore(SetUpStateDatabase(NewDatabasePath()));
        var calls = 0;
        var coordinator = new ReconcileSweepRemediationCoordinator(
            store, ReconcileSweepOptions.Default,
            _ =>
            {
                calls++;
                return TerminalGoalRemedyExecutionResult.Pending("started", attemptId);
            },
            _ => blocker.Remedy.GateArtifact!.CandidateBranchSha);
        var sweep = Sweep(blocker);
        var goalId = blocker.Remedy.GoalId;

        coordinator.Process(sweep);
        var owner = store.TryGetAcceptanceLeaseOwner(goalId.Value);
        Xunit.Assert.NotNull(owner);
        Xunit.Assert.Empty(coordinator.Process(sweep, admitRemedies: false).Events);
        Xunit.Assert.Empty(coordinator.ReconcileDrainedAttempts((goal, attempt) =>
            goal == goalId && attempt == "a-different-gate"));
        Xunit.Assert.Equal(owner, store.TryGetAcceptanceLeaseOwner(goalId.Value));

        var result = Xunit.Assert.Single(coordinator.ReconcileDrainedAttempts((goal, attempt) =>
            goal == goalId && attempt == attemptId));

        Xunit.Assert.Contains($"acceptance attempt {attemptId} reconciled during drain", result);
        Xunit.Assert.Contains("retryable=true", result);
        Xunit.Assert.Equal(1, calls);
        Xunit.Assert.Null(store.TryGetAcceptanceLeaseOwner(goalId.Value));
        var stateKey = ReconcileSweepRemediationCoordinator.BuildStateKey(
            goalId.Value, blocker.Kind, blocker.Evidence, blocker.Remedy);
        var state = store.Observe(stateKey, goalId.Value, blocker.Kind, blocker.Evidence, blocker.Remedy.RenderCommand());
        Xunit.Assert.Equal(0, state.AttemptCount);
        Xunit.Assert.Null(state.InFlightOwner);
        Xunit.Assert.Empty(coordinator.ReconcileDrainedAttempts((_, _) => true));
    }

    [Xunit.Fact]
    public void PendingRemedyHoldsSharedAcceptanceLeaseUntilItsCurrentAttemptCompletes()
    {
        var dbPath = NewDatabasePath();
        var blocker = NewAcceptanceBlocker("background acceptance in progress");
        var executorCalls = 0;
        var store = new ReconcileSweepRemediationStore(SetUpStateDatabase(dbPath));
        var coordinator = new ReconcileSweepRemediationCoordinator(
            store,
            ReconcileSweepOptions.Default,
            _ => ++executorCalls == 1
                ? TerminalGoalRemedyExecutionResult.Pending("background attempt started")
                : new TerminalGoalRemedyExecutionResult(0, "current background attempt landed"),
            _ => blocker.Remedy.GateArtifact!.CandidateBranchSha);

        var started = coordinator.Process(Sweep(blocker));
        using var overlap = store.TryAcquireAcceptanceLease(
            blocker.Remedy.GoalId.Value,
            "manual-operator",
            TimeSpan.FromMinutes(30));
        var completed = coordinator.Process(Sweep(blocker));
        using var afterCompletion = store.TryAcquireAcceptanceLease(
            blocker.Remedy.GoalId.Value,
            "manual-operator",
            TimeSpan.FromMinutes(30));

        Xunit.Assert.Null(overlap);
        Xunit.Assert.NotNull(afterCompletion);
        Xunit.Assert.Single(started.Events, line => line.StartsWith("SWEEP_REMEDY_ATTEMPT", StringComparison.Ordinal));
        Xunit.Assert.DoesNotContain(started.Events, line => line.StartsWith("SWEEP_REMEDY_RESULT", StringComparison.Ordinal));
        Xunit.Assert.Single(completed.Events, line => line.Contains("current background attempt landed", StringComparison.Ordinal));
        Xunit.Assert.True(completed.RemedySucceeded);
    }

    [Xunit.Fact]
    public void PendingRemedyCompletesAfterSuccessfulAcceptanceRemovesCurrentBlocker()
    {
        var dbPath = NewDatabasePath();
        var blocker = NewAcceptanceBlocker("background acceptance in progress");
        var executorCalls = 0;
        var store = new ReconcileSweepRemediationStore(SetUpStateDatabase(dbPath));
        var coordinator = new ReconcileSweepRemediationCoordinator(
            store,
            ReconcileSweepOptions.Default,
            _ => ++executorCalls == 1
                ? TerminalGoalRemedyExecutionResult.Pending("background attempt started")
                : new TerminalGoalRemedyExecutionResult(0, "background attempt landed and blocker cleared"),
            _ => blocker.Remedy.GateArtifact!.CandidateBranchSha);

        var started = coordinator.Process(Sweep(blocker));
        var completed = coordinator.Process(new TerminalGoalSweepResult([]));
        using var afterCompletion = store.TryAcquireAcceptanceLease(
            blocker.Remedy.GoalId.Value,
            "manual-operator",
            TimeSpan.FromMinutes(30));

        Xunit.Assert.Single(started.Events, line => line.StartsWith("SWEEP_REMEDY_ATTEMPT", StringComparison.Ordinal));
        Xunit.Assert.Single(completed.Events, line => line.StartsWith("SWEEP_REMEDY_RESULT", StringComparison.Ordinal));
        Xunit.Assert.Contains(completed.Events, line => line.Contains("blocker cleared", StringComparison.Ordinal));
        Xunit.Assert.True(completed.RemedySucceeded);
        Xunit.Assert.NotNull(afterCompletion);
    }

    [Xunit.Fact]
    public void ReplaysOneHundredFortyBlockedRechecksAndRemediesOnFirstRecheckAfterCleanup()
    {
        var dbPath = NewDatabasePath();
        var blocker = NewAcceptanceBlocker("verified goal still has unmerged branch goal/4b57adc0");
        var blockerPresent = true;
        var rootCauseCleared = false;
        var calls = 0;
        var successRecheck = -1;
        var coordinator = new ReconcileSweepRemediationCoordinator(
            new ReconcileSweepRemediationStore(SetUpStateDatabase(dbPath)),
            ReconcileSweepOptions.Default,
            _ =>
            {
                calls++;
                if (!rootCauseCleared)
                {
                    return TerminalGoalRemedyExecutionResult.Retryable(75, "dirty worktree still blocks pre-merge rebase");
                }

                blockerPresent = false;
                return new TerminalGoalRemedyExecutionResult(0, "acceptance landed after dirty worktree cleanup");
            },
            _ => blocker.Remedy.GateArtifact!.CandidateBranchSha);
        var events = new List<string>();

        for (var recheck = 0; recheck < 140; recheck++)
        {
            if (recheck == 2)
            {
                rootCauseCleared = true;
            }

            var outcome = coordinator.Process(blockerPresent ? Sweep(blocker) : new TerminalGoalSweepResult([]));
            events.AddRange(outcome.Events);
            if (outcome.RemedySucceeded)
            {
                successRecheck = recheck;
            }
        }

        Xunit.Assert.Equal(2, successRecheck);
        Xunit.Assert.Equal(3, calls);
        Xunit.Assert.Single(events, line => line.StartsWith("SWEEP_BLOCKER", StringComparison.Ordinal));
        Xunit.Assert.Single(events, line => line.StartsWith("SWEEP_REMEDY_RESULT", StringComparison.Ordinal) && line.Contains("exit=0", StringComparison.Ordinal));
        Xunit.Assert.DoesNotContain(events, line => line.StartsWith("SWEEP_ESCALATION", StringComparison.Ordinal));
    }

    [Xunit.Fact]
    public void ChangedEvidenceCreatesNewNotificationState()
    {
        var dbPath = NewDatabasePath();
        var options = new ReconcileSweepOptions(
            new HashSet<string>(StringComparer.Ordinal),
            3,
            TimeSpan.FromMinutes(5));
        var firstBlocker = NewAcceptanceBlocker("evidence one");
        var secondBlocker = firstBlocker with { Evidence = "evidence two" };
        var coordinator = NewCoordinator(dbPath, options, firstBlocker.Remedy.GateArtifact!.CandidateBranchSha, () => { });

        var first = coordinator.Process(Sweep(firstBlocker));
        var repeated = coordinator.Process(Sweep(firstBlocker));
        var changed = coordinator.Process(Sweep(secondBlocker));

        Xunit.Assert.Contains(first.Events, line => line.StartsWith("SWEEP_BLOCKER", StringComparison.Ordinal));
        Xunit.Assert.Empty(repeated.Events);
        Xunit.Assert.Contains(changed.Events, line => line.StartsWith("SWEEP_BLOCKER", StringComparison.Ordinal));
    }

    [Xunit.Fact]
    public void BranchShaMismatchDefaultDeniesAutoRemediation()
    {
        var dbPath = NewDatabasePath();
        var calls = 0;
        var blocker = NewAcceptanceBlocker("branch changed");
        var outcome = NewCoordinator(dbPath, ReconcileSweepOptions.Default, "different-sha", () => calls++)
            .Process(Sweep(blocker));

        Xunit.Assert.Equal(0, calls);
        Xunit.Assert.Contains(outcome.Events, line => line.Contains("reason=not-auto-runnable", StringComparison.Ordinal));
    }

    [Xunit.Fact]
    public void AcceptanceLeaseSerializesManualAndAutomaticEntryPoints()
    {
        var store = new ReconcileSweepRemediationStore(SetUpStateDatabase(NewDatabasePath()));
        using var first = store.TryAcquireAcceptanceLease("goal-1", "owner-1", TimeSpan.FromMinutes(30));
        var overlapping = store.TryAcquireAcceptanceLease("goal-1", "owner-2", TimeSpan.FromMinutes(30));
        var observed = store.TryGetAcceptanceLease("goal-1", TimeSpan.FromMinutes(30));

        Xunit.Assert.NotNull(first);
        Xunit.Assert.Null(overlapping);
        Xunit.Assert.NotNull(observed);
        Xunit.Assert.Equal("owner-1", observed.Owner);
        Xunit.Assert.Equal(observed.AcquiredAtUtc.AddMinutes(30), observed.ExpiresAtUtc);
        first.Dispose();
        using var afterRelease = store.TryAcquireAcceptanceLease("goal-1", "owner-2", TimeSpan.FromMinutes(30));
        Xunit.Assert.NotNull(afterRelease);
    }

    [Xunit.Theory]
    [Xunit.InlineData("goal-evidence:v1:conductor:workspace-create:42:held-instance")]
    [Xunit.InlineData("goal-evidence:v1:conductor:dispatch:42:held-instance")]
    [Xunit.InlineData("goal-evidence:v1:conductor:dispatch-start:42:held-instance")]
    [Xunit.InlineData("goal-evidence:v1:conductor:developer-branch-integration:42:held-instance")]
    [Xunit.InlineData("goal-evidence:v1:conductor:future-operation:42:held-instance")]
    [Xunit.InlineData("goal-evidence:v1:malformed")]
    public void JournalBackedGoalEvidenceOwnersAreNeverReclaimedByAgeAlone(string heldOwner)
    {
        var dbPath = NewDatabasePath();
        var store = new ReconcileSweepRemediationStore(SetUpStateDatabase(dbPath));
        const string contender = "goal-evidence:v1:conductor:developer-branch-integration:42:new-instance";
        Xunit.Assert.True(store.TryClaimAcceptanceLease("goal-1", heldOwner, TimeSpan.FromMinutes(30)));
        using (var connection = new SqliteConnection($"Data Source={AcceptanceLeaseCoordinationStore.PathFor(dbPath)};Mode=ReadWrite;Pooling=False"))
        {
            connection.Open();
            using var age = connection.CreateCommand();
            age.CommandText = "UPDATE acceptance_lease_shadow SET acquired_at = $at WHERE goal_id = $goal";
            age.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.AddHours(-1).ToString("O"));
            age.Parameters.AddWithValue("$goal", "goal-1");
            age.ExecuteNonQuery();
        }

        var acquired = store.TryClaimAcceptanceLease("goal-1", contender, TimeSpan.FromMinutes(30));

        Xunit.Assert.False(acquired);
        Xunit.Assert.Equal(heldOwner, store.TryGetAcceptanceLeaseOwner("goal-1"));
    }

    [Xunit.Theory]
    [Xunit.InlineData("legacy-owner")]
    [Xunit.InlineData("goal-replace:operator:42")]
    [Xunit.InlineData("reconcile-sweep:conductor:42")]
    [Xunit.InlineData("goal-evidence:conductor:developer-branch-integration:32972:a3b675d01a2349aaa8aee97aff86f334")]
    [Xunit.InlineData("goal-evidence:malformed")]
    [Xunit.InlineData("GOAL-EVIDENCE:conductor:workspace-create:42:held-instance")]
    public void LegacyAndUnrelatedOwnersRemainEligibleForAgeReclamation(string heldOwner)
    {
        var dbPath = NewDatabasePath();
        var store = new ReconcileSweepRemediationStore(SetUpStateDatabase(dbPath));
        const string contender = "goal-evidence:v1:conductor:developer-branch-integration:42:new-instance";
        Xunit.Assert.True(store.TryClaimAcceptanceLease("goal-1", heldOwner, TimeSpan.FromMinutes(30)));
        using (var connection = new SqliteConnection($"Data Source={AcceptanceLeaseCoordinationStore.PathFor(dbPath)};Mode=ReadWrite;Pooling=False"))
        {
            connection.Open();
            using var age = connection.CreateCommand();
            age.CommandText = "UPDATE acceptance_lease_shadow SET acquired_at = $at WHERE goal_id = $goal";
            age.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.AddHours(-1).ToString("O"));
            age.Parameters.AddWithValue("$goal", "goal-1");
            age.ExecuteNonQuery();
        }

        var acquired = store.TryClaimAcceptanceLease("goal-1", contender, TimeSpan.FromMinutes(30));

        Xunit.Assert.True(acquired);
        Xunit.Assert.Equal(contender, store.TryGetAcceptanceLeaseOwner("goal-1"));
    }

    [Xunit.Fact]
    public void AcceptanceLeaseReplacementIsAtomicAndExpectedOwnerQualified()
    {
        var store = new ReconcileSweepRemediationStore(SetUpStateDatabase(NewDatabasePath()));
        Xunit.Assert.True(store.TryClaimAcceptanceLease("goal-1", "owner-1", TimeSpan.FromMinutes(30)));

        Xunit.Assert.False(store.TryReplaceAcceptanceLease("goal-1", "foreign-owner", "owner-2"));
        Xunit.Assert.Equal("owner-1", store.TryGetAcceptanceLeaseOwner("goal-1"));
        Xunit.Assert.True(store.TryReplaceAcceptanceLease("goal-1", "owner-1", "owner-2"));
        Xunit.Assert.Equal("owner-2", store.TryGetAcceptanceLeaseOwner("goal-1"));
    }

    [Xunit.Fact]
    public void HeldAcceptanceLeaseRenewsBeyondItsOriginalStaleWindow()
    {
        var staleAfter = TimeSpan.FromMinutes(30);
        var clock = new ImmediateLeaseRenewalTimeProvider(
            new DateTimeOffset(2026, 9, 3, 12, 0, 0, TimeSpan.Zero));
        var store = new ReconcileSweepRemediationStore(
            SetUpStateDatabase(NewDatabasePath()),
            busyTimeoutSeconds: 5,
            busyRetryDelay: null,
            writeTelemetryOptions: null,
            timeProvider: clock);

        using var held = store.TryAcquireAcceptanceLease("goal-renew", "owner-1", staleAfter);
        var renewed = store.TryGetAcceptanceLease("goal-renew", staleAfter);
        clock.Advance(TimeSpan.FromMinutes(23));
        var overlapping = store.TryAcquireAcceptanceLease("goal-renew", "owner-2", staleAfter);

        Xunit.Assert.NotNull(held);
        Xunit.Assert.Equal(TimeSpan.FromMinutes(7.5), clock.DueTime);
        Xunit.Assert.Equal(clock.DueTime, clock.Period);
        Xunit.Assert.NotNull(renewed);
        Xunit.Assert.Equal(
            new DateTimeOffset(2026, 9, 3, 12, 7, 30, TimeSpan.Zero),
            renewed.AcquiredAtUtc);
        Xunit.Assert.Null(overlapping);

        held.Dispose();
        using var afterRelease = store.TryAcquireAcceptanceLease("goal-renew", "owner-2", staleAfter);
        Xunit.Assert.NotNull(afterRelease);
    }

    [Xunit.Fact]
    public void StoreAndReleasedAcceptanceLeaseDoNotRetainDatabaseFileHandles()
    {
        var dbPath = NewDatabasePath();
        var store = new ReconcileSweepRemediationStore(SetUpStateDatabase(dbPath));

        using (var lease = store.TryAcquireAcceptanceLease(
                   "goal-1",
                   "owner-1",
                   TimeSpan.FromMinutes(30)))
        {
            Xunit.Assert.NotNull(lease);
        }

        Directory.Delete(Path.GetDirectoryName(dbPath)!, recursive: true);
        Xunit.Assert.False(Directory.Exists(Path.GetDirectoryName(dbPath)));
    }

    [Xunit.Fact]
    public void AcceptanceLeaseReleaseFailureIsNonDispositiveAndPreservesLease()
    {
        var dbPath = NewDatabasePath();
        var diagnosticsPath = Path.Combine(Path.GetDirectoryName(dbPath)!, "release-failures.jsonl");
        var store = new ReconcileSweepRemediationStore(
            SetUpStateDatabase(dbPath),
            busyTimeoutSeconds: 0,
            busyRetryDelay: null,
            writeTelemetryOptions: new SqliteWriteTelemetryOptions
            {
                DiagnosticsPath = diagnosticsPath,
                MirrorToConductEventStream = false,
                MaxBusyRetries = 2
            });
        var lease = store.TryAcquireAcceptanceLease("goal-1", "owner-1", TimeSpan.FromMinutes(30));
        Xunit.Assert.NotNull(lease);
        using (var connection = new SqliteConnection($"Data Source={AcceptanceLeaseCoordinationStore.PathFor(dbPath)};Mode=ReadWrite;Pooling=False"))
        {
            connection.Open();
            using var trigger = connection.CreateCommand();
            trigger.CommandText = """
                CREATE TRIGGER reject_acceptance_lease_release
                BEFORE DELETE ON acceptance_lease_shadow
                BEGIN
                    SELECT RAISE(ABORT, 'injected non-transient release failure');
                END;
                """;
            trigger.ExecuteNonQuery();
        }

        var exception = Xunit.Record.Exception(lease!.Dispose);

        Xunit.Assert.Null(exception);
        Xunit.Assert.Equal("owner-1", store.TryGetAcceptanceLeaseOwner("goal-1"));
        var receipt = ReadLastReceipt(diagnosticsPath);
        Xunit.Assert.Equal("sqlite-state-write-failure", receipt["eventType"]?.GetValue<string>());
        Xunit.Assert.Equal(Path.GetFullPath(dbPath), receipt["stateDbPath"]?.GetValue<string>());
        Xunit.Assert.Equal("reconcile-acceptance-lease-release", receipt["operation"]?.GetValue<string>());
        Xunit.Assert.Equal("goal-1", receipt["goalId"]?.GetValue<string>());
        Xunit.Assert.Equal("owner-1", receipt["owner"]?.GetValue<string>());
        Xunit.Assert.Equal(19, receipt["sqliteErrorCode"]?.GetValue<int>());
        Xunit.Assert.Equal(1811, receipt["sqliteExtendedErrorCode"]?.GetValue<int>());
        Xunit.Assert.Equal(1, receipt["attemptCount"]?.GetValue<int>());
        Xunit.Assert.Equal("lease-preserved-non-transient", receipt["disposition"]?.GetValue<string>());
    }

    [Xunit.Fact]
    public async Task AcceptanceLeaseBusyReleaseRetriesLockAcquisitionThenDeletesOnlyItsOwner()
    {
        var dbPath = NewDatabasePath();
        using var retryObserved = new ManualResetEventSlim(false);
        var permitRetry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryCount = 0;
        var store = new ReconcileSweepRemediationStore(
            SetUpStateDatabase(dbPath),
            busyTimeoutSeconds: 1,
            busyRetryDelay: (_, _, cancellationToken) =>
            {
                Interlocked.Increment(ref retryCount);
                retryObserved.Set();
                return permitRetry.Task.WaitAsync(cancellationToken);
            },
            writeTelemetryOptions: new SqliteWriteTelemetryOptions
            {
                MirrorToConductEventStream = false,
                MaxBusyRetries = 3,
                BusyRetryBudget = TimeSpan.FromSeconds(5)
            });
        var lease = store.TryAcquireAcceptanceLease("goal-1", "owner-1", TimeSpan.FromMinutes(30));
        Xunit.Assert.NotNull(lease);
        using var otherGoal = store.TryAcquireAcceptanceLease("goal-2", "owner-2", TimeSpan.FromMinutes(30));
        Xunit.Assert.NotNull(otherGoal);
        using var lockHeld = new ManualResetEventSlim(false);
        using var releaseLock = new ManualResetEventSlim(false);
        var lockTask = HoldWriteLock(AcceptanceLeaseCoordinationStore.PathFor(dbPath), lockHeld, releaseLock);
        Xunit.Assert.True(lockHeld.Wait(TimeSpan.FromSeconds(5)));

        var disposal = Task.Factory.StartNew(
            lease!.Dispose,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        Xunit.Assert.True(retryObserved.Wait(TimeSpan.FromSeconds(5)));
        releaseLock.Set();
        await lockTask;
        permitRetry.SetResult();
        await disposal;

        Xunit.Assert.Equal(1, retryCount);
        Xunit.Assert.Null(store.TryGetAcceptanceLeaseOwner("goal-1"));
        Xunit.Assert.Equal("owner-2", store.TryGetAcceptanceLeaseOwner("goal-2"));
        lease.Dispose();
        Xunit.Assert.Equal(1, retryCount);

        using var current = store.TryAcquireAcceptanceLease("goal-1", "owner-2", TimeSpan.FromMinutes(30));
        Xunit.Assert.NotNull(current);
        store.ReleaseAcceptanceLease("goal-1", "foreign-owner");
        Xunit.Assert.Equal("owner-2", store.TryGetAcceptanceLeaseOwner("goal-1"));
    }

    [Xunit.Fact]
    public async Task AcceptanceLeaseBusyReleaseExhaustionIsTypedAndPreservesLease()
    {
        var dbPath = NewDatabasePath();
        var diagnosticsPath = Path.Combine(Path.GetDirectoryName(dbPath)!, "release-failures.jsonl");
        var store = new ReconcileSweepRemediationStore(
            SetUpStateDatabase(dbPath),
            busyTimeoutSeconds: 1,
            busyRetryDelay: (_, _, _) => Task.CompletedTask,
            writeTelemetryOptions: new SqliteWriteTelemetryOptions
            {
                DiagnosticsPath = diagnosticsPath,
                MirrorToConductEventStream = false,
                MaxBusyRetries = 2,
                BusyRetryBudget = TimeSpan.FromSeconds(5)
            });
        var lease = store.TryAcquireAcceptanceLease("goal-busy", "owner-busy", TimeSpan.FromMinutes(30));
        Xunit.Assert.NotNull(lease);
        using var lockHeld = new ManualResetEventSlim(false);
        using var releaseLock = new ManualResetEventSlim(false);
        var lockTask = HoldWriteLock(AcceptanceLeaseCoordinationStore.PathFor(dbPath), lockHeld, releaseLock);
        Xunit.Assert.True(lockHeld.Wait(TimeSpan.FromSeconds(5)));

        var exception = Xunit.Record.Exception(lease!.Dispose);
        releaseLock.Set();
        await lockTask;

        Xunit.Assert.Null(exception);
        Xunit.Assert.Equal("owner-busy", store.TryGetAcceptanceLeaseOwner("goal-busy"));
        var receipt = ReadLastReceipt(diagnosticsPath);
        Xunit.Assert.Equal("sqlite-state-write-failure", receipt["eventType"]?.GetValue<string>());
        Xunit.Assert.Equal(Path.GetFullPath(dbPath), receipt["stateDbPath"]?.GetValue<string>());
        Xunit.Assert.Equal("reconcile-acceptance-lease-release", receipt["operation"]?.GetValue<string>());
        Xunit.Assert.Equal("goal-busy", receipt["goalId"]?.GetValue<string>());
        Xunit.Assert.Equal("owner-busy", receipt["owner"]?.GetValue<string>());
        Xunit.Assert.Contains(receipt["sqliteErrorCode"]!.GetValue<int>(), new[] { 5, 6 });
        Xunit.Assert.Contains(receipt["sqliteExtendedErrorCode"]!.GetValue<int>(), new[] { 5, 6 });
        Xunit.Assert.Equal(2, receipt["attemptCount"]?.GetValue<int>());
        Xunit.Assert.Equal("lease-preserved-busy-exhausted", receipt["disposition"]?.GetValue<string>());
    }

    [Xunit.Fact]
    public void ConfigurationAllowsExplicitEmptyAllowlist()
    {
        var values = new Dictionary<string, string?>
        {
            ["MaximumAttempts"] = "2",
            ["HeartbeatInterval"] = "00:10:00"
        };

        var options = ReconcileSweepConfiguration.Read(values, allowlistConfigured: true);

        Xunit.Assert.Empty(options.AutoRemediationAllowlist);
        Xunit.Assert.Equal(2, options.MaximumAttempts);
        Xunit.Assert.Equal(TimeSpan.FromMinutes(10), options.HeartbeatInterval);
    }

    private static ReconcileSweepRemediationCoordinator NewCoordinator(
        string dbPath,
        ReconcileSweepOptions options,
        string currentSha,
        Action executed) =>
        new(
            new ReconcileSweepRemediationStore(SetUpStateDatabase(dbPath)),
            options,
            _ =>
            {
                executed();
                return new TerminalGoalRemedyExecutionResult(0, "ok");
            },
            _ => currentSha);

    private static TerminalGoalSweepBlocker NewAcceptanceBlocker(string evidence)
    {
        var goalId = GoalId.New();
        return new TerminalGoalSweepBlocker(
            "completed-branch-unmerged",
            evidence,
            TerminalGoalRemedy.Acceptance(
                goalId,
                goalId.Value[..8],
                new TerminalGoalGateArtifact("gate-1", "candidate-sha", "gate-passed")));
    }

    private static TerminalGoalSweepResult Sweep(TerminalGoalSweepBlocker blocker) =>
        new([
            new TerminalGoalSweepGoalResult(
                blocker.Remedy.GoalId,
                blocker.Remedy.GoalPrefix,
                [],
                [blocker])
        ]);

    private static string NewDatabasePath()
    {
        var root = Path.Combine(Path.GetTempPath(), "mcg-reconcile-sweep-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return Path.Combine(root, "state.db");
    }

    private static Task HoldWriteLock(
        string dbPath,
        ManualResetEventSlim lockHeld,
        ManualResetEventSlim releaseLock) =>
        Task.Factory.StartNew(() =>
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
                DefaultTimeout = 0
            }.ToString());
            connection.Open();
            using var begin = connection.CreateCommand();
            begin.CommandText = "BEGIN IMMEDIATE";
            begin.ExecuteNonQuery();
            lockHeld.Set();
            Xunit.Assert.True(releaseLock.Wait(TimeSpan.FromSeconds(30)));
            using var rollback = connection.CreateCommand();
            rollback.CommandText = "ROLLBACK";
            rollback.ExecuteNonQuery();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static JsonObject ReadLastReceipt(string path) =>
        JsonNode.Parse(File.ReadLines(path).Last())!.AsObject();

    private sealed class ImmediateLeaseRenewalTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;

        public TimeSpan DueTime { get; private set; }

        public TimeSpan Period { get; private set; }

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan duration) => _utcNow += duration;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            DueTime = dueTime;
            Period = period;
            Advance(dueTime);
            callback(state);
            return InertTimer.Instance;
        }

        private sealed class InertTimer : ITimer
        {
            public static InertTimer Instance { get; } = new();

            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
