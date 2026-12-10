using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class DeveloperDeferredTestSelectionNormalization
{
    private const string UmbrellaProject = AcceptancePolicyShardPlanner.InfrastructureTestsProject;
    private static readonly string UmbrellaAlias = GoalAcceptanceVerifier.ProjectLabel(UmbrellaProject);

    internal static DeveloperDeferredTestSelection Normalize(
        DeveloperDeferredTestSelection declaration, AcceptanceGateEngineSettings settings,
        bool preserveDiffOwner = false)
    {
        var selected = new List<FindingEvidenceSelection>();
        var notRun = new List<string>(declaration.NotRun);
        var preserveUmbrella = preserveDiffOwner && FocusedEvidenceRequestResolver.HasRegisteredExtractedProjects(settings);
        foreach (var selection in declaration.Selections)
        {
            if (FindingEvidenceRequestNormalization.TryNormalize(
                    new FindingEvidenceRequest([selection]), settings, (_, _) => [],
                    out var normalized, out _, out _, out _))
            {
                // The executor treats the umbrella alias as a request to route across extracted projects.
                selected.AddRange(preserveUmbrella && selection.TestProject == UmbrellaProject
                    ? normalized.Selections.Select(item => item with { TestProject = UmbrellaProject })
                    : normalized.Selections);
            }
            else
                notRun.Add(selection.TestClass);
        }
        return new DeveloperDeferredTestSelection(selected, notRun);
    }

    internal static DeveloperDeferredTestSelection NormalizePreTesterDeclaration(
        DeveloperDeferredTestSelection declaration, AcceptanceGateEngineSettings settings, string worktreePath)
    {
        var normalized = Normalize(declaration, settings);
        if (!FocusedEvidenceRequestResolver.HasRegisteredExtractedProjects(settings)) return normalized;

        var selected = new List<FindingEvidenceSelection>();
        var notRun = normalized.NotRun.ToList();
        foreach (var selection in normalized.Selections)
        {
            if (selection.TestProject != UmbrellaAlias)
                selected.Add(selection);
            else if (FocusedEvidenceRequestResolver.TryRouteUmbrellaDeclaration(worktreePath, settings,
                         selection.TestClass, out var project))
                selected.Add(selection with
                {
                    TestProject = project == UmbrellaProject ? project : GoalAcceptanceVerifier.ProjectLabel(project)
                });
            else
                notRun.Add(selection.TestClass);
        }
        return new(selected, notRun);
    }

    internal static void AddOpenFindingSelections(List<FindingEvidenceSelection> selected,
        Goal goal, AcceptanceGateEngineSettings settings, Func<string, string, IReadOnlyList<string>> resolveSiblingClasses)
    {
        foreach (var finding in goal.Tasks
                     .Where(task => task.RequiredRole is AgentRole.Tester or AgentRole.Reviewer)
                     .SelectMany(task => task.LastVerification?.MergedReviewFindings ?? [])
                     .Where(finding => finding.State == ReviewFindingState.Open && finding.EvidenceRequest is not null))
        {
            foreach (var selection in finding.EvidenceRequest!.Selections)
            {
                if (FindingEvidenceRequestNormalization.TryNormalize(
                        new FindingEvidenceRequest([selection]), settings, resolveSiblingClasses,
                        out var normalized, out _, out _, out _))
                    selected.AddRange(normalized.Selections);
            }
        }
    }
}
