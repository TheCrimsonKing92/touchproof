using System.Text;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MergeTrainFormationLeftOut
{
    internal const string EventName = "TRAIN_FORMATION";

    internal static void Record(ConductorMergeTrainSelection? selection, IEnumerable<GoalId> eligible,
        IReadOnlyDictionary<GoalId, string> reasons, int tick, Action<string> progress)
    {
        if (selection is null || selection.Members.Count < ConductorMergeTrainSelector.MinimumMembers)
            return;

        var members = selection.Members.Select(member => member.GoalId).ToArray();
        progress(Build(tick, members, eligible, reasons));
    }

    internal static string Build(int tick, IReadOnlyList<GoalId> members, IEnumerable<GoalId> eligible,
        IReadOnlyDictionary<GoalId, string> reasons)
    {
        var line = new StringBuilder($"{EventName} tick={tick} members={string.Join(',', members.Select(id => id.Value))}");
        foreach (var id in eligible.Except(members))
        {
            var reason = reasons.GetValueOrDefault(id, "filtered-before-selection");
            line.Append($" left={id.Value[..8]}:{reason}");
        }
        return line.ToString();
    }
}
