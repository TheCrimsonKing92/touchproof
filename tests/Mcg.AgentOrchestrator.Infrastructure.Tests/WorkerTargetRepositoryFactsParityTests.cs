using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

[Xunit.Collection("IsolatedProcessSpawningShardC")]
[LiveTreeStructural]
public sealed class WorkerTargetRepositoryFactsParityTests : WorkerDispatchTestSupport
{
    private static readonly GoalId GoalKey = new("1234567890abcdef1234567890abcdef");
    private static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-06-27T12:00:00Z");

    [Fact]
    public void ModelSelectionSubscriptionPreparationCallsSupplyRepositoryFacts()
    {
        var path = Path.Combine(InfrastructureTestSupport.FindRepositoryRoot(), "tests",
            "Mcg.AgentOrchestrator.Infrastructure.Tests", "WorkerDispatchTestsModelSelection.cs");
        var missing = SubscriptionCallsWithoutFacts(File.ReadAllText(path));

        // These tests seed real repositories and exercise dispatch against their live git state.
        string[] realGitTests =
        [
            nameof(WorkerDispatchTestsModelSelection.WorkerProfileDispatcherTemplateConformingReviewerResultKeepsHaiku),
            nameof(WorkerDispatchTestsModelSelection.WorkerProfileDispatcherReviewerGuardrailRequiresVerdictAndBlockersBeforeLightRetry),
            nameof(WorkerDispatchTestsModelSelection.ReviewerSubscriptionDispatchUsesXhighReasoningOnlyForHighRiskIntakeLabels),
            nameof(WorkerDispatchTestsModelSelection.SubscriptionDispatchOverrideProfileReplacesAgentDefault),
            nameof(WorkerDispatchTestsModelSelection.SubscriptionDispatchOverrideReasoningBeatsAgentDefault),
            nameof(WorkerDispatchTestsModelSelection.SubscriptionDispatchEmitsFirstClassSubscriptionAliasAndReasoning)
        ];
        Assert.Empty(missing.Except(realGitTests));
        Assert.Empty(realGitTests.Except(missing));
    }

    [Fact]
    public void SubscriptionPreparationGuardFlagsCallWithoutRepositoryFacts()
    {
        const string source = """
            class Fixture
            {
                public void FixtureMissingFacts()
                {
                    WorkerProfileDispatcher.PrepareSubscriptionTask(task, repositoryFacts: facts);
                    WorkerProfileDispatcher.PrepareSubscriptionTask(
                        Nested(repositoryFacts: facts), "repositoryFacts:", /* repositoryFacts: facts */
                        commandExists: _ => true);
                    // WorkerProfileDispatcher.PrepareSubscriptionTask(task);
                }
            }
            """;
        Assert.Equal("FixtureMissingFacts", Assert.Single(SubscriptionCallsWithoutFacts(source)));
    }

    private static IEnumerable<string> SubscriptionCallsWithoutFacts(string source)
    {
        var root = CSharpSyntaxTree.ParseText(source).GetRoot();
        foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var name = call.Expression switch
            {
                MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
                IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
                _ => null
            };
            if (name == nameof(WorkerProfileDispatcher.PrepareSubscriptionTask) &&
                !call.ArgumentList.Arguments.Any(argument => argument.NameColon?.Name.Identifier.ValueText == "repositoryFacts"))
            {
                yield return call.Ancestors().OfType<MethodDeclarationSyntax>().First().Identifier.ValueText;
            }
        }
    }

    [Theory]
    [InlineData(AgentRole.Planner)]
    [InlineData(AgentRole.Developer)]
    public void UnavailablePreservesDispatchAndRemovesTargetReads(AgentRole role)
    {
        var baseline = Prepare(Marker(), role);
        var supplied = Prepare(Marker(), role, WorkerTargetRepositoryFacts.Unavailable);
        AssertParity(baseline, supplied);
        Assert.DoesNotContain("Current target context:", baseline.Prompt, StringComparison.Ordinal);
        Assert.Contains("branch", baseline.Commands);
        Assert.DoesNotContain("branch", supplied.Commands);
        Assert.Contains(baseline.Arguments, args => args is [.., "branch", "--show-current"]);
        Assert.Contains(baseline.Arguments, args => args is [.., "rev-parse", "HEAD"]);
        Assert.Contains(baseline.Arguments, args => args is [.., "rev-parse", "main"]);
        Assert.DoesNotContain(supplied.Arguments, args => args is
            [.., "branch", "--show-current"] or [.., "rev-parse", "HEAD" or "main"] or
            [.., "rev-parse", "--verify", "HEAD" or "main"]);
        Assert.True(supplied.Commands.Count(c => c == "rev-parse") < baseline.Commands.Count(c => c == "rev-parse"));
        AssertContained(baseline.Commands, supplied.Commands);
        AssertContained(baseline.Arguments.Select(args => JsonSerializer.Serialize(args)),
            supplied.Arguments.Select(args => JsonSerializer.Serialize(args)));
        Assert.Contains(baseline.Commands, command => command is "status" or "diff");
        Assert.DoesNotContain(supplied.Commands, command => command is "status" or "diff");
        Assert.DoesNotContain(supplied.Arguments, args => args.Contains("status") || args.Contains("diff"));

        var noMarker = Directory.CreateDirectory(Path.Combine(CreateTempDirectory(), "repo")).FullName;
        var git = new WorkerGitContext();
        Assert.Equal(git.BuildDiffSummary(noMarker).Replace(noMarker, Path.Combine("<root>", "repo"), StringComparison.Ordinal),
            supplied.DiffSummary);
        Assert.Equal(git.ReadChangedFilesForTestImpact(noMarker), WorkerTargetRepositoryFacts.Unavailable.ChangedFiles);
        AssertArtifactParity(baseline, supplied);
    }

    [Fact]
    public void SuppliedChangedFilesAndDiffSummaryMatchDefaultGitPathOnRealWorktree()
    {
        var first = RealWorktree();
        var second = RealWorktree();
        var firstDirectory = GoalWorktrees.Ensure(first.Root, GoalKey);
        var secondDirectory = GoalWorktrees.Ensure(second.Root, GoalKey);
        const string tracked = "seed.txt";
        const string untracked = "dispatch-parity.cs";
        foreach (var directory in new[] { firstDirectory, secondDirectory })
        {
            File.AppendAllText(Path.Combine(directory, tracked), "tracked edit\n");
            File.WriteAllText(Path.Combine(directory, untracked), "// untracked edit\n");
        }

        var git = new WorkerGitContext();
        var files = git.ReadChangedFilesForTestImpact(secondDirectory);
        var facts = second.Facts with
        {
            ChangedFiles = files,
            DiffSummary = WorkerGitContext.ReadDiffSummarySections(secondDirectory)
        };
        var baseline = Prepare(first.Root, AgentRole.Developer);
        var supplied = Prepare(second.Root, AgentRole.Developer, facts);

        Assert.Contains(tracked, files);
        Assert.Contains(untracked, files);
        Assert.Equal(git.ReadChangedFilesForTestImpact(firstDirectory), facts.ChangedFiles);
        Assert.Contains(baseline.Arguments, args => args is [.., "diff", "--name-status", "HEAD", "--"]);
        Assert.Contains(baseline.Arguments, args => args is [.., "diff", "--stat", "HEAD", "--"]);
        Assert.Contains(tracked, baseline.DiffSummary, StringComparison.Ordinal);
        Assert.Contains(untracked, baseline.DiffSummary, StringComparison.Ordinal);
        Assert.DoesNotContain("git data unavailable", baseline.DiffSummary, StringComparison.Ordinal);
        Assert.DoesNotContain(supplied.Arguments, args => args is [.., "status", "--short"] or
            [.., "diff", "--name-only" or "--name-status" or "--stat", "HEAD", "--"]);
        AssertParity(baseline, supplied);
        AssertArtifactParity(baseline, supplied);
    }

    [Fact]
    public void KnownMatchesRealWorktree()
    {
        var first = RealWorktree();
        var second = RealWorktree();
        Assert.Equal(first.Facts, second.Facts);
        var baseline = Prepare(first.Root, AgentRole.Tester);
        var supplied = Prepare(second.Root, AgentRole.Tester, second.Facts);
        AssertParity(baseline, supplied);
        Assert.Contains($"- Branch: {second.Facts.BranchName}", supplied.Prompt, StringComparison.Ordinal);
        Assert.Contains($"- HEAD commit: {second.Facts.HeadCommit}", supplied.Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("branch", supplied.Commands);
    }

    [Fact]
    public void SuppliedBranchAndHeadOverrideTheSameWorktree()
    {
        var (root, real) = RealWorktree();
        var other = WorkerTargetRepositoryFacts.Known("typed-branch", new string('a', 40), real.MainIdentity);
        Assert.NotEqual(real.BranchName, other.BranchName);
        Assert.NotEqual(real.HeadCommit, other.HeadCommit);
        var supplied = Prepare(root, AgentRole.Developer, other);
        var baseline = Prepare(root, AgentRole.Developer);
        Assert.Contains($"- Branch: {other.BranchName}", supplied.Prompt, StringComparison.Ordinal);
        Assert.Contains($"- HEAD commit: {other.HeadCommit}", supplied.Prompt, StringComparison.Ordinal);
        Assert.Contains($"- Branch: {real.BranchName}", baseline.Prompt, StringComparison.Ordinal);
        Assert.Contains($"- HEAD commit: {real.HeadCommit}", baseline.Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void ReviewerRetainsPinnedHeadWhenBranchIsUnavailable()
    {
        var parent = new string('b', 40);
        var scope = new ReviewerChangedFileScope(parent, parent, new string('c', 40), []);
        var baseline = Prepare(Marker(), AgentRole.Reviewer, scope: scope);
        var supplied = Prepare(Marker(), AgentRole.Reviewer, WorkerTargetRepositoryFacts.Unavailable, scope);
        AssertParity(baseline, supplied);
        Assert.Contains("branch", baseline.Commands);
        Assert.Contains($"- HEAD commit: {scope.CandidateCommit}", supplied.Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("- Branch:", supplied.Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void GoalReadyBatchUnavailableFactsMatchesStaticPathWithoutGit()
    {
        var agents = new[]
        {
            TestSubscriptionAgent("researcher", "Researcher", AgentRole.Researcher),
            TestSubscriptionAgent("planner", "Planner", AgentRole.Planner)
        };
        var profiles = new WorkerProfileCatalog(
        [
            new WorkerProfile("test-subscription", "worker --model {subscriptionModelName} --reasoning {subscriptionReasoningEffort} --prompt {promptPath} --cd {workingDirectory}")
        ]);
        var sandbox = new WorkerSandboxOptions(false, WorkerSandboxOptions.DefaultAccount, WorkerSandboxOptions.DefaultCredentialTarget);
        var facts = WorkerTargetRepositoryFacts.Unavailable;
        var actual = Dispatch();
        Assert.DoesNotContain(actual.Result.Commands, command => command is "branch" or "symbolic-ref");
        Assert.DoesNotContain(actual.Result.Arguments, args => args is
            [.., "rev-parse", "HEAD" or "main"] or [.., "rev-parse", "--verify", "HEAD" or "main"]);
        Assert.DoesNotContain("Current target context:", actual.Result.Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("- Branch:", actual.Result.Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("- HEAD commit:", actual.Result.Prompt, StringComparison.Ordinal);
        Assert.Equal(WorkTaskStatus.Running, actual.Result.Status);
        var expected = Dispatch(actual.DispatchedAt).Result;
        Assert.Empty(actual.Result.Commands);
        Assert.Empty(actual.Result.Arguments);
        Assert.Empty(expected.Commands);
        Assert.Empty(expected.Arguments);
        AssertParity(expected, actual.Result);

        (Snapshot Result, DateTimeOffset DispatchedAt) Dispatch(DateTimeOffset? staticAt = null)
        {
            var root = CreateTempDirectory();
            // A .git marker would trigger independent changed-file and diff probes.
            var directory = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
            var workspace = CreateRefinedWorkspace(root);
            var home = OrchestratorHome.ForInstallRoot(root);
            var kernel = new AgentOrchestratorKernel(new TestClock(At));
            var task = new TaskSpec(new TaskId("abcdef1234567890abcdef1234567890"), "Check dispatch parity.", AgentRole.Planner);
            var researcher = new TaskSpec(new TaskId("1234567890abcdef1234567890abcdef"), "Survey the repository.", AgentRole.Researcher);
            var goal = kernel.CreateGoal(GoalKey, "Check dispatch parity", [researcher, task]);
            MarkGoalRefined(kernel, goal);
            kernel.ActivateGoal(goal.Id, agents);
            // Give the sole ready Planner durable research so it needs no fresh git source inventory.
            kernel.ReportTaskProgress(goal.Id, researcher.Id, WorkTaskStatus.Running, "Research started.");
            CompleteResearcherArtifact(kernel, goal);
            Assert.Equal(WorkTaskStatus.Completed, researcher.Status);

            WorkerProfileReadyBatchResult batch;
            var arguments = new ConcurrentQueue<string[]>();
            using var launches = new GoalRepositoryWorktreeProvisionerFixtureSeedTests.GitLaunches();
            using var recorder = new ArgumentRecorder(info => arguments.Enqueue(info.ArgumentList.ToArray()));
            if (staticAt is { } dispatchedAt)
            {
                batch = WorkerProfileDispatcher.PrepareSubscriptionReadyBatch(
                    kernel, goal, agents, profiles, workspace.PromptDirectory, directory, dispatchedAt,
                    sandboxOptions: sandbox, integrationBranch: workspace.IntegrationBranch,
                    claudeAuthProbe: DispatcherProviderProbeFakes.SignedInClaudeCli,
                    commandExists: DispatcherProviderProbeFakes.ProviderCommandsPresent,
                    orchestratorSkillDirectory: Path.Combine(home.InstallRootDirectory, ".agents", "skills"),
                    targetHome: WorkerTargetHomeFactory.For(home, workspace),
                    backlogStorePath: workspace.BacklogStorePath, workerTools: GoalDispatchOperations.CreateWorkerToolsInstaller(home),
                    repositoryFacts: facts);
            }
            else
            {
                var operations = new GoalDispatchOperations(resolveHome: _ => home,
                    resolveWorkerDirectory: (_, _) => directory);
                batch = operations.SubscriptionDispatchReadyBatch(kernel, workspace, goal, agents, profiles,
                    sandboxOptions: sandbox, repositoryFacts: facts);
            }
            var commands = launches.Commands;

            var prepared = Assert.Single(batch.Dispatches);
            Assert.Equal(task.Id, prepared.Task.Id);
            var dispatch = task.LastDispatch!;
            // Each preparation generates its own nonce, even at the same dispatch time.
            var promptName = Path.GetFileName(prepared.PromptPath);
            var nonce = promptName.Split('-')[3];
            Assert.Matches("^[0-9a-f]{8}$", nonce);
            var command = dispatch.Command.Replace(promptName,
                promptName.Replace($"-{nonce}-", "-<nonce>-", StringComparison.Ordinal), StringComparison.Ordinal);
            string Normalize(string value) => value.ReplaceLineEndings("\n").Replace(root, "<root>", StringComparison.Ordinal)
                .Replace(root.Replace('\\', '/'), "<root>", StringComparison.Ordinal);
            var context = Path.Combine(directory, ".orchestrator-context", goal.Id.Value);
            string Artifact(string name) => Normalize(File.ReadAllText(Path.Combine(context, name)));
            var report = Path.Combine(context, "subscription-preflight.md");
            var snapshot = new Snapshot(Normalize(File.ReadAllText(prepared.PromptPath)), Normalize(command),
                dispatch.ModelName, dispatch.ReasoningEffort, Normalize(File.ReadAllText(report)),
                task.Status,
                goal.Timeline.Where(e => e.TaskId == task.Id).Select(e => e.Kind).ToArray(), commands, arguments.ToArray(),
                Artifact("diff-summary.md"), Artifact("deterministic-verification.md"), Artifact("workflow-brokers.md"));
            return (snapshot, dispatch.DispatchedAt);
        }
    }

    [Fact]
    public void GoalReadyBatchWithoutFactsReadsSeededWorktreeBranchAndHead()
    {
        var (root, facts) = RealWorktree();
        var workspace = CreateRefinedWorkspace(root);
        var kernel = new AgentOrchestratorKernel(new TestClock(At));
        var task = new TaskSpec(new TaskId("abcdef1234567890abcdef1234567890"), "Check target context.", AgentRole.Planner);
        var goal = kernel.CreateGoal(GoalKey, "Check target context", [task]);
        MarkGoalRefined(kernel, goal);
        var agents = new[] { TestSubscriptionAgent("planner", "Planner", AgentRole.Planner) };
        kernel.ActivateGoal(goal.Id, agents);
        var profiles = new WorkerProfileCatalog(
        [
            new WorkerProfile("test-subscription", "worker --model {subscriptionModelName} --reasoning {subscriptionReasoningEffort} --prompt {promptPath} --cd {workingDirectory}")
        ]);
        var sandbox = new WorkerSandboxOptions(false, WorkerSandboxOptions.DefaultAccount, WorkerSandboxOptions.DefaultCredentialTarget);
        var operations = new GoalDispatchOperations(resolveHome: _ => OrchestratorHome.ForInstallRoot(root));
        var batch = operations.SubscriptionDispatchReadyBatch(kernel, workspace, goal, agents, profiles, sandboxOptions: sandbox);
        var prompt = File.ReadAllText(Assert.Single(batch.Dispatches).PromptPath);
        Assert.Contains($"- Branch: {facts.BranchName}", prompt, StringComparison.Ordinal);
        Assert.Contains($"- HEAD commit: {facts.HeadCommit}", prompt, StringComparison.Ordinal);
    }

    private static string Marker()
    {
        var directory = Directory.CreateDirectory(Path.Combine(CreateTempDirectory(), "repo")).FullName;
        File.WriteAllText(Path.Combine(directory, ".git"), "gitdir: ..");
        return directory;
    }

    private static (string Root, WorkerTargetRepositoryFacts Facts) RealWorktree()
    {
        var root = CreateSeededDispatchRepository();
        var directory = GoalWorktrees.Ensure(root, GoalKey);
        return (root, WorkerTargetRepositoryFacts.Known(ReadGit(directory, ["branch", "--show-current"]),
            ReadGit(directory, ["rev-parse", "HEAD"]), ReadGit(directory, ["rev-parse", "main"])));
    }

    private sealed record Snapshot(string Prompt, string Command, string? Model, string? Effort,
        string Findings, WorkTaskStatus Status, ProgressKind[] Events, string[] Commands, string[][] Arguments,
        string DiffSummary, string DeterministicVerification, string WorkflowBrokers);

    private static Snapshot Prepare(string root, AgentRole role, WorkerTargetRepositoryFacts? facts = null,
        ReviewerChangedFileScope? scope = null)
    {
        var marker = File.Exists(Path.Combine(root, ".git"));
        var directory = marker ? root : GoalWorktrees.Ensure(root, GoalKey);
        var fixtureRoot = marker ? Path.GetDirectoryName(root)! : root;
        string Normalize(string value) => value.Replace(fixtureRoot, "<root>", StringComparison.Ordinal)
            .Replace(fixtureRoot.Replace('\\', '/'), "<root>", StringComparison.Ordinal);
        var kernel = new AgentOrchestratorKernel(new TestClock(At));
        var task = new TaskSpec(new TaskId("abcdef1234567890abcdef1234567890"), "Check dispatch parity.", role);
        var goal = kernel.CreateGoal(GoalKey, "Check dispatch parity", [task]);
        var agent = new AgentDefinition(new AgentId("fixture"), "Fixture", role,
            new ModelProfile("OpenAI", "fixture-model", ModelCapability.Text, SubscriptionMode.ApiKey, "low"),
            ExecutionPolicy: AgentExecutionPolicy.SubscriptionOnly,
            Subscription: new SubscriptionLaunchProfile("fixture", "fixture-model", "low"),
            IsProviderRoutingConstrained: true);
        kernel.ActivateGoal(goal.Id, [agent]);
        var profile = new WorkerProfile("fixture", "worker --model {subscriptionModelName} --reasoning {subscriptionReasoningEffort} --cd {workingDirectory}");
        var profiles = new WorkerProfileCatalog([profile]);
        var promptRoot = Path.Combine(fixtureRoot, "prompts");
        var sandbox = new WorkerSandboxOptions(false, WorkerSandboxOptions.DefaultAccount, WorkerSandboxOptions.DefaultCredentialTarget);
        var arguments = new ConcurrentQueue<string[]>();
        WorkerProfileDispatchResult result;
        string[] commands;
        using (var launches = new GoalRepositoryWorktreeProvisionerFixtureSeedTests.GitLaunches())
        using (var recorder = new ArgumentRecorder(info => arguments.Enqueue(
            [Normalize(info.FileName), .. info.ArgumentList.Select(Normalize)])))
        {
            result = marker && role is AgentRole.Planner or AgentRole.Developer
                ? WorkerProfileDispatcher.PrepareSubscriptionTask(kernel, goal, task, [agent], profiles,
                    promptRoot, directory, At, sandboxOptions: sandbox, commandExists: _ => true,
                    claudeAuthProbe: DispatcherProviderProbeFakes.SignedInClaudeCli, repositoryFacts: facts)
                : WorkerProfileDispatcher.PrepareTask(kernel, goal, task, new WorkerProfile("codex-cli", "codex exec --sandbox workspace-write --cd {workingDirectory}"),
                    promptRoot, directory, At,
                    modelName: "fixture-model", reasoningEffort: "low", sandboxOptions: sandbox,
                    reviewerScope: scope, reviewerMergeTreeClean: true, reviewerMergeTreeConflictPaths: [],
                    reviewerMergeTreeTotalConflictPathCount: 0, repositoryFacts: facts);
            commands = launches.Commands;
        }

        var dispatch = task.LastDispatch!;
        var context = Path.Combine(directory, ".orchestrator-context", goal.Id.Value);
        string Artifact(string name) => Normalize(File.ReadAllText(Path.Combine(context, name)));
        var report = Path.Combine(context, "subscription-preflight.md");
        if (marker && role is AgentRole.Planner or AgentRole.Developer)
            Assert.True(File.Exists(report), report);
        return new Snapshot(Normalize(File.ReadAllText(result.PromptPath)), Normalize(dispatch.Command),
            dispatch.ModelName, dispatch.ReasoningEffort, File.Exists(report) ? Normalize(File.ReadAllText(report)) : "",
            task.Status, goal.Timeline.Where(e => e.TaskId == task.Id).Select(e => e.Kind).ToArray(),
            commands, arguments.ToArray(), Artifact("diff-summary.md"),
            Artifact("deterministic-verification.md"), Artifact("workflow-brokers.md"));
    }

    private static void AssertArtifactParity(Snapshot baseline, Snapshot supplied)
    {
        Assert.Equal(baseline.DiffSummary, supplied.DiffSummary);
        Assert.Equal(baseline.DeterministicVerification, supplied.DeterministicVerification);
        Assert.Equal(baseline.WorkflowBrokers, supplied.WorkflowBrokers);
    }

    private static void AssertParity(Snapshot baseline, Snapshot supplied)
    {
        Assert.Equal(baseline.Prompt, supplied.Prompt);
        Assert.Equal(baseline.Command, supplied.Command);
        Assert.Equal(baseline.Model, supplied.Model);
        Assert.Equal(baseline.Effort, supplied.Effort);
        Assert.Equal(baseline.Findings, supplied.Findings);
        Assert.Equal(baseline.Status, supplied.Status);
        Assert.Equal(baseline.Events, supplied.Events);
    }

    private static void AssertContained(IEnumerable<string> baseline, IEnumerable<string> supplied)
    {
        var remaining = baseline.ToList();
        foreach (var launch in supplied)
            Assert.True(remaining.Remove(launch), $"Additional launch {launch}");
    }

    private sealed class ArgumentRecorder : IDisposable
    {
        private readonly AsyncLocal<bool> active = new();
        private readonly Action<ProcessStartInfo>? previous;
        private readonly Action<ProcessStartInfo> observer;

        internal ArgumentRecorder(Action<ProcessStartInfo> record)
        {
            Action<ProcessStartInfo>? prior;
            Action<ProcessStartInfo> wrapper;
            do
            {
                prior = Volatile.Read(ref GitCli.StartedInfoObserver);
                var captured = prior;
                wrapper = info =>
                {
                    if (active.Value) record(info);
                    captured?.Invoke(info);
                };
            } while (!ReferenceEquals(Interlocked.CompareExchange(ref GitCli.StartedInfoObserver, wrapper, prior), prior));
            previous = prior;
            observer = wrapper;
            active.Value = true;
        }

        public void Dispose()
        {
            active.Value = false;
            Interlocked.CompareExchange(ref GitCli.StartedInfoObserver, previous, observer);
        }
    }
}
