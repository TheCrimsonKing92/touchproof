using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Cause = Mcg.AgentOrchestrator.Core.ParallelLandingAcceptanceEscalationCause;

public sealed class ParallelLandingAcceptanceEscalationPolicyTests
{
    [Xunit.Theory]
    [Xunit.InlineData(Cause.GateEngineFaultCapped, 1, "gate-engine-fault-retry-cap-reached", "attemptId,retryCount,retryCap")]
    [Xunit.InlineData(Cause.InfrastructureDeferredCapped, 2, "infrastructure-deferred-retry-cap-reached", "attemptId,retryCount,retryCap")]
    [Xunit.InlineData(Cause.BuildLockBlockedCapped, 3, "build-lock-blocked-retry-cap-reached", "attemptId,retryCount,retryCap")]
    [Xunit.InlineData(Cause.TerminalAttemptOutcome, 4, "terminal-attempt-outcome", "attemptId,attemptOutcome,retryCount,retryCap")]
    [Xunit.InlineData(Cause.UnclassifiedFault, 5, "unclassified-acceptance-fault", "faultType")]
    [Xunit.InlineData(Cause.IdentityStaleCapped, 6, "identity-stale-regate-cap-exceeded", "attemptId,retryCount,retryCap")]
    [Xunit.InlineData(Cause.SlotSettingsAdmission, 7, "invalid-acceptance-slot-settings", "")]
    [Xunit.InlineData(Cause.VerificationGateAdmission, 8, "verification-gate-unsatisfied", "admissionPath")]
    [Xunit.InlineData(Cause.RegistrationFault, 9, "worker-registration-fault-escalated", "attemptId,retryCount,retryCap,faultDisposition")]
    [Xunit.InlineData(Cause.WorkspaceProbeFault, 10, "workspace-probe-timeout-retry-cap-reached", "attemptId,retryCount,retryCap")]
    [Xunit.InlineData(Cause.ProcessHandleFault, 11, "process-handle-fault-retry-cap-reached", "attemptId,retryCount,retryCap")]
    [Xunit.InlineData(Cause.PersistedReconciliationFault, 12, "persisted-reconciliation-fault-isolated", "faultType")]
    [Xunit.InlineData(Cause.PreAdvanceIsolatedFault, 13, "pre-advance-fault-isolated", "faultType")]
    public void Evaluate_EachCause_RecordsDistinctEvidenceAndRoundTripsFacts(
        Cause cause, int rung, string evidence, string extraFactNames)
    {
        const string reason = "  Caller Reason\r\n";
        var facts = SampleFacts(cause);
        var record = ParallelLandingAcceptanceEscalationPolicy.Evaluate(facts, reason).ToRecord();

        Assert.Equal("parallel-landing-acceptance-escalation", record.Stage);
        Assert.Equal("Escalate", record.Action);
        Assert.Equal(rung, record.Rung);
        Assert.Equal(evidence, record.DiscriminatingEvidence);
        Assert.Equal(reason, record.Reason);
        var factNames = new[] { "cause", "escalationKind" }.Concat(
            extraFactNames.Split(',', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(factNames.Order(StringComparer.Ordinal), record.Facts.Select(f => f.Name).Order(StringComparer.Ordinal));
        Assert.Contains(new PolicyDecisionFact("cause", cause.ToString()), record.Facts);
        Assert.Contains(new PolicyDecisionFact("escalationKind", facts.EscalationKind?.ToString() ?? ""), record.Facts);
        Assert.Equal(facts, ParallelLandingAcceptanceEscalationFacts.FromRecordedFacts(record.Facts.Reverse().ToArray()));
    }

    [Xunit.Fact]
    public void Evaluate_AllCauses_HaveUniqueRungsAndEvidence()
    {
        var records = Enum.GetValues<Cause>()
            .Select(cause => ParallelLandingAcceptanceEscalationPolicy.Evaluate(SampleFacts(cause), "reason").ToRecord())
            .ToArray();

        Assert.Equal(13, records.Length);
        Assert.Equal(records.Length, records.Select(record => record.Rung).Distinct().Count());
        Assert.Equal(records.Length, records.Select(record => record.DiscriminatingEvidence).Distinct(StringComparer.Ordinal).Count());
    }

    [Xunit.Theory]
    [Xunit.InlineData("cause", "0")]
    [Xunit.InlineData("cause", "UnknownCause")]
    [Xunit.InlineData("escalationKind", "not-a-kind")]
    [Xunit.InlineData("retryCount", "03")]
    [Xunit.InlineData("retryCap", " 3")]
    [Xunit.InlineData("unexpected", "value")]
    public void FromRecordedFacts_InvalidNameOrValue_RejectsReplay(string name, string value)
    {
        var facts = SampleFacts(Cause.GateEngineFaultCapped).ToRecordedFacts();
        var malformed = facts.Where(fact => fact.Name != name).Append(new(name, value)).ToArray();

        Assert.Throws<InvalidOperationException>(() => ParallelLandingAcceptanceEscalationFacts.FromRecordedFacts(malformed));
    }

    [Xunit.Fact]
    public void FromRecordedFacts_MissingDuplicateOrNullFact_RejectsReplay()
    {
        var facts = SampleFacts(Cause.SlotSettingsAdmission).ToRecordedFacts();

        Assert.Throws<InvalidOperationException>(() =>
            ParallelLandingAcceptanceEscalationFacts.FromRecordedFacts([facts[0]]));
        Assert.Throws<InvalidOperationException>(() =>
            ParallelLandingAcceptanceEscalationFacts.FromRecordedFacts([.. facts, facts[0]]));
        Assert.Throws<InvalidOperationException>(() =>
            ParallelLandingAcceptanceEscalationFacts.FromRecordedFacts([.. facts, null!]));
        Assert.Throws<InvalidOperationException>(() =>
            ParallelLandingAcceptanceEscalationFacts.FromRecordedFacts([.. facts, new("faultType", null!)]));
    }

    private static ParallelLandingAcceptanceEscalationFacts SampleFacts(Cause cause)
    {
        var capped = new ParallelLandingAcceptanceEscalationFacts(
            cause, ConductorEscalationKind.BackgroundAcceptanceFailed, AttemptId: "attempt-3", RetryCount: 3, RetryCap: 3);
        return cause switch
        {
            Cause.GateEngineFaultCapped or Cause.InfrastructureDeferredCapped or Cause.BuildLockBlockedCapped
                or Cause.WorkspaceProbeFault or Cause.ProcessHandleFault => capped,
            Cause.RegistrationFault => capped with { FaultDisposition = "BoundedRetry" },
            Cause.TerminalAttemptOutcome => capped with { AttemptOutcome = "Failed", RetryCount = 0 },
            Cause.IdentityStaleCapped => capped with { EscalationKind = null, RetryCap = 2 },
            Cause.VerificationGateAdmission => new(cause, null, AdmissionPath: "reconciliation"),
            Cause.UnclassifiedFault or Cause.PersistedReconciliationFault or Cause.PreAdvanceIsolatedFault =>
                new(cause, null, FaultType: "InvalidOperationException"),
            Cause.SlotSettingsAdmission => new(cause, null),
            _ => throw new ArgumentOutOfRangeException(nameof(cause))
        };
    }
}
