using Mcg.AgentOrchestrator.Infrastructure;

public sealed class FocusedEvidenceMatchedClassBudgetTests
{
    [Fact]
    public void FamilyTermsRecordEightClassesAndUseManifestBudget()
    {
        using var fixture = new Fixture();
        fixture.Write("Family.cs", """
            namespace Fixture;
            public partial class CliCommandTests { }
            public class CliCommandTestsDelta { }
            public class CliCommandTestsBeta { }
            public class CliCommandTestsAlpha { }
            public class CliCommandTestsGamma { }
            public class CliHelpTestsExtra { }
            public class CliHelpTests { }
            public class CliOwnerDigestCommandReworkByCauseTests { }
            """);
        fixture.Write("Partial.cs", "namespace Fixture; public partial class CliCommandTests { }");
        const string filter = "FullyQualifiedName~CliCommandTests|FullyQualifiedName~CliHelpTests|FullyQualifiedName~CliOwnerDigestCommandReworkByCauseTests";

        var check = fixture.Build(filter);

        Assert.Null(check.TimeoutMinutes);
        Assert.Equal(["--verbosity", "minimal", "--filter", filter], check.Arguments);
        Assert.Collection(check.FocusedEvidenceMatchedClasses,
            selection => AssertSelection(selection, "CliCommandTests", "CliCommandTests", "CliCommandTestsAlpha", "CliCommandTestsBeta", "CliCommandTestsDelta", "CliCommandTestsGamma"),
            selection => AssertSelection(selection, "CliHelpTests", "CliHelpTests", "CliHelpTestsExtra"),
            selection => AssertSelection(selection, "CliOwnerDigestCommandReworkByCauseTests", "CliOwnerDigestCommandReworkByCauseTests"));
    }

    [Fact]
    public void UniqueClassTermsKeepShortBudgetAndFilter()
    {
        using var fixture = new Fixture();
        fixture.Write("Unique.cs", "namespace Fixture; public class AlphaTests { } public class BetaTests { } public class GammaTests { }");
        const string filter = "FullyQualifiedName~AlphaTests|FullyQualifiedName~BetaTests|FullyQualifiedName~GammaTests";

        var check = fixture.Build(filter);

        Assert.Equal(10, check.TimeoutMinutes);
        Assert.Equal(["--verbosity", "minimal", "--filter", filter], check.Arguments);
        Assert.Equal("reviewer focused evidence: Infrastructure.Tests " + filter, check.Name);
        Assert.Collection(check.FocusedEvidenceMatchedClasses,
            selection => AssertSelection(selection, "AlphaTests", "AlphaTests"),
            selection => AssertSelection(selection, "BetaTests", "BetaTests"),
            selection => AssertSelection(selection, "GammaTests", "GammaTests"));
    }

    [Theory]
    [InlineData(false)]
    public void MissingDeclarationsCountOncePerTermAndKeepResolution(bool hasNonMatchingSource)
    {
        using var fixture = new Fixture();
        if (hasNonMatchingSource)
        {
            fixture.Write("Other.cs", "public class OtherTests { }");
        }
        const string fourTerms = "FullyQualifiedName~AlphaTests|FullyQualifiedName~BetaTests|FullyQualifiedName~GammaTests|FullyQualifiedName~DeltaTests";

        var shortCheck = fixture.Build(fourTerms);
        var wideCheck = fixture.Build(fourTerms + "|FullyQualifiedName~EpsilonTests");

        Assert.Equal(10, shortCheck.TimeoutMinutes);
        Assert.Null(wideCheck.TimeoutMinutes);
        Assert.Equal(4, shortCheck.FocusedEvidenceMatchedClasses.Count);
        Assert.Equal(5, wideCheck.FocusedEvidenceMatchedClasses.Count);
        Assert.All(wideCheck.FocusedEvidenceMatchedClasses, selection => Assert.Empty(selection.ClassNames));
        Assert.Equal(["--verbosity", "minimal", "--filter", fourTerms], shortCheck.Arguments);
        Assert.False(GoalAcceptanceVerifier.TryBuildFocusedEvidenceChecks(
            "Infrastructure.Tests: FullyQualifiedName~Fixture.MissingTests", new AcceptanceGateEngineSettings(), fixture.Root,
            out var checks, out _, out var rejection));
        Assert.Empty(checks);
        Assert.Equal(FocusedEvidenceRejectionCode.UnresolvableSelection, rejection.Code);
        Assert.Equal("focused evidence selection ' FullyQualifiedName~Fixture.MissingTests' does not resolve to a class or method in Infrastructure.Tests", rejection.Detail);
    }

    [Fact]
    public void UnreadableSourceKeepsOneTargetPerTerm()
    {
        using var fixture = new Fixture();
        var path = fixture.Write("Locked.cs", "public class FamilyTestsOne { } public class FamilyTestsTwo { } public class FamilyTestsThree { } public class FamilyTestsFour { } public class FamilyTestsFive { }");
        using var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var check = fixture.Build("FullyQualifiedName~FamilyTests");

        Assert.Equal(10, check.TimeoutMinutes);
        Assert.Collection(check.FocusedEvidenceMatchedClasses, selection => AssertSelection(selection, "FamilyTests"));
    }

    [Fact]
    public void OverlappingTermsCountDistinctQualifiedClasses()
    {
        using var fixture = new Fixture();
        fixture.Write("Overlap.cs", "public class FamilyTestsA { } public class FamilyTestsB { } public class FamilyTestsC { } public class FamilyTestsD { }");

        var check = fixture.Build("FullyQualifiedName~FamilyTests|FullyQualifiedName~FamilyTestsA");

        Assert.Equal(10, check.TimeoutMinutes);
        Assert.Collection(check.FocusedEvidenceMatchedClasses,
            selection => AssertSelection(selection, "FamilyTests", "FamilyTestsA", "FamilyTestsB", "FamilyTestsC", "FamilyTestsD"),
            selection => AssertSelection(selection, "FamilyTestsA", "FamilyTestsA"));
    }

    [Fact]
    public void SameSimpleNameInDifferentNamespacesCountsEachClass()
    {
        using var fixture = new Fixture();
        fixture.Write("Namespaces.cs", """
            namespace A { public class FamilyTests { } }
            namespace B { public class FamilyTests { } }
            namespace C { public class FamilyTests { } }
            namespace D { public class FamilyTests { } }
            namespace E { public class FamilyTests { } }
            """);

        var check = fixture.Build("FullyQualifiedName~FamilyTests");

        Assert.Null(check.TimeoutMinutes);
        Assert.Collection(check.FocusedEvidenceMatchedClasses, selection => AssertSelection(selection, "FamilyTests", "FamilyTests"));
    }

    [Fact]
    public void NestedAbstractAndRecordDeclarationsCountButExclusionsDoNotSubtract()
    {
        using var fixture = new Fixture();
        fixture.Write("Kinds.cs", """
            namespace Fixture;
            public class Container { public class FamilyTestsNested { } }
            public abstract class FamilyTestsAbstract { }
            public record FamilyTestsRecord;
            public class FamilyTestsOne { }
            public class FamilyTestsTwo { }
            public interface FamilyTestsInterface { }
            public struct FamilyTestsStruct { }
            """);

        var check = fixture.Build("FullyQualifiedName~FamilyTests&FullyQualifiedName!~FamilyTestsTwo");

        Assert.Null(check.TimeoutMinutes);
        Assert.Collection(check.FocusedEvidenceMatchedClasses, selection => AssertSelection(selection, "FamilyTests",
            "FamilyTestsAbstract", "FamilyTestsNested", "FamilyTestsOne", "FamilyTestsRecord", "FamilyTestsTwo"));
    }

    [Fact]
    public void GeneratedSourcesAreExcludedAndNoCrossCallCacheIsUsed()
    {
        using var fixture = new Fixture();
        fixture.Write("Tests.cs", "public class FamilyTestsOne { }");
        fixture.Write("bin/Generated.cs", "public class FamilyTestsBin { }");
        fixture.Write("obj/Generated.cs", "public class FamilyTestsObj { }");
        Assert.Equal(10, fixture.Build("FullyQualifiedName~FamilyTests").TimeoutMinutes);
        fixture.Write("More.cs", "public class FamilyTestsTwo { } public class FamilyTestsThree { } public class FamilyTestsFour { } public class FamilyTestsFive { }");

        var check = fixture.Build("FullyQualifiedName~FamilyTests");

        Assert.Null(check.TimeoutMinutes);
        Assert.Collection(check.FocusedEvidenceMatchedClasses, selection => AssertSelection(selection, "FamilyTests",
            "FamilyTestsFive", "FamilyTestsFour", "FamilyTestsOne", "FamilyTestsThree", "FamilyTestsTwo"));
    }

    [Fact]
    public void QualifiedClassAndMethodTermsKeepTheirBudgetAndSelections()
    {
        using var fixture = new Fixture();
        fixture.Write("Qualified.cs", "namespace Fixture; public class AlphaTests { [Xunit.Fact] public void Runs() { } }");
        const string filter = "FullyQualifiedName~Fixture.AlphaTests|FullyQualifiedName~Fixture.AlphaTests.Runs";

        Assert.True(GoalAcceptanceVerifier.TryBuildFocusedEvidenceChecks(
            "Infrastructure.Tests: " + filter, new AcceptanceGateEngineSettings(), fixture.Root,
            out var checks, out var coverage, out var rejection), rejection.Detail);

        Assert.All(checks, check => Assert.Equal(10, check.TimeoutMinutes));
        Assert.Collection(checks,
            classCheck =>
            {
                Assert.Equal(["--verbosity", "minimal", "--filter", "FullyQualifiedName~Fixture.AlphaTests"], classCheck.Arguments);
                Assert.Collection(classCheck.FocusedEvidenceMatchedClasses,
                    selection => AssertSelection(selection, "Fixture.AlphaTests", "AlphaTests"));
                Assert.Equal(GoalAcceptanceVerifier.FocusedEvidenceTokenKind.Class, Assert.Single(classCheck.FocusedEvidenceTokens).Kind);
            },
            methodCheck =>
            {
                Assert.Equal(["--verbosity", "minimal", "--filter", "FullyQualifiedName~Fixture.AlphaTests.Runs"], methodCheck.Arguments);
                Assert.Empty(methodCheck.FocusedEvidenceMatchedClasses);
                Assert.Equal(GoalAcceptanceVerifier.FocusedEvidenceTokenKind.Method, Assert.Single(methodCheck.FocusedEvidenceTokens).Kind);
            });
        var targetCoverage = Assert.Single(coverage.TargetToChecks);
        Assert.Equal("Infrastructure.Tests: " + filter, targetCoverage.Target);
        Assert.Equal(checks.Select(check => check.Name), targetCoverage.CheckNames);
    }

    [Fact]
    public void RepeatedSingleClassItemsDoNotReduceHistoricalBudget()
    {
        using var fixture = new Fixture();
        fixture.Write("Only.cs", "public class OnlyTests { }");
        var request = string.Join("; ", Enumerable.Repeat("Infrastructure.Tests: FullyQualifiedName~OnlyTests", 5));

        Assert.True(GoalAcceptanceVerifier.TryBuildFocusedEvidenceChecks(
            request, new AcceptanceGateEngineSettings(), fixture.Root, out var checks, out _, out var rejection), rejection.Detail);

        var check = Assert.Single(checks);
        Assert.Null(check.TimeoutMinutes);
        Assert.Equal(5, check.FocusedEvidenceMatchedClasses.Count);
        Assert.All(check.FocusedEvidenceMatchedClasses, selection => AssertSelection(selection, "OnlyTests", "OnlyTests"));
    }

    [Fact]
    public void ReadableProjectStillExpandsWhenAnotherProjectHasNoDeclarations()
    {
        using var fixture = new Fixture();
        fixture.Write("Family.cs", "public class FamilyTestsA { } public class FamilyTestsB { } public class FamilyTestsC { } public class FamilyTestsD { }");

        Assert.True(GoalAcceptanceVerifier.TryBuildFocusedEvidenceChecks(
            "Infrastructure.Tests: FullyQualifiedName~FamilyTests; Core.Tests: FullyQualifiedName~MissingTests",
            new AcceptanceGateEngineSettings(), fixture.Root, out var checks, out _, out var rejection), rejection.Detail);

        Assert.Equal(2, checks.Count);
        Assert.All(checks, check => Assert.Null(check.TimeoutMinutes));
        Assert.Collection(checks[0].FocusedEvidenceMatchedClasses, selection => AssertSelection(selection, "FamilyTests",
            "FamilyTestsA", "FamilyTestsB", "FamilyTestsC", "FamilyTestsD"));
        Assert.Collection(checks[1].FocusedEvidenceMatchedClasses, selection => AssertSelection(selection, "MissingTests"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("FullyQualifiedName~")]
    public void BareMethod_ClassAndNameLaunchFilter_ForGlobalNamespaceOwner(string prefix)
    {
        const string owner = "ConductorBatchLoopTestsStartupBuildLag";
        const string method = "Run_IncumbentReceivesBlockedHeadAndSchedulesOnlyAfterMainAdvances";
        using var fixture = new Fixture();
        fixture.Write(owner + ".cs", $"public class {owner} {{ [Xunit.Fact] public void {method}() {{ }} }}");

        var check = fixture.Build(prefix + method);
        var filter = $"FullyQualifiedName={owner}&Name~{method}";

        Assert.Equal(["--verbosity", "minimal", "--filter", filter], check.Arguments);
        Assert.Equal(filter, Assert.Single(check.FocusedEvidenceTokens).CanonicalToken);
    }

    [Theory]
    [InlineData("RunsOnce")]
    [InlineData("RunsWithData")]
    public void BareMethod_UniquePartialOwner_ResolvesMethodAndRunnerArguments(string method)
    {
        using var fixture = new Fixture();
        fixture.Write("AlphaA.cs", """
            namespace Fixture;
            public partial class AlphaTests { [Xunit.Fact] public void RunsOnce() { } }
            public class BetaTests { [Xunit.Fact] public void Other() { } }
            """);
        fixture.Write("AlphaB.cs", """
            namespace Fixture;
            public partial class AlphaTests
            {
                [Xunit.Theory] [Xunit.InlineData(1)] public void RunsWithData(int value) { }
            }
            """);

        var check = fixture.Build("FullyQualifiedName~" + method);

        var selection = Assert.Single(check.FocusedEvidenceTokens);
        Assert.Single(check.FocusedEvidenceSelections);
        Assert.Equal(GoalAcceptanceVerifier.FocusedEvidenceTokenKind.Method, selection.Kind);
        Assert.Equal("AlphaTests." + method, selection.Value);
        Assert.Equal("AlphaTests", selection.ContainingClass);
        Assert.Equal("FullyQualifiedName=Fixture.AlphaTests&Name~" + method, selection.CanonicalToken);
        Assert.Equal(" FullyQualifiedName~" + method, selection.OriginalToken);
        var arguments = FocusedEvidenceUnionPlanningSupport.Argv(check);
        var index = Array.IndexOf(arguments, "--filter-method");
        Assert.True(index >= 0);
        Assert.Equal("*" + method + "*", arguments[index + 1]);
        var classIndex = Array.IndexOf(arguments, "--filter-class");
        Assert.True(classIndex >= 0);
        Assert.Equal("Fixture.AlphaTests", arguments[classIndex + 1]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("&Category!=Slow")]
    public void BareMethod_DisjunctionKeepsEachOwnerPairedWithItsMethod(string exclusion)
    {
        using var fixture = new Fixture();
        fixture.Write("Fixtures.cs", """
            public class AlphaTests
            {
                [Xunit.Fact] public void RunsFirst() { }
                [Xunit.Fact] public void AlsoRunsFirstInMiddle() { }
            }
            public class BetaTests { [Xunit.Fact] public void RunsSecond() { } }
            """);
        var checks = FocusedEvidenceUnionPlanningSupport.Resolve(
            "Infrastructure.Tests: (RunsFirst|RunsSecond)" + exclusion, out _, fixture.Root);

        Assert.Collection(checks,
            check => AssertOwnerLaunch(check, "AlphaTests", "RunsFirst"),
            check => AssertOwnerLaunch(check, "BetaTests", "RunsSecond"));

        void AssertOwnerLaunch(GoalAcceptanceVerifier.AcceptanceManifestCheck check, string owner, string method)
        {
            Assert.Equal(["--verbosity", "minimal", "--filter", $"FullyQualifiedName={owner}&Name~{method}{exclusion}"],
                check.Arguments);
            var arguments = new List<string> { "--filter-class", owner, "--filter-method", $"*{method}*" };
            if (exclusion.Length > 0)
                arguments.AddRange(["--filter-not-trait", "Category=Slow"]);
            Assert.Equal(arguments, FocusedEvidenceUnionPlanningSupport.FilterArgv(check));
        }
    }

    [Theory]
    [InlineData("RunsFirstFixtures", "AlphaTests", false)]
    [InlineData(null, "RunsfirstTests", false)]
    [InlineData(null, "RunsfirstTests", true)]
    public void BareMethod_DisjunctionMatchesMethodNamesWhenTheOwnerContainsTheSelector(
        string? ownerNamespace, string owner, bool hasNamespacedTwins)
    {
        using var fixture = new Fixture();
        var namespaceDeclaration = ownerNamespace is null ? "" : $"namespace {ownerNamespace};";
        fixture.Write("Alpha.cs", $$"""
            {{namespaceDeclaration}}
            public class {{owner}}
            {
                [Xunit.Fact] public void RunsFirst() { }
                [Xunit.Fact] public void AlsoRunsFirstInMiddle() { }
                [Xunit.Fact] public void Unrelated() { }
            }
            """);
        fixture.Write("Beta.cs", "public class BetaTests { [Xunit.Fact] public void RunsSecond() { } }");
        if (hasNamespacedTwins)
        {
            fixture.Write("Twins.cs", $$"""
                namespace OtherFixtures { public class {{owner}} { [Xunit.Fact] public void AlsoRunsFirstInMiddle() { } } }
                namespace SecondFixtures { public class {{owner}} { [Xunit.Fact] public void AlsoRunsFirstInMiddle() { } } }
                """);
        }
        var checks = FocusedEvidenceUnionPlanningSupport.Resolve(
            "Infrastructure.Tests: (RunsFirst|RunsSecond)&Category!=Slow&Category!=Manual", out _, fixture.Root);

        Assert.Collection(checks, alpha =>
        {
            Assert.Contains($"FullyQualifiedName={QualifiedName(ownerNamespace)}&Name~RunsFirst&Category!=Slow&Category!=Manual",
                alpha.Arguments);
            var arguments = FocusedEvidenceUnionPlanningSupport.FilterArgv(alpha);
            Assert.Equal("--filter-query", arguments[0]);
            Assert.Equal(2, arguments.Length);
            var filter = Xunit.Runner.Common.QueryFilterParser.Parse(arguments[1]);
            Assert.True(filter.Filter("Infrastructure.Tests", TestCase("RunsFirst", ownerNamespace)));
            Assert.True(filter.Filter("Infrastructure.Tests", TestCase("AlsoRunsFirstInMiddle", ownerNamespace)));
            Assert.False(filter.Filter("Infrastructure.Tests", TestCase("Unrelated", ownerNamespace)));
            Assert.False(filter.Filter("Infrastructure.Tests", TestCase("RunsFirst", ownerNamespace, "Slow")));
            Assert.False(filter.Filter("Infrastructure.Tests", TestCase("RunsFirst", ownerNamespace, "Manual")));
            if (ownerNamespace is not null || hasNamespacedTwins)
                Assert.False(filter.Filter("Infrastructure.Tests", TestCase("AlsoRunsFirstInMiddle", "OtherFixtures")));
            if (hasNamespacedTwins)
                Assert.False(filter.Filter("Infrastructure.Tests", TestCase("AlsoRunsFirstInMiddle", "SecondFixtures")));
        }, beta =>
            Assert.Equal(["--filter-class", "BetaTests", "--filter-method", "*RunsSecond*",
                "--filter-not-trait", "Category=Slow", "--filter-not-trait", "Category=Manual"],
                FocusedEvidenceUnionPlanningSupport.FilterArgv(beta)));

        string QualifiedName(string? ns) => ns is null ? owner : $"{ns}.{owner}";

        Xunit.Runner.Common.TestCaseDiscovered TestCase(string method, string? ns, string? category = null) => new()
        {
            AssemblyUniqueID = "Infrastructure.Tests",
            Explicit = false,
            Serialization = "",
            SkipReason = null,
            SourceFilePath = null,
            SourceLineNumber = null,
            TestCaseDisplayName = method,
            TestClassMetadataToken = null,
            TestClassName = QualifiedName(ns),
            TestClassNamespace = ns,
            TestClassSimpleName = owner,
            TestMethodArity = 0,
            TestMethodMetadataToken = null,
            TestMethodName = method,
            TestMethodParameterTypesVSTest = [],
            TestMethodReturnTypeVSTest = null,
            Traits = category is null ? new Dictionary<string, IReadOnlyCollection<string>>() :
                new Dictionary<string, IReadOnlyCollection<string>> { ["Category"] = [category] },
            TestCaseUniqueID = method,
            TestMethodUniqueID = method,
            TestClassUniqueID = QualifiedName(ns),
            TestCollectionUniqueID = "Fixtures"
        };
    }

    [Theory]
    [InlineData("FullyQualifiedName~RunsFirst|(FullyQualifiedName~RunsSecond&FullyQualifiedName!~BetaTests)")]
    [InlineData("(FullyQualifiedName~RunsSecond&FullyQualifiedName!~BetaTests)|FullyQualifiedName~RunsFirst")]
    public void BareMethod_DisjunctionPrunesContradictoryStandaloneAlternative(string selector)
    {
        using var fixture = new Fixture();
        fixture.Write("Owners.cs", """
            public class AlphaTests { [Xunit.Fact] public void RunsFirst() { } }
            public class BetaTests { [Xunit.Fact] public void RunsSecond() { } }
            """);
        var check = Assert.Single(FocusedEvidenceUnionPlanningSupport.Resolve(
            "Infrastructure.Tests: " + selector, out var coverage, fixture.Root));

        Assert.Equal(check.Name, Assert.Single(Assert.Single(coverage.TargetToChecks).CheckNames));
        Assert.Contains("FullyQualifiedName=AlphaTests&Name~RunsFirst", check.Arguments);
        Assert.Equal(["--filter-class", "AlphaTests", "--filter-method", "*RunsFirst*"],
            FocusedEvidenceUnionPlanningSupport.FilterArgv(check));
    }

    [Theory]
    [InlineData("&FullyQualifiedName~AlphaTests", "AlphaTests", "RunsFirst", false)]
    [InlineData("&FullyQualifiedName!~AlphaTests", "BetaTests", "RunsSecond", false)]
    [InlineData("&FullyQualifiedName~AlphaTests&FullyQualifiedName!~AlphaTests", "AlphaTests", "RunsFirst", true)]
    public void BareMethod_DisjunctionPrunesOnlyImpossibleOwnerAlternatives(
        string constraint, string owner, string method, bool empty)
    {
        using var fixture = new Fixture();
        fixture.Write("Owners.cs", """
            public class AlphaTests { [Xunit.Fact] public void RunsFirst() { } }
            public class BetaTests { [Xunit.Fact] public void RunsSecond() { } }
            """);
        var request = "Infrastructure.Tests: (FullyQualifiedName~RunsFirst|FullyQualifiedName~RunsSecond)" + constraint;
        var check = Assert.Single(FocusedEvidenceUnionPlanningSupport.Resolve(request, out var coverage, fixture.Root));
        var target = Assert.Single(coverage.TargetToChecks);
        Assert.Equal(request, target.Target);
        Assert.Equal(check.Name, Assert.Single(target.CheckNames));
        Assert.Contains($"FullyQualifiedName={owner}&Name~{method}{constraint}", check.Arguments);
        string[] expected = empty
            ? ["--filter-class", owner, "--filter-not-class", owner, "--filter-method", $"*{method}*"]
            : ["--filter-class", owner, "--filter-method", $"*{method}*"];
        Assert.Equal(expected, FocusedEvidenceUnionPlanningSupport.FilterArgv(check));
    }

    [Theory]
    [InlineData("AlphaTests", false)]
    [InlineData("BetaTests", true)]
    public void BareMethod_ClassConjunctionIntersectsTheResolvedOwner(string classSelector, bool excludesOwner)
    {
        using var fixture = new Fixture();
        fixture.Write("Fixtures.cs", """
            public class AlphaTests { [Xunit.Fact] public void RunsFirst() { } }
            public class BetaTests { [Xunit.Fact] public void AlsoRunsFirst() { } }
            """);
        var check = fixture.Build($"RunsFirst&FullyQualifiedName~{classSelector}");

        string[] expected = excludesOwner
            ? ["--filter-class", "AlphaTests", "--filter-not-class", "AlphaTests", "--filter-method", "*RunsFirst*"]
            : ["--filter-class", "AlphaTests", "--filter-method", "*RunsFirst*"];
        Assert.Equal(expected, FocusedEvidenceUnionPlanningSupport.FilterArgv(check));
    }

    [Fact]
    public void BareMethod_NestedOwnerUsesTheManagedClassName()
    {
        using var fixture = new Fixture();
        fixture.Write("Nested.cs", """
            namespace Fixture;
            public class OuterTests
            {
                public class NestedTests { [Xunit.Fact] public void RunsNested() { } }
            }
            """);
        var check = fixture.Build("FullyQualifiedName~RunsNested");
        Assert.Contains("FullyQualifiedName=Fixture.OuterTests+NestedTests&Name~RunsNested", check.Arguments);
        var arguments = FocusedEvidenceUnionPlanningSupport.Argv(check);
        Assert.Equal("Fixture.OuterTests+NestedTests", arguments[Array.IndexOf(arguments, "--filter-class") + 1]);
    }

    [Fact]
    public void BareMethod_BaselineReplanningUsesTheSourceSelector()
    {
        using var fixture = new Fixture();
        fixture.Write("Alpha.cs", "public class AlphaTests { [Xunit.Fact] public void RunsOnce() { } }");
        var candidate = fixture.Build("FullyQualifiedName~RunsOnce");
        var baseline = AcceptanceFailureAttributionPlanner.BuildBaselineSourceSelections(
            "abc1234", [candidate], new AcceptanceGateEngineSettings(), fixture.Root);

        Assert.Empty(baseline.SourceClassificationChecks);
        Assert.Equal(candidate.Arguments, Assert.Single(baseline.ExecutableChecks).Arguments);
        Assert.Contains("FullyQualifiedName=AlphaTests&Name~RunsOnce", candidate.Arguments);
    }

    [Fact]
    public void BareName_UnknownInSource_RejectsButEmptyProjectKeepsClassFallback()
    {
        using var fixture = new Fixture();
        fixture.Write("Other.cs", "public class OtherTests { [Xunit.Fact] public void Runs() { } }");

        Assert.False(GoalAcceptanceVerifier.TryBuildFocusedEvidenceChecks(
            "Infrastructure.Tests: FullyQualifiedName~NoSuchName", new AcceptanceGateEngineSettings(), fixture.Root,
            out var checks, out _, out var rejection));

        Assert.Empty(checks);
        Assert.Equal(FocusedEvidenceRejectionCode.UnresolvableSelection, rejection.Code);
        Assert.Equal("focused evidence selection ' FullyQualifiedName~NoSuchName' does not resolve to a class or method in Infrastructure.Tests", rejection.Detail);

        using var empty = new Fixture();
        empty.Write("notes.txt", "No test sources.");
        var selection = Assert.Single(empty.Build("FullyQualifiedName~NoSuchName").FocusedEvidenceTokens);
        Assert.Equal(GoalAcceptanceVerifier.FocusedEvidenceTokenKind.Class, selection.Kind);
        Assert.Equal("NoSuchName", selection.Value);
    }

    [Fact]
    public void BareMethod_MultipleOwners_RejectsWithOrderedQualifiedCandidates()
    {
        using var fixture = new Fixture();
        fixture.Write("Shared.cs", """
            namespace Fixture;
            public class BetaTests { [Xunit.Fact] public void SharedName() { } }
            public class AlphaTests { [Xunit.Fact] public void SharedName() { } }
            """);

        Assert.False(GoalAcceptanceVerifier.TryBuildFocusedEvidenceChecks(
            "Infrastructure.Tests: FullyQualifiedName~SharedName", new AcceptanceGateEngineSettings(), fixture.Root,
            out var checks, out _, out var rejection));

        Assert.Empty(checks);
        Assert.Equal(FocusedEvidenceRejectionCode.UnresolvableSelection, rejection.Code);
        Assert.Equal("focused evidence selection ' FullyQualifiedName~SharedName' is ambiguous in Infrastructure.Tests; candidates: Fixture.AlphaTests, Fixture.BetaTests", rejection.Detail);
    }

    [Fact]
    public void BareClass_AlsoDeclaredAsMethod_KeepsClassSelectionAndArguments()
    {
        using var fixture = new Fixture();
        fixture.Write("Alpha.cs", "namespace Fixture; public class AlphaTests { [Xunit.Fact] public void Runs() { } }");

        var check = fixture.Build("FullyQualifiedName~AlphaTests");
        var selection = Assert.Single(check.FocusedEvidenceTokens);
        Assert.Equal(GoalAcceptanceVerifier.FocusedEvidenceTokenKind.Class, selection.Kind);
        Assert.Equal("AlphaTests", selection.Value);
        Assert.Equal("AlphaTests", selection.ContainingClass);
        Assert.Equal("FullyQualifiedName~AlphaTests", selection.CanonicalToken);
        Assert.Equal(["--verbosity", "minimal", "--filter", "FullyQualifiedName~AlphaTests"], check.Arguments);

        fixture.Write("Beta.cs", "namespace Fixture; public class BetaTests { [Xunit.Fact] public void AlphaTests() { } }");
        var collision = Assert.Single(fixture.Build("FullyQualifiedName~AlphaTests").FocusedEvidenceTokens);
        Assert.Equal(selection, collision);
    }

    private static void AssertSelection(FocusedEvidenceMatchedClassSelection selection, string term, params string[] names)
    {
        Assert.Equal("FullyQualifiedName~" + term, selection.CanonicalToken);
        Assert.Equal(names, selection.ClassNames);
    }

    private sealed class Fixture : IDisposable
    {
        internal string Root { get; } = InfrastructureTestSupport.CreateTempDirectory();

        internal string Write(string file, string source)
        {
            var path = Path.Combine(Root, "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests", file.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(Path.Combine(Root, "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests", "Mcg.AgentOrchestrator.Infrastructure.Tests.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            File.WriteAllText(path, source);
            return path;
        }

        internal GoalAcceptanceVerifier.AcceptanceManifestCheck Build(string filter)
        {
            Assert.True(GoalAcceptanceVerifier.TryBuildFocusedEvidenceChecks(
                "Infrastructure.Tests: " + filter, new AcceptanceGateEngineSettings(), Root,
                out var checks, out _, out var rejection), rejection.Detail);
            return Assert.Single(checks);
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
