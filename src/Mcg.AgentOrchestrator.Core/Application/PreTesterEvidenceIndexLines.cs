namespace Mcg.AgentOrchestrator.Core;

/// <summary>Candidate-bound focused evidence recorded before a Tester is dispatched.</summary>
public sealed record PreTesterEvidenceEntry(
    string Outcome,
    string CandidateSha,
    string ReceiptId,
    IReadOnlyList<string> Selections,
    IReadOnlyList<string> NotRun,
    string? ResultPath,
    IReadOnlyList<string> FailingTests,
    string? AbandonmentReason = null,
    IReadOnlyList<string>? DiffSelections = null,
    IReadOnlyList<string>? DeclaredSelections = null)
{
    public bool Equals(PreTesterEvidenceEntry? other) => other is not null &&
        Outcome == other.Outcome && CandidateSha == other.CandidateSha && ReceiptId == other.ReceiptId &&
        ResultPath == other.ResultPath && AbandonmentReason == other.AbandonmentReason &&
        Selections.SequenceEqual(other.Selections) && NotRun.SequenceEqual(other.NotRun) &&
        FailingTests.SequenceEqual(other.FailingTests) &&
        SameOrigins(DiffSelections, other.DiffSelections) &&
        SameOrigins(DeclaredSelections, other.DeclaredSelections);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Outcome); hash.Add(CandidateSha); hash.Add(ReceiptId);
        hash.Add(ResultPath); hash.Add(AbandonmentReason);
        foreach (var value in Selections) hash.Add(value);
        foreach (var value in NotRun) hash.Add(value);
        foreach (var value in FailingTests) hash.Add(value);
        if (DiffSelections is not null)
            foreach (var value in DiffSelections) hash.Add(value);
        if (DeclaredSelections is not null)
            foreach (var value in DeclaredSelections) hash.Add(value);
        return hash.ToHashCode();
    }

    private static bool SameOrigins(IReadOnlyList<string>? left, IReadOnlyList<string>? right) =>
        left is null ? right is null : right is not null && left.SequenceEqual(right);
}

public static class PreTesterEvidenceIndexLines
{
    private const string Prefix = "finding-evidence pre-tester ";
    private static string EncodeList(IReadOnlyList<string> values) =>
        string.Join(',', values.Select(Uri.EscapeDataString));

    public static string FormatMarker(PreTesterEvidenceEntry entry) =>
        Prefix + $"outcome={entry.Outcome}; candidate_sha={entry.CandidateSha}; " +
        $"receipt_id={entry.ReceiptId}; selections={EncodeList(entry.Selections)}; " +
        $"not_run={EncodeList(entry.NotRun)}; result_path={Uri.EscapeDataString(entry.ResultPath ?? "none")}; " +
        $"failing_tests={EncodeList(entry.FailingTests)}" +
        (entry.DiffSelections is null ? "" : "; diff_selections=" + EncodeList(entry.DiffSelections)) +
        (entry.DeclaredSelections is null ? "" : "; declared_selections=" + EncodeList(entry.DeclaredSelections)) +
        (entry.AbandonmentReason is null ? "" : "; abandoned_reason=" + entry.AbandonmentReason);

    public static PreTesterEvidenceEntry? Parse(string message)
    {
        if (!message.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var fields = message[Prefix.Length..].Split(';', StringSplitOptions.TrimEntries)
            .Select(part => part.Split('=', 2))
            .Where(parts => parts.Length == 2)
            .ToDictionary(parts => parts[0], parts => parts[1], StringComparer.Ordinal);
        if (!fields.TryGetValue("candidate_sha", out var sha) ||
            !fields.TryGetValue("outcome", out var outcome)) return null;
        static string[] Values(IReadOnlyDictionary<string, string> values, string key) =>
            values.TryGetValue(key, out var value) && value.Length > 0
                ? value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(Uri.UnescapeDataString).ToArray()
                : [];
        fields.TryGetValue("receipt_id", out var receipt);
        fields.TryGetValue("result_path", out var path);
        return new PreTesterEvidenceEntry(
            outcome, sha, receipt ?? "none", Values(fields, "selections"),
            Values(fields, "not_run"), path == "none" ? null : Uri.UnescapeDataString(path ?? string.Empty),
            Values(fields, "failing_tests"),
            DiffSelections: fields.ContainsKey("diff_selections") ? Values(fields, "diff_selections") : null,
            DeclaredSelections: fields.ContainsKey("declared_selections") ? Values(fields, "declared_selections") : null);
    }

    public static PreTesterEvidenceEntry? Latest(Goal goal, TaskId testerTaskId, string? candidateSha)
    {
        if (string.IsNullOrWhiteSpace(candidateSha)) return null;
        foreach (var evt in goal.Timeline.Reverse())
        {
            if (evt.TaskId != testerTaskId ||
                evt.Kind is not (ProgressKind.FindingEvidenceRequestRecorded or ProgressKind.FindingEvidenceRunRecorded)) continue;
            if (PreTesterEvidenceEntryReader.Read(evt) is not { } entry ||
                !string.Equals(entry.CandidateSha, candidateSha, StringComparison.OrdinalIgnoreCase)) continue;
            return entry;
        }
        return null;
    }

    public static IReadOnlyList<string> ForTester(Goal goal, TaskSpec task, string? candidateSha)
    {
        if (task.RequiredRole is not (AgentRole.Tester or AgentRole.Reviewer)) return [];
        var testerId = task.RequiredRole == AgentRole.Tester ? task.Id :
            goal.Tasks.FirstOrDefault(candidate => candidate.RequiredRole == AgentRole.Tester)?.Id;
        if (testerId is null) return [];
        var entry = Latest(goal, testerId, candidateSha);
        if (entry is null || entry.Outcome == "started") return [];
        var rerun = entry.Outcome == "red" ? PreTesterOutOfDiffRerunMarker.Latest(
            goal, testerId, entry.CandidateSha, entry.ReceiptId) : null;
        var rerunLines = rerun is null ? Array.Empty<string>() : new[] { rerun.Verdict == "non-blocking"
            ? $"evidence_nonblocking_failures: {string.Join(',', rerun.FailingTests)}; source_receipt={rerun.SourceReceipt}; " +
              $"rerun_receipt={rerun.RerunReceipt}; failure_history={rerun.HistoryText}. " +
              "These failures are outside the candidate diff, passed a same-candidate rerun, and have failed on other goals; they do not block this candidate."
            : $"evidence_out_of_diff_rerun: rerun_receipt={rerun.RerunReceipt}; rerun={rerun.Rerun}; verdict=blocking" };
        if (task.RequiredRole == AgentRole.Reviewer) return rerunLines;
        var state = entry.Outcome == "green" ? "executed-on-candidate" : entry.Outcome;
        var lines = new List<string>
        {
            $"evidence_index: selection={string.Join(',', entry.Selections)}; verdict={entry.Outcome}; " +
            $"receipt={entry.ReceiptId}; state={state}; candidate_sha={entry.CandidateSha}; " +
            $"provenance=developer-deferred-pre-tester; not_run={string.Join(',', entry.NotRun)}; " +
            $"result_path={entry.ResultPath ?? "none"}"
        };
        if (entry.NotRun.Count > 0) lines.Add($"evidence_not_run: {string.Join(',', entry.NotRun)}");
        if (entry.FailingTests.Count > 10)
            lines.Add($"evidence_failing_tests: total={entry.FailingTests.Count}; " +
                $"first_10={string.Join(',', entry.FailingTests.Take(10))}; result_path={entry.ResultPath ?? "none"}");
        else if (entry.FailingTests.Count > 0)
            lines.Add($"evidence_failing_tests: {string.Join(',', entry.FailingTests)}");
        lines.AddRange(rerunLines);
        return lines;
    }
}
