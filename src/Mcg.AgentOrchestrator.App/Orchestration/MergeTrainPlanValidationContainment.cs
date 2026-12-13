using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MergeTrainPlanValidationContainment
{
    internal static bool IsDeterministic(Exception exception) => exception is InvalidDataException or FormatException;

    internal static string Contain(
        Exception exception, string workspacePath, IReadOnlyList<MergeTrainMemberBinding> members,
        Func<GoalId, Goal> currentGoal, string mainRevision,
        Action<Goal, IReadOnlyList<string>, string?, string?, IReadOnlyList<AcceptanceCheckAttribution>?, string?> recordFailure,
        Func<GoalId, string, bool> routeFailure)
    {
        var message = GroupedGateDetail.Bound(exception.Message);
        var attributed = new List<string>();
        if (AcceptanceIsolationConflictData.TryRead(exception, out var collection, out var classNames))
        {
            var resolver = new AcceptanceTestSourceResolver.Request(workspacePath);
            var declarations = classNames.ToDictionary(name => name,
                name => ResolveDeclarations(resolver, name), StringComparer.Ordinal);
            foreach (var member in members.DistinctBy(member => member.GoalId))
            {
                var landingPaths = member.LandingPaths.Select(path =>
                    Path.GetRelativePath(workspacePath, Path.GetFullPath(Path.Combine(workspacePath, path)))
                        .Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var matchingClasses = classNames.Where(name => declarations[name].Any(landingPaths.Contains)).ToArray();
                if (matchingClasses.Length == 0) continue;

                var goal = currentGoal(member.GoalId);
                if (goal.Status != GoalStatus.Verified) continue;
                var reason = $"merge train plan validation (isolation-conflict): collection '{collection}', " +
                    $"classes {string.Join(", ", matchingClasses)}: {message}";
                var attributions = matchingClasses.Select(name =>
                    new AcceptanceCheckAttribution(name, AcceptanceFailureOrigin.Introduced, reason)).ToArray();
                recordFailure(goal, matchingClasses, member.CandidateRevision, mainRevision, attributions, null);
                if (!routeFailure(goal.Id, reason))
                    throw new InvalidOperationException("Recorded merge train acceptance failure could not route its Verified member.");
                attributed.Add(goal.Id.Value[..8]);
            }
        }

        var participants = string.Join(',', members.Select(member => member.GoalId.Value[..8]));
        var attribution = attributed.Count > 0 ? $"attributed={string.Join(',', attributed)}"
            : "attributed=none attribution=unavailable";
        return $"manifest fallback: {exception.GetType().Name}: {message} " +
            $"containment=plan-validation goals={participants} {attribution}";
    }

    private static string[] ResolveDeclarations(AcceptanceTestSourceResolver.Request resolver, string className)
    {
        var shortName = className[(className.LastIndexOfAny(['.', '+']) + 1)..];
        return resolver.ResolveIdentity(shortName + ".Conflict")
            .Where(path => resolver.ReadSyntax(path)?.DescendantNodes().OfType<ClassDeclarationSyntax>()
                .Any(declaration => AcceptanceTestClassSourceScanner.NameOf(declaration) == className) == true)
            .ToArray();
    }
}
