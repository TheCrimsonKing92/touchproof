using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Providers;

internal static class FirstRunAgentRoster
{
    internal sealed record Discovery(ProviderConnectionObservation Codex, ProviderConnectionObservation Claude, string? Failure)
    {
        internal async Task SaveObservationsAsync(IProviderConnectionEvidenceStore store)
        {
            await store.SaveProviderConnectionObservationAsync("codex-cli", Codex);
            await store.SaveProviderConnectionObservationAsync("claude-cli", Claude);
        }
    }

    internal static async Task<Discovery?> EnsureAsync(
        string path, bool execution, WorkerProfileCatalog profiles, ProviderConnectionStatusAdapters adapters,
        AgentCatalog? llamaCpp)
    {
        if (!execution || File.Exists(path)) return null;

        var codexCheck = adapters.CheckAsync(profiles.GetRequired("codex-cli"));
        var claudeCheck = adapters.CheckAsync(profiles.GetRequired("claude-cli"));
        await Task.WhenAll(codexCheck, claudeCheck);
        var codex = await codexCheck;
        var claude = await claudeCheck;

        var catalog = AgentCatalog.ComposeForAvailableProviders(
            codex.Result == ProviderConnectionResult.SignedIn,
            claude.Result == ProviderConnectionResult.SignedIn, llamaCpp);
        if (catalog.Agents.Count > 0)
        {
            return AgentCatalogStore.TryCreateNew(path, catalog) ? new(codex, claude, null) : null;
        }

        if (File.Exists(path)) return null;
        var codexFix = ProviderUnavailableHold.DescribeFix("codex", ProviderKind.OpenAICodexCli, codex.Result);
        var claudeFix = ProviderUnavailableHold.DescribeFix("claude", ProviderKind.AnthropicClaudeCli, claude.Result);
        return new(codex, claude, $"No worker provider is available.{Environment.NewLine}" +
            $"codex: {codex.Result} — {codexFix}{Environment.NewLine}claude: {claude.Result} — {claudeFix}");
    }
}
