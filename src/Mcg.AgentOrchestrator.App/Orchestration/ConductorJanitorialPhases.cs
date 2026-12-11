using System.Diagnostics;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Janitorial phases run on the conductor loop thread. Nested phases retain their own timings.
internal sealed class ConductorJanitorialPhases(Action<string>? probe, Func<long>? timestamp,
    Action<string> emit, Func<string, string> sanitize)
{
    private static readonly (string Phase, string Field)[] SweepPhaseFields =
    [
        ("sweep", "terminal_sweep_ms"),
        ("persist-sweep-terminalizations", "persist_terminalizations_ms"),
        ("recover-interrupted-dispatches", "recover_dispatches_ms"),
        ("count-running-dispatches", "count_dispatches_ms"),
        ("self-relaunch-drain", "self_relaunch_drain_ms"),
        ("await-canary-tasks", "canary_await_ms"),
        ("readmit-resolved-set-aside-goals", "readmit_setaside_ms"),
        ("mark-completed-dependency-goals", "mark_dependencies_ms"),
        ("reconcile-unscoped-dispatchable-goals", "reconcile_unscoped_ms")
    ];

    private readonly Func<long> _timestamp = timestamp ?? Stopwatch.GetTimestamp;
    private readonly Dictionary<string, int> _consecutiveFailures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _elapsedByPhase = new(StringComparer.Ordinal);
    private long _rootElapsedMs;
    private int _depth;

    internal void ResetFailures() => _consecutiveFailures.Clear();

    internal void BeginSweep()
    {
        _elapsedByPhase.Clear();
        _rootElapsedMs = 0;
    }

    internal string FormatSweepPhaseAttribution(TimeSpan elapsed)
    {
        var established = SweepPhaseFields.Select(entry => Field(entry.Field, _elapsedByPhase.GetValueOrDefault(entry.Phase)));
        var additional = _elapsedByPhase.Keys.Except(SweepPhaseFields.Select(entry => entry.Phase), StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Select(phase => Field($"{phase.Replace('-', '_')}_ms", _elapsedByPhase[phase]));
        var remainder = elapsed.Ticks / TimeSpan.TicksPerMillisecond - _rootElapsedMs;
        return string.Concat(established.Concat(additional)) + Field("sweep-phase-remainder", remainder);

        static string Field(string name, long ms) => FormattableString.Invariant($" {name}={ms}");
    }

    internal T? Run<T>(string phase, int tick, Func<T> action, bool isolateFailures)
    {
        var startTimestamp = _timestamp();
        var isRoot = _depth++ == 0;
        try
        {
            probe?.Invoke(phase);
            var result = action();
            if (isolateFailures && _consecutiveFailures.Remove(phase, out var skippedTicks))
                emit($"LOOP_JANITORIAL_RECOVERED tick={tick} phase={sanitize(phase)} skippedTicks={skippedTicks}");
            return result;
        }
        catch (SqliteException ex) when (isolateFailures && SqliteOrchestratorStateRepository.IsTransientLock(ex))
        {
            RecordFailure(ex, transient: true);
            return default;
        }
        catch (Exception ex) when (isolateFailures)
        {
            RecordFailure(ex, transient: false);
            return default;
        }
        finally
        {
            _depth--;
            var elapsedMilliseconds = Stopwatch.GetElapsedTime(startTimestamp, _timestamp()).Ticks / TimeSpan.TicksPerMillisecond;
            _elapsedByPhase[phase] = _elapsedByPhase.GetValueOrDefault(phase) + elapsedMilliseconds;
            if (isRoot) _rootElapsedMs += elapsedMilliseconds;
        }

        void RecordFailure(Exception exception, bool transient)
        {
            var consecutiveFailures = _consecutiveFailures.GetValueOrDefault(phase) + 1;
            _consecutiveFailures[phase] = consecutiveFailures;
            emit($"LOOP_JANITORIAL_FAILED tick={tick} phase={sanitize(phase)} transient={transient.ToString().ToLowerInvariant()} " +
                $"attempts=1 consecutiveFailures={consecutiveFailures} exception={exception.GetType().Name} " +
                $"message={sanitize(exception.Message)}");
            if (consecutiveFailures == ConductorBatchLoop.JanitorialFailureEscalationThreshold)
            {
                emit($"LOOP_JANITORIAL_DEGRADED tick={tick} phase={sanitize(phase)} " +
                    $"consecutiveFailures={consecutiveFailures} workDeferred=true");
            }
        }
    }
}
