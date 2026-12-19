using System.Diagnostics;
using System.Globalization;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// One tick owns this telemetry. Ambient scope reaches synchronous CLI/store seams,
// but is restored on every exit and cannot keep recording after the tick ends.
internal sealed partial class ConductorTickStepLedger
{
    private const string KernelReloadStepName = "kernel-reload";
    private const string BoardFillStepName = "board-fill";
    private const string JudgePanelStepName = "judge-panel";

    internal static readonly IReadOnlyList<string> WalkNames = Array.AsReadOnly(new[]
    {
        "walk-advance", "walk-retry-advance", "walk-outcome-capacity", "walk-disposition",
        "walk-policy-decision", "walk-reap", "walk-set-aside", "walk-projection-invalidate",
        "walk-pretester-declared-resolve", "walk-pretester-changed-file-guards", "walk-pretester-cli-surface",
        "walk-pretester-coupled-class", "walk-pretester-reverse-dependency",
        "walk-pretester-reverse-dependency-read-selection",
        "walk-pretester-reverse-dependency-resolve-class-names",
        "walk-pretester-reverse-dependency-evaluate-cost-rule", "walk-pretester-always-run",
        "walk-pretester-test-source",
        "walk-held-goal",
        "walk-running-refresh",
        "walk-running-glance",
        "walk-hold-entry-gates",
        "walk-hold-lifecycle-reconcile",
        "walk-hold-lifecycle-facts",
        "walk-hold-entry-holds",
        "walk-hold-lifecycle-entry",
        "walk-hold-deferred-no-change",
        "walk-hold-recovery-routing",
        "walk-dispatch-admission-holds",
        "walk-dispatch-workspace-integration",
        "walk-dispatch-candidate-holds",
        "walk-running-hold-reason",
        "walk-changed-files",
        "walk-candidate-context",
        "walk-finding-sibling-classes",
        "walk-recovery-facts",
        "walk-recovery-observe-finding",
        "walk-recovery-failure-source",
        "walk-recovery-evidence-attempt",
        "walk-candidate-revision", "walk-goal-overhead", "walk-intent-checkpoint"
    });
    internal const string WalkRemainderName = "walk-remainder";
    internal static readonly IReadOnlyList<string> OperatorIntentNames = Array.AsReadOnly(new[]
    {
        "operator-intent-list"
    });
    internal static readonly IReadOnlyList<string> PrewalkNames = Array.AsReadOnly(new[]
    {
        "retire-until-goal-lessons", "workspace-intents", "steward", "author", "store-evidence",
        JudgePanelStepName, BoardFillStepName, "eligibility"
    });
    private const string OwnedRootReap = "owned-root-reap";
    internal const string RegisteredRunRoots = "registered-run-roots";
    internal static readonly IReadOnlyList<string> OwnedRootSubStepNames = Array.AsReadOnly(new[]
    {
        "owned-root-build-roots", "owned-root-temp-janitor", "owned-root-orphan-fixtures", RegisteredRunRoots
    });
    internal static readonly IReadOnlyList<string> SweepNames = Array.AsReadOnly(new[]
    {
        "kernel-reload", "refresh-dispatches", "parked-reloads", "terminal-sweep-run", OwnedRootReap,
        OwnedRootSubStepNames[0], OwnedRootSubStepNames[1], OwnedRootSubStepNames[2], OwnedRootSubStepNames[3],
        "reconcile-remediation", "host-health", "maintenance", "state-log-check", "failure-clusters",
        "remote-git-mirror", "goal-refinement", CapabilityHealthMonitor.StepName, "program-health"
    });
    private static readonly IReadOnlyList<string> SweepPartitionNames =
        Array.AsReadOnly(SweepNames.Except(OwnedRootSubStepNames, StringComparer.Ordinal).ToArray());
    internal const string ActionableGoalIdQuery = "actionable-goal-id-query";
    internal const string GoalMetadataList = "goal-metadata-list";
    internal const string TerminalDependencyMetadataRead = "terminal-dependency-metadata-read";
    internal const string KernelMerge = "kernel-merge";
    internal const string TickBaselineCapture = "tick-baseline-capture";
    internal const string KernelReloadRemainderName = "remainder";
    internal static readonly IReadOnlyList<string> KernelReloadNames = Array.AsReadOnly(new[]
    {
        ActionableGoalIdQuery, GoalMetadataList, TerminalDependencyMetadataRead,
        SqliteOrchestratorStateRepository.GoalVersionQuery, SqliteOrchestratorStateRepository.ChangedSnapshotRead,
        SqliteOrchestratorStateRepository.HumanInputRequestLoad, SqliteOrchestratorStateRepository.KernelBuild,
        SqliteOrchestratorStateRepository.EngineeringPracticeLoad, KernelMerge, TickBaselineCapture
    });
    internal const string BoardFillRoundRead = "board-fill-round-read";
    internal const string BoardFillBacklogAcquisition = "board-fill-backlog-acquisition";
    internal const string BoardFillEpicMembership = "board-fill-epic-membership";
    internal const string BoardFillReadiness = "board-fill-readiness";
    internal const string BoardFillSelectionFiling = "board-fill-selection-filing";
    internal static readonly IReadOnlyList<string> BoardFillNames = Array.AsReadOnly(new[]
    {
        BoardFillRoundRead, BoardFillBacklogAcquisition, BoardFillEpicMembership,
        BoardFillReadiness, BoardFillSelectionFiling
    });
    internal static readonly IReadOnlyList<string> AdmissionNames = Array.AsReadOnly(new[]
    {
        "attempt-census", "attempt-reconcile", "grouped-admission-prep", "candidate-supersession", "merge-train", "pair-cohort", "solo-admission",
        "activation-probe-record", "priority-order", "hold-cohort-members", "hold-lone-ready",
        "priority-guard", "deferral-summary", "admission-pre-batch", "begin-tick"
    });
    internal static readonly IReadOnlyList<string> PrepNames = Array.AsReadOnly(new[]
    {
        "prep-train-reconcile", "prep-projection", "prep-census", "prep-plan-receipt",
        "prep-cohort-members", "prep-obligation-filter", "prep-merge-conflict",
        "prep-train-receipts", "prep-oldest-waiter", "prep-retry-priority",
        "prep-probe-backoff"
    });
    private static readonly string[] ProjectionSubstepNames =
    [
        "projection-inputs", "projection-inputs-frozen", "projection-inputs-refs", "projection-inputs-approvals",
        "projection-inputs-key", "projection-facts-lookup", "projection-policy", "projection-key", "projection-key-refs",
        "projection-key-snapshot", "projection-cache", "projection-owner-approval", "approval-facts-lookup"
    ];
    private static readonly AsyncLocal<ConductorTickStepLedger?> Current = new();
    internal static object? CurrentTickIdentity
    {
        get
        {
            var ledger = Current.Value;
            if (ledger is null) return null;
            lock (ledger._gate)
                return ledger._active ? ledger : null;
        }
    }

    private readonly Func<TimeSpan> _cpu;
    private readonly Action<string>? _probe;
    private readonly Func<string, bool>? _hasRunningDispatch;
    private IDisposable? _worktreeScanActivation;
    private WorktreeScanCache? _worktreeScanCache;
    private readonly int _ownerThread = Environment.CurrentManagedThreadId;
    private readonly object _gate = new();
    private readonly Dictionary<(string Phase, string Name), StepTiming> _steps = new();
    private readonly Dictionary<string, (long WallTicks, long Calls)> _kernelReloadSteps = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long WallTicks, long Calls)> _boardFillSteps = new(StringComparer.Ordinal);
    private BoardFillFrame? _boardFillFrame;
    private readonly Stack<Frame> _frames = new();
    private string? _phase = "";
    private long _kernelReloadWallTicks, _kernelReloadCalls;
    private bool _active;
    private long _goalsHydrated, _metadataRows, _terminalJournalStats, _backlogRows, _readinessEvaluations;
    private long _goalsReloaded, _goalsReused;
    private long _projectionCount, _slowestProjectionTicks, _projectionCacheHits, _projectionCacheMisses;
    private long _mergeConflictCacheHits, _mergeConflictCacheMisses, _approvalHoldCacheHits, _approvalHoldCacheMisses;
    private string? _slowestProjectionGoalId;
    private readonly HashSet<GoalId> _factsReady = [], _factsPending = [];
    private long _oldestFactsPendingMs;

    internal static void CountAdmissionFacts(GoalId id, bool ready, TimeSpan age) => AddCounter(ledger =>
    {
        if (ready) ledger._factsReady.Add(id);
        else
        {
            ledger._factsPending.Add(id);
            ledger._oldestFactsPendingMs = Math.Max(ledger._oldestFactsPendingMs, (long)Math.Max(0, age.TotalMilliseconds));
        }
    });

    internal ConductorTickStepLedger(Func<TimeSpan> cpu, Action<string>? probe = null,
        Func<string, bool>? hasRunningDispatch = null)
    {
        _cpu = cpu;
        _probe = probe;
        _hasRunningDispatch = hasRunningDispatch;
    }

    internal IDisposable Activate()
    {
        var previous = Current.Value;
        _worktreeScanCache = new(_hasRunningDispatch);
        _worktreeScanActivation = _worktreeScanCache.Activate();
        lock (_gate) _active = true;
        Current.Value = this;
        return new Lifetime(this, previous);
    }

    internal static void PublishTick(BatchTickSummary summary, GoalSnapshotByteAccounting snapshotBytes,
        Action<BatchTickSummary>? onTick, bool pendingReadWork)
    {
        var lines = summary.ProgressLines as List<string> ?? (summary.ProgressLines ?? []).ToList();
        Current.Value?.EmitWorktreeScans(summary.Tick, lines);
        ConductorTickPusher.Publish(summary with { ProgressLines = lines }, snapshotBytes, onTick, pendingReadWork);
    }

    internal void EmitWorktreeScans(int tick, List<string>? lines = null)
    {
        if (FinishWorktreeScans() is { } finished)
            ConductorBatchLoop.EmitProgress(ConductorBatchLoop.FormatPhaseTiming(tick, "worktree-scan",
                finished.ScanWallTime, $"worktree_scan={finished.Record}"), lines);
    }

    private (string Record, TimeSpan ScanWallTime)? FinishWorktreeScans()
    {
        var activation = Interlocked.Exchange(ref _worktreeScanActivation, null);
        if (activation is null) return null;
        activation.Dispose();
        var cache = _worktreeScanCache!;
        var finished = (cache.Format(), cache.ScanWallTime);
        _worktreeScanCache = null;
        return finished;
    }

    internal void EnterPhase(string? phase)
    {
        lock (_gate) _phase = phase;
    }

    internal void LeavePhase() => EnterPhase(null);

    internal static T Measure<T>(string name, Func<T> action)
    {
        var ledger = Current.Value;
        using var scope = OpenScope(name);
        var result = action();
        if (scope is not null) ledger?._probe?.Invoke(name);
        return result;
    }

    // Shared driver delegates also run during admission and reconciliation. Only
    // split their CPU out when the owner is already executing a walk frame.
    internal static T MeasureWithinWalk<T>(string name, Func<T> action)
    {
        var ledger = Current.Value;
        return ledger is not null && ledger.HasOwnedWalkFrame() ? Measure(name, action) : action();
    }

    internal static void MeasureWithinWalk(string name, Action action) =>
        MeasureWithinWalk(name, () => { action(); return true; });

    internal static WalkStepSequence? BeginWalkSteps(string name)
    {
        var ledger = Current.Value;
        return ledger is not null && ledger.HasOwnedWalkFrame() ? new(ledger, name) : null;
    }

    private bool HasOwnedWalkFrame()
    {
        lock (_gate)
            return _active && Environment.CurrentManagedThreadId == _ownerThread &&
                _frames.Any(frame => WalkNames.Contains(frame.Name));
    }

    // Transitions close the previous scope before opening its sibling. The caller can
    // retain leases across transitions and close the final scope before dispatch begins.
    internal sealed class WalkStepSequence(ConductorTickStepLedger ledger, string name) : IDisposable
    {
        private string _name = name;
        private IDisposable? _scope = OpenScope(name);

        internal void MoveTo(string next)
        {
            Dispose();
            _name = next;
            _scope = OpenScope(next);
        }

        public void Dispose()
        {
            var scope = _scope;
            _scope = null;
            if (scope is null) return;
            using (scope) ledger._probe?.Invoke(_name);
        }
    }

    internal static T MeasureKernelReload<T>(string name, Func<T> action)
    {
        var ledger = CurrentKernelReload();
        if (ledger is null) return action();

        // Keep these wall-only measurements out of the CPU frame stack.
        var startedAt = Stopwatch.GetTimestamp();
        try { return action(); }
        finally { ledger.RecordKernelReloadStep(name, Stopwatch.GetElapsedTime(startedAt)); }
    }

    internal static void MeasureKernelReload(string name, Action action) =>
        MeasureKernelReload(name, () => { action(); return true; });

    internal static IDisposable? OpenBoardFillStep(string name)
    {
        var ledger = Current.Value;
        if (ledger is null || Environment.CurrentManagedThreadId != ledger._ownerThread) return null;
        lock (ledger._gate)
        {
            if (!ledger._active || !ledger._frames.Any(frame => frame.Name == BoardFillStepName)) return null;

            // Wall-only attribution leaves the parent board-fill CPU frame intact.
            return ledger._boardFillFrame = new BoardFillFrame(ledger, name, ledger._boardFillFrame);
        }
    }

    internal static T MeasureBoardFill<T>(string name, Func<T> action)
    {
        using var step = OpenBoardFillStep(name);
        return action();
    }

    internal static void MeasureBoardFill(string name, Action action)
    {
        using var step = OpenBoardFillStep(name);
        action();
    }

    internal static Action<string, TimeSpan>? KernelReloadTimingSink()
    {
        var ledger = CurrentKernelReload();
        return ledger is null ? null : ledger.RecordKernelReloadStep;
    }

    private static ConductorTickStepLedger? CurrentKernelReload()
    {
        var ledger = Current.Value;
        if (ledger is null || Environment.CurrentManagedThreadId != ledger._ownerThread) return null;
        lock (ledger._gate)
            return ledger._active && ledger._frames.Any(frame => frame.Name == KernelReloadStepName) ? ledger : null;
    }

    private void RecordKernelReloadStep(string name, TimeSpan elapsed)
    {
        // SQLite busy retries can resume on another thread before the owner returns.
        lock (_gate)
        {
            if (!_active) return;
            var old = _kernelReloadSteps.GetValueOrDefault(name);
            _kernelReloadSteps[name] = (old.WallTicks + elapsed.Ticks, old.Calls + 1);
        }
    }

    internal static IDisposable? OpenScope(string name)
    {
        var ledger = Current.Value;
        if (ledger is null) return null;
        Frame? frame = null;
        (string Phase, string Name) key;
        lock (ledger._gate)
        {
            if (!ledger._active || ledger._phase is not { } phase) return null;
            key = (phase, name);
            var old = ledger._steps.GetValueOrDefault(key);
            ledger._steps[key] = old with { Calls = old.Calls + 1 };
            if (name == KernelReloadStepName) ledger._kernelReloadCalls++;
            // Other threads still count calls; their process CPU overlaps the owner's
            // scopes and must not be added to this partition of the phase.
            if (Environment.CurrentManagedThreadId == ledger._ownerThread)
            {
                frame = new Frame(key.Phase, name, ledger._cpu());
                ledger._frames.Push(frame);
            }
        }
        return new ConductorTickStepScope(() =>
        {
            if (frame is not null)
            {
                lock (ledger._gate)
                {
                    var elapsed = Math.Max(0, (ledger._cpu() - frame.Start).Ticks);
                    var wallElapsed = frame.Wall.Elapsed.Ticks;
                    ledger._frames.Pop();
                    var nested = ledger._frames.TryPeek(out var parent) && parent.Phase == frame.Phase;
                    if (nested)
                    {
                        parent!.ChildTicks += elapsed;
                        parent.ChildWallTicks += wallElapsed;
                    }
                    var old = ledger._steps[key];
                    ledger._steps[key] = old with
                    {
                        Ticks = old.Ticks + elapsed - frame.ChildTicks,
                        WallTicks = old.WallTicks + Math.Max(0, wallElapsed - frame.ChildWallTicks),
                        InclusiveTicks = old.InclusiveTicks + elapsed,
                        InclusiveWallTicks = old.InclusiveWallTicks + wallElapsed,
                        RootWallTicks = old.RootWallTicks + (nested ? 0 : wallElapsed),
                        HasRoot = old.HasRoot || !nested
                    };
                    if (frame.KernelReloadWall is { } reloadWall)
                        ledger._kernelReloadWallTicks += reloadWall.Elapsed.Ticks;
                }
            }
        });
    }

    internal static void Measure(string name, Action action) => Measure(name, () => { action(); return true; });

    // ProjectAll projects each yielded goal synchronously before asking for the next.
    // Observing that interval keeps projection execution and its ordering untouched.
    internal static IEnumerable<Goal> ObserveProjections(IEnumerable<Goal> goals)
    {
        var ledger = Current.Value;
        return ledger is null ? goals : ledger.ObserveProjectionIntervals(goals);
    }

    private IEnumerable<Goal> ObserveProjectionIntervals(IEnumerable<Goal> goals)
    {
        foreach (var goal in goals)
        {
            var timer = ConductorBatchLoop.StartDiagnosticTimer();
            try { yield return goal; }
            finally
            {
                var ticks = timer.Elapsed.Ticks;
                lock (_gate)
                {
                    if (_active)
                    {
                        _projectionCount++;
                        if (Environment.CurrentManagedThreadId == _ownerThread &&
                            (_slowestProjectionGoalId is null || ticks > _slowestProjectionTicks ||
                             (ticks == _slowestProjectionTicks && string.CompareOrdinal(goal.Id.Value, _slowestProjectionGoalId) < 0)))
                        {
                            _slowestProjectionGoalId = goal.Id.Value;
                            _slowestProjectionTicks = ticks;
                        }
                    }
                }
            }
        }
    }

    internal static IReadOnlyList<T> CountMetadataRows<T>(IReadOnlyList<T> rows)
    {
        AddCounter(ledger => Interlocked.Add(ref ledger._metadataRows, rows.Count));
        return rows;
    }

    internal static AgentOrchestratorKernel CountGoalReload(
        (AgentOrchestratorKernel Kernel, int Reloaded, int Reused) loaded)
    {
        AddCounter(ledger =>
        {
            Interlocked.Add(ref ledger._goalsHydrated, loaded.Kernel.Goals.Count);
            Interlocked.Add(ref ledger._goalsReloaded, loaded.Reloaded);
            Interlocked.Add(ref ledger._goalsReused, loaded.Reused);
        });
        return loaded.Kernel;
    }

    internal static T CountTerminalJournalCheck<T>(Func<T> read)
    {
        AddCounter(ledger => Interlocked.Increment(ref ledger._terminalJournalStats));
        return read();
    }

    internal static IReadOnlyList<T> CountBacklogRows<T>(IReadOnlyList<T> rows)
    {
        AddCounter(ledger => Interlocked.Add(ref ledger._backlogRows, rows.Count));
        return rows;
    }

    internal static Func<BacklogItem, BacklogReadiness> CountReadinessEvaluations(Func<BacklogItem, BacklogReadiness> evaluate)
    {
        // Capture this tick, rather than resolving a later tick at evaluation time.
        var ledger = Current.Value;
        if (ledger is null) return evaluate;
        return item =>
        {
            lock (ledger._gate)
                if (ledger._active) Interlocked.Increment(ref ledger._readinessEvaluations);
            return evaluate(item);
        };
    }

    internal static void CountProjectionCache(bool hit) => AddCounter(ledger =>
    {
        if (hit) ledger._projectionCacheHits++;
        else ledger._projectionCacheMisses++;
    });

    internal static void CountMergeConflictCache(bool hit) => AddCounter(ledger =>
    {
        if (hit) ledger._mergeConflictCacheHits++;
        else ledger._mergeConflictCacheMisses++;
    });

    internal static void CountApprovalHoldCache(bool hit) => AddCounter(ledger =>
    {
        if (hit) ledger._approvalHoldCacheHits++;
        else ledger._approvalHoldCacheMisses++;
    });

    private static void AddCounter(Action<ConductorTickStepLedger> increment)
    {
        var ledger = Current.Value;
        if (ledger is null) return;
        lock (ledger._gate)
            if (ledger._active) increment(ledger);
    }

    internal string FormatSteps(IReadOnlyList<string> names) => FormatPhaseSteps("", names);

    internal string FormatPhaseSteps(string phase, IReadOnlyList<string> names, string ownedRootStepsField = "owned_root_reap_steps")
    {
        lock (_gate)
        {
            var known = ReferenceEquals(names, PrewalkNames) ? names.Concat(ConductorJudgePanelStepNames.All) : names;
            var unknown = UnknownStepNames(phase, known);
            var sweep = ReferenceEquals(names, SweepNames);
            if (sweep && (Step(phase, RegisteredRunRoots).Calls > 0 || OwnedRootSubStepNames.Any(name =>
                Step(phase, name).Ticks >= TimeSpan.TicksPerMillisecond)))
            {
                var partition = string.Join(',', SweepPartitionNames.Concat(unknown).Select(FormatStep));
                var own = Step(phase, OwnedRootReap);
                var ownStep = FormatStepValue("own", own.Ticks, own.Calls);
                var children = string.Join(',', OwnedRootSubStepNames.Select(FormatStep));
                return $"{partition} {ownedRootStepsField}={ownStep},{children}";
            }

            // Keep the compact sweep layout when no registered-run-root measurement was made.
            var compactNames = sweep ? names.Where(name => name != RegisteredRunRoots) : names;
            return string.Join(',', compactNames.Concat(unknown).Select(FormatStep));
        }

        string FormatStep(string name)
        {
            var value = Step(phase, name);
            var ticks = name == JudgePanelStepName ? value.InclusiveTicks : value.Ticks;
            if (name == OwnedRootReap)
                ticks += OwnedRootSubStepNames.Sum(child => Step(phase, child).Ticks);
            return FormatStepValue(name, ticks, value.Calls);
        }
    }

    internal string FormatJudgePanelSteps(string phase)
    {
        lock (_gate)
        {
            var own = Step(phase, JudgePanelStepName);
            var children = ConductorJudgePanelStepNames.All.Select(name =>
            {
                var value = Step(phase, name);
                return FormatStepValue(name, value.Ticks, value.Calls);
            });
            return $"{FormatStepValue("own", own.Ticks, own.Calls)},{string.Join(',', children)}";
        }
    }

    private static string FormatStepValue(string name, long ticks, long calls) =>
        FormattableString.Invariant($"{name}:{ticks / TimeSpan.TicksPerMillisecond}:{calls}");

    private StepTiming Step(string phase, string name) => _steps.GetValueOrDefault((phase, name));

    private IEnumerable<string> UnknownStepNames(string phase, IEnumerable<string> known) => phase.Length == 0
        ? []
        : AdditionalNames(_steps.Keys.Where(key => key.Phase == phase).Select(key => key.Name), known);

    private static IEnumerable<string> AdditionalNames(IEnumerable<string> measured, IEnumerable<string> known) =>
        measured.Except(known, StringComparer.Ordinal).Order(StringComparer.Ordinal);

    internal (string Steps, long RemainderMs) FormatPhaseRootWall(string phase, TimeSpan elapsed)
    {
        lock (_gate)
        {
            long remainderMs = elapsed.Ticks / TimeSpan.TicksPerMillisecond;
            var roots = _steps.Where(entry => entry.Key.Phase == phase && entry.Value.HasRoot)
                .OrderBy(entry => entry.Key.Name, StringComparer.Ordinal)
                .ToArray();
            var entries = new List<string>(roots.Length + 1);
            foreach (var entry in roots)
            {
                var wallMs = entry.Value.RootWallTicks / TimeSpan.TicksPerMillisecond;
                remainderMs -= wallMs;
                entries.Add(FormattableString.Invariant($"{entry.Key.Name}:{wallMs}"));
            }
            entries.Add(FormattableString.Invariant($"{phase}-remainder:{remainderMs}"));
            return (string.Join(',', entries), remainderMs);
        }
    }

    internal long KernelReloadTotalMs
    {
        get
        {
            lock (_gate)
                return _kernelReloadWallTicks / TimeSpan.TicksPerMillisecond;
        }
    }

    internal string FormatKernelReload()
    {
        lock (_gate)
        {
            long attributedMs = 0;
            var names = KernelReloadNames.Concat(AdditionalNames(_kernelReloadSteps.Keys, KernelReloadNames));
            var steps = string.Join(',', names.Select(name =>
            {
                var step = _kernelReloadSteps.GetValueOrDefault(name);
                var wallMs = step.WallTicks / TimeSpan.TicksPerMillisecond;
                attributedMs += wallMs;
                return FormattableString.Invariant($"{name}:{wallMs}:{step.Calls}");
            }));
            var remainderMs = _kernelReloadWallTicks / TimeSpan.TicksPerMillisecond - attributedMs;
            return FormattableString.Invariant($"{steps},{KernelReloadRemainderName}:{remainderMs}:{_kernelReloadCalls}");
        }
    }

    internal string FormatBoardFill()
    {
        lock (_gate)
            return string.Join(',', BoardFillNames.Concat(AdditionalNames(_boardFillSteps.Keys, BoardFillNames)).Select(name =>
            {
                var step = _boardFillSteps.GetValueOrDefault(name);
                return FormattableString.Invariant($"{name}:{step.WallTicks / TimeSpan.TicksPerMillisecond}:{step.Calls}");
            }));
    }

    internal string FormatWalk(TimeSpan elapsed, TimeSpan windowCpu, string phase = "")
    {
        lock (_gate)
        {
            long attributedCpuMs = 0, attributedWallMs = 0;
            var steps = string.Join(',', WalkNames.Concat(UnknownStepNames(phase, WalkNames)).Select(name =>
            {
                var value = Step(phase, name);
                var cpuMs = value.Ticks / TimeSpan.TicksPerMillisecond;
                var wallMs = value.WallTicks / TimeSpan.TicksPerMillisecond;
                attributedCpuMs += cpuMs;
                attributedWallMs += wallMs;
                return FormattableString.Invariant($"{name}:{cpuMs}:{wallMs}:{value.Calls}");
            }));
            // Use the emitted millisecond values so rounding still reconciles the
            // complete walk window, including overhead and non-walk child steps.
            var remainderWallMs = Math.Max(0, elapsed.Ticks / TimeSpan.TicksPerMillisecond - attributedWallMs);
            var remainderCpuMs = Math.Max(0, windowCpu.Ticks / TimeSpan.TicksPerMillisecond - attributedCpuMs);
            return FormattableString.Invariant($"walk_steps={steps},{WalkRemainderName}:{remainderCpuMs}:{remainderWallMs}:1 walk_cpu_owner_ms={attributedCpuMs + remainderCpuMs}");
        }
    }

    internal string FormatAdmission(TimeSpan elapsed, string phase = "")
    {
        lock (_gate)
        {
            long attributedMs = 0;
            var unknown = UnknownStepNames(phase, AdmissionNames.Concat(PrepNames).Concat(ProjectionSubstepNames));
            var steps = string.Join(',', AdmissionNames.Concat(unknown).Select(name =>
            {
                var value = Step(phase, name);
                // Prep children are reported separately, so the parent remains inclusive
                // here without adding those child durations to the phase a second time.
                var wallMs = (name == "grouped-admission-prep" ? value.InclusiveWallTicks : value.WallTicks) / TimeSpan.TicksPerMillisecond;
                var cpuTicks = name == "grouped-admission-prep" ? value.InclusiveTicks : value.Ticks;
                if (AdmissionNames.Contains(name)) attributedMs += wallMs;
                return FormattableString.Invariant($"{name}:{wallMs}:{cpuTicks / TimeSpan.TicksPerMillisecond}:{value.Calls}");
            }));
            var remainder = Math.Max(0, elapsed.Ticks / TimeSpan.TicksPerMillisecond - attributedMs);
            long prepWallTicks = 0;
            var prepSteps = string.Join(',', PrepNames.Select(name =>
            {
                var value = Step(phase, name);
                prepWallTicks += value.InclusiveWallTicks;
                return FormattableString.Invariant($"{name}:{value.InclusiveWallTicks / TimeSpan.TicksPerMillisecond}:{value.InclusiveTicks / TimeSpan.TicksPerMillisecond}:{value.Calls}");
            }));
            var prepRemainder = Math.Max(0, Step(phase, "grouped-admission-prep").InclusiveWallTicks - prepWallTicks) / TimeSpan.TicksPerMillisecond;
            var slowest = _slowestProjectionGoalId is null ? "none:0" :
                FormattableString.Invariant($"{_slowestProjectionGoalId[..8]}:{_slowestProjectionTicks / TimeSpan.TicksPerMillisecond}");
            var substeps = string.Join(',', ProjectionSubstepNames.Select(name =>
            {
                var value = Step(phase, name);
                return FormattableString.Invariant($"{name}:{value.InclusiveWallTicks / TimeSpan.TicksPerMillisecond}:{value.InclusiveTicks / TimeSpan.TicksPerMillisecond}:{value.Calls}");
            }));
            return FormattableString.Invariant($"admission_steps={steps} unattributed_ms={remainder} prep_steps={prepSteps} prep_projection_count={_projectionCount} prep_projection_slowest={slowest} prep_unattributed_ms={prepRemainder} prep_projection_cache=hits:{_projectionCacheHits},misses:{_projectionCacheMisses} prep_merge_conflict_cache=hits:{_mergeConflictCacheHits},misses:{_mergeConflictCacheMisses} prep_approval_hold_cache=hits:{_approvalHoldCacheHits},misses:{_approvalHoldCacheMisses} prep_substeps={substeps} admission_facts=ready:{_factsReady.Count},pending:{_factsPending.Count},oldest_pending_ms:{_oldestFactsPendingMs}");
        }
    }

    internal string FormatCounters() => string.Join(',', new[]
    {
        ("goals_hydrated", Interlocked.Read(ref _goalsHydrated)),
        ("metadata_rows", Interlocked.Read(ref _metadataRows)),
        ("terminal_journal_stats", Interlocked.Read(ref _terminalJournalStats)),
        ("backlog_rows_read", Interlocked.Read(ref _backlogRows)),
        ("readiness_evaluations", Interlocked.Read(ref _readinessEvaluations)),
        ("goals_reloaded", Interlocked.Read(ref _goalsReloaded)),
        ("goals_reused", Interlocked.Read(ref _goalsReused))
    }.Select(pair => pair.Item1 + "=" + pair.Item2.ToString(CultureInfo.InvariantCulture)));

    internal static string FormatSnapshotByteCounters(long? deserialized, long? serialized)
    {
        static string Format(long? bytes) => bytes?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
        return $"goal_snapshot_deserialized_utf8_bytes={Format(deserialized)} " +
            $"goal_snapshot_serialized_utf8_bytes={Format(serialized)}";
    }

    private sealed class BoardFillFrame(ConductorTickStepLedger ledger, string name, BoardFillFrame? parent) : IDisposable
    {
        private readonly ConductorBatchLoop.DiagnosticTimer _wall = ConductorBatchLoop.StartDiagnosticTimer();
        private long _childTicks;

        public void Dispose()
        {
            var elapsed = _wall.Elapsed.Ticks;
            lock (ledger._gate)
            {
                if (ledger._boardFillFrame != this)
                    throw new InvalidOperationException("Board-fill steps must close in reverse order.");
                ledger._boardFillFrame = parent;
                if (parent is not null) parent._childTicks += elapsed;
                var step = ledger._boardFillSteps.GetValueOrDefault(name);
                ledger._boardFillSteps[name] = (step.WallTicks + Math.Max(0, elapsed - _childTicks), step.Calls + 1);
            }
        }
    }

    private readonly record struct StepTiming(long Ticks, long WallTicks, long Calls, long InclusiveTicks,
        long InclusiveWallTicks, long RootWallTicks, bool HasRoot);

    private sealed class Frame(string phase, string name, TimeSpan start)
    {
        internal string Phase { get; } = phase;
        internal string Name { get; } = name;
        internal TimeSpan Start { get; } = start;
        internal ConductorBatchLoop.DiagnosticTimer Wall { get; } = ConductorBatchLoop.StartDiagnosticTimer();
        // The reload detail shares SQLite's Stopwatch clock. Phase accounting uses the phase clock.
        internal Stopwatch? KernelReloadWall { get; } = name == KernelReloadStepName ? Stopwatch.StartNew() : null;
        internal long ChildTicks { get; set; }
        internal long ChildWallTicks { get; set; }
    }

    private sealed class Lifetime(ConductorTickStepLedger ledger, ConductorTickStepLedger? previous) : IDisposable
    {
        public void Dispose()
        {
            ledger.FinishWorktreeScans();
            lock (ledger._gate) ledger._active = false;
            Current.Value = previous;
        }
    }
}

internal sealed class ConductorTickGitScope(IDisposable scope, GitLaunchWindowCensus.Window? window,
    ConductorTickStepLedger ledger, int tick) : IDisposable
{
    internal static bool HasRunningDispatch(AgentOrchestratorKernel kernel, string root)
    {
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        return kernel.Goals.Where(GoalLiveDispatchPredicate.HasLiveDispatch).Any(goal => goal.Tasks.Any(task =>
            task.LastProcess is { WorkingDirectory: { Length: > 0 } directory } &&
            WorktreeScanCache.ResolvePhysicalRoot(directory) is { } current &&
            (current.Equals(root, StringComparison.Ordinal) || current.StartsWith(prefix, StringComparison.Ordinal))));
    }

    public void Dispose()
    {
        try { ledger.EmitWorktreeScans(tick); }
        finally
        {
            try { window?.Dispose(); }
            finally { scope.Dispose(); }
        }
    }
}
