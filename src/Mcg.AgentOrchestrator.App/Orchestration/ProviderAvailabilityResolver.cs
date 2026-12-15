using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

/// <summary>Reuses per-pass preparation evidence and can refresh evidence at launch.</summary>
internal sealed class ProviderAvailabilityResolver(
    IProviderConnectionEvidenceStore store, ProviderConnectionStatusAdapters adapters,
    WorkerProfileCatalog profiles, Func<DateTimeOffset> utcNow)
{
    private static readonly TimeSpan FreshnessWindow = TimeSpan.FromMinutes(10);
    private readonly Dictionary<string, (ProviderConnectionObservation? Latest, ProviderConnectionObservation? Unavailable)> _evidence =
        new(StringComparer.OrdinalIgnoreCase);

    internal static ProviderAvailabilityResolver ForWorkspace(
        OrchestratorWorkspace workspace, WorkerProfileCatalog profiles, Func<DateTimeOffset>? utcNow = null,
        ProviderConnectionStatusAdapters? adapters = null) =>
        new(new SqliteOrchestratorStateRepository(workspace.SqliteStatePath),
            adapters ?? new ProviderConnectionStatusAdapters(workspace.RootDirectory), profiles, utcNow ?? (() => DateTimeOffset.UtcNow));

    internal ProviderUnavailableHold? GetUnavailable(AgentDefinition agent, string? overrideProfileName = null) =>
        GetUnavailableForProfile(overrideProfileName ?? agent.Subscription?.WorkerProfileName,
            overrideProfileName is null ? agent.Model.ProviderName : null);

    internal ProviderUnavailableHold? GetUnavailableForProfile(string? selectedProfile, string? providerName = null) =>
        GetAvailabilityForProfile(selectedProfile, providerName).Hold;

    internal (ProviderUnavailableHold? Hold, bool SignedIn) GetAvailabilityForProfile(
        string? selectedProfile, string? providerName = null) =>
        GetAvailabilityForProfile(selectedProfile, providerName, refreshEvidence: false);

    internal ProviderUnavailableHold? RefreshUnavailableForProfile(string selectedProfile) =>
        GetAvailabilityForProfile(selectedProfile, providerName: null, refreshEvidence: true).Hold;

    private (ProviderUnavailableHold? Hold, bool SignedIn) GetAvailabilityForProfile(
        string? selectedProfile, string? providerName, bool refreshEvidence)
    {
        if (selectedProfile is null) return default;
        var profileName = LunaLaneNames.NormalizeProfileName(selectedProfile);
        var provider = WorkerProviderCatalog.Default().ResolveProfile(profileName);
        var cli = ProviderConnectionStatusAdapters.StatusCli(provider.Identity.Kind);
        if (cli is null) return default;
        var profile = profiles.Profiles.FirstOrDefault(item => item.Name.Equals(profileName, StringComparison.OrdinalIgnoreCase));
        if (profile is null) return default;
        var source = ProviderConnectionStatusAdapters.ApplicableHostStatusSource(profile, cli);
        if (source == ProviderConnectionSource.None) return default;

        if (!_evidence.TryGetValue(profile.Name, out var evidence) || refreshEvidence)
        {
            evidence = ObserveAsync(profile, source).GetAwaiter().GetResult();
            _evidence[profile.Name] = evidence;
        }

        ProviderUnavailableHold? hold = evidence.Unavailable is { } observation
            ? new(providerName ?? provider.ProviderName,
                profile.Name, observation.Result, observation.ObservedAt,
                ProviderUnavailableHold.DescribeFix(cli, provider.Identity.Kind, observation.Result))
            : null;
        return (hold, evidence.Latest?.Result == ProviderConnectionResult.SignedIn);
    }

    private async Task<(ProviderConnectionObservation? Latest, ProviderConnectionObservation? Unavailable)> ObserveAsync(
        WorkerProfile profile, ProviderConnectionSource source)
    {
        var evidence = await store.ReadHostProviderDispatchEvidenceAsync(profile.Name, source);
        if (evidence.Latest?.ObservedAt is { } observedAt && utcNow() - observedAt < FreshnessWindow)
            return evidence;

        var observation = await adapters.CheckAsync(profile);
        await store.SaveProviderConnectionObservationAsync(profile.Name, observation);
        return await store.ReadHostProviderDispatchEvidenceAsync(profile.Name, source);
    }
}
