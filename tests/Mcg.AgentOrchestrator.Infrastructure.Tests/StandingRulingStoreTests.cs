using System.Text.Json;
using System.Text.Json.Serialization;
using Mcg.AgentOrchestrator.App.Orchestration;

// Parallel-safe: each test owns its files and supplies its own clock.
public sealed class StandingRulingStoreTests : IDisposable
{
    private static readonly DateTimeOffset RecordedAt = new(2026, 10, 1, 2, 3, 4, TimeSpan.FromHours(-5));
    private static readonly DateTimeOffset ChangedAt = RecordedAt.AddDays(1);
    private readonly string _root = Directory.CreateTempSubdirectory("standing-rulings-").FullName;

    private string FilePath => Path.Combine(_root, "standing-rulings.json");
    private StandingRulingStore OpenStore() => new(FilePath, () => ChangedAt);

    [Fact]
    public async Task RecordedRuling_RoundTripsEveryField()
    {
        var ruling = CreateRuling("ruling-1");
        var result = await OpenStore().RecordAsync(ruling);
        Assert.True(result.Succeeded, result.Failure);

        var stored = Assert.Single(await OpenStore().ListAllAsync());
        Assert.Equal(ruling.Scope.ForkKinds, stored.Scope.ForkKinds);
        Assert.Equal(ruling.Scope.TopicKeys, stored.Scope.TopicKeys);
        Assert.Equal(ruling.Scope.Description, stored.Scope.Description);
        Assert.Equal(ruling, stored with { Scope = ruling.Scope });
        Assert.True(ruling.RecordedAt.EqualsExact(stored.RecordedAt));
    }

    [Fact]
    public async Task SupersededAndRetiredRulings_KeepHistoryAndAreExcluded()
    {
        var store = OpenStore();
        var original = CreateRuling("original");
        var replacement = CreateRuling("replacement");
        var retired = CreateRuling("retired");
        await RecordAsync(store, original, replacement, retired);
        var supersession = await store.SupersedeAsync(original.Id, replacement.Id, "Use the replacement.");
        Assert.True(supersession.Succeeded, supersession.Failure);
        var retirement = await store.RetireAsync(retired.Id, "The policy expired.");
        Assert.True(retirement.Succeeded, retirement.Failure);

        var all = (await OpenStore().ListAllAsync()).ToDictionary(ruling => ruling.Id);
        Assert.Equal(3, all.Count);
        var superseded = all[original.Id];
        Assert.Equal(original with
        {
            Status = StandingRulingStatus.Superseded,
            StatusReason = "Use the replacement.",
            SupersededById = replacement.Id,
            StatusChangedAt = ChangedAt
        }, superseded with { Scope = original.Scope });
        var retiredEntry = all[retired.Id];
        Assert.Equal(retired with
        {
            Status = StandingRulingStatus.Retired,
            StatusReason = "The policy expired.",
            StatusChangedAt = ChangedAt
        }, retiredEntry with { Scope = retired.Scope });

        Assert.Equal(replacement.Id,
            Assert.Single(await OpenStore().FindCoveringAsync("runtime", "cache-key", "Which key?")).Id);
    }

    [Fact]
    public async Task Matching_RequiresLiteralPatternAndMatchingScope()
    {
        var store = OpenStore();
        await RecordAsync(store,
            CreateRuling("topic") with { QuestionPattern = " CACHE-key " },
            CreateRuling("question") with { QuestionPattern = "  WHICH\t\tKEY? " },
            CreateRuling("wrong-kind") with { Scope = new(["ownership"], ["cache-key"], "Cache identity") },
            CreateRuling("wrong-topic") with { Scope = new(["runtime"], ["other"], "Cache identity") },
            CreateRuling("fork-kind-pattern") with { QuestionPattern = "runtime" },
            CreateRuling("wildcard-pattern") with { QuestionPattern = "Which *" },
            CreateRuling("blank-pattern") with { QuestionPattern = "  " });

        var matches = await store.FindCoveringAsync("RUNTIME", "Cache-Key", "Which  key?");
        Assert.Equal(new[] { "question", "topic" }, matches.Select(ruling => ruling.Id));
        Assert.Empty(await store.FindCoveringAsync("ownership", "cache-key", "Unrelated question"));
        Assert.Empty(await store.FindCoveringAsync("runtime", "different", "Which key?"));
    }

    [Theory]
    [InlineData(null, "cache-key", "Which key?")]
    [InlineData("runtime", null, "Which key?")]
    [InlineData("runtime", "cache-key", "  ")]
    public async Task Matching_IncompleteForkDoesNotMatchUnrestrictedTopicScope(
        string? forkKind, string? topic, string? question)
    {
        var store = OpenStore();
        await RecordAsync(store,
            CreateRuling("question") with { Scope = new(["runtime"], null, "Cache identity") });

        Assert.Empty(await store.FindCoveringAsync(forkKind, topic, question));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{broken")]
    [InlineData("null")]
    public async Task MissingEmptyOrMalformedFile_YieldsNoRulings(string? contents)
    {
        if (contents is not null)
            await File.WriteAllTextAsync(FilePath, contents);

        var store = OpenStore();
        Assert.Empty(await store.ListAllAsync());
        Assert.Empty(await store.FindCoveringAsync("runtime", "cache-key", "Which key?"));
    }

    [Fact]
    public async Task InvalidScope_RejectsTheWholeDocument()
    {
        var valid = CreateRuling("valid");
        var invalid = CreateRuling("invalid") with { Scope = new([], null, "Missing fork kinds") };
        var jsonOptions = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
        await File.WriteAllTextAsync(FilePath, JsonSerializer.Serialize(new[] { valid, invalid }, jsonOptions));

        var store = OpenStore();
        Assert.Empty(await store.ListAllAsync());
        Assert.Empty(await store.FindCoveringAsync("runtime", "cache-key", "Which key?"));
    }

    [Fact]
    public async Task RecordOnMalformedFile_ReportsFailureAndLeavesBytesUnchanged()
    {
        await File.WriteAllTextAsync(FilePath, "[{\"incomplete\"");
        var original = await File.ReadAllBytesAsync(FilePath);

        var result = await OpenStore().RecordAsync(CreateRuling("new"));

        Assert.False(result.Succeeded);
        Assert.False(string.IsNullOrWhiteSpace(result.Failure));
        Assert.Equal(original, await File.ReadAllBytesAsync(FilePath));
    }

    [Fact]
    public async Task RecordDuplicateId_RejectsItWithoutChangingStoredData()
    {
        var store = OpenStore();
        var ruling = CreateRuling("kept");
        await RecordAsync(store, ruling);
        var original = await File.ReadAllBytesAsync(FilePath);

        var result = await store.RecordAsync(ruling with { Decision = "Different decision." });

        Assert.False(result.Succeeded);
        Assert.Contains("already exists", result.Failure);
        Assert.Equal(original, await File.ReadAllBytesAsync(FilePath));
    }

    [Theory]
    [InlineData("original", "reason")]
    [InlineData("missing", "reason")]
    [InlineData("retired", "reason")]
    [InlineData("active", "  ")]
    public async Task Supersede_RequiresReasonAndDistinctExistingActiveReplacement(string replacement, string reason)
    {
        var store = OpenStore();
        await RecordAsync(store, CreateRuling("original"), CreateRuling("retired"), CreateRuling("active"));
        var retirement = await store.RetireAsync("retired", "Expired");
        Assert.True(retirement.Succeeded, retirement.Failure);
        var original = await File.ReadAllBytesAsync(FilePath);

        var result = await store.SupersedeAsync("original", replacement, reason);

        Assert.False(result.Succeeded);
        Assert.False(string.IsNullOrWhiteSpace(result.Failure));
        Assert.Equal(original, await File.ReadAllBytesAsync(FilePath));
    }

    private static StandingRuling CreateRuling(string id) => new(
        id, "Which key?", "Use file identity. Retain the normalized path for display.",
        new(["runtime"], ["cache-key"], "In-process caches"), "answer-1", "goal-1", "owner-1", RecordedAt);

    private static async Task RecordAsync(StandingRulingStore store, params StandingRuling[] rulings)
    {
        foreach (var ruling in rulings)
        {
            var result = await store.RecordAsync(ruling);
            Assert.True(result.Succeeded, result.Failure);
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
