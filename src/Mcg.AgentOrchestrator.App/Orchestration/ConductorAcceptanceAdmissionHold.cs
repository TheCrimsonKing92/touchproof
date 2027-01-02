using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Tick-local admission state. Reconciliation stays open while new acceptance is held.
internal sealed class ConductorAcceptanceAdmissionHold
{
    private readonly string _directory;
    private readonly Func<DateTimeOffset> _now;
    private readonly Action<string> _append;
    private readonly Func<int> _activeAttempts;
    private readonly int _tick;
    private readonly FleetRestartAdmissionHold? _initialFleetHold;
    private readonly MainFixAdmissionHold? _mainFix;
    private readonly bool _attributionHeld;
    private const string AttributionReason = "Activation timing comparison is pending.";
    private const string AttributionCode = "activation-attribution-pending";
    private bool _fleetHeld;
    private bool _fleetLineEmitted;
    private bool _fleetReadFailureEmitted;
    private bool _selfRelaunchLineEmitted;

    private bool MainFixHeld => _mainFix?.Held == true;

    internal ConductorAcceptanceAdmissionHold(string directory, Func<DateTimeOffset> now,
        Action<string> append, Func<int> activeAttempts, int tick, MainFixAdmissionHold? mainFix = null)
    {
        _directory = directory;
        _now = now;
        _append = append;
        _activeAttempts = activeAttempts;
        _tick = tick;
        _mainFix = mainFix;
        // Only a hold seen BEFORE admission may be acknowledged in this tick.
        // A later arrival waits for the next tick, covering check-to-launch races.
        _initialFleetHold = ReadFleetHold();
        _attributionHeld = File.Exists(ActivationAttributionStore.HoldPath(directory));
        if (_attributionHeld)
            _append($"ADMISSION tick={tick} result=held reason={AttributionCode}");
    }

    internal static ConductorAcceptanceAdmissionHold ForTick(string directory, Func<DateTimeOffset> now,
        Action<string> append, AgentOrchestratorKernel kernel, ConductorDriver driver, int tick, MainFixAdmissionHold mainFix) =>
        new(directory, now, append, () => CountActiveAcceptanceForRestart(kernel, driver), tick, mainFix);

    internal bool Suppress(bool deferringStop, bool pendingSelfRelaunch)
    {
        if (pendingSelfRelaunch && !_selfRelaunchLineEmitted)
        {
            _selfRelaunchLineEmitted = true;
            _append(ConductorSelfRelaunchAdmissionHold.Format(_tick));
        }
        return FleetHeld() || deferringStop || pendingSelfRelaunch || MainFixHeld || _attributionHeld;
    }

    internal bool SuppressDrainAdmission(bool deferringStop, bool withinDrainAdmissionWindow) =>
        FleetHeld() || deferringStop || !withinDrainAdmissionWindow || MainFixHeld || _attributionHeld;

    internal ConductorAdvanceResult? HoldWalkAdmission(Goal goal, ConductorDriver driver, ConductorAutonomyPolicy policy)
    {
        if (goal.Status == GoalStatus.Verified && FleetHeld())
            return Hold(goal, policy, GoalLifecycleState.Verified, "fleet-restart-drain",
                "Fleet restart is draining acceptance.");
        if (!MainFixHeld && !_attributionHeld) return null;

        var state = GoalLifecycle.ResolveState(goal, driver.GetFacts(goal));
        if (_attributionHeld && state is GoalLifecycleState.Verified or GoalLifecycleState.Verifying)
            return Hold(goal, policy, state, AttributionCode, AttributionReason);
        return state is GoalLifecycleState.Verified or GoalLifecycleState.Verifying
            ? Hold(goal, policy, state, MainFixAdmissionHold.ReasonCode, MainFixAdmissionHold.HoldReason)
            : null;
    }

    internal static ConductorAdvanceResult? HoldRetry(ConductorAcceptanceAdmissionHold? admissionHold,
        bool relaunchHeld, AgentOrchestratorKernel kernel, Goal goal, ConductorAutonomyPolicy policy)
    {
        var pending = admissionHold?._attributionHeld == true;
        if (!relaunchHeld && admissionHold?.MainFixHeld != true && !pending) return null;

        var reason = pending ? AttributionReason : relaunchHeld
            ? "Acceptance retry deferred to relaunch successor."
            : MainFixAdmissionHold.HoldReason;
        var reasonCode = pending ? AttributionCode :
            relaunchHeld ? ConductorSelfRelaunchAdmissionHold.Reason : MainFixAdmissionHold.ReasonCode;
        if (goal.Status == GoalStatus.AcceptanceFailed)
            kernel.RestoreVerifiedForClassifiedAcceptanceFailure(goal.Id, reason);
        return Hold(goal, policy, GoalLifecycleState.Verified, reasonCode, reason);
    }

    private static ConductorAdvanceResult Hold(Goal goal, ConductorAutonomyPolicy policy, GoalLifecycleState state,
        string reasonCode, string reason) => new(goal.Id.Value, goal.Id.Value[..8], policy.Name,
        new ConductorAdvanceOutcome.Held(state, reason)
        {
            Decision = new PolicyDecisionRecord("acceptance-admission-hold", "Hold", 1, reasonCode, reason,
                [new PolicyDecisionFact("lifecycleState", state.ToString())])
        });

    internal bool FleetHeld()
    {
        ReadFleetHold();
        if (_fleetHeld && !_fleetLineEmitted)
        {
            _fleetLineEmitted = true;
            _append($"ADMISSION tick={_tick} result=held reason=fleet-restart-drain");
        }
        return _fleetHeld;
    }

    internal void Acknowledge()
    {
        if (_initialFleetHold is null) return;
        try { _initialFleetHold.Acknowledge(_directory, _activeAttempts()); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _append($"FLEET_RESTART_HOLD_ACK_FAILED reason={ConductorDiagnosticText.BoundSingleLine(ex.Message)}");
        }
    }

    private static int CountActiveAcceptanceForRestart(AgentOrchestratorKernel kernel, ConductorDriver driver)
    {
        var active = ConductorMaxDurationSnapshotBuilder.Build(kernel, driver, null, null);
        return active.Failure is null ? active.Attempts.Count : -1;
    }

    private FleetRestartAdmissionHold? ReadFleetHold()
    {
        try
        {
            var hold = FleetRestartAdmissionHold.ReadForAdmission(_directory, _now(), _append);
            _fleetHeld |= hold is not null;
            return hold;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _fleetHeld = true;
            if (!_fleetReadFailureEmitted)
            {
                _fleetReadFailureEmitted = true;
                _append($"FLEET_RESTART_HOLD_READ_FAILED reason={ConductorDiagnosticText.BoundSingleLine(ex.Message)}");
            }
            return null;
        }
    }
}
