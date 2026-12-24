using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

internal sealed class StewardCaseGHarness : IDisposable
{
    internal const string Sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    internal const string WorkerResult = "WORKER_RESULT:\nfiles: none\ntests: deferred - ExampleTests\ncommit: none\nblockers: none\nEND_WORKER_RESULT";

    internal StewardCaseGHarness(int quietMinutes = 31, Func<GoalId, long?>? version = null,
        Action? beforeConductAppendCommit = null, Func<GoalId, bool>? queuedBehindOtherOccupants = null)
    {
        Directory.CreateDirectory(Root);
        Kernel = new AgentOrchestratorKernel(Clock);
        Goal = Kernel.CreateGoal("Recover stranded acceptance", Enumerable.Range(1, 3)
            .Select(index => new TaskSpec(TaskId.New(), $"Implementation {index}", AgentRole.Developer)).ToArray());
        Kernel.ActivateGoal(Goal.Id, AgentCatalog.Default().Agents);
        foreach (var task in Goal.Tasks)
        {
            Clock.Advance(TimeSpan.FromSeconds(1));
            Kernel.RecordTaskVerification(Goal.Id, task.Id, new TaskVerificationRecord(
                "worker", Root, 0, $"preamble\n{WorkerResult}\ntrailer", "", Clock.UtcNow, WorkerResultPresent: true));
            Kernel.ReportTaskProgress(Goal.Id, task.Id, WorkTaskStatus.Completed, "done");
        }
        Assert.Equal(GoalStatus.Verified, Goal.Status);
        Assert.True(Kernel.BeginGoalAcceptanceVerification(Goal.Id, "gate started"));
        QuietSince = Goal.Timeline.Max(item => item.OccurredAt);
        Clock.Advance(TimeSpan.FromMinutes(quietMinutes));
        CaseG = new ConductorStewardCaseG(_ => HasLiveGate, _ => InGroupedGate, _ => HasLanding, _ => Head,
            queuedBehindOtherOccupants);
        Intents = new SqliteOperatorIntentStore(Path.Combine(Root, "intents.db"), Path.Combine(Root, "logs"));
        Triggers = new ConductorStewardTriggerStore(TriggerPath);
        Host = new ConductorStewardHost(Triggers, new ConductorStewardTriggerDetector(), Model, Intents,
            new AdjudicationEvidenceResolver(Root), version ?? (_ => 7), _ => Root,
            new GoalLifecycleEventWriter(Path.Combine(Root, "lifecycle")),
            new ConductEventLogWriter(ConductPath, utcNow: () => Clock.UtcNow,
                beforeAppendCommit: beforeConductAppendCommit),
            utcNow: () => Clock.UtcNow, caseG: CaseG);
    }

    internal string Root { get; } = Path.Combine(Path.GetTempPath(), $"mcg-steward-g-{Guid.NewGuid():N}");
    internal string ConductPath => Path.Combine(Root, "conduct-events.log");
    internal string TriggerPath => Path.Combine(Root, "triggers.db");
    internal bool HasLiveGate { get; set; }
    internal bool InGroupedGate { get; set; }
    internal bool HasLanding { get; set; }
    internal string Head { get; set; } = Sha;
    internal StewardCaseGClock Clock { get; } = new();
    internal AgentOrchestratorKernel Kernel { get; }
    internal Goal Goal { get; }
    internal TaskSpec Target => Goal.Tasks[^1];
    internal DateTimeOffset QuietSince { get; }
    internal ConductorStewardCaseG CaseG { get; }
    internal SqliteOperatorIntentStore Intents { get; }
    internal ConductorStewardTriggerStore Triggers { get; }
    internal StewardFakeModel Model { get; } = new();
    internal ConductorStewardHost Host { get; }

    public void Dispose()
    {
        Host.Stop();
        Directory.Delete(Root, recursive: true);
    }

    internal sealed class StewardCaseGClock : IClock
    {
        public DateTimeOffset UtcNow { get; private set; } = new(2026, 10, 15, 0, 0, 0, TimeSpan.Zero);
        internal void Advance(TimeSpan by) => UtcNow += by;
    }
}
