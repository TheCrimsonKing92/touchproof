using System.Security.Cryptography;
using System.Text;

namespace Mcg.AgentOrchestrator.Core;

internal static class PlannerScopeGrantFormatRevision
{
    private const string Prefix = "Planner scope_grant format revision: ";

    internal static string Identity(TaskId taskId, HumanInputDirective directive)
    {
        var identity = FormattableString.Invariant(
            $"{taskId.Value}\n{directive.AmendmentCriterionIndex}\n{directive.AmendmentProposedText}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    internal static bool TryReturn(AgentOrchestratorKernel kernel, Goal goal, TaskSpec task,
        IReadOnlyDictionary<string, HumanInputDirective> formats)
    {
        // Only the first line is metadata. Proposal text can contain arbitrary lines.
        foreach (var entry in goal.Timeline)
        {
            if (entry.TaskId != task.Id || entry.Kind != ProgressKind.TaskRetried ||
                !entry.Message.StartsWith(Prefix, StringComparison.Ordinal))
                continue;

            var identities = entry.Message[Prefix.Length..].Split('\n', 2)[0];
            if (identities.Split(' ').Any(formats.ContainsKey))
                return false;
        }

        var feedback = new StringBuilder(Prefix).AppendJoin(' ', formats.Keys);
        foreach (var directive in formats.Values)
        {
            feedback.Append("\nCriterion index: ").Append(directive.AmendmentCriterionIndex)
                .Append("\nKind: scope_grant\nOriginal proposed_text: ").Append(directive.AmendmentProposedText)
                .Append('\n').Append(directive.Question);
        }
        kernel.ReturnPlannerFormatRevision(goal, task, feedback.ToString());
        return true;
    }
}
