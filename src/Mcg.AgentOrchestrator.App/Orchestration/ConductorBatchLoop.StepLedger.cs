using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorBatchLoop
{
    private const string WakeSweepPhase = "wake-sweep";
    private ConductorTickStepLedger? _stepLedger;
    private Action<string>? _stepProbe;
    private GitLaunchWindowCensus? _gitCensus;
    private GitLaunchWindowCensus.Window? _tickGitWindow;
    private DiagnosticTimer? _tickGitTimer;

    internal ConductorBatchLoop WithGitCensus(GitLaunchWindowCensus census)
    {
        _gitCensus = census;
        return this;
    }

    // Like janitorialPhaseProbe, this advances a deterministic injected CPU fixture
    // at the existing call sites without replacing any of their behavior.
    internal ConductorBatchLoop WithStepProbe(Action<string> probe)
    {
        _stepProbe = probe;
        return this;
    }

    private IDisposable BeginTickCpuAndStepLedger(AgentOrchestratorKernel kernel, int tick)
    {
        BeginTickCpuAccounting();
        _stepLedger = new(ReadProcessCpu, _stepProbe, root => ConductorTickGitScope.HasRunningDispatch(kernel, root));
        _stepLedger.LeavePhase();
        var scope = ActivatePassLedger(_stepLedger);
        _tickGitWindow = _gitCensus?.OpenWindow("tick");
        _tickGitTimer = _gitCensus is null ? null : StartDiagnosticTimer();
        return new ConductorTickGitScope(scope, _tickGitWindow, _stepLedger, tick);
    }
    internal IDisposable ActivatePassLedger(ConductorTickStepLedger ledger) => ActivateDiagnosticTime(ledger.Activate());

    private string FormatWalkSteps(TimeSpan elapsed, TimeSpan cpu) =>
        $"{_stepLedger!.FormatWalk(elapsed, cpu, "walk")}{_stepLedger.FormatWalkSubsteps()} walk_root_wall={_stepLedger.FormatPhaseRootWall("walk", elapsed).Steps}";

    private string FormatWakeSweepTiming(TimeSpan? elapsed)
    {
        if (elapsed is not { } wakeElapsed) return string.Empty;
        var ledger = _stepLedger!;
        var steps = ledger.FormatPhaseSteps(WakeSweepPhase, ConductorTickStepLedger.SweepNames,
            ownedRootStepsField: "wake_sweep_owned_root_reap_steps");
        var rootWall = ledger.FormatPhaseRootWall(WakeSweepPhase, wakeElapsed);
        return FormattableString.Invariant(
            $" wake_sweep_elapsed_ms={wakeElapsed.Ticks / TimeSpan.TicksPerMillisecond} wake_sweep_steps={steps} wake_sweep_root_wall={rootWall.Steps}");
    }

    private void AddLedgerPhaseTimings(List<string> lines, int tick, TimeSpan sweepElapsed, TimeSpan elapsed, string detail, long cpuMs)
    {
        var ledger = _stepLedger!;
        // Sweep precedes BoardFill. Complete its buffered detail only after prewalk,
        // retaining the original phase total and every existing field verbatim.
        var sweepIndex = lines.FindIndex(line => line.StartsWith($"PHASE_TIMING tick={tick} phase=sweep ", StringComparison.Ordinal));
        if (sweepIndex >= 0)
        {
            var line = lines[sweepIndex];
            var suffix = line.LastIndexOf(" cpu_ms=", StringComparison.Ordinal);
            var sweepWall = ledger.FormatPhaseRootWall("sweep", sweepElapsed);
            lines[sweepIndex] = line.Insert(suffix,
                $" sweep_root_wall={sweepWall.Steps} sweep_remainder_ms={sweepWall.RemainderMs} sweep_steps={ledger.FormatPhaseSteps("sweep", ConductorTickStepLedger.SweepNames)} load_counters={ledger.FormatCounters()} kernel_reload_steps={ledger.FormatKernelReload()}");
        }
        lines.Add(FormatPhaseTiming(tick, "prewalk", elapsed,
            $"{detail} prewalk_steps={ledger.FormatPhaseSteps("prewalk", ConductorTickStepLedger.PrewalkNames)} judge_panel_steps={ledger.FormatJudgePanelSteps("prewalk")} board_fill_steps={ledger.FormatBoardFill()} prewalk_root_wall={ledger.FormatPhaseRootWall("prewalk", elapsed).Steps}", cpuMs));
    }
}

internal sealed partial class ConductorTickStepLedger
{
    // phase/name:elapsed_ms:cpu_ms:calls, in first-observed order.
    internal string FormatPassSteps()
    {
        lock (_gate)
        {
            if (_steps.Count == 0) return "none";
            return string.Join(",", _steps.Select(entry =>
            {
                var (phase, name) = entry.Key;
                var step = entry.Value;
                // Match FormatAdmission's inclusive parent for separately reported prep children.
                var inclusive = phase == "admission" && name == "grouped-admission-prep";
                var wall = (inclusive ? step.InclusiveWallTicks : step.WallTicks) / TimeSpan.TicksPerMillisecond;
                var cpu = (inclusive ? step.InclusiveTicks : step.Ticks) / TimeSpan.TicksPerMillisecond;
                return FormattableString.Invariant($"{phase}/{name}:{wall}:{cpu}:{step.Calls}");
            }));
        }
    }
}
