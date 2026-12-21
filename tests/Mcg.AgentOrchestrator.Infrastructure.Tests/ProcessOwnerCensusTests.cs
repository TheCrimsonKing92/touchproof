using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

[LiveTreeStructural]
public sealed class ProcessOwnerCensusTests
{
    [Fact]
    public void EveryProcessGroupAndDurableJobCreationHasAnOwnerOrAReason()
    {
        var src = Path.Combine(VerifiedRepositoryRoot.Find(), "src");
        var creations = new Regex(
            @"\b(?:new\s+OwnedProcessGroup\b|OwnedProcessGroup\.(?:Create(?:Contained)?|Attach|StartSuspended\w*)\b|(?:DurableAcceptanceJob\.Attach(?:Current)?|WindowsJob\.CreateKillOnCloseJob|WindowsJob\.CreateAccountingJob|ProcessOwnerAccountingJob\.StartSuppressed|CreateJobObjectW)\()",
            RegexOptions.CultureInvariant);

        var expected = new Dictionary<string, (int Count, string Reason)>(StringComparer.Ordinal)
        {
            ["App/Cli/CliShadowStartCommand.cs"] = (3, "Shadow CLI owns a separate conductor process."),
            ["App/Orchestration/AcceptanceHolderLease.cs"] = (1, "Reserve and Adopt register the holder's job name."),
            ["App/Orchestration/CompletionBuildEvidenceCoordinator.cs"] = (1, "Registers the completion build as Evidence."),
            ["App/Orchestration/MainFullVerificationAttemptCoordinator.cs"] = (1, "Registers the main full verification child as Gate."),
            ["App/Orchestration/NonHomeCompletionBuild.cs"] = (1, "Nested in the completion build's Evidence job."),
            ["App/Orchestration/PreTesterTestImpactPlanAttemptCoordinator.cs"] = (1, "Registers the planning child as Evidence."),
            ["App/Orchestration/SoloRepairCheckAttemptCoordinator.cs"] = (1, "Registers the repair child as Repair."),
            ["App/Orchestration/WorkerBuildNuGetPrefetch.cs"] = (1, "Restore runs inside the dispatch host's outer Worker job."),
            ["App/Orchestration/WorkerBuildRequestHost.cs"] = (2, "Nested inside the dispatch host's Worker job."),
            ["Execution/Processes/DispatchProcessHost.cs"] = (4, "Nested inside the outer Worker job."),
            ["Execution/Processes/DurableAcceptanceJob.cs"] = (1, "The conductor registers the same named holder job."),
            ["Execution/Processes/GitCli.cs"] = (1, "Registers the progress accounting job under the current owner."),
            ["Execution/Processes/NodeDependencyInstallProcess.cs"] = (2, "Runs in the outer Worker job before model launch."),
            ["Execution/Processes/OwnedProcessGroup.cs"] = (5, "The containment and accounting factories share the native job setup."),
            ["Execution/Processes/ProcessOwnerAccountingJob.cs"] = (1, "Registers a non-killing accounting job under the supplied owner."),
            ["Execution/Processes/WorkerProcessJobs.cs"] = (7, "All owned and adopted children use the registered OwnedProcessGroup constructor."),
            ["Execution/Processes/WorkerProcessRunner.Bounded.cs"] = (2, "The constructor registers the job under the current owner."),
            ["Execution/Processes/WorkerProcessRunner.cs"] = (1, "The constructor registers the job under the current owner."),
            ["Execution/Workers/HermesAcpLifecycle.cs"] = (1, "A local job registers at construction or is nested in a Worker job."),
            ["Infrastructure/Diagnostics/DotnetDiagnosticTool.cs"] = (1, "Registers under the current owner when the registry is installed and contains the tool for deadline cleanup."),
            ["Infrastructure/Workspaces/DisposableTrialRoot.cs"] = (2, "The constructor registers locally when running in the conductor."),
            ["Infrastructure/Workspaces/ExperimentReplayProcess.cs"] = (1, "The constructor registers locally when running in the conductor.")
        };

        foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(src, file).Replace('\\', '/');
            if (relative.Split('/').Any(part => part is "bin" or "obj"))
                continue;
            var count = creations.Count(File.ReadAllText(file));
            if (count == 0)
                continue;
            Assert.StartsWith("Mcg.AgentOrchestrator.", relative, StringComparison.Ordinal);
            var key = relative["Mcg.AgentOrchestrator.".Length..];
            Assert.True(expected.Remove(key, out var entry), $"Unclassified creation site in {key}.");
            Assert.True(count == entry.Count, $"{key} has {count} sites, expected {entry.Count}. {entry.Reason}");
        }
        Assert.Empty(expected);

        AssertWiring("Execution/Processes/OwnedProcessGroup.cs", "_ownerRegistry.Register(");
        AssertWiring("Execution/Processes/OwnedProcessGroup.cs", "_ownerRegistry?.Complete(");
        AssertWiring("Execution/Processes/DispatchHostLaunchOwnership.cs", "ProcessOwnerScope.Begin(ProcessOwnerKind.Worker,");
        AssertWiring("Execution/Processes/BackgroundDispatchRunner.cs", "DispatchHostLaunchOwnership.TryRegisterWorker(");
        AssertWiring("Execution/Processes/PlannerSampleDispatcher.cs", "DispatchHostLaunchOwnership.TryRegisterWorker(");
        AssertWiring("Execution/Processes/GitCli.cs", "ProcessOwnerAccountingJob.Register(");
        AssertWiring("App/Orchestration/FocusedFindingEvidenceExecutor.cs", "ProcessOwnerScope.Begin(ProcessOwnerKind.Evidence)");
        AssertWiring("App/Orchestration/AcceptanceHolderLease.cs", "RegisterNamed(owner, binding.JobName");
        AssertWiring("App/Orchestration/AcceptanceHolderLease.cs", "CompleteNamed(record.JobName");
        AssertWiring("App/Orchestration/ConductorParallelAcceptanceAttempts.cs", "? ProcessOwnerKind.Evidence : ProcessOwnerKind.Gate");
        AssertWiring("App/Orchestration/ConductorParallelAcceptanceAttempts.HolderLease.cs",
            "if (observation.CanAdopt) _ = HolderLease.Adopt(binding, _generationIdentity, AttributionOwner(attempt.Kind));");
        AssertWiring("App/Orchestration/ConductorParallelAcceptanceAttempts.HolderLease.cs",
            "if (!HolderLease.Adopt(binding, _generationIdentity, AttributionOwner(attempt.Kind))) continue;");
        AssertWiring("App/Orchestration/CompletionBuildEvidenceCoordinator.cs", "StartSuppressed(info, ProcessOwnerKind.Evidence,");
        AssertWiring("App/Orchestration/MainFullVerificationAttemptCoordinator.cs", "StartSuppressed(info, ProcessOwnerKind.Gate,");
        AssertWiring("App/Orchestration/PreTesterTestImpactPlanAttemptCoordinator.cs", "StartSuppressed(info, ProcessOwnerKind.Evidence,");
        AssertWiring("App/Orchestration/SoloRepairCheckAttemptCoordinator.cs", "StartSuppressed(info, ProcessOwnerKind.Repair,");

        void AssertWiring(string path, string call) =>
            Assert.Contains(call, File.ReadAllText(Path.Combine(src, "Mcg.AgentOrchestrator." + path)), StringComparison.Ordinal);
    }
}
