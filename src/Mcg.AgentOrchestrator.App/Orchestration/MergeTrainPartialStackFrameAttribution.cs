using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MergeTrainPartialStackFrameAttribution
{
    internal const string Source = "stack-frame-partial";

    internal sealed record Result(MergeTrainMemberBinding? Member, IReadOnlyList<string> Owned,
        IReadOnlyList<string> Unexplained, IReadOnlyList<AcceptanceTrxFailure> RoutedFailures,
        IReadOnlyList<string> Reached)
    {
        internal string RecheckSource => Reached.Count == Owned.Count ? "reach" : "stack-frame";
    }

    internal static Result TryAttribute(MergeTrainReceipt receipt, string workspacePath,
        IReadOnlyList<MergeTrainMemberBinding> members)
    {
        var failures = MergeTrainRedAttribution.ReadFatalFailures(receipt.GateTestResultPaths);
        var history = MergeTrainStackFrameAttribution.LineHistory.TryCreate(
            workspacePath, receipt.Identity.ObservedMainRevision, members);
        var owners = new HashSet<GoalId>();
        var classReach = new Dictionary<string, (MergeTrainMemberBinding? Member, string? Evidence, bool Ambiguous)>(StringComparer.Ordinal);
        MergeTrainMemberBinding? owner = null;
        var owned = new List<(AcceptanceTrxFailure Failure, string Subject, bool ByReach)>();
        var unexplained = new SortedSet<string>(StringComparer.Ordinal);
        var ambiguous = false;
        foreach (var failure in failures)
        {
            string? frameKey = null;
            var member = history?.ResolveFrame(failure.StackTrace, out frameKey, topFrameOnly: true);
            if (member is not null)
            {
                owned.Add((failure, $"stack-frame:{frameKey}", false));
            }
            else if (AcceptanceTestSourceResolver.ExtractClassName(failure.TestName ?? "") is { } className)
            {
                if (!classReach.TryGetValue(className, out var reach))
                    classReach.Add(className, reach = ResolveClassReach(workspacePath, className, members));
                ambiguous |= reach.Ambiguous;
                member = reach.Member;
                if (member is not null)
                    owned.Add((failure, $"reach:{reach.Evidence}", true));
            }
            if (member is null)
            {
                unexplained.Add(failure.TestName ?? "");
                continue;
            }
            owners.Add(member.GoalId);
            owner = member;
        }

        // Keep the frame subject when a second result for the same identity has only reach evidence.
        var ownedByIdentity = owned.OrderBy(item => item.ByReach)
            .DistinctBy(item => item.Failure.TestName ?? "", StringComparer.Ordinal)
            .OrderBy(item => item.Failure.TestName ?? "", StringComparer.Ordinal).ToArray();
        var ownedIdentities = ownedByIdentity.Select(item => item.Failure.TestName ?? "").ToArray();
        var reached = ownedByIdentity.Where(item => item.ByReach).Select(item => item.Failure.TestName ?? "").ToArray();
        var unexplainedIdentities = unexplained.ToArray();
        if (ambiguous || owners.Count != 1)
            return new(null, ownedIdentities, unexplainedIdentities, [], reached);

        var routedFailures = ownedByIdentity.Where(item => !string.IsNullOrWhiteSpace(item.Failure.TestName))
            .Select(item => item.Failure with
            {
                Message = $"subject={item.Subject}\n" + MergeTrainAttributedFailure.BoundMessage(item.Failure.Message),
                StackTrace = null
            }).ToArray();
        if (routedFailures.Length == 0) return new(null, ownedIdentities, unexplainedIdentities, [], reached);
        routedFailures[0] = routedFailures[0] with
        {
            Message = routedFailures[0].Message + $"\nattribution={Source} owned={JsonSerializer.Serialize(ownedIdentities)} " +
                $"unexplained={JsonSerializer.Serialize(unexplainedIdentities)} reached={JsonSerializer.Serialize(reached)}"
        };
        return new(owner, ownedIdentities, unexplainedIdentities, routedFailures, reached);
    }

    private static (MergeTrainMemberBinding? Member, string? Evidence, bool Ambiguous) ResolveClassReach(
        string workspacePath, string className, IReadOnlyList<MergeTrainMemberBinding> members)
    {
        MergeTrainClassReachAttribution.FailingClassContext? context;
        try
        {
            context = MergeTrainClassReachAttribution.TryReadFailingClassContext(workspacePath, [className]);
        }
        catch (Exception ex) when (IsReachLookupFailure(ex))
        {
            return default;
        }
        if (context is null) return default;

        MergeTrainMemberBinding? owner = null;
        string? evidence = null;
        var unresolved = false;
        foreach (var member in members)
        {
            IReadOnlyList<string>? evaluated;
            try { evaluated = MergeTrainClassReachAttribution.EvaluateMember(context, member); }
            catch (Exception ex) when (IsReachLookupFailure(ex)) { evaluated = null; }

            if (evaluated is null)
            {
                unresolved = true;
                continue;
            }
            if (evaluated.Count == 0) continue;
            if (owner is not null) return (null, null, true);
            owner = member;
            evidence = evaluated[0];
        }

        // Unresolved evidence only blocks attribution if a member positively reaches this class.
        return owner is not null && unresolved ? (null, null, true) : (owner, evidence, false);
    }

    private static bool IsReachLookupFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;
}
