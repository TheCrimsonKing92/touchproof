using System.Diagnostics;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

internal static class AdmissionFactsTestData
{
    internal static AdmissionFactsInputs Input(GoalId goal, char revision = 'a') => new(
        Path.GetFullPath(Path.GetTempPath()), goal, new string(revision, 40), new string('b', 40),
        new string('b', 40), "[]", "approvals");

    internal static AdmissionFacts Fact(AdmissionFactsInputs input) => new(input,
        new(true, ["src/Mcg.AgentOrchestrator.Core/AdmissionFacts.cs"]), new(true, []), ChangeRiskTier.DocsOnly,
        new([], string.Empty, true, string.Empty), null);

    internal static void Wait(Task completion, string signal) =>
        Assert.True(completion.Wait(TimeSpan.FromSeconds(60)), signal);

    // Landing/policy scenarios require completed facts as a precondition. The cold-tick
    // and blocked-worker tests deliberately omit this and assert the pending hold instead.
    internal static void Warm(ConductorDriver driver, AgentOrchestratorKernel kernel, Func<TimeSpan>? elapsed = null)
    {
        var timer = Stopwatch.StartNew();
        var timeout = TimeSpan.FromSeconds(60);
        driver.BeginAdmissionFacts(kernel.Goals, kernel);
        var reader = Assert.IsType<AdmissionFactsTickReader>(driver.AdmissionFacts.Reader);
        var derivation = reader.Derivation;
        try
        {
            var unresolved = new Dictionary<AdmissionFactsInputs, DateTimeOffset?>();
            foreach (var goal in kernel.Goals)
                if (reader.Inputs(goal.Id) is { } input)
                    unresolved.Add(input, null);

            while (unresolved.Count > 0)
            {
                if ((elapsed?.Invoke() ?? timer.Elapsed) >= timeout) break;

                foreach (var input in unresolved.Keys.ToArray())
                {
                    derivation.Request(input);
                    // Observe the queue before Start can consume a newly requested input.
                    if (derivation.ReadDiagnosticSnapshot(input).RetryAt is { } retryAt)
                        unresolved[input] = retryAt;
                    derivation.Start();
                    if (derivation.Read(input) is not null)
                        unresolved.Remove(input);
                }

                // An injected clock controls polling in the deterministic regressions.
                if (unresolved.Count > 0 && elapsed is null)
                {
                    var remaining = timeout - timer.Elapsed;
                    if (remaining > TimeSpan.Zero)
                        Thread.Sleep(TimeSpan.FromMilliseconds(Math.Min(10, remaining.TotalMilliseconds)));
                }
            }

            if (unresolved.Count == 0) return;

            var details = unresolved.Select(entry => DescribeUnresolvedInput(derivation, entry.Key, entry.Value)).ToArray();
            var reports = reader.DrainReports().ToArray();
            var batchReports = reports.Count(report => report.StartsWith("ADMISSION_FACTS_BATCH ", StringComparison.Ordinal));
            Assert.Fail($"Scenario admission facts unavailable for {string.Join(" | ", details)}; " +
                $"batch_reports={batchReports} (observed); reports={string.Join(" | ", reports.DefaultIfEmpty("none"))}");
        }
        finally
        {
            driver.AdmissionFacts.Stop();
            Wait(reader.Derivation.Completion, "Scenario admission worker did not stop.");
        }
    }

    private static string DescribeUnresolvedInput(AdmissionFactsDerivation derivation, AdmissionFactsInputs input,
        DateTimeOffset? lastRetryAt)
    {
        var (retryAt, storedInputs) = derivation.ReadDiagnosticSnapshot(input);
        return $"goal={input.GoalId}; requested={input.Identity}; " +
            $"ever_pending={retryAt.HasValue || lastRetryAt.HasValue}; pending_now={retryAt.HasValue}; " +
            $"retry_at={FormatRetryAt(retryAt)}; last_observed_retry_at={FormatRetryAt(retryAt ?? lastRetryAt)}; " +
            $"stored={storedInputs?.Identity ?? "none"}; stored_inputs_differ={storedInputs is not null && storedInputs != input}";
    }

    private static string FormatRetryAt(DateTimeOffset? retryAt)
    {
        if (retryAt == DateTimeOffset.MaxValue) return "in-flight";
        if (retryAt == DateTimeOffset.MinValue) return "due";
        return retryAt?.ToString("O") ?? "none";
    }
}
