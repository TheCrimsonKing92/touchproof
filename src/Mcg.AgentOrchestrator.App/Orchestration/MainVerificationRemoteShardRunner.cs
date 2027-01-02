using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class MainVerificationRemoteShardRunner(
    OrchestratorWorkspace workspace, RemoteLaneExecutorConfiguration configuration,
    Func<string, IRemoteLaneExecutor> createExecutor, TimeProvider clock, TimeSpan pollInterval)
{
    private const string Lane = "main-verification-shard";
    internal TimeProvider Clock => clock;

    internal static MainVerificationRemoteShardRunner? CreateDefault(OrchestratorWorkspace workspace)
    {
        var root = workspace.ExecutionDirectory;
        var configuration = RemoteLaneExecutorConfiguration.Load(RemoteLaneExecutorConfiguration.ResolveStorePath(root));
        if (!configuration.Enabled) return null;
        var executors = configuration.Executors.Where(entry => entry.AdmissionEnabled && entry.Transport == "ssh").ToArray();
        if (executors.Length == 0) return null;
        configuration = configuration with { Executors = executors };
        return new(workspace, configuration, prefix => new SshRemoteLaneExecutor(configuration, root, prefix,
            TimeProvider.System, AcceptanceProcessRunner.RunProcessAsync, GitCli.Run),
            TimeProvider.System, TimeSpan.FromSeconds(1));
    }

    internal Claim? TryClaim(string commit, CancellationToken token, out string reason,
        string? preferredExecutorId = null, string? excludedExecutorId = null)
    {
        token.ThrowIfCancellationRequested();
        var root = workspace.ExecutionDirectory;
        var tree = GitCli.Run(root, "rev-parse", "--verify", $"{commit}^{{tree}}");
        if (!tree.Succeeded || tree.DrainTimedOut)
        {
            reason = "remote-tree-unavailable";
            return null;
        }

        // Retries and different shards of the same commit have independent queue entries and receipts.
        var attemptId = $"mv-{Guid.NewGuid():N}";
        var identity = new RemoteLaneCandidateIdentity(attemptId, MainFullVerificationRunner.RunId(commit),
            commit, tree.Output.Trim(), commit, "");
        var prefix = Path.Combine(workspace.OrchestratorDirectory, "main-verification-remote", attemptId, "remote");
        var executor = createExecutor(prefix);
        RemoteLaneCoordinator? coordinator = new RemoteLaneCoordinator(configuration, identity, root, prefix, executor, clock,
            pollInterval, onOutcome: null, claimClass: RemoteExecutorClaimClass.MainVerification);
        try
        {
            string? yieldReason;
            var entry = (preferredExecutorId, excludedExecutorId) switch
            {
                (null, null) => coordinator.TryClaimIdleExecutor(out yieldReason),
                ({ } preferred, null) => coordinator.TryClaimNamedExecutor(preferred, out yieldReason),
                (null, { } excluded) => coordinator.TryClaimIdleExecutorExcept(excluded, out yieldReason),
                _ => throw new ArgumentException("A claim cannot specify both preference and exclusion.")
            };
            if (entry is null)
            {
                reason = yieldReason ?? "no-idle-executor";
                return null;
            }

            var occupancyRoot = AcceptancePartitionVerdictCache.ResolveHostStateRoot(root);
            if (RemoteExecutorSlotArbiter.LiveDemandClasses(occupancyRoot, entry.Id, clock.GetUtcNow())
                .Contains(nameof(RemoteExecutorClaimClass.Gate), StringComparer.Ordinal))
            {
                reason = "yield-to-gate";
                return null;
            }

            var claim = new Claim(coordinator, entry, executor, identity, prefix);
            coordinator = null;
            reason = "";
            return claim;
        }
        finally { coordinator?.Dispose(); }
    }

    internal Outcome Run(Claim claim, MainVerificationShard shard, string checkout, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var settings = AcceptanceGateEngineSettings.Load(checkout, workspace.ProjectHomeDirectoryOrNull);
            var classes = shard.Classes.ToHashSet(StringComparer.Ordinal);
            if (classes.Count == 0 || SelectProject(checkout, settings, classes) is not { Project: { } project } check)
                return new("remote-project-ambiguous");

            var selection = string.Join('|', classes.Order(StringComparer.Ordinal).Select(name => $"FullyQualifiedName={name}"));
            var filter = $"({selection})&Category!=HostIntegration";
            var testSettings = AcceptanceHostTestSettings.Resolve(settings.DeclaredTestSettings, configuration)
                .ForExecutor(Lane, claim.Entry.Id);
            var timeout = settings.ResolveCheckTimeout(check.TimeoutMinutes);
            var budget = RemoteLaneTestHostBudget.Decide(timeout, null);
            var request = claim.Coordinator.CreateRequest(Lane, project, filter, claim.Identity, claim.Entry.Id) with
            {
                TestSettings = testSettings.Settings, TestSettingsHost = testSettings.Host,
                TestHostTimeoutSeconds = budget.Seconds, TestHostBudget = budget
            };
            return SubmitAndReadAsync(claim.Executor, claim.Entry.LeaseSeconds, claim.Prefix, request, timeout, token)
                .GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            JsonException or System.Xml.XmlException)
        {
            return new($"remote-evidence-unavailable: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private Check? SelectProject(string checkout, AcceptanceGateEngineSettings settings, IReadOnlySet<string> planned)
    {
        Check? selected = null;
        var localKeys = configuration.MachineLocalResourceKeys
            .Except(configuration.ExecutorSerializedResourceKeys, StringComparer.Ordinal).ToArray();
        foreach (var project in settings.DeclaredDotnetTestChecks.GroupBy(check => check.Project!, StringComparer.OrdinalIgnoreCase))
        {
            var matching = AcceptanceTestClassSourceScanner.ScanProject(checkout, project.Key)
                .Where(test => planned.Contains(test.FullName)).ToArray();
            if (matching.Length == 0) continue;
            if (selected is not null || !planned.SetEquals(matching.Select(test => test.FullName)))
                return null;

            var check = DotnetStructuralCoverageDiscovery.BuildTrustedCheck(checkout, project.Key, project.ToArray());
            if (!AcceptanceCheckCommandBuilder.UsesMicrosoftTestingPlatform(check) ||
                !project.Any(candidate => AcceptanceCheckCommandBuilder.ExtractMtpCompatibleArguments(candidate.Arguments, []) is null) ||
                project.Any(candidate => IsRestricted(candidate.ExclusiveResourceKeys, candidate.RequiresBuildSystemChange)) ||
                settings.BalancedLanePool?.IsolationConstraints?.Any(constraint =>
                    matching.Any(test => test.Constraint == constraint.Name) &&
                    IsRestricted(constraint.ExclusiveResourceKeys, constraint.RequiresBuildSystemChange)) == true)
                return null;
            selected = check;
        }
        return selected;

        bool IsRestricted(IReadOnlyList<string> keys, bool requiresBuildSystemChange) =>
            requiresBuildSystemChange || RemoteLaneResourceEligibility.ExclusionReason(keys, false, localKeys) is not null;
    }

    internal async Task<Outcome> SubmitAndReadAsync(IRemoteLaneExecutor executor, int leaseSeconds, string prefix,
        RemoteLaneRequest request, TimeSpan timeout, CancellationToken token)
    {
        using var deadline = new CancellationTokenSource(timeout, clock);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        var heartbeat = clock.GetUtcNow();
        IRemoteLaneHandle? handle = null;
        var folder = Path.GetDirectoryName(prefix)!;
        var completed = false;
        try
        {
            var submission = await executor.SubmitAsync(request, lifetime.Token).ConfigureAwait(false);
            handle = submission.Handle;
            lifetime.Token.ThrowIfCancellationRequested();
            if (handle is null) return new(submission.FailureReason ?? "submission-failed");

            var accepted = clock.GetUtcNow();
            var record = new ActivationAdmissionRemoteVerificationCensus.Record(1, accepted, accepted, null, leaseSeconds);
            long? published = null;
            while (true)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                if (handle.NewestHeartbeat is { } newest)
                {
                    if (newest > heartbeat) heartbeat = newest;
                    // Submission can carry a heartbeat from before local handle receipt.
                    if (newest >= accepted && (record.HeartbeatAt is null || newest > record.HeartbeatAt))
                        record = record with { HeartbeatAt = newest };
                }
                var now = clock.GetUtcNow();
                var lease = RemoteLaneLeaseRule.Decide(handle, heartbeat, now, leaseSeconds);
                if (lease.Expired) return new("lease-expired");
                heartbeat = lease.EffectiveHeartbeat;
                if (published is null || clock.GetElapsedTime(published.Value) >= TimeSpan.FromSeconds(10))
                {
                    record = record with { LastPollAt = now };
                    if (ActivationAdmissionRemoteVerificationCensus.TryWrite(folder, record))
                        published = clock.GetTimestamp();
                }
                if (handle.TryGetResult() is { } result)
                {
                    completed = true;
                    lifetime.Token.ThrowIfCancellationRequested();
                    return Adapt(request, result, prefix);
                }
                await Task.Delay(pollInterval, lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new(deadline.IsCancellationRequested ? "lane-timeout" : "remote-cancelled");
        }
        catch (RemoteLaneTransportException ex)
        {
            return new($"remote-transport-failed: {ex.Message}");
        }
        finally
        {
            if (handle is not null)
                ActivationAdmissionRemoteVerificationCensus.Remove(folder);
            if (!completed)
            {
                try { (handle as IRemoteLaneQueuedJobCancellation)?.RequestQueuedJobCancellation(); }
                catch (Exception) { /* Best effort, as in RemoteLaneCoordinator. */ }
            }
            try { handle?.Abandon(); }
            catch (Exception) { /* Best effort, as in RemoteLaneCoordinator. */ }
        }
    }

    private static Outcome Adapt(RemoteLaneRequest request, RemoteLaneResult result, string prefix)
    {
        if (RemoteLaneCoordinator.BindingMismatch(request, result) is { } mismatch)
            return new(mismatch.ToString());

        var folder = Path.GetDirectoryName(prefix)!;
        if (result.TestResultPaths.Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Count()
            != result.TestResultPaths.Count)
            return new("remote-trx-incomplete");
        var paths = GoalAcceptanceVerifierTestTelemetry.CopyCompletedTestReceiptsToAttemptFolder(result.TestResultPaths, prefix);
        if (paths is not { Count: > 0 } || paths.Any(path => !File.Exists(path) ||
            !string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), folder, StringComparison.OrdinalIgnoreCase)))
            return new("remote-trx-incomplete");

        var trx = GoalAcceptanceVerifierTestTelemetry.InspectTrxCompletionEvidence(paths);
        var decision = GoalAcceptanceVerifierTestTelemetry.DecideTestShardCompletion(
            new GoalAcceptanceVerifier.CommandResult(result.ExitCode, ""), trx, requireTrxEvidence: true);
        var red = decision.FailedPredicate is AcceptanceShardCompletionPredicates.FailingTrx or
            AcceptanceShardCompletionPredicates.AssemblyCleanupFailure or AcceptanceShardCompletionPredicates.NonzeroExit;
        var failures = red ? GoalAcceptanceVerifierTestTelemetry.ExtractTrxFailureIdentities(paths) : [];
        if (trx.ExecutedTestCount is not > 0 ||
            (!decision.Passed && (!red || failures.Count == 0 || result.ExitCode is 29 or 26 or 24)))
            return new($"remote-trx-incomplete: {decision.FailedPredicate}");

        var lanePlan = prefix + AcceptanceGateLanePlan.ArtifactSuffix;
        File.WriteAllText(lanePlan,
            new AcceptanceGateLanePlan(AcceptanceGateLanePlan.CurrentSchemaVersion, request.AttemptId, [Lane], []).ToJson());
        var check = new AcceptanceCheckResult(Lane, decision.Passed, result.ExitCode, null, TestResultPaths: paths,
            TestResultAttemptId: request.AttemptId, ExecutedTestCount: trx.ExecutedTestCount,
            DiscoveredTestCount: trx.DiscoveredTestCount, CompletionDecision: decision, TestProjectPath: request.Project,
            FailureClassification: decision.FailedPredicate, FailingTestIdentities: failures);
        return new(null, new AcceptanceVerificationResult(decision.Passed, false, result.ExitCode, null,
            Checks: [check], TestResultPaths: paths)
        {
            AttemptId = request.AttemptId, GateLanePlanPath = lanePlan, RequiredTestCheckNames = [Lane]
        });
    }

    internal sealed record Outcome(string? Reason, AcceptanceVerificationResult? Verification = null);

    internal sealed class Claim(RemoteLaneCoordinator coordinator, RemoteLaneExecutorEntry entry,
        IRemoteLaneExecutor executor, RemoteLaneCandidateIdentity identity, string prefix) : IDisposable
    {
        private RemoteLaneCoordinator? _coordinator = coordinator;
        internal RemoteLaneCoordinator Coordinator => _coordinator ?? throw new ObjectDisposedException(nameof(Claim));
        internal RemoteLaneExecutorEntry Entry { get; } = entry;
        internal IRemoteLaneExecutor Executor { get; } = executor;
        internal RemoteLaneCandidateIdentity Identity { get; } = identity;
        internal string Prefix { get; } = prefix;

        public void Dispose() => Interlocked.Exchange(ref _coordinator, null)?.Dispose();
    }
}
