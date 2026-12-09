using Mcg.AgentOrchestrator.Infrastructure;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Xunit;

namespace Mcg.AgentOrchestrator.Infrastructure.Acceptance.Tests;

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
        }, fixture.ReadEnvironment);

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
        var memo = new CandidateManifestIdentityMemo(environment: fixture.ReadEnvironment);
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
            files, fixture.ProjectHome, out _);

        void AssertVariant(string variant, IReadOnlyList<string> files)
        {
            var direct = fixture.DirectIdentity(files);
            Assert.True(direct != baseline, $"The {variant} fixture must change the direct identity.");
            Assert.Equal(direct, ReadIdentity(files));
        }
    }

    [Fact]
    public void ChangedMergeBase_RecomputesIdentity()
    {
        using var policy = AcceptanceShardPolicySwitches.Use(new(FullShards: false, ChangeScoped: true));
        using var fixture = new CandidateFixture();
        var changedFiles = fixture.ChangedFiles;
        var mergeBase = fixture.MergeBase;
        var newMergeBase = fixture.CandidateRevision;
        Assert.NotEqual(mergeBase, newMergeBase);

        var calls = 0;
        var memo = new CandidateManifestIdentityMemo((_, _, _) => (++calls).ToString(), fixture.ReadEnvironment);
        Assert.Equal("1", Read(mergeBase));
        Assert.Equal("1", Read(mergeBase));
        Assert.Equal("2", Read(newMergeBase));
        Assert.Equal("2", Read(newMergeBase));

        string Read(string revision) =>
            memo.GetOrCompute(fixture.Worktree, "main", revision, changedFiles, fixture.ProjectHome, out _);
    }

    [Fact]
    public void AdvancedMainWithSameMergeBase_RecomputesIdentity()
    {
        using var policy = AcceptanceShardPolicySwitches.Use(new(FullShards: false, ChangeScoped: true));
        using var fixture = new CandidateFixture();
        var changedFiles = fixture.ChangedFiles;
        var mergeBase = fixture.MergeBase;
        var calls = 0;
        var memo = new CandidateManifestIdentityMemo((_, _, _) => (++calls).ToString(), fixture.ReadEnvironment);
        Assert.Equal("1", Read());
        Assert.Equal("1", Read());

        fixture.AdvanceMain();
        Assert.Equal(mergeBase, fixture.MergeBase);
        Assert.Equal("2", Read());
        Assert.Equal("2", Read());

        string Read() => memo.GetOrCompute(fixture.Worktree, "main", mergeBase, changedFiles, fixture.ProjectHome, out _);
    }

    [Fact]
    public void MainAdvancingDuringCompute_PreventsPublicationUnderPreviousKey()
    {
        using var policy = AcceptanceShardPolicySwitches.Use(new(FullShards: false, ChangeScoped: true));
        using var fixture = new CandidateFixture();
        var changedFiles = fixture.ChangedFiles;
        var mergeBase = fixture.MergeBase;
        var calls = 0;
        var memo = new CandidateManifestIdentityMemo((_, _, _) =>
        {
            if (++calls == 1) fixture.AdvanceMain();
            return calls.ToString();
        }, fixture.ReadEnvironment);

        Assert.Equal("1", Read());
        fixture.ResetMain(mergeBase);
        Assert.Equal("2", Read());
        Assert.Equal("2", Read());

        string Read() => memo.GetOrCompute(fixture.Worktree, "main", mergeBase, changedFiles, fixture.ProjectHome, out _);
    }

    [Theory]
    [InlineData("ignored/Source.CS", "other.md")]
    [InlineData("ignored/project.CSPROJ", "other.md")]
    [InlineData(".orchestrator/acceptance-manifest.json", "other.md")]
    [InlineData("ignored/obj/Child.cs", "IGNORED")]
    public void IgnoredPlanningInput_BypassesPreviouslyCachedIdentity(string ignoredPath, string changedPath)
    {
        using var policy = AcceptanceShardPolicySwitches.Use(new(FullShards: false, ChangeScoped: true));
        using var fixture = new CandidateFixture();
        var mergeBase = fixture.MergeBase;
        var calls = 0;
        var memo = new CandidateManifestIdentityMemo((_, _, _) => (++calls).ToString(), fixture.ReadEnvironment);
        Assert.Equal("1", Read());
        Assert.Equal("1", Read());

        fixture.WriteIgnoredFile(ignoredPath);
        Assert.Equal("2", Read());
        Assert.Equal("3", Read());

        string Read() => memo.GetOrCompute(fixture.Worktree, "main", mergeBase, [changedPath], fixture.ProjectHome, out _);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    public void CandidateIdentityReportsManifestScanDeadline(int expiredScan, int expectedPlanReads)
    {
        using var policy = AcceptanceShardPolicySwitches.Use(new(FullShards: false, ChangeScoped: true));
        using var fixture = new CandidateFixture();
        var scans = 0;
        var planReads = 0;
        var memo = new CandidateManifestIdentityMemo((_, _, _) =>
        {
            planReads++;
            return "calculated plan";
        }, fixture.ReadEnvironment);
        using var deadline = WorktreeScanDeadline.UseFactory((root, site) =>
            root == fixture.Worktree && site == nameof(CandidateManifestIdentityMemo) && ++scans == expiredScan
                ? new(new FixedTimestampProvider(), TimeSpan.Zero) : null);

        Assert.False(ReadCandidate(out var identity, out var failure));
        Assert.Null(identity);
        Assert.Equal("scan-deadline; entries=0; elapsed_ms=0", failure);
        Assert.Equal(expiredScan, scans);
        Assert.Equal(expectedPlanReads, planReads);
        Assert.True(ReadCandidate(out identity, out failure), failure);
        Assert.Equal("calculated plan", Assert.IsType<CandidateIdentity>(identity).ManifestIdentity);
        Assert.Equal(expectedPlanReads + 1, planReads);

        bool ReadCandidate(out CandidateIdentity? candidate, out string failureReason) =>
            GoalWorktrees.TryComputeCandidateIdentity(fixture.Worktree, "main", out candidate,
                out failureReason, manifestIdentity: null, projectHomeDirectory: fixture.ProjectHome, memo: memo);
    }

    private sealed class FixedTimestampProvider : TimeProvider
    {
        public override long GetTimestamp() => 0;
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
        private readonly Dictionary<string, string> _gitEnvironment;
        internal string Worktree => Path.Combine(_root, "candidate");
        internal string ProjectHome => Path.Combine(_root, "project-home");
        internal string CandidateRevision => _baseline;
        internal string MergeBase => Git("merge-base", "main", "HEAD");
        internal string[] ChangedFiles => Git("diff", "--name-only", MergeBase, "HEAD")
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        internal CandidateFixture()
        {
            _gitEnvironment = new()
            {
                ["HOME"] = _root,
                ["XDG_CONFIG_HOME"] = Path.Combine(_root, "xdg"),
                ["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null",
                ["GIT_CONFIG_NOSYSTEM"] = "1",
                ["GIT_ATTR_NOSYSTEM"] = "1"
            };
            DotnetChildProfileEnvironment.Apply(_gitEnvironment!);
            try
            {
                Directory.CreateDirectory(Worktree);
                Git("init", "-b", "main", "--template=");
                Git("config", "core.autocrlf", "false");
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

        internal string? ReadEnvironment(string name) => _gitEnvironment.GetValueOrDefault(name);

        internal void AdvanceMain() => ResetMain(Git("commit-tree", "HEAD^{tree}", "-p", "main", "-m", "Advance main"));

        internal void ResetMain(string revision) => Git("update-ref", "refs/heads/main", revision);

        internal void WriteIgnoredFile(string path)
        {
            Write(Worktree, ".git/info/exclude", $"/{path}\n");
            Write(Worktree, path, string.Empty);
        }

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
            var result = GitCli.RunWithEnvironment(Worktree, _gitEnvironment, args);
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
