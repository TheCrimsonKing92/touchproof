using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class PlannerGateExcludedClassRefusalTests
{
    private const string OptIn = "OptInHostTests";
    private const string Other = "OtherHostTests";
    private const string Ordinary = "OrdinaryTests";
    private const string BriefOnly = "BriefOnlyTests";
    private const string InfrastructureProject =
        "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Mcg.AgentOrchestrator.Infrastructure.Tests.csproj";
    private const string FixtureProject = "tests/Fixture.Tests/Fixture.Tests.csproj";

    [Fact]
    public void ExcludedClassSelectors_RefuseWholeBatchBeforeRecording()
    {
        using var fixture = new Fixture();
        // Confirm the opt-in class survives the preceding class diagnostic, even with no built-in Fact method.
        Assert.Contains("Fixture." + OptIn, DotnetTestClassListing.Read(fixture.Goal, fixture.Planner)!);

        var diagnostic = fixture.Record(Directive([Other, OptIn, "OptInHost"], "excluded") + "\n" +
            Directive([Ordinary, Other], "mixed"));

        Assert.NotNull(diagnostic);
        Assert.Contains($"Category=HostIntegration: '{Other}', '{OptIn}', 'OptInHost'.", diagnostic);
        Assert.DoesNotContain(Ordinary, diagnostic);
        Assert.Contains("Reviewer", diagnostic);
        Assert.Contains("Developer-committed negative-control test that runs on the candidate", diagnostic);
        Assert.EndsWith("then replan.", diagnostic);
        Assert.Empty(fixture.Goal.GateTestObligations);
        Assert.Empty(fixture.Kernel.ExportSnapshot().HumanInputRequests);
    }

    [Theory]
    [InlineData("mtp")]
    [InlineData("vstest")]
    public void ExplicitTraitExclusion_RefusesTheClassInItsDeclaredProject(string runner)
    {
        using var fixture = new Fixture(FixtureProject, runner, ["--filter", "Category!=HostIntegration"]);

        var diagnostic = fixture.Record(Directive([OptIn]));

        Assert.NotNull(diagnostic);
        Assert.Contains($"Category=HostIntegration: '{OptIn}'.", diagnostic);
        Assert.Empty(fixture.Goal.GateTestObligations);
    }

    [Theory]
    [InlineData(Ordinary)]
    [InlineData(BriefOnly)]
    [InlineData("MethodTraitTests")]
    [InlineData("InheritedTraitTests")]
    public void NonExcludedSelectors_RecordUnderAnExcludingCheck(string selector)
    {
        using var fixture = new Fixture();
        AssertExclusionIsActive(fixture);

        Assert.Null(fixture.Record(Directive([selector])));

        AssertRecorded(fixture, selector);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NonExcludingBinding_RecordsTaggedClassDespiteOtherExcludingCheck(bool sameProject)
    {
        using var fixture = sameProject
            ? new Fixture()
            : new Fixture(FixtureProject, arguments: ["--filter", "Category!=HostIntegration"]);
        AssertExclusionIsActive(fixture);
        if (sameProject)
            fixture.AddCheck(InfrastructureProject, "vstest", ["--filter", "FullyQualifiedName~OptInHostTests"]);
        else
        {
            fixture.SetCheckArguments(FixtureProject, []);
            fixture.AddCheck(InfrastructureProject, "mtp", []);
            fixture.WriteSource(InfrastructureProject, "UnrelatedTests.cs", """
                [Xunit.Trait("Category", "HostIntegration")]
                public class UnrelatedTests { [Xunit.Fact] public void Runs() { } }
                """);
        }

        Assert.Null(fixture.Record(Directive([OptIn])));

        AssertRecorded(fixture, OptIn);
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("empty")]
    [InlineData("unreadable")]
    public void UnavailableTraitListing_RecordsTheSameTaggedClass(string listingState)
    {
        using var fixture = new Fixture();
        AssertExclusionIsActive(fixture);
        var listingCalls = 0;

        var diagnostic = fixture.Record(Directive([OptIn]), (_, _) =>
        {
            listingCalls++;
            return listingState switch
            {
                "unavailable" => null,
                "empty" => [],
                _ => throw new IOException("Trait listing unavailable")
            };
        });

        Assert.Equal(1, listingCalls);
        Assert.Null(diagnostic);
        AssertRecorded(fixture, OptIn);
    }

    private static void AssertExclusionIsActive(Fixture fixture)
    {
        var diagnostic = fixture.Record(Directive([OptIn]));
        Assert.NotNull(diagnostic);
        Assert.Contains($"Category=HostIntegration: '{OptIn}'.", diagnostic);
        Assert.Empty(fixture.Goal.GateTestObligations);
    }

    private static void AssertRecorded(Fixture fixture, string selector)
    {
        Assert.Equal([selector], Assert.Single(fixture.Goal.GateTestObligations).Selectors);
        Assert.Empty(fixture.Kernel.ExportSnapshot().HumanInputRequests);
    }

    private static string Directive(string[] selectors, string key = "gate") =>
        "PLANNER_EVIDENCE_REQUEST: " + JsonSerializer.Serialize(new
        {
            criterion_index = 1, evidence_key = key, availability = "post-implementation",
            owner = "acceptance-gate", tests = selectors, needed = "candidate test receipt",
            reason = "Acceptance executes the candidate"
        });

    private sealed class Fixture : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "mcg-planner-traits-" + Guid.NewGuid().ToString("N"));
        private readonly List<(string Project, string Runner, string[] Arguments)> checks = [];
        internal AgentOrchestratorKernel Kernel { get; } = new();
        internal TaskSpec Planner { get; } = new(TaskId.New(), "Plan", AgentRole.Planner);
        internal Goal Goal { get; }

        internal Fixture(string project = InfrastructureProject, string runner = "mtp", string[]? arguments = null)
        {
            Directory.CreateDirectory(Path.Combine(root, "config"));
            AddCheck(project, runner, arguments ?? []);
            WriteSource(project, "FixtureTests.cs", """
                namespace Fixture;

                public sealed class OptInFixtureFactAttribute : Xunit.FactAttribute { }

                public partial class OptInHostTests { [OptInFixtureFact] public void Runs() { } }

                [Trait("Category", "HostIntegration")]
                public class OtherHostTests { [Xunit.Fact] public void Runs() { } }

                public class OrdinaryTests { [Xunit.Fact] public void Runs() { } }

                public class MethodTraitTests
                {
                    [Xunit.Fact, Xunit.Trait("Category", "HostIntegration")]
                    public void Runs() { }
                }

                [Xunit.Trait("Category", "HostIntegration")]
                public abstract class HostBase { }

                public class InheritedTraitTests : HostBase { [Xunit.Fact] public void Runs() { } }
                """);
            WriteSource(project, "OptInTraits.cs", """
                namespace Fixture;
                [global::Xunit.TraitAttribute("Category", "HostIntegration")]
                public partial class OptInHostTests { }
                """);
            Goal = Kernel.CreateGoal($"Create {BriefOnly} and check the existing {OptIn}.", [Planner]);
            Kernel.SetGoalRefinedSpec(Goal.Id, new RefinedSpec("Validate selectors",
                ["Acceptance executes the candidate checks."], VerificationClass.TestVerifiable, [], []));
            Kernel.ActivateGoal(Goal.Id, AgentCatalog.Default().Agents);
            Kernel.RecordTaskDispatch(Goal.Id, Planner.Id, new TaskDispatchRecord("planner", "plan", root, DateTimeOffset.UtcNow));
        }

        internal void AddCheck(string project, string runner, string[] arguments)
        {
            WriteSource(project, Path.GetFileName(project), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            checks.Add((project, runner, arguments));
            WriteManifest();
        }

        internal void SetCheckArguments(string project, string[] arguments)
        {
            var check = Assert.Single(checks, check => check.Project == project);
            checks[checks.IndexOf(check)] = (project, check.Runner, arguments);
            WriteManifest();
        }

        private void WriteManifest() => File.WriteAllText(Path.Combine(root, "config", "acceptance-manifest.json"),
            JsonSerializer.Serialize(new
            {
                checks = checks.Select((check, index) => new
                {
                    name = $"check {index}", type = "dotnet-test", project = check.Project,
                    runner = check.Runner, arguments = check.Arguments
                })
            }));

        internal void WriteSource(string project, string file, string content)
        {
            var directory = Path.Combine(root, Path.GetDirectoryName(project)!);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, file), content);
        }

        internal string? Record(string output, Func<Goal, TaskSpec, IReadOnlyList<PlannerDeclaredClassTraits>?>? source = null)
        {
            var batch = AgentOutputDirectives.ParseHumanInputRequest(output, AgentRole.Planner);
            Assert.False(batch.IsMalformed, batch.Diagnostic);
            Assert.NotEmpty(batch.Directives);
            var recorder = new PlannerEvidenceRecorder(Kernel, new object(), new SystemClock(), (_, _, _, _) => { },
                DeclaredGateCheckSource.For(null), (_, _) => null, DotnetTestClassListing.Read,
                source ?? PlannerGateTraitListingSource.For(null));
            return recorder.Record(Goal, Planner, batch, Goal.AuthoritativeBrief.Version, out _);
        }

        public void Dispose() => Directory.Delete(root, recursive: true);
    }
}
