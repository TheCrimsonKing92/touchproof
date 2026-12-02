using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

[Xunit.Collection("IsolatedProcessSpawningRemainderB")]
[Xunit.Trait("Isolation", "ProcessSpawning")]
public sealed class CandidateManifestIdentityMemoTests
{
    [Fact]
    public void UnchangedDefiningInputs_ComputeEffectivePlanIdentityOnce()
    {
        using var policy = AcceptanceShardPolicySwitches.Use(new(FullShards: false, ChangeScoped: true));
        using var fixture = new CandidateFixture();
        var calls = 0;
        var memo = new CandidateManifestIdentityMemo((path, files, home) =>
        {
            calls++;
            return GoalAcceptanceVerifier.ComputeEffectiveAcceptancePlanIdentity(path, files, home);
        });

        CandidateIdentity ReadCandidate()
        {
            Assert.True(GoalWorktrees.TryComputeCandidateIdentity(fixture.Worktree, "main", out var identity,
                out var failure, manifestIdentity: null, projectHomeDirectory: fixture.ProjectHome, memo: memo), failure);
            return Assert.IsType<CandidateIdentity>(identity);
        }

        var first = ReadCandidate();
        Assert.Equal(fixture.DirectIdentity(fixture.ChangedFiles), first.ManifestIdentity);
        Assert.Equal(1, calls);
        var second = ReadCandidate();
        Assert.Equal(first, second);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void MemoizedIdentity_MatchesDirectIdentity_AcrossFixtureCandidates()
    {
        using var policy = AcceptanceShardPolicySwitches.Use(new(FullShards: false, ChangeScoped: true));
        using var fixture = new CandidateFixture();
        var memo = new CandidateManifestIdentityMemo();
        var changedFiles = fixture.ChangedFiles;
        Assert.Equal(new[] { CandidateFixture.TestSource }, changedFiles);
        var baseline = ReadIdentity(changedFiles);
        Assert.Equal(fixture.DirectIdentity(changedFiles), baseline);

        // Same tree and changed files. The manifest resolved from project home changes independently.
        fixture.WriteProjectManifest(extraCheck: true);
        AssertVariant("manifest content", changedFiles);
        fixture.WriteProjectManifest(laneCount: 3);
        AssertVariant("lane configuration", changedFiles);
        fixture.WriteProjectManifest();
        Assert.Equal(baseline, ReadIdentity(changedFiles));

        // The source change keeps the same path list and replaces one discoverable test class.
        fixture.CommitTestVariant();
        Assert.Equal(changedFiles, fixture.ChangedFiles);
        AssertVariant("test source", changedFiles);
        fixture.RestoreBaseline();
        Assert.Equal(baseline, ReadIdentity(changedFiles));

        // A docs-only list for the same tree suppresses the dotnet check independently of the tree SHA.
        AssertVariant("changed file list", [CandidateFixture.DocsSource]);

        string ReadIdentity(IReadOnlyList<string> files) => memo.GetOrCompute(fixture.Worktree, "main", fixture.MergeBase,
            files, fixture.ProjectHome);

        void AssertVariant(string variant, IReadOnlyList<string> files)
        {
            var direct = fixture.DirectIdentity(files);
            Assert.True(direct != baseline, $"The {variant} fixture must change the direct identity.");
            Assert.Equal(direct, ReadIdentity(files));
        }
    }

    [Fact]
    public void AdvanceCoreSubSteps_AreRegisteredAndRendered()
    {
        string[] names =
        [
            "walk-hold-entry-holds", "walk-hold-lifecycle-entry", "walk-hold-deferred-no-change",
            "walk-hold-recovery-routing", "walk-dispatch-admission-holds", "walk-dispatch-workspace-integration",
            "walk-dispatch-candidate-holds"
        ];
        var cpu = TimeSpan.Zero;
        var ledger = new ConductorTickStepLedger(() => cpu);
        using var activation = ledger.Activate();
        ConductorTickStepLedger.Measure("walk-hold-entry-gates", () =>
        {
            using var steps = Assert.IsType<ConductorTickStepLedger.WalkStepSequence>(ConductorTickStepLedger.BeginWalkSteps(names[0]));
            cpu += TimeSpan.FromMilliseconds(1);
            foreach (var name in names.Skip(1))
            {
                steps.MoveTo(name);
                cpu += TimeSpan.FromMilliseconds(1);
            }
        });

        var rendered = ledger.FormatWalk(TimeSpan.Zero, cpu);
        foreach (var name in names)
        {
            Assert.Contains(name, ConductorTickStepLedger.WalkNames);
            Assert.Matches($@"(?:=|,){name}:1:\d+:1(?:,| )", rendered);
        }
    }

    private sealed class CandidateFixture : IDisposable
    {
        private const string TestRoot = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests";
        internal const string TestSource = TestRoot + "/FixtureTests.cs";
        internal const string DocsSource = "docs/fixture.md";
        private const string Manifest = "acceptance-manifest.json";
        private readonly string _root = Directory.CreateTempSubdirectory("candidate-manifest-memo-").FullName;
        private readonly string _baseline;
        internal string Worktree => Path.Combine(_root, "candidate");
        internal string ProjectHome => Path.Combine(_root, "project-home");
        internal string MergeBase => Git("merge-base", "main", "HEAD");
        internal string[] ChangedFiles => Git("diff", "--name-only", MergeBase, "HEAD")
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        internal CandidateFixture()
        {
            try
            {
                Directory.CreateDirectory(Worktree);
                Git("init", "-b", "main");
                Git("config", "user.email", "fixture@example.invalid");
                Git("config", "user.name", "Candidate fixture");
                Write(Worktree, $"config/{Manifest}", ManifestJson(laneCount: 2, extraCheck: false));
                WriteProjectManifest();
                Write(Worktree, DocsSource, "# Fixture");
                Write(Worktree, TestRoot + "/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj", "<Project />");
                WriteClasses("Alpha", "Beta", "Gamma", "Key");
                Commit("Base");
                Git("checkout", "-b", "candidate");
                WriteClasses("Alpha", "Beta", "Gamma", "Key", "Extra");
                Commit("Add a test class");
                _baseline = Git("rev-parse", "HEAD");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal string DirectIdentity(IReadOnlyList<string> files) =>
            GoalAcceptanceVerifier.ComputeEffectiveAcceptancePlanIdentity(Worktree, files, ProjectHome);

        internal void WriteProjectManifest(int laneCount = 2, bool extraCheck = false) =>
            Write(ProjectHome, Manifest, ManifestJson(laneCount, extraCheck));

        internal void CommitTestVariant()
        {
            WriteClasses("Alpha", "Beta", "Gamma", "Key", "Other");
            Commit("Replace test class");
        }

        internal void RestoreBaseline() => Git("checkout", "--detach", _baseline);

        private static string ManifestJson(int laneCount, bool extraCheck)
        {
            var command = extraCheck ? """
                , { "name": "diff whitespace", "type": "command", "command": "git", "arguments": ["diff", "--check"] }
                """ : "";
            return $$"""
                {
                  "version": 1,
                  "engine": {
                    "laneTestSourceRoots": ["{{TestRoot}}"],
                    "balancedLanePool": { "laneCount": {{laneCount}} },
                    "infrastructureTestLanes": [{
                      "name": "Constrained", "filter": "FullyQualifiedName~Tests.Key",
                      "exclusiveResourceKeys": ["machine:test-resource"]
                    }]
                  },
                  "checks": [{
                    "name": "infrastructure tests", "type": "dotnet-test",
                    "project": "{{TestRoot}}/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj"
                  }{{command}}]
                }
                """;
        }

        private void WriteClasses(params string[] classes) => Write(Worktree, TestSource, "namespace Tests;\n" +
            string.Join('\n', classes.Select(name => $"public class {name} {{ [Xunit.Fact] public void Runs() {{ }} }}")));

        private static void Write(string root, string path, string text)
        {
            var file = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        }

        private void Commit(string message)
        {
            Git("add", ".");
            Git("commit", "-m", message);
        }

        private string Git(params string[] args)
        {
            var result = GitCli.Run(Worktree, args);
            Assert.True(result.ProcessStarted && !result.DrainTimedOut && result.ExitCode == 0,
                $"git {string.Join(' ', args)}: {result.Error}{result.Output}");
            return result.Output.Trim();
        }

        public void Dispose()
        {
            var cleanup = TempRootJanitor.DeleteTreeWithRetry(_root);
            Assert.True(cleanup.Status is TempRootJanitorDeleteStatus.Deleted or TempRootJanitorDeleteStatus.AlreadyAbsent,
                $"Could not remove candidate fixture '{cleanup.Path}': {cleanup.ExceptionType}: {cleanup.ExceptionMessage}");
        }
    }
}
