using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorContinuitySupervisor
{
    internal const string TickStallBudgetEnvironmentVariable = "MCG_ORCHESTRATOR_TICK_STALL_BUDGET_MINUTES";
    private static readonly TimeSpan TickStallGrace = TimeSpan.FromMinutes(5);

    internal static TimeSpan ResolveTickStallBudget(string? configuredValue) =>
        double.TryParse(configuredValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var minutes) &&
        minutes > 0 && minutes <= TimeSpan.MaxValue.TotalMinutes
            ? TimeSpan.FromMinutes(minutes)
            // A self-relaunch drain can occupy one tick for the full live-idle timeout.
            : (AcceptanceCheckTimeouts.DefaultTimeout > DispatchRecoveryPolicy.DefaultLiveIdleTimeout
                ? AcceptanceCheckTimeouts.DefaultTimeout
                : DispatchRecoveryPolicy.DefaultLiveIdleTimeout) + TickStallGrace;

    private sealed record TickStallOutcome(
        ConductorSupervisorProcessResult Result,
        bool Stalled,
        bool TerminationConfirmed,
        string? Failure = null);

    private async Task<TickStallOutcome> WatchTickProgressAsync(
        Task<ConductorSupervisorProcessResult> runTask,
        ActivationMonitor monitor,
        Func<int> processIdSource,
        CancellationTokenSource processCts,
        int attempt,
        ConductorActivationBuild build,
        string outputDirectory,
        CancellationToken cancellationToken)
    {
        var watchStartedAt = _timeProvider.GetUtcNow();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (runTask.IsCompleted)
            {
                return new(await runTask.ConfigureAwait(false), false, true);
            }

            var snapshot = monitor.Snapshot();
            var lastEnd = monitor.LastTickEnd();
            var lastLiveGateDrainAt = monitor.LastLiveGateDrainAt();
            var tickBaseline = lastEnd.EndedAt ?? watchStartedAt;
            if (lastLiveGateDrainAt is { } drainAt && drainAt > tickBaseline)
            {
                tickBaseline = drainAt;
            }
            var remaining = _tickStallBudget - (_timeProvider.GetUtcNow() - tickBaseline);
            var lastLineAt = monitor.LastLineAt();
            var silenceRemaining = _outputSilenceBudget - (_timeProvider.GetUtcNow() - lastLineAt);
            var silenceFirst = silenceRemaining < remaining;
            var nextDeadline = silenceFirst ? silenceRemaining : remaining;
            using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var deadline = _tickStallDelay(nextDeadline > TimeSpan.Zero ? nextDeadline : TimeSpan.Zero,
                deadlineCts.Token);
            var completed = await Task.WhenAny(runTask, snapshot.Changed, deadline).ConfigureAwait(false);
            deadlineCts.Cancel();
            if (runTask.IsCompleted)
            {
                return new(await runTask.ConfigureAwait(false), false, true);
            }

            if (completed == snapshot.Changed || monitor.Snapshot().Changed != snapshot.Changed)
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var currentEnd = monitor.LastTickEnd();
            if (currentEnd.EndedAt != lastEnd.EndedAt)
            {
                continue;
            }

            if (!silenceFirst && monitor.LastLiveGateDrainAt() != lastLiveGateDrainAt)
            {
                continue;
            }

            if (silenceFirst && monitor.LastLineAt() != lastLineAt)
            {
                continue;
            }

            var trigger = silenceFirst ? "output-silence" : "tick-end";
            var processId = processIdSource();
            var dump = await CaptureStallDumpAsync(processId, outputDirectory, cancellationToken)
                .ConfigureAwait(false);

            var failure = $"tick-stall lastTick={currentEnd.Tick?.ToString(CultureInfo.InvariantCulture) ?? "none"}";
            if (silenceFirst) failure += " trigger=output-silence";
            RecordTickStall("detected", attempt, build, currentEnd, processId, dump,
                trigger, lastLineAt);
            processCts.Cancel();
            var stopped = await ObserveStoppedSuccessor(runTask).ConfigureAwait(false);
            if (stopped?.TerminationConfirmed != true)
            {
                RecordTickStall("escalated", attempt, build, currentEnd, processId, dump,
                    trigger, lastLineAt);
                return new(stopped ?? new ConductorSupervisorProcessResult(-1, processId), true, false,
                    failure + " terminationConfirmed=false");
            }

            ConductorGenerationTerminationRecorder.Record(eventStore, _timeProvider, stopped, "tick-stall", null, build.CommitSha);
            return new(stopped, true, true, failure);
        }
    }

    private async Task<ConductorDumpCaptureResult> CaptureStallDumpAsync(
        int processId, string outputDirectory, CancellationToken cancellationToken)
    {
        try
        {
            return await _dumpCapture.CaptureAsync(processId > 0 ? processId : null,
                outputDirectory, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ConductorDumpCaptureResult.NotCaptured($"error={ex.GetType().Name}");
        }
    }

    private void RecordTickStall(
        string status,
        int attempt,
        ConductorActivationBuild build,
        (int? Tick, DateTimeOffset? EndedAt) lastEnd,
        int processId,
        ConductorDumpCaptureResult dump,
        string trigger,
        DateTimeOffset lastLineAt)
    {
        var now = _timeProvider.GetUtcNow();
        var line = $"CONDUCTOR_TICK_STALL lastTick={lastEnd.Tick?.ToString(CultureInfo.InvariantCulture) ?? "none"} " +
            $"lastTickEndAt={lastEnd.EndedAt?.ToString("O", CultureInfo.InvariantCulture) ?? "none"} " +
            $"budgetSeconds={_tickStallBudget.TotalSeconds.ToString(CultureInfo.InvariantCulture)} " +
            $"commit={build.CommitSha} build={build.StagedBuildId} " +
            $"pid={(processId > 0 ? processId.ToString(CultureInfo.InvariantCulture) : "unknown")} " +
            dump.FormatEventField() +
            $" trigger={trigger} lastLineAt={lastLineAt.ToString("O", CultureInfo.InvariantCulture)} " +
            $"outputSilenceBudgetMinutes={_outputSilenceBudget.TotalMinutes.ToString(CultureInfo.InvariantCulture)}";
        TryAppendConductEvent(line);
        try
        {
            eventStore.AppendAsync(new RunEventAppend(
                    RunEventTypes.ConductorSupervision, null, "tick-stall", status, line,
                    JsonSerializer.Serialize(new
                    {
                        lastTick = lastEnd.Tick,
                        lastTickEndAt = lastEnd.EndedAt,
                        budgetSeconds = _tickStallBudget.TotalSeconds,
                        trigger,
                        lastLineAt,
                        outputSilenceBudgetMinutes = _outputSilenceBudget.TotalMinutes,
                        build = new { commitSha = build.CommitSha, stagedBuildId = build.StagedBuildId },
                        processId = processId > 0 ? (int?)processId : null,
                        dump = new { captured = dump.Captured, path = dump.DumpPath, reason = dump.Reason },
                        attempt,
                        occurredAt = now
                    }), now))
                .GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"[conduct supervisor] Could not record tick stall: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void EscalateUnconfirmedTickStall(
        int attempt, TickStallOutcome watched, string stdoutPath, string stderrPath)
    {
        Record("restart", "escalated", attempt, watched.Failure ?? "tick-stall termination-unconfirmed",
            watched.Result.ProcessId, stdoutPath, stderrPath);
        Console.Error.WriteLine($"[conduct supervisor] Escalated: {watched.Failure}.");
    }
}
