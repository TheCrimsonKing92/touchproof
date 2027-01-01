using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using M8 = Mcg.AgentOrchestrator.App.Orchestration.MergeTrainAttributionTransitions;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MergeTrainPrefixRunner
{
    internal static MergeTrainPrefixBisection.Runner Create(OrchestratorWorkspace workspace,
        IGoalAcceptanceVerifier verifier, GoalWorktreeCleanupHooks cleanupHooks, GoalId diagnosticGoal,
        Func<string, CancellationToken, DotnetBuildEnvironmentLease> acquireLease) =>
        Create(workspace, verifier, cleanupHooks, diagnosticGoal, (runId, _, token) => acquireLease(runId, token));

    internal static MergeTrainPrefixBisection.Runner Create(OrchestratorWorkspace workspace,
        IGoalAcceptanceVerifier verifier, GoalWorktreeCleanupHooks cleanupHooks, GoalId diagnosticGoal,
        Func<string, string?, CancellationToken, DotnetBuildEnvironmentLease> acquireLease) =>
        (prefix, main, tests, token) =>
        {
            var selection = ConductorAcceptanceCohortFocusedAttribution.TrySelect(tests.ToArray(), []);
            if (selection is null)
                return new(null, [], "no-result", new("selection-unrepresentable",
                    new Dictionary<string, string> { ["selections"] = string.Join(",", tests) }));
            using var partition = Compose(workspace, main, prefix, cleanupHooks);
            var runId = "train-bisection-" + Guid.NewGuid().ToString("N");
            using var lease = acquireLease(runId, partition.TreeRevision, token);
            using var build = new MergeTrainReproductionBuildScope(lease.Environment);
            var tree = MergeTrainReproductionTree.Read(partition.Path);
            if (CheckTree(partition.TreeRevision, tree, beforeRun: true) is { } wrongTree)
                return new(null, [], runId, wrongTree);
            var result = AcceptanceExecutionRunner.RunFocusedVerification(verifier, partition.Path, diagnosticGoal,
                selection.Request, lease.Environment.BuildPermitIndex, lease, runBaselineArm: false, token,
                workspace.IntegrationBranch, workspace.OrchestratorDirectory,
                projectHomeDirectory: workspace.ProjectHomeDirectoryOrNull,
                focusedRunBinding: new(build.Environment, runId)
                {
                    ReplayObservedMainSha = GateToolResolutionPreflight.Current is null ? null : main
                });
            partition.AssertGoalBranchesUnchanged();
            var interpreted = ConductorAcceptanceCohortFocusedAttribution.Interpret(result, selection);
            if (CheckExecution(result, interpreted) is { } refused)
                return RetainRefusal(workspace.OrchestratorDirectory, runId, prefix.Count, refused,
                    result.Checks.SelectMany(check => check.TestResultPaths ?? []).ToArray());
            if (CheckTree(tree, MergeTrainReproductionTree.Read(partition.Path), beforeRun: false) is { } changedTree)
                return new(null, interpreted.TestResultPaths, runId, changedTree);
            // A fresh build scope and TRX codebase bind even a main-only run to its own tree/output.
            var candidate = prefix.LastOrDefault()?.CandidateRevision ?? main;
            var representative = new MergeTrainMemberBinding(diagnosticGoal, candidate, candidate, [], [],
                ChangeRiskTier.Behavior, ConductorTransitionDecision.Auto,
                "Clean", "NoConflictsDetected", BriefVersion: 1);
            var provenance = new MergeTrainReproductionProvenance(main, candidate, partition.TreeRevision, tree,
                build.Environment.ArtifactsPath, result.Checks.Select(check => check.ArtifactsPath ?? "").ToArray(),
                AcceptanceTrxCodeBaseReader.Read(interpreted.TestResultPaths));
            var read = ReadExecution(interpreted.TestResultPaths, runId, provenance, representative, main);
            if (read.Unavailable is not null) return read;
            // Build output is disposable; routed evidence must remain readable after cleanup.
            var evidenceRoot = Path.Combine(workspace.OrchestratorDirectory, "acceptance-gate-attempts", runId);
            Directory.CreateDirectory(evidenceRoot);
            var paths = interpreted.TestResultPaths.Select((source, index) =>
            {
                var destination = Path.Combine(evidenceRoot, $"prefix-{prefix.Count}-{index}.trx");
                File.Copy(source, destination, overwrite: false);
                return destination;
            }).ToArray();
            return read with { TrxPaths = paths };
        };

    internal static M8.Unavailability? CheckTree(string expected, string? observed, bool beforeRun) =>
        expected == observed ? null : new(beforeRun ? "partition-tree-mismatch-before-run" : "partition-tree-changed-during-run",
            new Dictionary<string, string> { ["expectedTree"] = expected, ["observedTree"] = observed ?? "" });

    internal static M8.Unavailability? CheckExecution(FocusedEvidenceRunResult result,
        ConductorCohortFocusedPassResult interpreted)
    {
        var notRun = result.Arms?.SelectMany(arm => arm.NotRunSelections ?? []).ToArray() ?? [];
        var reason = result.OutcomeReason switch
        {
            FindingEvidenceOutcomeReason.ApparatusFailure => "focused-run-apparatus-failure",
            _ when notRun.Length > 0 => "focused-run-not-run-selections",
            FindingEvidenceOutcomeReason.CandidateInconclusive => "focused-run-inconclusive",
            _ when interpreted.Kind != ConductorCohortFocusedPassKind.Executed => "focused-run-not-executed",
            _ => null
        };
        return reason is null ? null : new(reason, new Dictionary<string, string>
        {
            ["outcomeReason"] = result.OutcomeReason?.ToString() ?? "",
            ["interpretation"] = interpreted.Kind.ToString(),
            ["notRunSelections"] = JsonSerializer.Serialize(notRun),
            ["checks"] = JsonSerializer.Serialize(result.Checks.Select(check => new
            {
                check.Name, check.ExitCode, check.ExecutedTestCount, check.FailureClassification,
                Predicate = check.CompletionDecision?.FailedPredicate
            })),
            ["summary"] = result.Summary,
            ["checkOutputTails"] = JsonSerializer.Serialize(result.Checks.Select(check => new
            {
                name = check.Name,
                outputTail = check.OutputTail is { Length: > 4000 } tail ? tail[^4000..] : check.OutputTail
            }))
        });
    }

    internal static MergeTrainPrefixBisection.RunResult RetainRefusal(string orchestratorDirectory, string runId,
        int prefixCount, M8.Unavailability refusal, IReadOnlyList<string> reportedTrx)
    {
        var root = Path.Combine(orchestratorDirectory, "acceptance-gate-attempts", runId);
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "refusal.json"),
                JsonSerializer.Serialize(new { reason = refusal.Reason, evidence = refusal.Evidence }));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Diagnostic failures must preserve the original refusal and allow independent TRX copies.
        }

        var paths = reportedTrx.ToArray();
        for (var index = 0; index < paths.Length; index++)
        {
            var destination = Path.Combine(root, $"prefix-{prefixCount}-{index}.trx");
            try
            {
                File.Copy(paths[index], destination, overwrite: false);
                paths[index] = destination;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                // Keep the reported path when this copy failed.
            }
        }
        return new(null, paths, runId, refusal);
    }

    internal static MergeTrainPrefixBisection.RunResult ReadExecution(IReadOnlyList<string> paths, string runId,
        MergeTrainReproductionProvenance provenance, MergeTrainMemberBinding representative, string main)
    {
        if (MergeTrainReproductionEvidenceCheck.InvalidReason(provenance, representative, main) is { } invalid)
            return new(null, paths, runId, new("invalid-provenance", new Dictionary<string, string>
            {
                ["invalidReason"] = invalid, ["provenance"] = JsonSerializer.Serialize(provenance), ["trx"] = string.Join(",", paths)
            }));
        var execution = MergeTrainFocusedRecheckRunner.ReadExecution(paths);
        return execution is not null ? new(execution with { Provenance = provenance }, paths, runId) :
            new(null, paths, runId, new("unreadable-execution",
                new Dictionary<string, string> { ["trx"] = string.Join(",", paths),
                    ["provenance"] = JsonSerializer.Serialize(provenance) }));
    }

    private static AcceptanceCohortWorkspace Compose(OrchestratorWorkspace workspace, string main,
        IReadOnlyList<MergeTrainMemberBinding> prefix, GoalWorktreeCleanupHooks cleanupHooks)
    {
        if (prefix.Count == 1)
        {
            var member = prefix[0];
            return GoalWorktrees.CreateAcceptancePartitionWorkspace(workspace.ExecutionDirectory, main,
                new(member.GoalId, member.BranchRevision, member.CandidateRevision, member.LandingPaths,
                    member.ResourceKeys, member.ChangeRiskTier, member.AutoPromotionDisposition,
                    member.MergeStatus, member.MergeReason, member.BriefVersion),
                workspace.IntegrationBranch, cleanupHooks, requireCurrentMain: false);
        }
        if (prefix.Count > 1)
        {
            var train = GoalWorktrees.CreateMergeTrainWorkspace(workspace.ExecutionDirectory, main, prefix,
                workspace.IntegrationBranch, cleanupHooks);
            if (train.Ejections.Count > 0 || train.Members.Count != prefix.Count)
            {
                train.Dispose();
                throw new InvalidOperationException("Prefix composition lost a member.");
            }
            // Both disposable types use git worktree removal and the same cleanup-debt seam.
            return new(workspace.ExecutionDirectory, train.Path, train.CommitRevision, train.TreeRevision,
                train.OriginalBranchRevisions, cleanupHooks);
        }
        var path = Path.Combine(workspace.ExecutionDirectory, GoalWorktrees.DirectoryName, "p-" + Guid.NewGuid().ToString("N")[..12]);
        var added = GitCli.Run(workspace.ExecutionDirectory, "worktree", "add", "--detach", path, main);
        if (added.ExitCode != 0) throw new InvalidOperationException("Main baseline worktree unavailable: " + added.Error);
        var baseline = new AcceptanceCohortWorkspace(workspace.ExecutionDirectory, path, main,
            GoalWorktrees.ResolveRequiredRef(path, "HEAD^{tree}"), new Dictionary<GoalId, string>(), cleanupHooks);
        try
        {
            AcceptanceWorkspaceIntegrityPreparer.Prepare(path);
            return baseline;
        }
        catch { baseline.Dispose(); throw; }
    }
}
