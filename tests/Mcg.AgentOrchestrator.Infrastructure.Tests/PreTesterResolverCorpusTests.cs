using System.Diagnostics;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.App.Orchestration.PreTesterReverseDependencyObservation;
using static PreTesterResolverObservationTests;
using static PreTesterResolverCorpusFiles;

public sealed class PreTesterResolverCorpusTests(ITestOutputHelper output)
{
    private const string ReplayOracleRevision = "98f6d646e8c2bfb524e6e9a3d6bd7915a0ad114f";
    private const string ReplayOracleResolverBlob = "23f9044420b64de6750682f80404e8d51c618779";
    private const string AppProject = "src/Mcg.AgentOrchestrator.App/Mcg.AgentOrchestrator.App.csproj";
    private const string ResolverPath = "src/Mcg.AgentOrchestrator.App/Orchestration/PreTesterReverseDependencySelections.cs";

    // Each checkout, build output and corpus is test-owned. Git worktree registration uses Git's own locks.
    [Fact]
    [Xunit.Trait("Category", "FullVerificationOnly")]
    public void ReplaysSealedCorpusWithIndependentlyStagedFullApps()
    {
        using var fixture = new PreTesterReverseDependencySelectionFixture();
        var repository = PrepareReplayRepository(VerifiedRepositoryRoot.Find(), fixture.Root);
        Assert.Equal(PreTesterResolverCorpus.OracleResolverBlob,
            Git(repository, "rev-parse", $"{PreTesterResolverCorpus.OracleRevision}:{ResolverPath}"));
        Assert.Equal(ReplayOracleResolverBlob, Git(repository, "rev-parse", $"{ReplayOracleRevision}:{ResolverPath}"));
        Git(repository, "merge-base", "--is-ancestor", PreTesterResolverCorpus.OracleRevision, ReplayOracleRevision);

        var corpus = MakeCorpus(fixture.Root);
        var seal = Receipt(corpus);
        var digest = Assert.IsType<string>(seal.Sha256);
        File.Delete(Path.Combine(fixture.Root, PreTesterReverseDependencySelectionFixture.Project));

        var candidate = StageApp(repository, fixture.Root, "candidate", PreTesterResolverCorpus.CandidateRevision,
            PreTesterResolverCorpus.CandidateRevision, []);
        var oracle = StageApp(repository, fixture.Root, "oracle", PreTesterResolverCorpus.OracleRevision,
            ReplayOracleRevision,
            ["Extract the original matching loop and selection completion.", "Add supervised observation and offline corpus replay."]);
        var receipt = Path.Combine(fixture.Root, "staged-replay.json");
        using var error = new StringWriter();
        var exit = PreTesterResolverReplayCommand.Run(
            [PreTesterResolverReplayCommand.Name, corpus, digest, receipt, WriteBuild(candidate, fixture.Root, "candidate"),
                WriteBuild(oracle, fixture.Root, "oracle")], error);
        Assert.True(exit == 0, error.ToString());

        var result = JsonSerializer.Deserialize<PreTesterResolverCorpus.ReplayReceipt>(File.ReadAllBytes(receipt))!;
        Assert.Equal(digest, result.CorpusSha256);
        Assert.Equal(digest, Sha256(corpus));
        Assert.Equal(seal.WindowId, result.WindowId);
        var producer = Assert.Single(result.Producers);
        Assert.Equal(seal.SessionId, producer.SessionId);
        Assert.Equal(candidate.Revision, result.Candidate.Revision);
        Assert.Equal(candidate.AppSha256, result.Candidate.AppSha256);
        Assert.Equal(oracle.Revision, result.Oracle.Revision);
        Assert.Equal(oracle.AppSha256, result.Oracle.AppSha256);
        Assert.NotEqual(result.Candidate.AppSha256, result.Oracle.AppSha256);
        Assert.NotEqual(producer.AppSha256, result.Candidate.AppSha256);
        Assert.NotEqual(producer.AppSha256, result.Oracle.AppSha256);
        Assert.Equal(ReplayOracleResolverBlob, result.OracleBlob);
        Assert.Equal([1, 2, 3, 4], result.Comparisons.Select(comparison => comparison.Ordinal));
        Assert.All(result.Comparisons, comparison =>
        {
            Assert.Equal(seal.SessionId, comparison.SessionId);
            Assert.True(comparison.Equivalent);
        });
        Assert.Equal(["A", "A", null, null], result.Comparisons.Select(comparison => comparison.Candidate.UnresolvedName));
        Assert.Contains("kind=reverse-dependency-skipped-cost", Assert.Single(result.Comparisons[2].Candidate.Diagnostics));
        Assert.Equal(["B", "A"], result.Comparisons[3].Candidate.Selections.Select(selection => selection.TestClass));

        var rejected = Path.Combine(fixture.Root, "rejected-replay.json");
        var optimizedOracle = candidate with
        {
            StartingRevision = PreTesterResolverCorpus.OracleRevision,
            Amendments = ["Claim the optimized descendant is the oracle."]
        };
        var wrongSource = Assert.Throws<InvalidDataException>(() =>
            PreTesterResolverCorpus.Replay(corpus, digest, rejected, candidate, optimizedOracle));
        Assert.Contains("does not contain an approved original resolver", wrongSource.Message);
        Assert.False(File.Exists(rejected));

        File.AppendAllText(Path.Combine(Path.GetDirectoryName(candidate.AppPath)!, "Mcg.AgentOrchestrator.Infrastructure.dll"), "tampered");
        Assert.Equal(candidate.AppSha256, Sha256(candidate.AppPath));
        var wrongDependency = Assert.Throws<InvalidDataException>(() =>
            PreTesterResolverCorpus.Replay(corpus, digest, rejected, candidate, oracle));
        Assert.Contains("Replay dependency digest does not match: Mcg.AgentOrchestrator.Infrastructure.dll", wrongDependency.Message);
        Assert.False(File.Exists(rejected));
        output.WriteLine($"Staged replay corpus={digest} receipt={Sha256(receipt)} window={result.WindowId} rows={result.Comparisons.Length}");
        output.WriteLine($"Candidate {result.Candidate.Revision} App={result.Candidate.AppSha256}");
        output.WriteLine($"Oracle {result.Oracle.Revision} App={result.Oracle.AppSha256}");
    }

    private static string PrepareReplayRepository(string source, string root)
    {
        var repository = Path.Combine(root, "replay-source.git");
        Git(root, "init", "--bare", "--quiet", "--template=", repository);
        var sourceObjects = Git(source, "rev-parse", "--path-format=absolute", "--git-path", "objects");
        File.WriteAllText(Path.Combine(repository, "objects", "info", "alternates"), sourceObjects + "\n");

        // The optimization was archived outside the integrated history. Import its exact commits over the shared base.
        var bundle = Path.Combine(AppContext.BaseDirectory, "TestData", "Fixtures", "PreTesterResolverCorpus", "optimized-resolver.bundle");
        Git(repository, "bundle", "unbundle", bundle);
        return repository;
    }

    private static PreTesterResolverCorpus.ReplayBuild StageApp(
        string repository, string root, string arm, string startingRevision, string revision, string[] amendments)
    {
        var checkout = Path.Combine(root, arm + "-checkout");
        var stage = Path.Combine(root, arm + "-stage");
        Git(repository, "worktree", "add", "--quiet", "--detach", checkout, revision);
        try
        {
            var actualRevision = Git(checkout, "rev-parse", "HEAD");
            Assert.Equal(revision, actualRevision);
            Assert.Empty(Git(checkout, "status", "--porcelain", "--untracked-files=all"));
            Dotnet(checkout, root,
            [
                "build", AppProject, "--output", stage, "--verbosity", "quiet",
                "--disable-build-servers", "-p:UseAppHost=false", "-p:IncludeSourceRevisionInInformationalVersion=true",
                "-p:DebugType=embedded", "-p:ChecksumAlgorithm=SHA256",
                .. BuildAnalyzerArguments.Off
            ]);
            Assert.Empty(Git(checkout, "status", "--porcelain", "--untracked-files=all"));

            var app = Path.Combine(stage, "Mcg.AgentOrchestrator.App.dll");
            File.WriteAllText(app + ".git-head", actualRevision);
            return new(startingRevision, actualRevision, app, Sha256(app), amendments, repository, DependencyHashes(app));
        }
        finally
        {
            Git(repository, "worktree", "remove", "--force", checkout);
        }
    }

    private static string Git(string repository, params string[] args)
    {
        var result = GitCli.RunForRepository(repository, 120_000, ["-c", "core.hooksPath=", .. args]);
        Assert.True(result.Succeeded, $"git {args[0]} exited {result.ExitCode}. {result.Error}");
        return result.Output.Trim();
    }

    private static void Dotnet(string directory, string root, params string[] args)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in args) start.ArgumentList.Add(argument);
        GoalAcceptanceVerifier.ConfigureHermeticVerificationEnvironment(start.Environment, directory,
            Path.Combine(root, "build-environment"));
        var result = TestChildProcessCapture.Run(start, hangBound: TimeSpan.FromMinutes(5));
        Assert.True(result.ExitCode == 0, $"dotnet {args[0]} exited {result.ExitCode}.\n{result.Stdout}\n{result.Stderr}");
    }

    [Fact]
    public void ReconstructsInventoryAndRunsBothIdentifiedArmsInRecordedOrder()
    {
        using var fixture = new PreTesterReverseDependencySelectionFixture();
        var path = MakeCorpus(fixture.Root);
        var seal = Receipt(path);
        File.Delete(Path.Combine(fixture.Root, PreTesterReverseDependencySelectionFixture.Project));
        var candidate = Build(fixture.Root, PreTesterResolverCorpus.CandidateRevision);
        var oracle = Build(fixture.Root, PreTesterResolverCorpus.OracleRevision);
        var receipt = Path.Combine(fixture.Root, "replay.json");

        var corpus = PreTesterResolverCorpus.Read(path, seal.Sha256!);
        Assert.Equal(["A", "B", "A"], corpus.Cases[0].Inventory.Select(descriptor => descriptor.FullName));
        Assert.Equal(["A", "B", "A"], corpus.Cases[1].Invocation.Names);
        Assert.True(ReplayFixture(path, seal.Sha256!, receipt, candidate, oracle));

        var result = JsonSerializer.Deserialize<PreTesterResolverCorpus.ReplayReceipt>(File.ReadAllBytes(receipt))!;
        Assert.Equal(seal.Sha256, result.CorpusSha256);
        Assert.Equal(seal.WindowId, result.WindowId);
        var producer = Assert.Single(result.Producers);
        Assert.Equal(seal.SessionId, producer.SessionId);
        Assert.NotEqual(producer.AppSha256, result.Candidate.AppSha256);
        Assert.NotEqual(result.Candidate.AppSha256, result.Oracle.AppSha256);
        Assert.Equal([1, 2, 3, 4], result.Comparisons.Select(comparison => comparison.Ordinal));
        Assert.All(result.Comparisons, comparison => Assert.True(comparison.Equivalent));
        Assert.All(result.Comparisons.Take(2), comparison =>
            Assert.Contains("class=A kind=reverse-dependency-unresolved", Assert.Single(comparison.Candidate.Diagnostics)));
        Assert.Equal("PRE_TESTER_GUARD_SELECTED class=none kind=reverse-dependency-skipped-cost fixture-cost",
            Assert.Single(result.Comparisons[2].Oracle.Diagnostics));
        Assert.Equal(["B", "A"], result.Comparisons[3].Candidate.Selections.Select(selection => selection.TestClass));
        Assert.Equal(["src/Shipping.cs", "src/Other.cs", "src/Shipping.cs", "src/Other.cs"],
            result.Comparisons[3].Oracle.Provenance.Select(item => item.Path));
        Assert.Equal(seal.Sha256, Sha256(path));
    }

    [Theory]
    [InlineData("inventory")]
    [InlineData("ordinal-with-new-digest")]
    [InlineData("candidate")]
    [InlineData("oracle-revision")]
    [InlineData("embedded-revision")]
    [InlineData("unverified-ancestry")]
    public void FailsBeforeEitherArmOnDigestOrdinalOrBuildMismatch(string mismatch)
    {
        using var fixture = new PreTesterReverseDependencySelectionFixture();
        var path = MakeCorpus(fixture.Root);
        var seal = Receipt(path);
        var candidate = Build(fixture.Root, PreTesterResolverCorpus.CandidateRevision);
        var oracle = Build(fixture.Root, PreTesterResolverCorpus.OracleRevision);
        var receipt = Path.Combine(fixture.Root, "replay.json");
        switch (mismatch)
        {
            case "inventory":
                File.WriteAllText(path, File.ReadAllText(path).Replace("\"Inventory\":[\"A\"", "\"Inventory\":[\"X\""));
                break;
            case "ordinal-with-new-digest":
                File.WriteAllText(path, File.ReadAllText(path).Replace("\"Ordinal\":1", "\"Ordinal\":2"));
                seal = seal with { Sha256 = Sha256(path) };
                File.WriteAllBytes(path + ".receipt.json", JsonSerializer.SerializeToUtf8Bytes(seal));
                break;
            case "candidate":
                File.AppendAllText(candidate.AppPath, "tampered");
                break;
            case "oracle-revision":
                File.WriteAllText(oracle.AppPath + ".git-head", candidate.Revision);
                break;
            case "embedded-revision":
                File.Copy(oracle.AppPath, candidate.AppPath, overwrite: true);
                // Keep the files' digests distinct while supplying an App with the wrong embedded revision.
                File.AppendAllText(candidate.AppPath, "overlay");
                candidate = candidate with { AppSha256 = Sha256(candidate.AppPath) };
                break;
            case "unverified-ancestry":
                const string unrelated = "1111111111111111111111111111111111111111";
                File.WriteAllText(candidate.AppPath + ".git-head", unrelated);
                candidate = candidate with { Revision = unrelated, Amendments = ["claimed descendant"] };
                break;
        }

        Assert.Throws<InvalidDataException>(() => ReplayFixture(path, seal.Sha256!, receipt,
            candidate, oracle));
        Assert.False(File.Exists(receipt));
    }

    [Fact]
    public void DifferentCandidateDecisionProducesDigestBoundMismatch()
    {
        using var fixture = new PreTesterReverseDependencySelectionFixture();
        var corpus = MakeCorpus(fixture.Root);
        var digest = Receipt(corpus).Sha256!;
        var candidate = Build(fixture.Root, PreTesterResolverCorpus.CandidateRevision, differentOutcome: true);
        var oracle = Build(fixture.Root, PreTesterResolverCorpus.OracleRevision);
        var receipt = Path.Combine(fixture.Root, "replay.json");

        Assert.False(ReplayFixture(corpus, digest, receipt, candidate, oracle));

        var result = JsonSerializer.Deserialize<PreTesterResolverCorpus.ReplayReceipt>(File.ReadAllBytes(receipt))!;
        Assert.Equal(digest, result.CorpusSha256);
        Assert.Equal("A", result.Comparisons[0].Oracle.UnresolvedName);
        Assert.Null(result.Comparisons[0].Candidate.UnresolvedName);
        Assert.False(result.Comparisons[0].Equivalent);
    }

    [Fact]
    public void AVerifiedDigestForANonExecutableCannotProduceADecisionReceipt()
    {
        using var fixture = new PreTesterReverseDependencySelectionFixture();
        var path = MakeCorpus(fixture.Root);
        var candidate = Build(fixture.Root, PreTesterResolverCorpus.CandidateRevision);
        var oracle = Build(fixture.Root, PreTesterResolverCorpus.OracleRevision);
        File.WriteAllText(candidate.AppPath, "this is not an executable");

        var receipt = Path.Combine(fixture.Root, "replay.json");
        Assert.Throws<BadImageFormatException>(() => ReplayFixture(path, Receipt(path).Sha256!,
            receipt, candidate with { AppSha256 = Sha256(candidate.AppPath) }, oracle));
        Assert.False(File.Exists(receipt));
    }

    [Fact]
    public void SelfDeclaredOracleRevisionCannotReplaceBuildSourceProof()
    {
        using var fixture = new PreTesterReverseDependencySelectionFixture();
        var corpus = MakeCorpus(fixture.Root);
        var receipt = Path.Combine(fixture.Root, "replay.json");
        var candidate = Build(fixture.Root, PreTesterResolverCorpus.CandidateRevision);
        var oracle = Build(fixture.Root, PreTesterResolverCorpus.OracleRevision) with { RepositoryPath = VerifiedRepositoryRoot.Find() };
        var error = Assert.Throws<InvalidDataException>(() =>
            PreTesterResolverCorpus.Replay(corpus, Receipt(corpus).Sha256!, receipt, candidate, oracle));
        Assert.Contains("does not bind both replay operations", error.Message);
        Assert.False(File.Exists(receipt));
    }

    private static bool ReplayFixture(string corpus, string digest, string receipt,
        PreTesterResolverCorpus.ReplayBuild candidate, PreTesterResolverCorpus.ReplayBuild oracle) =>
        PreTesterResolverCorpus.Replay(corpus, digest, receipt, candidate, oracle,
            (_, _, _) => PreTesterResolverCorpus.OracleResolverBlob);

    private static Dictionary<string, string> DependencyHashes(string app) =>
        Directory.EnumerateFiles(Path.GetDirectoryName(app)!, "*.dll")
            .Where(path => path != app)
            .ToDictionary(path => Path.GetFileName(path)!, path => Sha256(path), StringComparer.OrdinalIgnoreCase);

    private static string MakeCorpus(string root)
    {
        var now = Start;
        var id = Guid.NewGuid();
        using var window = Window(root);
        using var tick = Assert.IsType<Tick>(window.BeginTick(id, () => now));
        var project = PreTesterReverseDependencySelectionFixture.Project;
        for (var index = 0; index < 2; index++)
            tick.Record(tick.Enter()!.Value, BeforeTester, project, ["A", "B", "A"],
                [new("A", null), new("B", null), new("A", null)], ["src/Shipping.cs"], "A", null);
        tick.Record(tick.Enter()!.Value, BeforeTester, project, ["B", "A"],
            [new("A", null), new("B", null)], ["src/Shipping.cs"], null, new(false, "fixture-cost"));
        tick.Record(tick.Enter()!.Value, BeforeTester, project, ["B", "A", "B"],
            [new("A", null), new("B", null)], ["src/Shipping.cs", "src/Other.cs"], null, new(true, "fixture-cost"));
        tick.Complete();
        now += Duration;
        Assert.Null(window.BeginTick(id, () => now));
        return CorpusPath(root, id);
    }

    private static PreTesterResolverCorpus.ReplayBuild Build(string root, string revision, bool differentOutcome = false)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, revision));
        const string appName = "Mcg.AgentOrchestrator.App";
        var app = Path.Combine(directory.FullName, appName + ".dll");
        var core = typeof(FindingEvidenceSelection).Assembly.Location;
        File.Copy(core, Path.Combine(directory.FullName, Path.GetFileName(core)));
        var matcher = revision == PreTesterResolverCorpus.CandidateRevision ? OptimizedMatcher : OriginalMatcher;
        if (differentOutcome) matcher = matcher.Replace("counts[name] != 1", "counts[name] == 0", StringComparison.Ordinal);
        var source = $$"""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using Mcg.AgentOrchestrator.Core;
            [assembly: System.Reflection.AssemblyInformationalVersion("1.0.0+{{revision}}")]
            namespace Mcg.AgentOrchestrator.App.Orchestration;
            internal static class PreTesterReverseDependencySelections
            {
                internal const string Project = "{{PreTesterReverseDependencySelectionFixture.Project}}";
                internal sealed record Descriptor(string FullName, string Collection, string Constraint);
                internal sealed record Cost(bool Run, string Line);
                internal sealed record Provenance(string Class, string Kind, string Path);

                {{matcher}}

                internal static (IReadOnlyList<FindingEvidenceSelection>, IReadOnlyList<Provenance>) CompleteSelection(
                    IReadOnlyList<string> names, string unresolved, IReadOnlyList<string> paths, Action<string> progress,
                    Func<IReadOnlyList<string>, Cost> costDecision, out Cost evaluatedCost)
                {
                    evaluatedCost = null;
                    if (unresolved != null)
                    {
                        progress($"PRE_TESTER_GUARD_SELECTED class={unresolved} kind=reverse-dependency-unresolved reason=class-match-not-unique path={paths[0]}");
                        return ([], []);
                    }

                    var classes = names.Distinct(StringComparer.Ordinal).ToArray();
                    evaluatedCost = costDecision(classes);
                    if (!evaluatedCost.Run)
                    {
                        progress($"PRE_TESTER_GUARD_SELECTED class=none kind=reverse-dependency-skipped-cost {evaluatedCost.Line}");
                        return ([], []);
                    }

                    var selections = classes.Select(name => new FindingEvidenceSelection("Infrastructure.Tests", name)).ToArray();
                    return (selections, selections.SelectMany(selection => paths.Select(path =>
                        new Provenance(selection.TestClass, "reverse-dependency", path))).ToArray());
                }
            }
            """;
        File.WriteAllBytes(app, DependencyIndexFixtureAssembly.Compile(source, appName));
        File.WriteAllText(app + ".git-head", revision);
        return new(revision, revision, app, Sha256(app), [], DependencySha256: DependencyHashes(app));
    }

    // The two hermetic fixture builds exercise the matching loops from the pinned resolver sources.
    // Production replay uses the full staged Apps. These fixtures verify the adapter and its failure paths.
    private const string OriginalMatcher = """
        internal static string FirstUnresolvedClass(IReadOnlyList<string> names, IEnumerable<Descriptor> inventory)
        {
            foreach (var name in names)
                if (inventory.Count(item => item.FullName == name ||
                        item.FullName.EndsWith("." + name, StringComparison.Ordinal)) != 1)
                    return name;
            return null;
        }
        """;

    private const string OptimizedMatcher = """
        internal static string FirstUnresolvedClass(IReadOnlyList<string> names, IEnumerable<Descriptor> inventory,
            List<string> observedInventory)
        {
            if (names.Count == 0) return null;
            if (names.Count == 1)
            {
                var name = names[0];
                var suffix = "." + name;
                var matches = 0;
                foreach (var item in inventory)
                {
                    observedInventory?.Add(item.FullName);
                    if (item.FullName != name && !item.FullName.EndsWith(suffix, StringComparison.Ordinal)) continue;
                    if (++matches == 2 && observedInventory == null) return name;
                }
                return matches == 1 ? null : name;
            }

            var counts = new Dictionary<string, byte>(names.Count, StringComparer.Ordinal);
            foreach (var name in names)
                counts.TryAdd(name, 0);

            var lookup = counts.GetAlternateLookup<ReadOnlySpan<char>>();
            foreach (var item in inventory)
            {
                observedInventory?.Add(item.FullName);
                var suffix = item.FullName.AsSpan();
                while (true)
                {
                    if (lookup.TryGetValue(suffix, out var count) && count < 2)
                        lookup[suffix] = (byte)(count + 1);
                    var dot = suffix.IndexOf('.');
                    if (dot < 0) break;
                    suffix = suffix[(dot + 1)..];
                }
            }

            foreach (var name in names)
                if (counts[name] != 1)
                    return name;
            return null;
        }
        """;

    private static string WriteBuild(PreTesterResolverCorpus.ReplayBuild build, string root, string arm)
    {
        var path = Path.Combine(root, arm + "-build.json");
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(build));
        return path;
    }
}
