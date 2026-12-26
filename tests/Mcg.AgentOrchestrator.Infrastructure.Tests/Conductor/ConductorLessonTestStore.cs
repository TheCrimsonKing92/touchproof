using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

internal sealed class ConductorLessonTestStore : IDisposable
{
    private readonly string _directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
        "conductor-lesson-tests-" + Guid.NewGuid().ToString("N"));
    internal string Path => System.IO.Path.Combine(_directory, SqliteOperatorLessonStore.DatabaseFileName);

    internal ConductorLessonTestStore() => Directory.CreateDirectory(_directory);

    internal void Add(string id, IReadOnlyList<string> tags, int minute = 0,
        string situation = "When the case appears", string rule = "Inspect the receipt", bool retire = false)
    {
        var store = new SqliteOperatorLessonStore(Path);
        var recorded = new DateTimeOffset(2026, 9, 28, 12, 0, 0, TimeSpan.Zero).AddMinutes(minute);
        Xunit.Assert.True(store.TryAppendLesson(new OperatorLesson(id, situation, rule, tags, [],
            "operator", OperatorActorKind.Human, "cli", recorded, null, null, null, null, null),
            "source-" + id));
        if (retire)
            Xunit.Assert.Equal(OperatorLessonRetireResult.Retired,
                store.TryAppendRetirement(id, "retire-" + id, "obsolete", [], "operator",
                    OperatorActorKind.Human, "cli", recorded.AddSeconds(1)));
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
