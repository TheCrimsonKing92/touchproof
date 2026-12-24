using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal sealed class OwnerGateFailureEvidence(string orchestratorDirectory,
    Func<string, AcceptanceTrxReadResult>? readTrx = null)
{
    internal OwnerActivityTestEvidence? Read(OwnerConductEvent item) => Observe(item).Evidence;

    internal OwnerJointGateEvidenceStore.Observation Observe(OwnerConductEvent item)
    {
        var sources = new OwnerJointGateEvidenceStore.SourceSnapshot();
        try { return new(ReadEvidence(item, sources), sources); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            sources.Invalidate();
            return new(null, sources);
        }
    }

    private OwnerActivityTestEvidence? ReadEvidence(OwnerConductEvent item,
        OwnerJointGateEvidenceStore.SourceSnapshot sources)
    {
        var attempt = OwnerEventFields.Field(item, "attempt");
        var prefix = item.GoalId;
        if (attempt is null || prefix is null ||
            attempt.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        var root = Path.GetFullPath(Path.Combine(orchestratorDirectory, "acceptance-gate-attempts"));
        var matches = sources.Directories(root, prefix);
        if (matches.Length != 1) return null;
        var directory = matches[0];
        var metadata = sources.Track(attempt + ".attempt.json", directory);
        if (!File.Exists(metadata)) return null;
        sources.Track(attempt + ".result.json", directory);
        sources.Track(attempt + ".exit.txt", directory);
        var receipt = GoalTerminalReconciliationEvidenceResolver.Resolve(metadata);
        if (receipt.State == GoalTerminalReconciliationEvidenceState.Unreadable) sources.Invalidate();
        if (receipt.State is not (GoalTerminalReconciliationEvidenceState.Present or
            GoalTerminalReconciliationEvidenceState.MissingByInProcessProtocol)) return null;
        using var document = JsonDocument.Parse(File.ReadAllText(metadata));
        if (!document.RootElement.TryGetProperty("testResultPaths", out var paths) || paths.ValueKind != JsonValueKind.Array)
            return null;
        var failures = new List<AcceptanceTrxFailure>();
        foreach (var path in paths.EnumerateArray())
        {
            if (path.ValueKind != JsonValueKind.String || path.GetString() is not { } value ||
                string.IsNullOrWhiteSpace(value)) continue;
            var result = (readTrx ?? AcceptanceTrxFailureReader.Read)(sources.Track(value, directory));
            if (result.Status == AcceptanceTrxReadStatus.Unreadable) sources.Invalidate();
            failures.AddRange(result.Failures);
        }
        return failures.Count == 0 ? null : new(failures.Select(failure => failure.TestName).OfType<string>().ToArray(),
            [], FirstFailure: Describe(failures[0]));
    }

    internal static string Describe(AcceptanceTrxFailure failure)
    {
        var name = failure.TestName?.Split('(', 2)[0];
        name = name is null ? "" : string.Join(".", name.Split('.').TakeLast(2));
        var message = OwnerHoldReason.FirstLine(failure.Message);
        return string.Join(": ", new[] { name, message }.Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => string.Join(" ", value!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))));
    }
}
