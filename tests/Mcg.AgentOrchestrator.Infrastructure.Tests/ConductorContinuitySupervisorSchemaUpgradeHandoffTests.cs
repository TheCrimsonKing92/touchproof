using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: every database, WAL, lock and log belongs to this fixture's unique temp root.
// Process boundaries and activation deadlines are explicit seams; no real child is launched.
public sealed class ConductorContinuitySupervisorSchemaUpgradeHandoffTests
{
    private const string DetachLog =
        "LOOP_RELAUNCH_DRAIN active=1 liveGates=0\nLOOP_RELAUNCH_DETACH active=1\nLOOP_RELAUNCH_REBUILD active=0";
    private const string StateStore = "state-migrations";
    private const string ExpandLine = "state-schema-compatibility=Expand";
    private const string BreakingLine = "state-schema-compatibility=Breaking";

    [Xunit.Fact]
    public async Task ForwardPlan_BacksUpBeforeSetupThenChecksAndLaunches()
    {
        using var fixture = new Fixture();
        // Keep WAL content uncheckpointed, so a main-file copy cannot satisfy the backup assertion.
        using var writer = fixture.Open("a");
        using (var command = writer.CreateCommand())
        {
            command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; CREATE TABLE wal_payload(value TEXT); INSERT INTO wal_payload VALUES ('before-upgrade')";
            command.ExecuteNonQuery();
        }

        Assert.Equal(0, await fixture.RunAsync());

        var backup = fixture.BackupFile("a");
        Assert.True(File.Exists(backup));
        using var saved = Fixture.OpenPath(backup);
        Assert.Equal(2, StoreSchemaVersions.Read(saved, "a"));
        using var read = saved.CreateCommand();
        read.CommandText = "SELECT value FROM wal_payload";
        Assert.Equal("before-upgrade", read.ExecuteScalar());
        Assert.Equal(2, fixture.Version("a"));
        Assert.Equal(new[] { "plan", "setup", "plan", "self-check", "successor-launch" },
            fixture.Steps.Where(s => s is "plan" or "setup" or "self-check" or "successor-launch"));
        Assert.True(fixture.Steps.FindIndex(s => s.StartsWith("LOOP_HANDOFF_SCHEMA_UPGRADE ", StringComparison.Ordinal) &&
            s.Contains("result=applied", StringComparison.Ordinal)) < fixture.Steps.IndexOf("successor-launch"));
        Assert.Contains(fixture.Events, e => e.Contains("LOOP_HANDOFF_SCHEMA_UPGRADE stores=a:1->2", StringComparison.Ordinal) && e.Contains("result=applied", StringComparison.Ordinal));
        Assert.Equal(new[] { "dotnet-fixture", fixture.SuccessorDll }, fixture.Host.Requests[1].CommandPrefix);
    }

    [Xunit.Fact]
    public void RehearsalSetup_ThrowingMigrationLeavesLiveVersionUnchanged()
    {
        const string failure = "fixture pending migration refused the copy";
        var migrationCalls = 0;
        using var fixture = new Fixture
        {
            RehearsalSetup = path =>
            {
                var nextStep = StateDbMigrations.Plan(path).RequiredVersion + 1;
                StateDbMigrations.EnsureUpToDate(path, null, null,
                    [new(nextStep, "fixture-throwing-step", StateSchemaCompatibility.Breaking("fixture"), _ =>
                    {
                        migrationCalls++;
                        throw new InvalidOperationException(failure);
                    })]);
            }
        };
        var livePath = Path.Combine(fixture.StateDirectory, "a.db");
        StateDbMigrations.EnsureUpToDate(livePath);
        var priorVersion = StateDbMigrations.Plan(livePath).RecordedVersion;
        Assert.NotNull(priorVersion);

        var outcome = fixture.ExecuteUpgrade();

        Assert.True(outcome.Failed);
        Assert.Equal("rehearsal", outcome.Reason);
        Assert.Equal(fixture.BackupDirectory, outcome.BackupDirectory);
        Assert.Contains(failure, outcome.Detail);
        Assert.Equal(1, migrationCalls);
        Assert.Equal(priorVersion, StateDbMigrations.Plan(livePath).RecordedVersion);
        Assert.Equal(priorVersion, StateDbMigrations.Plan(fixture.BackupFile("a")).RecordedVersion);
        Assert.False(outcome.SetupStarted);
        Assert.Equal(0, fixture.SetupCalls);
        Assert.DoesNotContain("rehearsal-self-check", fixture.Steps);
    }

    [Xunit.Fact]
    public void RehearsalSelfCheckFailure_LeavesSuccessfulSetupOnCopyOnly()
    {
        using var fixture = new Fixture { FailRehearsalSelfCheck = true };

        var outcome = fixture.ExecuteUpgrade();

        Assert.True(outcome.Failed);
        Assert.Equal("rehearsal", outcome.Reason);
        Assert.Equal(fixture.BackupDirectory, outcome.BackupDirectory);
        Assert.Contains("stage=self-check", outcome.Detail);
        Assert.Contains("LOOP_SELF_CHECK_FAILED", outcome.Detail);
        Assert.Contains("checking rehearsed state", outcome.Detail);
        using var copy = Fixture.OpenPath(fixture.BackupFile("a"));
        Assert.Equal(2, StoreSchemaVersions.Read(copy, "a"));
        Assert.Equal(1, fixture.Version("a"));
        Assert.False(outcome.SetupStarted);
        Assert.Equal(0, fixture.SetupCalls);
    }

    [Xunit.Fact]
    public async Task RehearsalFailure_RetainsCompatibleRuntimeWithoutEscalation()
    {
        using var fixture = new Fixture { FailRehearsalSelfCheck = true };

        Assert.Equal(0, await fixture.RunAsync());

        var failure = Assert.Single(fixture.Events, line => line.StartsWith("LOOP_HANDOFF_FAILED ", StringComparison.Ordinal));
        Assert.Contains("phase=schema-upgrade reason=rehearsal", failure, StringComparison.Ordinal);
        Assert.Contains("LOOP_SELF_CHECK_FAILED", failure, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Events, line =>
            line.Contains("SUPERVISOR_ESCALATED reason=schema-upgrade-incomplete", StringComparison.Ordinal));
        Assert.Equal(2, fixture.Host.Requests.Count);
        Assert.Null(fixture.Host.Requests[1].CommandPrefix);
        Assert.Equal(0, fixture.SetupCalls);
        Assert.Equal(1, fixture.Version("a"));
    }

    [Xunit.Fact]
    public async Task RehearsalFailure_RecordCarriesStagedTargetCommit()
    {
        using var fixture = new Fixture { FailRehearsalSelfCheck = true };

        Assert.Equal(0, await fixture.RunAsync());

        var failure = Assert.Single(fixture.Events, line =>
            line.StartsWith("LOOP_HANDOFF_FAILED ", StringComparison.Ordinal));
        Assert.Contains("phase=schema-upgrade reason=rehearsal", failure, StringComparison.Ordinal);
        var sections = failure.Split(" detail=", 2, StringSplitOptions.None);
        Assert.Equal(2, sections.Length);
        var targetCommit = Assert.Single(sections[0].Split(' '), field =>
            field.StartsWith("targetCommit=", StringComparison.Ordinal));
        Assert.Equal("targetCommit=commit-b", targetCommit);
    }

    [Xunit.Fact]
    public void RehearsalPasses_RunsLiveSetupOnceAfterBothStages()
    {
        using var fixture = new Fixture();

        var outcome = fixture.ExecuteUpgrade();

        Assert.True(outcome.Applied);
        Assert.Equal("applied", outcome.Reason);
        Assert.Equal(1, fixture.SetupCalls);
        Assert.Equal(2, fixture.Version("a"));
        Assert.Equal(new[] { "plan", "rehearsal-setup", "rehearsal-self-check", "setup", "plan" }, fixture.Steps);
    }

    [Xunit.Theory]
    [Xunit.InlineData("setup")]
    [Xunit.InlineData("self-check")]
    public void RehearsalUnconfirmedTermination_BlocksLiveSetup(string stage)
    {
        using var fixture = new Fixture { UnconfirmedRehearsalStage = stage };

        var outcome = fixture.ExecuteUpgrade();

        Assert.True(outcome.Failed);
        Assert.Equal("rehearsal", outcome.Reason);
        Assert.Contains($"stage={stage} exit=0", outcome.Detail);
        Assert.Contains("terminationConfirmed=False", outcome.Detail);
        Assert.Contains("fixture rehearsal termination unconfirmed", outcome.Detail);
        Assert.True(outcome.TerminationConfirmed); // No live setup child was started.
        Assert.False(outcome.SetupStarted);
        Assert.Equal(0, fixture.SetupCalls);
        Assert.Equal(1, fixture.Version("a"));
        Assert.Equal($"rehearsal-{stage}", fixture.Steps[^1]);
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public async Task HeldLockOrLiveChild_RefusesSetupAndRetainsBuild(bool childStillAlive)
    {
        using var fixture = new Fixture(stateMigration: true)
        {
            PreviousChildExited = !childStillAlive,
            PlanCompatibility = "17:expand",
            Classification = ExpandLine,
            DrainLog = DetachLog
        };
        using var heldLock = childStillAlive ? null : ConductorLoopLease.Acquire(fixture.StateDirectory);
        Assert.Equal(0, await fixture.RunAsync());
        Assert.Equal(0, fixture.SetupCalls);
        Assert.Contains(fixture.Events, e => e.Contains("phase=schema-upgrade reason=quiescence", StringComparison.Ordinal));
        Assert.Equal(2, fixture.Host.Requests.Count);
        Assert.Null(fixture.Host.Requests[1].CommandPrefix);
        Assert.False(Directory.Exists(Path.Combine(fixture.StateDirectory, "backups")));
    }

    [Xunit.Fact]
    public async Task DetachedWorkers_RefusesSetupDespiteRebuild()
    {
        using var fixture = new Fixture
        {
            DrainLog = DetachLog
        };
        Assert.Equal(0, await fixture.RunAsync());
        Assert.Equal(0, fixture.SetupCalls);
        Assert.Contains(fixture.Events, e => e.Contains("phase=schema-upgrade reason=detached-workers", StringComparison.Ordinal));
        Assert.Null(fixture.Host.Requests[1].CommandPrefix);
    }

    [Xunit.Fact]
    public async Task DetachedWorkers_State16To17_BacksUpAppliesAndReplans()
    {
        using var fixture = new Fixture(twoStores: true, stateMigration: true)
        {
            DrainLog = DetachLog,
            PlanCompatibility = "17:expand",
            Classification = ExpandLine
        };
        fixture.SetVersion("b", fixture.RequiredVersion);

        Assert.Equal(0, await fixture.RunAsync());

        Assert.Equal(1, fixture.SetupCalls);
        Assert.Equal(17, fixture.Version(StateStore));
        using var backup = Fixture.OpenPath(fixture.BackupFile(StateStore));
        Assert.Equal(17, StoreSchemaVersions.Read(backup, StateStore));
        Assert.False(File.Exists(fixture.BackupFile("b")));
        Assert.Equal(new[] { "plan", "setup", "plan" }, fixture.Steps.Where(step => step is "plan" or "setup"));
        Assert.Equal(new[] { "current", "current" }, fixture.PlanActions[^1]);
        var upgrade = Assert.Single(fixture.Events, line => line.StartsWith("LOOP_HANDOFF_SCHEMA_UPGRADE ", StringComparison.Ordinal));
        Assert.Contains("stores=state-migrations:16->17 compatibility=expand breaking_steps=none backup=", upgrade, StringComparison.Ordinal);
        Assert.EndsWith("result=applied", upgrade, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Events, line => line.StartsWith("LOOP_HANDOFF_FAILED ", StringComparison.Ordinal) ||
            line.Contains("reason=detached-workers", StringComparison.Ordinal));
    }

    [Xunit.Theory]
    [Xunit.InlineData(BreakingLine, "17:breaking", false)]
    [Xunit.InlineData(null, "17:expand", false)]
    [Xunit.InlineData("state-schema-compatibility=expand", "17:expand", false)]
    [Xunit.InlineData("state-schema-compatibility= Expand", "17:expand", false)]
    [Xunit.InlineData("state-schema-compatibility=Unknown", "17:expand", false)]
    [Xunit.InlineData("state-schema-compatibility Expand", "17:expand", false)]
    [Xunit.InlineData(" " + ExpandLine, "17:expand", false)]
    [Xunit.InlineData(ExpandLine + "\n" + ExpandLine, "17:expand", false)]
    [Xunit.InlineData(ExpandLine + "\n" + BreakingLine, "17:expand", false)]
    [Xunit.InlineData(ExpandLine, "17:breaking", false)]
    [Xunit.InlineData(ExpandLine, "17:expand", true)]
    public async Task DetachedWorkers_WithoutProvenStateOnlyExpand_RefusesSetup(
        string? classification, string stepCompatibility, bool mixedStores)
    {
        using var fixture = new Fixture(twoStores: mixedStores, stateMigration: true)
        {
            DrainLog = DetachLog,
            PlanCompatibility = stepCompatibility,
            Classification = classification
        };
        Assert.Equal(0, await fixture.RunAsync());

        Assert.Equal(0, fixture.SetupCalls);
        Assert.False(Directory.Exists(Path.Combine(fixture.StateDirectory, "backups")));
        Assert.Contains(fixture.Events, e => e.Contains("phase=schema-upgrade reason=detached-workers", StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.Events, e => e.StartsWith("LOOP_HANDOFF_SCHEMA_PLAN_UNAVAILABLE ", StringComparison.Ordinal));
    }

    [Xunit.Theory]
    [Xunit.InlineData("2:breaking", 2, "breaking", "a:2")]
    [Xunit.InlineData("2:breaking,3:expand,4:breaking", 4, "breaking", "a:2,a:4")]
    [Xunit.InlineData(null, 2, "unknown", "unknown")]
    [Xunit.InlineData("2:unknown", 2, "unknown", "unknown")]
    [Xunit.InlineData("2:future-class", 2, "unknown", "unknown")]
    [Xunit.InlineData("3:expand", 2, "unknown", "unknown")]
    [Xunit.InlineData("2:expand", 3, "unknown", "unknown")]
    [Xunit.InlineData("2:breaking,3:unknown", 3, "unknown", "unknown")]
    public async Task DetachedWorkers_NonAdditivePlan_RefusesAndRecordsCompatibility(
        string? planCompatibility, int requiredVersion, string compatibility, string breakingSteps)
    {
        using var fixture = new Fixture
        {
            DrainLog = DetachLog,
            PlanCompatibility = planCompatibility,
            RequiredVersion = requiredVersion
        };
        Assert.Equal(0, await fixture.RunAsync());

        Assert.Equal(0, fixture.SetupCalls);
        Assert.False(Directory.Exists(Path.Combine(fixture.StateDirectory, "backups")));
        var fields = $"stores=a:1->{requiredVersion} compatibility={compatibility} breaking_steps={breakingSteps}";
        var upgrade = Assert.Single(fixture.Events, line => line.StartsWith("LOOP_HANDOFF_SCHEMA_UPGRADE ", StringComparison.Ordinal));
        Assert.Contains($"{fields} backup=none attempt=1 path=failed-before-setup result=failed", upgrade, StringComparison.Ordinal);
        var failure = Assert.Single(fixture.Events, line => line.StartsWith("LOOP_HANDOFF_FAILED ", StringComparison.Ordinal));
        Assert.Contains($"phase=schema-upgrade reason=detached-workers {fields} completed=", failure, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public async Task UnchangedPlan_RecordsUnchangedSchemaEventWithAttemptAndPath()
    {
        using var fixture = new Fixture { RequiredVersion = 1 };

        Assert.Equal(0, await fixture.RunAsync());

        var upgrade = Assert.Single(fixture.Events, line => line.StartsWith("LOOP_HANDOFF_SCHEMA_UPGRADE ", StringComparison.Ordinal));
        Assert.Equal("LOOP_HANDOFF_SCHEMA_UPGRADE stores= compatibility=unknown breaking_steps=unknown backup=none attempt=1 path=unchanged result=unchanged",
            upgrade);
    }

    [Xunit.Fact]
    public async Task AppliedOnline_RecordsOnlinePathWithAttempt()
    {
        using var fixture = new Fixture(stateMigration: true)
        {
            DrainLog = DetachLog,
            PlanCompatibility = "17:expand",
            Classification = ExpandLine
        };

        Assert.Equal(0, await fixture.RunAsync());

        var upgrade = Assert.Single(fixture.Events, line => line.StartsWith("LOOP_HANDOFF_SCHEMA_UPGRADE ", StringComparison.Ordinal));
        Assert.Equal($"LOOP_HANDOFF_SCHEMA_UPGRADE stores=state-migrations:16->17 compatibility=expand breaking_steps=none backup={fixture.BackupDirectory} attempt=1 path=online result=applied",
            upgrade);
        Assert.Single(fixture.Events, line => line.StartsWith("LOOP_HANDOFF_SCHEMA_UPGRADE_ONLINE ", StringComparison.Ordinal));
    }

    [Xunit.Fact]
    public async Task AppliedQuiesced_RecordsQuiescedPathWithAttempt()
    {
        using var fixture = new Fixture();

        Assert.Equal(0, await fixture.RunAsync());

        var upgrade = Assert.Single(fixture.Events, line => line.StartsWith("LOOP_HANDOFF_SCHEMA_UPGRADE ", StringComparison.Ordinal));
        Assert.Equal($"LOOP_HANDOFF_SCHEMA_UPGRADE stores=a:1->2 compatibility=unknown breaking_steps=unknown backup={fixture.BackupDirectory} attempt=1 path=quiesced result=applied",
            upgrade);
        Assert.DoesNotContain(fixture.Events, line => line.StartsWith("LOOP_HANDOFF_SCHEMA_UPGRADE_ONLINE ", StringComparison.Ordinal));
    }

    [Xunit.Fact]
    public async Task FailedBeforeSetup_RecordsFailedBeforeSetupPathWithAttempt()
    {
        using var fixture = new Fixture { DrainLog = DetachLog, PlanCompatibility = "2:breaking" };

        Assert.Equal(0, await fixture.RunAsync());

        Assert.Equal(0, fixture.SetupCalls);
        var upgrade = Assert.Single(fixture.Events, line => line.StartsWith("LOOP_HANDOFF_SCHEMA_UPGRADE ", StringComparison.Ordinal));
        Assert.Equal("LOOP_HANDOFF_SCHEMA_UPGRADE stores=a:1->2 compatibility=breaking breaking_steps=a:2 backup=none attempt=1 path=failed-before-setup result=failed",
            upgrade);
    }

    [Xunit.Theory]
    [Xunit.InlineData(false, "quiesced")]
    [Xunit.InlineData(true, "online")]
    public async Task FailedAfterSetup_RecordsRouteTaken(bool online, string path)
    {
        using var fixture = new Fixture(stateMigration: online)
        {
            DrainLog = online ? DetachLog : "LOOP_RELAUNCH_DRAIN active=0 liveGates=0",
            PlanCompatibility = online ? "17:expand" : "2:breaking",
            Classification = online ? ExpandLine : null,
            IncompleteSetup = online,
            RacingOwner = !online
        };

        Assert.Equal(0, await fixture.RunAsync());

        Assert.Equal(1, fixture.SetupCalls);
        var upgrade = Assert.Single(fixture.Events, line => line.StartsWith("LOOP_HANDOFF_SCHEMA_UPGRADE ", StringComparison.Ordinal));
        Assert.EndsWith($" attempt=1 path={path} result=failed", upgrade, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Events, line => line.StartsWith("LOOP_HANDOFF_SCHEMA_UPGRADE_ONLINE ", StringComparison.Ordinal));
    }

    [Xunit.Fact]
    public async Task NewerStore_PreservesSelfCheckRefusalWithoutBackup()
    {
        using var fixture = new Fixture(twoStores: true);
        fixture.SetVersion("a", 3);
        Assert.Equal(0, await fixture.RunAsync());
        Assert.Equal(0, fixture.SetupCalls);
        Assert.False(Directory.Exists(Path.Combine(fixture.StateDirectory, "backups")));
        var upgrade = Assert.Single(fixture.Events, line => line.StartsWith("LOOP_HANDOFF_SCHEMA_UPGRADE ", StringComparison.Ordinal));
        Assert.EndsWith(" attempt=1 path=unchanged result=unchanged", upgrade, StringComparison.Ordinal);
        Assert.Contains(fixture.Events, e => e.Contains("phase=self-check", StringComparison.Ordinal) &&
            e.Contains("fixture existing newer-store refusal", StringComparison.Ordinal));
        Assert.Null(fixture.Host.Requests[1].CommandPrefix);
        Assert.Equal(1, fixture.Version("b"));
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public async Task PartialSetupFailure_ReportsProgressAndEscalatesWithoutFallback(bool throws)
    {
        using var fixture = new Fixture(twoStores: true) { PartialFailure = true, SetupThrows = throws };
        Assert.Equal(1, await fixture.RunAsync());
        Assert.Single(fixture.Host.Requests);
        Assert.Equal(2, fixture.Version("a"));
        Assert.Equal(1, fixture.Version("b"));
        var failure = Assert.Single(fixture.Events.Where(e => e.Contains("phase=schema-upgrade", StringComparison.Ordinal)));
        Assert.Contains("completed=a pending=b", failure);
        Assert.Contains("Setup stopped; completed: a; pending: b", failure);
        Assert.Contains(fixture.BackupDirectory, failure);
        Assert.Contains(fixture.Events, e => e.Contains("SUPERVISOR_ESCALATED reason=schema-upgrade-incomplete", StringComparison.Ordinal) &&
            e.Contains(fixture.BackupDirectory, StringComparison.Ordinal));
        foreach (var store in new[] { "a", "b" })
        {
            using var saved = Fixture.OpenPath(fixture.BackupFile(store));
            Assert.Equal(2, StoreSchemaVersions.Read(saved, store));
        }
        Assert.DoesNotContain("self-check", fixture.Steps);
    }

    [Xunit.Fact]
    public async Task CurrentPlan_MatchesExistingHandoffWithoutSetupOrBackup()
    {
        using var fixture = new Fixture { RequiredVersion = 1 };
        using var baseline = new Fixture { RequiredVersion = 1 };
        Assert.Equal(0, await fixture.RunAsync());
        Assert.Equal(0, await baseline.RunAsync(enableUpgrade: false));
        Assert.Equal(0, fixture.SetupCalls);
        Assert.False(Directory.Exists(Path.Combine(fixture.StateDirectory, "backups")));
        var upgrade = Assert.Single(fixture.Events, line => line.StartsWith("LOOP_HANDOFF_SCHEMA_UPGRADE ", StringComparison.Ordinal));
        Assert.EndsWith(" attempt=1 path=unchanged result=unchanged", upgrade, StringComparison.Ordinal);
        // Event paths are fixture-owned; compare event kinds and launch command selection.
        Assert.Equal(baseline.Events.Select(e => e.Split(' ')[0]),
            fixture.Events.Where(e => e != upgrade).Select(e => e.Split(' ')[0]));
        Assert.Equal(baseline.Host.Requests.Select(r => r.CommandPrefix is null), fixture.Host.Requests.Select(r => r.CommandPrefix is null));
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public async Task AppliedUpgrade_FailedActivationEscalatesWithoutRetainedLaunch(bool stall)
    {
        using var fixture = new Fixture(stateMigration: true)
        {
            Stall = stall,
            Crash = !stall,
            PlanCompatibility = "16:breaking,17:expand",
            Classification = BreakingLine
        };
        fixture.SetVersion(StateStore, 15);
        Assert.Equal(1, await fixture.RunAsync());
        Assert.Equal(2, fixture.Host.Requests.Count);
        Assert.Contains(fixture.Events, e => e.Contains("SUPERVISOR_ESCALATED reason=fallback-incompatible-after-upgrade", StringComparison.Ordinal) &&
            e.Contains("stores=state-migrations:15->17", StringComparison.Ordinal) && e.Contains(fixture.BackupDirectory, StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.Events, e => e.StartsWith("ACTIVATION_REVERTED ", StringComparison.Ordinal));
        Assert.Equal(stall ? 1 : 0, fixture.Deadlines);
    }

    [Xunit.Fact]
    public async Task OnlineExpand_FailedActivationRestoresRetainedRuntime()
    {
        using var fixture = new Fixture(stateMigration: true)
        {
            DrainLog = DetachLog,
            PlanCompatibility = "17:expand",
            Classification = ExpandLine,
            Crash = true,
            AllowRestore = true
        };

        Assert.Equal(0, await fixture.RunAsync());
        Assert.Equal(17, fixture.Version(StateStore));
        Assert.Contains(fixture.Events, line => line.StartsWith("LOOP_HANDOFF_SCHEMA_UPGRADE_ONLINE ", StringComparison.Ordinal) &&
            line.EndsWith("fallback=retained", StringComparison.Ordinal));
        Assert.Contains(fixture.Events, line => line.StartsWith("ACTIVATION_REVERTED ", StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.Events, line => line.Contains("fallback-incompatible-after-upgrade", StringComparison.Ordinal));
        Assert.Equal(3, fixture.Host.Requests.Count);
        Assert.Equal(new[] { "dotnet-fixture", fixture.SuccessorDll }, fixture.Host.Requests[1].CommandPrefix);
        Assert.Null(fixture.Host.Requests[2].CommandPrefix);
        Assert.Contains("restore-launch", fixture.Steps);
    }

    [Xunit.Fact]
    public async Task ReleasedProbe_SetupAcquiresOwnLeaseAndRacingOwnerRefuses()
    {
        using var fixture = new Fixture { RacingOwner = true };
        Assert.Equal(0, await fixture.RunAsync());
        Assert.Equal(1, fixture.SetupCalls);
        Assert.Contains(fixture.Events, e => e.Contains("phase=schema-upgrade reason=setup", StringComparison.Ordinal) &&
            e.Contains("Forward migration refused: active conductor pid", StringComparison.Ordinal));
        Assert.Null(fixture.Host.Requests[1].CommandPrefix);
        Assert.Equal(1, fixture.Version("a"));
    }

    [Xunit.Fact]
    public async Task BackupFailure_PreventsSetupAndRetainsCompatibleBuild()
    {
        using var fixture = new Fixture();
        File.WriteAllText(Path.Combine(fixture.StateDirectory, "backups"), "blocks directory creation");
        Assert.Equal(0, await fixture.RunAsync());
        Assert.Equal(0, fixture.SetupCalls);
        Assert.Contains(fixture.Events, e => e.Contains("phase=schema-upgrade reason=backup", StringComparison.Ordinal));
        Assert.Null(fixture.Host.Requests[1].CommandPrefix);
        Assert.Equal(1, fixture.Version("a"));
    }

    [Xunit.Fact]
    public async Task UnconfirmedSetupTermination_EscalatesEvenWhenStoresDidNotAdvance()
    {
        using var fixture = new Fixture { UnconfirmedSetup = true };
        Assert.Equal(1, await fixture.RunAsync());
        Assert.Single(fixture.Host.Requests);
        Assert.Equal(1, fixture.Steps.Count(s => s == "plan"));
        Assert.Equal(1, fixture.Version("a"));
        Assert.Contains(fixture.Events, e => e.Contains("SUPERVISOR_ESCALATED reason=schema-upgrade-incomplete", StringComparison.Ordinal));
    }

    [Xunit.Fact]
    public async Task LaunchThrowsAfterUpgrade_EscalatesBeforeRecordingReversion()
    {
        using var fixture = new Fixture { LaunchThrows = true };
        Assert.Equal(1, await fixture.RunAsync());
        Assert.Equal(2, fixture.Host.Requests.Count);
        Assert.Contains(fixture.Events, e => e.Contains("SUPERVISOR_ESCALATED reason=fallback-incompatible-after-upgrade", StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.Events, e => e.StartsWith("ACTIVATION_REVERTED ", StringComparison.Ordinal));
    }

    [Xunit.Fact]
    public async Task ReplanStillPending_EscalatesWithoutLaunchingSuccessor()
    {
        using var fixture = new Fixture(twoStores: true)
        {
            IncompleteSetup = true,
            PlanCompatibility = "2:expand"
        };
        Assert.Equal(1, await fixture.RunAsync());
        Assert.Single(fixture.Host.Requests);
        Assert.Equal(2, fixture.Steps.Count(s => s == "plan"));
        Assert.Contains(fixture.Events, e => e.Contains("phase=schema-upgrade reason=re-plan", StringComparison.Ordinal) &&
            e.Contains("stores=a:1->2,b:1->2 compatibility=expand breaking_steps=none", StringComparison.Ordinal) &&
            e.Contains("completed=a pending=b", StringComparison.Ordinal));
    }

    [Xunit.Fact]
    public async Task OnlineExpand_ReplanStillPending_RetainsRuntimeWithoutLaunchingSuccessor()
    {
        using var fixture = new Fixture(stateMigration: true)
        {
            IncompleteSetup = true,
            PlanCompatibility = "17:expand",
            Classification = ExpandLine,
            DrainLog = DetachLog
        };

        Assert.Equal(0, await fixture.RunAsync());
        Assert.Equal(1, fixture.SetupCalls);
        Assert.Equal(new[] { "plan", "setup", "plan" }, fixture.Steps.Where(step => step is "plan" or "setup"));
        Assert.Contains(fixture.Events, e => e.Contains("phase=schema-upgrade reason=re-plan", StringComparison.Ordinal) &&
            e.Contains("completed= pending=state-migrations", StringComparison.Ordinal));
        Assert.Equal(2, fixture.Host.Requests.Count);
        Assert.Null(fixture.Host.Requests[1].CommandPrefix);
    }

    [Xunit.Theory]
    [Xunit.InlineData("LOOP_RELAUNCH_DRAIN active=0 liveGates=0")]
    [Xunit.InlineData("LOOP_RELAUNCH_REBUILD active=0")]
    public async Task RecordedQuiescence_AllowsLiteralDrainOrNoWaitRebuild(string log)
    {
        using var fixture = new Fixture { DrainLog = log };
        Assert.Equal(0, await fixture.RunAsync());
        Assert.Equal(1, fixture.SetupCalls);
    }

    [Xunit.Theory]
    [Xunit.InlineData("")]
    [Xunit.InlineData("LOOP_RELAUNCH_DRAIN active=0 liveGates=1")]
    [Xunit.InlineData("LOOP_RELAUNCH_REBUILD active=0\nLOOP_RELAUNCH_DRAIN active=1 liveGates=1")]
    public async Task MissingOrIncompleteDrain_RefusesSetup(string log)
    {
        using var fixture = new Fixture { DrainLog = log };
        Assert.Equal(0, await fixture.RunAsync());
        Assert.Equal(0, fixture.SetupCalls);
        Assert.Contains(fixture.Events, e => e.Contains("phase=schema-upgrade reason=quiescence", StringComparison.Ordinal));
    }

    [Xunit.Theory]
    [Xunit.InlineData("unparseable", DetachLog, "detached-workers")]
    [Xunit.InlineData("a: recorded 1; required broken; action migrate (a.db)", "", "quiescence")]
    [Xunit.InlineData("", "LOOP_RELAUNCH_DRAIN active=0 liveGates=0", "plan-unavailable")]
    public async Task UnavailablePlan_RequiresQuiescenceAndRecordsUnknownCompatibility(
        string output, string drainLog, string expectedReason)
    {
        using var fixture = new Fixture
        {
            PlanOverride = output,
            PlanExitCode = 3,
            PlanStderr = "fixture plan failed\r\nat line two",
            DrainLog = drainLog
        };
        Assert.Equal(0, await fixture.RunAsync());

        Assert.Single(fixture.Steps, step => step == "plan");
        Assert.Equal(0, fixture.SetupCalls);
        Assert.Equal(1, fixture.Version("a"));
        Assert.False(Directory.Exists(Path.Combine(fixture.StateDirectory, "backups")));
        Assert.DoesNotContain("self-check", fixture.Steps);
        Assert.Equal(2, fixture.Host.Requests.Count);
        Assert.Null(fixture.Host.Requests[1].CommandPrefix);
        var unavailable = Assert.Single(fixture.Events,
            line => line.StartsWith("LOOP_HANDOFF_SCHEMA_PLAN_UNAVAILABLE ", StringComparison.Ordinal));
        Assert.Equal("LOOP_HANDOFF_SCHEMA_PLAN_UNAVAILABLE attempt=1 successor=commit-b planExitCode=3 planStderr=fixture plan failed at line two",
            unavailable);
        const string fields = "stores= compatibility=unknown breaking_steps=unknown";
        var upgrade = Assert.Single(fixture.Events, line => line.StartsWith("LOOP_HANDOFF_SCHEMA_UPGRADE ", StringComparison.Ordinal));
        Assert.Contains($"{fields} backup=none attempt=1 path=failed-before-setup result=failed", upgrade, StringComparison.Ordinal);
        var failure = Assert.Single(fixture.Events, line => line.StartsWith("LOOP_HANDOFF_FAILED ", StringComparison.Ordinal));
        Assert.Contains($"phase=schema-upgrade reason={expectedReason} {fields} completed= backup=none", failure, StringComparison.Ordinal);
        Assert.DoesNotContain(" pending=", failure, StringComparison.Ordinal);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("schema-handoff-").FullName;
        private readonly string[] _stores;
        private readonly int _retainedVersion;
        internal string StateDirectory { get; }
        internal string SuccessorDll => Path.Combine(_root, "successor", "Mcg.AgentOrchestrator.App.dll");
        internal List<string> Steps { get; } = [];
        internal List<string> Events { get; } = [];
        internal List<string[]> PlanActions { get; } = [];
        internal Host Host { get; }
        internal int RequiredVersion { get; init; } = 2;
        internal int SetupCalls { get; private set; }
        internal int Deadlines { get; private set; }
        internal bool PreviousChildExited { get; init; } = true;
        internal bool PartialFailure { get; init; }
        internal bool SetupThrows { get; init; }
        internal bool IncompleteSetup { get; init; }
        internal bool UnconfirmedSetup { get; init; }
        internal Action<string>? RehearsalSetup { get; init; }
        internal bool FailRehearsalSelfCheck { get; init; }
        internal string? UnconfirmedRehearsalStage { get; init; }
        internal bool LaunchThrows { get; init; }
        internal bool RacingOwner { get; init; }
        internal bool Stall { get; init; }
        internal bool Crash { get; init; }
        internal bool AllowRestore { get; init; }
        internal string? PlanOverride { get; init; }
        internal int? PlanExitCode { get; init; }
        internal string PlanStderr { get; init; } = "";
        internal string? PlanCompatibility { get; init; }
        internal string? Classification { get; init; }
        internal string DrainLog { get; init; } = "LOOP_RELAUNCH_DRAIN active=1 liveGates=1\nLOOP_RELAUNCH_REBUILD active=0 admitting=false";
        internal string BackupDirectory => Assert.Single(Directory.GetDirectories(Path.Combine(StateDirectory, "backups")));
        internal string BackupFile(string store) => Path.Combine(BackupDirectory, store + ".db");
        private string[] BindingArguments => ["--project=fixture", "--tenant=tenant", "--repository-root", _root,
            "--expected-state-directory", StateDirectory, "--disposable-fixture"];

        internal Fixture(bool twoStores = false, bool stateMigration = false)
        {
            StateDirectory = Directory.CreateDirectory(Path.Combine(_root, ".orchestrator")).FullName;
            var firstStore = stateMigration ? StateStore : "a";
            _stores = twoStores ? [firstStore, "b"] : [firstStore];
            _retainedVersion = stateMigration ? 16 : 1;
            if (stateMigration) RequiredVersion = 17;
            foreach (var store in _stores)
            {
                using var connection = Open(store);
                using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE store_schema_versions(store_name TEXT PRIMARY KEY, version INTEGER, applied_at TEXT); INSERT INTO store_schema_versions VALUES ($name, $version, 'fixture')";
                command.Parameters.AddWithValue("$name", store);
                command.Parameters.AddWithValue("$version", _retainedVersion);
                command.ExecuteNonQuery();
            }
            Host = new Host(this);
        }

        internal SqliteConnection Open(string store) => OpenPath(Path.Combine(StateDirectory, store + ".db"));
        internal static SqliteConnection OpenPath(string path)
        {
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            connection.Open();
            return connection;
        }
        internal int Version(string store)
        {
            using var connection = Open(store);
            return StoreSchemaVersions.Read(connection, store)!.Value;
        }
        internal void SetVersion(string store, int version) =>
            SetVersionAtPath(Path.Combine(StateDirectory, store + ".db"), version);

        private static void SetVersionAtPath(string path, int version)
        {
            using var connection = OpenPath(path);
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE store_schema_versions SET version=$version";
            command.Parameters.AddWithValue("$version", version);
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        private ConductorHandoffSchemaUpgrade.ProcessOutput RunChild(string dll, IReadOnlyList<string> arguments, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(SuccessorDll, dll);
            Assert.Equal(new[] { "conductor", "setup" }, arguments.Take(2));
            Assert.Contains("--project=fixture", arguments);
            Assert.Contains("--tenant=tenant", arguments);
            Assert.Contains("--disposable-fixture", arguments);
            Assert.Contains(StateDirectory, arguments);
            if (arguments.Contains("--plan"))
            {
                Steps.Add("plan");
                var entries = _stores.Select(store => new StoreSetupPlanEntry(store,
                    Path.Combine(StateDirectory, store + ".db"), Version(store), RequiredVersion)).ToArray();
                PlanActions.Add(entries.Select(entry => entry.Action).ToArray());
                var lines = entries.Select(entry =>
                {
                    var suffix = entry.RequiresMigration && PlanCompatibility is not null ? $" compatibility {PlanCompatibility}" : "";
                    return $"{entry.StoreName}: recorded {entry.RecordedVersion}; required {entry.RequiredVersion}; action {entry.Action} ({entry.DatabasePath}){suffix}";
                });
                if (Classification is not null) lines = lines.Append(entries.Any(entry => entry.RequiresMigration) ? Classification : BreakingLine);
                return new(PlanExitCode ?? (entries.Any(entry => entry.IsNewer) ? 1 : 0),
                    PlanOverride ?? string.Join("\n", lines), PlanStderr);
            }
            Steps.Add("setup");
            SetupCalls++;
            Assert.False(File.Exists(Path.Combine(StateDirectory, "conduct-loop.lock")));
            Assert.False(ConductorLoopLease.IsActive(StateDirectory));
            if (UnconfirmedSetup) return new(-1, "", "setup termination undetermined", TerminationConfirmed: false);
            if (RacingOwner)
            {
                using var racingLease = ConductorLoopLease.Acquire(StateDirectory);
                Assert.True(ConductorLoopLease.IsActive(StateDirectory));
                Assert.Throws<InvalidOperationException>(() => ConductorLoopLease.Acquire(StateDirectory));
                return new(1, "", "Forward migration refused: active conductor pid fixture");
            }
            // The real setup takes this lease itself. Prove the supervisor released its probe.
            using var ownLease = ConductorLoopLease.Acquire(StateDirectory);
            if (IncompleteSetup && _stores.Length == 1) return new(0, "", "");
            SetVersion(_stores[0], RequiredVersion);
            if (SetupThrows) throw new InvalidOperationException("Setup stopped; completed: a; pending: b. fixture setup failure");
            if (PartialFailure) return new(1, "", "Setup stopped; completed: a; pending: b. fixture setup failure");
            if (IncompleteSetup) return new(0, "", "");
            foreach (var store in _stores.Skip(1)) SetVersion(store, RequiredVersion);
            return new(0, "setup finished", "");
        }

        private ConductorHandoffSchemaUpgrade CreateUpgrade() => new(StateDirectory, _root, RunChild,
            rehearsal: new(new RehearsalHost(this), dotnetPath: "dotnet-fixture"));

        internal ConductorHandoffSchemaUpgrade.Outcome ExecuteUpgrade()
        {
            var stdout = Path.Combine(_root, "drain.out.log");
            File.WriteAllText(stdout, DrainLog);
            return CreateUpgrade().Execute(SuccessorDll, "commit-b", BindingArguments, PreviousChildExited, stdout,
                CancellationToken.None);
        }

        internal Task<int> RunAsync(bool enableUpgrade = true)
        {
            var supervisor = new ConductorContinuitySupervisor(Host, new RecordingEvents(),
                schemaUpgrade: enableUpgrade ? CreateUpgrade() : null,
                stageSuccessorWithHook: (hook, token) =>
                {
                    hook(SuccessorDll, "commit-b", token);
                    Steps.Add("self-check");
                    if (_stores.Any(s => Version(s) != RequiredVersion))
                        throw new ConductorSelfRelaunchPreparationException("self-check", "fixture existing newer-store refusal");
                    return new(Path.GetDirectoryName(SuccessorDll)!, SuccessorDll, "commit-b", "commit-b", "fixture self-check passed");
                },
                inspectStores: () => _stores.Select(store =>
                {
                    var version = Version(store);
                    if (store == StateStore && version == 17 && PlanCompatibility == "17:expand")
                        version = _retainedVersion;
                    return new StoreSetupPlanEntry(store, Path.Combine(StateDirectory, store + ".db"), version, _retainedVersion);
                }).ToArray(),
                appendConductEvent: (_, _, detail) => { Events.Add(detail); Steps.Add(detail); },
                dotnetPath: "dotnet-fixture", activationHealthyTicks: 3,
                activationDelay: (_, _) =>
                {
                    Assert.True(Stall);
                    Assert.Contains("successor-launch", Steps);
                    Deadlines++;
                    return Task.CompletedTask; // An explicit deadline signal, independent of wall-clock pacing.
                },
                verifyRunClosure: (folder, _, _) => new(true, folder, 0, 0, "none", "fixture"));
            return supervisor.RunAsync(["conduct", "--loop", "--repository-root", _root,
                    "--expected-state-directory", StateDirectory, "--disposable-fixture"], _root,
                Path.Combine(StateDirectory, "continuity"), "fixture", "tenant");
        }

        private sealed class RehearsalHost(Fixture fixture) : IConductorSupervisorProcessHost
        {
            public Task<ConductorSupervisorProcessResult> RunAsync(ConductorSupervisorProcessRequest request, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                Assert.Equal(new[] { "dotnet-fixture", fixture.SuccessorDll }, request.CommandPrefix);
                var isSetup = request.Arguments[0] == "conductor";
                var stage = isSetup ? "setup" : "self-check";
                fixture.Steps.Add($"rehearsal-{stage}");
                if (fixture.UnconfirmedRehearsalStage == stage)
                {
                    File.WriteAllText(request.StderrPath, "fixture rehearsal termination unconfirmed");
                    return Task.FromResult(new ConductorSupervisorProcessResult(0, 200, TerminationConfirmed: false));
                }
                if (isSetup)
                {
                    Assert.Equal("setup", request.Arguments[1]);
                    var binding = WorkspaceInvocationBinding.Parse(request.Arguments);
                    Assert.True(binding.DisposableFixture);
                    Assert.Equal(fixture.BackupDirectory, binding.ExpectedStateDirectory);
                    try
                    {
                        if (fixture.RehearsalSetup is { } setup)
                            setup(Path.Combine(binding.ExpectedStateDirectory!, "a.db"));
                        else
                            foreach (var path in Directory.GetFiles(binding.ExpectedStateDirectory!, "*.db"))
                                SetVersionAtPath(path, fixture.RequiredVersion);
                    }
                    catch (InvalidOperationException ex)
                    {
                        File.WriteAllText(request.StderrPath, ex.Message);
                        return Task.FromResult(new ConductorSupervisorProcessResult(1, 200));
                    }
                }
                else
                {
                    Assert.Equal(ConductorSuccessorSelfCheck.SubcommandName, request.Arguments[0]);
                    Assert.Equal(request.WorkingDirectory, request.Arguments[1]);
                    Assert.Equal(Path.Combine(fixture.BackupDirectory, "state.db"), request.Arguments[2]);
                    Assert.Equal("commit-b", request.Arguments[3]);
                    if (fixture.FailRehearsalSelfCheck)
                    {
                        File.WriteAllText(request.StdoutPath, "checking rehearsed state");
                        File.WriteAllText(request.StderrPath, "LOOP_SELF_CHECK_FAILED fixture");
                        return Task.FromResult(new ConductorSupervisorProcessResult(1, 201));
                    }
                }
                return Task.FromResult(new ConductorSupervisorProcessResult(0, 200));
            }
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }

    private sealed class Host(Fixture fixture) : IConductorSupervisorProcessHost
    {
        internal List<ConductorSupervisorProcessRequest> Requests { get; } = [];
        public Task<ConductorSupervisorProcessResult> RunAsync(ConductorSupervisorProcessRequest request, CancellationToken token)
        {
            var index = Requests.Count;
            Requests.Add(request);
            Assert.InRange(index, 0, fixture.AllowRestore ? 2 : 1);
            if (index == 0)
            {
                File.WriteAllText(request.StdoutPath, fixture.DrainLog);
                ConductorContinuityExitArtifact.Write(request.ExitArtifactPath, new("self-relaunch", 1, 1, true));
                return Task.FromResult(new ConductorSupervisorProcessResult(0, 100, TerminationConfirmed: fixture.PreviousChildExited));
            }
            if (index == 2)
            {
                Assert.Null(request.CommandPrefix);
                fixture.Steps.Add("restore-launch");
            }
            else if (request.CommandPrefix is not null)
            {
                fixture.Steps.Add("successor-launch");
                if (fixture.LaunchThrows) throw new IOException("fixture launch failed");
                request.OnStandardOutputLine!("LOOP_READY lock=acquired");
                request.OnStandardOutputLine("LOOP_START tick=0");
                if (fixture.Stall)
                {
                    var stopped = new TaskCompletionSource<ConductorSupervisorProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                    token.Register(() => stopped.TrySetResult(new(-1, 101)));
                    return stopped.Task;
                }
                if (fixture.Crash) return Task.FromResult(new ConductorSupervisorProcessResult(-1, 101));
                for (var tick = 1; tick <= 3; tick++) request.OnStandardOutputLine($"TICK_END tick={tick} activation=true");
            }
            ConductorContinuityExitArtifact.Write(request.ExitArtifactPath, new("stop-file", 3, 1, false));
            return Task.FromResult(new ConductorSupervisorProcessResult(0, 101));
        }
    }

    private sealed class RecordingEvents : IRunEventStore
    {
        public Task<RunEventRecord> AppendAsync(RunEventAppend evt, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RunEventRecord(1, evt.EventId ?? "fixture", evt.OccurredAt ?? DateTimeOffset.MinValue,
                evt.EventType, evt.GoalId, evt.Operation, evt.Status, evt.Detail, evt.PayloadJson));
        public Task<IReadOnlyList<RunEventRecord>> ReadSinceAsync(long afterSequence = 0, string? goalId = null,
            int maxCount = 500, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<RunEventRecord>>([]);
    }
}
