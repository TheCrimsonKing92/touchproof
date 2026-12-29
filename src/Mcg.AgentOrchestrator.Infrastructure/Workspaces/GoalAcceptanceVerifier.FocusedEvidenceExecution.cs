using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;
using AcceptanceManifestCheck = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class FocusedEvidenceExecution
{
    internal const string ArmTimingPhase = "focused-arm-timing";
    internal delegate Task<FocusedEvidenceArmRunResult> FocusedEvidenceArmRunner(
        FindingEvidenceArm arm,
        string sha,
        string worktreePath,
        GoalId? goalId,
        IReadOnlyList<AcceptanceManifestCheck> focusedChecks,
        FocusedEvidenceCoverage coverage,
        int? stableSlotIndex,
        DotnetBuildEnvironmentLease? stableSlotLease,
        DotnetBuildEnvironment? executionEnvironment,
        CancellationToken cancellationToken,
        bool continueAfterFailure = false,
        IAcceptanceRunExecutionContext? executionOwner = null,
        bool armContextApplied = false);

    internal delegate Task<FocusedEvidenceArmRunResult> RoutedFocusedEvidenceArmRunner(
        FindingEvidenceArm arm,
        string sha,
        string worktreePath,
        GoalId? goalId,
        IReadOnlyList<AcceptanceManifestCheck> focusedChecks,
        FocusedEvidenceCoverage coverage,
        int? stableSlotIndex,
        DotnetBuildEnvironmentLease? stableSlotLease,
        DotnetBuildEnvironment? executionEnvironment,
        CancellationToken cancellationToken,
        bool continueAfterFailure,
        IAcceptanceRunExecutionContext? executionOwner,
        bool armContextApplied,
        GoalId? remoteRoutingGoalId);

    internal static FocusedEvidenceArmRunner BindFocusedArmRouting(
        RoutedFocusedEvidenceArmRunner runArm, GoalId? remoteRoutingGoalId) =>
        (arm, sha, path, buildGoalId, checks, coverage, slotIndex, lease, environment, token, keepGoing, owner, applied) =>
            runArm(arm, sha, path, buildGoalId, checks, coverage, slotIndex, lease, environment, token, keepGoing, owner,
                applied, remoteRoutingGoalId);

    internal delegate Task<FocusedEvidenceArmRunResult> FocusedEvidenceBaselineArmRunner(
        string candidateWorktreePath,
        string? baselineSha,
        GoalId? goalId,
        IReadOnlyList<AcceptanceManifestCheck> focusedChecks,
        FocusedEvidenceCoverage coverage,
        int? stableSlotIndex,
        DotnetBuildEnvironmentLease? stableSlotLease,
        CancellationToken cancellationToken,
        bool classifyMissingSelectionsAsAbsent = false,
        IAcceptanceRunExecutionContext? executionOwner = null,
        bool partitionCandidateOnlySelections = false);

    internal delegate Task<FocusedEvidenceRunResult> SourceRevertedEvidenceAppender(
        FocusedEvidenceRunResult evidence, FindingEvidenceNegativeControl? mode,
        string worktreePath, GoalId? goalId, IReadOnlyList<AcceptanceManifestCheck> checks,
        FocusedEvidenceCoverage coverage, int? stableSlotIndex,
        DotnetBuildEnvironmentLease? stableSlotLease, IAcceptanceRunExecutionContext executionOwner,
        string? mergeBase = null, IReadOnlyList<string>? revertPaths = null, FindingEvidenceMutation? mutation = null, IReadOnlyList<string>? declaredPaths = null);

    internal static async Task<FocusedEvidenceRunResult> RunFocusedEvidenceAsync(
        Func<string, GoalId?, string, IAcceptanceFocusedVerificationOwner, FindingEvidenceNegativeControl, int?, DotnetBuildEnvironmentLease?, bool, IReadOnlyList<string>?, FindingEvidenceMutation?, IReadOnlyList<string>?, Task<FocusedEvidenceRunResult>> runNegativeControlFocusedEvidenceOwned,
        Func<string, GoalId?, string, IAcceptanceFocusedVerificationOwner, int?, DotnetBuildEnvironmentLease?, bool, Task<FocusedEvidenceRunResult>> runFocusedEvidenceOwned,
        string worktreePath,
        GoalId? goalId,
        string request,
        int? stableSlotIndex = null,
        DotnetBuildEnvironmentLease? stableSlotLease = null,
        bool runBaselineArm = false,
        CancellationToken cancellationToken = default,
        FindingEvidenceNegativeControl? negativeControl = null, IReadOnlyList<string>? revertPaths = null, FindingEvidenceMutation? mutation = null, IReadOnlyList<string>? declaredPaths = null)
    {
        if (mutation is not null && negativeControl != FindingEvidenceNegativeControl.RevertSrc)
            throw new ArgumentException("mutation requires negative_control 'revert-src'");
        var executionOwner = AcceptanceExecutionOwners.CreateFocusedVerification(
            worktreePath, goalId, stableSlotIndex, cancellationToken);
        await using (executionOwner.ConfigureAwait(false))
        {
            if (negativeControl is { } mode)
                return await runNegativeControlFocusedEvidenceOwned(worktreePath, goalId, request,
                    executionOwner, mode, stableSlotIndex, stableSlotLease, runBaselineArm, revertPaths, mutation, declaredPaths).ConfigureAwait(false);
            return await runFocusedEvidenceOwned(
                worktreePath, goalId, request, executionOwner, stableSlotIndex,
                stableSlotLease, runBaselineArm).ConfigureAwait(false);
        }
    }

    internal static Task<FocusedEvidenceRunResult> RunFocusedEvidenceOwnedAsync(
        Action ensureTestOverridesUnchanged,
        Func<AcceptanceFocusedVerificationOwner, string, GoalId?, string, int?, DotnetBuildEnvironmentLease?, bool, Task<FocusedEvidenceRunResult>> executeFocusedVerification,
        string worktreePath,
        GoalId? goalId,
        string request,
        IAcceptanceFocusedVerificationOwner executionOwner,
        int? stableSlotIndex = null,
        DotnetBuildEnvironmentLease? stableSlotLease = null,
        bool runBaselineArm = false)
    {
        ensureTestOverridesUnchanged();
        return executionOwner is AcceptanceFocusedVerificationOwner owner
            ? executeFocusedVerification(owner, worktreePath, goalId, request, stableSlotIndex, stableSlotLease, runBaselineArm)
            : throw new ArgumentException("A focused-verification execution owner is required.", nameof(executionOwner));
    }

    internal static async Task<FocusedEvidenceRunResult> RunOwnedFocusedEvidenceAsync(
        IAcceptanceRunExecutionContext? executionContext,
        FocusedEvidenceArmRunner runFocusedEvidenceArm,
        FocusedEvidenceBaselineArmRunner runBaselineFocusedEvidenceArm,
        SourceRevertedEvidenceAppender addSourceRevertedEvidence,
        Func<string, string?> resolveFocusedEvidenceMergeBase,
        string worktreePath,
        GoalId? goalId,
        string request,
        int? stableSlotIndex = null,
        DotnetBuildEnvironmentLease? stableSlotLease = null,
        bool runBaselineArm = false,
        CancellationToken cancellationToken = default,
        FindingEvidenceNegativeControl? negativeControl = null, IReadOnlyList<string>? revertPaths = null, FindingEvidenceMutation? mutation = null, IReadOnlyList<string>? declaredPaths = null,
        SourceRevertedEvidenceContinuation? continuation = null)
    {
        var executionOwner = (AcceptanceFocusedVerificationOwner)(executionContext ?? throw new InvalidOperationException(
            "Focused verification execution context was not supplied."));
        var engineSettings = executionOwner.Settings;

        if (!FocusedEvidenceRequestResolver.TryBuildFocusedEvidenceChecks(
                request,
                engineSettings,
                worktreePath,
                out var focusedChecks,
                out var coverage,
                out var rejection,
                excludeFullVerificationOnly: executionOwner.ExcludeFullVerificationOnly))
        {
            return new FocusedEvidenceRunResult(
                request,
                Accepted: false,
                Passed: false,
                Summary: rejection.Detail,
                Checks: [],
                Rejection: rejection);
        }

        if (focusedChecks.Count == 0 && coverage.DroppedSelections is { Count: > 0 })
            return FocusedEvidenceTraitExcludedSelection.NoRunnableSelection(request, coverage);

        var candidateSha = GoalAcceptanceVerifier.ResolveGitScalar(worktreePath, "rev-parse", "HEAD") ?? "unavailable";
        // Baseline experiments, mutations and implicit reverts keep their original execution path.
        continuation = !runBaselineArm && negativeControl == FindingEvidenceNegativeControl.RevertSrc &&
            revertPaths is { Count: > 0 } && mutation is null ? continuation : null;
        var continuationIdentity = continuation is null ? string.Empty : SourceRevertedEvidenceContinuation.Fingerprint(new
        {
            Candidate = candidateSha, Request = request, Checks = focusedChecks, Settings = engineSettings,
            Coverage = coverage, Control = negativeControl,
            Revert = revertPaths is null ? null : FindingEvidenceRevertPaths.Canonicalize(revertPaths),
            Declared = declaredPaths?.Order(StringComparer.Ordinal).ToArray(),
            Baseline = resolveFocusedEvidenceMergeBase(worktreePath),
            executionOwner.ProjectHomeDirectory,
            Runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            OS = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            Architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture
        });
        FocusedEvidenceRunResult? retained = null;
        if (continuation is not null)
        {
            var status = GitCli.Run(worktreePath, "status", "--porcelain", "--untracked-files=all");
            if (status.Succeeded && !status.DrainTimedOut && GitCli.ParseCommitWorthyStatusPaths(status.Output).Length == 0)
                retained = continuation.Resume(continuationIdentity);
        }
        FocusedEvidenceArmRunResult candidate;
        if (runBaselineArm)
        {
            EmitFocusedEvidenceArmStarted(FindingEvidenceArm.Candidate, candidateSha);
        }

        try
        {
            candidate = retained?.Arms?.Single(arm => arm.Arm == FindingEvidenceArm.Candidate) ??
                await MeasureArm(FindingEvidenceArm.Candidate, () => runFocusedEvidenceArm(
                FindingEvidenceArm.Candidate,
                candidateSha,
                worktreePath,
                goalId,
                focusedChecks,
                coverage,
                stableSlotIndex,
                stableSlotLease,
                executionEnvironment: null,
                cancellationToken: executionOwner.CancellationToken,
                continueAfterFailure: true,
                executionOwner: executionOwner)).ConfigureAwait(false);
        }
        catch (Exception ex) when (runBaselineArm)
        {
            EmitFocusedEvidenceArmFailed(FindingEvidenceArm.Candidate, candidateSha, ex);
            throw;
        }

        if (runBaselineArm)
        {
            EmitFocusedEvidenceArmResolved(candidate);
        }

        if (CrosswalkSelectorResolution.TryBuildRejection(request, focusedChecks, candidate.Checks, out var crosswalkRejection))
        {
            return new FocusedEvidenceRunResult(request, Accepted: false, Passed: false,
                Summary: crosswalkRejection.Detail, Checks: candidate.Checks, Rejection: crosswalkRejection, Coverage: coverage);
        }

        if (!runBaselineArm)
        {
            if (candidate.Disposition == FindingEvidenceArmDisposition.Green)
            {
                executionOwner.MarkSuccessful();
            }

            var candidateEvidence = new FocusedEvidenceRunResult(
                request,
                Accepted: true,
                Passed: candidate.Disposition == FindingEvidenceArmDisposition.Green,
                Summary: candidate.Summary,
                Checks: candidate.Checks,
                Coverage: coverage,
                Arms: [candidate],
                OutcomeReason: candidate.Disposition switch
                {
                    FindingEvidenceArmDisposition.Green => FindingEvidenceOutcomeReason.ValidEvidence,
                    FindingEvidenceArmDisposition.Red => FindingEvidenceOutcomeReason.CandidateRed,
                    FindingEvidenceArmDisposition.ApparatusFailure => FindingEvidenceOutcomeReason.ApparatusFailure,
                    _ => FindingEvidenceOutcomeReason.CandidateInconclusive
                });
            if (retained is null && candidateEvidence.IsValidEvidence)
                continuation?.Observe(continuationIdentity, candidateEvidence);
            try
            {
                return await addSourceRevertedEvidence(candidateEvidence, negativeControl, worktreePath, goalId, focusedChecks, coverage,
                    stableSlotIndex, stableSlotLease, executionOwner, revertPaths: revertPaths, mutation: mutation, declaredPaths: declaredPaths).ConfigureAwait(false);
            }
            catch (DotnetBuildSlotsBusyException)
            {
                continuation?.Deferred();
                throw;
            }
        }

        var baselineSha = resolveFocusedEvidenceMergeBase(worktreePath);
        EmitFocusedEvidenceArmStarted(FindingEvidenceArm.Baseline, baselineSha ?? "unavailable");
        FocusedEvidenceArmRunResult baseline;
        try
        {
            baseline = await MeasureArm(FindingEvidenceArm.Baseline, () => runBaselineFocusedEvidenceArm(
                worktreePath,
                baselineSha,
                goalId,
                focusedChecks,
                coverage,
                stableSlotIndex,
                stableSlotLease,
                executionOwner.CancellationToken,
                executionOwner: executionOwner,
                partitionCandidateOnlySelections: true)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            EmitFocusedEvidenceArmFailed(FindingEvidenceArm.Baseline, baselineSha ?? "unavailable", ex);
            throw;
        }

        EmitFocusedEvidenceArmResolved(baseline);
        var outcomeReason = ClassifyFocusedEvidenceExperiment(candidate, baseline);
        EmitFocusedEvidenceClassification(candidate, baseline, outcomeReason);
        var summary =
            $"focused evidence {FindingEvidenceOutcomeReasonJsonConverter.ToWireValue(outcomeReason)}; " +
            $"candidate={ArmDispositionWireValue(candidate.Disposition)} ({candidate.Summary}); " +
            $"baseline={ArmDispositionWireValue(baseline.Disposition)} ({baseline.Summary})";
        var evidence = new FocusedEvidenceRunResult(
            request,
            Accepted: true,
            Passed: candidate.Disposition == FindingEvidenceArmDisposition.Green,
            Summary: summary,
            Checks: candidate.Checks,
            Coverage: coverage,
            Arms: [candidate, baseline],
            OutcomeReason: outcomeReason);
        if (candidate.Disposition == FindingEvidenceArmDisposition.Green)
        {
            executionOwner.MarkSuccessful();
        }

        return await addSourceRevertedEvidence(evidence, negativeControl, worktreePath, goalId,
            focusedChecks, coverage, stableSlotIndex, stableSlotLease, executionOwner, baselineSha, revertPaths, mutation, declaredPaths).ConfigureAwait(false);

        async Task<FocusedEvidenceArmRunResult> MeasureArm(FindingEvidenceArm arm, Func<Task<FocusedEvidenceArmRunResult>> run)
        {
            var startedAt = DateTimeOffset.UtcNow;
            var started = Stopwatch.GetTimestamp();
            FocusedEvidenceArmRunResult? result = null;
            try
            {
                result = await run().ConfigureAwait(false);
                return result;
            }
            finally
            {
                var elapsed = Stopwatch.GetElapsedTime(started);
                var observed = DateTimeOffset.UtcNow;
                try
                {
                    executionOwner.ReportProgress(new(goalId?.Value, ArmTimingPhase, arm.ToString(), stableSlotIndex,
                        Environment.ProcessId, null, startedAt, observed, observed, elapsed, 0, string.Empty,
                        PhaseBreakdown: ReadArmPhaseBreakdown(result?.Checks, elapsed),
                        Outcome: result is null ? "partial" : "executed"));
                }
                catch
                {
                    // Progress reporting cannot replace the arm result or its exception.
                }
            }
        }
    }

    internal static AcceptanceGatePhaseBreakdown? ReadArmPhaseBreakdown(
        IReadOnlyList<AcceptanceCheckResult>? checks, TimeSpan elapsed)
    {
        if (checks is not { Count: > 0 }) return null;
        var samples = checks.Select(ReadCheckPhases).ToArray();
        var phases = new List<AcceptanceGatePhaseDuration>(2);
        AddMeasuredPhase("build", samples.Select(sample => sample.Build));
        AddMeasuredPhase("test", samples.Select(sample => sample.Test));
        if (phases.Count == 0) return null;
        // The splits describe measured check work. Arm wall time also includes checkout,
        // scheduling and receipt work, and multiple checks can overlap.
        var measured = TimeSpan.FromTicks(phases.Sum(phase => phase.Duration.Ticks));
        return new(ArmTimingPhase, "executed", elapsed, TimeSpan.Zero, measured,
            elapsed > measured ? elapsed - measured : TimeSpan.Zero, phases);

        void AddMeasuredPhase(string name, IEnumerable<TimeSpan?> durations)
        {
            var observed = durations.ToArray();
            if (observed.All(duration => duration.HasValue))
                phases.Add(new(name, TimeSpan.FromTicks(observed.Sum(duration => duration!.Value.Ticks))));
        }

        static (TimeSpan? Build, TimeSpan? Test) ReadCheckPhases(AcceptanceCheckResult check)
        {
            if (check.FailureClassification == AcceptanceFailureClassifications.BuildPhaseTimeout &&
                check.DurationMilliseconds is >= 0 and var milliseconds)
                return (TimeSpan.FromMilliseconds(milliseconds), null);
            if (check.CompletionDecision?.TimedOut != true) return default;
            // The MTP timeout receipt emits whole seconds and uses zero when no sample exists.
            var match = Regex.Match(check.ResultSummary ?? "",
                @"^build-phase elapsed: ([0-9]+)s; test-phase elapsed: ([0-9]+)s(?:;|$)",
                RegexOptions.CultureInvariant);
            return match.Success ? (ReadSeconds(match.Groups[1]), ReadSeconds(match.Groups[2])) : default;
        }

        static TimeSpan? ReadSeconds(Group group) =>
            int.TryParse(group.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds > 0
                ? TimeSpan.FromSeconds(seconds) : null;
    }

    internal static async Task<FocusedEvidenceArmRunResult> RunFocusedEvidenceArmWithReceiptAsync(
        Func<IAcceptanceRunExecutionContext, FocusedEvidenceArmRunner> scopeFocusedEvidenceArm,
        Func<string, IReadOnlyList<AcceptanceManifestCheck>, GoalId?, int?, DotnetBuildEnvironmentLease?, DotnetBuildEnvironment?, CancellationToken, bool, IAcceptanceRunExecutionContext?, Task<RemoteFirstFocusedEvidence.Outcome>> runFocusedEvidenceChecks,
        Func<AcceptanceCheckResult, string> captureLimitDetail,
        FindingEvidenceArm arm,
        string sha,
        string worktreePath,
        GoalId? goalId,
        IReadOnlyList<AcceptanceManifestCheck> focusedChecks,
        FocusedEvidenceCoverage coverage,
        int? stableSlotIndex,
        DotnetBuildEnvironmentLease? stableSlotLease,
        DotnetBuildEnvironment? executionEnvironment,
        CancellationToken cancellationToken,
        bool continueAfterFailure = false,
        IAcceptanceRunExecutionContext? executionOwner = null,
        bool armContextApplied = false)
    {
        RemoteFirstFocusedEvidence.ArmReceipt? receipt = null;
        var result = await RunFocusedEvidenceArmAsync(
            scopeFocusedEvidenceArm, RunChecksAsync, captureLimitDetail, arm, sha, worktreePath, goalId,
            focusedChecks, coverage, stableSlotIndex, stableSlotLease, executionEnvironment, cancellationToken,
            continueAfterFailure, executionOwner, armContextApplied).ConfigureAwait(false);

        // A scoped arm returns its own receipt when execution recurses into its context.
        return receipt is null ? result : result with
        {
            ExecutionReceipt = new(receipt.ReceiptId, receipt.CommitSha, receipt.TreeSha)
        };

        async Task<IReadOnlyList<AcceptanceCheckResult>> RunChecksAsync(
            string path, IReadOnlyList<AcceptanceManifestCheck> checks, GoalId? goal, int? slot,
            DotnetBuildEnvironmentLease? lease, DotnetBuildEnvironment? environment, CancellationToken token,
            bool keepGoing, IAcceptanceRunExecutionContext? owner)
        {
            var outcome = await runFocusedEvidenceChecks(path, checks, goal, slot, lease, environment, token,
                keepGoing, owner).ConfigureAwait(false);
            receipt = outcome.Receipt;
            return outcome.Results;
        }
    }

    internal static async Task<FocusedEvidenceArmRunResult> RunFocusedEvidenceArmAsync(
        Func<IAcceptanceRunExecutionContext, FocusedEvidenceArmRunner> scopeFocusedEvidenceArm,
        Func<string, IReadOnlyList<AcceptanceManifestCheck>, GoalId?, int?, DotnetBuildEnvironmentLease?, DotnetBuildEnvironment?, CancellationToken, bool, IAcceptanceRunExecutionContext?, Task<IReadOnlyList<AcceptanceCheckResult>>> runFocusedEvidenceChecks,
        Func<AcceptanceCheckResult, string> captureLimitDetail,
        FindingEvidenceArm arm,
        string sha,
        string worktreePath,
        GoalId? goalId,
        IReadOnlyList<AcceptanceManifestCheck> focusedChecks,
        FocusedEvidenceCoverage coverage,
        int? stableSlotIndex,
        DotnetBuildEnvironmentLease? stableSlotLease,
        DotnetBuildEnvironment? executionEnvironment,
        CancellationToken cancellationToken,
        bool continueAfterFailure = false,
        IAcceptanceRunExecutionContext? executionOwner = null,
        bool armContextApplied = false)
    {
        if (!armContextApplied && executionOwner is not null)
        {
            var armContext = new AcceptanceRunExecutionContextView(
                executionOwner,
                $"{executionOwner.ResultsPrefix}-{arm.ToString().ToLowerInvariant()}",
                GoalAcceptanceVerifier.ResolveGitScalarForExecutionOwner(worktreePath, "rev-parse", "HEAD^{tree}") ?? "unavailable",
                arm == FindingEvidenceArm.Candidate ? null : "baseline");
            return await scopeFocusedEvidenceArm(armContext)(
                arm,
                sha,
                worktreePath,
                goalId,
                focusedChecks,
                coverage,
                stableSlotIndex,
                stableSlotLease,
                executionEnvironment,
                cancellationToken,
                continueAfterFailure,
                armContext,
                armContextApplied: true).ConfigureAwait(false);
        }

        using var toolResolution = GateToolResolutionPreflight.EnterFocusedArm(worktreePath);
        var results = await runFocusedEvidenceChecks(
            worktreePath, focusedChecks, goalId, stableSlotIndex, stableSlotLease,
            executionEnvironment, cancellationToken, continueAfterFailure, executionOwner).ConfigureAwait(false);
        var checks = GoPackageFocusedEvidence.AnnotateResults(focusedChecks, results);
        var checksByName = focusedChecks.ToLookup(check => check.Name, StringComparer.Ordinal);
        checks = checks.Select(AcceptanceMissingToolClassifier.Attach).ToArray();
        checks = checks.Select(check => checksByName[check.Name].ToArray() is [var planned]
            ? check with { TestProjectPath = check.TestProjectPath ?? planned.Project }
            : check).ToArray();
        var disposition = ClassifyFocusedEvidenceArm(checks);
        var notRun = FocusedEvidenceNotRunPlan.Compare(focusedChecks, checks, coverage, continueAfterFailure, worktreePath);
        if (notRun.Checks.Count > 0 && disposition == FindingEvidenceArmDisposition.Green)
            disposition = FindingEvidenceArmDisposition.Inconclusive;
        var failed = checks.FirstOrDefault(check => !check.Passed);
        var receiptPaths = checks
            .SelectMany(check => check.TestResultPaths ?? [])
            .Concat(checks.Select(check => check.ArtifactsPath ?? string.Empty))
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var planSummary = GoalAcceptanceVerifier.FormatFocusedEvidencePlanSummary(coverage) +
            FocusedEvidenceTraitExcludedSelection.FormatDropped(coverage) +
            FocusedEvidenceAllSkippedSelection.FormatSummary(checks);
        var summary = failed is null
            ? $"{checks.Count} check(s) passed; {planSummary}; receipts: {GoalAcceptanceVerifier.FormatReceiptPaths(receiptPaths)}"
            : disposition == FindingEvidenceArmDisposition.ApparatusFailure
                ? $"focused selection apparatus failure: {failed.Name}{captureLimitDetail(failed)}; {planSummary}; receipts: {GoalAcceptanceVerifier.FormatReceiptPaths(receiptPaths)}"
            : $"{failed.Name}{captureLimitDetail(failed)} exit {failed.ExitCode}; {planSummary}; receipts: {GoalAcceptanceVerifier.FormatReceiptPaths(receiptPaths)}";
        summary = notRun.AppendSummary(summary);
        return new FocusedEvidenceArmRunResult(
            arm,
            sha,
            disposition,
            Accepted: true,
            Passed: disposition == FindingEvidenceArmDisposition.Green,
            summary,
            checks, NotRunSelections: notRun.Selections);
    }

    internal static AcceptanceCheckResult AttachZeroTestFilter(
        AcceptanceManifestCheck planned, AcceptanceCheckResult check, IReadOnlyList<string> launchArguments)
    {
        var filter = ReadZeroTestFilter(planned, check, launchArguments);
        return filter is null ? check : check with { FocusedEvidenceZeroTestFilter = filter };
    }

    private static string? ReadZeroTestFilter(
        AcceptanceManifestCheck planned, AcceptanceCheckResult check, IReadOnlyList<string> launchArguments)
    {
        // Zero executed can also mean every discovered test was skipped. Use the completed
        // shard's discovery evidence and exclude tooling, timeout and receipt failures.
        if (!planned.IsFocusedEvidenceSelection || check.Passed ||
            check.CompletionDecision is not { TimedOut: false, DiscoveredTestCount: 0, ExecutedTestCount: 0,
                FailedPredicate: AcceptanceShardCompletionPredicates.ZeroTests or
                    AcceptanceFailureClassifications.FocusedSelectionApparatusFailure } completion ||
            check.FailureClassification is AcceptanceFailureClassifications.MissingTool or
                AcceptanceFailureClassifications.BuildPhaseTimeout or AcceptanceFailureClassifications.FocusedSelectionReceiptUnreadable)
            return null;

        // MTP uses exit 8 when no tests run. A failed TRX otherwise needs its existing failure route.
        if (completion.TrxOutcome is not ("Passed" or "Completed") &&
            !(completion.TrxOutcome == "Failed" && planned.Runner == "mtp" && completion.ExitCode == 8))
            return null;

        if (planned.Runner != "mtp")
        {
            for (var index = launchArguments.Count - 2; index >= 0; index--)
                if (launchArguments[index].Equals("--filter", StringComparison.OrdinalIgnoreCase))
                    return launchArguments[index + 1];
            return null;
        }

        // Report the native option/value pairs in the order they reached the test host.
        var filters = new List<string>();
        for (var index = 0; index < launchArguments.Count - 1; index++)
        {
            if (!launchArguments[index].StartsWith("--filter-", StringComparison.OrdinalIgnoreCase)) continue;
            filters.Add(launchArguments[index]);
            filters.Add(launchArguments[++index]);
        }
        return filters.Count == 0 ? null : string.Join(' ', filters);
    }

    internal static async Task<FocusedEvidenceArmRunResult> RunBaselineFocusedEvidenceArmAsync(
        FocusedEvidenceArmRunner runFocusedEvidenceArm,
        Func<string> getFocusedEvidenceBaselineRoot,
        Func<string, string?> tryLabelFocusedEvidenceBaselineWorktree,
        Func<IReadOnlyList<AcceptanceManifestCheck>, string, string, bool, bool, AcceptanceFailureAttributionPlanner.BaselineSourceSelectionPlan> selectBaselineFocusedChecks,
        Func<FocusedEvidenceArmRunResult, IReadOnlyList<AcceptanceCheckResult>, FocusedEvidenceArmRunResult> combineFindingBaselineArm,
        DotnetBuildStorageRoot storageRoot,
        string candidateWorktreePath,
        string? baselineSha,
        GoalId? goalId,
        IReadOnlyList<AcceptanceManifestCheck> focusedChecks,
        FocusedEvidenceCoverage coverage,
        int? stableSlotIndex,
        DotnetBuildEnvironmentLease? stableSlotLease,
        CancellationToken cancellationToken,
        bool classifyMissingSelectionsAsAbsent = false,
        IAcceptanceRunExecutionContext? executionOwner = null,
        bool partitionCandidateOnlySelections = false,
        string? retainedResultsRoot = null)
    {
        if (string.IsNullOrWhiteSpace(baselineSha))
        {
            return InconclusiveBaseline("baseline merge-base could not be resolved");
        }

        var requestedBaseline = baselineSha.Trim();
        var candidateHeadRead = GitCli.Run(candidateWorktreePath, GitCli.DefaultTimeoutMilliseconds,
            "rev-parse", "--verify", "HEAD");
        var candidateHead = candidateHeadRead.Output.Trim();
        if (!candidateHeadRead.Succeeded || candidateHeadRead.DrainTimedOut || candidateHead.Length == 0)
        {
            return InconclusiveBaseline(
                $"candidate worktree HEAD could not be resolved for comparison with baseline commit {requestedBaseline}",
                requestedBaseline);
        }

        var baselineRead = GitCli.Run(candidateWorktreePath, GitCli.DefaultTimeoutMilliseconds,
            "rev-parse", "--verify", "--quiet", "--end-of-options", $"{requestedBaseline}^{{commit}}");
        var baselineIdentity = baselineRead.Succeeded && !baselineRead.DrainTimedOut
            ? baselineRead.Output.Trim()
            : requestedBaseline;
        if (string.Equals(baselineIdentity, candidateHead, StringComparison.OrdinalIgnoreCase))
        {
            return InconclusiveBaseline(
                $"requested baseline {requestedBaseline} resolves to the candidate commit {candidateHead}",
                candidateHead);
        }

        var baselineRoot = getFocusedEvidenceBaselineRoot();
        Directory.CreateDirectory(baselineRoot);
        var baselinePath = Path.Combine(
            baselineRoot,
            $"{(goalId?.Value ?? "operator")[..Math.Min(8, (goalId?.Value ?? "operator").Length)]}-{Guid.NewGuid():N}");
        var add = GitCli.Run(
            candidateWorktreePath,
            "worktree", "add", "--detach", baselinePath, baselineSha);
        if (!add.Succeeded)
        {
            TryDeleteFocusedEvidenceBaselineDirectory(baselineRoot, baselinePath);
            return InconclusiveBaseline(
                $"baseline worktree could not be created: {GoalAcceptanceVerifier.TrimForReceipt(add.Error)}",
                baselineSha);
        }

        DotnetBuildEnvironment? baselineEnvironment = null;
        GoalId? baselineEnvironmentId = null;
        try
        {
            if (tryLabelFocusedEvidenceBaselineWorktree(baselinePath) is { } integrityFailure)
            {
                return InconclusiveBaseline(integrityFailure, baselineSha);
            }

            var executedSha = GoalAcceptanceVerifier.ResolveGitScalar(baselinePath, "rev-parse", "HEAD");
            if (string.IsNullOrWhiteSpace(executedSha) ||
                !string.Equals(executedSha, requestedBaseline, StringComparison.OrdinalIgnoreCase))
            {
                return InconclusiveBaseline(
                    $"baseline worktree HEAD {executedSha ?? "unavailable"} does not match requested commit {baselineSha}",
                    executedSha ?? "unavailable");
            }

            var sourcePlan = selectBaselineFocusedChecks(
                focusedChecks, executedSha, baselinePath,
                classifyMissingSelectionsAsAbsent, partitionCandidateOnlySelections);

            // The baseline owns a fresh artifact environment. Sharing candidate artifacts could make
            // a structurally broken baseline look like a meaningful RED arm.
            FocusedEvidenceArmRunResult executedArm;
            if (sourcePlan.ExecutableChecks.Count == 0)
            {
                executedArm = new FocusedEvidenceArmRunResult(
                    FindingEvidenceArm.Baseline,
                    executedSha,
                    FindingEvidenceArmDisposition.Inconclusive,
                    Accepted: true,
                    Passed: false,
                    "no focused baseline checks required execution",
                    []);
            }
            else
            {
                baselineEnvironmentId = GoalId.New();
                baselineEnvironment = DotnetBuildEnvironmentManager.CreateAttempt(
                    baselineEnvironmentId,
                    $"focused-evidence-baseline-{executedSha[..Math.Min(8, executedSha.Length)]}", storageRoot: storageRoot);
                executedArm = await runFocusedEvidenceArm(
                    FindingEvidenceArm.Baseline,
                    executedSha,
                    baselinePath,
                    // The verifier binds the owning goal for remote routing. Keep the build goal id
                    // null so the baseline uses its invocation-local artifacts.
                    null,
                    sourcePlan.ExecutableChecks,
                    coverage,
                    stableSlotIndex,
                    stableSlotLease,
                    baselineEnvironment,
                    cancellationToken: cancellationToken,
                    continueAfterFailure: classifyMissingSelectionsAsAbsent,
                    executionOwner: executionOwner).ConfigureAwait(false);
            }

            var combined = partitionCandidateOnlySelections
                ? combineFindingBaselineArm(executedArm, sourcePlan.SourceClassificationChecks)
                : AcceptanceFailureAttributionPlanner.CombineBaselineArm(
                    focusedChecks, executedArm, sourcePlan.SourceClassificationChecks,
                    ClassifyFocusedEvidenceArm);
            return retainedResultsRoot is null ? combined :
                SoloAcceptanceFailureEvidenceWriter.RetainBaseline(combined, retainedResultsRoot);
        }
        finally
        {
            _ = GitCli.Run(candidateWorktreePath, "worktree", "remove", "--force", baselinePath);
            TryDeleteFocusedEvidenceBaselineDirectory(baselineRoot, baselinePath);
            if (baselineEnvironment is not null)
            {
                DotnetBuildEnvironmentManager.TryCleanupSuccessfulRun(baselineEnvironment, storageRoot);
            }

            if (baselineEnvironmentId is not null)
            {
                DotnetBuildEnvironmentManager.TryDeleteGoalArtifacts(baselineEnvironmentId, storageRoot);
            }
        }
    }

    internal static string ResolveBaselineWorktreeRoot(string candidateWorktreePath, GoalId? goalId, string fallbackRoot)
    {
        var candidateParent = Directory.GetParent(candidateWorktreePath);
        // The managed layout preserves the host's executor configuration and capacity state.
        if (goalId is not null && candidateParent?.Name.Equals(GoalWorktrees.DirectoryName, StringComparison.OrdinalIgnoreCase) == true &&
            RemoteLaneExecutorConfiguration.LoadForFocusedEvidence(
                RemoteLaneExecutorConfiguration.ResolveStorePath(candidateWorktreePath)).FocusedEvidence.Mode is "remote-first" or "shadow")
            return candidateParent.FullName;

        return fallbackRoot;
    }

    internal static async Task<RemoteFirstFocusedEvidence.Outcome> RunRoutedChecksAsync(
        AcceptanceFocusedRunBinding? focusedRunBinding,
        IReadOnlyList<AcceptanceManifestCheck> checks,
        GoalId? goalId,
        GoalId? remoteRoutingGoalId,
        IAcceptanceRunExecutionContext? executionOwner,
        Func<IReadOnlyList<AcceptanceManifestCheck>, Task<IReadOnlyList<AcceptanceCheckResult>>> runLocal,
        Func<GoalId?, IAcceptanceRunExecutionContext?, RemoteFocusedEvidenceShadow> startShadow,
        Func<GoalId?, IAcceptanceRunExecutionContext?,
            Func<IReadOnlyList<AcceptanceManifestCheck>, Task<IReadOnlyList<AcceptanceCheckResult>>>,
            Task<RemoteFirstFocusedEvidence.Outcome>> runRemoteFirst)
    {
        // A reproduction owns its fresh output root. Its local build must produce the loaded assembly.
        if (focusedRunBinding is not null)
            return new(await runLocal(checks).ConfigureAwait(false));

        var remoteGoalId = remoteRoutingGoalId ?? goalId;
        var remoteOwner = remoteRoutingGoalId is not null && executionOwner is not null
            ? new FocusedBaselineRemoteExecutionContext(executionOwner)
            : executionOwner;
        await using var shadow = startShadow(remoteGoalId, remoteOwner);
        var batch = await runRemoteFirst(remoteGoalId, remoteOwner, runLocal).ConfigureAwait(false);
        await shadow.CompleteAsync(batch.Results).ConfigureAwait(false);
        return batch;
    }

    // Keep separate remote routing run ids for the candidate and baseline.
    private sealed class FocusedBaselineRemoteExecutionContext(IAcceptanceRunExecutionContext owner)
        : IAcceptanceRunExecutionContext
    {
        public string RunId => owner.RunId + "-baseline";
        public string IntegrationBranch => owner.IntegrationBranch;
        public string ResultsPrefix => owner.ResultsPrefix;
        public string ApparatusReceiptPath => owner.ApparatusReceiptPath;
        public AcceptanceGateEngineSettings Settings => owner.Settings;
        public long TreeOutputStoreMaxBytes => owner.TreeOutputStoreMaxBytes;
        public CancellationToken CancellationToken => owner.CancellationToken;
        public AcceptanceAttemptArtifactCustodyContext? ArtifactCustody => owner.ArtifactCustody;
        public AcceptanceFocusedRunBinding? FocusedRunBinding => owner.FocusedRunBinding;
        public bool ExcludeFullVerificationOnly => owner.ExcludeFullVerificationOnly;
        public string? TreeRevision => owner.TreeRevision;
        public string? EvidenceKind => owner.EvidenceKind;
        public AcceptanceLaneWaitCollector? GetLaneWaitCollector(TimeProvider clock) => owner.GetLaneWaitCollector(clock);
        public AcceptanceInvocationContext CreateInvocation(string name) => owner.CreateInvocation(name);
        public T TrackStarted<T>(T task) where T : Task => owner.TrackStarted(task);
        public void Cancel() => owner.Cancel();
        public void TrackEnvironment(DotnetBuildEnvironment environment) => owner.TrackEnvironment(environment);
        public void MarkSuccessful() => owner.MarkSuccessful();
        public void ReportProgress(AcceptanceGateProgress progress) => owner.ReportProgress(progress);
        public void ReportRemoteLaneEvent(string detail) => owner.ReportRemoteLaneEvent(detail);
        public Func<bool>? ResolveCancellationProbe(bool boundary) => owner.ResolveCancellationProbe(boundary);
        public void ApplyApparatusReceiptEnvironment(IDictionary<string, string?> environment) =>
            owner.ApplyApparatusReceiptEnvironment(environment);
        public Task DrainAsync(CancellationToken cancellationToken = default) => owner.DrainAsync(cancellationToken);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static FindingEvidenceArmDisposition ClassifyFocusedEvidenceArm(
        IReadOnlyList<AcceptanceCheckResult> checks)
    {
        if (checks.Any(IsFocusedEvidenceApparatusFailure))
        {
            return FindingEvidenceArmDisposition.ApparatusFailure;
        }

        if (checks.Count > 0 && checks.All(check => check.Passed))
        {
            return FindingEvidenceArmDisposition.Green;
        }

        return checks
            .Where(check => !check.Passed)
            .Any(check => check.FailingTestIdentities is { Count: > 0 })
                ? FindingEvidenceArmDisposition.Red
                : FindingEvidenceArmDisposition.Inconclusive;
    }

    internal static bool IsFocusedEvidenceApparatusFailure(AcceptanceCheckResult check) =>
        check.FailureClassification is AcceptanceFailureClassifications.FocusedSelectionApparatusFailure or
            AcceptanceFailureClassifications.FocusedSelectionReceiptUnreadable or
            AcceptanceFailureClassifications.MissingTool or AcceptanceFailureClassifications.BuildPhaseTimeout;

    internal static FindingEvidenceOutcomeReason ClassifyFocusedEvidenceExperiment(
        FocusedEvidenceArmRunResult candidate,
        FocusedEvidenceArmRunResult baseline)
    {
        if (candidate.Disposition == FindingEvidenceArmDisposition.ApparatusFailure ||
            baseline.Disposition == FindingEvidenceArmDisposition.ApparatusFailure)
        {
            return FindingEvidenceOutcomeReason.ApparatusFailure;
        }

        return candidate.Disposition switch
        {
            FindingEvidenceArmDisposition.Red => FindingEvidenceOutcomeReason.CandidateRed,
            FindingEvidenceArmDisposition.Inconclusive => FindingEvidenceOutcomeReason.CandidateInconclusive,
            _ => baseline.Disposition switch
            {
                FindingEvidenceArmDisposition.Green => FindingEvidenceOutcomeReason.VacuousEvidence,
                FindingEvidenceArmDisposition.Red => FindingEvidenceOutcomeReason.ValidEvidence,
                _ => FindingEvidenceOutcomeReason.BaselineInconclusive
            }
        };
    }

    internal static void EmitFocusedEvidenceArmStarted(FindingEvidenceArm arm, string sha) =>
        EmitFocusedEvidenceDiagnostic(
            $"FOCUSED_EVIDENCE_ARM arm={arm.ToString().ToLowerInvariant()} state=started sha={GoalAcceptanceVerifier.QuoteProgressToken(sha)}");

    internal static void EmitFocusedEvidenceArmResolved(FocusedEvidenceArmRunResult arm)
    {
        var failingTestCount = arm.Checks.Sum(check => check.FailingTestIdentities?.Count ?? 0);
        var failed = arm.Checks.FirstOrDefault(check => !check.Passed);
        var failureDetail = failed?.OutputTail is { Length: > 0 } outputTail
            ? $" detail={GoalAcceptanceVerifier.QuoteProgressToken(GoalAcceptanceVerifier.TrimForReceipt(outputTail))}"
            : string.Empty;
        EmitFocusedEvidenceDiagnostic(
            $"FOCUSED_EVIDENCE_ARM arm={arm.Arm.ToString().ToLowerInvariant()} state=resolved " +
            $"sha={GoalAcceptanceVerifier.QuoteProgressToken(arm.Sha)} disposition={ArmDispositionWireValue(arm.Disposition)} " +
            $"accepted={arm.Accepted.ToString().ToLowerInvariant()} passed={arm.Passed.ToString().ToLowerInvariant()} " +
            $"checks={arm.Checks.Count} failing_tests={failingTestCount} summary={GoalAcceptanceVerifier.QuoteProgressToken(arm.Summary)}" +
            failureDetail);
    }

    private static void EmitFocusedEvidenceArmFailed(
        FindingEvidenceArm arm,
        string sha,
        Exception exception) =>
        EmitFocusedEvidenceDiagnostic(
            $"FOCUSED_EVIDENCE_ARM arm={arm.ToString().ToLowerInvariant()} state=failed " +
            $"sha={GoalAcceptanceVerifier.QuoteProgressToken(sha)} exception={exception.GetType().Name} " +
            $"detail={GoalAcceptanceVerifier.QuoteProgressToken(GoalAcceptanceVerifier.TrimForReceipt(exception.Message))}");

    private static void EmitFocusedEvidenceClassification(
        FocusedEvidenceArmRunResult candidate,
        FocusedEvidenceArmRunResult baseline,
        FindingEvidenceOutcomeReason outcomeReason) =>
        EmitFocusedEvidenceDiagnostic(
            $"FOCUSED_EVIDENCE_EXPERIMENT state=classified " +
            $"outcome={FindingEvidenceOutcomeReasonJsonConverter.ToWireValue(outcomeReason)} " +
            $"candidate={ArmDispositionWireValue(candidate.Disposition)} " +
            $"baseline={ArmDispositionWireValue(baseline.Disposition)}");

    private static void EmitFocusedEvidenceDiagnostic(string line)
    {
        Console.WriteLine(line);
        Console.Out.Flush();
    }

    private static FocusedEvidenceArmRunResult InconclusiveBaseline(string summary, string sha = "unavailable") =>
        new(
            FindingEvidenceArm.Baseline,
            sha,
            FindingEvidenceArmDisposition.Inconclusive,
            Accepted: false,
            Passed: false,
            summary,
            Checks: []);

    private static string ArmDispositionWireValue(FindingEvidenceArmDisposition disposition) =>
        disposition switch
        {
            FindingEvidenceArmDisposition.Green => "green",
            FindingEvidenceArmDisposition.Red => "red",
            FindingEvidenceArmDisposition.ApparatusFailure => "apparatus-failure",
            _ => "inconclusive"
        };

    internal static void TryDeleteFocusedEvidenceBaselineDirectory(string baselineRoot, string baselinePath)
    {
        try
        {
            var resolvedRoot = Path.GetFullPath(baselineRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var resolvedPath = Path.GetFullPath(baselinePath);
            if (resolvedPath.StartsWith(resolvedRoot, StringComparison.OrdinalIgnoreCase) && Directory.Exists(resolvedPath))
            {
                RecursiveDirectoryRemoval.Delete(resolvedPath);
            }
        }
        catch (IOException)
        {
            // The git worktree removal is authoritative; cleanup is best-effort for partial creation.
        }
        catch (UnauthorizedAccessException)
        {
            // Preserve the evidence result when a stale handle delays temp-directory cleanup.
        }
    }
}
