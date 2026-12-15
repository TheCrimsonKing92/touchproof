using System.Globalization;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;

public sealed class GateFailureCauseClusterTests
{
    private static readonly DateTimeOffset Since = new(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Until = Since.AddDays(1);

    [Fact]
    public void Build_FiveCauses_SplitsKeysAndConservesGateMinutes()
    {
        FailureClusterConductEvent[] events =
        [
            Phase("goal-1", "attempt-1", "cancelled", 60_000),
            Phase("goal-2", "attempt-2", "cancelled", 120_000),
            Phase("goal-3", "attempt-3", "cancelled", 180_000),
            Phase("goal-4", "attempt-4", "faulted", 240_000),
            Phase("goal-5", "attempt-5", "failed", 300_000),
            Cancel("attempt-1 kind=solo members=goal-1 reason=candidate-superseded"),
            Cancel("attempt-2 kind=solo members=goal-2 reason=operator")
        ];

        var rows = BuildGateRows(events);

        Assert.Collection(rows.OrderBy(row => row.GateMinutes),
            row => AssertRow(row, "outcome=cancelled", "cancelled-superseded", 1),
            row => AssertRow(row, "outcome=cancelled", "cancelled-operator", 2),
            row => AssertRow(row, "outcome=cancelled", "cancelled", 3),
            row => AssertRow(row, "outcome=faulted", "apparatus-error", 4),
            row => AssertRow(row, "outcome=failed", "test-verdict-failed", 5));
        Assert.Equal(5, rows.Select(row => row.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(15, rows.Sum(row => row.GateMinutes));
        Assert.Equal(UnclassifiedGateMinutes(events), rows.Sum(row => row.GateMinutes));
    }

    [Theory]
    [InlineData("GATE_CANCELLED attempt=attempt-extra members=goal reason=operator", "gate-cancel")]
    [InlineData("GATE_CANCELLED attempt=Attempt members=goal reason=operator", "gate-cancel")]
    [InlineData("GATE_CANCELLED metadata=attempt=attempt members=goal reason=operator", "gate-cancel")]
    [InlineData("GATE_CANCELLED attempt=attempt members=other+elsewhere reason=operator", "gate-cancel")]
    [InlineData("GATE_CANCELLED attempt=attempt members=goal reason=unrecognized", "gate-cancel")]
    [InlineData("GATE_CANCELLED attempt=attempt members=goal reason=", "gate-cancel")]
    [InlineData("GATE_CANCELLED attempt=attempt members=goal", "gate-cancel")]
    [InlineData("GATE_CANCEL_SKIPPED attempt=attempt members=goal reason=operator", "gate-cancel")]
    [InlineData("GATE_CANCELLED attempt=attempt members=goal reason=operator", "gate-progress")]
    public void Build_WithoutMatchingCancellation_FallsBackToOutcome(string detail, string eventKind)
    {
        var row = Assert.Single(BuildGateRows([
            Phase("goal", "attempt", "Cancelled", 60_000),
            new(Since.AddMinutes(2), eventKind, null, detail)
        ]));

        AssertRow(row, "outcome=Cancelled", "cancelled", 1);
    }

    [Theory]
    [InlineData("gate_attempt_id", "cancelled-operator")]
    [InlineData("outer_attempt", "cancelled")]
    public void Build_PhaseIdentifier_UsesOnlyGateAttemptTokens(string token, string cause)
    {
        var phase = Phase("goal", "attempt", "cancelled", 60_000);
        var row = Assert.Single(BuildGateRows([
            phase with { Detail = phase.Detail.Replace("attempt=attempt", token + "=attempt", StringComparison.Ordinal) },
            Cancel("attempt kind=solo members=goal reason=operator")
        ]));

        AssertRow(row, "outcome=cancelled", cause, 1);
    }

    [Theory]
    [InlineData("other+goal", "cohort-member-reopened")]
    [InlineData("other,goal", "candidate-superseded")]
    public void Build_WithBothCancellationReasons_PrefersSupersession(string members, string reason)
    {
        var operatorCancel = Cancel("attempt goal=goal reason=operator");
        var supersession = Cancel($"attempt members={members} reason={reason}");
        var phase = Phase("goal", "attempt", "failed", 60_000);

        FailureClusterConductEvent[][] orders = [[phase, operatorCancel, supersession], [phase, supersession, operatorCancel]];
        foreach (var events in orders)
        {
            var row = Assert.Single(BuildGateRows(events));
            AssertRow(row, "outcome=failed", "cancelled-superseded", 1);
        }
    }

    [Fact]
    public void Build_MatchingOperatorCancellation_OverridesPhaseOutcome()
    {
        var row = Assert.Single(BuildGateRows([
            Phase("0123456789abcdef", "attempt", "failed", 60_000),
            Cancel("attempt reason=operator") with { GoalId = "01234567", Timestamp = Since.AddSeconds(-1) }
        ]));

        AssertRow(row, "outcome=failed", "cancelled-operator", 1);
    }

    [Theory]
    [InlineData("PHASE_PROGRESS attempt=attempt", "attempt goal=other")]
    [InlineData("PHASE_PROGRESS goal=goal attempt=attempt", "attempt goal=goal")]
    public void Build_CancellationWithGoalToken_CorrelatesUsingAvailableGoal(string phaseStart, string cancelDetail)
    {
        var row = Assert.Single(BuildGateRows([
            new(Since, "gate-progress", null,
                phaseStart + " phase=gate-phase-breakdown elapsed_ms=60000 target=scope=verifier-run;outcome=cancelled"),
            Cancel(cancelDetail + " reason=operator")
        ]));

        AssertRow(row, "outcome=cancelled", "cancelled-operator", 1);
    }

    [Fact]
    public void Build_CohortMemberProgress_ChargesOneRootAndKeepsExitMarker()
    {
        FailureClusterConductEvent[] events =
        [
            Phase("first", "attempt", "InfrastructureFailure", 120_000, "first,second"),
            Phase("second", "attempt", "cancelled", 120_000, "first,second") with { Timestamp = Since.AddSeconds(1) },
            new(Since.AddSeconds(2), "acceptance-cohort", "first",
                "ACCEPTANCE_COHORT_EXIT attempt=attempt members=first,second reason=structural-coverage-permit-unavailable")
        ];

        var row = Assert.Single(BuildGateRows(events));

        AssertRow(row, "reason=structural-coverage-permit-unavailable", "apparatus-error", 2);
        Assert.Equal(new[] { "first", "second" }, row.GoalsAffected);
        Assert.Equal(UnclassifiedGateMinutes(events), row.GateMinutes);
    }

    private static FailureClusterConductEvent Phase(string goal, string attempt, string outcome, int milliseconds,
        string? members = null) =>
        new(Since, "gate-progress", goal,
            $"PHASE_PROGRESS goal={goal} attempt={attempt} phase=gate-phase-breakdown" +
            (members is null ? "" : $" members={members}") +
            $" elapsed_ms={milliseconds} target=scope=verifier-run;outcome={outcome}");

    private static FailureClusterConductEvent Cancel(string detail) =>
        new(Since.AddMinutes(1), "gate-cancel", null, "GATE_CANCELLED attempt=" + detail);

    private static FailureCluster[] BuildGateRows(FailureClusterConductEvent[] events) =>
        FailureClusterReport.Build([], events, [], Since, Until).Where(row => row.EventKind == "GateAttempt").ToArray();

    private static void AssertRow(FailureCluster row, string marker, string cause, double minutes)
    {
        Assert.Equal(marker, row.Marker);
        Assert.Equal($"gate-phase-breakdown {marker} cause={cause}", row.MessageFamily);
        Assert.Equal(1, row.RootEvents);
        Assert.Equal(minutes, row.GateMinutes);
    }

    private static double UnclassifiedGateMinutes(FailureClusterConductEvent[] events)
    {
        // These fixtures supply explicit attempt IDs and repeat cohort membership on each phase line.
        var seen = new HashSet<(string? Owner, string? Attempt)>();
        var minutes = 0d;
        foreach (var phase in events.Where(e => e.Timestamp >= Since && e.Timestamp < Until).OrderBy(e => e.Timestamp))
        {
            var detail = phase.Detail;
            if (phase.EventKind == FailureClusterReport.DailyEventKind ||
                !detail.StartsWith("PHASE_PROGRESS ", StringComparison.Ordinal) ||
                ReadToken(detail, "phase") != "gate-phase-breakdown" ||
                ReadToken(detail, "scope") != "verifier-run" ||
                ReadToken(detail, "outcome")?.ToLowerInvariant() is not ("failed" or "faulted" or "cancelled" or "infrastructurefailure") ||
                !double.TryParse(ReadToken(detail, "elapsed_ms"), NumberStyles.Float, CultureInfo.InvariantCulture,
                    out var elapsed) || !double.IsFinite(elapsed) || elapsed < 0) continue;

            var members = ReadToken(detail, "members")?.Split(',').Order(StringComparer.Ordinal);
            var owner = members is null ? phase.GoalId : string.Join(',', members);
            if (seen.Add((owner, ReadToken(detail, "attempt")))) minutes += elapsed / 60_000;
        }

        return minutes;
    }

    private static string? ReadToken(string detail, string key)
    {
        var match = Regex.Match(detail, $@"(?:^|[\s;=]){key}=([^\s;]+)");
        return match.Success ? match.Groups[1].Value : null;
    }
}
