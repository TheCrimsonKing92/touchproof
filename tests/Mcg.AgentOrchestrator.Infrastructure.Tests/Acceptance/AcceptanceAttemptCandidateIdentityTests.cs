using Mcg.AgentOrchestrator.Infrastructure;
using System.Runtime.Loader;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Xunit;

namespace Mcg.AgentOrchestrator.Infrastructure.Acceptance.Tests;

// Each case owns its repositories and Git configuration. No process environment is changed.
public sealed class AcceptanceAttemptCandidateIdentityTests : IDisposable
{
    private const string Request = "Infrastructure.Tests:Alpha;Mcg.AgentOrchestrator.Infrastructure.Tests:Beta;Core.Tests:Gamma";
    private readonly CandidateRepository _repository = new();
    private readonly Goal _goal = new AgentOrchestratorKernel().CreateGoal("Capture candidate trees");

    [Fact]
    public void Different_verifier_hosts_record_the_same_tree_ids_for_the_recorded_commit()
    {
        var candidate = _repository.CreateCandidate(_goal, includeCoreProject: true);
        var worktree = _repository.Worktree(_goal);
        var sha = candidate.BranchHeadSha!;
        var expectedSource = _repository.Git(worktree, "rev-parse", $"{sha}^{{tree}}");
        var expectedProjects = new[] { CandidateRepository.CoreDirectory, CandidateRepository.InfrastructureDirectory }
            .Select(directory => _repository.Git(worktree, "rev-parse", $"{sha}:{directory}")).ToArray();
        var first = PersistAndRead(_repository.Coordinator("first"), candidate, Request);

        var source = Path.Combine(worktree, CandidateRepository.InfrastructureDirectory, "Selection.cs");
        File.WriteAllText(source, "// Next committed version");
        _repository.Git(worktree, "add", "--", source);
        _repository.Git(worktree, "commit", "-m", "Move the worktree HEAD");
        File.WriteAllText(source, "// Dirty worktree version");
        Assert.NotEqual(sha, _repository.Git(worktree, "rev-parse", "HEAD"));
        Assert.NotEqual(expectedSource, _repository.Git(worktree, "rev-parse", "HEAD^{tree}"));
        Assert.NotEqual(expectedProjects[1], _repository.Git(worktree, "rev-parse", $"HEAD:{CandidateRepository.InfrastructureDirectory}"));

        var host = new AssemblyLoadContext("candidate-provenance-verifier", isCollectible: true);
        try
        {
            var alternateApp = host.LoadFromAssemblyPath(typeof(AgentOrchestratorKernel).Assembly.Location);
            var alternateInfrastructure = host.LoadFromAssemblyPath(typeof(AcceptanceAttemptCandidateIdentityTests).Assembly.Location);
            var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(
                Path.Combine(_repository.Root, "second"), TrunkBranchName.Default, _repository.ExecutionDirectory,
                verifierAssembliesForTests: (alternateApp, alternateInfrastructure));
            var second = PersistAndRead(coordinator, candidate, Request);

            Assert.Equal(sha, first.BranchHeadSha);
            Assert.Equal(sha, second.BranchHeadSha);
            var firstVerifier = Assert.IsType<AcceptanceVerifierAssemblyIdentity>(first.VerifierAssemblyIdentity);
            var secondVerifier = Assert.IsType<AcceptanceVerifierAssemblyIdentity>(second.VerifierAssemblyIdentity);
            Assert.NotEqual(firstVerifier.App.Sha256, secondVerifier.App.Sha256);
            Assert.NotEqual(firstVerifier.Infrastructure.Sha256, secondVerifier.Infrastructure.Sha256);

            var identity = Assert.IsType<FindingEvidenceCandidateIdentity>(first.CandidateIdentity);
            Assert.Equal(identity, second.CandidateIdentity);
            Assert.Equal(expectedSource, identity.SourceTreeId);
            Assert.Null(identity.SourceTreeIdReason);
            Assert.Collection(identity.TestProjects,
                project => AssertKnownProject(project, CandidateRepository.CoreDirectory, expectedProjects[0]),
                project => AssertKnownProject(project, CandidateRepository.InfrastructureDirectory, expectedProjects[1]));
        }
        finally
        {
            host.Unload();
        }
    }

    [Theory]
    [InlineData("git-failure")]
    [InlineData("unknown-commit")]
    [InlineData("missing-worktree")]
    public void Unavailable_candidate_commit_still_creates_an_attempt(string failure)
    {
        var candidate = _repository.CreateCandidate(_goal, linkWorktree: failure != "missing-worktree");
        if (failure == "unknown-commit")
            candidate = candidate with { BranchHeadSha = new string('f', candidate.BranchHeadSha!.Length) };
        var readCount = 0;
        Func<string, string[], GitCli.GitResult>? readGit = failure == "git-failure" ? (path, _) =>
        {
            Assert.Equal(_repository.Worktree(_goal), path);
            readCount++;
            throw new IOException("Fixture Git read failure");
        } : null;
        var coordinator = _repository.Coordinator("attempts", readGit);

        var attempt = PersistAndRead(coordinator, candidate, Request);

        Assert.Equal(failure == "git-failure" ? 1 : 0, readCount);
        Assert.Equal(candidate.BranchHeadSha, attempt.BranchHeadSha);
        var identity = Assert.IsType<FindingEvidenceCandidateIdentity>(attempt.CandidateIdentity);
        AssertUnknown(identity.SourceTreeId, identity.SourceTreeIdReason);
        Assert.Collection(identity.TestProjects,
            project => AssertUnknownProject(project, CandidateRepository.CoreDirectory),
            project => AssertUnknownProject(project, CandidateRepository.InfrastructureDirectory));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Absent_or_non_tree_project_does_not_discard_other_tree_ids(bool replaceDirectoryWithFile)
    {
        var candidate = _repository.CreateCandidate(_goal, coreDirectoryIsFile: replaceDirectoryWithFile);
        var worktree = _repository.Worktree(_goal);
        var sha = candidate.BranchHeadSha!;
        // The candidate is missing the Core directory tree even when a directory exists at HEAD.
        var corePath = Path.Combine(worktree, CandidateRepository.CoreDirectory);
        if (replaceDirectoryWithFile)
            File.Delete(corePath);
        Directory.CreateDirectory(corePath);
        File.WriteAllText(Path.Combine(corePath, "Selection.cs"), "// Only at the later commit");
        _repository.Git(worktree, "add", "-A", "--", CandidateRepository.CoreDirectory);
        _repository.Git(worktree, "commit", "-m", "Add the Core project directory");

        var attempt = PersistAndRead(_repository.Coordinator("attempts"), candidate, Request + ";Unknown.Tests:Delta");

        var identity = Assert.IsType<FindingEvidenceCandidateIdentity>(attempt.CandidateIdentity);
        Assert.Equal(_repository.Git(worktree, "rev-parse", $"{sha}^{{tree}}"), identity.SourceTreeId);
        Assert.Null(identity.SourceTreeIdReason);
        Assert.Collection(identity.TestProjects,
            project =>
            {
                Assert.Equal("Unknown.Tests", project.Project);
                Assert.Null(project.DirectoryPath);
                AssertUnknown(project.TreeId, project.TreeIdReason);
            },
            project => AssertUnknownProject(project, CandidateRepository.CoreDirectory),
            project => AssertKnownProject(project, CandidateRepository.InfrastructureDirectory,
                _repository.Git(worktree, "rev-parse", $"{sha}:{CandidateRepository.InfrastructureDirectory}")));
    }

    public void Dispose() => _repository.Dispose();

    internal static ConductorParallelAcceptanceAttempt PersistAndRead(
        ConductorParallelAcceptanceAttemptCoordinator coordinator, ConductorParallelAcceptanceCandidate candidate, string request)
    {
        var created = coordinator.CreateAttemptForTests(candidate, request);
        var persisted = Assert.IsType<ConductorParallelAcceptanceAttempt>(coordinator.TryReadLatest(candidate.Goal.Id.Value));
        Assert.Equal(created.AttemptId, persisted.AttemptId);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Running, persisted.Outcome);
        return persisted;
    }

    private static void AssertKnownProject(FindingEvidenceCandidateTestProjectIdentity project, string directory, string treeId)
    {
        Assert.Equal(directory, project.DirectoryPath);
        Assert.StartsWith(directory + "/", project.Project, StringComparison.Ordinal);
        Assert.Equal(treeId, project.TreeId);
        Assert.Null(project.TreeIdReason);
    }

    private static void AssertUnknownProject(FindingEvidenceCandidateTestProjectIdentity project, string directory)
    {
        Assert.Equal(directory, project.DirectoryPath);
        AssertUnknown(project.TreeId, project.TreeIdReason);
    }

    private static void AssertUnknown(string? value, string? reason)
    {
        Assert.Null(value);
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    internal sealed class CandidateRepository : IDisposable
    {
        internal const string CoreDirectory = "tests/Mcg.AgentOrchestrator.Core.Tests";
        internal const string InfrastructureDirectory = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests";
        internal string Root { get; } = Directory.CreateTempSubdirectory("candidate-trees-").FullName;
        internal string ExecutionDirectory => Path.Combine(Root, "repo");

        internal ConductorParallelAcceptanceCandidate CreateCandidate(Goal goal, bool includeCoreProject = false,
            bool linkWorktree = true, bool coreDirectoryIsFile = false)
        {
            Directory.CreateDirectory(ExecutionDirectory);
            Git(ExecutionDirectory, "init", "-b", TrunkBranchName.Default, "--template=");
            Git(ExecutionDirectory, "config", "user.email", "fixture@example.invalid");
            Git(ExecutionDirectory, "config", "user.name", "Candidate fixture");
            Git(ExecutionDirectory, "config", "commit.gpgsign", "false");
            WriteProject(InfrastructureDirectory);
            if (includeCoreProject)
                WriteProject(CoreDirectory);
            if (coreDirectoryIsFile)
                File.WriteAllText(Path.Combine(ExecutionDirectory, CoreDirectory), "blob in place of directory");
            Git(ExecutionDirectory, "add", ".");
            Git(ExecutionDirectory, "commit", "-m", "Candidate");
            var sha = Git(ExecutionDirectory, "rev-parse", "HEAD");
            if (linkWorktree)
                Git(ExecutionDirectory, "worktree", "add", "--detach", Worktree(goal), sha);
            return ConductorParallelAcceptanceCandidate.Create(goal, 0, [], sha, null);
        }

        private void WriteProject(string directory)
        {
            var root = Directory.CreateDirectory(Path.Combine(ExecutionDirectory, directory)).FullName;
            var projectName = directory[(directory.LastIndexOf('/') + 1)..];
            File.WriteAllText(Path.Combine(root, projectName + ".csproj"), "<Project />");
            File.WriteAllText(Path.Combine(root, "Selection.cs"), "// Candidate selection");
        }

        internal string Worktree(Goal goal) => GoalWorktrees.WorktreePath(ExecutionDirectory, goal.Id);

        internal ConductorParallelAcceptanceAttemptCoordinator Coordinator(
            string directory, Func<string, string[], GitCli.GitResult>? runGit = null) =>
            new(Path.Combine(Root, directory), TrunkBranchName.Default, ExecutionDirectory,
                runInline: true, acquireStableSlotLease: (_, _) => null, candidateIdentityGitForTests: runGit);

        internal string Git(string directory, params string[] args)
        {
            var environment = new Dictionary<string, string>
            {
                ["HOME"] = Root,
                ["XDG_CONFIG_HOME"] = Root,
                ["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null",
                ["GIT_CONFIG_NOSYSTEM"] = "1",
                ["GIT_ATTR_NOSYSTEM"] = "1"
            };
            DotnetChildProfileEnvironment.Apply(environment!);
            var result = GitCli.RunDirect(directory, 15_000, environment, args);
            Assert.True(result.ProcessStarted && !result.DrainTimedOut && result.ExitCode == 0,
                $"git {string.Join(' ', args)}: {result.Error}{result.Output}");
            return result.Output.Trim();
        }

        public void Dispose()
        {
            var cleanup = TempRootJanitor.DeleteTreeWithRetry(Root);
            Assert.True(cleanup.Status is TempRootJanitorDeleteStatus.Deleted or TempRootJanitorDeleteStatus.AlreadyAbsent,
                $"Could not remove candidate fixture '{cleanup.Path}': {cleanup.ExceptionType}: {cleanup.ExceptionMessage}");
        }
    }
}
