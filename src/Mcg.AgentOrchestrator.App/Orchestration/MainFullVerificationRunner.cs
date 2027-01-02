using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class MainFullVerificationRunner(
    OrchestratorWorkspace workspace, IGoalAcceptanceVerifier verifier, ConductorParallelAcceptanceAttemptCoordinator acceptance,
    SelectedExecutionBackstopStore landings, EscapedFailureLedger escapedFailures, Action<string>? error = null,
    Func<string, IEnumerable<MainFullVerificationReuseSource>>? readTrainSources = null,
    Func<MainVerificationRemoteShardRunner?>? remoteShards = null,
    DotnetBuildStorageRoot? confirmationStorageRoot = null, Action<TimeSpan>? confirmationSleep = null,
    Action<CancellationToken>? waitForFallbackSlotRetry = null, ConductEventLogWriter? conductEvents = null)
{
    internal const string RemoteClaimEvent = "MAIN_VERIFICATION_REMOTE_CLAIM";
    internal const string EscapedFailureRecordingFailedEvent = "MainFullVerificationEscapedFailureRecordingFailed";
    private static readonly JsonSerializerOptions AttemptJson = new(JsonSerializerDefaults.Web);

    internal MainFullVerificationRun? TryReserveOwnedAdmission(string commit, CancellationToken cancellationToken, bool rollingShard)
    {
        if (rollingShard && ResolveRemoteShards() is not null)
        {
            // The owned child claims the remote executor or acquires the local slot for its pinned shard.
            return new((_, _) => throw new InvalidOperationException("A remote-capable shard admission requires owned execution."));
        }

        return TryReserve(commit, cancellationToken);
    }

    private MainVerificationRemoteShardRunner? ResolveRemoteShards() =>
        remoteShards is null ? MainVerificationRemoteShardRunner.CreateDefault(workspace) : remoteShards();

    internal MainFullVerificationRun? TryReserve(string commit, CancellationToken cancellationToken,
        IReadOnlyList<MainVerificationShard>? plan = null)
    {
        var shards = plan?.Select(shard => shard with { Classes = shard.Classes.ToArray() }).ToArray();
        var remote = shards is { Length: > 0 } ? ResolveRemoteShards() : null;
        string? pinned = null;
        if (shards is { Length: > 0 } && remote is not null)
        {
            if (ClaimForShard(cancellationToken) is { } claim)
                return new((_, _) => throw new InvalidOperationException("A remote shard reservation requires a shard execution."),
                    claim, shards.Select((shard, index) => ReserveShardExecution(shard, index == 0 ? claim : null)).ToArray());

            Func<string?, CancellationToken, MainFullVerificationResult> ReserveShardExecution(
                MainVerificationShard shard, MainVerificationRemoteShardRunner.Claim? reserved) =>
                (previous, token) =>
                {
                    using var claimed = reserved ?? ClaimForShard(token);
                    return Execute(commit, previous, null, token, shard, remote, claimed);
                };
        }

        try
        {
            var lease = AcquireLocalLease(commit, cancellationToken, TimeSpan.Zero);
            if (remote is not null) RecordDecision(commit, "decision=host-fallback");
            if (shards is not { Length: > 0 })
                return new((previous, token) => Execute(commit, previous, lease, token), lease);

            return new((previous, token) => Execute(commit, previous, lease, token), lease,
                shards.Select<MainVerificationShard, Func<string?, CancellationToken, MainFullVerificationResult>>(
                    (shard, index) => (previous, token) =>
                    {
                        if (index == 0 || remote is null)
                            return Execute(commit, previous, lease, token, shard);

                        using var acquired = ClaimForShard(token);
                        if (acquired is null)
                        {
                            RecordDecision(commit, "decision=host-fallback");
                            return Execute(commit, previous, lease, token, shard);
                        }
                        return Execute(commit, previous, lease, token, shard, remote, acquired);
                    }).ToArray());
        }
        catch (DotnetBuildSlotsBusyException) { return null; }

        MainVerificationRemoteShardRunner.Claim? ClaimForShard(CancellationToken token)
        {
            var preferred = Attempt(token, pinned is null ? "initial" : "pinned", pinned, null);
            if (preferred is not null || pinned is null) return preferred;
            return Attempt(token, "alternate", null, pinned);
        }

        MainVerificationRemoteShardRunner.Claim? Attempt(CancellationToken token, string tier,
            string? preferred, string? excluded)
        {
            var acquired = remote!.TryClaim(commit, token, out var reason, preferred, excluded);
            if (acquired is null)
            {
                ReportRemoteNotRun(commit, reason);
                RecordDecision(commit, $"decision=refused tier={tier} reason={reason}");
                return null;
            }

            pinned ??= acquired.Entry.Id;
            var matchesPin = acquired.Entry.Id == pinned;
            RecordDecision(commit, $"decision=claimed executor={acquired.Entry.Id} pinned={(matchesPin ? "true" : "false")}");
            return acquired;
        }
    }

    private DotnetBuildEnvironmentLease AcquireLocalLease(string commit, CancellationToken token, TimeSpan? timeout)
    {
        var lease = acceptance.AcquireCohortStableSlotLease(RunId(commit), token,
            timeout: timeout, holderLabel: $"main-full-verification:{commit[..Math.Min(12, commit.Length)]}",
            requesterKind: BuildSlotRequesterKind.MainFullVerification, treeReference: commit);
        // Keep the reserved slot through verification and confirmation.
        lease.RetainExecutionLockDuringVerification = true;
        return lease;
    }

    private DotnetBuildEnvironmentLease? TryAcquireFallbackLease(string commit, CancellationToken token)
    {
        // Retry local capacity for the life of the child attempt without resubmitting the remote shard.
        while (!token.IsCancellationRequested)
        {
            try { return AcquireLocalLease(commit, token, TimeSpan.Zero); }
            catch (DotnetBuildSlotsBusyException) { }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }

            (waitForFallbackSlotRetry ?? MainFullVerificationAttemptCoordinator.WaitForLocalSlotRetry)(token);
        }

        return null;
    }

    private void RecordDecision(string commit, string detail)
    {
        try { conductEvents?.Append(RemoteClaimEvent, null, $"commit={commit} {detail}"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            (error ?? Console.Error.WriteLine)($"MAIN_VERIFICATION_REMOTE_CLAIM_LOG_FAILED commit={commit} error={ex.Message}");
        }
    }

    private void ReportRemoteNotRun(string commit, string reason) =>
        (error ?? Console.Error.WriteLine)($"MAIN_VERIFICATION_REMOTE_SHARD_NOT_RUN commit={commit} reason={reason}");

    internal static string RunId(string commit) => $"main-full-verification-{commit}";

    internal static IReadOnlyDictionary<string, MainFullVerificationClassEvidence> ResolveTreeReuse(
        string? verifiedTree, IEnumerable<MainFullVerificationReuseSource> sources, Action<string>? reportFallback = null)
    {
        var evidence = new Dictionary<string, MainFullVerificationClassEvidence>(StringComparer.Ordinal);
        if (!IsObjectId(verifiedTree)) return evidence;

        var rejected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            if (!string.Equals(verifiedTree, source.TestedTree, StringComparison.OrdinalIgnoreCase)) continue;
            // Without the schedule we cannot tell which classes are absent from this attempt's TRX.
            if (source.ExpectedClasses is not { } expected)
            {
                reportFallback?.Invoke($"reason=lane-plan-unavailable attempt={source.AttemptId}");
                evidence.Clear();
                return evidence;
            }

            var rows = new List<AcceptanceTrxClassOutcome>();
            var complete = source.TrxPaths.Count > 0;
            if (!complete) reportFallback?.Invoke($"reason=trx-paths-missing attempt={source.AttemptId}");
            foreach (var path in source.TrxPaths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var read = AcceptanceTrxFailureReader.ReadClassOutcomes(path);
                if (read.Status != AcceptanceTrxReadStatus.Readable)
                {
                    reportFallback?.Invoke($"reason=trx-unavailable attempt={source.AttemptId} status={read.Status} path={path}");
                    complete = false;
                    continue;
                }
                rows.AddRange(read.Rows);
            }

            if (!complete)
            {
                rejected.UnionWith(expected);
                rejected.UnionWith(rows.Select(row => row.ClassName));
                continue;
            }

            var byClass = rows.ToLookup(row => row.ClassName, StringComparer.Ordinal);
            rejected.UnionWith(expected.Where(name => !byClass.Contains(name)));
            foreach (var group in byClass)
            {
                if (group.Any(row => !string.Equals(row.Outcome, "Passed", StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(row.TestName) || string.IsNullOrWhiteSpace(row.DeclaredClass) ||
                    string.IsNullOrWhiteSpace(row.Method)))
                {
                    rejected.Add(group.Key);
                    continue;
                }

                if (!evidence.TryGetValue(group.Key, out var passing))
                    evidence.Add(group.Key, passing = new(new(StringComparer.Ordinal), group.Select(row =>
                        new AcceptanceReusedTest(row.TestName!, row.DeclaredClass!, row.Method!, row.DisplayName)).ToArray()));
                else if (!passing.Tests.Select(test => test.TestName).Order(StringComparer.Ordinal)
                    .SequenceEqual(group.Select(row => row.TestName!).Order(StringComparer.Ordinal)))
                {
                    rejected.Add(group.Key);
                    continue;
                }
                passing.AttemptIds.Add(source.AttemptId);
            }
        }

        foreach (var name in rejected) evidence.Remove(name);
        return evidence;
    }

    internal static IReadOnlyDictionary<string, MainFullVerificationClassEvidence> PlanTreeReuse(
        string checkout, string commit, string soloAttemptRoot,
        Func<string, IEnumerable<MainFullVerificationReuseSource>>? readTrainSources = null,
        Action<string>? reportFallback = null)
    {
        if (!IsObjectId(commit)) return ResolveTreeReuse(null, []);
        try
        {
            var solo = Directory.Exists(soloAttemptRoot)
                ? AttemptReceiptEnumerator.Enumerate(soloAttemptRoot)
                    .Select(path => (Path: path, Attempt: ReadSoloAttempt(path, ReportFallback)))
                    .Where(entry => entry.Attempt is not null)
                    .Select(entry => (entry.Path, Attempt: entry.Attempt!)).ToArray()
                : [];
            // A solo gate may rebase after launch. The terminal head identifies what ran.
            var trees = ReadCommitTrees(checkout, solo.Select(entry => entry.Attempt.BranchHeadSha!).Append(commit));
            if (!trees.TryGetValue(commit, out var verifiedTree))
            {
                ReportFallback("reason=verified-tree-unavailable");
                return ResolveTreeReuse(null, []);
            }

            var sources = new List<MainFullVerificationReuseSource>();
            foreach (var (path, attempt) in solo)
            {
                if (!trees.TryGetValue(attempt.BranchHeadSha!, out var testedTree))
                {
                    ReportFallback($"reason=solo-tested-tree-unavailable attempt={attempt.AttemptId}");
                    continue;
                }

                if (string.Equals(testedTree, verifiedTree, StringComparison.OrdinalIgnoreCase))
                    sources.Add(ReadSoloSource(path, attempt, testedTree));
            }

            return ResolveTreeReuse(verifiedTree, sources.Concat(readTrainSources?.Invoke(verifiedTree) ?? []), ReportFallback);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or
            NotSupportedException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            ReportFallback($"reason=attempt-census-unavailable error={ex.GetType().Name}");
            return ResolveTreeReuse(null, []);
        }

        void ReportFallback(string detail) => reportFallback?.Invoke($"MAIN_FULL_VERIFICATION_REUSE_FALLBACK commit={commit} {detail}");
    }

    private static ConductorParallelAcceptanceAttempt? ReadSoloAttempt(string path, Action<string> reportFallback)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var attempt = JsonSerializer.Deserialize<ConductorParallelAcceptanceAttempt>(stream, AttemptJson)
                ?? throw new JsonException("Solo attempt metadata is empty.");
            if (attempt.Kind != ConductorParallelAcceptanceAttemptCoordinator.GateDispatchKind ||
                attempt.Outcome != ConductorParallelAcceptanceAttemptOutcome.Passed)
                return null;
            if (!string.IsNullOrWhiteSpace(attempt.AttemptId) && IsObjectId(attempt.BranchHeadSha)) return attempt;

            reportFallback($"reason=solo-tested-tree-unavailable path={path}");
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            reportFallback($"reason=solo-record-unavailable error={ex.GetType().Name} path={path}");
            return null;
        }
    }

    private static MainFullVerificationReuseSource ReadSoloSource(string path, ConductorParallelAcceptanceAttempt attempt,
        string testedTree)
    {
        var directory = Path.GetDirectoryName(path)!;
        // The goal directory is shared by attempts. The test runner scopes each TRX name
        // to its execution prefix; partition cache hits keep their original paths.
        var paths = (attempt.TestResultPaths ?? []).Select(result => Path.GetFullPath(result, directory))
            .Where(result => string.Equals(Path.GetDirectoryName(result), directory, StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(result).StartsWith(attempt.AttemptId + ".", StringComparison.Ordinal))
            .ToArray();
        var lanePlan = Path.Combine(directory, attempt.AttemptId + AcceptanceGateLanePlan.ArtifactSuffix);
        return new(attempt.AttemptId, testedTree, paths, ReadExpectedClasses(lanePlan, attempt.AttemptId));
    }

    internal static IEnumerable<MainFullVerificationReuseSource> ReadTrainReuseSources(string verifiedTree,
        IEnumerable<ConductorGroupedGateAttempt> attempts, Func<string, MergeTrainReceipt?> readReceipt)
    {
        foreach (var attempt in attempts)
        {
            if (attempt.Kind != "train" || !string.Equals(verifiedTree, attempt.CombinedTreeRevision, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!File.Exists(attempt.ResultPath)) continue;

            using var stream = new FileStream(attempt.ResultPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var result = JsonSerializer.Deserialize<TrainGateResult>(stream);
            if (result is not { Status: "completed", Verdict: "passed", ReceiptId: { Length: > 0 } receiptId } ||
                result.IdentityValue != attempt.IdentityValue)
                continue;

            var receipt = readReceipt(attempt.IdentityValue);
            if (receipt is not { Outcome: MergeTrainGateOutcome.Passed, GateExitCode: 0 } ||
                receipt.ReceiptId != receiptId || !string.Equals(receipt.Identity.TrainTreeRevision, attempt.CombinedTreeRevision,
                    StringComparison.OrdinalIgnoreCase))
            {
                yield return new(attempt.AttemptId, attempt.CombinedTreeRevision, [], null);
                continue;
            }

            // The receipt's lane-plan attempt ID is the artifact basename, which may differ
            // from the grouped holder and inner receipt attempt IDs.
            var lanePlanPath = receipt.GateLanePlanPath;
            var lanePlanId = lanePlanPath is not null && lanePlanPath.EndsWith(AcceptanceGateLanePlan.ArtifactSuffix, StringComparison.Ordinal)
                ? Path.GetFileName(lanePlanPath)[..^AcceptanceGateLanePlan.ArtifactSuffix.Length] : "";
            // MergeTrainAcceptanceStore preserves each original TRX basename after its copy index.
            var paths = receipt.GateTestResultPaths.Where((path, index) =>
                Path.GetFileName(path).StartsWith(FormattableString.Invariant($"{index:D2}-{lanePlanId}."), StringComparison.Ordinal))
                .ToArray();
            yield return new(attempt.AttemptId, attempt.CombinedTreeRevision, paths,
                ReadExpectedClasses(lanePlanPath, lanePlanId));
        }
    }

    private sealed record TrainGateResult(string? IdentityValue, string? Status, string? Verdict, string? ReceiptId);

    private static IReadOnlyCollection<string>? ReadExpectedClasses(string? lanePlanPath, string attemptId)
    {
        var plan = lanePlanPath is null ? null : new OwnerConsoleGateLanePlanReader().Read(lanePlanPath, attemptId);
        if (plan?.SelectedExecution is not { ExecutedClassCount: { } count, Lanes: { } lanes } selection ||
            lanes.Any(lane => lane is null || lane.SelectedClasses is null || lane.SkippedClasses is null))
            return null;

        var classes = lanes.Where(lane => plan.Scheduled.Contains(lane.Name, StringComparer.Ordinal))
            .SelectMany(lane => selection.Applied ? lane.SelectedClasses : lane.SelectedClasses.Concat(lane.SkippedClasses))
            .Concat((plan.ClassOverlapRemovals ?? []).Select(removal => removal?.ClassName ?? ""))
            .ToHashSet(StringComparer.Ordinal);
        if (classes.Count != count) return null;

        // The selected-execution count covers its lanes separately from obligation-retained checks.
        foreach (var check in plan.ObligationRetainedChecks ?? [])
        {
            if (check?.Classes is not { Count: > 0 } retainedClasses ||
                !plan.Scheduled.Contains(check.CheckName, StringComparer.Ordinal))
                return null;
            classes.UnionWith(retainedClasses);
        }

        return classes.All(name => !string.IsNullOrWhiteSpace(name)) ? classes : null;
    }

    private static Dictionary<string, string> ReadCommitTrees(string checkout, IEnumerable<string> commits)
    {
        var revisions = commits.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var trees = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var gitDirectory = GitRevisionReader.ResolveCommonDirectoryOrNull(checkout, environmentOverrides: null);
        if (gitDirectory is null) return trees;

        var input = string.Join('\n', revisions.Select(revision => $"{revision}^{{tree}}")) + "\n";
        var result = GitCli.RunWithStandardInput(checkout, 15_000, input, "--no-replace-objects", $"--git-dir={gitDirectory}",
            "cat-file", "--batch-check=%(objectname)");
        if (!result.Succeeded || result.DrainTimedOut) return trees;

        var lines = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length != revisions.Length) return trees;
        for (var index = 0; index < revisions.Length; index++)
            if (IsObjectId(lines[index])) trees.Add(revisions[index], lines[index]);
        return trees;
    }

    private static bool IsObjectId(string? revision) => revision is { Length: 40 } && revision.All(Uri.IsHexDigit);

    private MainFullVerificationResult Execute(string commit, string? lastPassed, DotnetBuildEnvironmentLease? lease,
        CancellationToken cancellationToken, MainVerificationShard? shard = null,
        MainVerificationRemoteShardRunner? remote = null, MainVerificationRemoteShardRunner.Claim? claim = null)
    {
        var root = workspace.ExecutionDirectory;
        var checkout = Path.Combine(
            OrchestratorTempRoot.GetPurposeDirectory(MainVerificationCheckoutHostMarker.PurposeDirectoryName),
            Guid.NewGuid().ToString("N"));
        using var qos = HostedVerifierRunQos.Begin(workspace);
        IDisposable? hostMarker = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var added = GitCli.Run(root, "worktree", "add", "--detach", "--quiet", checkout, commit);
            if (!added.Succeeded || added.DrainTimedOut)
                return new("incomplete", $"checkout-unavailable:exit={added.ExitCode}");
            try
            {
                hostMarker = MainVerificationCheckoutHostMarker.Write(checkout, root);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"MAIN_FULL_VERIFICATION_HOST_MARKER_FAILED commit={commit} path={checkout} error={ex.Message}");
            }

            if (!string.Equals(GoalWorktrees.ResolveRequiredRef(checkout, "HEAD"), commit, StringComparison.OrdinalIgnoreCase))
                return new("incomplete", "checkout-revision-mismatch");

            var events = new ConductEventLogWriter(workspace.ConductEventsLogPath);
            MainFullVerificationResult ConcludeAttempt(AcceptanceVerificationResult verification,
                DotnetBuildEnvironmentLease? attemptLease) =>
                ConcludeAndRecord(verification, tests => Attribute(landings, tests, checkout, commit, lastPassed),
                    failures => MainFullVerificationConfirmation.RunWithSlot(attemptLease, $"confirmation-rerun:{RunId(commit)}",
                        attemptLease is null ? confirmationStorageRoot ?? DotnetBuildEnvironmentManager.CaptureStorageRoot() :
                            DotnetBuildEnvironmentManager.StorageRootForExecutionLock(attemptLease.Environment),
                        failures, (rerunLease, tests, token) => MainFullVerificationConfirmation.RunFocused(
                            verifier, checkout, rerunLease, workspace, verification.Checks ?? [], tests, token),
                        cancellationToken, events, attemptLease is null ? remote?.Clock : null,
                        attemptLease is null ? confirmationSleep : null),
                    commit, landings, escapedFailures, () => DateTimeOffset.UtcNow, error ?? Console.Error.WriteLine);

            if (shard is not null)
            {
                if (claim is null && lease is not null) return ExecuteLocalShard(lease);

                string? fallbackReason = null;
                if (claim is not null)
                {
                    MainVerificationRemoteShardRunner.Outcome outcome;
                    using (claim)
                        outcome = remote!.Run(claim, shard, checkout, cancellationToken);
                    if (outcome.Verification is { } verification)
                    {
                        var conclusiveExecution = false;
                        var result = ExecuteShard(shard, _ => verification, accepted =>
                        {
                            conclusiveExecution = true;
                            return ConcludeAttempt(accepted, lease);
                        });
                        if (conclusiveExecution) return result;
                        fallbackReason = result.Detail!;
                    }
                    else
                    {
                        fallbackReason = outcome.Reason!;
                    }
                    ReportRemoteNotRun(commit, fallbackReason);
                }

                using var fallback = lease is null ? TryAcquireFallbackLease(commit, cancellationToken) : null;
                if ((lease ?? fallback) is not { } local)
                    return new("incomplete", MainFullVerificationAttemptCoordinator.SlotUnavailable, FromRunException: true);

                RecordDecision(commit, fallbackReason is null
                    ? "decision=host-fallback"
                    : $"decision=host-fallback reason={fallbackReason}");
                return ExecuteLocalShard(local);

                MainFullVerificationResult ExecuteLocalShard(DotnetBuildEnvironmentLease localLease) =>
                    ExecuteShard(shard, classes => RunAttempt(verifier, checkout, commit, localLease, cancellationToken,
                        workspace, shardClasses: classes), verification => ConcludeAttempt(verification, localLease));
            }

            var reuse = PlanTreeReuse(checkout, commit, Path.Combine(workspace.OrchestratorDirectory, "acceptance-gate-attempts"),
                readTrainSources, error ?? Console.Error.WriteLine);
            return ExecutePlan(reuse, exclusions => RunAttempt(verifier, checkout, commit, lease, cancellationToken,
                workspace, exclusions), verification => ConcludeAttempt(verification, lease));
        }
        finally
        {
            try
            {
                if (Directory.Exists(checkout))
                {
                    var removed = GitCli.Run(root, "worktree", "remove", "--force", checkout);
                    if (!removed.Succeeded || removed.DrainTimedOut)
                        Console.Error.WriteLine($"MAIN_FULL_VERIFICATION_CLEANUP_FAILED commit={commit} exit={removed.ExitCode} path={checkout}");
                }
            }
            finally
            {
                try { hostMarker?.Dispose(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"MAIN_FULL_VERIFICATION_HOST_MARKER_CLEANUP_FAILED commit={commit} path={checkout} error={ex.Message}");
                }
            }
        }
    }

    internal static AcceptanceVerificationResult RunAttempt(IGoalAcceptanceVerifier verifier, string checkout,
        string commit, DotnetBuildEnvironmentLease? lease, CancellationToken cancellationToken,
        OrchestratorWorkspace workspace, AcceptanceMainTreeReuse? exclusions = null, IReadOnlySet<string>? shardClasses = null) =>
        AcceptanceExecutionRunner.RunAttempt(verifier, checkout, goalId: null, changedFiles: null,
            lease?.Environment.BuildPermitIndex, lease, cancellationToken,
            BuildMainVerificationOptions(workspace, commit, exclusions, shardClasses));

    internal static AcceptanceRunExecutionOptions BuildMainVerificationOptions(OrchestratorWorkspace workspace,
        string commit, AcceptanceMainTreeReuse? exclusions = null, IReadOnlySet<string>? shardClasses = null) =>
        AcceptanceExecutionRunner.WithWorkspaceBudget(workspace, new(RunId: RunId(commit),
                ProjectHomeDirectory: workspace.ProjectHomeDirectoryOrNull, IntegrationBranch: workspace.IntegrationBranch,
                PinnedMainCommit: commit)
        {
            MainTreeReuse = exclusions,
            MainShardClasses = shardClasses,
            ExcludeFullVerificationOnly = false
        });

    internal static MainFullVerificationResult ExecutePlan(
        IReadOnlyDictionary<string, MainFullVerificationClassEvidence> reuse,
        Func<AcceptanceMainTreeReuse?, AcceptanceVerificationResult> execute,
        Func<AcceptanceVerificationResult, MainFullVerificationResult> conclude)
    {
        IReadOnlySet<string> excluded = new HashSet<string>(StringComparer.Ordinal);
        var verification = execute(reuse.Count == 0 ? null :
            new AcceptanceMainTreeReuse(reuse.ToDictionary(item => item.Key, item => item.Value.Tests, StringComparer.Ordinal),
                classes => excluded = classes));
        return conclude(verification) with
        {
            ReusedClassCount = excluded.Count,
            ReusedFromAttempts = excluded.Count == 0 ? null : excluded.SelectMany(name => reuse[name].AttemptIds)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            ExecutedClassCount = ReadExecutedClasses(verification)?.Count
        };
    }

    private const int DiagnosticClassCap = 100;

    internal static MainFullVerificationResult ExecuteShard(MainVerificationShard shard,
        Func<IReadOnlySet<string>, AcceptanceVerificationResult> execute,
        Func<AcceptanceVerificationResult, MainFullVerificationResult> conclude)
    {
        var planned = shard.Classes.ToHashSet(StringComparer.Ordinal);
        var verification = execute(planned);
        if (verification is { Passed: false, OutputTail: AcceptanceSelectedExecutionSession.MainShardSelectionUnavailable })
            return new("incomplete", verification.OutputTail);

        var executed = ReadExecutedClasses(verification);
        MainFullVerificationResult result;
        if (executed?.SetEquals(planned) == true)
            result = conclude(verification);
        else if (HasUnexpectedImpactSelection(ReadLanePlan(verification)))
            result = new("incomplete", "unexpected-impact-selection");
        else if (verification.Skipped)
            result = new("incomplete", "verification-skipped");
        else
            result = new("incomplete", executed?.IsSubsetOf(planned) == false ? "shard-scope-exceeded" : "shard-execution-unproven");
        result = result with
        {
            ExecutedClassCount = executed?.Count,
            ExecutedClasses = executed?.Order(StringComparer.Ordinal).ToArray()
        };

        if (result.Outcome != "incomplete" || executed is null)
            return result;

        var missing = planned.Except(executed, StringComparer.Ordinal).ToArray();
        var unexpected = executed.Except(planned, StringComparer.Ordinal).ToArray();
        return result with
        {
            MissingClasses = missing.Length == 0 ? null :
                missing.Order(StringComparer.Ordinal).Take(DiagnosticClassCap).ToArray(),
            MissingClassCount = missing.Length,
            UnexpectedClasses = unexpected.Length == 0 ? null :
                unexpected.Order(StringComparer.Ordinal).Take(DiagnosticClassCap).ToArray(),
            UnexpectedClassCount = unexpected.Length,
            FullyPassingClasses = ReadFullyPassingClasses(verification, planned, executed)
        };
    }

    private static IReadOnlyList<string> ShardTestResultPaths(AcceptanceVerificationResult verification)
    {
        if (verification.Checks is not { Count: > 0 } checks)
            return verification.TestResultPaths ?? [];

        // Reused results can have only gate paths, while skipped-only receipts can exist only on checks.
        var checkPaths = checks.SelectMany(check => check.CrosswalkDiagnostics is not null
            ? check.NormalizedTestResultPaths ?? [] : check.TestResultPaths ?? []);
        return (verification.TestResultPaths ?? []).Concat(checkPaths)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static HashSet<string>? ReadExecutedClasses(AcceptanceVerificationResult verification)
    {
        var classes = new HashSet<string>(StringComparer.Ordinal);
        var paths = ShardTestResultPaths(verification);
        foreach (var path in paths)
        {
            var read = AcceptanceTrxFailureReader.ReadClassOutcomes(path);
            if (read.Status == AcceptanceTrxReadStatus.Unparseable && IsCompletedEmptyLane(path)) continue;
            if (read.Status != AcceptanceTrxReadStatus.Readable) return null;
            classes.UnionWith(read.Rows.Where(row => row.TestName is not null &&
                (string.Equals(row.Outcome, "Passed", StringComparison.OrdinalIgnoreCase) ||
                 AcceptanceTrxOutcomeTaxonomy.IsFatal(row.Outcome) ||
                 string.Equals(row.Outcome, "NotExecuted", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(row.Outcome, "Inconclusive", StringComparison.OrdinalIgnoreCase))).Select(row => row.ClassName));
        }
        return paths.Count > 0 || verification.Passed && !verification.Skipped ? classes : null;
    }

    private static bool IsCompletedEmptyLane(string path)
    {
        try
        {
            var root = XDocument.Load(path).Root;
            if (root?.Name.LocalName != "TestRun") return false;
            var ns = root.Name.Namespace;
            var summary = root.Element(ns + "ResultSummary");
            return summary?.Attribute("outcome")?.Value == "Completed" &&
                summary.Element(ns + "Counters")?.Attribute("total")?.Value == "0" &&
                !root.Descendants().Any(element => element.Name.LocalName == "UnitTestResult");
        }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string[]? ReadFullyPassingClasses(AcceptanceVerificationResult verification,
        HashSet<string> planned, HashSet<string> executed)
    {
        var passing = new HashSet<string>(StringComparer.Ordinal);
        var nonPassing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in ShardTestResultPaths(verification))
        {
            var read = AcceptanceTrxFailureReader.ReadClassOutcomes(path);
            if (read.Status == AcceptanceTrxReadStatus.Unparseable && IsCompletedEmptyLane(path)) continue;
            if (read.Status != AcceptanceTrxReadStatus.Readable) return null;

            foreach (var row in read.Rows)
            {
                if (string.Equals(row.Outcome, "Passed", StringComparison.OrdinalIgnoreCase))
                    passing.Add(row.ClassName);
                else
                    nonPassing.Add(row.ClassName);
            }
        }

        passing.IntersectWith(planned);
        passing.IntersectWith(executed);
        passing.ExceptWith(nonPassing);
        return passing.Count == 0 ? null : passing.Order(StringComparer.Ordinal).ToArray();
    }

    internal static MainFullVerificationResult ConcludeAndRecord(AcceptanceVerificationResult verification,
        Func<IReadOnlyList<string>, IReadOnlyList<MainFullVerificationFailure>> attribute,
        Func<IReadOnlyList<string>, CancellationToken, IReadOnlyDictionary<string, MainFullVerificationRerun>> rerun, string commit,
        SelectedExecutionBackstopStore landings, EscapedFailureLedger ledger, Func<DateTimeOffset> clock,
        Action<string> error, CancellationToken cancellationToken) =>
        ConcludeAndRecord(verification, attribute,
            failures => MainFullVerificationConfirmation.Confirm(failures, rerun, cancellationToken),
            commit, landings, ledger, clock, error);

    private static MainFullVerificationResult ConcludeAndRecord(AcceptanceVerificationResult verification,
        Func<IReadOnlyList<string>, IReadOnlyList<MainFullVerificationFailure>> attribute,
        Func<IReadOnlyList<MainFullVerificationFailure>, MainFullVerificationResult> confirm, string commit,
        SelectedExecutionBackstopStore landings, EscapedFailureLedger ledger, Func<DateTimeOffset> clock,
        Action<string> error) =>
        RecordEscapedFailures(Conclude(verification, attribute, confirm), commit, landings, ledger, clock(), error);

    internal static MainFullVerificationResult RecordEscapedFailures(MainFullVerificationResult result, string commit,
        SelectedExecutionBackstopStore landings, EscapedFailureLedger ledger, DateTimeOffset now, Action<string> error)
    {
        if (result is not { Outcome: "failed", Failures.Count: > 0 })
            return result;

        try
        {
            var knownLandings = landings.ReadAsync().GetAwaiter().GetResult()?.RangeLandings ?? [];
            MainFullVerificationEscapedFailureRecorder.RecordAsync(ledger, result, commit, knownLandings, now)
                .GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidDataException or InvalidOperationException or System.Text.Json.JsonException or Microsoft.Data.Sqlite.SqliteException)
        {
            error($"{EscapedFailureRecordingFailedEvent} commit={commit} error={ex.GetType().Name}: {ex.Message}");
        }

        return result;
    }

    internal static MainFullVerificationResult Conclude(AcceptanceVerificationResult verification,
        Func<IReadOnlyList<string>, IReadOnlyList<MainFullVerificationFailure>> attribute,
        Func<IReadOnlyList<string>, CancellationToken, IReadOnlyDictionary<string, MainFullVerificationRerun>> rerun,
        CancellationToken cancellationToken) =>
        Conclude(verification, attribute,
            failures => MainFullVerificationConfirmation.Confirm(failures, rerun, cancellationToken));

    private static MainFullVerificationResult Conclude(AcceptanceVerificationResult verification,
        Func<IReadOnlyList<string>, IReadOnlyList<MainFullVerificationFailure>> attribute,
        Func<IReadOnlyList<MainFullVerificationFailure>, MainFullVerificationResult> confirm)
    {
        var result = Interpret(verification, attribute);
        if (result.Failures is not { Count: > 0 } failures)
            return result;

        var confirmation = confirm(failures);
        if (result.Outcome != "incomplete")
            return confirmation;

        return new("incomplete", confirmation.Detail is null ? result.Detail : $"{result.Detail}. {confirmation.Detail}",
            Unconfirmed: confirmation.Unconfirmed);
    }

    private static AcceptanceGateLanePlan? ReadLanePlan(AcceptanceVerificationResult verification) =>
        verification.GateLanePlanPath is { } path && verification.AttemptId is { } attemptId
            ? new OwnerConsoleGateLanePlanReader().Read(path, attemptId) : null;

    private static bool HasUnexpectedImpactSelection(AcceptanceGateLanePlan? lanePlan) =>
        lanePlan?.SelectedExecution is { Applied: true } or { StructuralCoverageScoped: true } ||
        lanePlan?.Skipped.Any(skip => skip.Reason is AcceptanceGateLaneSkip.NoBuildSystemChange or
            AcceptanceGateLaneSkip.OutsideChangeScope or AcceptanceGateLaneSkip.OutsideDependencyClosure or
            AcceptanceGateLaneSkip.OutsideAttributionScope or AcceptanceGateLaneSkip.ReplacedByFocusedCheck or
            AcceptanceGateLaneSkip.LaneNotSelected or AcceptanceGateLaneSkip.ClassNotSelected) == true;

    internal static MainFullVerificationResult Interpret(AcceptanceVerificationResult verification,
        Func<IReadOnlyList<string>, IReadOnlyList<MainFullVerificationFailure>> attribute)
    {
        var lanePlan = ReadLanePlan(verification);
        if (HasUnexpectedImpactSelection(lanePlan))
            return new("incomplete", "unexpected-impact-selection");
        if (verification.Skipped) return new("incomplete", "verification-skipped");

        var checks = verification.Checks ?? [];
        var failed = checks.Where(check => !check.Passed && !check.Advisory).ToArray();
        if (verification.Passed)
        {
            var passed = checks.Where(check => check.Passed).Select(check => check.Name).ToHashSet(StringComparer.Ordinal);
            return lanePlan is not null && verification.RequiredTestCheckNames.Count > 0 &&
                verification.RequiredTestCheckNames.All(passed.Contains) && failed.Length == 0
                ? new("passed") : new("incomplete", "required-test-checks-unproven");
        }

        var tests = new SortedSet<string>(StringComparer.Ordinal);
        var unnamedChecks = new List<string>();
        foreach (var check in failed)
        {
            var names = ReadFailedTests(check).ToArray();
            if (names.Length == 0)
                unnamedChecks.Add(check.Name);
            tests.UnionWith(names);
        }

        var detail = unnamedChecks.Count > 0
            ? $"fatal-test-identity-unavailable: {string.Join(", ", unnamedChecks)}" : null;
        if (tests.Count == 0)
            return new("incomplete", detail ?? "fatal-test-identity-unavailable");

        return new(detail is null ? "failed" : "incomplete", detail, attribute(tests.ToArray()));
    }

    private static IEnumerable<string> ReadFailedTests(AcceptanceCheckResult check)
    {
        var paths = GroupedReceiptTestResultPaths.Resolve(
            new(false, false, check.ExitCode, null, Checks: [check]), check.TestResultPaths ?? []).Paths;
        var reads = paths.Select(AcceptanceTrxFailureReader.Read).ToArray();
        if (reads.Any(read => read.Status != AcceptanceTrxReadStatus.Readable)) return [];
        return reads.SelectMany(read => read.Failures)
            .Where(failure => AcceptanceTrxOutcomeTaxonomy.IsFatal(failure.Outcome) &&
                !string.IsNullOrWhiteSpace(failure.TestName))
            .Select(failure => AcceptanceTrxTestIdentityResolver.NormalizeSelector(failure.TestName!))
            .Where(selector => !string.IsNullOrWhiteSpace(selector));
    }

    internal static IReadOnlyList<MainFullVerificationFailure> Attribute(
        SelectedExecutionBackstopStore landings, IReadOnlyList<string> tests, string checkout, string commit, string? lastPassed)
    {
        try
        {
            var knownLandings = landings.ReadAsync().GetAwaiter().GetResult()?.RangeLandings ?? [];
            return MainFullVerificationLandingAttribution.Resolve(checkout, commit, lastPassed, tests, knownLandings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidDataException or InvalidOperationException or System.Text.Json.JsonException or Microsoft.Data.Sqlite.SqliteException)
        {
            return tests.Select(test => new MainFullVerificationFailure(test)).ToArray();
        }
    }
}

internal sealed record MainFullVerificationRun(
    Func<string?, CancellationToken, MainFullVerificationResult> Execute, IDisposable? Lease = null,
    IReadOnlyList<Func<string?, CancellationToken, MainFullVerificationResult>>? ShardExecutions = null);

internal sealed record MainFullVerificationReuseSource(string AttemptId, string TestedTree,
    IReadOnlyList<string> TrxPaths, IReadOnlyCollection<string>? ExpectedClasses);

internal sealed record MainFullVerificationClassEvidence(HashSet<string> AttemptIds, IReadOnlyList<AcceptanceReusedTest> Tests);
