using System.Security.Cryptography;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

internal sealed class OperatorLessonHarness : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "mcg-lessons-" + Guid.NewGuid().ToString("N"));
    public DateTimeOffset Now { get; set; } = new(2026, 9, 28, 12, 0, 0, TimeSpan.Zero);
    public SqliteOperatorIntentStore IntentStore { get; }
    public SqliteOperatorLessonStore LessonStore { get; }
    public OperatorIntentCoordinator Coordinator { get; }
    public OrchestratorWorkspace Workspace { get; }

    public OperatorLessonHarness()
    {
        Directory.CreateDirectory(Root);
        Workspace = OrchestratorWorkspace.ForDirectory(Root);
        IntentStore = SqliteOperatorIntentStore.ForDirectories(Workspace.OrchestratorDirectory, Workspace.LogDirectory);
        LessonStore = new SqliteOperatorLessonStore(Workspace.OperatorLessonsStorePath);
        Coordinator = new OperatorIntentCoordinator(IntentStore, utcNow: () => Now)
        {
            Lessons = new OperatorLessonIntentServices(LessonStore, new AdjudicationEvidenceResolver(Root), _ => null)
        };
    }

    public async Task<OperatorIntentRecord> Record(IReadOnlyList<string> evidence,
        IReadOnlyList<string>? tags = null, string? goalId = null, OperatorActorKind kind = OperatorActorKind.Human)
    {
        var payload = new LessonRecordOperatorIntentPayload("When fixture fails", "Inspect the exact receipt", evidence,
            tags ?? ["tests"], goalId, Root);
        return await Enqueue(OperatorIntentVerbs.LessonRecord, payload, kind);
    }

    public Task<OperatorIntentRecord> Retire(string lessonId, string reason = "Superseded") =>
        Enqueue(OperatorIntentVerbs.LessonRetire,
            new LessonRetireOperatorIntentPayload(lessonId, reason, [], Root));

    private Task<OperatorIntentRecord> Enqueue(string verb, object payload,
        OperatorActorKind kind = OperatorActorKind.Human)
    {
        var id = Guid.NewGuid().ToString("N");
        return IntentStore.EnqueueAsync(new OperatorIntentRecord(id, id, verb, OperatorIntentScopes.Workspace,
            null, JsonSerializer.Serialize(payload, payload.GetType(), OperatorIntentJson.Options), [],
            "tester", "cli", "local-process", Now, ActorKind: kind));
    }

    public IReadOnlyList<string> Tick() => Coordinator.ExecuteWorkspacePending(new AgentOrchestratorKernel());

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); } catch (IOException) { }
    }
}
