using System.Text.Json;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

internal sealed class MultiRepositoryAcceptanceGateFixture : IDisposable
{
    internal GoalRepositoriesTestFixture Repositories { get; } = new(useAcceptanceGateSeed: true);
    internal Goal Goal { get; }
    internal string HomeWorktree { get; }
    internal string SecondaryWorktree { get; }
    internal string SecondaryManifest { get; }
    internal List<(string Key, string Directory)> Calls { get; } = [];
    internal bool FailSecondary { get; set; }
    internal bool FailHome { get; set; }
    internal Action<string>? OnCheck { get; set; }
    internal List<string> RetryMessages { get; } = [];
    internal int LandingCalls { get; private set; }
    internal Func<LandingResult>? HomeLanding { get; set; }
    internal IGoalAcceptanceVerifier Verifier { get; }
    internal MultiRepositoryAcceptanceGate Gate { get; }

    internal MultiRepositoryAcceptanceGateFixture()
    {
        var projectHome = MultiRepositoryProjectVerifier.ProjectHome(Repositories.Registry, "crosswalk");
        Directory.CreateDirectory(projectHome);
        SecondaryManifest = Path.Combine(projectHome, "acceptance-manifest.json");
        File.WriteAllText(SecondaryManifest, Manifest("secondary check", "--version"));
        Goal = Repositories.CreateGoal();
        HomeWorktree = Repositories.CreateHomeWorktree(Goal);
        SecondaryWorktree = Repositories.CreateCrosswalkWorktree(Goal);
        Assert.False(File.Exists(Path.Combine(SecondaryWorktree, "config", "acceptance-manifest.json")));
        CommitTrackedChange(HomeWorktree, "fixture home change\n");
        CommitTrackedChange(SecondaryWorktree, "fixture secondary change\n");
        ConductorDriverTests.PassVerification(Repositories.Kernel, Goal, Goal.Tasks.Single());
        Verifier = new GoalAcceptanceVerifier(new GoalAcceptanceVerifierTestOverrides
        {
            BuildStorageRootForTests = new DotnetBuildStorageRoot(Path.Combine(Repositories.Home.Root, "dotnet"))
        }, (arguments, directory, _, _) =>
        {
            Assert.Equal("dotnet", arguments[0]);
            var key = arguments.Contains("--info") ? "default" : "crosswalk";
            Assert.Contains(key == "default" ? "--info" : "--version", arguments);
            Calls.Add((key, directory));
            OnCheck?.Invoke(key);
            var failed = key == "default" ? FailHome : FailSecondary;
            return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(failed ? 1 : 0,
                failed ? "fixture check failed" : "fixture check passed"));
        });
        Gate = new(Repositories.Workspace, Repositories.Registry, Verifier);
    }

    internal ConductorDriver Driver()
    {
        var kernel = Repositories.Kernel;
        var driver = new ConductorDriver(goal =>
        {
            var journal = GoalOperationJournal.Read(Repositories.Home.CheckoutPath, goal.Id);
            return new GoalLifecycleFacts(Directory.Exists(HomeWorktree), IsMerged: GoalOperationJournal.HasCompletedLandingEvidence(journal),
                IsRecorded: GoalOperationJournal.HasCompletedRecordEvidence(journal), IsCleanedUp: GoalOperationJournal.HasCompletedCleanupEvidence(journal));
        }, () => 0, _ => HomeWorktree,
            _ => DispatchStartOutcome.Started(), null, null, _ => RunHome(), null,
            (goal, task, message) => { RetryMessages.Add(message); return kernel.RetryTaskAutomatically(goal, task, message, RetryCause.CriterionEvidenceOwnerMismatch); },
            null, kernel.RecordCriterionRetryFeedback, null,
            _ => throw new InvalidOperationException("Multi-repository acceptance must not rebase a single branch."),
            (goal, policy) => { LandingCalls++; return HomeLanding?.Invoke()
                ?? LandingExecutor.Execute(kernel, goal, Repositories.Workspace, policy); },
            null, goal => GoalOperationJournal.Completed(Repositories.Home.CheckoutPath, goal, "conductor:record"),
            goal => GoalWorktrees.Remove(Repositories.Home.CheckoutPath, goal.Id),
            (_, _, _) => { }, _ => null,
            recordAcceptanceFailure: (goal, checks, branch, main) => kernel.RecordAcceptanceFailure(goal.Id, checks, branch, main),
            clearAcceptanceFailure: goal => kernel.ClearAcceptanceFailure(goal.Id),
            completeGoal: goal => kernel.CompleteGoal(goal.Id, "Fixture tuple completed."),
            parallelAcceptanceAttemptCoordinator: new(Path.Combine(Repositories.Home.Root, "attempts"), "main", runInline: true));
        ConductorGateAttention.Configure(driver, Repositories.Workspace, Verifier, _ => null, Repositories.Registry);
        return driver;
    }

    internal CliExecutionContext Context() => new(Repositories.Kernel, Repositories.Workspace,
        new InMemoryModelProviderRegistry([]), Repositories.Agents, Repositories.Profiles, null)
        { ProjectRegistry = Repositories.Registry, AcceptanceVerifier = Verifier };

    internal IDisposable ObserveLandingOrder(List<string> order)
    {
        const string mainRef = "refs/heads/main";
        return LandingExecutor.UseGitRunner((root, args) =>
        {
            var result = GitCli.Run(root, args);
            if (result.Succeeded && root == Repositories.Crosswalk.CheckoutPath && args is ["update-ref", mainRef, _, _])
                order.Add("crosswalk");
            return result;
        }, (root, input, args) =>
        {
            var result = GitCli.RunWithStandardInput(root, GitCli.DefaultTimeoutMilliseconds, input, args);
            if (result.Succeeded && root == Repositories.Home.CheckoutPath && args is ["update-ref", "--stdin"]
                && input.Split('\n').Any(line => line.StartsWith($"update {mainRef} ", StringComparison.Ordinal)))
                order.Add("default");
            return result;
        });
    }

    internal RepositoryCandidateTuple Tuple()
    {
        var candidate = GoalRepositoryCandidateIdentity.Compute(Goal, Repositories.Workspace, Repositories.Registry);
        Assert.True(RepositoryCandidateTuple.TryParse(candidate.Identity?.RepositoryTupleCanonical, out var tuple), candidate.Failure);
        return tuple!;
    }

    internal MultiRepositoryAcceptanceReceipt RecordPassingAcceptance(RepositoryCandidateTuple tuple)
    {
        var declaration = Goal.Repositories!;
        var attemptId = Guid.NewGuid().ToString("N");
        var outcomes = declaration.Keys.Select(key => new RepositoryAcceptanceOutcome(key, true,
            Gate.Store.WriteEvidence(Goal.Id, attemptId, key, new { Passed = true }), null)).ToArray();
        var bases = new MultiRepositoryIntegrationBases(Repositories.Workspace, Repositories.Registry).Capture(Goal);
        var receipt = new MultiRepositoryAcceptanceReceipt(Goal.Id, tuple.Canonical, outcomes,
            DateTimeOffset.UtcNow, bases);
        Gate.Store.Write(receipt, declaration.Repositories);
        RecordHomePassingAcceptance();
        return receipt;
    }

    internal void RecordCompensatedLandingFailure(RepositoryCandidateTuple tuple)
    {
        var crosswalk = Repositories.Crosswalk;
        var crosswalkBase = FixtureRefFileReader.Read(crosswalk.CheckoutPath, "main");
        var crosswalkCandidate = FixtureRefFileReader.Read(SecondaryWorktree, "HEAD");
        var home = Repositories.Home;
        var homeStep = new RepositoryLandingStep("default", home.CheckoutPath, "main",
            FixtureRefFileReader.Read(home.CheckoutPath, "main"), FixtureRefFileReader.Read(HomeWorktree, "HEAD"));

        // Match the topology left by tuple landing and compensation. A fast-forward
        // would omit the two-parent landing commit that production reverts.
        // The merge/revert operand resolver declines core.trustctime. The seed needs
        // it for later read-tree operations, so restore this copy before repair.
        var configPath = Path.Combine(crosswalk.CheckoutPath, ".git", "config");
        var originalConfig = File.ReadAllBytes(configPath);
        var setupConfig = Regex.Replace(System.Text.Encoding.UTF8.GetString(originalConfig),
            @"(?im)^[ \t]*trustctime[ \t]*=[ \t]*false[ \t]*\r?\n", "");
        string landed;
        try
        {
            File.WriteAllText(configPath, setupConfig);
            using var setup = InProcessGitFunnel.ServeAcceptanceFixtureSetup();
            crosswalk.Git("merge", "--no-ff", "-m", "Fixture crosswalk landing", crosswalkCandidate);
            landed = FixtureRefFileReader.Read(crosswalk.CheckoutPath, "main");
            crosswalk.Git("revert", "--no-edit", "-m", "1", landed);
        }
        finally
        {
            File.WriteAllBytes(configPath, originalConfig);
        }
        var compensation = FixtureRefFileReader.Read(crosswalk.CheckoutPath, "main");

        var store = new MultiRepositoryLandingRecordStore(Repositories.Workspace.OrchestratorDirectory);
        var crosswalkStep = new RepositoryLandingStep("crosswalk", crosswalk.CheckoutPath, "main",
            crosswalkBase, crosswalkCandidate, landed);
        store.Write(new MultiRepositoryLandingAttempt(Goal.Id, tuple.Canonical, [crosswalkStep, homeStep]));
        store.Write(new MultiRepositoryLandingFailure(Goal.Id, tuple.Canonical, "default", "IOException: fixture default landing failed",
            new Dictionary<string, IReadOnlyList<string>> { ["crosswalk"] = [compensation] }, [], DateTimeOffset.UtcNow));
    }

    internal AcceptanceVerificationSummary RunHome()
    {
        var result = AcceptanceExecutionRunner.RunAttempt(Verifier, HomeWorktree, Goal.Id, [], null, null,
            CancellationToken.None, new AcceptanceRunExecutionOptions(IntegrationBranch: "main",
                ProjectHomeDirectory: Repositories.Workspace.ProjectHomeDirectoryOrNull));
        var failed = result.Checks?.Where(check => !check.Passed).ToArray() ?? [];
        if (result.Passed)
            RecordHomePassingAcceptance();
        return AcceptanceVerificationSummary.FromVerification(result, failed, failed.Select(check => check.Name).ToArray(),
            null, null, result.TestResultPaths, null, null);
    }

    private void RecordHomePassingAcceptance() =>
        GoalOperationJournal.AcceptancePassed(Repositories.Home.CheckoutPath, Goal, "fixture:acceptance",
            FixtureRefFileReader.Read(HomeWorktree, "HEAD"), FixtureRefFileReader.Read(Repositories.Home.CheckoutPath, "main"));

    private static void CommitTrackedChange(string path, string content)
    {
        File.WriteAllText(Path.Combine(path, "example.txt"), content);
        // A fixture pathspec commit stages the selected tracked file without a separate add.
        GoalRepositoryWorktreeProvisionerFixture.Run(path, "commit", "-m", "Change example", "--", "example.txt");
    }

    internal static string Manifest(string name, string argument) => JsonSerializer.Serialize(new
    {
        version = 1, engine = new { enforceStructuralCoverage = false },
        checks = new[] { new { name, type = "command", command = "dotnet", arguments = new[] { argument } } },
        forbiddenChangedPathGlobs = Array.Empty<string>()
    });

    public void Dispose() => Repositories.Dispose();
}
