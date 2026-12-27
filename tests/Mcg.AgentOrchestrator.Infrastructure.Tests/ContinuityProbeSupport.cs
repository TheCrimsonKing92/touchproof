using System.Collections.Concurrent;
using System.Text;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

internal static class ContinuityProbeSupport
{
    internal sealed class LoopFixture
    {
        internal AgentOrchestratorKernel Kernel { get; }
        internal ConductorDriver Driver { get; }
        internal ConductorAutonomyPolicy Policy { get; }
        internal int SoloCalls;
        internal int WriterLeaseCalls;

        internal LoopFixture(string root, Func<DateTimeOffset> now, string mode)
        {
            var kernel = new AgentOrchestratorKernel(new LoopClock(now));
            var paths = new Dictionary<GoalId, IReadOnlyList<string>>();
            if (mode != "empty")
            {
                var ready = GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, ConductorBatchLoopTestsShared.DefaultAgents(), "Update src/Mcg.AgentOrchestrator.Core/Application/GatherReady.cs");
                ConductorBatchLoopTestsShared.PassVerificationAt(kernel, ready, ready.Tasks.Single(), now());
                Assert.Equal(GoalStatus.Verified, ready.Status);
                if (mode == "gather")
                    MergeTrainAdmissionTestContext.Refine(kernel, ready);
                paths[ready.Id] = ["src/Mcg.AgentOrchestrator.Core/Application/GatherReady.cs"];
            }
            if (mode != "busy")
            {
                var reviewing = GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, ConductorBatchLoopTestsShared.DefaultAgents(), "Update tests/Mcg.AgentOrchestrator.Infrastructure.Tests/GatherReviewing.cs");
                if (mode == "gather")
                    MergeTrainAdmissionTestContext.Refine(kernel, reviewing);
                paths[reviewing.Id] = ["tests/Mcg.AgentOrchestrator.Infrastructure.Tests/GatherReviewing.cs"];
                var snapshot = kernel.ExportSnapshot();
                kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with
                {
                    Goals = snapshot.Goals.Select(goal => goal.Id == reviewing.Id.Value ? goal with
                    {
                        Tasks = goal.Tasks.Select(task => task with
                        {
                            RequiredRole = AgentRole.Reviewer,
                            Status = WorkTaskStatus.Running,
                            LastDispatch = new TaskDispatchSnapshot("test-worker", "test.exe", root, now())
                        }).ToArray()
                    } : goal).ToArray()
                }, new LoopClock(now));
            }
            Kernel = kernel;
            Policy = ConductorAutonomyPolicy.Permissive with { AcceptanceCohortGatherWindowSeconds = mode == "busy" ? 0 : 480 };
            var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(root, TrunkBranchName.Default,
                utcNow: now, isProcessAlive: _ => true,
                tryAcquireAttemptWriterLease: (_, _) => { WriterLeaseCalls++; return null; });
            var projector = new GateReadyCandidateProjector(
                id => new GateReadyCandidateRevisionPair(id.Value.PadRight(40, 'b')[..40], new string('a', 40)),
                id => new GateReadyLandingScopeObservation(true, paths[id]),
                (_, _, _) => new GateReadyMergeTreeObservation(true));
            Driver = ConductorBatchLoopTestsShared.MakeDriver(getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                runAcceptanceWithSlot: (_, _) => { SoloCalls++; throw new InvalidOperationException("Unexpected gate execution"); },
                classifyRisk: _ => ChangeRiskTier.Behavior, getLandingFileScopes: goal => paths[goal.Id],
                isVerificationGateSatisfied: _ => true, gateReadyCandidateProjector: projector,
                parallelAcceptanceAttemptCoordinator: coordinator,
                runMergeTrain: (_, _, _) => throw new InvalidOperationException("Unexpected train admission"), utcNow: now);
            Assert.True(Driver.MergeTrainsEnabled);
        }

        private sealed class LoopClock(Func<DateTimeOffset> now) : IClock { public DateTimeOffset UtcNow => now(); }
    }
}
