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
    private const string FixtureTestCheck = "fixture tests";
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

        fixture.RecordCosts("sample-1", (Red, 1000), (Skipped, 1500));
        fixture.RecordCosts("sample-2", (Red, 2000), (Skipped, 1500));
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
            first => Assert.Equal(Red, Assert.Single(first.Classes)),
            second => Assert.Equal(Skipped, Assert.Single(second.Classes)),
            third => Assert.Equal(Green, Assert.Single(third.Classes)));
        Assert.All(plan, shard => Assert.Equal(1500d, shard.EstimatedSeconds));
        Assert.DoesNotContain(plan.SelectMany(shard => shard.Classes), name => name == HostOnly);
        foreach (var shard in plan)
        {
            var execution = MainFullVerificationRunner.ExecuteShard(shard,
                selected => fixture.PassWithEvidenceFor(selected.Where(name => name != HostOnly)),
                _ => new("passed"));
            Assert.Equal("passed", execution.Outcome);
            Assert.Equal(shard.Classes.Count, execution.ExecutedClassCount);
        }
        Assert.Collection(progress,
            inventoryLine => Assert.Equal($"MAIN_VERIFICATION_SHARD_PLAN result=inventory commit={commit} plannedClasses=3 " +
                "skipped-by-declaration=0 undiscoverable=0", inventoryLine),
            plannedLine => Assert.StartsWith($"MAIN_VERIFICATION_SHARD_PLAN result=planned commit={commit} ", plannedLine));
    }

    [Fact]
    public void Plan_IncidentCheckout_DropsFourControlsAndKeepsTheHostOnlyClasses()
    {
        using var fixture = new Fixture();
        var commit = fixture.CommitUnrunnableIncident();
        var progress = new List<string>();

        var plan = MainVerificationShardPlanFeed.ForWorkspace(fixture.Workspace, progress.Add).Plan(commit);

        Assert.True(plan is not null, string.Join(Environment.NewLine, progress));
        var planned = plan.SelectMany(shard => shard.Classes).ToArray();
        Assert.DoesNotContain(planned, name => name.StartsWith(Fixture.IncidentGuardClass + "+Controls+", StringComparison.Ordinal));
        string[] expected = [Green, Fixture.IncidentGuardClass, .. Fixture.IncidentHostOnlyClasses];
        Assert.Equal(expected.Order(StringComparer.Ordinal), planned.Order(StringComparer.Ordinal));
        Assert.Collection(progress,
            inventoryLine => Assert.Equal($"MAIN_VERIFICATION_SHARD_PLAN result=inventory commit={commit} plannedClasses=5 " +
                "skipped-by-declaration=0 undiscoverable=4", inventoryLine),
            plannedLine => Assert.StartsWith($"MAIN_VERIFICATION_SHARD_PLAN result=planned commit={commit} ", plannedLine));
    }

    [Fact]
    public void MissingMediansUseTheInventoryMeanInThePredictedWall()
    {
        var inventory = Inventory(4000);
        var medians = inventory.Take(3800).ToDictionary(name => name, _ => 5d);
        var progress = new List<string>();
        var feed = FromInventory(inventory, medians, progress);

        var plan = feed.Plan("candidate");

        Assert.NotNull(plan);
        var shard = Assert.Single(plan);
        Assert.Equal(inventory, shard.Classes);
        Assert.Equal(870d, shard.EstimatedSeconds);
        Assert.StartsWith("MAIN_VERIFICATION_SHARD_PLAN result=planned commit=candidate ", Assert.Single(progress));
    }

    [Fact]
    public void MoreThanHalfMissingHistoryFallsBackWithCounts()
    {
        var inventory = Inventory(10);
        var medians = inventory.Take(4).ToDictionary(name => name, _ => 1d);
        var progress = new List<string>();

        Assert.Null(FromInventory(inventory, medians, progress).Plan("candidate"));

        var fallback = Assert.Single(progress);
        Assert.Contains("reason=history-coverage:", fallback, StringComparison.Ordinal);
        Assert.Contains("missingClasses=6 totalClasses=10", fallback, StringComparison.Ordinal);
    }

    [Fact]
    public void ExactlyHalfMissingHistoryUsesOnlyCurrentInventoryMedians()
    {
        var inventory = Inventory(10);
        var medians = inventory.Take(5).Select((name, index) => (Name: name, Seconds: index + 1.25))
            .ToDictionary(cost => cost.Name, cost => cost.Seconds);
        medians.Add("Example.RemovedTests", 1000);
        medians.Add(inventory[5], double.NaN);
        var progress = new List<string>();

        var plan = FromInventory(inventory, medians, progress, laneCount: 1).Plan("candidate");

        Assert.NotNull(plan);
        Assert.Equal(32.5, Assert.Single(plan).EstimatedSeconds);
        Assert.StartsWith("MAIN_VERIFICATION_SHARD_PLAN result=planned commit=candidate ", Assert.Single(progress));
    }

    [Fact]
    public void EmptyInventoryFallsBackWithInventoryDiagnostic()
    {
        var progress = new List<string>();

        Assert.Null(FromInventory([], new Dictionary<string, double>(), progress).Plan("candidate"));

        Assert.Contains("reason=inventory:empty unattended class inventory", Assert.Single(progress), StringComparison.Ordinal);
    }

    [Fact]
    public void FewHundredClassInventoryPlansOneOrTwoPredictedWallShards()
    {
        var inventory = Inventory(400);
        var medians = inventory.Select((name, index) => (Name: name, Seconds: index < 200 ? 150d : 117d))
            .ToDictionary(cost => cost.Name, cost => cost.Seconds);
        var progress = new List<string>();

        var plan = FromInventory(inventory, medians, progress).Plan("candidate");

        Assert.True(plan is not null, string.Join(Environment.NewLine, progress));
        Assert.Equal(inventory, plan.SelectMany(shard => shard.Classes).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(53400d, medians.Values.Sum());
        Assert.InRange(plan.Count, 1, 2);
        Assert.All(plan, shard => Assert.InRange(shard.EstimatedSeconds, 117d, 2400d));
        Assert.StartsWith("MAIN_VERIFICATION_SHARD_PLAN result=planned commit=candidate ", Assert.Single(progress));
    }

    [Fact]
    public void SingleClassExceedingShardDeadlineFallsBack()
    {
        var inventory = Inventory(1);
        var medians = new Dictionary<string, double> { [inventory[0]] = 10000d };
        var progress = new List<string>();

        Assert.Null(FromInventory(inventory, medians, progress).Plan("candidate"));

        var fallback = Assert.Single(progress);
        Assert.Contains("reason=deadline:shards=1 largestShardSeconds=10282 budgetSeconds=10200", fallback,
            StringComparison.Ordinal);
    }

    [Fact]
    public void UnsupportedClassSelectorFallsBackWithPlanCoverageDiagnostic()
    {
        const string selector = "Example.ATests|FullyQualifiedName=Example.BTests";
        var medians = new Dictionary<string, double> { [selector] = 1d };
        var progress = new List<string>();

        Assert.Null(FromInventory([selector], medians, progress).Plan("candidate"));

        Assert.Contains("reason=plan-coverage:inventory contains an unsupported class selector",
            Assert.Single(progress), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("System.IDisposable")]
    [InlineData("System.IAsyncDisposable")]
    [InlineData("Xunit.IAsyncLifetime")]
    [InlineData("Xunit.IClassFixture<object>")]
    [InlineData("global::System.IDisposable")]
    [InlineData("@IDisposable, global::@Xunit.@IClassFixture<object>")]
    public void SupportedTestFreeInterfaceHostOnlyClassIsLeftOutOfANonNullPlan(string interfaces)
    {
        using var fixture = new Fixture();
        var commit = fixture.Commit($$"""
            using System;
            namespace Example;
            public sealed class AGreenTests { [Xunit.Fact] public void Runs() {} }
            public sealed class HostOnlyTests : {{interfaces}}
            {
                [Xunit.Fact, Xunit.Trait("Category", "HostIntegration")] public void HostTest() {}
                public void Dispose() {}
                public System.Threading.Tasks.ValueTask DisposeAsync() => default;
                public System.Threading.Tasks.ValueTask InitializeAsync() => default;
            }
            """);
        fixture.RecordCosts("sample", (Green, 10));
        var progress = new List<string>();

        var plan = MainVerificationShardPlanFeed.ForWorkspace(fixture.Workspace, progress.Add).Plan(commit);

        Assert.True(plan is not null, string.Join(Environment.NewLine, progress));
        var classes = plan.SelectMany(shard => shard.Classes).ToArray();
        Assert.Equal(Green, Assert.Single(classes));
        Assert.DoesNotContain(HostOnly, classes);
        Assert.Collection(progress,
            inventoryLine => Assert.Equal($"MAIN_VERIFICATION_SHARD_PLAN result=inventory commit={commit} plannedClasses=1 " +
                "skipped-by-declaration=0 undiscoverable=0", inventoryLine),
            plannedLine => Assert.StartsWith($"MAIN_VERIFICATION_SHARD_PLAN result=planned commit={commit} ", plannedLine));
    }

    [Fact]
    public void IndeterminateHostOnlyClassFallsBackWithInventoryDiagnostic()
    {
        using var fixture = new Fixture();
        var commit = fixture.Commit("""
            namespace Example;
            public abstract class HostBase {}
            public sealed class AGreenTests { [Xunit.Fact] public void Runs() {} }
            public sealed class HostOnlyTests : HostBase
            {
                [Xunit.Fact, Xunit.Trait("Category", "HostIntegration")] public void HostTest() {}
            }
            """);
        fixture.RecordCosts("sample", (Green, 10));
        var progress = new List<string>();

        Assert.Null(MainVerificationShardPlanFeed.ForWorkspace(fixture.Workspace, progress.Add).Plan(commit));

        var fallback = Assert.Single(progress);
        Assert.StartsWith($"MAIN_VERIFICATION_SHARD_PLAN result=fallback commit={commit} reason=inventory:", fallback);
        Assert.Contains(HostOnly, fallback, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("IDisposable", "namespace Example { public interface IDisposable {} }", false)]
    [InlineData("System.IDisposable", "namespace Other { public interface IDisposable {} }", false)]
    [InlineData("System.IDisposable", "namespace Other { public class Outer { public enum IDisposable { Value } } }", true)]
    [InlineData("System.IDisposable", "namespace Other { public delegate void IDisposable<T>(); }", true)]
    [InlineData("System.IDisposable", """
        #if DEBUG
        namespace Other { public interface IDisposable {} }
        #endif
        """, true)]
    [InlineData("System.IDisposable", """
        namespace Other;
        #if OUTER
        public interface
        #if FIRST
        IOther {}
        #elif INNER
        @IDisposable {}
        #else
        IFallback {}
        #endif
        #endif
        """, true)]
    public void LookalikeDisposableInterfaceCannotProveHostOnlyExclusion(
        string baseType, string declaration, bool outsideTestProject)
    {
        using var fixture = new Fixture();
        if (outsideTestProject)
        {
            var directory = Path.Combine(fixture.Workspace.ExecutionDirectory, "config");
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "Lookalike.g.cs"), declaration);
        }

        var commit = fixture.Commit($$"""
            namespace Example;
            public sealed class AGreenTests { [Xunit.Fact] public void Runs() {} }
            public sealed class HostOnlyTests : {{baseType}}
            {
                [Xunit.Fact, Xunit.Trait("Category", "HostIntegration")] public void HostTest() {}
                public void Dispose() {}
            }
            """, helperSource: outsideTestProject ? null : declaration);
        fixture.RecordCosts("sample", (Green, 10));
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
        fixture.RecordCosts("sample", (Green, 1));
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
    public void CoordinatorWithNoPlanExecutesOneWholeTreeGate()
    {
        using var fixture = new Fixture();
        var commit = fixture.Commit("namespace Example; public sealed class AGreenTests { [Xunit.Fact] public void Runs() {} }");
        var progress = new List<string>();
        using var coordinator = fixture.CreateOwnedCoordinator(commit, progress);
        Assert.Equal(MainFullVerificationScheduler.Decision.Admit, coordinator.Service(0, () => true));
        var (path, claimed) = fixture.ClaimAttempt();
        Assert.Null(claimed.ShardPlan);
        Assert.Contains(progress, line => line.Contains("reason=history-coverage:missingClasses=1 totalClasses=1",
            StringComparison.Ordinal));

        var workspace = fixture.Workspace;
        var acceptance = new ConductorParallelAcceptanceAttemptCoordinator(workspace.OrchestratorDirectory, "main",
            executionDirectory: workspace.ExecutionDirectory,
            buildStorageRoot: new(Path.Combine(workspace.ExecutionDirectory, "build-storage")));
        var verifier = new WholeTreeVerifier(fixture);
        var runner = new MainFullVerificationRunner(workspace, verifier, acceptance, new(fixture.Events), new(fixture.Events));
        var run = Assert.IsType<MainFullVerificationRun>(runner.TryReserve(claimed.Commit, CancellationToken.None, claimed.ShardPlan));
        var result = MainFullVerificationAttemptCoordinator.ExecuteOwnedRun(path, claimed, run, fixture.Store,
            CancellationToken.None, () => throw new InvalidOperationException("A whole-tree gate cannot publish a shard hold."));

        Assert.True(result.Outcome == "passed", $"Expected a passed whole-tree gate. Outcome={result.Outcome}, detail={result.Detail}");
        Assert.Null(result.Shards);
        Assert.Null(Assert.Single(verifier.ShardSelections));
        Assert.Equal(1, result.ExecutedClassCount);
        Assert.True(MainFullVerificationAttemptCoordinator.Publish(path, claimed, result, Now));
        coordinator.Poll();
        Assert.Equal("passed", fixture.Store.Latest("completed")?.Result?.Outcome);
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
        fixture.RecordCosts("sample", (Red, 3000), (Green, 3000));
        var progress = new List<string>();
        using var coordinator = fixture.CreateOwnedCoordinator(commit, progress);

        Assert.Equal(MainFullVerificationScheduler.Decision.Admit, coordinator.Service(0, () => true));
        var (path, claimed) = fixture.ClaimAttempt();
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

    [Fact]
    public void ProjectInputsPlanSingleProjectOrHostShards()
    {
        var cost = MainVerificationShardDeadlineBound.PerGateFixedSeconds;
        var medians = new Dictionary<string, double>
        {
            [Red] = cost, [Green] = cost, [Skipped] = cost / 2d, [HostOnly] = cost / 2d
        };
        var projects = new Dictionary<string, string>
        {
            [Red] = "First", [Green] = "Second", [Skipped] = "Third", [HostOnly] = "Fourth"
        };
        var progress = new List<string>();
        var feed = new MainVerificationShardPlanFeed(_ => (medians.Keys.ToArray(), 2),
            () => medians, () => [], () => null, progress.Add, _ => projects, 1);

        var plan = feed.Plan("commit");
        Assert.Equal("MAIN_VERIFICATION_SHARD_PLAN result=planned commit=commit shardCount=3 projectSplit=true",
            Assert.Single(progress));

        Assert.NotNull(plan);
        Assert.Collection(plan,
            first => Assert.Equal(Green, Assert.Single(first.Classes)),
            host =>
            {
                Assert.Equal(new[] { HostOnly, Skipped }, host.Classes);
                Assert.Equal(medians[HostOnly], host.EstimatedSeconds);
            },
            last => Assert.Equal(Red, Assert.Single(last.Classes)));
    }

    [Fact]
    public void FeedWithoutProjectInputsPlansAsBefore()
    {
        var inventory = new[] { Red, Green, Skipped };
        var medians = inventory.ToDictionary(name => name, _ => MainVerificationShardPlanFeed.TargetSeconds);
        var progress = new List<string>();
        var feed = new MainVerificationShardPlanFeed(_ => (inventory, 2), () => medians, () => [], () => null,
            progress.Add);
        var expected = new MainVerificationShardPlanner().Plan(
            inventory.Select(name => new MainVerificationShardClass(name, medians[name])).ToArray(),
            [], [], 2, MainVerificationShardPlanFeed.TargetSeconds);

        var actual = feed.Plan("commit");
        Assert.Equal($"MAIN_VERIFICATION_SHARD_PLAN result=planned commit=commit shardCount={expected.Count} " +
            "projectSplit=false reason=no-executor-slots", Assert.Single(progress));

        Assert.NotNull(actual);
        Assert.Equal(expected.Select(s => s.EstimatedSeconds), actual.Select(s => s.EstimatedSeconds));
        Assert.All(expected.Zip(actual), pair => Assert.Equal<string>(pair.First.Classes, pair.Second.Classes));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(null)]
    public void SharedSelectorUsesHostPoolAndReportsFirstPair(int? slots)
    {
        var map = new MainVerificationProjectMap();
        map.Add(Red, "First");
        map.Add(Green, "Second");
        map.Add(Green, "Second");
        map.Add(Skipped, "First");
        map.Add(Skipped, "Second");
        map.Add(Skipped, "Third");
        Assert.False(map.Projects.ContainsKey(Skipped));

        var cost = MainVerificationShardDeadlineBound.PerGateFixedSeconds;
        var medians = new Dictionary<string, double> { [Red] = cost, [Green] = cost, [Skipped] = 10 };
        var progress = new List<string>();
        var feed = new MainVerificationShardPlanFeed(_ => (medians.Keys.ToArray(), 2, map),
            () => medians, () => [], () => null, progress.Add, slots);

        var plan = feed.Plan("commit");

        Assert.NotNull(plan);
        if (slots.HasValue)
        {
            Assert.Collection(plan,
                first => Assert.Equal(Green, Assert.Single(first.Classes)),
                host => Assert.Equal(Skipped, Assert.Single(host.Classes)),
                last => Assert.Equal(Red, Assert.Single(last.Classes)));
        }
        else
        {
            Assert.Equal(new[] { Green, Skipped, Red }, Assert.Single(plan).Classes);
        }
        var split = slots.HasValue ? "shardCount=3 projectSplit=true" :
            "shardCount=1 projectSplit=false reason=no-executor-slots";
        Assert.Equal($"MAIN_VERIFICATION_SHARD_PLAN result=planned commit=commit {split} " +
            $"sharedSelector={Skipped} sharedProject1=First sharedProject2=Second", Assert.Single(progress));
    }

    [Fact]
    public void UniqueProjectsPreserveExecutorShardsAndSmallProjectPool()
    {
        var map = new MainVerificationProjectMap();
        map.Add(Red, "First");
        map.Add(Green, "Second");
        map.Add(Skipped, "Third");
        map.Add(HostOnly, "Fourth");
        var cost = MainVerificationShardDeadlineBound.PerGateFixedSeconds;
        var medians = new Dictionary<string, double>
        {
            [Red] = cost, [Green] = cost, [Skipped] = cost / 2d, [HostOnly] = cost / 2d
        };
        var progress = new List<string>();
        var feed = new MainVerificationShardPlanFeed(_ => (medians.Keys.ToArray(), 2, map),
            () => medians, () => [], () => null, progress.Add, 1);

        var plan = feed.Plan("commit");

        Assert.NotNull(plan);
        Assert.Collection(plan,
            first => Assert.Equal(Green, Assert.Single(first.Classes)),
            host => Assert.Equal(new[] { HostOnly, Skipped }, host.Classes),
            last => Assert.Equal(Red, Assert.Single(last.Classes)));
        Assert.Equal("MAIN_VERIFICATION_SHARD_PLAN result=planned commit=commit shardCount=3 projectSplit=true",
            Assert.Single(progress));
    }

    [Fact]
    public void NoExecutorSlotsReportsReturnedShardCount()
    {
        var progress = new List<string>();
        var feed = FromInventory([Red], new Dictionary<string, double> { [Red] = 10 }, progress);

        Assert.NotNull(feed.Plan("candidate"));
        Assert.Equal("MAIN_VERIFICATION_SHARD_PLAN result=planned commit=candidate shardCount=1 " +
            "projectSplit=false reason=no-executor-slots", Assert.Single(progress));
    }

    private static string[] Inventory(int count) =>
        Enumerable.Range(0, count).Select(index => $"Example.Class{index:D4}Tests").ToArray();

    private static MainVerificationShardPlanFeed FromInventory(string[] inventory, Dictionary<string, double> medians,
        List<string> progress, int laneCount = 23) =>
        new(_ => (inventory, laneCount), () => medians, () => [], () => null, progress.Add);

    private sealed class WholeTreeVerifier(Fixture fixture) : IGoalAcceptanceVerifier
    {
        internal List<IReadOnlySet<string>?> ShardSelections { get; } = [];

        public Task<AcceptanceVerificationResult> RunOwnedAsync(string worktreePath, GoalId? goalId,
            IReadOnlyList<string>? changedFiles, int? stableSlotIndex, DotnetBuildEnvironmentLease? stableSlotLease,
            IAcceptanceAttemptExecutionOwner executionOwner)
        {
            var owner = (AcceptanceAttemptExecutionOwner)executionOwner;
            ShardSelections.Add(owner.MainShardClasses);
            var lanePlan = new AcceptanceGateLanePlan(AcceptanceGateLanePlan.CurrentSchemaVersion,
                owner.Identity.AttemptId, [FixtureTestCheck], []);
            File.WriteAllText(owner.ResultsPrefix + AcceptanceGateLanePlan.ArtifactSuffix, lanePlan.ToJson());
            var verification = fixture.PassWithEvidenceFor([Green]);
            return Task.FromResult(verification with
            {
                Checks = [new(FixtureTestCheck, true, 0, null, TestResultPaths: verification.TestResultPaths)],
                RequiredTestCheckNames = [FixtureTestCheck]
            });
        }

        public Task<FocusedEvidenceRunResult> RunFocusedEvidenceOwnedAsync(string worktreePath, GoalId? goalId,
            string request, IAcceptanceFocusedVerificationOwner executionOwner, int? stableSlotIndex = null,
            DotnetBuildEnvironmentLease? stableSlotLease = null, bool runBaselineArm = false) =>
            throw new InvalidOperationException("The passing fixture must not rerun.");
    }

    internal sealed class Fixture : IDisposable
    {
        internal const string TestProject = "tests/Fixture.Tests.csproj";
        internal static string IncidentGuardClass => typeof(SlotFixtureCollectionGuardTests).FullName!;
        internal static IReadOnlyList<string> IncidentHostOnlyClasses { get; } =
        [
            typeof(DotnetBuildEnvironmentManagerTestsLocalHostOnlyHandleProbe).FullName!,
            typeof(ConductorLoopHandoffWindowsStdoutInheritanceTests).FullName!,
            typeof(ConductorLoopHandoffWindowsSuppressionFailureTests).FullName!,
        ];
        private readonly ConductorStartSupport.Fixture _root = new();
        private readonly List<(string Path, Guid Id)> _launches = [];
        private readonly SpawnProcessIdentity _owner;
        internal OrchestratorWorkspace Workspace => _root.Workspace with { IntegrationBranch = "main" };
        internal SqliteRunEventStore Events { get; }
        internal MainFullVerificationStore Store { get; }
        internal string TestSource => Path.Combine(Workspace.ExecutionDirectory, "tests", "FixtureTests.cs");

        internal Fixture()
        {
            Events = new(Workspace.RunEventStorePath);
            Store = new(Workspace.RunEventStorePath);
            _owner = new(4242, Now, Path.Combine(Workspace.ExecutionDirectory, "dotnet.exe"));
        }

        internal MainFullVerificationCoordinator CreateOwnedCoordinator(string commit, List<string> progress)
        {
            var attempts = new MainFullVerificationAttemptCoordinator(Workspace, () => Now,
                (path, id) =>
                {
                    _launches.Add((path, id));
                    return _owner.ProcessId;
                },
                pid =>
                {
                    var (path, id) = Assert.Single(_launches);
                    return new(pid, 1, "dotnet", _owner.ImagePath, _owner.StartedAt,
                        $"dotnet app.dll {MainFullVerificationAttemptCoordinator.OwnedProcessSubcommandName} \"{path}\" {id:D}",
                        ProcessInspectionStatus.Available);
                },
                _ => throw new InvalidOperationException("Unexpected descendant inspection."),
                _ => throw new InvalidOperationException("Unexpected process stop."));
            var coordinator = MainVerificationShardPlanFeed.CreateCoordinator(Workspace, progress.Add,
                callback => new(Store, CollaborationItemStore.ForDirectory(Workspace.OrchestratorDirectory),
                    1, () => commit, (_, _) => new((_, _) => throw new InvalidOperationException("Expected an owned attempt.")),
                    () => Now, progress.Add, attempts, callback));
            Assert.NotNull(coordinator);
            return coordinator;
        }

        internal (string Path, MainFullVerificationAttempt Attempt) ClaimAttempt()
        {
            var (path, id) = Assert.Single(_launches);
            var claimed = MainFullVerificationAttemptCoordinator.Claim(path, id, _owner, () => Now);
            Assert.NotNull(claimed);
            return (path, claimed);
        }

        internal string CommitUnrunnableIncident(double greenSeconds = 10)
        {
            var sourceDirectory = Path.Combine(VerifiedRepositoryRoot.Find(), "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests");
            var fixtureDirectory = Path.GetDirectoryName(TestSource)!;
            Directory.CreateDirectory(fixtureDirectory);
            foreach (var className in IncidentHostOnlyClasses.Append(IncidentGuardClass))
            {
                var fileName = className[(className.LastIndexOf('.') + 1)..] + ".cs";
                File.Copy(Path.Combine(sourceDirectory, fileName), Path.Combine(fixtureDirectory, fileName));
            }

            var commit = Commit("""
                namespace Example;
                public sealed class AGreenTests { [Xunit.Fact] public void Runs() {} }
                """);
            RecordCosts("incident", [(Green, greenSeconds), (IncidentGuardClass, 10d),
                .. IncidentHostOnlyClasses.Select(name => (name, 10d))]);
            return commit;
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
            project.Save(Path.Combine(root, TestProject));
            File.WriteAllText(Path.Combine(root, "config", "acceptance-manifest.json"), $$"""
                {
                  "engine": { "mtpInvocations": [{
                    "project": "{{TestProject}}",
                    "executablePathTemplate": "bin/Fixture{executableExtension}",
                    "arguments": ["{executable}"]
                  }] },
                  "checks": [{
                    "name": "{{FixtureTestCheck}}", "type": "dotnet-test", "runner": "mtp", "project": "{{TestProject}}"
                  }]
                }
                """);
            Git("add", "--", "config", "tests");
            Git("-c", "user.name=Test", "-c", "user.email=test@example.invalid",
                "commit", "--no-verify", "--no-gpg-sign", "-m", "fixture tests");
            return Git("rev-parse", "HEAD");
        }

        internal void RecordCosts(string attempt, params (string Name, double Seconds)[] costs)
        {
            Assert.Null(AcceptanceClassDurationHistoryStore.RecordAttempt(Workspace.ExecutionDirectory, attempt,
                costs.Select(cost => new AcceptanceClassDurationHistoryStore.Sample(attempt, "fixture", cost.Name, cost.Seconds)).ToArray(),
                5, completed: true, passed: true));
        }

        internal AcceptanceVerificationResult PassWithEvidenceFor(IEnumerable<string> classes) =>
            PassWithClassOutcomes(classes.Select(name => (name, "Passed")));

        internal AcceptanceVerificationResult PassWithClassOutcomes(IEnumerable<(string ClassName, string Outcome)> rows)
        {
            var trx = Path.Combine(Workspace.ExecutionDirectory, Guid.NewGuid().ToString("N") + ".trx");
            MainVerificationShardRunTests.WriteClassOutcomesTrx(trx, rows);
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
