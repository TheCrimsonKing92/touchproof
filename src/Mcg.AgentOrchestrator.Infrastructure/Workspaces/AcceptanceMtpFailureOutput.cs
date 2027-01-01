using static Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class AcceptanceMtpFailureOutput
{
    internal static AcceptanceCheckResult AttachResultEvidence(
        CommandResult result, TrxCompletionEvidence trxEvidence, AcceptanceCheckResult check)
    {
        if (!check.Passed && trxEvidence.FailedPredicate == AcceptanceShardCompletionPredicates.MissingTrx)
        {
            // The telemetry path is planned. A failed run with no TRX has no file to retain.
            check = check with { TestResultPaths = [] };
        }

        if (result.ExitCode != 0 && !IsInterrupted(result) &&
            trxEvidence.FailedPredicate == AcceptanceShardCompletionPredicates.MissingTrx)
        {
            // Prefer the launch diagnostic when it explains the missing receipt.
            var launchFailure = AcceptanceMissingToolClassifier.Attach(check with
            {
                OutputTail = TailOutput(result.Output),
                FailureClassification = null
            });
            if (launchFailure.FailureClassification == AcceptanceFailureClassifications.MissingTool)
            {
                return launchFailure with
                {
                    ResultSummary = AcceptanceCommandResultSummary.GenericCommand(result,
                        AcceptanceCommandResultSummary.ExtractResultSummary(result.Output))
                };
            }
        }

        return GoalAcceptanceVerifierTestTelemetry.WithNormalizedTrxResult(check);
    }

    internal static string BuildMtpFailureOutput(
        string checkName,
        CommandResult result,
        DotnetTestTelemetry telemetry,
        TrxCompletionEvidence trxEvidence,
        AcceptanceShardCompletionDecision completionDecision)
    {
        var details = new List<string>();
        var commandOutput = IsInterrupted(result)
            ? BuildInterruptedOutput(result)
            : TailOutput(result.Output);
        if (!string.IsNullOrWhiteSpace(commandOutput))
        {
            details.Add(commandOutput);
        }

        var trxPaths = telemetry.Paths.Where(File.Exists).ToArray();
        if (trxPaths.Length == 0)
        {
            details.Add(
                $"[FAIL] {checkName}: failed — no TRX produced (shard was killed or crashed before reporter flushed)");
            details.Add(BuildMissingTrxReason(result));
            return string.Join(Environment.NewLine, details);
        }

        var failures = new List<string>();
        foreach (var trxPath in trxPaths)
        {
            try
            {
                failures.AddRange(ExtractTrxFailureEvidence(trxPath));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
            {
                details.Add(
                    $"[FAIL] {checkName}: failed — TRX found but could not be read ({FirstNonEmptyLine(ex.Message)})");
                return string.Join(Environment.NewLine, details);
            }
        }

        if (failures.Count == 0)
        {
            details.Add(BuildEmptyMtpFailureDiagnostic(checkName, result, trxEvidence, completionDecision));
        }
        else
        {
            details.AddRange(failures);
        }

        return string.Join(Environment.NewLine, details);
    }

    private static string BuildMissingTrxReason(CommandResult result)
    {
        var cause = result switch
        {
            { LaneStallSilence: { } silence, LaneStallLimit: { } limit } =>
                FormattableString.Invariant($"stalled silent={(long)silence.TotalSeconds}s limit={(long)limit.TotalSeconds}s"),
            { TimedOut: true } => "timed-out",
            { CaptureLimited: true } => "capture-limited",
            { ExitCode: 0 } => "host-exited code=0 without a TRX",
            _ => FormattableString.Invariant($"host-exited code={result.ExitCode}")
        };
        var elapsed = result.Elapsed switch
        {
            null => "unknown",
            { TotalSeconds: < 60 } duration => FormattableString.Invariant($"{duration.TotalSeconds:0.#}s"),
            { } duration => FormattableString.Invariant($"{duration.TotalMinutes:0.#}m")
        };

        // Output contains stdout followed by stderr. Completion lines do not indicate start order.
        const string prefix = "[Long Running Test] '";
        var lastTest = "unknown";
        using var reader = new StringReader(result.Output);
        while (reader.ReadLine() is { } line)
        {
            var record = line.Trim();
            if (!record.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var end = record.LastIndexOf("', Elapsed:", StringComparison.Ordinal);
            if (end <= prefix.Length)
            {
                continue;
            }

            var name = record[prefix.Length..end].Trim();
            if (name.Length > 0)
            {
                lastTest = new string(name.Select(c => char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c).ToArray());
            }
        }

        return FormattableString.Invariant(
            $"reason: {cause}; elapsed={elapsed}; stdout={result.StdoutBytes} bytes; stderr={result.StderrBytes} bytes; last started test {lastTest}");
    }

    private static string BuildEmptyMtpFailureDiagnostic(
        string checkName,
        CommandResult result,
        TrxCompletionEvidence trxEvidence,
        AcceptanceShardCompletionDecision completionDecision)
    {
        if (!IsInterrupted(result) &&
            trxEvidence.ExecutedTestCount is > 0 &&
            trxEvidence.Passed &&
            string.Equals(
                completionDecision.FailedPredicate,
                AcceptanceShardCompletionPredicates.NonzeroExit,
                StringComparison.Ordinal))
        {
            var discovered = FormatTestCount(trxEvidence.DiscoveredTestCount);
            var diagnostic =
                $"[FAIL] {checkName}: failed — {FormatTestCount(trxEvidence.ExecutedTestCount)} of {discovered} tests executed and every TRX record is green (outcome={trxEvidence.Outcome}); " +
                $"the shard process exited {result.ExitCode} after the run completed and no test failure explains that exit code (predicate={completionDecision.FailedPredicate})";
            if (TestRunReportsAllPassed(result.Output))
            {
                diagnostic += "; run summary reported Passed!";
            }

            const string ForegroundThreadForcedExit =
                "[FATAL ERROR] Foreground threads were left running, forcing process exit";
            if (result.Output.Contains(ForegroundThreadForcedExit, StringComparison.Ordinal))
            {
                diagnostic += $"; runner reported: \"{ForegroundThreadForcedExit}\"";
            }

            return diagnostic;
        }

        if (trxEvidence.ExecutedTestCount is > 0)
        {
            return
                $"[FAIL] {checkName}: failed — TRX reports {FormatTestCount(trxEvidence.ExecutedTestCount)} of {FormatTestCount(trxEvidence.DiscoveredTestCount)} tests executed (outcome={trxEvidence.Outcome}) but contained no failure records that explain the shard result (predicate={completionDecision.FailedPredicate ?? "unknown"})";
        }

        return
            $"[FAIL] {checkName}: failed — TRX found but contained no failure records (process may have exited before tests ran)";
    }

    private static string FormatTestCount(int? count) =>
        count?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown";

    internal static string BuildMtpFailureOutputForTests(
        string checkName,
        CommandResult result,
        IEnumerable<string> trxPaths)
    {
        var paths = trxPaths.ToArray();
        var trxEvidence = InspectTrxCompletionEvidence(paths);
        var completionDecision = DecideTestShardCompletion(result, trxEvidence);
        return BuildMtpFailureOutput(
            checkName,
            result,
            new DotnetTestTelemetry(paths, []),
            trxEvidence,
            completionDecision);
    }
}
