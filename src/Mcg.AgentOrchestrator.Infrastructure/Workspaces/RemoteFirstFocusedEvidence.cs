using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;

namespace Mcg.AgentOrchestrator.Infrastructure;

// Remote evidence and spent remote budgets own their checks. Other outcomes can fall back locally.
internal static class RemoteFirstFocusedEvidence
{
    internal static readonly TimeSpan PhaseCleanupMargin = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaximumTimerDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 2);

    internal const string ArmReceiptFileName = "arm-receipt.json";

    internal sealed record ArmReceipt(string ReceiptId, string RunId, string Arm, string CommitSha, string TreeSha,
        string ResultFolder);

    internal sealed record Outcome(IReadOnlyList<AcceptanceCheckResult> Results, ArmReceipt? Receipt = null);

    internal static async Task<Outcome> RunAsync(GoalAcceptanceVerifierTestOverrides overrides,
        TimeProvider fallbackClock, string worktreePath, IReadOnlyList<Check> checks, GoalId? goalId,
        IAcceptanceRunExecutionContext? owner, bool continueAfterFailure,
        Func<IReadOnlyList<Check>, Task<IReadOnlyList<AcceptanceCheckResult>>> runLocal, CancellationToken token,
        Action? releaseLocalPermit = null, IClassDurationHistory? history = null,
        Func<string, Action, Task>? releaseExecutorForTests = null,
        Func<Check, CancellationToken, Func<bool>, Func<bool>, Task<AcceptanceCheckResult>>? runTakeoverLocal = null)
    {
        RemoteLaneExecutorConfiguration configuration;
        try
        {
            configuration = RemoteLaneExecutorConfiguration.LoadForFocusedEvidence(
                overrides.RemoteLaneExecutorConfigurationPathForTests ?? RemoteLaneExecutorConfiguration.ResolveStorePath(worktreePath));
        }
        catch (Exception) { return new(await runLocal(checks).ConfigureAwait(false)); }
        if (configuration.FocusedEvidence.Mode != "remote-first" || goalId is null || owner is null ||
            string.IsNullOrWhiteSpace(owner.ResultsPrefix))
            return new(await runLocal(checks).ConfigureAwait(false));

        token.ThrowIfCancellationRequested();
        var clock = overrides.RemoteLaneTimeProviderForTests ?? fallbackClock;
        var runs = checks.Select(check => Candidate(check, owner.RunId, goalId.Value, clock)).ToArray();
        history ??= (checks as FocusedEvidenceCheckPlan)?.History ?? AcceptanceClassDurationHistoryAdapter.Read(worktreePath);
        foreach (var cohort in runs.OfType<Run>().GroupBy(run =>
                     (run.Check.Project, Kind: run.Check.FocusedEvidenceSelections.SelectMany(selection => selection).FirstOrDefault()?.Kind)))
        {
            var tokens = cohort.SelectMany(run => run.Check.FocusedEvidenceSelections.SelectMany(selection => selection)).ToArray();
            var model = new FocusedEvidenceGroupCostModel(cohort.Key.Project!, tokens, history);
            var deadlineModel = new FocusedEvidenceGroupCostModel(cohort.Key.Project!, tokens, history, RemoteLaneOfferPolicy.MinimumSamples);
            foreach (var run in cohort)
            {
                var selections = run.Check.FocusedEvidenceSelections;
                if (selections.Count == 0) continue;
                run.PredictedSeconds = FocusedEvidenceGroupCostModel.Sum(selections.Select(model.PredictSeconds));
                run.ObservedSeconds = FocusedEvidenceGroupCostModel.Sum(selections.Select(deadlineModel.PredictObservedSeconds));
            }
        }
        if (runs.Any(run => run?.PredictedSeconds is not null))
        {
            var order = Enumerable.Range(0, checks.Count).OrderByDescending(index => runs[index]?.PredictedSeconds)
                .ThenBy(index => runs[index]?.PredictedSeconds is null ? null : runs[index]!.Request.Filter, StringComparer.Ordinal)
                .ThenBy(index => index).ToArray();
            checks = order.Select(index => checks[index]).ToArray();
            runs = order.Select(index => runs[index]).ToArray();
        }
        foreach (var run in runs.OfType<Run>())
            Report($"REMOTE_FIRST_FOCUSED_EVIDENCE_COST lane={run.Request.Lane} predicted_seconds={FocusedEvidenceGroupCostModel.Format(run.PredictedSeconds)} heavy={FocusedEvidenceGroupCostModel.IsHeavy(run.PredictedSeconds).ToString().ToLowerInvariant()}");
        var candidates = runs.OfType<Run>().ToArray();
        var remoteHistory = candidates.Length == 0 ? null :
            RemoteLaneAdmissionHistory.Read(RemoteExecutorHealthLedger.ResolveStorePath(worktreePath));
        var grace = TimeSpan.FromSeconds(configuration.FocusedEvidence.GraceSeconds);
        var interval = overrides.RemoteLanePollInterval is { } value && value > TimeSpan.Zero ? value : TimeSpan.FromSeconds(1);
        Run? takingOver = null;
        Task? localWork = null;
        ArmReceipt? armReceipt = null;
        if (candidates.Length > 0)
        {
            var remoteWork = RunRemotePhaseAsync();
            using var ticks = CancellationTokenSource.CreateLinkedTokenSource(token);
            try
            {
                while (!remoteWork.IsCompleted)
                {
                    await Task.WhenAny(remoteWork, Task.Delay(interval, ticks.Token)).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (remoteWork.IsCompleted) break;
                    if (localWork is not null)
                    {
                        if (!localWork.IsCompleted) continue;
                        await localWork.ConfigureAwait(false);
                        localWork = null;
                    }
                    foreach (var run in candidates)
                    {
                        RemoteLaneTakeover takeover;
                        lock (run.Gate)
                        {
                            if (run.Finished || run.Takeover is not { } eligible || !eligible.TryStartLocal()) continue;
                            takeover = eligible;
                        }
                        takingOver = run;
                        localWork = ExecuteLocalAsync(run, takeover);
                        Observe(localWork);
                        break;
                    }
                }
                await remoteWork.ConfigureAwait(false);
            }
            finally
            {
                ticks.Cancel();
                Observe(remoteWork);
            }
        }

        token.ThrowIfCancellationRequested();
        // The shared local build phase is reused only after the current local execution releases it.
        if (localWork is not null && (takingOver!.Takeover!.Winner != RemoteLaneExecution.Remote ||
            runs.Any(run => run?.Verdict is null)))
            await localWork.ConfigureAwait(false);
        var limit = checks.Count;
        if (!continueAfterFailure)
            for (var index = 0; index < runs.Length; index++)
                if (runs[index]?.Verdict is { Passed: false }) { limit = index + 1; break; }
        var localChecks = checks.Take(limit).Where((_, index) => runs[index]?.Verdict is null).ToArray();
        var local = localChecks.Length == 0 ? [] : await runLocal(localChecks).ConfigureAwait(false);
        var merged = new List<AcceptanceCheckResult>();
        var localIndex = 0;
        for (var index = 0; index < limit; index++)
        {
            var result = runs[index]?.Verdict;
            if (result is null)
            {
                if (localIndex == local.Count) break;
                result = local[localIndex++];
                runs[index]?.Takeover?.TryDecide(RemoteLaneExecution.Local,
                    TimeSpan.FromMilliseconds(result.DurationMilliseconds ?? 0));
            }
            merged.Add(result);
            if (!continueAfterFailure && !result.Passed) break;
        }
        return new(merged, Volatile.Read(ref armReceipt));

        async Task ExecuteLocalAsync(Run run, RemoteLaneTakeover takeover)
        {
            try
            {
                var result = runTakeoverLocal is null
                    ? (await runLocal([run.Check]).ConfigureAwait(false)).Single()
                    : await runTakeoverLocal(run.Check, takeover.LocalToken, TryClaim,
                        () => takeover.Winner == RemoteLaneExecution.Remote).ConfigureAwait(false);
                if (runTakeoverLocal is null && !TryClaim()) return;
                if (takeover.Winner == RemoteLaneExecution.Local)
                    lock (run.Gate) run.Verdict = result;
            }
            catch (OperationCanceledException) when (takeover.Winner == RemoteLaneExecution.Remote) { }
            finally { takeover.ReleaseLocal(); }

            bool TryClaim()
            {
                lock (run.Gate)
                {
                    if (takeover.TryDecide(RemoteLaneExecution.Local)) return true;
                    takeover.Report("remote-lane-discard", RemoteLaneExecution.Local);
                    return false;
                }
            }
        }

        async Task RunRemotePhaseAsync()
        {
            var phaseStarted = clock.GetUtcNow();
            foreach (var run in candidates) run.Started = phaseStarted;
            var budget = candidates.Max(CheckTimeout) + grace + PhaseCleanupMargin;
            var admittedBudget = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
            var phaseLifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            var phaseToken = phaseLifetime.Token;
            using var phaseTimer = new CancellationTokenSource();
            var deadline = DelayUntilAsync(phaseStarted, budget, phaseTimer.Token);
            var work = Task.Run(RemoteWorkAsync);
            await Task.WhenAny(work, admittedBudget.Task, deadline).ConfigureAwait(false);
            if (!work.IsCompleted && !deadline.IsCompleted && admittedBudget.Task.IsCompletedSuccessfully && admittedBudget.Task.Result < budget)
            {
                phaseTimer.Cancel();
                budget = admittedBudget.Task.Result;
                using var admittedTimer = new CancellationTokenSource();
                await Task.WhenAny(work, DelayUntilAsync(phaseStarted, budget, admittedTimer.Token)).ConfigureAwait(false);
                admittedTimer.Cancel();
            }
            else await Task.WhenAny(work, deadline).ConfigureAwait(false);
            phaseTimer.Cancel();
            if (work.IsCompleted)
            {
                try { await work.ConfigureAwait(false); }
                finally { Observe(Task.Run(phaseLifetime.Dispose)); }
                return;
            }

            if (token.IsCancellationRequested)
            {
                CancelAndDisposeAfterWork(phaseLifetime, work);
                token.ThrowIfCancellationRequested();
            }
            var ended = clock.GetUtcNow();
            var reports = new List<Action>();
            var lanes = new List<string>();
            foreach (var run in candidates.OrderBy(run => run.Request.Lane, StringComparer.Ordinal))
            {
                if (FinishTimedOut(run, RemoteLaneOutcomeCode.CancelledAfterGrace, "cancelled-after-grace", ended, reports))
                    lanes.Add(run.Request.Lane + ":finalized");
                else if (run.Work is { IsCompleted: false })
                    lanes.Add(run.Request.Lane + ":cleanup-pending");
                run.Close();
            }
            CancelAndDisposeAfterWork(phaseLifetime, work);
            var affected = lanes.Count == 0 ? "none" : string.Join(",", lanes);
            var line = FormattableString.Invariant($"REMOTE_FIRST_FOCUSED_EVIDENCE_PHASE_BOUND elapsed_ms={(ended - phaseStarted).TotalMilliseconds:0.###} bound_ms={budget.TotalMilliseconds:0.###} lanes={affected}");
            Observe(Task.Run(() =>
            {
                Report(line);
                foreach (var report in reports) report();
            }));

            async Task RemoteWorkAsync()
            {
                RemoteLaneCoordinator? coordinator = null;
                FocusedEvidenceExecutorWaitQueue? waitQueue = null;
                string prefix;
                IRemoteLaneExecutor executor;
                var releasingLocalPermit = false;
                try
                {
                    phaseToken.ThrowIfCancellationRequested();
                    var status = GitCli.Run(worktreePath, GitCli.DefaultTimeoutMilliseconds,
                        "status", "--porcelain", "--untracked-files=all");
                    var clean = status.Succeeded && !status.DrainTimedOut && status.ProcessStarted && string.IsNullOrWhiteSpace(status.Output);
                    var head = clean ? GoalAcceptanceVerifier.ResolveGitScalar(worktreePath, "rev-parse", "HEAD") : null;
                    var tree = clean ? GoalAcceptanceVerifier.ResolveGitScalar(worktreePath, "rev-parse", "HEAD^{tree}") : null;
                    var main = clean ? GoalAcceptanceVerifier.ResolveGitScalar(worktreePath, "rev-parse", owner.IntegrationBranch) : null;
                    if (!clean || string.IsNullOrWhiteSpace(head) || string.IsNullOrWhiteSpace(tree) || string.IsNullOrWhiteSpace(main))
                    {
                        foreach (var run in candidates)
                            Finish(run, RemoteLaneOutcomeCode.NotEligibleExclusiveResource, "dirty-worktree");
                        return;
                    }
                    phaseToken.ThrowIfCancellationRequested();
                    var arm = owner.EvidenceKind == "baseline" ? "baseline" : "candidate";
                    var armKey = GoalAcceptanceVerifier.ShortHash($"{owner.RunId}\n{head}\n{arm}");
                    // Keep the prefix short enough for the SSH staging and poll subdirectories.
                    var resultFolder = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(owner.ResultsPrefix)!,
                        "remote-first", $"{arm}-{armKey}"));
                    var receiptId = "remote-first-" + armKey;
                    var receipt = new ArmReceipt(receiptId, owner.RunId, arm, head, tree, resultFolder);
                    AtomicFile.Write(Path.Combine(resultFolder, ArmReceiptFileName), stream => JsonSerializer.Serialize(stream, receipt));
                    phaseToken.ThrowIfCancellationRequested();
                    Volatile.Write(ref armReceipt, receipt);

                    prefix = Path.Combine(resultFolder, "lane");
                    executor = overrides.RemoteLaneExecutorForTests ??
                        (configuration.Executors.Any(entry => entry.Transport == "ssh")
                            ? new SshRemoteLaneExecutor(configuration, worktreePath, prefix, clock,
                                overrides.RemoteLaneTransportRunnerForTests ?? GoalAcceptanceVerifier.RunRemoteLaneTransportAsync,
                                overrides.RemoteLaneGitRunnerForTests ?? GitCli.Run)
                            : UnavailableRemoteLaneExecutor.Instance);
                    // SSH uses the attempt id in its queue and result filenames.
                    var attemptId = executor is SshRemoteLaneExecutor ? receiptId : owner.RunId;
                    var identity = new RemoteLaneCandidateIdentity(attemptId, goalId.Value, head, tree, main, "");
                    coordinator = new(configuration, identity, worktreePath, prefix, executor, clock, interval, null,
                        claimClass: RemoteExecutorClaimClass.FocusedEvidence)
                    {
                        TestSettings = owner.Settings.DeclaredTestSettings
                    };
                    // Initiate all claims in cost order before remote work can release any capacity.
                    var claimed = new List<(Run Run, RemoteLaneExecutorEntry Entry)>();
                    var waiting = new List<(Run Run, string InitialReason, TimeSpan Bound)>();
                    var eligibility = FocusedEvidenceRemoteEligibility.Create(worktreePath, configuration.MachineLocalResourceKeys);
                    foreach (var run in candidates)
                    {
                        phaseToken.ThrowIfCancellationRequested();
                        run.Request = coordinator.CreateRequest(run.Request.Lane, run.Check.Project!, run.Request.Filter,
                            identity with { ManifestIdentity = run.Request.ManifestIdentity }, "");
                        if (eligibility.Decide(run.Check) is { Eligible: false } decision)
                            Finish(run, RemoteLaneOutcomeCode.NotEligibleExclusiveResource, decision.Reason!);
                        else if (coordinator.TryClaimIdleExecutor(out var yieldReason) is not { } entry)
                        {
                            var reason = yieldReason ?? "no-idle-executor";
                            if (FocusedEvidenceGroupCostModel.IsHeavy(run.PredictedSeconds) && reason != "no-enabled-executor")
                            {
                                // OS timers have a finite maximum. Capping here keeps even extreme predictions bounded.
                                var bound = TimeSpan.FromSeconds(Math.Min(run.PredictedSeconds!.Value, MaximumTimerDelay.TotalSeconds));
                                waiting.Add((run, reason, bound));
                            }
                            else Finish(run, RemoteLaneOutcomeCode.ShadowSkippedNoExecutor, reason);
                        }
                        else
                        {
                            run.Request = run.Request with { ExecutorId = entry.Id };
                            claimed.Add((run, entry));
                        }
                    }
                    var participating = claimed.Select(pair => pair.Run).Concat(waiting.Select(pair => pair.Run)).ToArray();
                    // Executor queueing shares the remote phase deadline.
                    admittedBudget.SetResult(participating.Select(CheckTimeout).DefaultIfEmpty().Max() + grace + PhaseCleanupMargin);
                    if (waiting.Count > 0)
                        waitQueue = new(() => coordinator.TryClaimIdleExecutor(), entry => coordinator.Release(entry.Id), clock, interval);
                    var registrations = waiting.Select(pair => (pair.Run, pair.InitialReason,
                        Wait: waitQueue!.RegisterAsync(pair.Run.Request.Lane, pair.Run.PredictedSeconds!.Value, pair.Bound,
                            phaseToken, pair.Run.Request.Filter))).ToArray();
                    if (participating.Length > 0)
                    {
                        phaseToken.ThrowIfCancellationRequested();
                        releasingLocalPermit = true;
                        releaseLocalPermit?.Invoke();
                        releasingLocalPermit = false;
                    }
                    foreach (var (run, entry) in claimed)
                        run.Work = Task.Run(() => ExecuteAsync(run, entry));
                    foreach (var (run, initialReason, wait) in registrations)
                        run.Work = Task.Run(() => WaitAndExecuteAsync(run, initialReason, wait));
                    await Task.WhenAll(participating.Select(run => run.Work!)).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (phaseToken.IsCancellationRequested) { token.ThrowIfCancellationRequested(); }
                catch (Exception ex) when (!releasingLocalPermit)
                {
                    foreach (var run in candidates)
                        Finish(run, RemoteLaneOutcomeCode.Unreachable, ex.GetType().Name + ": " + ex.Message);
                }
                finally
                {
                    foreach (var run in candidates) run.Close();
                    try { waitQueue?.Dispose(); }
                    finally
                    {
                        try { coordinator?.Dispose(); } catch (Exception) { }
                    }
                }

                async Task WaitAndExecuteAsync(Run run, string initialReason,
                    Task<(RemoteLaneExecutorEntry? Entry, FocusedEvidenceExecutorWaitRecord Record)> wait)
                {
                    var (entry, record) = await wait.ConfigureAwait(false);
                    Report(FormattableString.Invariant($"REMOTE_FIRST_FOCUSED_EVIDENCE_WAIT lane={record.Lane} started={record.Started:O} ended={record.Ended:O} elapsed_ms={record.Elapsed.TotalMilliseconds:0.###} bound_ms={record.Bound.TotalMilliseconds:0.###} outcome={record.Outcome} executor={record.ExecutorId ?? "none"}"));
                    if (entry is null)
                    {
                        phaseToken.ThrowIfCancellationRequested();
                        Finish(run, RemoteLaneOutcomeCode.ShadowSkippedNoExecutor,
                            FormattableString.Invariant($"wait-{(record.Outcome == "expired-local-fallback" ? "expired" : record.Outcome)} waited_ms={record.Elapsed.TotalMilliseconds:0.###} bound_ms={record.Bound.TotalMilliseconds:0.###} initial={initialReason}"));
                        return;
                    }
                    // ExecuteAsync owns the acquired claim even if the attempt was just cancelled.
                    await ExecuteAsync(run, entry).ConfigureAwait(false);
                }

                async Task ExecuteAsync(Run run, RemoteLaneExecutorEntry entry)
                {
                    try
                    {
                        var timeout = CheckTimeout(run);
                        lock (run.Gate)
                        {
                            if (run.Finished) return;
                            run.Request = run.Request with { ExecutorId = entry.Id };
                            run.Started = clock.GetUtcNow();
                            run.Takeover = new(clock, timeout,
                                (phase, now, elapsed, fields) => AcceptanceGateLaneProgress.RemoteTimeline(goalId, run.Check.Name,
                                    phase, entry.Id, null, now, elapsed, fields, (progress, details) =>
                                        AcceptanceGateProgressReporter.Emit(progress, details, owner,
                                            overrides.OnRemoteLaneProgressLineForTests)), phaseToken);
                            run.Takeover.Report("remote-lane-offer", RemoteLaneExecution.Remote);
                            var remoteSeconds = remoteHistory!.FocusedEvidenceMedian(run.Request.Lane, run.Request.FilterHash, entry.Id);
                            run.Takeover.SetDeadline(RemoteLaneDeadline.FromEstimate(
                                remoteSeconds ?? run.ObservedSeconds ?? run.Check.EstimatedSerialSeconds, timeout));
                        }
                        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(run.Takeover.RemoteToken);
                        using var timerLifetime = CancellationTokenSource.CreateLinkedTokenSource(phaseToken);
                        var bound = DelayUntilAsync(run.Started, timeout + grace, timerLifetime.Token);
                        var poll = Task.Run(() => PollAsync(run, entry, lifetime.Token));
                        try
                        {
                            var cancellablePoll = poll.WaitAsync(lifetime.Token);
                            Observe(cancellablePoll);
                            await Task.WhenAny(cancellablePoll, bound).ConfigureAwait(false);
                            phaseToken.ThrowIfCancellationRequested();
                            if (cancellablePoll.IsCompleted) await cancellablePoll.ConfigureAwait(false);
                            else FinishTimedOut(run, RemoteLaneOutcomeCode.CancelledAfterGrace, "cancelled-after-grace", clock.GetUtcNow());
                        }
                        finally
                        {
                            if (run.Takeover.Winner == RemoteLaneExecution.Local && run.PeekResult() is not null)
                                ReportDiscard(run);
                            CancelAndDisposeAfterWork(lifetime, poll);
                            timerLifetime.Cancel();
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    { Finish(run, RemoteLaneOutcomeCode.CancelledAfterGrace, "caller-cancelled"); throw; }
                    catch (OperationCanceledException) when (phaseToken.IsCancellationRequested) { }
                    catch (OperationCanceledException) when (run.Takeover?.Winner == RemoteLaneExecution.Local) { }
                    catch (Exception ex) { Finish(run, RemoteLaneOutcomeCode.Unreachable, ex.GetType().Name + ": " + ex.Message); }
                    finally
                    {
                        run.Close();
                        run.Takeover?.ReleaseRemote();
                        if (releaseExecutorForTests is not null)
                            await releaseExecutorForTests(entry.Id, Release).ConfigureAwait(false);
                        else Release();
                        waitQueue?.Signal();
                    }

                    void Release()
                    {
                        try { coordinator!.Release(entry.Id); } catch (Exception) { }
                    }
                }

                async Task PollAsync(Run run, RemoteLaneExecutorEntry entry, CancellationToken laneToken)
                {
                    laneToken.ThrowIfCancellationRequested();
                    var submission = await executor.SubmitAsync(run.Request, laneToken).ConfigureAwait(false);
                    if (submission.Handle is not { } handle)
                    {
                        laneToken.ThrowIfCancellationRequested();
                        Finish(run, submission.FailureReason switch
                            {
                                "transport-unavailable" => RemoteLaneOutcomeCode.TransportUnavailable,
                                "executor-busy" => RemoteLaneOutcomeCode.ExecutorBusy,
                                "executor-tools-mismatch" => RemoteLaneOutcomeCode.ExecutorToolsMismatch,
                                "executor-tools-unverified" => RemoteLaneOutcomeCode.ExecutorToolsUnverified,
                                _ => RemoteLaneOutcomeCode.Unreachable
                            },
                            submission.FailureReason ?? "submission-failed");
                        return;
                    }
                    if (!run.Attach(handle, () => ReportDiscard(run))) return;
                    var heartbeat = run.Started;
                    while (true)
                    {
                        laneToken.ThrowIfCancellationRequested();
                        if (handle.HasStartedExecution) run.Takeover!.ReportRemoteStart();
                        if (handle.NewestHeartbeat is { } newest && newest > heartbeat) heartbeat = newest;
                        var now = clock.GetUtcNow();
                        if (now - run.Started > CheckTimeout(run))
                        {
                            laneToken.ThrowIfCancellationRequested();
                            FinishTimedOut(run, RemoteLaneOutcomeCode.LaneTimeout, "lane-timeout", now);
                            return;
                        }
                        var lease = RemoteLaneLeaseRule.Decide(handle, heartbeat, now, entry.LeaseSeconds);
                        if (lease.Expired)
                        {
                            var decision = new RemoteLaneLeaseDecision(now, run.Started, lease.EffectiveHeartbeat,
                                now - lease.EffectiveHeartbeat, entry.LeaseSeconds, entry.Id, entry.RunnerAlias,
                                run.Request.Lane, run.Request.AttemptId, lease.Snapshot);
                            Finish(run, RemoteLaneOutcomeCode.LeaseExpired, LeaseReason(handle, lease.Snapshot), leaseDecision: decision);
                            return;
                        }
                        if (handle.TryGetResult() is { } result)
                        {
                            Inspect(run, result, prefix);
                            return;
                        }
                        await Task.Delay(interval, laneToken).ConfigureAwait(false);
                    }
                }
            }
        }
        TimeSpan CheckTimeout(Run run) => owner.Settings.ResolveCheckTimeout(run.Check.TimeoutMinutes);

        async Task DelayUntilAsync(DateTimeOffset started, TimeSpan bound, CancellationToken cancellation)
        {
            while (bound - (clock.GetUtcNow() - started) is { Ticks: > 0 } remaining)
            {
                var delay = Task.Delay(remaining <= MaximumTimerDelay ? remaining : MaximumTimerDelay, clock, cancellation);
                if (clock.GetUtcNow() - started >= bound) return;
                await delay.ConfigureAwait(false);
            }
        }

        void Report(string line)
        {
            try { Console.WriteLine(line); } catch (Exception) { }
            try { overrides.OnRemoteLaneProgressLineForTests?.Invoke(line); } catch (Exception) { }
            try { owner.ReportRemoteLaneEvent(line); } catch (Exception) { }
        }

        void Inspect(Run run, RemoteLaneResult result, string prefix)
        {
            lock (run.Gate)
            {
                if (run.Takeover?.Winner == RemoteLaneExecution.Local) { ReportDiscard(run); return; }
                run.Takeover?.ReportRemoteCompletion();
            }
            if (RemoteLaneCoordinator.BindingMismatch(run.Request, result) is { } mismatch)
            { Finish(run, mismatch, "binding-mismatch", result); return; }
            var trx = GoalAcceptanceVerifierTestTelemetry.InspectTrxCompletionEvidence(result.TestResultPaths);
            var decision = GoalAcceptanceVerifierTestTelemetry.DecideTestShardCompletion(
                new GoalAcceptanceVerifier.CommandResult(result.ExitCode, ""), trx, requireTrxEvidence: true);
            var red = decision.FailedPredicate is AcceptanceShardCompletionPredicates.FailingTrx or
                AcceptanceShardCompletionPredicates.AssemblyCleanupFailure or AcceptanceShardCompletionPredicates.NonzeroExit;
            var code = decision.Passed ? RemoteLaneOutcomeCode.Accepted : red ? RemoteLaneOutcomeCode.RemoteRed : RemoteLaneOutcomeCode.TrxIncomplete;
            var failing = GoalAcceptanceVerifierTestTelemetry.ExtractTrxFailureIdentities(result.TestResultPaths);
            // Named test evidence is mandatory. Runner faults cannot become goal verdicts.
            if (!decision.Passed && (!red || failing.Count == 0 || result.ExitCode is 29 or 26 or 24))
            { Finish(run, code, "no-named-test-failure: " + decision.FailedPredicate, result); return; }
            var lanePrefix = Path.Combine(Path.GetDirectoryName(prefix)!, run.Request.Lane, "receipt");
            var paths = GoalAcceptanceVerifierTestTelemetry.CopyCompletedTestReceiptsToAttemptFolder(result.TestResultPaths, lanePrefix);
            var folder = Path.GetFullPath(Path.GetDirectoryName(lanePrefix)!) + Path.DirectorySeparatorChar;
            if (paths is null || paths.Count == 0 || paths.Any(path => !File.Exists(path) ||
                !Path.GetFullPath(path).StartsWith(folder, StringComparison.OrdinalIgnoreCase)))
            { Finish(run, RemoteLaneOutcomeCode.TrxIncomplete, "receipt-custody", result); return; }
            var retained = GoalAcceptanceVerifierTestTelemetry.InspectTrxCompletionEvidence(paths);
            var retainedDecision = GoalAcceptanceVerifierTestTelemetry.DecideTestShardCompletion(
                new GoalAcceptanceVerifier.CommandResult(result.ExitCode, ""), retained, requireTrxEvidence: true);
            var retainedFailures = GoalAcceptanceVerifierTestTelemetry.ExtractTrxFailureIdentities(paths);
            var coverage = GoalAcceptanceVerifierTestTelemetry.InspectFocusedEvidenceSelectionCoverage(run.Check.FocusedEvidenceSelections, paths);
            if (retained.ExecutedTestCount is not > 0 || retainedDecision.Passed != decision.Passed ||
                retainedDecision.FailedPredicate != decision.FailedPredicate ||
                (decision.Passed && (coverage.UncoveredSelections.Count > 0 || coverage.UnreadableReceiptPaths.Count > 0)) ||
                (!decision.Passed && !failing.SequenceEqual(retainedFailures)))
            { Finish(run, RemoteLaneOutcomeCode.TrxIncomplete, "retained-trx-incomplete", result); return; }
            var reason = decision.Passed ? $"remote-first accepted remote-executor={run.Request.ExecutorId}" :
                "remote-first verdict " + RemoteLaneRedEvidence.Retain(paths, lanePrefix, run.Request.ExecutorId, run.Check.Name, result.ExitCode);
            var verdict = new AcceptanceCheckResult(run.Check.Name, decision.Passed, result.ExitCode, decision.Passed ? null : reason,
                ResultSummary: $"remote-executor={run.Request.ExecutorId}" + (decision.Passed ? "" : " remote-red failing=" + string.Join(",", retainedFailures)),
                TestResultPaths: paths, TestResultAttemptId: owner.RunId, ExecutedTestCount: retained.ExecutedTestCount,
                DiscoveredTestCount: retained.DiscoveredTestCount, CompletionDecision: retainedDecision,
                TestProjectPath: run.Check.Project, FailingTestIdentities: retainedFailures) { LaneToolResolution = result.LaneToolResolution };
            // Normalize only retained evidence; conversion cannot change the source verdict.
            var normalizedPaths = new List<string>();
            var trxFailureProjectionValidated = false;
            NormalizedTestResultWriteFailure? conversionFailure = null;
            foreach (var path in paths)
            {
                var normalized = NormalizedGateResultStep.Apply(verdict, path, NormalizedGateResultStep.TrxSourceLabel);
                if (normalized.NormalizedTestResultPaths is { } written) normalizedPaths.AddRange(written);
                trxFailureProjectionValidated |= normalized.TrxFailureProjectionValidated;
                if (normalized.NormalizedTestResultWriteFailure is not { } failure) continue;
                conversionFailure = conversionFailure is null ? failure : conversionFailure with
                {
                    Detail = conversionFailure.Detail + Environment.NewLine +
                        $"TargetPath={failure.TargetPath}; Reason={failure.Reason}; Detail={failure.Detail}"
                };
            }
            verdict = verdict with
            {
                NormalizedTestResultPaths = normalizedPaths.ToArray(),
                TrxFailureProjectionValidated = trxFailureProjectionValidated,
                NormalizedTestResultWriteFailure = conversionFailure
            };
            Finish(run, code, reason, result, verdict);
        }

        bool FinishTimedOut(Run run, RemoteLaneOutcomeCode code, string reason, DateTimeOffset ended,
            List<Action>? deferredReports = null) =>
            Finish(run, code, reason, timeoutAt: ended, deferredReports: deferredReports);

        bool Finish(Run run, RemoteLaneOutcomeCode code, string reason, RemoteLaneResult? result = null,
            AcceptanceCheckResult? verdict = null, DateTimeOffset? timeoutAt = null, List<Action>? deferredReports = null,
            RemoteLaneLeaseDecision? leaseDecision = null)
        {
            RemoteLaneRequest request;
            IRemoteLaneAttemptDiagnosticsSource? diagnostics;
            var ended = timeoutAt ?? clock.GetUtcNow();
            TimeSpan elapsed;
            lock (run.Gate)
            {
                if (run.Takeover?.Winner == RemoteLaneExecution.Local)
                {
                    if (result is not null) ReportDiscard(run);
                    return false;
                }
                if (run.Finished) return false;
                if (timeoutAt is not null && (token.IsCancellationRequested || run.Takeover?.LocalStarted == true))
                {
                    // The local execution is now responsible for producing a verdict.
                    run.Finished = run.Takeover?.LocalStarted == true;
                    return false;
                }
                request = run.Request;
                diagnostics = run.Diagnostics;
                elapsed = ended >= run.Started ? ended - run.Started : TimeSpan.Zero;
                if (timeoutAt is not null)
                {
                    var command = new GoalAcceptanceVerifier.CommandResult(-1, "", TimedOut: true,
                        Timeout: CheckTimeout(run), Elapsed: elapsed);
                    var summary = AcceptanceCommandResultSummary.BuildTimeoutSummary(command);
                    verdict = new(AcceptanceCommandResultSummary.BuildTimeoutFailureName(run.Check, command),
                        false, command.ExitCode, $"{reason} lane={request.Lane} {summary}",
                        DurationMilliseconds: (long)elapsed.TotalMilliseconds, ResultSummary: summary,
                        FailureClassification: AcceptanceShardCompletionPredicates.TimedOut, TestResultAttemptId: owner.RunId,
                        CompletionDecision: GoalAcceptanceVerifierTestTelemetry.DecideTestShardCompletion(command,
                            GoalAcceptanceVerifierTestTelemetry.InspectTrxCompletionEvidence(null)),
                        TestProjectPath: run.Check.Project);
                }
                if (verdict is not null) run.Takeover?.TryDecide(RemoteLaneExecution.Remote);
                run.Finished = true;
                run.Verdict = verdict;
            }
            reason = verdict is null ? "remote-first-fallback: " + reason : reason;
            if (deferredReports is null) RecordOutcome();
            else deferredReports.Add(RecordOutcome);
            return true;

            void RecordOutcome()
            {
                var snapshot = leaseDecision?.Snapshot;
                JsonElement? lastStatus = snapshot?.LastStatus;
                if (snapshot is null)
                    try { lastStatus = diagnostics?.Snapshot().LastStatus?.Clone(); }
                    catch (Exception) { }
                var usage = RemoteLaneResourceUsage.TryRead(lastStatus);
                var faultOwner = code is RemoteLaneOutcomeCode.Accepted or RemoteLaneOutcomeCode.NotEligibleExclusiveResource or
                    RemoteLaneOutcomeCode.ExecutorToolsMismatch or RemoteLaneOutcomeCode.ExecutorBusy or
                    RemoteLaneOutcomeCode.ShadowSkippedNoExecutor or RemoteLaneOutcomeCode.CancelledAfterGrace ? null : "executor";
                RemoteExecutorHealthLedger.Append(RemoteExecutorHealthLedger.ResolveStorePath(worktreePath), new(ended,
                    request.ExecutorId, request.AttemptId, request.Lane, code,
                    RemoteLaneFaultOwner.Resolve(faultOwner, lastStatus, request.AttemptId),
                    new(request.ExecutorId, request.Lane, request.VerifyingCommitSha, request.CandidateTreeSha, request.MainSha, request.FilterHash, request.ManifestIdentity),
                    result is null ? null : new(result.ExecutorId, result.Lane, result.VerifyingCommitSha, result.ObservedTreeSha, result.MainSha, result.FilterHash, result.ManifestIdentity),
                    reason, GoalId: request.GoalId, RemoteExecutedCount: verdict?.ExecutedTestCount,
                    RemoteFailingTests: verdict?.FailingTestIdentities, RemoteDurationSeconds: elapsed.TotalSeconds,
                    Attempt: leaseDecision is null ? null : new([], snapshot?.Poll, snapshot?.Fetches ?? [], lastStatus,
                        null, null, leaseDecision),
                    RemoteTestHostCpuSeconds: usage?.TestHostCpuSeconds, RemoteTestHostPeakWorkingSetBytes: usage?.TestHostPeakWorkingSetBytes,
                    RemoteAvailableMemoryMbMin: usage?.AvailableMemoryMbMin, RemoteResourceSamples: usage?.ResourceSamples));
                var line = $"REMOTE_FIRST_FOCUSED_EVIDENCE lane={request.Lane} outcome={JsonNamingPolicy.KebabCaseLower.ConvertName(code.ToString())} reason={reason}";
                Report(line);
            }
        }

        void ReportDiscard(Run run)
        {
            lock (run.Gate)
            {
                if (run.Discarded) return;
                run.Takeover?.ReportRemoteCompletion();
                run.Discarded = true;
                run.Takeover?.Report("remote-lane-discard", RemoteLaneExecution.Remote);
            }
        }

    }

    private static Run? Candidate(Check check, string attempt, string goal, TimeProvider clock)
    {
        if (!check.IsFocusedEvidenceSelection || check.Project is null ||
            !Path.GetFileName(check.Project.Replace('\\', '/')).Equals("Mcg.AgentOrchestrator.Infrastructure.Tests.csproj", StringComparison.OrdinalIgnoreCase)) return null;
        var index = check.Arguments.ToList().FindIndex(arg => arg == "--filter");
        if (index < 0 || index + 1 >= check.Arguments.Count) return null;
        var filter = check.Arguments[index + 1];
        return new(check, new("", attempt, goal, RemoteFocusedEvidenceShadow.LaneName(check.Project, filter), check.Project,
            filter, GoalAcceptanceVerifier.ShortHash(filter), "", "", "",
            RemoteFocusedEvidenceShadow.ManifestIdentity(check.Project, filter, check.Runner ?? "")), clock.GetUtcNow());
    }

    private static string LeaseReason(IRemoteLaneHandle handle, RemoteLaneHandleDiagnostics? snapshot)
    {
        try
        {
            return RemoteLaneQueuedLiveness.LeaseReason(snapshot?.Poll ?? (handle as IRemoteLaneAttemptDiagnosticsSource)?.Snapshot().Poll);
        }
        catch (Exception) { }
        return "lease-expired";
    }

    private static void Observe(Task task) => _ = task.ContinueWith(completed => { _ = completed.Exception; },
        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    private static void CancelAndDisposeAfterWork(CancellationTokenSource lifetime, Task work)
    {
        var stopping = lifetime.CancelAsync();
        Observe(work);
        Observe(stopping);
        Observe(Task.WhenAll(work, stopping).ContinueWith(completed =>
        {
            _ = completed.Exception;
            lifetime.Dispose();
        }, TaskScheduler.Default));
    }

    private sealed class Run(Check check, RemoteLaneRequest request, DateTimeOffset started)
    {
        internal object Gate { get; } = new();
        internal Check Check { get; } = check;
        internal RemoteLaneRequest Request { get; set; } = request;
        internal DateTimeOffset Started { get; set; } = started;
        internal double? PredictedSeconds { get; set; }
        internal double? ObservedSeconds { get; set; }
        internal AcceptanceCheckResult? Verdict { get; set; }
        internal bool Finished { get; set; }
        internal bool Discarded { get; set; }
        internal RemoteLaneTakeover? Takeover { get; set; }
        private bool _closed;
        private IRemoteLaneHandle? _handle;
        internal volatile Task? Work;
        internal IRemoteLaneAttemptDiagnosticsSource? Diagnostics => _handle as IRemoteLaneAttemptDiagnosticsSource;
        internal bool Attach(IRemoteLaneHandle handle, Action discard)
        {
            lock (Gate)
                if (!_closed && !Finished) { _handle = handle; return true; }
            if (Takeover?.Winner == RemoteLaneExecution.Local && Peek(handle) is not null) discard();
            Cleanup(handle);
            return false;
        }
        internal RemoteLaneResult? PeekResult()
        {
            IRemoteLaneHandle? handle;
            lock (Gate) handle = _handle;
            return handle is null ? null : Peek(handle);
        }
        private static RemoteLaneResult? Peek(IRemoteLaneHandle handle)
        {
            try { return handle.TryGetResult(); } catch (Exception) { return null; }
        }
        internal void Close()
        {
            IRemoteLaneHandle? handle;
            lock (Gate) { _closed = true; handle = _handle; _handle = null; }
            if (handle is not null) Cleanup(handle);
        }
        private static void Cleanup(IRemoteLaneHandle handle) => Observe(Task.Run(() =>
        {
            try { (handle as IRemoteLaneQueuedJobCancellation)?.RequestQueuedJobCancellation(); } catch (Exception) { }
            try { handle.Abandon(); } catch (Exception) { }
        }));
    }
}
