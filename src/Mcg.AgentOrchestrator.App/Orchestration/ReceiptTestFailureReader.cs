using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ReceiptTestFailureReader
{
    internal static IReadOnlyList<AcceptanceTrxFailure> ReadFromTrx(AcceptanceCheckResult check) =>
        ReadFromTrx(check, out _);

    private static IReadOnlyList<AcceptanceTrxFailure> ReadFromTrx(
        AcceptanceCheckResult check, out bool complete)
    {
        complete = false;
        if (check.TestResultPaths is not { Count: > 0 } paths)
        {
            return [];
        }

        var results = paths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(AcceptanceTrxFailureReader.Read)
            .ToArray();
        complete = results.Length == paths.Count &&
            results.All(result => result is { Status: AcceptanceTrxReadStatus.Readable, HasCompleteResultSet: true });
        return results.SelectMany(result => result.Failures).ToArray();
    }

    internal static bool TryReadNormalized(
        AcceptanceCheckResult check, out IReadOnlyList<AcceptanceTrxFailure> failures)
    {
        failures = [];
        try
        {
            var trxPaths = check.TestResultPaths?.Where(path => !string.IsNullOrWhiteSpace(path)).ToArray();
            var normalizedPaths = check.NormalizedTestResultPaths?
                .Where(path => !string.IsNullOrWhiteSpace(path)).ToArray();
            var normalizedOnly = trxPaths is not { Length: > 0 } && check.CrosswalkDiagnostics is not null &&
                !string.IsNullOrEmpty(check.TestResultAttemptId) && !check.TestResultIsExplicitCrossAttemptReuse;
            if (normalizedPaths is not { Length: 1 } || (!normalizedOnly && trxPaths is not { Length: 1 }))
            {
                return false;
            }

            if (!normalizedOnly && !string.Equals(Path.GetFullPath(normalizedPaths[0]),
                Path.GetFullPath(NormalizedTestResultWriter.PathFor(trxPaths![0])),
                StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var result = new NormalizedTestResultSource().Read(normalizedPaths[0]);
            if (result.Status != TestResultReadStatus.Readable ||
                (!normalizedOnly && result.Records.Any(record => record.Status is not (TestResultStatus.Passed or TestResultStatus.Failed))))
            {
                return false;
            }

            failures = ProjectFailures(result);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or InvalidOperationException)
        {
            return false;
        }
    }

    internal static IReadOnlyList<AcceptanceTrxFailure> Read(AcceptanceCheckResult check) => Read(check, out _);

    internal static IReadOnlyList<AcceptanceTrxFailure> Read(AcceptanceCheckResult check, out bool complete)
    {
        if (TryReadNormalized(check, out var failures))
        {
            complete = check.TestResultPaths?.Any(string.IsNullOrWhiteSpace) != true &&
                check.NormalizedTestResultPaths?.Any(string.IsNullOrWhiteSpace) != true;
            if (complete && check.TestResultPaths is { Count: > 0 })
            {
                var trxFailures = ReadFromTrx(check, out var trxComplete);
                complete = trxComplete && failures.SequenceEqual(trxFailures);
            }
            return failures;
        }
        if (check.TrxFailureProjectionValidated && check.NormalizedTestResultPaths is not { Count: > 0 } &&
            check.TestResultPaths is [var trx] && !string.IsNullOrWhiteSpace(trx) &&
            NormalizedGateResultStep.ReadProjection(trx, out var document) is { } projection &&
            projection.Records.All(record => record.Status is TestResultStatus.Passed or TestResultStatus.Failed))
        {
            complete = AcceptanceTrxFailureReader.HasCompleteResults(document);
            return ProjectFailures(projection);
        }
        return ReadFromTrx(check, out complete);
    }

    internal static AcceptanceTrxFailure[] ProjectFailures(TestResultReadResult result) => result.Records
        .Where(record => record.Status is TestResultStatus.Failed or TestResultStatus.Error)
        .Select(record => new AcceptanceTrxFailure(record.Id, "Failed", record.Message, record.Trace))
        .ToArray();
}
