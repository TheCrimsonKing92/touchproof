using System.Text;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MainDriftOverlapNote
{
    internal const string Heading = "Main drift overlaps:";
    internal const int MaxRecords = 40;
    internal const int MaxLength = 6000;
    private const string DispatchedMainMarker = "Dispatched main:";
    private const string DispatchedMainPrefix = DispatchedMainMarker + " ";
    private const string ExceptionPrefix = "Main not integrated:";

    internal static string Render(MainDriftReceipt receipt)
    {
        var total = receipt.Overlaps.Count;
        if (total == 0) return "";

        var note = new StringBuilder(Heading);
        string? previousCommit = null;
        var kept = 0;
        foreach (var overlap in receipt.Overlaps.OrderBy(x => x.MainCommit, StringComparer.Ordinal)
                     .ThenBy(x => x.Identifier, StringComparer.Ordinal)
                     .ThenBy(x => x.GoalPath, StringComparer.Ordinal)
                     .ThenBy(x => x.MainPath, StringComparer.Ordinal).Take(MaxRecords))
        {
            if ((long)overlap.MainCommit.Length + overlap.Identifier.Length + overlap.GoalPath.Length +
                overlap.MainPath.Length > MaxLength) break;

            var commit = Escape(overlap.MainCommit);
            var group = previousCommit == overlap.MainCommit ? "" : $"\nMain commit {commit}";
            var record = $"\nOverlap main commit {commit}: identifier {Escape(overlap.Identifier)}, " +
                $"goal path {Escape(overlap.GoalPath)}, main path {Escape(overlap.MainPath)}";
            if (note.Length + group.Length + record.Length + OmissionLine(total - kept - 1).Length > MaxLength)
                break;

            note.Append(group).Append(record);
            previousCommit = overlap.MainCommit;
            kept++;
        }

        return note.Append(OmissionLine(total - kept)).ToString();
    }

    private static string OmissionLine(int omitted) =>
        omitted == 0 ? "" : FormattableString.Invariant($"\nOmitted {omitted} more overlap records.");

    private static string Escape(string value)
    {
        var escaped = new StringBuilder(value.Length);
        var lastNonWhitespace = value.AsSpan().TrimEnd().Length - 1;
        for (var index = 0; index < value.Length; index++)
        {
            var ch = value[index];
            var replacement = ch switch
            {
                '\\' => "\\\\",
                '\r' => "\\r",
                '\n' => "\\n",
                '\t' => "\\t",
                _ when char.IsControl(ch) || ch is '\u2028' or '\u2029' || index > lastNonWhitespace =>
                    FormattableString.Invariant($"\\u{(int)ch:x4}"),
                _ => null
            };
            if (replacement is null) escaped.Append(ch);
            else escaped.Append(replacement);
        }
        return escaped.ToString();
    }

    internal static string RenderDispatchedMain(string sha)
    {
        if (!PreDispatchIntegrationReceipt.IsCommitSha(sha))
            throw new ArgumentException("Expected a 40-hex commit SHA.", nameof(sha));
        return DispatchedMainPrefix + sha.ToLowerInvariant();
    }

    internal static bool TryReadDispatchedMain(string message, out string sha)
    {
        sha = "";
        if (message.Length != DispatchedMainPrefix.Length + 40 ||
            !message.StartsWith(DispatchedMainPrefix, StringComparison.Ordinal)) return false;

        var value = message[DispatchedMainPrefix.Length..];
        if (!PreDispatchIntegrationReceipt.IsCommitSha(value)) return false;
        sha = value.ToLowerInvariant();
        return true;
    }

    internal static (string? Marker, bool Exempt) ReadDispatchContext(Goal goal, TaskId developerId)
    {
        var timeline = goal.Timeline;
        var exempt = false;
        // Timeline position preserves the durable order even when notes share a timestamp.
        for (var index = timeline.Count - 1; index >= 0; index--)
        {
            var entry = timeline[index];
            if (entry.TaskId != developerId) continue;
            if (entry.Kind == ProgressKind.TaskNote && entry.Message.StartsWith(DispatchedMainMarker, StringComparison.Ordinal))
                return (entry.Message, exempt);

            if (entry.Kind is ProgressKind.TaskNote or ProgressKind.OperatorTaskNote &&
                entry.Message.StartsWith(ExceptionPrefix, StringComparison.Ordinal) &&
                !entry.Message.AsSpan(ExceptionPrefix.Length).Trim().IsEmpty)
                exempt = true;
        }

        return (null, false);
    }
}
