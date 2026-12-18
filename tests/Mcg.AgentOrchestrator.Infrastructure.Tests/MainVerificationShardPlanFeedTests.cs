using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: private checkout, run-event database and duration history.
[LiveTreeStructural]
public sealed class MainVerificationShardPlanFeedTests
{
    private const string Red = "Example.ZRedTests";
    private const string Skipped = "Example.YSkippedTests";
    private const string Green = "Example.AGreenTests";
    private const string HostOnly = "Example.HostOnlyTests";
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task RecordedInputsOrderShardsAndCoverTheUnattendedCommitExactlyOnce()
    {
        using var fixture = new Fixture();
        var commit = fixture.Commit("""
            namespace Example;
            public sealed class ZRedTests { [Xunit.Fact] public void Runs() {} }
            public sealed class YSkippedTests { [Xunit.Fact] public void Runs() {} }
            public sealed class AGreenTests : System.IDisposable
            {
                [Xunit.Fact] public void Runs() {}
                [Xunit.Fact, Xunit.Trait("Category", "HostIntegration")] public void HostTest() {}
                public void Dispose() {}
            }
            public sealed class HostOnlyTests
            {
                [OptInFact, Xunit.Trait("Category", "HostIntegration")] public void HostTest() {}
            }
            internal sealed class OptInFactAttribute : Xunit.FactAttribute {}
            """);
        Assert.Contains(GateObligationSelectorPreAdmissionClassifier.ReadDeclaredInventory(fixture.Workspace.ExecutionDirectory),
            testClass => testClass.FullName == HostOnly);
        File.WriteAllText(fixture.TestSource, "public sealed class DirtyTreeTests { [Xunit.Fact] public void Runs() {} }");

        fixture.RecordCosts("sample-1", 200, 300);
        fixture.RecordCosts("sample-2", 400, 300);
        fixture.Store.Write("completed", new(new string('a', 40), Now.AddHours(-2), 1,
            Result: new("incomplete", Shards: [new("failed", Failures: [new(Red + ".Runs")], Unconfirmed: [])])),
            Now.AddHours(-2));
        fixture.Store.Write("completed", new(new string('b', 40), Now.AddHours(-1), 1,
            Result: new("failed", Failures: [new(Green + ".Runs")])), Now.AddHours(-1));
        await new SelectedExecutionBackstopStore(fixture.Events)
            .AppendLandingAsync(commit, new(1, "goal", commit, true) { SkippedClasses = [Skipped, "Example.RemovedTests"] }, Now);
        var progress = new List<string>();

        var plan = MainVerificationShardPlanFeed.ForWorkspace(fixture.Workspace, progress.Add).Plan(commit);

        Assert.True(plan is not null, string.Join(Environment.NewLine, progress));
        Assert.Collection(plan,
            first =>
            {
                Assert.Equal(new[] { Red, Skipped }, first.Classes);
                Assert.Equal(600d, first.EstimatedSeconds);
            },
            second =>
            {
                Assert.Equal(Green, Assert.Single(second.Classes));
                Assert.Equal(600d, second.EstimatedSeconds);
            });
        Assert.DoesNotContain(plan.SelectMany(shard => shard.Classes), name => name == HostOnly);
        foreach (var shard in plan)
        {
            var execution = MainFullVerificationRunner.ExecuteShard(shard,
                selected => fixture.PassWithEvidenceFor(selected.Where(name => name != HostOnly)),
                _ => new("passed"));
            Assert.Equal("passed", execution.Outcome);
            Assert.Equal(shard.Classes.Count, execution.ExecutedClassCount);
        }
        Assert.Empty(progress);
    }

    [Fact]
    public void IndeterminateHostOnlyClassFallsBackWithInventoryDiagnostic()
    {
        using var fixture = new Fixture();
        var commit = fixture.Commit("""
            namespace Example;
            public sealed class AGreenTests { [Xunit.Fact] public void Runs() {} }
            public sealed class HostOnlyTests : System.IDisposable
            {
                [Xunit.Fact, Xunit.Trait("Category", "HostIntegration")] public void HostTest() {}
                public void Dispose() {}
            }
            """);
        var progress = new List<string>();

        Assert.Null(MainVerificationShardPlanFeed.ForWorkspace(fixture.Workspace, progress.Add).Plan(commit));

        var fallback = Assert.Single(progress);
        Assert.StartsWith($"MAIN_VERIFICATION_SHARD_PLAN result=fallback commit={commit} reason=inventory:", fallback);
        Assert.Contains(HostOnly, fallback, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("using FactAttribute = System.ObsoleteAttribute;", "FactAttribute")]
    [InlineData("global using FactAttribute = System.ObsoleteAttribute;", "Fact")]
    [InlineData("namespace Other { internal sealed class FactAttribute : System.Attribute {} }", "Other.Fact")]
    public void LookalikeFactCannotAdmitHostOnlyClass(string declaration, string attribute)
    {
        using var fixture = new Fixture();
        var commit = fixture.Commit($$"""
            {{declaration}}
            namespace Example
            {
                public sealed class AGreenTests { [Xunit.Fact] public void Runs() {} }
                public sealed class HostOnlyTests
                {
                    [Xunit.Fact, Xunit.Trait("Category", "HostIntegration")] public void HostTest() {}
                    [{{attribute}}] public void Helper() {}
                }
            }
            """);
        var progress = new List<string>();

        Assert.Null(MainVerificationShardPlanFeed.ForWorkspace(fixture.Workspace, progress.Add).Plan(commit));

        var fallback = Assert.Single(progress);
        Assert.StartsWith($"MAIN_VERIFICATION_SHARD_PLAN result=fallback commit={commit} reason=inventory:", fallback);
        Assert.Contains(HostOnly, fallback, StringComparison.Ordinal);
    }

    [Fact]
    public void ConditionalHelperAttributeCannotAdmitHostOnlyClass()
    {
        using var fixture = new Fixture();
        var commit = fixture.Commit("""
            namespace Example;
            public sealed class AGreenTests { [Xunit.Fact] public void Runs() {} }
            public sealed class HostOnlyTests
            {
                [Xunit.Fact, Xunit.Trait("Category", "HostIntegration")] public void HostTest() {}
                [Helper] public void HelperMethod() {}
            }
            """, helperSource: """
            namespace Example;
            internal sealed class HelperAttribute :
            #if NON_XUNIT_HELPER
                System.Attribute
            #else
                Xunit.FactAttribute
            #endif
            {}
            """, defineConstants: "NON_XUNIT_HELPER");
        Assert.Contains(GateObligationSelectorPreAdmissionClassifier.ReadDeclaredInventory(fixture.Workspace.ExecutionDirectory),
            testClass => testClass.FullName == HostOnly);
        var progress = new List<string>();

        Assert.Null(MainVerificationShardPlanFeed.ForWorkspace(fixture.Workspace, progress.Add).Plan(commit));

        var fallback = Assert.Single(progress);
        Assert.StartsWith($"MAIN_VERIFICATION_SHARD_PLAN result=fallback commit={commit} reason=inventory:", fallback);
        Assert.Contains(HostOnly, fallback, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("history")]
    [InlineData("failures")]
    [InlineData("backstop")]
    public async Task UnreadableSourceReturnsNoPlanAndNamesTheSourceOnce(string source)
    {
        using var fixture = new Fixture();
        var commit = fixture.Commit("namespace Example; public sealed class AGreenTests { [Xunit.Fact] public void Runs() {} }");
        switch (source)
        {
            case "history":
                var path = AcceptanceClassDurationHistoryStore.ResolveStorePath(fixture.Workspace.ExecutionDirectory);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "{");
                break;
            case "failures":
                await fixture.Events.AppendAsync(new("conductor.main-full-verification", null, "completed", "failed", null, "{", Now));
                break;
            case "backstop":
                await fixture.Events.AppendAsync(new(SelectedExecutionBackstopStore.EventType, null, null, null, null, "{", Now));
                break;
        }

        var progress = new List<string>();
        Assert.Null(MainVerificationShardPlanFeed.ForWorkspace(fixture.Workspace, progress.Add).Plan(commit));
        Assert.StartsWith($"MAIN_VERIFICATION_SHARD_PLAN result=fallback commit={commit} reason={source}:",
            Assert.Single(progress), StringComparison.Ordinal);
    }

    [Fact]
    public void ConductorCreationPathPassesTheCommitPlanCallback()
    {
        using var fixture = new Fixture();
        var commit = fixture.Commit("namespace Example; public sealed class AGreenTests { [Xunit.Fact] public void Runs() {} }");
        var sources = Path.Combine(VerifiedRepositoryRoot.Find(),
            "src", "Mcg.AgentOrchestrator.App", "Orchestration");
        Assert.Matches(@"_mainFullVerification\s*\?\?=\s*MainVerificationShardPlanFeed\.CreateCoordinator\(" +
            @"_workspace,\s*driver,\s*_utcNow,\s*line\s*=>\s*EmitProgress\(line\)\)",
            File.ReadAllText(Path.Combine(sources, "ConductorBatchLoop.cs")));
        Assert.Matches(@"CreateCoordinator\(workspace,\s*progress,\s*planForCommit\s*=>\s*" +
            @"MainFullVerificationCoordinator\.Create\(workspace,\s*driver,\s*clock,\s*progress,\s*planForCommit\)",
            File.ReadAllText(Path.Combine(sources, "MainVerificationShardPlanFeed.cs")));

        Func<string, IReadOnlyList<MainVerificationShard>?>? callback = null;
        var progress = new List<string>();
        MainVerificationShardPlanFeed.CreateCoordinator(fixture.Workspace, progress.Add, plan =>
        {
            callback = plan;
            return null;
        });

        Assert.NotNull(callback);
        var plan = callback(commit);
        Assert.True(plan is not null, string.Join(Environment.NewLine, progress));
        Assert.Equal(Green, Assert.Single(Assert.Single(plan).Classes));
    }

    [Fact]
    public void ConductorCoordinatorPublishesRedShardHoldBeforeSecondShardStarts()
    {
        using var fixture = new Fixture();
        var commit = fixture.Commit("""
            namespace Example;
            public sealed class AGreenTests { [Xunit.Fact] public void Runs() {} }
            public sealed class ZRedTests { [Xunit.Fact] public void Runs() {} }
            """);
        fixture.Store.Write("hold-published", new(new string('a', 40), Now.AddHours(-1), 1,
            Result: new("failed", Failures: [new(Red + ".Runs")], Unconfirmed: [])), Now.AddHours(-1));
        var progress = new List<string>();
        var launches = new List<(string Path, Guid Id)>();
        var owner = new SpawnProcessIdentity(4242, Now, Path.Combine(fixture.Workspace.ExecutionDirectory, "dotnet.exe"));
        var attempts = new MainFullVerificationAttemptCoordinator(fixture.Workspace, () => Now,
            (path, id) =>
            {
                launches.Add((path, id));
                return owner.ProcessId;
            },
            pid =>
            {
                var (attemptPath, launchId) = Assert.Single(launches);
                return new(pid, 1, "dotnet", owner.ImagePath, owner.StartedAt,
                    $"dotnet app.dll {MainFullVerificationAttemptCoordinator.OwnedProcessSubcommandName} \"{attemptPath}\" {launchId:D}",
                    ProcessInspectionStatus.Available);
            },
            _ => throw new InvalidOperationException("Unexpected descendant inspection."),
            _ => throw new InvalidOperationException("Unexpected process stop."));
        using var coordinator = MainVerificationShardPlanFeed.CreateCoordinator(fixture.Workspace, progress.Add,
            callback => new(fixture.Store, CollaborationItemStore.ForDirectory(fixture.Workspace.OrchestratorDirectory),
                1, () => commit, (_, _) => new((_, _) => throw new InvalidOperationException("Expected an owned attempt.")),
                () => Now, progress.Add, attempts, callback));
        Assert.NotNull(coordinator);

        Assert.Equal(MainFullVerificationScheduler.Decision.Admit, coordinator.Service(0, () => true));
        var (path, id) = Assert.Single(launches);
        var claimed = MainFullVerificationAttemptCoordinator.Claim(path, id, owner, () => Now);
        Assert.NotNull(claimed);
        var plan = claimed.ShardPlan;
        Assert.True(plan is not null, string.Join(Environment.NewLine, progress));
        Assert.Equal(new[] { Red, Green }, plan.Select(shard => Assert.Single(shard.Classes)));
        var hold = $"{MainFullVerificationCoordinator.HoldEvent} commit={commit} test={Red}.Runs " +
            "landing=undetermined landingGoal=none revert=withheld reason=confirmed-by-rerun";
        var secondStarted = false;
        var polls = 0;
        var run = new MainFullVerificationRun((_, _) => throw new InvalidOperationException("Expected the conductor's shard plan."),
            ShardExecutions: plan.Select(shard =>
                (Func<string?, CancellationToken, MainFullVerificationResult>)((_, _) =>
                {
                    var name = Assert.Single(shard.Classes);
                    if (name == Red)
                        return new("failed", Failures: [new(Red + ".Runs")], Unconfirmed: []);

                    secondStarted = true;
                    Assert.Contains(hold, progress);
                    return new("passed", ExecutedClassCount: 1, ExecutedClasses: [name]);
                })).ToArray());

        var result = MainFullVerificationAttemptCoordinator.ExecuteOwnedRun(path, claimed, run, fixture.Store,
            CancellationToken.None, () =>
            {
                Assert.Equal(1, ++polls);
                Assert.False(secondStarted);
                Assert.DoesNotContain(hold, progress);
                coordinator.Poll();
                Assert.Contains(hold, progress);
            });

        Assert.True(result.Outcome == "failed", $"Expected a confirmed failure. Outcome={result.Outcome}, detail={result.Detail}");
        Assert.Equal(1, polls);
        Assert.True(secondStarted);
        Assert.Equal(2, result.Shards?.Count);
        Assert.True(MainFullVerificationAttemptCoordinator.Publish(path, claimed, result, Now));
        coordinator.Poll();
        Assert.Equal("failed", fixture.Store.Latest("completed")?.Result?.Outcome);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly ConductorVerbStartTests.Fixture _root = new();
        internal OrchestratorWorkspace Workspace => _root.Workspace;
        internal SqliteRunEventStore Events { get; }
        internal MainFullVerificationStore Store { get; }
        internal string TestSource => Path.Combine(Workspace.ExecutionDirectory, "tests", "FixtureTests.cs");

        internal Fixture()
        {
            Events = new(Workspace.RunEventStorePath);
            Store = new(Workspace.RunEventStorePath);
        }

        internal string Commit(string source, string? helperSource = null, string? defineConstants = null)
        {
            var root = Workspace.ExecutionDirectory;
            var tests = Path.GetDirectoryName(TestSource)!;
            Git("init", "-b", "main");
            Directory.CreateDirectory(Path.Combine(root, "config"));
            Directory.CreateDirectory(tests);
            File.WriteAllText(TestSource, source);
            if (helperSource is not null)
                File.WriteAllText(Path.Combine(tests, "HelperAttribute.cs"), helperSource);
            var project = new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"));
            if (defineConstants is not null)
                project.Add(new XElement("PropertyGroup", new XElement("DefineConstants", defineConstants)));
            project.Save(Path.Combine(tests, "Fixture.Tests.csproj"));
            File.WriteAllText(Path.Combine(root, "config", "acceptance-manifest.json"), """
                {
                  "engine": { "mtpInvocations": [{
                    "project": "tests/Fixture.Tests.csproj",
                    "executablePathTemplate": "bin/Fixture{executableExtension}",
                    "arguments": ["{executable}"]
                  }] },
                  "checks": [{
                    "name": "fixture tests", "type": "dotnet-test", "runner": "mtp", "project": "tests/Fixture.Tests.csproj"
                  }]
                }
                """);
            Git("add", "--", "config", "tests");
            Git("-c", "user.name=Test", "-c", "user.email=test@example.invalid",
                "commit", "--no-verify", "--no-gpg-sign", "-m", "fixture tests");
            return Git("rev-parse", "HEAD");
        }

        internal void RecordCosts(string attempt, double red, double skipped)
        {
            Assert.Null(AcceptanceClassDurationHistoryStore.RecordAttempt(Workspace.ExecutionDirectory, attempt,
                [new(attempt, "fixture", Red, red), new(attempt, "fixture", Skipped, skipped)], 5, completed: true, passed: true));
        }

        internal AcceptanceVerificationResult PassWithEvidenceFor(IEnumerable<string> classes)
        {
            var executed = classes.ToArray();
            var trx = Path.Combine(Workspace.ExecutionDirectory, Guid.NewGuid().ToString("N") + ".trx");
            new XDocument(new XElement("TestRun",
                new XElement("TestDefinitions", executed.Select((name, index) => new XElement("UnitTest",
                    new XAttribute("id", index), new XElement("TestMethod", new XAttribute("className", name),
                        new XAttribute("name", "Runs"))))),
                new XElement("Results", executed.Select((_, index) => new XElement("UnitTestResult",
                    new XAttribute("testId", index), new XAttribute("outcome", "Passed")))),
                new XElement("ResultSummary", new XElement("Counters", new XAttribute("total", executed.Length))))).Save(trx);
            return new(true, false, 0, null, TestResultPaths: [trx]);
        }

        private string Git(params string[] arguments)
        {
            var result = InfrastructureTestSupport.RunGitProbe(Workspace.ExecutionDirectory, arguments);
            Assert.True(result.Succeeded, result.StandardError);
            return result.StandardOutput.Trim();
        }

        public void Dispose() => _root.Dispose();
    }
}
