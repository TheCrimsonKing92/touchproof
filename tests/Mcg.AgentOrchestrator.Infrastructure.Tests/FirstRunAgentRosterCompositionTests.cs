using Mcg.AgentOrchestrator.App.Providers;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test owns its roster directory and fakes all provider and network calls.
public sealed class FirstRunAgentRosterCompositionTests : IDisposable
{
    private readonly string _root = SharedTestSupport.CreateTempDirectory();
    private string RosterPath => Path.Combine(_root, "agents.json");

    [Fact]
    public async Task CodexMissingClaudeSignedIn_WritesAnthropicSeatForEveryDefaultRoleAndNoOpenAiSeat()
    {
        var probe = new StatusProbe(codexInstalled: false, claudeSignedIn: true);

        await DiscoverAsync(probe);

        var roster = ReadRoster();
        Assert.Equal(AgentCatalog.Default().Agents.Select(agent => agent.Role), roster.Select(agent => agent.Role));
        AssertRoster(roster, AgentCatalog.AnthropicDefault().Agents);
        Assert.Equal(new[] { "codex", "claude" }, probe.Located);
        Assert.Equal("claude", Assert.Single(probe.Invoked));
    }

    [Fact]
    public async Task BothSignedIn_WritesOpenAiSeatsFirstThenAvailableAnthropicAlternates()
    {
        var probe = new StatusProbe(codexInstalled: true, claudeSignedIn: true);

        await DiscoverAsync(probe);

        AssertRoster(ReadRoster(), AgentCatalog.Default().Agents.Concat(AgentCatalog.AnthropicDefault().Agents));
        Assert.Equal(new[] { "codex", "claude" }, probe.Invoked);
    }

    [Fact]
    public async Task ExistingRoster_SecondStartMakesZeroStatusAdapterCalls()
    {
        await DiscoverAsync(new StatusProbe(codexInstalled: false, claudeSignedIn: true));
        var saved = File.ReadAllBytes(RosterPath);
        var secondStart = new StatusProbe(codexInstalled: true, claudeSignedIn: false);

        var discovery = await FirstRunAgentRoster.EnsureAsync(RosterPath, true, WorkerProfileCatalog.Default(),
            secondStart.CreateAdapter(), AgentCatalog.LlamaCppDefault());

        Assert.Null(discovery);
        Assert.Empty(secondStart.Located);
        Assert.Empty(secondStart.Invoked);
        Assert.Equal(saved, File.ReadAllBytes(RosterPath));
        AssertRoster(ReadRoster(), AgentCatalog.AnthropicDefault().Agents);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReachableLlamaCpp_WritesLocalSeatsAfterAnyAnthropicSeats(bool claudeSignedIn)
    {
        var startup = StartupProviderComposition.Create(true,
            probe: url => url == "http://llama.fixture:2/v1/models",
            ollamaBaseUrl: "http://ollama.fixture:1", llamaBaseUrl: "http://llama.fixture:2");
        var probe = new StatusProbe(codexInstalled: false, claudeSignedIn: claudeSignedIn);

        await DiscoverAsync(probe, Assert.IsType<AgentCatalog>(startup.AgentFallback));

        var expected = (claudeSignedIn ? AgentCatalog.AnthropicDefault().Agents : [])
            .Concat(AgentCatalog.LlamaCppDefault().Agents);
        AssertRoster(ReadRoster(), expected);
    }

    [Fact]
    public async Task NoProviderAvailable_ReturnsBothFixesWithoutWritingRoster()
    {
        var probe = new StatusProbe(codexInstalled: false, claudeSignedIn: false);

        var discovery = await FirstRunAgentRoster.EnsureAsync(RosterPath, true, WorkerProfileCatalog.Default(),
            probe.CreateAdapter(), null);

        var failure = Assert.IsType<FirstRunAgentRoster.Discovery>(discovery).Failure;
        Assert.NotNull(failure);
        Assert.Contains("codex: ToolMissing", failure);
        Assert.Contains("install the codex CLI", failure);
        Assert.Contains("codex login", failure);
        Assert.Contains("claude: SignedOut", failure);
        Assert.Contains("claude auth login", failure);
        Assert.False(File.Exists(RosterPath));
    }

    [Fact]
    public async Task QueryOnly_SkipsDiscoveryAndRosterWrite()
    {
        var probe = new StatusProbe(codexInstalled: true, claudeSignedIn: true);

        var discovery = await FirstRunAgentRoster.EnsureAsync(RosterPath, false, WorkerProfileCatalog.Default(),
            probe.CreateAdapter(), null);

        Assert.Null(discovery);
        Assert.Empty(probe.Located);
        Assert.Empty(probe.Invoked);
        Assert.False(File.Exists(RosterPath));
    }

    private async Task DiscoverAsync(StatusProbe probe, AgentCatalog? llamaCpp = null)
    {
        Assert.False(File.Exists(RosterPath));
        var discovery = await FirstRunAgentRoster.EnsureAsync(RosterPath, true, WorkerProfileCatalog.Default(),
            probe.CreateAdapter(), llamaCpp);
        Assert.Null(Assert.IsType<FirstRunAgentRoster.Discovery>(discovery).Failure);
    }

    private IReadOnlyList<AgentDefinition> ReadRoster()
    {
        Assert.True(File.Exists(RosterPath));
        return AgentCatalogStore.Load(RosterPath).Agents;
    }

    private static void AssertRoster(IReadOnlyList<AgentDefinition> actual, IEnumerable<AgentDefinition> expected)
    {
        Assert.Equal(expected.Select(Seat), actual.Select(Seat));
        Assert.All(actual, agent => Assert.Equal(AgentStatus.Available, agent.Status));

        static (AgentId Id, AgentRole Role, string Provider, string? Profile) Seat(AgentDefinition agent) =>
            (agent.Id, agent.Role, agent.Model.ProviderName, agent.Subscription?.WorkerProfileName);
    }

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(_root);

    private sealed class StatusProbe(bool codexInstalled, bool claudeSignedIn)
    {
        internal List<string> Located { get; } = [];
        internal List<string> Invoked { get; } = [];

        internal ProviderConnectionStatusAdapters CreateAdapter() => new("fixture", (request, _) =>
        {
            Invoked.Add(request.FileName);
            return Task.FromResult(request.FileName == "codex"
                ? new WorkerProcessRunResult(0, "Logged in using ChatGPT", "")
                : claudeSignedIn
                    ? new WorkerProcessRunResult(0, """{"loggedIn":true,"authMethod":"claude.ai"}""", "")
                    : new WorkerProcessRunResult(1, """{"loggedIn":false}""", ""));
        }, executable =>
        {
            Located.Add(executable);
            return executable == "codex" && !codexInstalled ? null : executable;
        });
    }
}
