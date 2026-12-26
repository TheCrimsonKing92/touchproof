using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record SoloRepairCheckRequest(string Key, SoloRepairFinding Finding, string CheckoutSha,
    string BaselineSha, bool RunBaseline, bool AllowCandidatePass, string ProofIdentity, string? GoalId = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SoloRepairLinkedBaseline? LinkedBaseline { get; init; }
}

internal static class SoloRepairCheckRunner
{
    private const string MappedCheckFailure = "A focused batch check failed: ";
    internal const string TimingEvent = "SOLO_REPAIR_CHECK_TIMING";

    internal static SoloRepairCheckReceipt Run(OrchestratorWorkspace workspace, SoloBaselineRepairStore store,
        IGoalAcceptanceVerifier verifier, Func<string, CancellationToken, DotnetBuildEnvironmentLease> acquireStableSlot,
        SoloRepairCheckRequest request)
    {
        var key = request.Key;
        using var ownership = OpenOwnership(workspace.SqliteStatePath, key);
        if (!TryTakeOwnership(ownership)) return new("pending", key, []);
        try
        {
            if (ReadCompletedCheck(workspace, store, key, request.ProofIdentity, request.GoalId) is { } completed) return completed;
            var checkout = CheckoutPath(workspace, key, request.GoalId);
            var deadline = SoloBaselineRepairTransitions.Apply(store, new SoloRepairCheckEvent.Deadline(key), TimeProvider.System);
            if (deadline.IsTerminal)
            {
                RemovePreviousCheckouts(workspace, key);
                return ReadTerminalCheck(workspace, store, request);
            }

            var artifacts = store.ResultDirectory(key);
            var result = ReadStagedResult(workspace, store, request);
            RemovePreviousCheckouts(workspace, key);
            if (result is null)
            {
                try
                {
                    var leaseStarted = Stopwatch.GetTimestamp();
                    using var lease = acquireStableSlot(key, CancellationToken.None);
                    var leaseWait = Stopwatch.GetElapsedTime(leaseStarted);
                    var claim = SoloBaselineRepairTransitions.Apply(store, new SoloRepairCheckEvent.Claim(key), TimeProvider.System);
                    if (claim.IsTerminal) return ReadTerminalCheck(workspace, store, request);
                    RequireCheckTransition(claim, key);
                    var execution = ExecuteSoloRepairCheck(workspace, store, verifier, request, checkout, artifacts, lease, leaseWait);
                    if (CanReadTerminal(execution.Stage)) return ReadTerminalCheck(workspace, store, request);
                    RequireCheckTransition(execution.Stage, key);
                    result = execution.Receipt;
                }
                catch (Exception ex) when (ex is DotnetBuildSlotsBusyException or CohortStableSlotsDeferredException)
                {
                    return new("pending", key, []);
                }
            }
            return CompleteCheck(workspace, store, request, result);
        }
        finally { ownership.ReleaseMutex(); }
    }

    internal static SoloRepairCheckReceipt RunBatch(OrchestratorWorkspace workspace, SoloBaselineRepairStore store,
        IGoalAcceptanceVerifier verifier, Func<string, CancellationToken, DotnetBuildEnvironmentLease> acquireStableSlot,
        SoloRepairCheckBatch batch)
    {
        var ownerships = new List<Mutex>(batch.Members.Count);
        try
        {
            foreach (var member in batch.Members)
            {
                var ownership = OpenOwnership(workspace.SqliteStatePath, member.Request.Key);
                if (!TryTakeOwnership(ownership))
                {
                    ownership.Dispose();
                    return new("pending", batch.Key, []);
                }
                ownerships.Add(ownership);
            }

            // Key the shared checkout to a member so recovery can also remove it after regrouping.
            var checkout = CheckoutPath(workspace, batch.Members[0].Request.Key, batch.GoalId);
            var pending = new List<SoloRepairCheckBatch.Member>();
            foreach (var member in batch.Members)
            {
                var request = member.Request;
                RemovePreviousCheckouts(workspace, request.Key);
                if (ReadCompletedCheck(workspace, store, request.Key, request.ProofIdentity, request.GoalId) is not null) continue;
                var deadline = SoloBaselineRepairTransitions.Apply(store, new SoloRepairCheckEvent.Deadline(request.Key), TimeProvider.System);
                if (deadline.IsTerminal)
                {
                    ReadTerminalCheck(workspace, store, request);
                    continue;
                }
                if (ReadStagedResult(workspace, store, request) is { } receipt)
                    CompleteCheck(workspace, store, request, receipt);
                else
                    pending.Add(member);
            }

            if (pending.Count > 0)
            {
                var leaseStarted = Stopwatch.GetTimestamp();
                using var lease = acquireStableSlot(batch.Key, CancellationToken.None);
                var leaseWait = Stopwatch.GetElapsedTime(leaseStarted);
                var claimed = new List<SoloRepairCheckBatch.Member>(pending.Count);
                foreach (var member in pending)
                {
                    var claim = SoloBaselineRepairTransitions.Apply(store, new SoloRepairCheckEvent.Claim(member.Request.Key), TimeProvider.System);
                    if (claim.IsTerminal)
                    {
                        ReadTerminalCheck(workspace, store, member.Request);
                        continue;
                    }
                    RequireCheckTransition(claim, member.Request.Key);
                    claimed.Add(member);
                }

                if (claimed.Count > 0)
                    ExecuteBatch(workspace, store, verifier, batch, claimed, checkout, lease, leaseWait);
            }
            return new("completed", batch.Key, []);
        }
        catch (Exception ex) when (ex is DotnetBuildSlotsBusyException or CohortStableSlotsDeferredException)
        {
            return new("pending", batch.Key, []);
        }
        finally
        {
            foreach (var ownership in ownerships)
            {
                ownership.ReleaseMutex();
                ownership.Dispose();
            }
        }
    }

    private static SoloRepairCheckReceipt? ReadStagedResult(
        OrchestratorWorkspace workspace, SoloBaselineRepairStore store, SoloRepairCheckRequest request)
    {
        // Recover the verifier output before treating a claim without a SQLite execution record as interrupted.
        var staged = store.ReadCheckExecution(request.Key);
        var artifacts = store.ResultDirectory(request.Key);
        var result = staged?.Proof is { } proof
            ? (ReadSoloRepairResult(artifacts, request.ProofIdentity, proof.Sha256) ??
                new SoloRepairCheckReceipt("unresolved", "The staged focused verifier result is missing.", [])) with { Proof = proof }
            : staged ?? ReadSoloRepairResult(artifacts, request.ProofIdentity);
        PublishTiming(workspace, store, request.Key, request.GoalId, staged?.Timing ?? result?.Timing);
        return result;
    }

    private static SoloRepairCheckReceipt CompleteCheck(OrchestratorWorkspace workspace, SoloBaselineRepairStore store,
        SoloRepairCheckRequest request, SoloRepairCheckReceipt receipt)
    {
        var completion = SoloBaselineRepairTransitions.Apply(store, new SoloRepairCheckEvent.Complete(request.Key, receipt), TimeProvider.System);
        if (completion.Kind == SoloRepairCheckTransitionKind.Rejected && CanReadTerminal(completion))
            return ReadTerminalCheck(workspace, store, request);
        RequireCheckTransition(completion, request.Key);
        return receipt;
    }

    private static bool CanReadTerminal(SoloRepairCheckTransitionOutcome outcome) =>
        outcome.IsTerminal && outcome.Rejection is SoloRepairCheckRejection.None
            or SoloRepairCheckRejection.AlreadyCompleted or SoloRepairCheckRejection.ExpiredLateExecution;

    internal static SoloRepairCheckReceipt? ReadCompletedCheck(OrchestratorWorkspace workspace,
        SoloBaselineRepairStore store, string key, string proofIdentity, string? goalId)
    {
        var receipt = store.ReadVerifiedCheck(key, proofIdentity);
        PublishTiming(workspace, store, key, goalId, receipt?.Timing);
        return receipt;
    }

    private static SoloRepairCheckReceipt ReadTerminalCheck(OrchestratorWorkspace workspace,
        SoloBaselineRepairStore store, SoloRepairCheckRequest request) =>
        ReadCompletedCheck(workspace, store, request.Key, request.ProofIdentity, request.GoalId)
        ?? throw new InvalidOperationException($"Missing terminal Solo repair check {request.Key}.");

    private static void RequireCheckTransition(SoloRepairCheckTransitionOutcome outcome, string key)
    {
        if (outcome.Kind == SoloRepairCheckTransitionKind.Rejected)
            throw new InvalidOperationException($"Solo repair check {key} transition rejected: {outcome.Rejection}.");
    }

    private static (SoloRepairCheckReceipt Receipt, SoloRepairCheckTransitionOutcome Stage) ExecuteSoloRepairCheck(OrchestratorWorkspace workspace,
        SoloBaselineRepairStore store, IGoalAcceptanceVerifier verifier, SoloRepairCheckRequest request,
        string checkout, string artifacts, DotnetBuildEnvironmentLease lease, TimeSpan leaseWait, bool shared = false)
    {
        var root = workspace.ExecutionDirectory;
        var (key, finding, checkoutSha, baselineSha, runBaseline, allowCandidatePass, proofIdentity, goalId) = request;
        var measurements = new CheckMeasurements(leaseWait, shared,
            checkout != RemoteCheckoutPath(workspace, key) || !UsesRemoteFocusedProject(finding));
        SoloRepairCheckTiming? timing = null;
        try
        {
            SoloRepairCheckReceipt? receipt = null;
            var observedResult = false;
            try
            {
                Directory.CreateDirectory(artifacts);
                var focusedFinding = SoloAcceptanceFailureReceiptReader.BindRetainedRepairRequest(finding);
                using var qos = HostedVerifierRunQos.Begin(workspace);
                measurements.Prepare(() => PrepareCheckout(workspace, key, checkout, checkoutSha));
                if (ReadZeroSelection(checkout, checkoutSha, focusedFinding.Project, focusedFinding.Identity, focusedFinding.Request) is { } empty)
                {
                    observedResult = true;
                    timing = measurements.Snapshot();
                    receipt = WriteSoloRepairResult(artifacts, proofIdentity, empty, timing);
                }
                else if (runBaseline && request.LinkedBaseline is { } link &&
                    SoloBaselineRepairStore.SameExecutionHost(link.Host,
                        ExpectedFocusedHost(workspace, checkout, key, focusedFinding)) &&
                    ReadEligibleBaseline(link))
                {
                    try
                    {
                        ExecuteFocusedInCheckout(workspace, verifier, checkout, focusedFinding.Request!, goalId, false, lease, measurements,
                            result =>
                            {
                                var interpreted = Interpret(() => SoloAcceptanceFailureReceiptReader.ReadRepairCheck(result,
                                    FindingEvidenceArm.Candidate, checkoutSha, focusedFinding, artifacts));
                                var reuse = ConfirmReuse(link, interpreted, result);
                                if (reuse is null) return;
                                observedResult = true;
                                timing = measurements.Snapshot(result, reused: true);
                                receipt = WriteSoloRepairResult(artifacts, proofIdentity, reuse, timing,
                                    result, runBaseline: true, linkedBaseline: link);
                            });
                    }
                    catch (Exception ex) when (!observedResult &&
                        ex is not (DotnetBuildSlotsBusyException or CohortStableSlotsDeferredException) &&
                        SoloAcceptanceFailureReceiptReader.IsRepairEvidenceError(ex))
                    {
                        // A candidate probe could not establish reuse. The ordinary invocation can still verify both arms.
                    }
                }
                if (receipt is null)
                    ExecuteFocusedInCheckout(workspace, verifier, checkout, focusedFinding.Request!, goalId, runBaseline, lease, measurements,
                        result =>
                        {
                            observedResult = true;
                            var interpreted = Interpret(() => runBaseline
                                    ? SoloAcceptanceFailureReceiptReader.ReadRepairAttribution(result, checkoutSha, baselineSha,
                                        focusedFinding, artifacts, allowCandidatePass)
                                    : SoloAcceptanceFailureReceiptReader.ReadRepairCheck(result, FindingEvidenceArm.Candidate,
                                        checkoutSha, focusedFinding, artifacts));
                            timing = measurements.Snapshot(result);
                            receipt = WriteSoloRepairResult(artifacts, proofIdentity, interpreted, timing, result, runBaseline);
                        });
            }
            catch (Exception ex) when (!observedResult && ex is not (DotnetBuildSlotsBusyException or CohortStableSlotsDeferredException) &&
                SoloAcceptanceFailureReceiptReader.IsRepairEvidenceError(ex))
            {
                timing = measurements.Snapshot();
                Directory.CreateDirectory(artifacts);
                receipt = WriteSoloRepairResult(artifacts, proofIdentity, new("unresolved", ex.Message, []), timing);
            }
            // Record verifier evidence before releasing the checkout or acknowledging the check.
            var stage = StageResult(workspace, store, request, receipt!, timing!);
            return (receipt!, stage);
        }
        finally { RemoveSoloRepairCheckout(root, checkout); }
    }

    private static void ExecuteBatch(OrchestratorWorkspace workspace, SoloBaselineRepairStore store,
        IGoalAcceptanceVerifier verifier, SoloRepairCheckBatch batch, IReadOnlyList<SoloRepairCheckBatch.Member> claimed,
        string checkout, DotnetBuildEnvironmentLease lease, TimeSpan leaseWait)
    {
        var request = batch.Members[0].Request;
        IReadOnlyList<SoloRepairCheckBatch.Member> combinedMembers = claimed;
        IReadOnlyList<SoloRepairCheckBatch.Member> singleMembers = [];
        var staged = new List<(SoloRepairCheckRequest Request, SoloRepairCheckReceipt Receipt)>(claimed.Count);
        var measurements = new CheckMeasurements(leaseWait, shared: true,
            checkout != RemoteCheckoutPath(workspace, request.Key) || !UsesRemoteFocusedProject(request.Finding));
        var observedResult = false;
        try
        {
            using var qos = HostedVerifierRunQos.Begin(workspace);
            measurements.Prepare(() => PrepareCheckout(workspace, batch.Key, checkout, request.CheckoutSha));
            var remaining = claimed.ToList();
            combinedMembers = remaining;
            foreach (var member in claimed)
            {
                if (member.Targets is not [var target] || ReadZeroSelection(checkout, member.Request.CheckoutSha,
                        member.Project, member.Request.Finding.Identity, target) is not { } empty)
                    continue;

                // A persistence failure must surface once the member's selection is known.
                observedResult = true;
                var artifacts = store.ResultDirectory(member.Request.Key);
                Directory.CreateDirectory(artifacts);
                var timing = measurements.Snapshot();
                var receipt = WriteSoloRepairResult(artifacts, member.Request.ProofIdentity, empty, timing);
                Stage(member.Request, receipt, timing);
                remaining.Remove(member);
                observedResult = false;
            }

            var eligible = remaining.Where(member => member.Request.LinkedBaseline is null && member.CanRunInBatch(checkout)).ToArray();
            combinedMembers = eligible.Length > 1 ? eligible : [];
            singleMembers = remaining.Except(combinedMembers).ToArray();
            if (combinedMembers.Count > 0)
            {
                var combined = (batch with { Members = combinedMembers }).CombinedRequest;
                ExecuteFocusedInCheckout(workspace, verifier, checkout, combined, batch.GoalId, request.RunBaseline, lease, measurements, result =>
                {
                    observedResult = true;
                    var timing = measurements.Snapshot(result);
                    foreach (var member in combinedMembers)
                    {
                        var artifacts = store.ResultDirectory(member.Request.Key);
                        Directory.CreateDirectory(artifacts);
                        var receipt = Interpret(() => ReadBatchMember(result, combined, member, artifacts));
                        Stage(member.Request, WriteSoloRepairResult(artifacts, member.Request.ProofIdentity, receipt,
                            timing, result, request.RunBaseline), timing);
                    }
                });
            }
        }
        catch (Exception ex) when (!observedResult && ex is not (DotnetBuildSlotsBusyException or CohortStableSlotsDeferredException) &&
            SoloAcceptanceFailureReceiptReader.IsRepairEvidenceError(ex))
        {
            foreach (var member in combinedMembers)
            {
                var artifacts = store.ResultDirectory(member.Request.Key);
                Directory.CreateDirectory(artifacts);
                var timing = measurements.Snapshot();
                Stage(member.Request, WriteSoloRepairResult(artifacts, member.Request.ProofIdentity,
                    new("unresolved", ex.Message, []), timing), timing);
            }
        }
        finally { RemoveSoloRepairCheckout(workspace.ExecutionDirectory, checkout); }

        foreach (var (member, receipt) in staged) CompleteCheck(workspace, store, member, receipt);
        foreach (var member in singleMembers)
        {
            var single = member.Request;
            single = single with { GoalId = single.GoalId ?? batch.GoalId };
            var (receipt, stage) = ExecuteSoloRepairCheck(workspace, store, verifier, single,
                CheckoutPath(workspace, single.Key, single.GoalId), store.ResultDirectory(single.Key), lease, leaseWait, shared: true);
            if (CanReadTerminal(stage))
            {
                ReadTerminalCheck(workspace, store, single);
                continue;
            }
            RequireCheckTransition(stage, single.Key);
            CompleteCheck(workspace, store, single, receipt);
        }

        void Stage(SoloRepairCheckRequest member, SoloRepairCheckReceipt receipt, SoloRepairCheckTiming timing)
        {
            var stage = StageResult(workspace, store, member, receipt, timing);
            if (CanReadTerminal(stage))
            {
                ReadTerminalCheck(workspace, store, member);
                return;
            }
            RequireCheckTransition(stage, member.Key);
            staged.Add((member, receipt));
        }
    }

    private static SoloRepairCheckReceipt? ReadZeroSelection(string checkout, string sha, string? project,
        string identity, string? target)
    {
        var normalized = AcceptanceFailureAttributionPlanner.NormalizeIdentity(identity);
        var selector = $"FullyQualifiedName~{normalized}";
        if (project is null || target != $"{project}: {selector}" ||
            SoloRepairSelectionProbe.Probe(checkout, project, normalized, TimeSpan.FromSeconds(60)).Outcome != SoloRepairSelectionOutcome.ZeroSelection)
            return null;

        return new("unresolved", $"Zero selection: {selector} resolved to no test in {project} at {sha} under MtpTestRunner.psm1 source resolution.", [])
        {
            Reason = SoloRepairCheckReason.ZeroSelection
        };
    }

    private static SoloRepairCheckReceipt ReadBatchMember(FocusedEvidenceRunResult result, string combined,
        SoloRepairCheckBatch.Member member, string artifacts)
    {
        if (!result.Accepted || result.Request != combined || result.Coverage is not { } coverage)
            return new("unresolved", "The focused batch request was not accepted with selection coverage.", []);

        var targets = member.Targets.ToHashSet(StringComparer.Ordinal);
        var covered = coverage.TargetToChecks.Where(item => targets.Contains(item.Target) && item.CheckNames.Count > 0).ToArray();
        if (coverage.DroppedSelections?.Any(drop => targets.Contains(drop.Target)) == true ||
            !targets.SetEquals(covered.Select(item => item.Target)))
            return new("unresolved", "The focused batch did not cover the original selection.", []);

        var names = covered.SelectMany(item => item.CheckNames).ToHashSet(StringComparer.Ordinal);
        var request = member.Request;
        var candidate = ReadBatchArm(result, FindingEvidenceArm.Candidate, request.CheckoutSha, member, names, artifacts,
            out _, out _);
        if (!request.RunBaseline) return candidate;
        var baseline = ReadBatchArm(result, FindingEvidenceArm.Baseline, request.BaselineSha, member, names, artifacts,
            out var absentAtBaseline, out var baselineWithoutIdentity, allowBaselineRowAbsence: candidate.Outcome == "passed");

        // Route only exact failures as inherited or introduced. A mapped check can fail on a sibling row.
        if (IsMappedCheckFailure(candidate)) return candidate;
        if (IsMappedCheckFailure(baseline)) return baseline with { CandidateArtifacts = candidate.Artifacts };
        if (candidate.Outcome == "passed" && baseline.Outcome == "passed")
            return candidate with { Artifacts = baseline.Artifacts, CandidateArtifacts = candidate.Artifacts };
        if (candidate.Outcome == "passed" && absentAtBaseline)
            return candidate with
            {
                Detail = $"{candidate.Detail} The original selector was absent at baseline revision {request.BaselineSha}.",
                CandidateArtifacts = candidate.Artifacts
            };
        if (candidate.Outcome == "passed" && baselineWithoutIdentity is not null)
            return SoloAcceptanceFailureReceiptReader.WithBaselineRowNotReproduced(candidate, baselineWithoutIdentity,
                request.Finding.Identity, request.BaselineSha);
        if (candidate.Outcome is "passed" or "failed" && baseline.Outcome == "failed")
            return baseline with { Outcome = "inherited", CandidateArtifacts = candidate.Artifacts,
                Feedback = candidate.Outcome == "failed" ? candidate.Feedback : baseline.Feedback };
        if (candidate.Outcome == "failed" && baseline.Outcome == "passed")
            return baseline with { Outcome = "introduced", CandidateArtifacts = candidate.Artifacts, Feedback = candidate.Feedback };
        if (candidate.Outcome == "failed") return candidate;
        if (baseline.Outcome == "failed") return baseline with { CandidateArtifacts = candidate.Artifacts };
        return new("unresolved", SoloBaselineRepairStore.CandidateDidNotConfirm(request.CheckoutSha, candidate.Detail),
            baseline.Artifacts, candidate.Artifacts);
    }

    private static SoloRepairCheckReceipt ReadBatchArm(FocusedEvidenceRunResult result, FindingEvidenceArm armKind, string revision,
        SoloRepairCheckBatch.Member member, HashSet<string> names, string artifacts, out bool absentAtBaseline,
        out IReadOnlyList<SoloAcceptanceArtifact>? baselineWithoutIdentity, bool allowBaselineRowAbsence = false)
    {
        absentAtBaseline = false;
        baselineWithoutIdentity = null;
        if (result.Arms?.Where(arm => arm.Arm == armKind).ToArray() is not [{ Accepted: true } arm] || arm.Sha != revision)
            return new("unresolved", "The focused batch arm did not execute on " + revision, []);

        var projectChecks = arm.Checks.Where(check =>
            string.Equals(member.Project, check.TestProjectPath?.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)).ToArray();
        var finding = SoloAcceptanceFailureReceiptReader.BindRetainedRepairRequest(member.Request.Finding);
        var selector = $"FullyQualifiedName~{AcceptanceFailureAttributionPlanner.NormalizeIdentity(finding.Identity)}";
        var mapped = names.Select(name => projectChecks.SingleOrDefault(check => check.Name == name) ??
                (armKind == FindingEvidenceArm.Baseline ? FindPartitionedBaselineCheck(projectChecks, member.Project, name, selector) : null))
            .OfType<AcceptanceCheckResult>().ToArray();
        var allMappedChecksReturned = names.Count == mapped.Length;
        absentAtBaseline = armKind == FindingEvidenceArm.Baseline && names.Count == 1 && mapped is [var only] &&
            only.Name == $"{names.Single()} [{selector}]" && IsBaselineSourceAbsence(only);
        var failed = mapped.Where(check => !check.Passed).ToArray();
        // The projected checks below carry their own dispositions. Row absence also requires a green baseline arm.
        if (allowBaselineRowAbsence && armKind == FindingEvidenceArm.Baseline &&
            arm is { Passed: true, Disposition: FindingEvidenceArmDisposition.Green } &&
            allMappedChecksReturned && mapped.Length > 0 && failed.Length == 0)
        {
            var receipt = ReadMappedChecks(detectBaselineRowAbsence: true, out baselineWithoutIdentity);
            if (baselineWithoutIdentity is not null || (mapped.Length == 1 && receipt.Outcome == "passed"))
                return receipt;
        }

        // Partitioned rows can prove absence only for the full selection. Other outcomes use strict validation.
        return ReadMappedChecks(detectBaselineRowAbsence: false, out baselineWithoutIdentity);

        SoloRepairCheckReceipt ReadMappedChecks(bool detectBaselineRowAbsence,
            out IReadOnlyList<SoloAcceptanceArtifact>? absence)
        {
            absence = null;
            List<SoloAcceptanceArtifact>? absenceArtifacts = detectBaselineRowAbsence ? [] : null;
            var skipped = new List<string>();
            SoloRepairCheckReceipt? failure = null;
            foreach (var check in failed.Length > 0 ? failed : mapped)
            {
                var projected = arm with
                {
                    Checks = [check], Passed = check.Passed,
                    Disposition = check.Passed ? FindingEvidenceArmDisposition.Green : FindingEvidenceArmDisposition.Red
                };
                var receipt = SoloAcceptanceFailureReceiptReader.ReadRepairCheck(
                    result with { Request = finding.Request!, Arms = [projected] }, armKind, revision,
                    finding with { BaselineCheck = null, Project = check.TestProjectPath }, artifacts,
                    out var identityNotReproduced, detectBaselineRowAbsence);
                if (receipt.Outcome == "failed") return receipt;
                if (receipt.Outcome == "passed" && allMappedChecksReturned) return receipt;
                var reason = receipt.Outcome == "passed" ? "some mapped checks were missing" : receipt.Detail;
                skipped.Add($"{check.Name ?? "(unavailable)"}: {reason}");
                if (absenceArtifacts is not null)
                {
                    if (!identityNotReproduced)
                    {
                        absenceArtifacts = null;
                        break;
                    }
                    absenceArtifacts.AddRange(receipt.Artifacts);
                }
                if (!check.Passed && receipt.Artifacts.Count > 0)
                    failure ??= receipt with { Outcome = "failed", Detail = MappedCheckFailure + check.Name, LaneEnvironmentVerified = true };
            }

            absence = absenceArtifacts?.Distinct().ToArray();
            if (failure is not null) return failure;
            var detail = skipped.Count == 0 ? "no mapped check was returned" : string.Join("; ", skipped);
            return new("unresolved", $"The focused batch did not execute a conclusive check for the original selection on {revision}: {detail}", []);
        }
    }

    private static AcceptanceCheckResult? FindPartitionedBaselineCheck(IReadOnlyList<AcceptanceCheckResult> checks,
        string project, string originalName, string selector)
    {
        // The baseline planner names absence records from the original check and executes the surviving filter under a new name.
        var absence = checks.SingleOrDefault(check => IsBaselineSourceAbsence(check) && check.Name == $"{originalName} [{selector}]");
        if (absence is not null) return absence;

        var labels = new[] { GoalAcceptanceVerifier.ProjectLabel(project), project };
        var prefix = labels.Select(label => FocusedEvidenceManifestChecks.FocusedTestCheckName(label, string.Empty))
            .FirstOrDefault(prefix => originalName.StartsWith(prefix, StringComparison.Ordinal));
        if (prefix is null) return null;

        var tokens = originalName[prefix.Length..].Split('|');
        if (!tokens.Contains(selector, StringComparer.Ordinal) ||
            tokens.Any(token => !token.StartsWith("FullyQualifiedName~", StringComparison.Ordinal) ||
                token.IndexOfAny(['&', '(', ')']) >= 0)) return null;

        var survivors = tokens.Where(token => !checks.Any(check => IsBaselineSourceAbsence(check) &&
            check.Name == $"{originalName} [{token}]")).ToArray();
        if (survivors.Length == tokens.Length || survivors.Length == 0) return null;

        var filter = string.Join("|", survivors);
        return checks.SingleOrDefault(check => labels.Any(label =>
            check.Name == FocusedEvidenceManifestChecks.FocusedTestCheckName(label, filter)));
    }

    private static bool IsBaselineSourceAbsence(AcceptanceCheckResult check) =>
        check.FailureClassification == AcceptanceFailureClassifications.FocusedSelectionAbsentAtBaseline &&
        !check.Passed && check.ExecutedTestCount == 0 && check.TestResultPaths is not { Count: > 0 } &&
        !check.Advisory && !check.TestResultIsExplicitCrossAttemptReuse;

    internal static bool IsMappedCheckFailure(SoloRepairCheckReceipt receipt) =>
        receipt.Detail.StartsWith(MappedCheckFailure, StringComparison.Ordinal);

    private static SoloRepairCheckReceipt Interpret(Func<SoloRepairCheckReceipt> read)
    {
        try { return read(); }
        catch (Exception ex) when (SoloAcceptanceFailureReceiptReader.IsRepairEvidenceError(ex))
        {
            return new("unresolved", ex.Message, []);
        }
    }

    private static void PrepareCheckout(OrchestratorWorkspace workspace, string key, string checkout, string checkoutSha)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(checkout)!);
        var added = GitCli.Run(workspace.ExecutionDirectory, "worktree", "add", "--detach", "--quiet", checkout, checkoutSha);
        if (!added.Succeeded || added.DrainTimedOut || GoalWorktrees.ResolveRequiredRef(checkout, "HEAD") != checkoutSha)
            throw new InvalidOperationException($"Could not prepare exact revision {checkoutSha} for request {key}.");
    }

    private static void ExecuteFocusedInCheckout(OrchestratorWorkspace workspace, IGoalAcceptanceVerifier verifier,
        string checkout, string request, string? goalId, bool runBaseline, DotnetBuildEnvironmentLease lease,
        CheckMeasurements measurements, Action<FocusedEvidenceRunResult> observe)
    {
        AcceptanceExecutionRunner.RunFocusedVerification(verifier, checkout, goalId is null ? null : new GoalId(goalId), request,
            lease.Environment.BuildPermitIndex, lease, runBaseline, CancellationToken.None,
            workspace.IntegrationBranch, workspace.OrchestratorDirectory,
            projectHomeDirectory: workspace.ProjectHomeDirectoryOrNull, progressSink: measurements.Observe,
            retainFocusedBaselineArtifacts: runBaseline,
            observeFocusedResult: observe);
    }

    private static string? ExpectedFocusedHost(OrchestratorWorkspace workspace, string checkout, string key,
        SoloRepairFinding finding)
    {
        if (checkout != RemoteCheckoutPath(workspace, key)) return Environment.MachineName;
        if (!UsesRemoteFocusedProject(finding)) return Environment.MachineName;
        var configuration = RemoteLaneExecutorConfiguration.LoadForFocusedEvidence(
            RemoteLaneExecutorConfiguration.ResolveStorePath(workspace.ExecutionDirectory));
        var enabled = configuration.Executors.Where(entry => entry.AdmissionEnabled).ToArray();
        if (enabled.Length == 0) return Environment.MachineName;
        if (!FocusedEvidenceRequestResolver.TryBuildFocusedEvidenceChecks(finding.Request!,
                AcceptanceGateEngineSettings.Load(checkout), checkout, out var checks, out _, out _) || checks.Count == 0)
            return null;
        var eligibility = FocusedEvidenceRemoteEligibility.Create(checkout, configuration.MachineLocalResourceKeys);
        if (checks.All(check => !eligibility.Decide(check).Eligible))
            return Environment.MachineName;
        return enabled switch
        {
            [var executor] => $"remote-executor={executor.Id}",
            _ => null
        };
    }

    // Remote-first only offers focused infrastructure test checks to an executor.
    private static bool UsesRemoteFocusedProject(SoloRepairFinding finding) =>
        string.Equals(Path.GetFileName(finding.Project?.Replace('\\', '/')),
            Path.GetFileName(AcceptancePolicyShardPlanner.InfrastructureTestsProject), StringComparison.OrdinalIgnoreCase);

    private static bool ReadEligibleBaseline(SoloRepairLinkedBaseline link)
    {
        try
        {
            var baseline = SoloBaselineRepairStore.ReadLinkedGateBaseline(link);
            return SoloBaselineRepairStore.SameExecutionHost(link.Host, baseline.Host);
        }
        catch (Exception ex) when (SoloAcceptanceFailureReceiptReader.IsRepairEvidenceError(ex)) { return false; }
    }

    private static SoloRepairCheckReceipt? ConfirmReuse(
        SoloRepairLinkedBaseline link, SoloRepairCheckReceipt candidate, FocusedEvidenceRunResult result)
    {
        if (candidate.Outcome != (result.Passed ? "passed" : "failed")) return null;
        try
        {
            var source = ReadReceiptSource(result, FindingEvidenceArm.Candidate);
            var execution = SoloBaselineRepairStore.ReadRepairExecutionHost(source, candidate.Artifacts,
                link.Finding.Identity, result.Passed ? "Passed" : "Failed");
            var baseline = SoloBaselineRepairStore.ReadLinkedGateBaseline(link);
            if (!SoloBaselineRepairStore.SameExecutionHost(link.Host, baseline.Host) ||
                !SoloBaselineRepairStore.SameExecutionHost(baseline.Host, execution.Host) ||
                !SoloBaselineRepairStore.SameExecutionComputer(baseline.Computer, execution.Computer))
                return null;
            return candidate with
            {
                Outcome = result.Passed ? "passed" : "introduced",
                Detail = SoloBaselineRepairStore.ExactIdentityPassed,
                Artifacts = [],
                CandidateArtifacts = candidate.Artifacts
            };
        }
        catch (Exception ex) when (SoloAcceptanceFailureReceiptReader.IsRepairEvidenceError(ex)) { return null; }
    }

    private static SoloRepairCheckTransitionOutcome StageResult(OrchestratorWorkspace workspace, SoloBaselineRepairStore store,
        SoloRepairCheckRequest request, SoloRepairCheckReceipt receipt, SoloRepairCheckTiming timing)
    {
        var stage = SoloBaselineRepairTransitions.Apply(store, new SoloRepairCheckEvent.Stage(request.Key, receipt), TimeProvider.System);
        if (stage.State == SoloRepairCheckState.ExecutionStaged && stage.Kind != SoloRepairCheckTransitionKind.Rejected)
            PublishTiming(workspace, store, request.Key, request.GoalId, timing);
        return stage;
    }

    internal static void PublishTiming(OrchestratorWorkspace workspace, SoloBaselineRepairStore store,
        string key, string? goalId, SoloRepairCheckTiming? timing)
    {
        if (timing is null) return;
        var publishedPath = Path.Combine(store.ResultDirectory(key), "timing-published");
        if (File.Exists(publishedPath)) return;

        var eventId = $"{TimingEvent}:{key}";
        using var publication = OpenOwnership(workspace.SqliteStatePath, eventId);
        try { publication.WaitOne(); }
        catch (AbandonedMutexException) { /* Ownership transfers to this publisher. */ }
        try
        {
            if (File.Exists(publishedPath)) return;

            var detail = $"{TimingEvent} request={key} host={timing.Host} lease_wait_ms={timing.LeaseWaitMs} " +
                $"preparation_ms={timing.PreparationMs} shared={timing.Shared.ToString().ToLowerInvariant()} " +
                FormatArm("candidate", timing.Candidate) + " " + FormatArm("baseline", timing.Baseline);
            var writer = new ConductEventLogWriter(workspace.ConductEventsLogPath);
            if (!writer.AppendRequired(TimingEvent, goalId, detail, eventId: eventId))
                throw new IOException($"Could not publish solo repair check timing for {key} to '{writer.CurrentPath}'.");

            // Acknowledgment stays with the request after its event rotates out of the log lookup window.
            using var published = File.Open(publishedPath, FileMode.CreateNew, FileAccess.Write);
            published.Flush(flushToDisk: true);
        }
        finally { publication.ReleaseMutex(); }

        static string FormatArm(string arm, SoloRepairArmTiming measured) =>
            $"{arm}={measured.Status} {arm}_total_ms={measured.TotalMs} {arm}_build_ms={measured.BuildMs} {arm}_test_ms={measured.TestMs}";
    }

    private sealed class CheckMeasurements(TimeSpan leaseWait, bool shared, bool localExecution)
    {
        private readonly List<AcceptanceGateProgress> _arms = [];
        private TimeSpan? _preparation;

        internal void Prepare(Action prepare)
        {
            var started = Stopwatch.GetTimestamp();
            try { prepare(); }
            finally { _preparation = Stopwatch.GetElapsedTime(started); }
        }

        internal void Observe(AcceptanceGateProgress progress)
        {
            if (progress.Phase != FocusedEvidenceExecution.ArmTimingPhase) return;
            lock (_arms) _arms.Add(progress);
        }

        internal SoloRepairCheckTiming Snapshot(FocusedEvidenceRunResult? result = null, bool reused = false)
        {
            lock (_arms)
            {
                var hosts = new[] { FindingEvidenceArm.Candidate, FindingEvidenceArm.Baseline }
                    .Select(arm => ReadReceiptSource(result, arm))
                    .Concat(_arms.Select(item => item.Executor))
                    .OfType<string>()
                    .Select(source => source == "local-host" ? Environment.MachineName :
                        SoloBaselineRepairStore.RemoteRepairHost(source) is { } remote ? remote["remote-executor=".Length..] : source)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var host = hosts.Length > 0 ? string.Join(",", hosts) :
                    localExecution && _arms.Count > 0 ? Environment.MachineName : "unknown";
                return new(host, Milliseconds(leaseWait),
                    Milliseconds(_preparation), Arm(FindingEvidenceArm.Candidate),
                    reused ? new("unknown", "unknown", "unknown", "reused") : Arm(FindingEvidenceArm.Baseline), shared);
            }

            SoloRepairArmTiming Arm(FindingEvidenceArm arm)
            {
                var observations = _arms.Where(progress => progress.CurrentTarget == arm.ToString()).ToArray();
                if (observations.Length == 0)
                    return new("unknown", "unknown", "unknown",
                        result?.Arms?.Any(item => item.Arm == arm) == true ? "executed" : "not-executed");
                return new(Milliseconds(TimeSpan.FromTicks(observations.Sum(item => item.Elapsed.Ticks))),
                    Split("build"), Split("test"), observations[^1].Outcome ?? "executed");

                string Split(string phase)
                {
                    var durations = observations.Select(item => item.PhaseBreakdown?.Phases
                        .SingleOrDefault(split => split.Name == phase)?.Duration).ToArray();
                    return durations.All(duration => duration.HasValue)
                        ? Milliseconds(TimeSpan.FromTicks(durations.Sum(duration => duration!.Value.Ticks))) : "unknown";
                }
            }
        }

        private static string Milliseconds(TimeSpan? duration) =>
            duration?.TotalMilliseconds.ToString("0.###", CultureInfo.InvariantCulture) ?? "unknown";
    }

    private static string CheckoutPath(OrchestratorWorkspace workspace, string key, string? goalId)
    {
        // The remote coordinator resolves host configuration and capacity from the worktree layout.
        if (goalId is not null && RemoteLaneExecutorConfiguration.LoadForFocusedEvidence(
                RemoteLaneExecutorConfiguration.ResolveStorePath(workspace.ExecutionDirectory)).FocusedEvidence.Mode == "remote-first")
            return RemoteCheckoutPath(workspace, key);
        return LocalCheckoutPath(workspace, key);
    }

    private static string LocalCheckoutPath(OrchestratorWorkspace workspace, string key) =>
        SoloRepairCheckoutLayout.LocalPath(OrchestratorTempRoot.GetPurposeDirectory(SoloRepairCheckoutLayout.LocalPurpose),
            workspace.SqliteStatePath, key);

    private static string RemoteCheckoutPath(OrchestratorWorkspace workspace, string key) =>
        SoloRepairCheckoutLayout.RemotePath(AcceptancePartitionVerdictCache.ResolveHostStateRoot(workspace.ExecutionDirectory),
            workspace.SqliteStatePath, key);

    private static void RemovePreviousCheckouts(OrchestratorWorkspace workspace, string key)
    {
        // A retry may run after the operator changes the focused-evidence mode.
        RemoveSoloRepairCheckout(workspace.ExecutionDirectory, LocalCheckoutPath(workspace, key));
        RemoveSoloRepairCheckout(workspace.ExecutionDirectory, RemoteCheckoutPath(workspace, key));
    }

    private static SoloRepairCheckReceipt WriteSoloRepairResult(string resultsRoot, string identity, SoloRepairCheckReceipt result,
        SoloRepairCheckTiming timing, FocusedEvidenceRunResult? focusedResult = null, bool runBaseline = false,
        SoloRepairLinkedBaseline? linkedBaseline = null)
    {
        var path = Path.Combine(resultsRoot, "focused-result.json");
        var temporary = path + ".tmp";
        var candidateSource = ReadReceiptSource(focusedResult, FindingEvidenceArm.Candidate);
        var primaryIsBaseline = runBaseline && result.CandidateArtifacts is not null &&
            !ReferenceEquals(result.Artifacts, result.CandidateArtifacts);
        var receiptSource = linkedBaseline is { } link
            ? SoloBaselineRepairStore.RemoteRepairHost(link.Host) ?? "local-host"
            : primaryIsBaseline ? ReadReceiptSource(focusedResult, FindingEvidenceArm.Baseline) : candidateSource;
        var envelope = new SoloRepairVerifierResult(identity, result, ProjectBound: true)
        {
            Timing = timing,
            LinkedBaseline = linkedBaseline,
            ReceiptSource = receiptSource,
            CandidateReceiptSource = runBaseline ? candidateSource : null
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope);
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        var digest = SoloBaselineRepairStore.Digest(bytes);
        if (linkedBaseline is not null)
        {
            try { result = SoloBaselineRepairStore.ReadVerifierResult(temporary, resultsRoot, identity, digest); }
            catch
            {
                File.Delete(temporary);
                throw;
            }
        }
        File.Move(temporary, path, overwrite: true);
        return result with { Proof = new(path, digest), Timing = timing };
    }

    private static string? ReadReceiptSource(FocusedEvidenceRunResult? result, FindingEvidenceArm arm)
    {
        var sources = result?.Arms?.Where(item => item.Arm == arm)
            .SelectMany(item => item.Checks)
            .Where(check => check.TestResultPaths is { Count: > 0 })
            .Select(check => SoloBaselineRepairStore.RemoteRepairHost(check.ResultSummary) ?? "local-host")
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return sources is [var source] ? source : null;
    }

    private static SoloRepairCheckReceipt? ReadSoloRepairResult(string resultsRoot, string identity, string? expectedDigest = null)
    {
        var path = Path.Combine(resultsRoot, "focused-result.json");
        try
        {
            return SoloBaselineRepairStore.ReadVerifierResult(path, resultsRoot, identity, expectedDigest);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException && !File.Exists(path))
        {
            if (expectedDigest is not null) return null;
            var temporary = path + ".tmp";
            SoloRepairCheckReceipt recovered;
            try { recovered = SoloBaselineRepairStore.ReadVerifierResult(temporary, resultsRoot, identity); }
            catch (Exception temporaryError) when (SoloAcceptanceFailureReceiptReader.IsRepairEvidenceError(temporaryError))
            {
                // A partial write never acknowledged an execution. Reuse its existing claim.
                return null;
            }
            File.Move(temporary, path);
            return recovered with { Proof = recovered.Proof! with { Path = path } };
        }
        catch (Exception ex) when (SoloAcceptanceFailureReceiptReader.IsRepairEvidenceError(ex))
        {
            return new("unresolved", ex.Message, []);
        }
    }

    private static void RemoveSoloRepairCheckout(string root, string checkout)
    {
        if (Directory.Exists(checkout) &&
            GitCli.Run(root, "worktree", "remove", "--force", checkout) is not { Succeeded: true, DrainTimedOut: false })
            throw new InvalidOperationException($"Could not remove solo repair checkout {checkout}.");
    }

    internal static Mutex OpenOwnership(string statePath, string key) =>
        new(false, "mcg-solo-repair-" + SoloBaselineRepairStore.Key(statePath, key));

    internal static bool TryTakeOwnership(Mutex ownership)
    {
        try { return ownership.WaitOne(0); }
        catch (AbandonedMutexException) { return true; }
    }
}
