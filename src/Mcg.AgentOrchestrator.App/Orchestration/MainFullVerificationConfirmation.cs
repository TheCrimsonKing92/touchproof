using System.Globalization;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal enum MainFullVerificationRerunStatus { Confirmed, Unconfirmed, Unavailable }

internal sealed record MainFullVerificationRerun(MainFullVerificationRerunStatus Status, string? Detail = null);

internal static class MainFullVerificationConfirmation
{
    internal static MainFullVerificationResult Confirm(IReadOnlyList<MainFullVerificationFailure> failures,
        Func<IReadOnlyList<string>, CancellationToken, IReadOnlyDictionary<string, MainFullVerificationRerun>> rerun,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var distinctFailures = failures.DistinctBy(failure => failure.Test, StringComparer.Ordinal).ToArray();
        var tests = distinctFailures.Select(failure => failure.Test).ToArray();
        if (tests.Length == 0)
            return new(MainFullVerificationResult.PassedWithUnconfirmed, Failures: [], Unconfirmed: []);

        IReadOnlyDictionary<string, MainFullVerificationRerun> results;
        try
        {
            results = rerun(tests, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results = Unavailable(tests, ex.GetType().Name);
        }

        var confirmed = new List<MainFullVerificationFailure>();
        var unconfirmed = new List<string>();
        var unavailable = new List<string>();
        foreach (var failure in distinctFailures)
        {
            var result = results.GetValueOrDefault(failure.Test) ?? new(MainFullVerificationRerunStatus.Unavailable);
            switch (result.Status)
            {
                case MainFullVerificationRerunStatus.Confirmed:
                    confirmed.Add(failure);
                    break;
                case MainFullVerificationRerunStatus.Unconfirmed:
                    unconfirmed.Add(failure.Test);
                    break;
                default:
                    unavailable.Add($"{failure.Test} ({result.Detail ?? "rerun evidence unavailable"})");
                    break;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return unavailable.Count > 0
            ? new("incomplete", $"confirmation-unavailable: {string.Join(", ", unavailable)}", Unconfirmed: unconfirmed)
            : new(confirmed.Count > 0 ? "failed" : MainFullVerificationResult.PassedWithUnconfirmed,
                Failures: confirmed, Unconfirmed: unconfirmed);
    }

    internal static MainFullVerificationResult RunWithSlot(
        DotnetBuildEnvironmentLease? mainLease, string key, DotnetBuildStorageRoot storageRoot,
        IReadOnlyList<MainFullVerificationFailure> failures,
        Func<DotnetBuildEnvironmentLease, IReadOnlyList<string>, CancellationToken,
            IReadOnlyDictionary<string, MainFullVerificationRerun>> rerun,
        CancellationToken cancellationToken, ConductEventLogWriter? events = null, TimeProvider? timeProvider = null,
        Action<TimeSpan>? sleep = null)
    {
        if (mainLease?.IsExecutionLockHeld == true)
        {
            var wasRetained = mainLease.RetainExecutionLockDuringVerification;
            mainLease.RetainExecutionLockDuringVerification = true;
            try { return Confirm(failures, (tests, token) => rerun(mainLease, tests, token), cancellationToken); }
            finally { mainLease.RetainExecutionLockDuringVerification = wasRetained; }
        }

        DotnetBuildEnvironmentLease? fallbackLease = null;
        try { return Confirm(failures, RerunOnFallbackSlot, cancellationToken); }
        finally { fallbackLease?.Dispose(); }

        IReadOnlyDictionary<string, MainFullVerificationRerun> RerunOnFallbackSlot(
            IReadOnlyList<string> tests, CancellationToken token)
        {
            var limit = BuildPermitWaitQueue.ConfirmationWaitLimit;
            var claimant = new BuildPermitClaimant(key, BuildPermitClaimantKind.ConfirmationRerun,
                Environment.ProcessId, OwnerBound: true);
            var acquisition = DotnetBuildEnvironmentManager.TryAcquireFirstAvailableStableSlotExecutionLock(
                limit, cancellationToken: token, timeProvider: timeProvider, sleep: sleep, storageRoot: storageRoot,
                holderLabel: "main-full-verification:confirmation-rerun", claimant: claimant,
                slotWait: BuildSlotWaitConductEvents.CreateObservation(events, null, BuildSlotRequesterKind.ConfirmationRerun, key));
            switch (acquisition)
            {
                case DotnetBuildLeaseAcquisition.Acquired acquired:
                    fallbackLease = acquired.Lease;
                    fallbackLease.RetainExecutionLockDuringVerification = true;
                    return rerun(fallbackLease, tests, token);
                case DotnetBuildLeaseAcquisition.SlotsBusy { WaitDuration: { } elapsed }:
                    return Unavailable(tests, string.Create(CultureInfo.InvariantCulture,
                        $"slot-wait-timeout waitedMs={(long)elapsed.TotalMilliseconds} limitMs={(long)limit.TotalMilliseconds}"));
                case DotnetBuildLeaseAcquisition.BuildLockBlocked blocked:
                    throw new BuildLockBlockedException(blocked.Attribution);
                default:
                    throw new InvalidOperationException("Confirmation slot wait ended without a terminal result.");
            }
        }
    }

    internal static IReadOnlyDictionary<string, MainFullVerificationRerun> RunFocused(
        IGoalAcceptanceVerifier verifier, string checkout, DotnetBuildEnvironmentLease lease, OrchestratorWorkspace workspace,
        IReadOnlyList<AcceptanceCheckResult> checks, IReadOnlyList<string> tests, CancellationToken cancellationToken)
    {
        var failedChecks = checks.Where(check => !check.Passed && !check.Advisory).ToArray();
        var confirmations = new Dictionary<string, MainFullVerificationRerun>(StringComparer.Ordinal);
        var selectable = new List<string>();
        foreach (var test in tests.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (ConductorAcceptanceCohortFocusedAttribution.TrySelect([test], failedChecks) is null)
                confirmations.Add(test, new(MainFullVerificationRerunStatus.Unavailable, "focused selection unavailable"));
            else
                selectable.Add(test);
        }

        foreach (var batch in selectable.Chunk(AcceptanceFailureAttributionPlanner.MaxCandidateRerunIdentities))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var selection = ConductorAcceptanceCohortFocusedAttribution.TrySelect(batch, failedChecks)
                ?? throw new InvalidOperationException("A batch of individually selectable confirmation identities must be selectable.");

            // Read test rows while the focused execution owner still holds its artifacts.
            IReadOnlyDictionary<string, MainFullVerificationRerun>? confirmation = null;
            AcceptanceExecutionRunner.RunFocusedVerification(verifier, checkout, goalId: null, selection.Request,
                lease.Environment.BuildPermitIndex, lease, runBaselineArm: false, cancellationToken,
                workspace.IntegrationBranch, workspace.OrchestratorDirectory,
                projectHomeDirectory: workspace.ProjectHomeDirectoryOrNull,
                observeFocusedResult: result => confirmation = Classify(result, batch),
                excludeFullVerificationOnly: false);
            foreach (var (test, result) in confirmation ?? Unavailable(batch, null))
                confirmations.Add(test, result);
        }

        return confirmations;
    }

    internal static IReadOnlyDictionary<string, MainFullVerificationRerun> Classify(FocusedEvidenceRunResult result,
        IReadOnlyList<string> tests)
    {
        // The rows resolve individual tests even when only part of the selection ran.
        var focused = ConductorAcceptanceCohortFocusedAttribution.Interpret(result, minimumExecutedTestCount: 1);
        if (focused.Kind != ConductorCohortFocusedPassKind.Executed ||
            result.OutcomeReason == FindingEvidenceOutcomeReason.CandidateInconclusive)
            return Unavailable(tests, focused.Detail ?? result.Summary);

        var outcomesByTest = focused.TestResultPaths.SelectMany(ProspectiveEvidenceTrxRows.Read)
            .ToLookup(row => AcceptanceTrxTestIdentityResolver.NormalizeSelector(row.FullIdentity),
                row => row.Outcome?.Trim(), StringComparer.Ordinal);
        return tests.ToDictionary(test => test, test => ClassifyOutcomes(outcomesByTest[test]), StringComparer.Ordinal);
    }

    private static MainFullVerificationRerun ClassifyOutcomes(IEnumerable<string?> outcomes)
    {
        if (outcomes.Contains("Failed", StringComparer.OrdinalIgnoreCase))
            return new(MainFullVerificationRerunStatus.Confirmed);
        if (outcomes.Any() &&
            outcomes.All(outcome => string.Equals(outcome, "Passed", StringComparison.OrdinalIgnoreCase)))
            return new(MainFullVerificationRerunStatus.Unconfirmed);
        return new(MainFullVerificationRerunStatus.Unavailable, "focused result lacks a decisive outcome for the test");
    }

    private static IReadOnlyDictionary<string, MainFullVerificationRerun> Unavailable(IReadOnlyList<string> tests, string? detail)
    {
        var result = new MainFullVerificationRerun(MainFullVerificationRerunStatus.Unavailable, detail);
        return tests.ToDictionary(test => test, _ => result, StringComparer.Ordinal);
    }
}
