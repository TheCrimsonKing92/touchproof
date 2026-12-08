using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

/// <summary>Resolves each supported profile at most once in one dispatch pass.</summary>
internal sealed class ProviderAvailabilityResolver(
    IProviderConnectionEvidenceStore store, ProviderConnectionStatusAdapters adapters,
    WorkerProfileCatalog profiles, Func<DateTimeOffset> utcNow)
{
    private static readonly TimeSpan FreshnessWindow = TimeSpan.FromMinutes(10);
    private readonly Dictionary<string, ProviderConnectionObservation> _observations = new(StringComparer.OrdinalIgnoreCase);

    internal static ProviderAvailabilityResolver ForWorkspace(
        OrchestratorWorkspace workspace, WorkerProfileCatalog profiles, Func<DateTimeOffset>? utcNow = null) =>
        new(new SqliteOrchestratorStateRepository(workspace.SqliteStatePath),
            new ProviderConnectionStatusAdapters(workspace.RootDirectory), profiles, utcNow ?? (() => DateTimeOffset.UtcNow));

    internal ProviderUnavailableHold? GetUnavailable(AgentDefinition agent, string? overrideProfileName = null) =>
        GetUnavailableForProfile(overrideProfileName ?? agent.Subscription?.WorkerProfileName,
            overrideProfileName is null ? agent.Model.ProviderName : null);

    internal ProviderUnavailableHold? GetUnavailableForProfile(string? selectedProfile, string? providerName = null)
    {
        if (selectedProfile is null) return null;
        var profileName = LunaLaneNames.NormalizeProfileName(selectedProfile);
        var provider = WorkerProviderCatalog.Default().ResolveProfile(profileName);
        var cli = ProviderConnectionStatusAdapters.StatusCli(provider.Identity.Kind);
        if (cli is null) return null;
        var profile = profiles.Profiles.FirstOrDefault(item => item.Name.Equals(profileName, StringComparison.OrdinalIgnoreCase));
        if (profile is null) return null;
        var source = ProviderConnectionStatusAdapters.ApplicableHostStatusSource(profile, cli);
        if (source == ProviderConnectionSource.None) return null;

        if (!_observations.TryGetValue(profile.Name, out var observation))
        {
            observation = ObserveAsync(profile, source).GetAwaiter().GetResult();
            _observations.Add(profile.Name, observation);
        }

        return observation.Result is ProviderConnectionResult.ToolMissing or ProviderConnectionResult.SignedOut or ProviderConnectionResult.Expired
            ? new(providerName ?? provider.ProviderName,
                profile.Name, observation.Result, observation.ObservedAt,
                ProviderUnavailableHold.DescribeFix(cli, provider.Identity.Kind, observation.Result))
            : null;
    }

    private async Task<ProviderConnectionObservation> ObserveAsync(WorkerProfile profile, ProviderConnectionSource source)
    {
        var observation = await store.ReadHostProviderConnectionObservationAsync(profile.Name, source);
        if (observation?.ObservedAt is { } observedAt && utcNow() - observedAt < FreshnessWindow)
            return observation;

        observation = await adapters.CheckAsync(profile);
        await store.SaveProviderConnectionObservationAsync(profile.Name, observation);
        return observation;
    }
}
