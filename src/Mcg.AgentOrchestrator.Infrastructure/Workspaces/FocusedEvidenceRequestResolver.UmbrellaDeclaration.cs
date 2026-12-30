using static Mcg.AgentOrchestrator.Infrastructure.AcceptancePolicyShardPlanner;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static partial class FocusedEvidenceRequestResolver
{
    internal static bool HasRegisteredExtractedProjects(AcceptanceGateEngineSettings settings) =>
        settings.MtpInvocations.Any(invocation => IsExtractedInfrastructureProject(NormalizePath(invocation.Project)!));

    internal static bool TryRouteUmbrellaDeclaration(string worktreePath, AcceptanceGateEngineSettings settings,
        string expression, out string project)
    {
        var sourceIndex = new FocusedEvidenceSourceIndex(worktreePath);
        project = string.Empty;
        try
        {
            if (!TryNormalizeFocusedEvidenceFilter(expression, allowMappedProject: false, worktreePath,
                    InfrastructureTestsProject, out var filters, out _, out _, sourceIndex) ||
                filters is not [{ } filter] ||
                !TryExpandExtractedFocusedEvidenceProjects(worktreePath, settings, InfrastructureTestsProject,
                    filter, out var arms, out _, sourceIndex) || arms.Count != 1)
                return false;

            project = arms[0].Project;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
