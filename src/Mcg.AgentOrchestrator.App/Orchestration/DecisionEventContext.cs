using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record DecisionEvidenceEntry(string Name, string Value);

internal sealed record DecisionEventContext(string WaitingParty, IReadOnlyList<DecisionEvidenceEntry> Evidence)
{
    // Lowercase keys separate assignments. Remedies can contain spaces and MCG_WORKER_SANDBOX=1.
    private const string Assignment = """\s([a-z][a-z0-9_]*)=("(?:\\.|[^"\\])*"|.*?)(?=\s[a-z][a-z0-9_]*=|$)""";

    internal static DecisionEventContext? From(string eventKind, string detail)
    {
        if (eventKind is not ("host-health" or "remote-executor-health" or "sweep-blocker" or
            CapabilityHealthMonitor.EventKind or ConductorProgramHealthMonitor.EventKind or "invariant-breach" or
            "loop-handoff" or "adopted-build-push" or "train-receipt-held" or "train-receipt-released" or
            "train-receipt-expired" or "train-receipt-member-refused" or "rebase-automerge" or
            "cohort-attribution-retracted" or "main-full-verification" or "test-impact-headroom-low") ||
            ConductEventOperatorClassifier.Classify(eventKind, detail) != ConductEventOperatorClassifier.Decision)
            return null;

        var evidence = new List<DecisionEvidenceEntry>();
        foreach (Match pair in Regex.Matches(detail, Assignment, RegexOptions.Singleline))
        {
            var value = pair.Groups[2].Value.TrimEnd();
            evidence.Add(new(pair.Groups[1].Value, Decode(value)));
        }

        var party = "Operator";
        if (eventKind == "sweep-blocker" && evidence.LastOrDefault() is { Name: "owner" } owner &&
            !string.IsNullOrWhiteSpace(owner.Value))
            party = owner.Value.Trim();
        return new(party, evidence);
    }

    private static string Decode(string value)
    {
        if (value.Length < 2 || value[0] != '"' || value[^1] != '"') return value;
        try { return JsonSerializer.Deserialize<string>(value)!; }
        catch (JsonException) { return value[1..^1]; }
    }

    // The activity narrator deduplicates events across independent reads.
    public bool Equals(DecisionEventContext? other) =>
        other is not null && WaitingParty == other.WaitingParty && Evidence.SequenceEqual(other.Evidence);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(WaitingParty);
        foreach (var entry in Evidence) hash.Add(entry);
        return hash.ToHashCode();
    }
}
