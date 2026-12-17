namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class ActivationDeliberateStopOutcome
{
    private readonly ConductorActivationBuild _candidate;
    private readonly string? _unmetDetail;

    private ActivationDeliberateStopOutcome(
        ConductorActivationBuild candidate,
        string? adoptedDetail,
        string? probeSkippedReason,
        string? unmetDetail)
    {
        _candidate = candidate;
        AdoptedDetail = adoptedDetail;
        ProbeSkippedReason = probeSkippedReason;
        _unmetDetail = unmetDetail;
    }

    internal bool MeetsBar => AdoptedDetail is not null;
    internal string? AdoptedDetail { get; }
    internal string? ProbeSkippedReason { get; }

    internal static ActivationDeliberateStopOutcome Decide(
        ConductorActivationBuild candidate,
        int ticks,
        int requiredTicks,
        ActivationAdmissionHealthState admissionHealth,
        bool admissionHealthyAtLastTick,
        ActivationAdmissionProbeVerdict? probe)
    {
        var unmet = new List<string>();
        if (ticks < requiredTicks) unmet.Add("ticks");
        if (probe is { State: not (ActivationAdmissionProbeState.Satisfied or ActivationAdmissionProbeState.Skipped) })
            unmet.Add("probe");
        if (admissionHealth != ActivationAdmissionHealthState.Healthy) unmet.Add("admission");
        if (!admissionHealthyAtLastTick) unmet.Add("admission-at-last-tick");

        if (unmet.Count == 0)
            return new(candidate, FormattableString.Invariant($"healthyTicks={ticks} stop=deliberate"), probe?.SkipReason, null);

        var probeState = probe?.State.ToString().ToLowerInvariant() ?? "not-required";
        var admissionState = admissionHealth.ToString().ToLowerInvariant();
        var detail = FormattableString.Invariant(
            $"probe={probeState} ticks={ticks} required={requiredTicks} admission={admissionState} unmet={string.Join(',', unmet)}");
        return new(candidate, null, null, detail);
    }

    internal void RecordSuperseded(
        ConductorContinuitySupervisor supervisor,
        int attempt,
        ConductorPreparedSuccessor? stagedSuccessor,
        ConductorActivationBuild? relaunchedBuild,
        ConductorActivationSilenceWindow? silenceWindow)
    {
        var unmetDetail = _unmetDetail ?? throw new InvalidOperationException("The stopped candidate met the adoption bar.");
        var successor = stagedSuccessor is null ? relaunchedBuild
            : new ConductorActivationBuild(stagedSuccessor.RepositoryHead, stagedSuccessor.RunDirectory, null, null);
        supervisor.RecordActivation("superseded", attempt, _candidate, successor, null,
            $"successor={successor?.CommitSha ?? "none"} {unmetDetail}", silenceWindow);
    }
}
