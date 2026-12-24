using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

internal sealed class StewardHarness : IDisposable
{
    internal const string Sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    internal StewardHarness(string caseLetter, bool enabled = true)
    {
        Root = Path.Combine(Path.GetTempPath(), $"mcg-steward-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Root);
        Kernel = new AgentOrchestratorKernel();
        var role = caseLetter == "B" ? AgentRole.Planner : AgentRole.Developer;
        Task = new TaskSpec(TaskId.New(), "Repair the named failure", role);
        Goal = Kernel.CreateGoal("Steward test goal", [Task]);
        Kernel.ActivateGoal(Goal.Id, AgentCatalog.Default().Agents);
        Kernel.SetGoalRefinedSpec(Goal.Id,
            new RefinedSpec("Repair the evidence", ["The named failing test must pass."],
                VerificationClass.TestVerifiable, [], []));
        Intents = new SqliteOperatorIntentStore(Path.Combine(Root, "operator-intents.db"), Path.Combine(Root, "logs"));
        Decisions = CollaborationItemStore.ForDirectory(Root);
        Coordinator = new OperatorIntentCoordinator(Intents, decisions: Decisions, goalStateVersionResolver: _ => 7);
        Model = new StewardFakeModel();
        ConductPath = Path.Combine(Root, "conduct-events.log");
        TrxPath = Path.Combine(Root, "acceptance.trx");
        Host = new ConductorStewardHost(
            new ConductorStewardTriggerStore(Path.Combine(Root, "steward-triggers.db")),
            new ConductorStewardTriggerDetector((_, _) => "GoalAcceptanceVerifier",
                _ => File.Exists(TrxPath) ? [TrxPath] : []), Model, Intents,
            new AdjudicationEvidenceResolver(Root), _ => 7, _ => Root,
            new GoalLifecycleEventWriter(Path.Combine(Root, "lifecycle")),
            new ConductEventLogWriter(ConductPath), enabled: enabled);
    }

    internal string Root { get; }
    internal string ConductPath { get; }
    internal string TrxPath { get; }
    internal AgentOrchestratorKernel Kernel { get; }
    internal Goal Goal { get; }
    internal TaskSpec Task { get; }
    internal SqliteOperatorIntentStore Intents { get; }
    internal CollaborationItemStore Decisions { get; }
    internal OperatorIntentCoordinator Coordinator { get; }
    internal StewardFakeModel Model { get; }
    internal ConductorStewardHost Host { get; }

    internal void Seed(string caseLetter)
    {
        Kernel.RecordTaskDispatch(Goal.Id, Task.Id,
            new TaskDispatchRecord("test-worker", "test.exe", Root, DateTimeOffset.UtcNow, BaseCommit: Sha));
        if (caseLetter == "C")
        {
            Kernel.ReportTaskProgress(Goal.Id, Task.Id, WorkTaskStatus.Completed, "done");
            Kernel.RecordTaskVerification(Goal.Id, Task.Id,
                new TaskVerificationRecord("test.exe", Root, 0, "WORKER_RESULT: pass END_WORKER_RESULT", "", DateTimeOffset.UtcNow));
            Xunit.Assert.True(Kernel.BeginGoalAcceptanceVerification(Goal.Id, "gate started"));
            const string guard = "AcceptanceGateEngine_disabled_collections_spanning_lanes_share_an_exclusive_resource";
            File.WriteAllText(TrxPath, $"""
                <TestRun><Results><UnitTestResult testName="{guard}" outcome="Failed"><Output><ErrorInfo>
                <Message>Disabled-collection test class 'ExampleTests' mapped to 2 acceptance lanes: [Remainder, DotnetBuildSlots].</Message>
                </ErrorInfo></Output></UnitTestResult></Results></TestRun>
                """);
            Xunit.Assert.True(Kernel.ReconcileGoalAcceptanceFailed(Goal.Id, [guard], "guard failed", Sha,
                checkAttributions: [new AcceptanceCheckAttribution(guard, AcceptanceFailureOrigin.Introduced,
                    "guard failed; assertion is in the TRX receipt")]));
            return;
        }
        var receipt = new FindingEvidenceReceipt("red-receipt", Sha,
            new FindingEvidenceRequest([]), true, false, "candidate RED",
            [new FindingEvidenceArmReceipt(FindingEvidenceArm.Candidate, Sha, FindingEvidenceArmDisposition.Red,
                true, false, "Assert.Equal expected 1 actual 2", FailingTestIdentities: ["ExampleTests.Fails"]),
             new FindingEvidenceArmReceipt(FindingEvidenceArm.Baseline, Sha, FindingEvidenceArmDisposition.Green,
                true, true, "baseline GREEN")]);
        var verification = new TaskVerificationRecord("test.exe", Root, 1,
            "WORKER_RESULT: files: none END_WORKER_RESULT",
            caseLetter == "A" ? "DISPATCH_REJECTED reason=no-change-evidence" :
                "rule=planner-output-contract-rejected cited a glob",
            DateTimeOffset.UtcNow, WorkerResultPresent: true,
            FindingEvidenceReceipts: caseLetter == "A" ? [receipt] : null,
            OrchestratorFailureReason: caseLetter == "A" ? "no-change-evidence" : null,
            CompletionVerdictRule: caseLetter == "B" ? "planner-output-contract-rejected" : null);
        Kernel.RecordTaskVerification(Goal.Id, Task.Id, verification);
        Kernel.ReportTaskProgress(Goal.Id, Task.Id, WorkTaskStatus.Failed, "failed");
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); } catch { }
    }
}
