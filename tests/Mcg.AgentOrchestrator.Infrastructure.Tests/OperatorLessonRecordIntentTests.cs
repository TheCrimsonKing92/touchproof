using System.Security.Cryptography;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class OperatorLessonRecordIntentTests
{
    [Theory]
    [InlineData(null, "lesson-evidence-required")]
    [InlineData("operator-evidence:missing.txt", "evidence-reference-unresolved")]
    [InlineData("operator-evidence:evidence.txt:4", "evidence-reference-unresolved")]
    [InlineData("focused-evidence:receipt", "evidence-reference-requires-goal")]
    [InlineData("acceptance-attempt:attempt", "evidence-reference-requires-goal")]
    [InlineData("free text", "evidence-reference-free-text-refused")]
    [InlineData("id=hash", "evidence-reference-free-text-refused")]
    public async Task RecordRejectsUnsupportedEvidenceWithoutChangingStore(string? reference, string reason)
    {
        using var fixture = new OperatorLessonHarness();
        File.WriteAllText(Path.Combine(fixture.Root, "evidence.txt"), "one\ntwo\nthree\n");
        var intent = await fixture.Record(reference is null ? [] : [reference]);

        fixture.Tick();

        var outcome = await fixture.IntentStore.GetAsync(intent.Id);
        Assert.Equal(OperatorIntentStatus.Rejected, outcome!.Status);
        Assert.Contains(reason, outcome.Outcome, StringComparison.Ordinal);
        Assert.Contains(reference ?? "<none>", outcome.Outcome, StringComparison.Ordinal);
        Assert.Empty(fixture.LessonStore.List(includeRetired: true));
    }

    [Theory]
    [InlineData(null, "evidence-reference-requires-goal")]
    [InlineData("unknown-goal", "evidence-reference-unresolved")]
    public async Task ControlReceipt_RejectsMissingOrUnknownGoal(string? goalId, string reason)
    {
        using var fixture = new OperatorLessonHarness();
        var reference = $"control-receipt:{Guid.NewGuid():N}";
        var intent = await fixture.Record([reference], goalId: goalId);

        fixture.Tick();

        var outcome = await fixture.IntentStore.GetAsync(intent.Id);
        Assert.Equal(OperatorIntentStatus.Rejected, outcome!.Status);
        Assert.Equal($"Rejected {intent.Verb}: {reason} {reference}", outcome.Outcome);
        Assert.Empty(fixture.LessonStore.List(includeRetired: true));
    }

    [Fact]
    public async Task RecordAcceptsValidLineAndHashesWholeFile()
    {
        using var fixture = new OperatorLessonHarness();
        var path = Path.Combine(fixture.Root, "evidence.txt");
        File.WriteAllText(path, "one\ntwo\nthree\n");
        var intent = await fixture.Record(["operator-evidence:evidence.txt:2"]);

        fixture.Tick();

        Assert.Equal(OperatorIntentStatus.Applied, (await fixture.IntentStore.GetAsync(intent.Id))!.Status);
        var lesson = Assert.Single(fixture.LessonStore.List());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant(),
            Assert.Single(lesson.Evidence).ContentHash);
    }

    [Fact]
    public async Task FailedGoalLookupRejectsClaimAndDoesNotBlockLaterWorkspaceIntent()
    {
        using var fixture = new OperatorLessonHarness();
        File.WriteAllText(Path.Combine(fixture.Root, "proof.txt"), "verified proof\n");
        var invalid = await fixture.Record(["focused-evidence:receipt"], goalId: Guid.NewGuid().ToString("N"));
        var valid = await fixture.Record(["operator-evidence:proof.txt"]);
        var coordinator = new OperatorIntentCoordinator(fixture.IntentStore, utcNow: () => fixture.Now)
        {
            Lessons = new OperatorLessonIntentServices(fixture.LessonStore,
                new AdjudicationEvidenceResolver(fixture.Root), _ => throw new IOException("goal lookup failed"))
        };

        coordinator.ExecuteWorkspacePending(new AgentOrchestratorKernel());

        var rejected = await fixture.IntentStore.GetAsync(invalid.Id);
        Assert.Equal(OperatorIntentStatus.Rejected, rejected!.Status);
        Assert.Contains("goal lookup failed", rejected.Outcome, StringComparison.Ordinal);
        Assert.Equal(OperatorIntentStatus.Applied, (await fixture.IntentStore.GetAsync(valid.Id))!.Status);
        Assert.Equal(valid.Id, Assert.Single(fixture.LessonStore.List()).Id);
    }
}
