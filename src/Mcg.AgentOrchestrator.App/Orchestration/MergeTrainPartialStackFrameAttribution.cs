using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MergeTrainPartialStackFrameAttribution
{
    internal const string Source = "stack-frame-partial";

    internal sealed record Result(MergeTrainMemberBinding? Member, IReadOnlyList<string> Owned,
        IReadOnlyList<string> Unexplained, IReadOnlyList<AcceptanceTrxFailure> RoutedFailures);

    internal static Result TryAttribute(MergeTrainReceipt receipt, string workspacePath,
        IReadOnlyList<MergeTrainMemberBinding> members)
    {
        var failures = MergeTrainRedAttribution.ReadFatalFailures(receipt.GateTestResultPaths);
        var history = MergeTrainStackFrameAttribution.LineHistory.TryCreate(
            workspacePath, receipt.Identity.ObservedMainRevision, members);
        var owners = new HashSet<GoalId>();
        MergeTrainMemberBinding? owner = null;
        var owned = new List<AcceptanceTrxFailure>();
        var unexplained = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var failure in failures)
        {
            var member = history?.ResolveFrame(failure.StackTrace, out _, topFrameOnly: true);
            if (member is null)
            {
                unexplained.Add(failure.TestName ?? "");
                continue;
            }
            owners.Add(member.GoalId);
            owner = member;
            owned.Add(failure);
        }

        var ownedIdentities = owned.Select(failure => failure.TestName ?? "")
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (owners.Count != 1)
            return new(null, ownedIdentities, unexplained.ToArray(), []);

        var routedFailures = owned.Where(failure => !string.IsNullOrWhiteSpace(failure.TestName))
            .DistinctBy(failure => failure.TestName, StringComparer.Ordinal)
            .OrderBy(failure => failure.TestName, StringComparer.Ordinal)
            .Select(failure => failure with
            {
                Message = MergeTrainAttributedFailure.BoundMessage(failure.Message),
                StackTrace = null
            }).ToArray();
        if (routedFailures.Length == 0) return new(null, ownedIdentities, unexplained.ToArray(), []);
        routedFailures[0] = routedFailures[0] with
        {
            Message = routedFailures[0].Message + $"\nattribution={Source} owned={JsonSerializer.Serialize(ownedIdentities)} " +
                $"unexplained={JsonSerializer.Serialize(unexplained)}"
        };
        return new(owner, ownedIdentities, unexplained.ToArray(), routedFailures);
    }
}
