using System.Diagnostics;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class ConductorTickPassLifecycle : IDisposable
{
    internal const string OpenEvent = "TICK_PASS_OPEN";
    internal const string EndEvent = "TICK_PASS_END";
    private static readonly long WriterStartTicks = GetWriterStartTicks();

    private static long GetWriterStartTicks()
    {
        using var process = Process.GetCurrentProcess();
        return process.StartTime.ToUniversalTime().Ticks;
    }

    private readonly string _identity;
    private readonly ConductorTickStepLedger _ledger;
    private readonly Action<string> _append;
    private Exception? _fault;
    private bool _finished;
    private bool _draining;

    internal string Reason { get; set; } = "completed";
    internal bool WidthDisabled { get; set; }

    internal ConductorTickPassLifecycle(int tick, ConductorTickStepLedger ledger, Action<string> append)
    {
        _identity = $"pass={Guid.NewGuid():N} tick={tick}";
        _ledger = ledger;
        _append = append;
        append($"{OpenEvent} {_identity} pid={Environment.ProcessId} started={WriterStartTicks}");
    }

    internal static void Append(string line) => ConductorBatchLoop.TryAppendConductEvent(line, null);

    internal void EnterDrain()
    {
        _draining = true;
        Reason = "drain-completed";
    }

    internal void RunDrainAdmission(Action admit)
    {
        _ledger.EnterPhase("admission");
        try
        {
            admit();
        }
        finally
        {
            _ledger.EnterPhase("sweep");
        }
    }

    // Exception filters run before the using declaration unwinds. This lets the
    // step scopes close before the snapshot without intercepting the exception.
    internal static bool RecordFault(ConductorTickPassLifecycle? pass, Exception error)
    {
        if (pass is { _finished: false }) pass._fault = error;
        return true;
    }

    public void Dispose()
    {
        if (_finished) return;
        _finished = true;
        try
        {
            Finish();
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("Tick pass logging failed: {0}", error.Message);
        }
    }

    private void Finish()
    {
        var mode = _draining ? "drain-only" : "normal";
        var reason = WidthDisabled && Reason == "drain-completed" ? "width-disabled" : Reason;
        var detail = WidthDisabled ? " admission=width-disabled" : "";
        if (_fault is { } error)
        {
            mode = "aborted";
            reason = error is OperationCanceledException ? "cancelled" : "exception";
            detail += $" exception={error.GetType().FullName} message={ConductorDiagnosticText.SanitizeReason(error.Message)}";
        }
        _append($"{EndEvent} {_identity} mode={mode} reason={reason} source=live steps={_ledger.FormatPassSteps()}{detail}");
    }
}
