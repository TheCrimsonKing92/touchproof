using Mcg.AgentOrchestrator.Core;
using AcceptanceManifestCheck = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;
using FocusedEvidencePlannedCheck = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.FocusedEvidencePlannedCheck;
using FocusedEvidenceTokenKind = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.FocusedEvidenceTokenKind;
using static Mcg.AgentOrchestrator.Infrastructure.AcceptancePolicyShardPlanner;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class FocusedEvidenceManifestChecks(AcceptanceGateEngineSettings engineSettings, string worktreePath,
    IClassDurationHistory maxima)
{
    private readonly HashSet<string> _ambiguousProjectLabels = DeclaredTestProjectInventory
        .DeclaredProjects(engineSettings, engineSettings?.DeclaredDotnetTestChecks)
        .GroupBy(GoalAcceptanceVerifier.ProjectLabel, StringComparer.OrdinalIgnoreCase)
        .Where(group => group.Count() > 1)
        .Select(group => group.Key)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private readonly Lazy<(AcceptanceTestLane Lane, Func<string, bool> Matches)[]> _infrastructureLanes = new(() =>
        AcceptanceInfrastructureLaneResolver.ResolveExecution(engineSettings, worktreePath).Lanes
            .Select(lane => (lane, AcceptanceLaneMembership.CreateClassMatcher(lane))).ToArray());

    internal static string FocusedTestCheckName(string projectLabel, string filter) =>
        $"reviewer focused evidence: {projectLabel} {filter}";

    internal AcceptanceManifestCheck Create(
        FocusedEvidencePlannedCheck item,
        IReadOnlyList<FocusedEvidenceMatchedClassSelection> matchedClasses,
        int targetCount)
    {
        var usesDeclaredVstestCheck = VstestFocusedEvidenceCheckShape.TryResolve(
            item.Project, engineSettings, out var declaringCheck);
        var label = GoalAcceptanceVerifier.ProjectLabel(item.Project);
        var focusedLabel = _ambiguousProjectLabels.Contains(label) ? item.Project : label;
        var runner = usesDeclaredVstestCheck ? "vstest" : GoalAcceptanceVerifier.ResolveDotnetTestRunner(worktreePath, item.Project);
        var filter = item.Filter is { } selection && runner == "vstest" &&
            selection.Tokens.Any(token => token.ResolvedMethodOwner is not null)
                ? FocusedEvidenceRequestResolver.CanonicalLaunchFilter(selection.Tokens, useVstestMethodSyntax: true)
                : item.Filter?.CanonicalText;
        return new AcceptanceManifestCheck
        {
            Name = item.Filter is null
                ? $"reviewer mapped project evidence: {label}"
                : FocusedTestCheckName(focusedLabel, item.Filter.CanonicalText),
            Type = "dotnet-test",
            Runner = runner,
            Project = item.Project,
            Arguments = usesDeclaredVstestCheck
                ? VstestFocusedEvidenceCheckShape.Arguments(declaringCheck, filter)
                : filter is null
                ? ["--verbosity", "minimal"]
                : ["--verbosity", "minimal", "--filter", filter],
            FocusedEvidenceTokens = item.Filter?.Tokens ?? [],
            FocusedEvidenceSelections = item.SelectionFilters
                .Select(filter => filter.Tokens)
                .ToArray(),
            IsFocusedEvidenceSelection = item.Filter is not null,
            FocusedEvidenceMatchedClasses = matchedClasses,
            EstimatedSerialSeconds = ResolveManifestEstimate(item, matchedClasses),
            TimeoutMinutes = usesDeclaredVstestCheck
                ? declaringCheck.TimeoutMinutes
                : ResolveTimeoutMinutes(item, matchedClasses, targetCount, maxima)
        };
    }

    internal static int? DefaultTimeoutMinutes(int targetCount) =>
        targetCount <= GoalAcceptanceVerifier.FocusedEvidenceShortTimeoutTargetLimit ? 10 : null;

    private static int? ResolveTimeoutMinutes(FocusedEvidencePlannedCheck item,
        IReadOnlyList<FocusedEvidenceMatchedClassSelection> matchedClasses, int targetCount, IClassDurationHistory maxima)
    {
        var fallback = DefaultTimeoutMinutes(targetCount);
        if (item.Filter is null || !ProjectMatches(item.Project, InfrastructureTestsProject) ||
            item.Filter.Tokens.Any(token => token.Kind is not (FocusedEvidenceTokenKind.Class or FocusedEvidenceTokenKind.Method)))
            return fallback;

        var seconds = 0d;
        foreach (var name in SelectedClasses(item, matchedClasses))
        {
            if (maxima.PredictSeconds("Infrastructure.Tests:" + name) is not { } maximum) return fallback;
            seconds += maximum;
        }

        var minutes = Math.Ceiling(1.5 * seconds / 60);
        return minutes is > 10 and <= int.MaxValue ? (int)minutes : fallback;
    }

    private static IEnumerable<string> SelectedClasses(FocusedEvidencePlannedCheck item,
        IReadOnlyList<FocusedEvidenceMatchedClassSelection> matchedClasses) =>
        item.Filter!.Tokens
            .Where(token => token.Kind is FocusedEvidenceTokenKind.Class or FocusedEvidenceTokenKind.Method)
            .SelectMany(token => matchedClasses.FirstOrDefault(match => match.CanonicalToken == token.CanonicalToken)?.ClassNames
                ?? [token.ContainingClass])
            .Distinct(StringComparer.Ordinal);

    private double ResolveManifestEstimate(FocusedEvidencePlannedCheck item,
        IReadOnlyList<FocusedEvidenceMatchedClassSelection> matchedClasses)
    {
        var projectEstimate = CheckDeclaredTestProjects.TryFindDeclaringCheck(
            item.Project, engineSettings.DeclaredDotnetTestChecks, out var declared) ? declared.EstimatedSerialSeconds : 0;
        if (item.Filter is null || !ProjectMatches(item.Project, InfrastructureTestsProject)) return projectEstimate;

        var selectedLanes = new HashSet<AcceptanceTestLane>();
        foreach (var name in SelectedClasses(item, matchedClasses))
        {
            var lanes = _infrastructureLanes.Value.Where(lane => lane.Matches(name)).Select(lane => lane.Lane).ToArray();
            if (lanes.Length == 0 || lanes.Any(lane => lane.EstimatedSerialSeconds == 0)) return projectEstimate;
            selectedLanes.UnionWith(lanes);
        }

        return selectedLanes.Count == 0 ? projectEstimate : selectedLanes.Sum(lane => lane.EstimatedSerialSeconds);
    }
}
