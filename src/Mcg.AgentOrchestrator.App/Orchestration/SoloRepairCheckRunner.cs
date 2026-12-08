using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record SoloRepairCheckRequest(string Key, SoloRepairFinding Finding, string CheckoutSha,
    string BaselineSha, bool RunBaseline, bool AllowCandidatePass, string ProofIdentity, string? GoalId = null);

internal static class SoloRepairCheckRunner
{
    private const string MappedCheckFailure = "A focused batch check failed: ";
    private const string RemoteExecutorPrefix = "remote-executor=";

    // Keep the verifier result's persisted fields readable by the existing proof reader.
    private sealed record SoloRepairRetainedResult(string Identity, SoloRepairCheckReceipt Receipt, bool ProjectBound,
        string? ReceiptSource, string? CandidateReceiptSource);

    internal static SoloRepairCheckReceipt Run(OrchestratorWorkspace workspace, SoloBaselineRepairStore store,
        IGoalAcceptanceVerifier verifier, Func<string, CancellationToken, DotnetBuildEnvironmentLease> acquireStableSlot,
        SoloRepairCheckRequest request)
    {
        var (key, finding, checkoutSha, baselineSha, runBaseline, allowCandidatePass, proofIdentity, goalId) = request;
        using var ownership = OpenOwnership(workspace.SqliteStatePath, key);
        if (!TryTakeOwnership(ownership)) return new("pending", key, []);
        try
        {
            if (store.ReadVerifiedCheck(key, proofIdentity) is { } completed) return completed;
            var checkout = CheckoutPath(workspace, key, goalId);
            var deadline = SoloBaselineRepairTransitions.Apply(store, new SoloRepairCheckEvent.Deadline(key), TimeProvider.System);
            if (deadline.IsTerminal)
            {
                RemovePreviousCheckouts(workspace, key);
                return ReadTerminalCheck(store, request);
            }

            var artifacts = store.ResultDirectory(key);
            var result = ReadStagedResult(store, request);
            RemovePreviousCheckouts(workspace, key);
            if (result is null)
            {
                try
                {
                    using var lease = acquireStableSlot(key, CancellationToken.None);
                    var claim = SoloBaselineRepairTransitions.Apply(store, new SoloRepairCheckEvent.Claim(key), TimeProvider.System);
                    if (claim.IsTerminal) return ReadTerminalCheck(store, request);
                    RequireCheckTransition(claim, key);
                    var execution = ExecuteSoloRepairCheck(workspace, store, verifier, key, finding, checkout, checkoutSha, baselineSha, runBaseline,
                        allowCandidatePass, artifacts, proofIdentity, goalId, lease);
                    if (CanReadTerminal(execution.Stage)) return ReadTerminalCheck(store, request);
                    RequireCheckTransition(execution.Stage, key);
                    result = execution.Receipt;
                }
                catch (Exception ex) when (ex is DotnetBuildSlotsBusyException or CohortStableSlotsDeferredException)
                {
                    return new("pending", key, []);
                }
            }
            return CompleteCheck(store, request, result);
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
                if (store.ReadVerifiedCheck(request.Key, request.ProofIdentity) is not null) continue;
                var deadline = SoloBaselineRepairTransitions.Apply(store, new SoloRepairCheckEvent.Deadline(request.Key), TimeProvider.System);
                if (deadline.IsTerminal) continue;
                if (ReadStagedResult(store, request) is { } receipt)
                    CompleteCheck(store, request, receipt);
                else
                    pending.Add(member);
            }

            if (pending.Count > 0)
            {
                using var lease = acquireStableSlot(batch.Key, CancellationToken.None);
                var claimed = new List<SoloRepairCheckBatch.Member>(pending.Count);
                foreach (var member in pending)
                {
                    var claim = SoloBaselineRepairTransitions.Apply(store, new SoloRepairCheckEvent.Claim(member.Request.Key), TimeProvider.System);
                    if (claim.IsTerminal) continue;
                    RequireCheckTransition(claim, member.Request.Key);
                    claimed.Add(member);
                }

                if (claimed.Count > 0)
                    ExecuteBatch(workspace, store, verifier, batch, claimed, checkout, lease);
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

    private static SoloRepairCheckReceipt? ReadStagedResult(SoloBaselineRepairStore store, SoloRepairCheckRequest request)
    {
        // Recover the verifier output before treating a claim without a SQLite execution record as interrupted.
        var staged = store.ReadCheckExecution(request.Key);
        var artifacts = store.ResultDirectory(request.Key);
        return staged?.Proof is { } proof
            ? (ReadSoloRepairResult(artifacts, request.ProofIdentity, proof.Sha256) ??
                new SoloRepairCheckReceipt("unresolved", "The staged focused verifier result is missing.", [])) with { Proof = proof }
            : staged ?? ReadSoloRepairResult(artifacts, request.ProofIdentity);
    }

    private static SoloRepairCheckReceipt CompleteCheck(SoloBaselineRepairStore store, SoloRepairCheckRequest request,
        SoloRepairCheckReceipt receipt)
    {
        var completion = SoloBaselineRepairTransitions.Apply(store, new SoloRepairCheckEvent.Complete(request.Key, receipt), TimeProvider.System);
        if (completion.Kind == SoloRepairCheckTransitionKind.Rejected && CanReadTerminal(completion))
            return ReadTerminalCheck(store, request);
        RequireCheckTransition(completion, request.Key);
        return receipt;
    }

    private static bool CanReadTerminal(SoloRepairCheckTransitionOutcome outcome) =>
        outcome.IsTerminal && outcome.Rejection is SoloRepairCheckRejection.None
            or SoloRepairCheckRejection.AlreadyCompleted or SoloRepairCheckRejection.ExpiredLateExecution;

    private static SoloRepairCheckReceipt ReadTerminalCheck(SoloBaselineRepairStore store, SoloRepairCheckRequest request) =>
        store.ReadVerifiedCheck(request.Key, request.ProofIdentity)
        ?? throw new InvalidOperationException($"Missing terminal Solo repair check {request.Key}.");

    private static void RequireCheckTransition(SoloRepairCheckTransitionOutcome outcome, string key)
    {
        if (outcome.Kind == SoloRepairCheckTransitionKind.Rejected)
            throw new InvalidOperationException($"Solo repair check {key} transition rejected: {outcome.Rejection}.");
    }

    private static (SoloRepairCheckReceipt Receipt, SoloRepairCheckTransitionOutcome Stage) ExecuteSoloRepairCheck(OrchestratorWorkspace workspace,
        SoloBaselineRepairStore store, IGoalAcceptanceVerifier verifier, string key, SoloRepairFinding finding,
        string checkout, string checkoutSha, string baselineSha, bool runBaseline, bool allowCandidatePass, string artifacts,
        string proofIdentity, string? goalId, DotnetBuildEnvironmentLease lease)
    {
        var root = workspace.ExecutionDirectory;
        try
        {
            SoloRepairCheckReceipt? receipt = null;
            var observedResult = false;
            try
            {
                Directory.CreateDirectory(artifacts);
                var focusedFinding = SoloAcceptanceFailureReceiptReader.BindRetainedRepairRequest(finding);
                using var qos = HostedVerifierRunQos.Begin(workspace);
                PrepareCheckout(workspace, key, checkout, checkoutSha);
                ExecuteFocusedInCheckout(workspace, verifier, checkout, focusedFinding.Request!, goalId, runBaseline, lease,
                    result =>
                    {
                        observedResult = true;
                        var interpreted = Interpret(() => runBaseline
                                ? SoloAcceptanceFailureReceiptReader.ReadRepairAttribution(result, checkoutSha, baselineSha,
                                    focusedFinding, artifacts, allowCandidatePass)
                                : SoloAcceptanceFailureReceiptReader.ReadRepairCheck(result, FindingEvidenceArm.Candidate,
                                    checkoutSha, focusedFinding, artifacts));
                        receipt = WriteSoloRepairResult(artifacts, proofIdentity, interpreted, result, runBaseline);
                    });
            }
            catch (Exception ex) when (!observedResult && ex is not DotnetBuildSlotsBusyException &&
                SoloAcceptanceFailureReceiptReader.IsRepairEvidenceError(ex))
            {
                receipt = new("unresolved", ex.Message, []);
            }
            // Record verifier evidence before releasing the checkout or acknowledging the check.
            var stage = SoloBaselineRepairTransitions.Apply(store, new SoloRepairCheckEvent.Stage(key, receipt!), TimeProvider.System);
            return (receipt!, stage);
        }
        finally { RemoveSoloRepairCheckout(root, checkout); }
    }

    private static void ExecuteBatch(OrchestratorWorkspace workspace, SoloBaselineRepairStore store,
        IGoalAcceptanceVerifier verifier, SoloRepairCheckBatch batch, IReadOnlyList<SoloRepairCheckBatch.Member> claimed,
        string checkout, DotnetBuildEnvironmentLease lease)
    {
        var request = batch.Members[0].Request;
        IReadOnlyList<SoloRepairCheckBatch.Member> combinedMembers = claimed;
        IReadOnlyList<SoloRepairCheckBatch.Member> singleMembers = [];
        var staged = new List<(SoloRepairCheckRequest Request, SoloRepairCheckReceipt Receipt)>(claimed.Count);
        var observedResult = false;
        try
        {
            using var qos = HostedVerifierRunQos.Begin(workspace);
            PrepareCheckout(workspace, batch.Key, checkout, request.CheckoutSha);
            var eligible = claimed.Where(member => member.CanRunInBatch(checkout)).ToArray();
            combinedMembers = eligible.Length > 1 ? eligible : [];
            singleMembers = claimed.Except(combinedMembers).ToArray();
            if (combinedMembers.Count > 0)
            {
                var combined = (batch with { Members = combinedMembers }).CombinedRequest;
                ExecuteFocusedInCheckout(workspace, verifier, checkout, combined, batch.GoalId, request.RunBaseline, lease, result =>
                {
                    observedResult = true;
                    foreach (var member in combinedMembers)
                    {
                        var artifacts = store.ResultDirectory(member.Request.Key);
                        Directory.CreateDirectory(artifacts);
                        var receipt = Interpret(() => ReadBatchMember(result, combined, member, artifacts));
                        Stage(member.Request, WriteSoloRepairResult(artifacts, member.Request.ProofIdentity, receipt, result, request.RunBaseline));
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
                Stage(member.Request, WriteSoloRepairResult(artifacts, member.Request.ProofIdentity, new("unresolved", ex.Message, [])));
            }
        }
        finally { RemoveSoloRepairCheckout(workspace.ExecutionDirectory, checkout); }

        foreach (var (member, receipt) in staged) CompleteCheck(store, member, receipt);
        foreach (var member in singleMembers)
        {
            var single = member.Request;
            var (receipt, stage) = ExecuteSoloRepairCheck(workspace, store, verifier, single.Key, single.Finding,
                CheckoutPath(workspace, single.Key, single.GoalId ?? batch.GoalId), single.CheckoutSha, single.BaselineSha, single.RunBaseline,
                single.AllowCandidatePass, store.ResultDirectory(single.Key), single.ProofIdentity, single.GoalId ?? batch.GoalId, lease);
            if (CanReadTerminal(stage)) continue;
            RequireCheckTransition(stage, single.Key);
            CompleteCheck(store, single, receipt);
        }

        void Stage(SoloRepairCheckRequest member, SoloRepairCheckReceipt receipt)
        {
            var stage = SoloBaselineRepairTransitions.Apply(store, new SoloRepairCheckEvent.Stage(member.Key, receipt), TimeProvider.System);
            if (CanReadTerminal(stage)) return;
            RequireCheckTransition(stage, member.Key);
            staged.Add((member, receipt));
        }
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
            return failure ?? new("unresolved", "The focused batch did not execute a conclusive check for the original selection on " + revision, []);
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
        Action<FocusedEvidenceRunResult> observe)
    {
        AcceptanceExecutionRunner.RunFocusedVerification(verifier, checkout, goalId is null ? null : new GoalId(goalId), request,
            lease.Environment.BuildPermitIndex, lease, runBaseline, CancellationToken.None,
            workspace.IntegrationBranch, workspace.OrchestratorDirectory,
            projectHomeDirectory: workspace.ProjectHomeDirectoryOrNull, retainFocusedBaselineArtifacts: runBaseline,
            observeFocusedResult: observe);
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
        Path.Combine(OrchestratorTempRoot.GetPurposeDirectory("solo-repair-worktrees"),
            SoloBaselineRepairStore.Key(workspace.SqliteStatePath, key));

    private static string RemoteCheckoutPath(OrchestratorWorkspace workspace, string key) =>
        Path.Combine(AcceptancePartitionVerdictCache.ResolveHostStateRoot(workspace.ExecutionDirectory),
            GoalWorktrees.DirectoryName, "solo-repair-" + SoloBaselineRepairStore.Key(workspace.SqliteStatePath, key));

    private static void RemovePreviousCheckouts(OrchestratorWorkspace workspace, string key)
    {
        // A retry may run after the operator changes the focused-evidence mode.
        RemoveSoloRepairCheckout(workspace.ExecutionDirectory, LocalCheckoutPath(workspace, key));
        RemoveSoloRepairCheckout(workspace.ExecutionDirectory, RemoteCheckoutPath(workspace, key));
    }

    private static SoloRepairCheckReceipt WriteSoloRepairResult(string resultsRoot, string identity, SoloRepairCheckReceipt result,
        FocusedEvidenceRunResult? focusedResult = null, bool runBaseline = false)
    {
        var path = Path.Combine(resultsRoot, "focused-result.json");
        var temporary = path + ".tmp";
        var candidateSource = ReadReceiptSource(focusedResult, FindingEvidenceArm.Candidate);
        var primaryIsBaseline = runBaseline && result.CandidateArtifacts is not null &&
            !ReferenceEquals(result.Artifacts, result.CandidateArtifacts);
        var receiptSource = primaryIsBaseline ? ReadReceiptSource(focusedResult, FindingEvidenceArm.Baseline) : candidateSource;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new SoloRepairRetainedResult(identity, result, ProjectBound: true,
            receiptSource, CandidateReceiptSource: runBaseline ? candidateSource : null));
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
        return result with { Proof = new(path, SoloBaselineRepairStore.Digest(bytes)) };
    }

    private static string? ReadReceiptSource(FocusedEvidenceRunResult? result, FindingEvidenceArm arm)
    {
        var sources = result?.Arms?.Where(item => item.Arm == arm)
            .SelectMany(item => item.Checks)
            .Where(check => check.TestResultPaths is { Count: > 0 })
            .Select(check => check.ResultSummary is { } summary && summary.StartsWith(RemoteExecutorPrefix, StringComparison.Ordinal)
                ? summary.Split(" remote-red failing=", 2, StringSplitOptions.None)[0]
                : "local-host")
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
