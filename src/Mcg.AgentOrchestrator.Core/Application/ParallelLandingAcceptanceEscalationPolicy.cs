using System.Globalization;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.Core;

public enum ParallelLandingAcceptanceEscalationCause
{
    GateEngineFaultCapped,
    InfrastructureDeferredCapped,
    BuildLockBlockedCapped,
    TerminalAttemptOutcome,
    UnclassifiedFault,
    IdentityStaleCapped,
    SlotSettingsAdmission,
    VerificationGateAdmission,
    RegistrationFault,
    WorkspaceProbeFault,
    ProcessHandleFault,
    PersistedReconciliationFault,
    PreAdvanceIsolatedFault
}

/// <summary>Facts observed by the caller at the point of escalation.</summary>
public sealed record ParallelLandingAcceptanceEscalationFacts(
    ParallelLandingAcceptanceEscalationCause Cause,
    ConductorEscalationKind? EscalationKind,
    string? AttemptId = null,
    string? AttemptOutcome = null,
    int? RetryCount = null,
    int? RetryCap = null,
    string? AdmissionPath = null,
    string? FaultType = null,
    string? FaultDisposition = null)
{
    public IReadOnlyList<PolicyDecisionFact> ToRecordedFacts()
    {
        var facts = new List<PolicyDecisionFact>
        {
            new("cause", Cause.ToString()),
            new("escalationKind", EscalationKind?.ToString() ?? "")
        };
        Add("attemptId", AttemptId);
        Add("attemptOutcome", AttemptOutcome);
        Add("retryCount", RetryCount?.ToString(CultureInfo.InvariantCulture));
        Add("retryCap", RetryCap?.ToString(CultureInfo.InvariantCulture));
        Add("admissionPath", AdmissionPath);
        Add("faultType", FaultType);
        Add("faultDisposition", FaultDisposition);
        return facts.AsReadOnly();

        void Add(string name, string? value)
        {
            if (value is not null)
                facts.Add(new(name, value));
        }
    }

    public static ParallelLandingAcceptanceEscalationFacts FromRecordedFacts(IReadOnlyList<PolicyDecisionFact> facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var fact in facts)
        {
            if (fact is null || fact.Name is null || fact.Value is null || !values.TryAdd(fact.Name, fact.Value))
                throw new InvalidOperationException("Invalid or duplicate parallel landing acceptance escalation fact.");
        }

        var cause = ReadEnum<ParallelLandingAcceptanceEscalationCause>("cause", ReadRequired("cause"));
        var kind = ReadRequired("escalationKind");
        var result = new ParallelLandingAcceptanceEscalationFacts(
            cause,
            kind == "" ? null : ReadEnum<ConductorEscalationKind>("escalationKind", kind),
            Read("attemptId"),
            Read("attemptOutcome"),
            ReadInt("retryCount"),
            ReadInt("retryCap"),
            Read("admissionPath"),
            Read("faultType"),
            Read("faultDisposition"));
        if (values.Count != 0)
            throw new InvalidOperationException("Unknown parallel landing acceptance escalation fact.");
        return result;

        string? Read(string name) => values.Remove(name, out var value) ? value : null;

        string ReadRequired(string name) => Read(name)
            ?? throw new InvalidOperationException($"Missing parallel landing acceptance escalation fact '{name}'.");

        int? ReadInt(string name)
        {
            var value = Read(name);
            if (value is null)
                return null;
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ||
                number.ToString(CultureInfo.InvariantCulture) != value)
            {
                throw new InvalidOperationException($"Invalid integer parallel landing acceptance escalation fact '{name}'.");
            }
            return number;
        }
    }

    private static TEnum ReadEnum<TEnum>(string name, string value) where TEnum : struct, Enum
    {
        if (!Enum.TryParse<TEnum>(value, out var parsed) || !Enum.IsDefined(parsed) || parsed.ToString() != value)
            throw new InvalidOperationException($"Invalid enum parallel landing acceptance escalation fact '{name}'.");
        return parsed;
    }
}

public sealed record ParallelLandingAcceptanceEscalationDecision(
    int DiscriminatingRung,
    string DiscriminatingEvidence,
    string Reason,
    ParallelLandingAcceptanceEscalationFacts Facts)
{
    public PolicyDecisionRecord ToRecord() => new(ParallelLandingAcceptanceEscalationPolicy.StageName, "Escalate",
        DiscriminatingRung, DiscriminatingEvidence, Reason, Facts.ToRecordedFacts());
}

/// <summary>Attributes an escalation selected by the caller using the observations that drove it.</summary>
public static class ParallelLandingAcceptanceEscalationPolicy
{
    public const string StageName = "parallel-landing-acceptance-escalation";

    public static ParallelLandingAcceptanceEscalationDecision Evaluate(
        ParallelLandingAcceptanceEscalationFacts facts, string reason)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(reason);
        var (rung, evidence) = facts.Cause switch
        {
            ParallelLandingAcceptanceEscalationCause.GateEngineFaultCapped => (1, "gate-engine-fault-retry-cap-reached"),
            ParallelLandingAcceptanceEscalationCause.InfrastructureDeferredCapped => (2, "infrastructure-deferred-retry-cap-reached"),
            ParallelLandingAcceptanceEscalationCause.BuildLockBlockedCapped => (3, "build-lock-blocked-retry-cap-reached"),
            ParallelLandingAcceptanceEscalationCause.TerminalAttemptOutcome => (4, "terminal-attempt-outcome"),
            ParallelLandingAcceptanceEscalationCause.UnclassifiedFault => (5, "unclassified-acceptance-fault"),
            ParallelLandingAcceptanceEscalationCause.IdentityStaleCapped => (6, "identity-stale-regate-cap-exceeded"),
            ParallelLandingAcceptanceEscalationCause.SlotSettingsAdmission => (7, "invalid-acceptance-slot-settings"),
            ParallelLandingAcceptanceEscalationCause.VerificationGateAdmission => (8, "verification-gate-unsatisfied"),
            ParallelLandingAcceptanceEscalationCause.RegistrationFault => (9, "worker-registration-fault-escalated"),
            ParallelLandingAcceptanceEscalationCause.WorkspaceProbeFault => (10, "workspace-probe-timeout-retry-cap-reached"),
            ParallelLandingAcceptanceEscalationCause.ProcessHandleFault => (11, "process-handle-fault-retry-cap-reached"),
            ParallelLandingAcceptanceEscalationCause.PersistedReconciliationFault => (12, "persisted-reconciliation-fault-isolated"),
            ParallelLandingAcceptanceEscalationCause.PreAdvanceIsolatedFault => (13, "pre-advance-fault-isolated"),
            _ => throw new ArgumentOutOfRangeException(nameof(facts), facts.Cause, "Unknown parallel landing acceptance escalation cause.")
        };
        return new(rung, evidence, reason, facts);
    }
}
