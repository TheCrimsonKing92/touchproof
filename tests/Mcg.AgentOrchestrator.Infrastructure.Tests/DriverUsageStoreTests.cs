using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class DriverUsageStoreTests
{
    [Fact]
    public void RecollectionPreservesSourceAndRecordProvenanceWithoutDuplicatingRows()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var path = fixture.Workspace.DriverUsageStorePath;
        SqliteDriverUsageStore.Setup(path);
        var store = new SqliteDriverUsageStore(path);
        var at = DateTimeOffset.UnixEpoch;
        var session = new DriverSessionAssociation("context", "driver", DriverSurface.ClaudeCode, "source",
            Path.Combine(fixture.Workspace.RootDirectory, "claude.jsonl"), "alias", new(at, at.AddHours(1)), "parent");
        var observation = new DriverUsageObservation("message", 5, at, TimeSpan.FromMilliseconds(1), "alias", new(12, 3, 4, 2, null));
        var first = new DriverUsageCollection([observation], [], "parent", SourceVersion: "test-version");

        Assert.True(store.Register("register", session));
        Assert.False(store.Register("register", session));
        Assert.True(store.RecordCollection("register", "collect-one", first));
        Assert.False(store.RecordCollection("register", "collect-one", first));
        Assert.True(store.RecordCollection("register", "collect-two", first));

        var reader = SqliteDriverUsageStore.OpenReadOnly(path);
        Assert.Equal(session, reader.ListAssociations()["register"]);
        var saved = Assert.IsType<DriverUsageCollection>(reader.ReadCollection("register"));
        Assert.Equal(observation, Assert.Single(saved.Observations));
        Assert.Equal("parent", saved.ParentSourceSessionId);
        Assert.Equal("test-version", saved.SourceVersion);
        Assert.Throws<InvalidOperationException>(() => reader.RecordCollection("register", "collect-three", first));

        Assert.True(store.Register("other", session with { SourceSessionId = "unrelated" }));
        Assert.True(store.RecordCollection("other", "collect-other", first));
        Assert.Equal("message", Assert.Single(reader.FindSharedRecordKeys("register", ["other"])));

        Assert.True(store.RecordCollection("register", "collect-three", new([], ["source file unavailable"])));
        var changed = Assert.IsType<DriverUsageCollection>(reader.ReadCollection("register"));
        Assert.True(changed.SourceChanged);
        Assert.Equal(observation, Assert.Single(changed.Observations));
    }
}
