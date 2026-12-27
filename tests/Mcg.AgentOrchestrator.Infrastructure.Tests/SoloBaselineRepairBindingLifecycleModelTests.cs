using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using Binding = Mcg.AgentOrchestrator.Infrastructure.SoloRepairBindingEvent;
using GroupState = Mcg.AgentOrchestrator.Infrastructure.SoloRepairGroupState;
using LinkState = Mcg.AgentOrchestrator.Infrastructure.SoloRepairLinkState;
using ManualClock = SoloRepairCheckTestDatabase.ManualClock;
using Transition = Mcg.AgentOrchestrator.Infrastructure.SoloRepairCheckTransitionKind;

// Parallel-safe: each scenario uses a private database and controlled clock.
[LiveTreeStructural]
public sealed class SoloBaselineRepairBindingLifecycleModelTests
{
    [Fact]
    public void Legacy_rows_survive_migration_and_only_start_their_clocks_on_observation()
    {
        using var model = new BindingModel(legacy: true);
        const string groupQuery = """
            SELECT group_key, intake_payload, repair_goal, state, bound_at_utc_ticks FROM solo_repair_group
            """;
        const string linkQuery = "SELECT goal, group_key, state, linked_at_utc_ticks FROM solo_repair_dependency";
        Assert.Equal("""["dependent","group",null,null]""", model.Row(linkQuery));
        Assert.Equal("""["group","payload","repair",null,null]""", model.Row(groupQuery));
        model.Reopen();
        Assert.Equal("""["group","payload","repair",null,null]""", model.Row(groupQuery));

        model.Clock.Advance(TimeSpan.FromDays(30));
        var tick = model.Observation();
        Assert.Equal(LinkState.Linked, model.Apply(tick).Link);
        var now = model.Clock.GetUtcNow().UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.EndsWith($",{now}]", model.Row(groupQuery));
        Assert.EndsWith($",{now}]", model.Row(linkQuery));

        model.Reopen();
        model.AssertReplay(tick);
        model.Clock.Advance(TimeSpan.FromDays(7));
        var expired = model.Apply(model.Observation());
        Assert.Equal(GroupState.RepairEscalated, expired.Group);
        Assert.Equal(LinkState.Escalated, expired.Link);
    }

    [Fact]
    public void Reservation_exits_on_acknowledgment_or_on_the_tenth_distinct_tick_after_its_anchor()
    {
        using var success = new BindingModel();
        var anchor = Guid.NewGuid();
        var reserve = new Binding.Reserve("group", "payload", anchor);
        Assert.Equal(GroupState.Reserved, success.Apply(reserve).Group);
        success.Reopen();
        success.AssertReplay(reserve);
        var acknowledgment = new Binding.Acknowledge("group", "repair", Guid.NewGuid());
        Assert.Equal(GroupState.Bound, success.Apply(acknowledgment).Group);
        success.Reopen();
        success.AssertReplay(acknowledgment);

        using var timeout = new BindingModel();
        timeout.Apply(reserve);
        var first = timeout.Observation();
        Assert.Equal(GroupState.Reserved, timeout.Apply(first).Group);
        for (var i = 2; i <= 9; i++)
            Assert.Equal(GroupState.Reserved, timeout.Apply(timeout.Observation()).Group);
        timeout.Reopen();
        timeout.AssertReplay(first);
        timeout.AssertReplay(timeout.Observation(tick: anchor));
        var tenth = timeout.Observation();
        Assert.Equal(GroupState.IntakeEscalated, timeout.Apply(tenth).Group);
        timeout.AssertReplay(tenth);
    }

    [Fact]
    public void Bound_and_linked_obligations_project_satisfaction_only_with_current_validation()
    {
        using var model = new BindingModel();
        model.Bind();
        var link = new Binding.Link("group", "dependent");
        Assert.Equal(LinkState.Linked, model.Apply(link).Link);
        model.Reopen();
        model.AssertReplay(link);

        var validated = model.Observation(validated: true);
        var success = model.Apply(validated);
        Assert.True(success.Satisfied);
        Assert.Equal(GroupState.Bound, success.Group);
        Assert.Equal(LinkState.Linked, success.Link);
        model.Reopen();
        model.AssertReplay(validated);
        model.Clock.Advance(TimeSpan.FromDays(7));
        Assert.True(model.Apply(model.Observation(validated: true)).Satisfied);
        var awaitingValidation = model.Observation();
        var awaiting = model.Apply(awaitingValidation);
        Assert.Equal(GroupState.Bound, awaiting.Group);
        Assert.Equal(LinkState.Linked, awaiting.Link);
        Assert.False(awaiting.Satisfied);
        model.AssertReplay(awaitingValidation);
        Assert.True(model.Apply(model.Observation(validated: true)).Satisfied);
        Assert.Equal(validated.ObservedAtUtcTicks, model.Store.ReadGroup("group")?.ValidatedAt);
        Assert.Equal(validated.ObservedAtUtcTicks, model.Store.ReadDependencies("dependent")["group"].SatisfiedAt);
    }

    [Theory]
    [InlineData("Abandoned")]
    [InlineData("Missing")]
    public void Invalid_binding_retires_immediately_and_successor_keeps_the_linkage_clock(string fault)
    {
        using var model = new BindingModel();
        model.Bind();
        model.Apply(new Binding.Link("group", "dependent"));
        model.Clock.Advance(TimeSpan.FromDays(6));
        var invalid = new Binding.RepairGoalInvalid("group", "repair", "group", Enum.Parse<SoloRepairGoalFault>(fault));
        Assert.Equal(GroupState.Retired, model.Apply(invalid).Group);
        model.Reopen();
        model.AssertReplay(invalid);
        Assert.Equal("repair", model.Store.ReadGroup("group")?.RepairGoal);
        var abandoned = fault == "Abandoned";
        var expectedLink = abandoned ? LinkState.Withdrawn : LinkState.Linked;
        Assert.Equal(expectedLink, model.Apply(model.Observation()).Link);

        var rebind = new Binding.Rebind("group", "group", "new-intake", "successor");
        Assert.Equal(GroupState.Bound, model.Apply(rebind).Group);
        model.Reopen();
        model.AssertReplay(rebind);
        model.AssertReplay(invalid);
        Assert.Equal("repair", model.Store.ReadGroup("group")?.RetiredGoal);
        Assert.Equal(expectedLink, model.Apply(model.Observation(identity: "new-intake")).Link);
        model.Clock.Advance(TimeSpan.FromDays(1));
        var expired = model.Apply(model.Observation(identity: "new-intake"));
        Assert.Equal(GroupState.Bound, expired.Group);
        Assert.Equal(abandoned ? LinkState.Withdrawn : LinkState.Escalated, expired.Link);

        model.Apply(new Binding.RepairGoalInvalid("group", "successor", "new-intake", SoloRepairGoalFault.Abandoned));
        Assert.Equal(GroupState.Bound, model.Apply(new Binding.Rebind("group", "new-intake", "third-intake", "third")).Group);
        model.Reopen();
        Assert.Equal("successor", model.Store.ReadGroup("group")?.RetiredGoal);
        Assert.Equal("""["repair","successor"]""", model.Row("""
            SELECT json_extract(prior_intakes, '$[0].Goal'), json_extract(prior_intakes, '$[1].Goal')
            FROM solo_repair_group
            """));
    }

    [Fact]
    public void Abandoned_retirement_withdraws_linked_dependents_and_leaves_other_link_states()
    {
        using var model = new BindingModel();
        model.Bind();
        model.Apply(model.Observation(dependent: null, validated: true));
        model.Apply(new Binding.Link("group", "escalated"));
        model.Clock.Advance(TimeSpan.FromDays(7));
        Assert.Equal(LinkState.Escalated, model.Apply(model.Observation(dependent: "escalated")).Link);
        Assert.Equal(LinkState.Linked, model.Apply(new Binding.Link("group", "dependent")).Link);
        Assert.Equal(LinkState.Linked, model.Apply(new Binding.Link("group", "withdrawn")).Link);
        Assert.Equal(LinkState.Withdrawn, model.Apply(new Binding.Withdraw(
            "group", "withdrawn", SoloRepairWithdrawalReason.ConflictingProof)).Link);
        const string escalatedQuery = "SELECT * FROM solo_repair_dependency WHERE goal = 'escalated'";
        const string withdrawnQuery = "SELECT * FROM solo_repair_dependency WHERE goal = 'withdrawn'";
        var escalated = model.Row(escalatedQuery);
        var withdrawn = model.Row(withdrawnQuery);

        var invalid = new Binding.RepairGoalInvalid("group", "repair", "group", SoloRepairGoalFault.Abandoned);
        Assert.Equal(GroupState.Retired, model.Apply(invalid).Group);
        model.Reopen();
        model.AssertReplay(invalid);
        Assert.Equal(LinkState.Withdrawn, model.Store.ReadDependencies("dependent")["group"].State);
        Assert.Equal("[1]", model.Row("SELECT generation FROM solo_repair_dependency WHERE goal = 'dependent'"));
        Assert.Equal(escalated, model.Row(escalatedQuery));
        Assert.Equal(withdrawn, model.Row(withdrawnQuery));
    }

    [Theory]
    [InlineData("Missing")]
    [InlineData("Retired")]
    [InlineData("IntakeEscalated")]
    [InlineData("RepairEscalated")]
    public void Link_escalates_on_the_next_distinct_tick_after_observing_an_unusable_group(string fault)
    {
        using var model = new BindingModel();
        if (fault != "Missing")
        {
            if (fault == "IntakeEscalated")
            {
                model.Apply(new Binding.Reserve("group", "payload", Guid.NewGuid()));
                for (var i = 0; i < 10; i++) model.Apply(model.Observation(dependent: null));
            }
            else
            {
                model.Bind();
                if (fault == "Retired")
                    model.Apply(new Binding.RepairGoalInvalid("group", "repair", "group", SoloRepairGoalFault.Missing));
                else
                {
                    model.Clock.Advance(TimeSpan.FromDays(7));
                    Assert.Equal(GroupState.RepairEscalated, model.Apply(model.Observation(dependent: null)).Group);
                }
            }
        }

        // A retained link can first see the group after it has already lost authority.
        model.SeedLink();
        var first = model.Observation(identity: fault == "Missing" ? null : "group");
        Assert.Equal(LinkState.Linked, model.Apply(first).Link);
        model.Reopen();
        model.AssertReplay(first);
        var second = first with { Tick = Guid.NewGuid() };
        Assert.Equal(LinkState.Escalated, model.Apply(second).Link);
        model.Reopen();
        model.AssertReplay(second);
    }

    [Fact]
    public void Link_and_binding_enforce_the_elapsed_boundary_after_restart()
    {
        using var model = new BindingModel();
        model.Bind();
        model.Apply(new Binding.Link("group", "dependent"));
        model.Clock.Advance(TimeSpan.FromDays(7) - TimeSpan.FromTicks(1));
        var beforeDeadline = model.Observation();
        var before = model.Apply(beforeDeadline);
        Assert.Equal(GroupState.Bound, before.Group);
        Assert.Equal(LinkState.Linked, before.Link);
        model.Reopen();
        model.Clock.Advance(TimeSpan.FromTicks(1));
        model.AssertReplay(beforeDeadline);
        var deadline = model.Observation();
        var after = model.Apply(deadline);
        Assert.Equal(GroupState.RepairEscalated, after.Group);
        Assert.Equal(LinkState.Escalated, after.Link);
        model.AssertReplay(deadline);
    }

    [Fact]
    public void Withdrawal_preserves_the_record_and_ignores_later_deadlines()
    {
        using var model = new BindingModel();
        model.Apply(new Binding.Link("group", "dependent"));
        model.Apply(new Binding.Reserve("group", "payload", Guid.NewGuid()));
        Assert.Equal(LinkState.Withdrawn, model.Apply(new Binding.Acknowledge("group", "dependent", Guid.NewGuid())).Link);
        model.Reopen();
        var competingLink = new Binding.Link("group", "other");
        model.Apply(competingLink);
        var withdraw = new Binding.Withdraw("group", "other", SoloRepairWithdrawalReason.ConflictingProof);
        Assert.Equal(LinkState.Withdrawn, model.Apply(withdraw).Link);
        model.AssertReplay(withdraw);
        Assert.Equal(LinkState.Withdrawn, model.Apply(competingLink).Link);
        var withdrawn = model.Row("SELECT * FROM solo_repair_dependency WHERE goal = 'other'");
        model.Clock.Advance(TimeSpan.FromDays(30));
        Assert.Equal(LinkState.Withdrawn, model.Apply(model.Observation(dependent: "other")).Link);
        Assert.Equal(withdrawn, model.Row("SELECT * FROM solo_repair_dependency WHERE goal = 'other'"));
    }

    [Theory]
    [InlineData("FixedOnMain", "fixed-on-main:main:receipt")]
    [InlineData("OperatorRetired", "operator-resolution:intent")]
    public void Escalated_link_releases_through_the_evidenced_exit(string reason, string attempt)
    {
        using var model = new BindingModel();
        model.Bind();
        var link = new Binding.Link("group", "dependent");
        var release = new Binding.ReleaseEscalated("group", "dependent",
            Enum.Parse<SoloRepairEscalatedReleaseReason>(reason), attempt, Generation: 0);
        Assert.Equal(LinkState.Linked, model.Apply(link).Link);
        Assert.Equal(SoloRepairBindingRejection.NotEscalated, model.Apply(release).Rejection);
        model.Clock.Advance(TimeSpan.FromDays(7));
        Assert.Equal(LinkState.Escalated, model.Apply(model.Observation()).Link);
        Assert.Equal(SoloRepairBindingRejection.AlreadyDisposed, model.Apply(
            new Binding.Withdraw("group", "dependent", SoloRepairWithdrawalReason.ConflictingProof)).Rejection);
        Assert.Equal(LinkState.Escalated, model.Apply(model.Observation(validated: true)).Link);

        const string groupQuery = "SELECT * FROM solo_repair_group";
        const string linkQuery = "SELECT * FROM solo_repair_dependency";
        var group = model.Row(groupQuery);
        var outcome = model.Apply(release);
        Assert.Equal(Transition.Applied, outcome.Kind);
        Assert.Equal(LinkState.Withdrawn, outcome.Link);
        var row = Assert.IsType<string>(model.Row(linkQuery));
        Assert.Contains($"{reason} after Escalated (LinkDeadline): {attempt}", row);
        Assert.Equal(group, model.Row(groupQuery));
        model.Reopen();
        Assert.Equal(Transition.Replayed, model.Apply(release).Kind);
        Assert.Equal(SoloRepairBindingRejection.NotEscalated,
            model.Apply(release with { RetirementAttempt = "different" }).Rejection);
        Assert.Equal(row, model.Row(linkQuery));
        Assert.Equal(group, model.Row(groupQuery));

        Assert.Equal(GroupState.Bound, model.Apply(new Binding.Rebind("group", "group", "successor", "repair2")).Group);
        Assert.Equal(SoloRepairBindingRejection.StaleLinkGeneration, model.Apply(link).Rejection);
        Assert.Equal(LinkState.Linked, model.Apply(link with { Generation = 1 }).Link);
        model.Clock.Advance(TimeSpan.FromDays(7));
        Assert.Equal(LinkState.Escalated, model.Apply(model.Observation(identity: "successor")).Link);
        Assert.Equal(SoloRepairBindingRejection.StaleLinkGeneration, model.Apply(release).Rejection);
    }

    [Fact]
    public void A_new_link_generation_rejects_old_observation_and_withdrawal_at_the_same_time()
    {
        using var model = new BindingModel();
        model.Bind();
        var link = new Binding.Link("group", "dependent");
        var withdraw = new Binding.Withdraw("group", "dependent", SoloRepairWithdrawalReason.ConflictingProof);
        model.Apply(link);
        var observation = model.Observation(validated: true);
        Assert.True(model.Apply(observation).Satisfied);
        model.Apply(withdraw);
        var whileWithdrawn = model.Observation(validated: true);
        Assert.Equal(LinkState.Withdrawn, model.Apply(whileWithdrawn).Link);
        model.Reopen();
        model.AssertReplay(link);
        Assert.Equal(LinkState.Linked, model.Apply(link with { Generation = 1 }).Link);
        model.AssertReplay(withdraw);
        Assert.Null(model.Store.ReadDependencies("dependent")["group"].SatisfiedAt);
        model.AssertReplay(observation);
        model.AssertReplay(whileWithdrawn);
        var current = model.Observation(validated: true);
        Assert.Equal(observation.ObservedAtUtcTicks, current.ObservedAtUtcTicks);
        Assert.True(model.Apply(current).Satisfied);
        Assert.Equal(current.ObservedAtUtcTicks, model.Store.ReadDependencies("dependent")["group"].SatisfiedAt);
    }

    [Fact]
    public void M3_documents_binding_exits_and_restart_under_the_transition_writer()
    {
        var doc = File.ReadAllText(Path.Combine(VerifiedRepositoryRoot.Find(), "docs", "gate-admission-state-machines.md"));
        var section = doc[doc.IndexOf("## M3.", StringComparison.Ordinal)..doc.IndexOf("## M4.", StringComparison.Ordinal)];
        const string writer = "| `SoloBaselineRepairTransitions.Apply` |";
        var rows = section.Split('\n').Where(row => row.Contains(writer)).ToArray();
        Assert.Contains(rows, row => row.StartsWith("| Reserved |") && row.Contains("| IntakeEscalated |") &&
            row.Contains("10 owning ticks"));
        Assert.Contains(rows, row => row.StartsWith("| Bound |") && row.Contains("| Retired |") &&
            row.Contains("1 owning tick"));
        Assert.Contains(rows, row => row.StartsWith("| Bound |") && row.Contains("| RepairEscalated |") &&
            row.Contains("7 days"));
        Assert.Contains(rows, row => row.StartsWith("| Linked |") && row.Contains("| Escalated |") &&
            row.Contains("next owning tick") && row.Contains("7 days"));
        Assert.Contains(rows, row => row.StartsWith("| Escalated |") && row.Contains("FixedOnMain") &&
            row.Contains("| Withdrawn |") && row.Contains("validated revision and receipt"));
        Assert.Contains(rows, row => row.StartsWith("| Escalated |") && row.Contains("OperatorRetired") &&
            row.Contains("| Withdrawn |") && row.Contains("resolve-attribution") && row.Contains("evidence"));
        Assert.Contains(rows, row => row.StartsWith("| Escalated |") && row[13..].Contains("| Escalated |") &&
            row.Contains("Main is unmoved") && row.Contains("fails or is unavailable"));
        Assert.Contains(section.Split('\n'), row => row.Contains("| Restart |") &&
            row.Contains("SoloBaselineRepairTransitions.Apply") && row.Contains("Legacy clocks"));
        Assert.Contains("3. **Solo repair group pointing at an abandoned repair goal, M3 Bound.** `SoloBaselineRepairTransitions.Apply`", doc);
        Assert.Contains("11. **M3 Reserved, Bound and Linked.** `SoloBaselineRepairTransitions.Apply`", doc);
        Assert.Contains("owns writes for checks, staged execution, revision waits, repair groups and dependencies", doc);
    }

    internal sealed class BindingModel : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("solo-binding-");
        private string DatabasePath => Path.Combine(_directory.FullName, SoloBaselineRepairStore.FileName);
        internal SoloBaselineRepairStore Store { get; private set; }
        internal ManualClock Clock { get; } = new();

        internal BindingModel(bool legacy = false)
        {
            if (legacy)
                SoloRepairReplaySupport.ExecuteSql(DatabasePath, """
                    CREATE TABLE solo_repair_group (group_key TEXT PRIMARY KEY, intake_payload TEXT NOT NULL, repair_goal TEXT);
                    CREATE TABLE solo_repair_dependency (goal TEXT NOT NULL, group_key TEXT NOT NULL, PRIMARY KEY (goal, group_key));
                    INSERT INTO solo_repair_group VALUES ('group', 'payload', 'repair');
                    INSERT INTO solo_repair_dependency VALUES ('dependent', 'group');
                    """);
            Store = new(DatabasePath);
        }

        internal void Reopen() => Store = new(DatabasePath);
        internal void Bind()
        {
            var tick = Guid.NewGuid();
            Apply(new Binding.Reserve("group", "payload", tick));
            Apply(new Binding.Acknowledge("group", "repair", tick));
        }

        internal void SeedLink() => SoloRepairReplaySupport.ExecuteSql(DatabasePath,
            "INSERT INTO solo_repair_dependency (goal, group_key) VALUES ('dependent', 'group')");

        internal Binding.DeadlineObserved Observation(string? identity = "group", bool validated = false,
            string? dependent = "dependent", Guid? tick = null) =>
            new("group", tick ?? Guid.NewGuid(), Clock.GetUtcNow().UtcTicks,
                Store.ReadGroup("group")?.State ?? GroupState.Absent, identity, dependent,
                dependent is null ? null : Store.ReadDependencies(dependent).GetValueOrDefault("group").LinkedGeneration,
                validated);

        internal SoloRepairBindingTransitionOutcome Apply(Binding @event) =>
            SoloBaselineRepairTransitions.Apply(Store, @event, Clock);

        internal void AssertReplay(Binding @event)
        {
            const string group = "SELECT * FROM solo_repair_group";
            const string link = "SELECT * FROM solo_repair_dependency ORDER BY goal LIMIT 1";
            var before = (Row(group), Row(link));
            Assert.NotEqual(Transition.Applied, Apply(@event).Kind);
            Assert.Equal(before, (Row(group), Row(link)));
        }

        internal string? Row(string sql)
        {
            using var db = Store.Open();
            using var command = new SqliteCommand(sql, db);
            using var row = command.ExecuteReader();
            if (!row.Read()) return null;
            return JsonSerializer.Serialize(Enumerable.Range(0, row.FieldCount)
                .Select(i => row.IsDBNull(i) ? null : row.GetValue(i)).ToArray());
        }

        public void Dispose() => _directory.Delete(recursive: true);
    }
}
