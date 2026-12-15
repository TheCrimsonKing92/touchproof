using System.Xml.Linq;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class NormalizedGateResultStep
{
    internal const string TrxSourceLabel = "trx";

    internal static AcceptanceCheckResult Apply(AcceptanceCheckResult receipt, string trxPath, string sourceLabel)
    {
        var target = NormalizedTestResultWriter.PathFor(trxPath);
        try
        {
            var read = new TrxTestResultSource().Read(trxPath);
            if (read.Status != TestResultReadStatus.Readable)
                return WithFailure(receipt, new(target, NormalizedTestResultWriteFailure.SourceNotReadable,
                    read.Detail ?? read.Status.ToString()));
            // Keep reporting conversion failures on the receipt. Readers project the
            // canonical TRX on demand using the same serialization.
            _ = NormalizedTestResultWriter.Serialize(sourceLabel, read.Records);
            return receipt.TestResultPaths is [var resultPath] && string.Equals(resultPath, trxPath, StringComparison.Ordinal)
                ? receipt with { TrxFailureProjectionValidated = true }
                : receipt;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            var firstLine = ex.Message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()
                ?? "No message provided.";
            return WithFailure(receipt, new(target, NormalizedTestResultWriteFailure.WriteFailed,
                $"{ex.GetType().Name}: {firstLine}"));
        }
    }

    internal static TestResultReadResult? ReadProjection(string trxPath) => ReadProjection(trxPath, out _);

    internal static TestResultReadResult? ReadProjection(string trxPath, out XDocument? document)
    {
        document = null;
        try
        {
            var trx = new TrxTestResultSource().Read(trxPath, out document);
            if (trx.Status != TestResultReadStatus.Readable)
                return null;

            var json = NormalizedTestResultWriter.Serialize(TrxSourceLabel, trx.Records);
            var projection = new NormalizedTestResultSource().ReadJson(json, trxPath);
            return projection.Status == TestResultReadStatus.Readable ? projection : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static AcceptanceCheckResult WithFailure(AcceptanceCheckResult receipt, NormalizedTestResultWriteFailure failure) =>
        receipt with
        {
            // The contract has one typed failure: keep its identity and append later diagnostics.
            NormalizedTestResultWriteFailure = receipt.NormalizedTestResultWriteFailure is { } previous
                ? previous with { Detail = $"{previous.Detail}\nTargetPath={failure.TargetPath}; Reason={failure.Reason}; Detail={failure.Detail}" }
                : failure
        };
}
