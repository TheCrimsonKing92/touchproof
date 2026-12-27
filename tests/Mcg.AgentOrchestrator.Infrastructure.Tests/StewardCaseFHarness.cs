using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

internal sealed class StewardCaseFHarness : IDisposable
{
    internal const string Sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    internal const string Blocker = "exact-blocker - specification does not define empty output";
    internal const string Answer = "Empty output means: return status=empty.\nPreserve the existing success response.";

    internal StewardCaseFHarness(AgentRole role)
    {
        Root = Path.Combine(Path.GetTempPath(), $"mcg-steward-f-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Root);
        Kernel = new AgentOrchestratorKernel(Clock);
        EarlierDeveloper = new TaskSpec(TaskId.New(), "Earlier implementation", AgentRole.Developer);
        Developer = new TaskSpec(TaskId.New(), "Current implementation", AgentRole.Developer);
        BlockerTask = new TaskSpec(TaskId.New(), "Check specification", role);
        Goal = Kernel.CreateGoal("Answered blocker", [EarlierDeveloper, Developer, BlockerTask]);
        Kernel.ActivateGoal(Goal.Id, AgentCatalog.Default().Agents);
        Kernel.SetGoalRefinedSpec(Goal.Id, new RefinedSpec("Empty output has defined behavior",
            ["Empty output returns status=empty."], VerificationClass.TestVerifiable, [], []));
        CompleteDeveloper(EarlierDeveloper);
        CompleteDeveloper(Developer);
        RecordBlocker();
        Request = Kernel.RequestHumanInput(Goal.Id, BlockerTask.Id, "What should empty output mean?", isDismissible: true);
        Clock.Advance();
        Kernel.SubmitHumanInput(Request.Id, Answer);
        Kernel.ReportTaskProgress(Goal.Id, BlockerTask.Id, WorkTaskStatus.Completed, "Blocker requires Developer correction");
        Detector = new ConductorStewardTriggerDetector(answeredBlockers:
            new ConductorStewardAnsweredBlockerDetector(_ => Kernel.HumanInputRequests.ToArray()));
        Intents = new SqliteOperatorIntentStore(Path.Combine(Root, "operator-intents.db"), Path.Combine(Root, "logs"));
        Triggers = new ConductorStewardTriggerStore(Path.Combine(Root, "steward-triggers.db"));
        Host = new ConductorStewardHost(Triggers, Detector, Model, Intents,
            new AdjudicationEvidenceResolver(Root), _ => 7, _ => Root,
            new GoalLifecycleEventWriter(Path.Combine(Root, "lifecycle")),
            new ConductEventLogWriter(Path.Combine(Root, "conduct-events.log")), utcNow: () => Clock.UtcNow);
    }

    internal string Root { get; }
    internal StewardCaseDHarness.CaseDClock Clock { get; } = new();
    internal AgentOrchestratorKernel Kernel { get; }
    internal Goal Goal { get; }
    internal TaskSpec EarlierDeveloper { get; }
    internal TaskSpec Developer { get; }
    internal TaskSpec BlockerTask { get; }
    internal HumanInputRequest Request { get; }
    internal ConductorStewardTriggerDetector Detector { get; }
    internal SqliteOperatorIntentStore Intents { get; }
    internal ConductorStewardTriggerStore Triggers { get; }
    internal StewardFakeModel Model { get; } = new();
    internal ConductorStewardHost Host { get; }

    internal void CompleteDeveloper(TaskSpec task)
    {
        Clock.Advance();
        Kernel.RecordTaskDispatch(Goal.Id, task.Id,
            new TaskDispatchRecord("test-worker", "test.exe", Root, Clock.UtcNow, BaseCommit: Sha, ResultCommit: Sha));
        Kernel.RecordTaskVerification(Goal.Id, task.Id,
            new TaskVerificationRecord("test.exe", Root, 0, "passed", "", Clock.UtcNow));
        Kernel.ReportTaskProgress(Goal.Id, task.Id, WorkTaskStatus.Completed, "Candidate ready");
    }

    internal void RecordBlocker()
    {
        Clock.Advance();
        Kernel.RecordTaskDispatch(Goal.Id, BlockerTask.Id,
            new TaskDispatchRecord("test-worker", "test.exe", Root, Clock.UtcNow, BaseCommit: Sha));
        Kernel.RecordTaskVerification(Goal.Id, BlockerTask.Id,
            new TaskVerificationRecord("test.exe", Root, 1,
                $"WORKER_RESULT:\nfiles: none\ntests: deferred - EmptyOutputTests\ncommit: none\nblockers: {Blocker}\nEND_WORKER_RESULT",
                "", Clock.UtcNow, WorkerResultPresent: true));
        Kernel.ReportTaskProgress(Goal.Id, BlockerTask.Id, WorkTaskStatus.Completed, "Blocking specification finding");
    }

    public void Dispose()
    {
        Host.Stop();
        Directory.Delete(Root, recursive: true);
    }
}
