using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ReceiptTestFailureReader
{
    internal static IReadOnlyList<AcceptanceTrxFailure> ReadFromTrx(AcceptanceCheckResult check)
    {
        if (check.TestResultPaths is not { Count: > 0 } paths)
        {
            return [];
        }

        return paths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .SelectMany(path => AcceptanceTrxFailureReader.Read(path).Failures)
            .ToArray();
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

    internal static IReadOnlyList<AcceptanceTrxFailure> Read(AcceptanceCheckResult check)
    {
        if (TryReadNormalized(check, out var failures))
            return failures;
        if (check.TrxFailureProjectionValidated && check.NormalizedTestResultPaths is not { Count: > 0 } &&
            check.TestResultPaths is [var trx] && !string.IsNullOrWhiteSpace(trx) &&
            NormalizedGateResultStep.ReadProjection(trx) is { } projection &&
            projection.Records.All(record => record.Status is TestResultStatus.Passed or TestResultStatus.Failed))
            return ProjectFailures(projection);
        return ReadFromTrx(check);
    }

    private static AcceptanceTrxFailure[] ProjectFailures(TestResultReadResult result) => result.Records
        .Where(record => record.Status is TestResultStatus.Failed or TestResultStatus.Error)
        .Select(record => new AcceptanceTrxFailure(record.Id, "Failed", record.Message, record.Trace))
        .ToArray();
}
