namespace Mcg.AgentOrchestrator.Core;

internal static class TaskBriefBudget
{
    private static readonly HashSet<string> TaskBriefBoundaryMarkerLines = new(StringComparer.Ordinal)
    {
        "<!-- ACCEPTANCE_FAILURE_START -->",
        "<!-- ACCEPTANCE_FAILURE_END -->",
        "<!-- ACCUMULATED_RETRY_FEEDBACK_START -->",
        "<!-- ACCUMULATED_RETRY_FEEDBACK_END -->",
        "<!-- EFFECTIVE_ACCEPTANCE_CRITERIA_CORRECTIONS_START -->",
        "<!-- EFFECTIVE_ACCEPTANCE_CRITERIA_CORRECTIONS_END -->"
    };

    internal static TaskBriefBudgetSelection Apply(
        IReadOnlyList<TaskBriefSegment> segments,
        AgentRole role,
        bool usesFileAccessContext)
    {
        var budget = PromptContextFormatter.TaskBriefCharacterBudget(role, usesFileAccessContext);
        if (!usesFileAccessContext || CountTaskBriefCharacters(segments) <= budget)
        {
            return CreateTaskBriefBudgetSelection(segments, new HashSet<LogicalArtifactIdentity>());
        }

        var collapsedSegments = segments.ToList();
        var collapsedIdentities = new HashSet<LogicalArtifactIdentity>();
        foreach (var index in collapsedSegments
            .Select((segment, index) => new { segment, index })
            .Where(item => item.segment.CollapsedLines is not null)
            .OrderBy(item => item.segment.CollapsePriority)
            .Select(item => item.index))
        {
            var segment = collapsedSegments[index];
            collapsedSegments[index] = segment with
            {
                Lines = segment.CollapsedLines!,
                CollapsedLines = null
            };
            if (segment.TypedProjectionIdentity is { } identity)
            {
                collapsedIdentities.Add(identity);
            }

            if (CountTaskBriefCharacters(collapsedSegments) <= budget)
            {
                break;
            }
        }

        return CreateTaskBriefBudgetSelection(collapsedSegments, collapsedIdentities);
    }

    private static TaskBriefBudgetSelection CreateTaskBriefBudgetSelection(
        IReadOnlyList<TaskBriefSegment> segments,
        IReadOnlySet<LogicalArtifactIdentity> collapsedIdentities) =>
        new(
            segments,
            segments
                .Where(segment => segment.TypedProjectionIdentity is not null)
                .Select(segment => new TaskBriefBudgetDecision(
                    segment.TypedProjectionIdentity.GetValueOrDefault(),
                    collapsedIdentities.Contains(segment.TypedProjectionIdentity.GetValueOrDefault())
                        ? TaskBriefBudgetDisposition.Collapsed
                        : TaskBriefBudgetDisposition.Full))
                .ToArray());

    private static int CountTaskBriefCharacters(
        IReadOnlyList<TaskBriefSegment> segments)
    {
        var characterCount = 0;
        var lineCount = 0;
        foreach (var segment in segments)
        {
            foreach (var line in segment.Lines)
            {
                if (TaskBriefBoundaryMarkerLines.Contains(line))
                {
                    continue;
                }

                characterCount += line.Length;
                lineCount++;
            }
        }

        return characterCount + Math.Max(0, lineCount - 1) * Environment.NewLine.Length;
    }
}
