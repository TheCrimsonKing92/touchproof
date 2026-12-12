using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class WorkerContextHelpers
{
    internal static IReadOnlyList<MandatoryContextFileDescriptor>? BuildMandatoryContextFiles(
        TaskDispatchRecord dispatch, AgentRole role) =>
        dispatch.ContextPackageReceipt?.Sections
            .Where(section => section.DeliveryMode == ContextDeliveryMode.MandatoryFile)
            .Select(section => new MandatoryContextFileDescriptor(
                section.LogicalIdentity,
                section.MandatoryRelativePath ?? string.Empty,
                section.ContentHash,
                section.ContractVersion,
                role,
                section.RoleVisibility))
            .ToArray();

    private static readonly HashSet<string> TypedContextPackageModelAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        AgentCatalog.OpenAiSolSubscriptionModelAlias,
        AgentCatalog.OpenAiTerraSubscriptionModelAlias,
        AgentCatalog.OpenAiGpt6SolSubscriptionModelAlias,
        AgentCatalog.OpenAiGpt61SolSubscriptionModelAlias,
        AgentCatalog.OpenAiGpt62SolSubscriptionModelAlias,
        AgentCatalog.OpenAiGpt61TerraSubscriptionModelAlias,
        AgentCatalog.OpenAiGpt6LunaSubscriptionModelAlias,
        AgentCatalog.OpenAiGpt6AstraSubscriptionModelAlias,
        AgentCatalog.OpenAiGpt62AstraSubscriptionModelAlias,
        AgentCatalog.OpenAiGpt63AstraSubscriptionModelAlias
    };

    public static string TrimArtifactBlock(string value, int maxChars)
    {
        var trimmed = value.Trim();
        if (trimmed.Length <= maxChars)
        {
            return trimmed;
        }

        return trimmed[..maxChars] +
            Environment.NewLine +
            $"...[truncated {trimmed.Length - maxChars} chars for context artifact budget]...";
    }

    public static string TrimArtifactBlock(string value, int maxChars, bool preserveCompleteArtifact) =>
        preserveCompleteArtifact ? value : TrimArtifactBlock(value, maxChars);

    internal static bool UsesTypedContextPackage(AgentRole role, string? providerName, string? modelName) => role is
        AgentRole.Researcher or
        AgentRole.Planner or
        AgentRole.Developer or
        AgentRole.Tester or
        AgentRole.Reviewer &&
        string.Equals(providerName, "OpenAI", StringComparison.OrdinalIgnoreCase) &&
        modelName is not null &&
        TypedContextPackageModelAliases.Contains(modelName);
}
