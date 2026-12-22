using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.App.Orchestration.MainVerificationUnrunnableClassProof.Reason;
using Fixture = Mcg.AgentOrchestrator.Infrastructure.Tests.MainVerificationShardPlanFeedTests.Fixture;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: each fixture uses a private checkout, run-event database and duration history.
public sealed class MainVerificationUnrunnableClassProofTests
{
    private const string Green = "Example.AGreenTests";

    [Fact]
    public void ExecuteShard_NotExecutedIncidentRowsAndAPassedRow_ProveTheShard()
    {
        using var fixture = new Fixture();
        string[] planned = [Green, .. Fixture.IncidentHostOnlyClasses];
        var shard = new MainVerificationShard(planned, 10);

        var result = MainFullVerificationRunner.ExecuteShard(shard,
            _ => fixture.PassWithClassOutcomes([(Green, "Passed"),
                .. Fixture.IncidentHostOnlyClasses.Select(name => (name, "NotExecuted"))]), _ => new("passed"));

        Assert.Equal("passed", result.Outcome);
        Assert.Equal(planned.Length, result.ExecutedClassCount);
        Assert.Equal(planned.Order(StringComparer.Ordinal), result.ExecutedClasses);
    }

    [Fact]
    public void ExecuteShard_RunnableClassWithoutAResult_IsIncomplete()
    {
        using var fixture = new Fixture();
        const string missing = "Example.MissingTests";
        var commit = fixture.Commit("""
            namespace Example;
            public sealed class AGreenTests { [Xunit.Fact] public void Runs() {} }
            public sealed class MissingTests { [Xunit.Fact] public void Runs() {} }
            """);
        fixture.RecordCosts("missing-row", (Green, 10d), (missing, 10d));
        Assert.Equal(Runnable, ReadProof(fixture).Classify(missing));
        var shard = Assert.Single(Plan(fixture, commit));
        Assert.Equal(new[] { Green, missing }, shard.Classes);

        var result = MainFullVerificationRunner.ExecuteShard(shard,
            _ => fixture.PassWithEvidenceFor([Green]), _ => new("passed"));

        Assert.Equal("incomplete", result.Outcome);
        Assert.Equal("shard-execution-unproven", result.Detail);
        Assert.Equal(1, result.ExecutedClassCount);
        Assert.Equal(1, result.MissingClassCount);
        Assert.Equal(missing, Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<string>>(result.MissingClasses)));
    }

    [Fact]
    public void Classify_MixedInheritedAndConditionalSources_StayPlanned()
    {
        using var fixture = new Fixture();
        var commit = fixture.Commit("""
            namespace Example;
            public class MixedTests
            {
                [Xunit.Fact(Skip = "permanent")] public void Skipped() {}
                [Xunit.Fact] public void Runs() {}
            }
            public class Base {}
            public class InheritedTests : Base
            {
                [Xunit.Fact] public void Runs() {}
            }
            public class Outer
            {
                public class VisibleTests { [Xunit.Fact] public void Runs() {} }
            }
            """, """
            namespace Example;
            public class DirectiveTests
            {
                [Xunit.Fact(Skip = "permanent")] public void Runs() {}
            #if FIXTURE
                private const string Fixture = "enabled";
            #endif
            }
            """, defineConstants: "FIXTURE");
        string[] names = ["Example.DirectiveTests", "Example.InheritedTests", "Example.MixedTests", "Example.Outer+VisibleTests"];
        fixture.RecordCosts("fixture", names.Select(name => (name, 10d)).ToArray());

        var proof = ReadProof(fixture);

        Assert.All(names, name => Assert.Equal(Runnable, proof.Classify(name)));
        Assert.Equal(names, Plan(fixture, commit).SelectMany(shard => shard.Classes).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Classify_AbstractAndPrivatelyEnclosedTypes_AreUndiscoverable()
    {
        using var fixture = new Fixture();
        fixture.Commit("""
            namespace Example;
            public abstract class AbstractTests { [Xunit.Fact] public void Runs() {} }
            public class Outer
            {
                static class Hidden
                {
                    public class HiddenTests { [Xunit.Fact(Skip = "permanent")] public void Runs() {} }
                }
                public class VisibleTests { [Xunit.Fact] public void Runs() {} }
            }
            #if FIXTURE
            public
            #endif
            class ConditionalContainer
            {
                public class VisibleTests { [Xunit.Fact] public void Runs() {} }
            }
            """, defineConstants: "FIXTURE");

        var proof = ReadProof(fixture);

        Assert.Equal(Undiscoverable, proof.Classify("Example.AbstractTests"));
        Assert.Equal(Undiscoverable, proof.Classify("Example.Outer+Hidden+HiddenTests"));
        Assert.Equal(Runnable, proof.Classify("Example.Outer+VisibleTests"));
        Assert.Equal(Runnable, proof.Classify("Example.ConditionalContainer+VisibleTests"));
    }

    [Fact]
    public void Classify_OnlyUnconditionalLiteralSkips_ProvesSkippedByDeclaration()
    {
        using var fixture = new Fixture();
        fixture.Commit("""
            using Xunit;
            namespace Example;
            public partial class SkippedTests
            {
                [Fact(Skip = " ")] public void Fact() {}
            }
            public class EmptyTests { [Fact(Skip = "")] public void Runs() {} }
            public class ConstantTests
            {
                private const string Reason = "permanent";
                [Fact(Skip = Reason)] public void Runs() {}
            }
            public class ConditionalTests
            {
                public static bool Enabled => true;
                [Fact(Skip = "conditional", SkipUnless = nameof(Enabled))] public void Runs() {}
            }
            public sealed class CustomFactAttribute : FactAttribute {}
            public class CustomTests { [CustomFact(Skip = "permanent")] public void Runs() {} }
            """, """
            namespace Example;
            public partial class SkippedTests
            {
                [global::Xunit.TheoryAttribute(Skip = "permanent"), Xunit.InlineData(1)]
                public void Theory(int value) {}
            }
            """);

        var proof = ReadProof(fixture);

        Assert.Equal(SkippedByDeclaration, proof.Classify("Example.SkippedTests"));
        Assert.Equal(Runnable, proof.Classify("Example.EmptyTests"));
        Assert.Equal(Runnable, proof.Classify("Example.ConstantTests"));
        Assert.Equal(Runnable, proof.Classify("Example.ConditionalTests"));
        Assert.Equal(Runnable, proof.Classify("Example.CustomTests"));
    }

    [Fact]
    public void Classify_RelativeXunitInShadowedNamespace_StaysPlanned()
    {
        using var fixture = new Fixture();
        var commit = fixture.Commit("""
            namespace Example.Nested
            {
                using Xunit;
                public class RelativeTests { [Xunit.Fact(Skip = "custom")] public void Runs() {} }
                public class ImportedTests { [Fact(Skip = "custom")] public void Runs() {} }
                public class GlobalTests { [global::Xunit.Fact(Skip = "permanent")] public void Runs() {} }
            }
            namespace Other
            {
                public class UnshadowedTests { [Xunit.Fact(Skip = "permanent")] public void Runs() {} }
            }
            """, """
            namespace Example.@Xunit;
            public sealed class FactAttribute : global::Xunit.FactAttribute
            {
                public new string? Skip { get; set; }
            }
            """);
        string[] planned = ["Example.Nested.ImportedTests", "Example.Nested.RelativeTests"];
        fixture.RecordCosts("shadowing", planned.Select(name => (name, 10d)).ToArray());

        var proof = ReadProof(fixture);

        Assert.All(planned, name => Assert.Equal(Runnable, proof.Classify(name)));
        Assert.Equal(SkippedByDeclaration, proof.Classify("Example.Nested.GlobalTests"));
        Assert.Equal(SkippedByDeclaration, proof.Classify("Other.UnshadowedTests"));
        Assert.Equal(planned, Plan(fixture, commit).SelectMany(shard => shard.Classes).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Classify_ConditionalRelativeXunitShadowInAnotherFile_StaysPlanned()
    {
        using var fixture = new Fixture();
        const string relative = "Example.Nested.RelativeTests";
        var commit = fixture.Commit("""
            namespace Example.Nested;
            public class RelativeTests { [Xunit.Fact(Skip = "custom")] public void Runs() {} }
            public class GlobalTests { [global::Xunit.Fact(Skip = "permanent")] public void Runs() {} }
            """, """
            #if FIXTURE
            namespace Example.@Xunit;
            public sealed class FactAttribute : global::Xunit.FactAttribute
            {
                public new string? Skip { get; set; }
            }
            #endif
            """, defineConstants: "FIXTURE");
        fixture.RecordCosts("conditional-shadowing", (relative, 10d));

        var proof = ReadProof(fixture);
        Assert.Equal(Runnable, proof.Classify(relative));
        Assert.Equal(SkippedByDeclaration, proof.Classify("Example.Nested.GlobalTests"));
        Assert.Equal(relative, Assert.Single(Plan(fixture, commit).SelectMany(shard => shard.Classes)));
    }

    [Fact]
    public void Classify_StructuralUndiscoverability_OverridesUnresolvedTestShapes()
    {
        using var fixture = new Fixture();
        fixture.Commit("""
            namespace Example;
            public class Outer
            {
                private static class Hidden
                {
                    public class Base {}
                    public class InheritedTests : Base { [Xunit.Fact] public void Runs() {} }
                    public class UnknownTests { [Xunit.Fact, System.Obsolete] public void Runs() {} }
                }
            }
            """, """
            global using X = Xunit;
            namespace Example;
            public abstract class AliasedTests
            {
                [X.Fact] public void Runs() {}
            #if FIXTURE
                private const int Enabled = 1;
            #endif
            }
            """, defineConstants: "FIXTURE");

        var proof = ReadProof(fixture);

        Assert.Equal(Undiscoverable, proof.Classify("Example.Outer+Hidden+InheritedTests"));
        Assert.Equal(Undiscoverable, proof.Classify("Example.Outer+Hidden+UnknownTests"));
        Assert.Equal(Undiscoverable, proof.Classify("Example.AliasedTests"));
    }

    [Fact]
    public void Classify_PartialClassWithAConditionalPart_StaysRunnable()
    {
        using var fixture = new Fixture();
        fixture.Commit("""
            namespace Example;
            public partial class PartialTests { [Xunit.Fact(Skip = "permanent")] public void Skipped() {} }
            """, """
            namespace Example;
            #if FIXTURE
            public partial class PartialTests { [Xunit.Fact] public void Runs() {} }
            #endif
            """, defineConstants: "FIXTURE");

        Assert.Equal(Runnable, ReadProof(fixture).Classify("Example.PartialTests"));
    }

    [Fact]
    public void Classify_ConditionalEnclosingTypeReplacement_StaysPlanned()
    {
        using var fixture = new Fixture();
        const string nested = "Example.Outer+VisibleTests";
        var commit = fixture.Commit("""
            #if !FIXTURE
            namespace Example
            {
                internal class Outer
                {
                    public class VisibleTests { [Xunit.Fact] public void Runs() {} }
                }
            }
            #endif
            """, """
            #if FIXTURE
            namespace Example
            {
                public class Outer
                {
                    public class VisibleTests { [Xunit.Fact] public void Runs() {} }
                }
            }
            #endif
            """, defineConstants: "FIXTURE");
        fixture.RecordCosts("conditional-enclosure", (nested, 10d));

        Assert.Equal(Runnable, ReadProof(fixture).Classify(nested));
        Assert.Equal(nested, Assert.Single(Plan(fixture, commit).SelectMany(shard => shard.Classes)));
    }

    private static MainVerificationUnrunnableClassProof ReadProof(Fixture fixture)
    {
        var root = fixture.Workspace.ExecutionDirectory;
        return new(FocusedEvidenceRequestResolver.EnumerateFocusedEvidenceSourceFiles(root, Fixture.TestProject)
            .Select(path => (path, FocusedEvidenceDeclarationFactStore.Current.Read(path, root))));
    }

    private static IReadOnlyList<MainVerificationShard> Plan(Fixture fixture, string commit)
    {
        var progress = new List<string>();
        var plan = MainVerificationShardPlanFeed.ForWorkspace(fixture.Workspace, progress.Add).Plan(commit);
        Assert.True(plan is not null, string.Join(Environment.NewLine, progress));
        return plan;
    }
}
