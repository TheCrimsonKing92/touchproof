using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

/// <summary>Resolves each supported profile at most once in one dispatch pass.</summary>
internal sealed class ProviderAvailabilityResolver(
    IProviderConnectionEvidenceStore store, ProviderConnectionStatusAdapters adapters,
    WorkerProfileCatalog profiles, Func<DateTimeOffset> utcNow)
{
    private static readonly TimeSpan FreshnessWindow = TimeSpan.FromMinutes(10);
    private readonly Dictionary<string, ProviderConnectionObservation?> _unavailable = new(StringComparer.OrdinalIgnoreCase);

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

        if (!_unavailable.TryGetValue(profile.Name, out var observation))
        {
            observation = ObserveUnavailableAsync(profile, source).GetAwaiter().GetResult();
            _unavailable.Add(profile.Name, observation);
        }

        return observation is not null
            ? new(providerName ?? provider.ProviderName,
                profile.Name, observation.Result, observation.ObservedAt,
                ProviderUnavailableHold.DescribeFix(cli, provider.Identity.Kind, observation.Result))
            : null;
    }

    private async Task<ProviderConnectionObservation?> ObserveUnavailableAsync(WorkerProfile profile, ProviderConnectionSource source)
    {
        var evidence = await store.ReadHostProviderDispatchEvidenceAsync(profile.Name, source);
        if (evidence.Latest?.ObservedAt is { } observedAt && utcNow() - observedAt < FreshnessWindow)
            return evidence.Unavailable;

        var observation = await adapters.CheckAsync(profile);
        await store.SaveProviderConnectionObservationAsync(profile.Name, observation);
        return (await store.ReadHostProviderDispatchEvidenceAsync(profile.Name, source)).Unavailable;
    }
}
