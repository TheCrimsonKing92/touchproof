using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorStewardHost
{
    private readonly ConductorStewardTriggerStore _triggers;
    private readonly ConductorStewardTriggerDetector _detector;
    private readonly IConductorStewardModelRound _model;
    private readonly IOperatorIntentStore _intents;
    private readonly AdjudicationEvidenceResolver _evidence;
    private readonly Func<GoalId, long?> _version;
    private readonly Func<Goal, string> _workingDirectory;
    private readonly IGoalLifecycleEventWriter _lifecycle;
    private readonly ConductEventLogWriter _conduct;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly ConductorStewardCaseDSources? _caseDSources;
    private readonly ConductorStewardCaseG? _caseG;
    private readonly Dictionary<GoalId, (string Head, DateTimeOffset QuietSince, string Reason)> _caseGSkips = [];
    private bool _caseGTriggersSuperseded;
    private Func<(ConductorBatchLoop.LiveAcceptanceCensus Census, int Width)>? _captureAcceptanceOccupants;
    private Func<Goal, int>? _getAcceptanceSlotCount;
    private readonly CancellationTokenSource _shutdown = new();
    private Task<string>? _round;
    private ConductorStewardStoredTrigger? _running;
    private long? _claimedGoalVersion;
    private AgentOrchestratorKernel? _kernel;
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    internal ConductorStewardHost(
        ConductorStewardTriggerStore triggers,
        ConductorStewardTriggerDetector detector,
        IConductorStewardModelRound model,
        IOperatorIntentStore intents,
        AdjudicationEvidenceResolver evidence,
        Func<GoalId, long?> version,
        Func<Goal, string> workingDirectory,
        IGoalLifecycleEventWriter lifecycle,
        ConductEventLogWriter conduct,
        Func<DateTimeOffset>? utcNow = null,
        bool enabled = true,
        ConductorStewardDeterministicRoute? deterministicRoute = null,
        ConductorStewardCaseDSources? caseDSources = null,
        ConductorStewardCaseG? caseG = null)
    {
        _triggers = triggers;
        _detector = detector;
        _model = model;
        _intents = intents;
        _evidence = evidence;
        _version = version;
        _workingDirectory = workingDirectory;
        _lifecycle = lifecycle;
        _conduct = conduct;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _caseDSources = caseDSources;
        _caseG = caseG;
        _deterministicRoute = deterministicRoute ?? new ConductorStewardDeterministicRoute();
        Enabled = enabled;
    }

    internal bool Enabled { get; set; }
    internal Task? CurrentRound => _round;

    internal void UseAcceptanceOccupants(Func<(ConductorBatchLoop.LiveAcceptanceCensus Census, int Width)> source,
        Func<Goal, int>? getAcceptanceSlotCount = null)
    {
        _captureAcceptanceOccupants = source;
        _getAcceptanceSlotCount = getAcceptanceSlotCount;
    }

    internal void Stop()
    {
        var interrupted = _round is { IsCompleted: false };
        _shutdown.Cancel();
        var drained = true;
        try { drained = _round?.Wait(TimeSpan.FromSeconds(30)) ?? true; }
        catch (AggregateException) { }
        if (_running is { } running)
        {
            if (_round is { IsCompletedSuccessfully: true } completed && _claimedGoalVersion is { } version)
                _triggers.PreserveCompletedRound(running.Key, completed.Result, version);
            else if (interrupted && (_round is { IsCompleted: false } or { IsCanceled: true } ||
                                     _round?.Exception?.GetBaseException() is OperationCanceledException))
            {
                _triggers.ReleaseClaim(running.Key);
                Record(running.Trigger, "released", "conductor-stop", null);
            }
            else
            {
                _triggers.MarkServiced(running.Key, "model-failure", null);
                Record(running.Trigger, "model-failure", "conductor-stop", null);
            }
            _running = null;
            _round = null;
            _claimedGoalVersion = null;
        }
        if (!drained)
            throw new InvalidOperationException("Steward model round did not drain after conductor shutdown cancellation.");
    }

    internal static ConductorStewardHost CreateDefault(OrchestratorWorkspace workspace, bool enabled,
        Func<Mcg.AgentOrchestrator.Core.Conductor.ConductorAutonomyPolicy>? policy = null)
    {
        var receipts = new MainDriftReceiptStore(workspace.OrchestratorDirectory);
        var caseDSources = ConductorStewardCaseDSources.CreateDefault(workspace);
        var solo = new ConductorParallelAcceptanceAttemptCoordinator(
            Path.Combine(workspace.OrchestratorDirectory, "acceptance-gate-attempts"),
            workspace.IntegrationBranch, workspace.ExecutionDirectory);
        var grouped = new ConductorGroupedGateAttemptCoordinator(
            Path.Combine(workspace.OrchestratorDirectory, "grouped-gate-attempts"));
        var caseGReads = new ConductorStewardCaseGTickReads(grouped.ReadAll, _ => workspace.ExecutionDirectory);
        ConductorStewardHost? host = null;
        host = new ConductorStewardHost(
            new ConductorStewardTriggerStore(Path.Combine(workspace.OrchestratorDirectory, "steward-triggers.db")),
            new ConductorStewardTriggerDetector(
                (goal, className) => CandidateAddedClassCollection(workspace, goal, className),
                goal => ConductorStewardAcceptanceTrxResolver.Resolve(workspace.OrchestratorDirectory, goal), caseDSources,
                new ConductorStewardAnsweredBlockerDetector(goal =>
                    host?._kernel?.HumanInputRequests.Where(request => request.GoalId == goal.Id).ToArray() ?? []),
                new ConductorStewardMainDriftDetector(goal => MainDriftDispatchIntegration.ObserveMainDrift(
                    receipts, workspace.ExecutionDirectory, workspace.IntegrationBranch, goal.Id),
                    id => File.GetLastWriteTimeUtc(Path.Combine(workspace.OrchestratorDirectory,
                        "main-drift-receipts", id.Value + ".json"))),
                new ConductorStewardApparatusGateDetector(workspace.OrchestratorDirectory)),
            new ClaudeConductorStewardModelRound(Path.Combine(workspace.OrchestratorDirectory, "steward-rounds"),
                lessons: new ConductorLessonSelector(workspace.OperatorLessonsStorePath,
                    message => new ConductEventLogWriter(workspace.ConductEventsLogPath)
                        .Append("steward-lessons", null, message)),
                catalogLoader: () => ModelFunctionCatalogStore.Load(workspace.ModelFunctionCatalogPath)),
            SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory),
            new AdjudicationEvidenceResolver(workspace.OrchestratorDirectory),
            goalId => SqliteOrchestratorStateRepository.TryLoadGoalStateVersionAsync(
                Path.Combine(workspace.OrchestratorDirectory, "state.db"), goalId.Value,
                CancellationToken.None).GetAwaiter().GetResult(),
            goal => GoalWorktrees.TryResolve(workspace.ExecutionDirectory, goal.Id) ?? workspace.ExecutionDirectory,
            new GoalLifecycleEventWriter(workspace.GoalLifecycleEventsDirectory, integrationBranch: workspace.IntegrationBranch),
            new ConductEventLogWriter(workspace.ConductEventsLogPath),
            enabled: enabled,
            deterministicRoute: new ConductorStewardDeterministicRoute(
                new GitConductorStewardTrackedFileLister(),
                new ManifestConductorStewardLaneSubstringResolver(workspace.ProjectHomeDirectoryOrNull)),
            caseDSources: caseDSources,
            caseG: new ConductorStewardCaseG(
                OperatorIntentCoordinator.BuildLiveAcceptanceAttemptQuery(solo),
                caseGReads.InUnreconciledGroupedGate,
                caseGReads.HasLandingEvidence,
                caseDSources.ResolveHead,
                beginTick: caseGReads.BeginTick,
                latestSoloAttempt: goalId => solo.TryReadLatest(
                    goalId.Value, ConductorParallelAcceptanceAttemptCoordinator.GateDispatchKind)));
        if (policy is not null)
            host.UseAcceptanceOccupants(() =>
                (LiveAcceptanceOccupantListing.CaptureStewardAcceptanceOccupants(solo.GetAllCapacityReservingAttempts,
                    () => new([])), policy().AcceptanceWidth));
        return host;
    }

    internal void SupersedeLegacyCaseG()
    {
        if (_caseGTriggersSuperseded) return;
        foreach (var closed in _triggers.SupersedePendingCaseG())
            Record(closed.Trigger, "superseded", "superseded-by-conductor-regate", null);
        _caseGTriggersSuperseded = true;
    }

    internal IReadOnlySet<GoalId> ServiceTick(AgentOrchestratorKernel kernel, string? onlyGoalId = null,
        Action<OperatorIntentRecord>? onCaseGRegate = null)
    {
        _kernel = kernel;
        var changed = new HashSet<GoalId>();
        SupersedeLegacyCaseG();
        StewardOwnerQuestionHoldReconciler.Reconcile(kernel, _conduct, onlyGoalId, changed);
        if (_caseG is not null)
            ReconcileCaseGHolds(kernel, onlyGoalId, changed);
        if (!Enabled) return changed;
        (_model as IConductorModelBindingRefresh)?.RefreshBindings();
        var now = _utcNow();
        ReconcileSubmittedRoutes();
        if (_caseG is not null)
        {
            _caseG.BeginTick();
            Func<Goal, bool?>? acceptanceHold = null;
            Func<Goal, bool?>? freshAcceptanceHold = null;
            if (_captureAcceptanceOccupants is { } capture)
            {
                (ConductorBatchLoop.LiveAcceptanceCensus Census, int Width) Capture()
                {
                    var snapshot = capture();
                    if (snapshot.Census.CaptureFailure is { } failure)
                        _conduct.Append("steward", null, $"case=G reason=live-census-unavailable " +
                            $"error={ConductorBatchLoop.SanitizeReason(failure.Message)}");
                    return snapshot;
                }
                static bool? Queued(Goal goal, (ConductorBatchLoop.LiveAcceptanceCensus Census, int Width) occupancy,
                    Func<Goal, int>? slotCount)
                {
                    var (census, width) = occupancy;
                    return ConductorStewardCaseG.IsQueuedBehindOtherOccupants(goal.Id, census,
                        Math.Min(width, slotCount?.Invoke(goal) ?? width));
                }
                var occupancy = new Lazy<(ConductorBatchLoop.LiveAcceptanceCensus Census, int Width)>(Capture);
                acceptanceHold = goal => Queued(goal, occupancy.Value, _getAcceptanceSlotCount);
                freshAcceptanceHold = goal => Queued(goal, Capture(), _getAcceptanceSlotCount);
            }
            foreach (var goal in kernel.Goals.Where(goal => !goal.IsTerminal &&
                         goal.CurrentHold?.State != GoalHoldState.StrandedVerifyingRepeated &&
                         (onlyGoalId is null || goal.Id.Value == onlyGoalId)))
            foreach (var detection in _caseG.Detect(goal, now, acceptanceHold))
            {
                var intent = ServiceCaseG(kernel, goal, detection, changed, freshAcceptanceHold);
                if (intent is not null) onCaseGRegate?.Invoke(intent);
            }
        }
        foreach (var expired in _triggers.ExpireStale(now.AddMinutes(-15)))
            Record(expired.Trigger, "model-failure", "timeout", null);
        Harvest(kernel, onlyGoalId, changed);

        foreach (var goal in kernel.Goals.Where(goal => !goal.IsTerminal &&
                     (onlyGoalId is null || goal.Id.Value == onlyGoalId)))
        foreach (var trigger in _detector.Detect(goal, (kind, taskId, sha) =>
                     _triggers.NeedsInspection(goal.Id.Value, taskId, sha, kind)))
        {
            if (trigger.Kind == ConductorStewardTriggerKind.AcceptanceApparatusGateFailure)
            {
                ServiceApparatusGate(kernel, goal, trigger, changed);
                continue;
            }
            var stored = _triggers.Observe(trigger);
            if (stored.Status == "serviced" && stored.Outcome == "route-applied" &&
                trigger.OccurredAt > stored.FirstOccurrence && !stored.RepeatQuestionRaised)
            {
                Question(kernel, goal, trigger,
                    "The same recovery trigger recurred after a Steward retry. Owner decision required.",
                    trigger.EvidenceReferences, changed);
                _triggers.MarkRepeatQuestionRaised(stored.Key);
                continue;
            }
            if (stored.Status == "pending" && _triggers.HasAppliedRoute(trigger))
            {
                Question(kernel, goal, trigger,
                    "A Steward route was already applied for this task and candidate. Owner decision required.",
                    trigger.EvidenceReferences, changed);
                _triggers.MarkServiced(stored.Key, "owner-question", null);
            }
        }

        if (_round is null)
        {
            var eligibleGoalIds = kernel.Goals.Where(goal => !goal.IsTerminal &&
                    (onlyGoalId is null || goal.Id.Value == onlyGoalId))
                .Select(goal => goal.Id.Value).ToHashSet(StringComparer.Ordinal);
            var ready = _triggers.ClaimReady(now, eligibleGoalIds);
            if (ready is not null)
            {
                _running = ready.Stored;
                _claimedGoalVersion = ready.ClaimedGoalVersion;
                _round = Task.FromResult(ready.Output);
                Harvest(kernel, onlyGoalId, changed);
                return changed;
            }
            var claim = _triggers.ClaimNext(now, eligibleGoalIds);
            if (claim is not null)
            {
                _running = claim;
                var goal = kernel.Goals.FirstOrDefault(item => item.Id.Value == claim.Trigger.GoalId);
                if (goal is null || goal.IsTerminal || !eligibleGoalIds.Contains(goal.Id.Value))
                {
                    _triggers.ReleaseClaim(claim.Key);
                    _running = null;
                }
                else
                {
                    var current = _detector.Detect(goal).Any(item =>
                        item.Identity == claim.Trigger.Identity &&
                        item.OccurredAt == claim.Trigger.OccurredAt &&
                        (item.Kind != ConductorStewardTriggerKind.DeveloperMainDriftConflict ||
                         item.Evidence == claim.Trigger.Evidence));
                    if (!current)
                    {
                        _triggers.MarkServiced(claim.Key, ConductorStewardTriggerStore.SupersededOutcome, null);
                        Record(claim.Trigger, "no-action", "trigger-superseded", null);
                        _running = null;
                    }
                    else if ((_claimedGoalVersion = _version(goal.Id)) is null)
                    {
                        _triggers.MarkServiced(claim.Key, "no-action", null);
                        Record(claim.Trigger, "no-action", "goal-version-unavailable", null);
                        _running = null;
                    }
                    else
                    {
                        var worktree = _workingDirectory(goal);
                        _round = StartRound(claim.Trigger, worktree);
                    }
                }
            }
        }
        return changed;
    }

    private static string ApparatusPrefix(ConductorStewardTrigger trigger) =>
        $"steward-case-i:{trigger.GoalId}:{trigger.CandidateSha.ToLowerInvariant()}:";

    private OperatorIntentRecord[] RegatesForHead(ConductorStewardTrigger trigger)
    {
        var conductorPrefix = $"{ConductorStewardCaseG.Channel}:{trigger.GoalId}:{trigger.CandidateSha.ToLowerInvariant()}:";
        var conductor = _intents.ListForGoalByIdempotencyPrefixAsync(trigger.GoalId, conductorPrefix)
            .GetAwaiter().GetResult().Where(ConductorStewardCaseG.IsConductorRegate);
        var steward = _intents.ListForGoalByIdempotencyPrefixAsync(trigger.GoalId, ApparatusPrefix(trigger))
            .GetAwaiter().GetResult().Where(intent => intent.Verb == OperatorIntentVerbs.Adjudicate &&
                intent.AuthenticationAssurance == OperatorIntentAdjudication.StewardAssurance);
        return conductor.Concat(steward).ToArray();
    }

    private void HoldRepeatedRegate(AgentOrchestratorKernel kernel, Goal goal, TaskSpec task,
        ConductorStewardTrigger detection, HashSet<GoalId> changed, string prefix,
        OperatorIntentRecord[] applied, DateTimeOffset now)
    {
        var number = TaskDisplayNumber.Resolve(goal, task.Id);
        var goalPrefix = ConductorBatchLoop.ShortGoalId(goal.Id.Value);
        var blocker = $"branch-head={detection.CandidateSha} regates=adjudicate-{applied[0].Id},adjudicate-{applied[1].Id}. " +
            $"To release this hold, use adjudicate --goal {goalPrefix} {number} reopen-regate, " +
            $"adjudicate --goal {goalPrefix} {number} route --cause <cause>, " +
            $"adjudicate --goal {goalPrefix} {number} close, park-goal, or abandon-goal.";
        kernel.ObserveGoalHold(goal.Id, GoalHoldState.StrandedVerifyingRepeated, blocker, now,
            TimeSpan.MaxValue, stableIdentity: prefix);
        changed.Add(goal.Id);
        var channel = detection.Kind == ConductorStewardTriggerKind.AcceptanceApparatusGateFailure
            ? "conductor-steward" : ConductorStewardCaseG.Channel;
        _conduct.Append(channel, goal.Id.Value, $"kind=hold {blocker}");
    }

    private void ServiceApparatusGate(AgentOrchestratorKernel kernel, Goal goal,
        ConductorStewardTrigger trigger, HashSet<GoalId> changed)
    {
        void Escalate(string reason) => Question(kernel, goal, trigger, $"{reason} {trigger.Evidence}", [], changed);

        var prefix = ApparatusPrefix(trigger);
        var key = FormattableString.Invariant($"{prefix}{trigger.OccurredAt:O}:{goal.LatestAcceptanceFailure?.AttemptId}");
        var prior = RegatesForHead(trigger);
        if (prior.Any(i => i.Status is OperatorIntentStatus.Pending or OperatorIntentStatus.Claimed)) return;
        var existing = prior.FirstOrDefault(i => i.IdempotencyKey == key);
        if (existing is not null)
        {
            if (existing.Status == OperatorIntentStatus.Rejected)
                Escalate($"regate-rejected intent={existing.Id}");
            return;
        }
        if (!trigger.EvidenceReferences.Contains(ConductorStewardApparatusGateDetector.Regate))
        {
            Question(kernel, goal, trigger, trigger.Evidence, [], changed);
            return;
        }

        var task = goal.Tasks.Single(t => t.Id.Value == trigger.TaskId);
        var now = _utcNow();
        var version = _version(goal.Id);
        if (version is null)
        {
            Record(trigger, "skip", "goal-version-unavailable", null);
            return;
        }
        var payload = new AdjudicateOperatorIntentPayload("reopen-regate",
            trigger.Evidence, trigger.EvidenceReferences, version.Value, _workingDirectory(goal),
            Reversibility: "reversible-with-cost",
            Precedent: $"{ConductorStewardApparatusGateDetector.PrecedentPrefix}{trigger.Identity}",
            Precondition: AdjudicationPrecondition.Capture(goal, task));
        var rejection = ConductorStewardSubmitAdmission.Evaluate(goal, task, payload, now, _version,
            kernel.Goals.Contains);
        if (rejection is not null)
        {
            Record(trigger, "skip", rejection, null);
            return;
        }
        var applied = prior.Where(i => i.Status == OperatorIntentStatus.Applied).ToArray();
        if (applied.Length >= 2)
        {
            HoldRepeatedRegate(kernel, goal, task, trigger, changed, prefix, applied, now);
            return;
        }
        foreach (var reference in trigger.EvidenceReferences)
        {
            if (_evidence.TryResolve(reference, goal, payload, out _)) continue;
            Escalate($"evidence-reference-unresolved ref={reference}");
            return;
        }
        var intent = _intents.EnqueueAsync(new OperatorIntentRecord(
            Guid.NewGuid().ToString("N"), key, OperatorIntentVerbs.Adjudicate,
            trigger.GoalId, trigger.TaskId, JsonSerializer.Serialize(payload, _json), [],
            "steward", "conductor-steward", OperatorIntentAdjudication.StewardAssurance,
            now, ActorKind: OperatorActorKind.Agent)).GetAwaiter().GetResult();
        Record(trigger, "reopen-regate", "reopen-regate-submitted", intent.Id);
    }

    private OperatorIntentRecord? ServiceCaseG(AgentOrchestratorKernel kernel, Goal goal,
        ConductorStewardTrigger detection, HashSet<GoalId> changed, Func<Goal, bool?>? freshAcceptanceHold)
    {
        OperatorIntentRecord? intent;
        try
        {
            // The conductor loop lease serializes writers. Durable intent identities also
            // reserve an in-flight application across checkpoints and conductor restarts.
            var prefix = $"{ConductorStewardCaseG.Channel}:{detection.GoalId}:{detection.CandidateSha.ToLowerInvariant()}:";
            var key = FormattableString.Invariant($"{prefix}{detection.OccurredAt:O}");
            var prior = RegatesForHead(detection);
            if (prior.Any(record => record.Status is OperatorIntentStatus.Pending or OperatorIntentStatus.Claimed))
                return null;
            var applied = prior.Where(record => record.Status == OperatorIntentStatus.Applied).ToArray();
            var version = _version(goal.Id);
            var task = goal.Tasks.Single(item => item.Id.Value == detection.TaskId);
            var now = _utcNow();
            var payload = version is null ? null : new AdjudicateOperatorIntentPayload("reopen-regate",
                ConductorStewardCaseG.ComposeNote(detection, detection.WorkerResult),
                detection.EvidenceReferences, version.Value, _workingDirectory(goal), Reversibility: "reversible-with-cost",
                Precedent: $"{ConductorStewardCaseG.ConductorPrecedentPrefix}{detection.CandidateSha}",
                Precondition: AdjudicationPrecondition.Capture(goal, task));
            var admission = payload is null ? "goal-version-unavailable" :
                ConductorStewardSubmitAdmission.Evaluate(goal, task, payload, now, _version,
                    kernel.Goals.Contains);
            var skipReason = _caseG!.Recheck(goal, task, detection, now, freshAcceptanceHold) ?? admission;
            if (skipReason is not null)
            {
                RecordCaseGSkip(goal.Id, detection, skipReason);
                return null;
            }

            if (applied.Length >= 2)
            {
                HoldRepeatedRegate(kernel, goal, task, detection, changed, prefix, applied, now);
                return null;
            }
            if (prior.Any(record => record.IdempotencyKey == key)) return null;
            intent = _intents.EnqueueAsync(new OperatorIntentRecord(
                Guid.NewGuid().ToString("N"), key, OperatorIntentVerbs.Adjudicate,
                detection.GoalId, detection.TaskId, JsonSerializer.Serialize(payload, _json), [],
                ConductorStewardCaseG.Actor, ConductorStewardCaseG.Channel, OperatorIntentAdjudication.StewardAssurance,
                now, ActorKind: OperatorActorKind.Agent)).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            RecordCaseGSkip(goal.Id, detection, $"case-G-failure:{ex.GetType().Name}");
            return null;
        }

        _caseGSkips.Remove(goal.Id);
        _conduct.Append(ConductorStewardCaseG.Channel, goal.Id.Value,
            $"kind=reopen-regate case=G reason=reopen-regate-submitted candidate={detection.CandidateSha} intent={intent.Id}");
        return intent;
    }

    private void RecordCaseGSkip(GoalId goalId, ConductorStewardTrigger detection, string reason)
    {
        var skip = (detection.CandidateSha, detection.OccurredAt, reason);
        if (_caseGSkips.TryGetValue(goalId, out var previous) && previous == skip) return;
        _conduct.Append(ConductorStewardCaseG.Channel, goalId.Value,
            FormattableString.Invariant($"kind=skip case=G candidate={detection.CandidateSha} quiet-since={detection.OccurredAt:O} reason={reason}"));
        _caseGSkips[goalId] = skip;
    }

    private void ReconcileCaseGHolds(AgentOrchestratorKernel kernel, string? onlyGoalId, HashSet<GoalId> changed)
    {
        foreach (var goal in kernel.Goals)
        {
            if ((onlyGoalId is not null && goal.Id.Value != onlyGoalId) ||
                goal.CurrentHold is not { State: GoalHoldState.StrandedVerifyingRepeated } hold) continue;
            var reason = _caseG!.HoldReleaseReason(goal, hold);
            if (reason is null) continue;
            kernel.ClearGoalHold(goal.Id);
            changed.Add(goal.Id);
            _conduct.Append(ConductorStewardCaseG.Channel, goal.Id.Value, $"kind=hold-released reason={reason}");
        }
    }

    private void ReconcileSubmittedRoutes()
    {
        foreach (var route in _triggers.SubmittedRoutes())
        {
            if (route.IntentId is null) continue;
            var intent = _intents.GetAsync(route.IntentId).GetAwaiter().GetResult();
            if (intent?.Status == OperatorIntentStatus.Applied)
                _triggers.MarkRouteApplied(route.Key);
            else if (intent?.Status == OperatorIntentStatus.Rejected)
                _triggers.MarkRouteRejected(route.Key);
        }
    }

    private void Harvest(AgentOrchestratorKernel kernel, string? onlyGoalId, HashSet<GoalId> changed)
    {
        if (_round is null || !_round.IsCompleted || _running is null) return;
        var stored = _running;
        var round = _round;
        HarvestCompleted(kernel, onlyGoalId, changed, stored, round);
        _round = null;
        _running = null;
        _claimedGoalVersion = null;
    }

    private void HarvestCompleted(AgentOrchestratorKernel kernel, string? onlyGoalId,
        HashSet<GoalId> changed, ConductorStewardStoredTrigger stored, Task<string> round)
    {
        var trigger = stored.Trigger;
        var goal = kernel.Goals.FirstOrDefault(item => item.Id.Value == trigger.GoalId);
        if (goal is null || (onlyGoalId is not null && goal.Id.Value != onlyGoalId))
        {
            if (round.IsCompletedSuccessfully && _claimedGoalVersion is { } preservedVersion)
                _triggers.PreserveCompletedRound(stored.Key, round.Result, preservedVersion);
            else
                _triggers.MarkServiced(stored.Key, "model-failure", null);
            return;
        }
        if (goal.IsTerminal)
        {
            _triggers.MarkServiced(stored.Key, "no-action", null);
            Record(trigger, "no-action", "goal-unavailable", null);
            return;
        }
        if (HarvestTriggerSuperseded(goal, trigger))
        {
            _triggers.MarkServiced(stored.Key, ConductorStewardTriggerStore.SupersededOutcome, null);
            Record(trigger, "no-action", "trigger-superseded", null);
            return;
        }
        long? harvestVersion;
        try { harvestVersion = _version(goal.Id); }
        catch
        {
            SkipSubmission(stored, "goal-not-live", HarvestVersionDetail(_claimedGoalVersion, null));
            return;
        }
        var versionDetail = HarvestVersionDetail(_claimedGoalVersion, harvestVersion);
        if (round.IsFaulted || round.IsCanceled)
        {
            var reason = round.IsCanceled || round.Exception?.GetBaseException() is OperationCanceledException
                ? "timeout" : ConductorRoundModelResolver.ConductReason(round.Exception?.GetBaseException(), "model-failure");
            _triggers.MarkServiced(stored.Key, "model-failure", null);
            Record(trigger, "model-failure", reason, null, versionDetail);
            return;
        }
        var adjudication = ConductorStewardAdjudicationParser.Parse(round.Result);
        if (adjudication.Kind == "no-action")
        {
            var reason = adjudication.Text == "unparseable-output" ? "unparseable-output" : adjudication.Text;
            _triggers.MarkServiced(stored.Key, "no-action", null);
            Record(trigger, "no-action", string.IsNullOrWhiteSpace(round.Result)
                ? ConductorRoundModelResolver.WithModel(reason, _model.ModelAlias) : reason, null, versionDetail);
            return;
        }
        if (adjudication.Kind == "ask-owner")
        {
            Question(kernel, goal, trigger, adjudication.Text, adjudication.EvidenceReferences ?? [], changed,
                versionDetail);
            _triggers.MarkServiced(stored.Key, "ask-owner", null);
            return;
        }

        var worktree = _workingDirectory(goal);
        if (trigger.Kind == ConductorStewardTriggerKind.DeveloperGateReopenNoCommit)
        {
            HarvestCaseDClose(kernel, goal, stored, adjudication, worktree,
                harvestVersion ?? _claimedGoalVersion, changed, versionDetail);
            return;
        }
        if (trigger.Kind == ConductorStewardTriggerKind.DeveloperReviewerFindingNoCommit)
        {
            HarvestCaseEClose(kernel, goal, stored, adjudication, worktree,
                harvestVersion ?? _claimedGoalVersion, changed, versionDetail);
            return;
        }
        var feedback = ConductorStewardRetryTemplate.Compose(trigger, adjudication);
        if (adjudication.Kind == "route" && feedback is null)
        {
            _triggers.MarkServiced(stored.Key, "no-action", null);
            Record(trigger, "no-action", "incomplete-template", null, versionDetail);
            return;
        }
        var rejection = ConductorStewardRoutePolicy.RejectionReason(trigger, adjudication, goal, worktree, _evidence);
        if (rejection is null && _triggers.HasAppliedRoute(trigger)) rejection = "route-bound-exceeded";
        if (rejection is not null)
        {
            Question(kernel, goal, trigger,
                $"Steward proposal needs owner decision ({rejection}): {adjudication.Text}",
                adjudication.EvidenceReferences ?? [], changed, versionDetail);
            _triggers.MarkServiced(stored.Key, "owner-question", null);
            return;
        }
        var version = harvestVersion ?? _claimedGoalVersion;
        if (version is null)
        {
            SkipSubmission(stored, "goal-not-live", versionDetail);
            return;
        }
        // Model citations cannot confer the case H retry capability.
        var citations = (adjudication.EvidenceReferences ?? [])
            .Where(reference => reference != ConductorStewardMainDriftDetector.CaseReference);
        var references = trigger.EvidenceReferences.Concat(citations)
            .Append($"steward-trigger={stored.Key}").Append($"steward-case={trigger.CaseLetter}");
        if (!string.IsNullOrWhiteSpace(adjudication.Precedent))
            references = references.Append($"model-precedent={adjudication.Precedent}");
        var resolvedReferences = references.Distinct(StringComparer.Ordinal).ToArray();
        var evidencePayload = new AdjudicateOperatorIntentPayload("route", feedback!,
            resolvedReferences, version.Value, worktree);
        if (resolvedReferences.Any(reference => !_evidence.TryResolve(reference, goal, evidencePayload, out _)))
        {
            _triggers.MarkServiced(stored.Key, "no-action", null);
            Record(trigger, "no-action", "evidence-reference-unresolved", null, versionDetail);
            return;
        }
        var task = goal.Tasks.Single(item => item.Id.Value == trigger.TaskId);
        var payload = new AdjudicateOperatorIntentPayload("route", feedback!,
            resolvedReferences, version.Value, worktree,
            adjudication.Cause, adjudication.Reversibility,
            $"steward-case={trigger.CaseLetter} trigger={trigger.Identity}",
            AdjudicationPrecondition.Capture(goal, task));
        if (!AdmitSubmission(kernel, goal, task, stored, payload, versionDetail)) return;
        var intentId = Guid.NewGuid().ToString("N");
        var intent = _intents.EnqueueAsync(new OperatorIntentRecord(
            intentId, $"steward-{stored.Key}", OperatorIntentVerbs.Adjudicate,
            trigger.GoalId, trigger.TaskId, JsonSerializer.Serialize(payload, _json), [],
            "steward", "conductor-steward", OperatorIntentAdjudication.StewardAssurance,
            _utcNow(), ActorKind: OperatorActorKind.Agent)).GetAwaiter().GetResult();
        _triggers.MarkServiced(stored.Key, "route-submitted", intent.Id);
        Record(trigger, "route", "route-submitted", intent.Id, versionDetail);
    }

    private bool AdmitSubmission(AgentOrchestratorKernel kernel, Goal goal, TaskSpec task,
        ConductorStewardStoredTrigger stored, AdjudicateOperatorIntentPayload payload, string versionDetail)
    {
        var reason = ConductorStewardSubmitAdmission.Evaluate(goal, task, payload, _utcNow(), _version,
            kernel.Goals.Contains);
        if (reason is null) return true;
        SkipSubmission(stored, reason, versionDetail);
        return false;
    }

    private void SkipSubmission(ConductorStewardStoredTrigger stored, string reason, string versionDetail)
    {
        _triggers.MarkServiced(stored.Key, "no-action", null);
        Record(stored.Trigger, "skip", reason, null, versionDetail);
    }

    private void Question(
        AgentOrchestratorKernel kernel,
        Goal goal,
        ConductorStewardTrigger trigger,
        string question,
        IReadOnlyList<string> modelReferences,
        HashSet<GoalId> changed,
        string detail = "")
    {
        var text = $"steward-owner-question case={trigger.CaseLetter} trigger={trigger.Identity} " +
                   $"question={question} evidence=[{string.Join(", ", trigger.EvidenceReferences.Concat(modelReferences))}]";
        var state = goal.Status == GoalStatus.AcceptanceFailed ? GoalLifecycleState.AcceptanceFailed : GoalLifecycleState.Failed;
        var observation = kernel.ObserveGoalHold(goal.Id, "steward-owner-question", text, _utcNow(),
            TimeSpan.MaxValue, $"steward-owner-question:{ConductorStewardTriggerStore.KeyFor(trigger)}");
        if (observation.StateChanged) changed.Add(goal.Id);
        _conduct.Append("goal-escalation", goal.Id.Value, text);
        _lifecycle.AppendGoalEscalated(goal.Id, state, goal.Status, text, "steward-owner-question");
        Record(trigger, "ask-owner", question, null, detail);
    }

    private void Record(ConductorStewardTrigger trigger, string kind, string reason, string? intentId,
        string detail = "") =>
        _conduct.Append("steward", trigger.GoalId,
            $"trigger={trigger.Identity} kind={kind} case={trigger.CaseLetter} reason={reason} " +
            $"intent={intentId ?? "none"}{detail}");

    private static string? CandidateAddedClassCollection(OrchestratorWorkspace workspace, Goal goal, string className)
    {
        var sha = goal.LatestAcceptanceFailure?.BranchHeadSha;
        if (string.IsNullOrWhiteSpace(sha)) return null;
        var result = GitCli.Run(workspace.ExecutionDirectory, "diff", "--name-only", $"{workspace.IntegrationBranch}...{sha}");
        if (result.ExitCode != 0) return null;
        var stem = className.Split('.').Last();
        var source = result.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(path => Path.GetFileNameWithoutExtension(path).Equals(stem, StringComparison.Ordinal));
        if (source is null) return null;
        var worktree = GoalWorktrees.TryResolve(workspace.ExecutionDirectory, goal.Id);
        if (worktree is null) return null;
        var path = Path.GetFullPath(Path.Combine(worktree, source));
        if (!path.StartsWith(Path.GetFullPath(worktree) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(path)) return null;
        var match = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(path),
            @"\[\s*(?:Xunit\.)?Collection\(\s*TestCollections\.(?<collection>[A-Za-z0-9_]+)");
        return match.Success ? match.Groups["collection"].Value : null;
    }
}
