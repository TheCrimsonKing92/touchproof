using System.IO.Enumeration;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class GateAttemptFileKinds
{
    internal enum Lifetime
    {
        CanonicalTestResult,
        DerivedOrStandaloneTestResult,
        RetainedEvidence,
        LiveProgress
    }

    internal sealed record Consumer(string Symbol, string Source);
    internal sealed record Kind(string FileNamePattern, Lifetime Retention, params Consumer[] Consumers);

    private static readonly Consumer[] GateHeartbeatConsumers =
    [
        new("GateHeartbeatArtifacts", "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GateHeartbeatArtifacts.cs:210"),
        new("CliGateStatsTrendCommand.SummaryPrefix", "src/Mcg.AgentOrchestrator.App/Cli/CliGateStatsTrendCommand.cs:226"),
        new("GateFailureClassificationReader.HasFreshHeartbeat", "src/Mcg.AgentOrchestrator.App/Orchestration/GateFailureClassificationReader.cs:194")
    ];

    // Match specific TRX forms before the per-lane pattern. A summary TRX belongs to
    // its own invocation, and a remote-red TRX can be the only receipt of a remote run.
    internal static IReadOnlyList<Kind> Catalog { get; } =
    [
        new("summary-*.trx", Lifetime.CanonicalTestResult,
            new Consumer("RemoteFirstFocusedEvidence completion adjudication", "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/RemoteFirstFocusedEvidence.cs:257")),
        new("remote-red-*.trx", Lifetime.CanonicalTestResult,
            new Consumer("RemoteLaneRedEvidence.Describe", "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/RemoteLaneRedEvidence.cs:53")),
        new("*.trx", Lifetime.CanonicalTestResult,
            new Consumer("ReceiptTestFailureReader.ReadFromTrx", "src/Mcg.AgentOrchestrator.App/Orchestration/ReceiptTestFailureReader.cs:7"),
            new Consumer("FocusedEvidenceNotRunPlan.ReadProjectedTrxIdentities", "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/FocusedEvidenceNotRunPlan.cs:146"),
            new Consumer("RemoteLaneCoordinator completion adjudication", "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/RemoteLaneCoordinator.cs:412"),
            new Consumer("ProspectiveEvidenceTrxRows.Read", "src/Mcg.AgentOrchestrator.App/Orchestration/ProspectiveEvidenceTrxRows.cs:18"),
            new Consumer("PreTesterApparatusReceiptClassifier.ContentBoundFailure", "src/Mcg.AgentOrchestrator.App/Orchestration/PreTesterApparatusReceiptClassifier.cs:89")),
        new(AcceptanceLaneResultsDirectory.StreamFilePattern, Lifetime.LiveProgress,
            new Consumer("TrxStreamProgressProbe.Sample", "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/TrxStreamProgressProbe.cs:17")),
        // TRX consumers derive this projection on demand. The on-disk kind remains
        // readable for older pairs and canonical for normalized-only producers.
        new("*.ctrf.json", Lifetime.DerivedOrStandaloneTestResult,
            new Consumer("ReceiptTestFailureReader.TryReadNormalized", "src/Mcg.AgentOrchestrator.App/Orchestration/ReceiptTestFailureReader.cs:42"),
            new Consumer("ProspectiveEvidenceCtrfRows.TryRead", "src/Mcg.AgentOrchestrator.App/Orchestration/ProspectiveEvidenceCtrfRows.cs:17"),
            new Consumer("PreTesterApparatusReceiptClassifier.ContentBoundFailure", "src/Mcg.AgentOrchestrator.App/Orchestration/PreTesterApparatusReceiptClassifier.cs:92"),
            new Consumer("CohortDeclaredCheckEvidence", "src/Mcg.AgentOrchestrator.App/Orchestration/CohortDeclaredCheckEvidence.cs:26"),
            new Consumer("FocusedEvidenceNotRunPlan.Compare", "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/FocusedEvidenceNotRunPlan.cs:121")),
        new("*.attempt.json", Lifetime.RetainedEvidence,
            new Consumer("ConductorParallelAcceptanceAttemptCoordinator", "src/Mcg.AgentOrchestrator.App/Orchestration/ConductorParallelAcceptanceAttempts.cs:708")),
        new("*.result.json", Lifetime.RetainedEvidence,
            new Consumer("ConductorParallelAcceptanceAttemptCoordinator passed receipt reuse", "src/Mcg.AgentOrchestrator.App/Orchestration/ConductorParallelAcceptanceAttempts.PassedReceiptReuse.cs:200")),
        new("*.lane-plan.json", Lifetime.RetainedEvidence,
            new Consumer("OwnerConsoleGateLanePlanReader.Read", "src/Mcg.AgentOrchestrator.App/Console/OwnerConsoleGateLanePlanReader.cs:20")),
        new("*.artifact-owner.json", Lifetime.RetainedEvidence,
            new Consumer("AcceptanceArtifactOwnerRecord.ReadScope.ReadCommittedRecord", "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceArtifactOwnerRecord.cs:134")),
        new("*.retry-diagnostic.err", Lifetime.RetainedEvidence,
            new Consumer("AcceptancePartitionVerdictCacheTests.WithinAttemptRetryReceipt_RetainsCapturedStderrAndTypedDecision", "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/AcceptancePartitionVerdictCacheTests.cs:592")),
        new("*.retry-diagnostic.json", Lifetime.RetainedEvidence,
            new Consumer("AcceptancePartitionVerdictCacheTests.WithinAttemptRetryReceipt_RetainsCapturedStderrAndTypedDecision", "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/AcceptancePartitionVerdictCacheTests.cs:592")),
        new("*.slot-timing.jsonl", Lifetime.RetainedEvidence,
            new Consumer("LaneSlotTimingReader.Read", "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/LaneSlotTimingReader.cs:54")),
        new("*.launch-lock-summary.txt", Lifetime.RetainedEvidence,
            new Consumer("CliGateStatsLaunchesCommand", "src/Mcg.AgentOrchestrator.App/Cli/CliGateStatsLaunchesCommand.cs:75")),
        new("*.phase.log", Lifetime.RetainedEvidence,
            new Consumer("AcceptanceAttemptOwnedPhaseTrail.ReadLastPhase", "src/Mcg.AgentOrchestrator.App/Orchestration/AcceptanceAttemptOwnedPhaseTrail.cs:30")),
        new("*.out.log", Lifetime.RetainedEvidence,
            new Consumer("OwnerConsoleEvidenceAttemptProgressReader.Read", "src/Mcg.AgentOrchestrator.App/Console/OwnerConsoleEvidenceAttemptProgressReader.cs:39")),
        new("*.err.log", Lifetime.RetainedEvidence,
            new Consumer("ConductorParallelAcceptanceAttemptCoordinator progress observation", "src/Mcg.AgentOrchestrator.App/Orchestration/ConductorParallelAcceptanceAttempts.cs:3146")),
        new("*.runner.log", Lifetime.RetainedEvidence,
            new Consumer("MtpTestRunnerScriptTests runner timeout assertions", "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/MtpTestRunnerScriptTests.cs:1108")),
        new("*.out.txt", Lifetime.RetainedEvidence,
            new Consumer("GoalAcceptanceVerifierDotnetBuildSlotTestsSshRemoteLaneDiagnostics", "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/GoalAcceptanceVerifierDotnetBuildSlotTestsSshRemoteLaneDiagnostics.cs:106")),
        new("*.err.txt", Lifetime.RetainedEvidence,
            new Consumer("GoalAcceptanceVerifierDotnetBuildSlotTestsSshRemoteLaneDiagnostics", "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/GoalAcceptanceVerifierDotnetBuildSlotTestsSshRemoteLaneDiagnostics.cs:107")),
        new("runner-tail.log", Lifetime.RetainedEvidence,
            new Consumer("GoalAcceptanceVerifierDotnetBuildSlotTestsSshRemoteLaneDiagnostics", "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/GoalAcceptanceVerifierDotnetBuildSlotTestsSshRemoteLaneDiagnostics.cs:37")),
        new("*.heartbeat.json", Lifetime.LiveProgress,
            new Consumer("ConductorParallelAcceptanceAttemptCoordinator.ReadHeartbeatObservedAt", "src/Mcg.AgentOrchestrator.App/Orchestration/ConductorParallelAcceptanceAttempts.cs:3882")),
        new(GateHeartbeatArtifacts.FileName, Lifetime.RetainedEvidence, GateHeartbeatConsumers),
        new($"*.{GateHeartbeatArtifacts.FileName}", Lifetime.RetainedEvidence, GateHeartbeatConsumers),
        new("*.exit.txt", Lifetime.RetainedEvidence,
            new Consumer("ConductorParallelAcceptanceAttemptCoordinator", "src/Mcg.AgentOrchestrator.App/Orchestration/ConductorParallelAcceptanceAttempts.cs:1373")),
        new(".mcg-artifacts-custody.json", Lifetime.RetainedEvidence,
            new Consumer("AcceptanceAttemptArtifactCustody.TryRead", "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/AcceptanceAttemptArtifactCustody.cs:169")),
        new("lane.json", Lifetime.RetainedEvidence,
            new Consumer("SshRemoteLaneExecutor.PrepareStaging.MatchesLane", "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/SshRemoteLaneExecutor.cs:77")),
        new("job.json", Lifetime.RetainedEvidence,
            new Consumer("OpenSSH scp upload in SshRemoteLaneExecutor.SubmitAsync", "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/SshRemoteLaneExecutor.cs:168")),
        new(ExecutorToolsDigest.ManifestFileName, Lifetime.RetainedEvidence,
            new Consumer("SshRemoteLaneExecutor.CheckToolsDigestAsync", "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/SshRemoteLaneExecutor.cs:205")),
        new("runner-state.json", Lifetime.RetainedEvidence,
            new Consumer("SshRemoteLaneExecutor.ReadQueueStateAsync", "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/SshRemoteLaneExecutor.cs:241")),
        new("acceptance-attribution-replay.json", Lifetime.RetainedEvidence,
            new Consumer("Write-MtpRunEvidenceReceipt", "scripts/MtpTestRunner.psm1:3246")),
        new("phases.jsonl", Lifetime.RetainedEvidence,
            new Consumer("Write-MtpRunEvidenceReceipt", "scripts/MtpTestRunner.psm1:3296")),
        new("build.binlog", Lifetime.RetainedEvidence,
            new Consumer("Write-MtpRunEvidenceReceipt", "scripts/MtpTestRunner.psm1:3304")),
        new(".mtp-run-ownership.json", Lifetime.RetainedEvidence,
            new Consumer("Write-MtpRunEvidenceReceipt", "scripts/MtpTestRunner.psm1:3304")),
        new("run-identity.json", Lifetime.RetainedEvidence,
            new Consumer("MtpTestRunnerScriptTests.NestedDiagnostics_RunExit_PreservesFilesAcrossCleanup", "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/MtpTestRunnerScriptTests.cs:561"))
    ];

    internal static Kind? Classify(string path)
    {
        var fileName = Path.GetFileName(path);
        return Catalog.FirstOrDefault(kind =>
            FileSystemName.MatchesSimpleExpression(kind.FileNamePattern, fileName));
    }

    internal static bool IsLiveProgress(string path) => Classify(path)?.Retention == Lifetime.LiveProgress;

    internal static IEnumerable<string> Census(IReadOnlyList<Kind> catalog, IEnumerable<string> producedFiles)
    {
        foreach (var kind in catalog)
        {
            if (kind.Consumers.Length == 0 || kind.Consumers.Any(consumer =>
                string.IsNullOrWhiteSpace(consumer.Symbol) || string.IsNullOrWhiteSpace(consumer.Source)))
                yield return $"File kind '{kind.FileNamePattern}' has no named consumer.";
        }

        foreach (var path in producedFiles)
        {
            if (!catalog.Any(kind => FileSystemName.MatchesSimpleExpression(kind.FileNamePattern, Path.GetFileName(path))))
                yield return $"Produced attempt file '{path}' has no cataloged kind.";
        }
    }
}
