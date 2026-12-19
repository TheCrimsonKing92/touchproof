using System.Text.Json;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier;

// Parallel safe: each case owns its source/TRX tree and stubs command execution.
public sealed class FocusedEvidenceTestlessClassSelectionTests : RemoteFirstFocusedEvidenceFixture
{
    private const string Reason = "declares-no-tests";
    private const string TestedSource = "public class AlphaTests { [Xunit.Fact] public void Runs() {} }";
    private const string SupportSource = "public static class SupportHelper { private struct Attributes { internal int Size; } }";
    private const string DerivedSource = "public class HelperBase { public void Help() {} } public class DerivedHelper : HelperBase {}";

    [Theory]
    [InlineData("SupportHelper")]
    [InlineData(@"Support\u0048elper")]
    public void HelperCaller_ReceivesTheLaunchSelection(string identifier)
    {
        using var fixture = new Fixture();
        fixture.Write("""
            public static class SupportHelper { public static int Value() => 1; }
            public partial class CallerTests { [Xunit.Fact] public void Uses() => Read(); }
            public class TextOnlyTests
            {
                // SupportHelper
                [Xunit.Fact] public void Runs() => _ = "SupportHelper";
                private int SupportHelperSuffix;
            }
            """);
        fixture.Write($$"""
            public partial class CallerTests { private static int Read() => {{identifier}}.Value(); }
            """, "Caller.cs");

        var check = Assert.Single(fixture.Plan("SupportHelper", out var coverage));

        AssertDrop(coverage);
        Assert.Equal(["CallerTests"], Assert.Single(coverage.DroppedSelections!).OwningClasses);
        Assert.Equal("CallerTests", Assert.Single(check.FocusedEvidenceTokens).Value);
        Assert.Contains("FullyQualifiedName~CallerTests", check.Arguments);
        Assert.DoesNotContain(check.Arguments, argument => argument.Contains("SupportHelper", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NestedProjectDeclarations_DoNotContributeOwners(bool includeLocalCaller)
    {
        using var fixture = new Fixture();
        fixture.Write("""
            public abstract class SupportHelper { public static int Value() => 1; }
            public partial class ParentTests { [Xunit.Fact] public void Runs() {} }
            public partial class NestedTests { private int Read() => SupportHelper.Value(); }
            public partial class Bridge {}
            public class IndirectTests : Bridge { [Xunit.Fact] public void Runs() {} }
            """);
        var nestedDirectory = Path.Combine(fixture.Root, Path.GetDirectoryName(Project)!, "Fixtures", "NestedProject");
        Directory.CreateDirectory(Path.Combine(nestedDirectory, "Sources"));
        File.WriteAllText(Path.Combine(nestedDirectory, "NestedProject.csproj"), "<Project />");
        fixture.Write("""
            public class NestedCallerTests : SupportHelper { [Xunit.Fact] public void Uses() => SupportHelper.Value(); }
            public partial class ParentTests { private int Read() => SupportHelper.Value(); }
            public partial class NestedTests { [Xunit.Fact] public void Runs() {} }
            public partial class Bridge : SupportHelper {}
            """, "Fixtures/NestedProject/Sources/Nested.cs");
        if (includeLocalCaller)
            fixture.Write("""
                public class LocalTests { [Xunit.Fact] public void Uses() => SupportHelper.Value(); }
                """, "Fixtures/Local.cs");

        var checks = fixture.Plan("SupportHelper", out var coverage);

        var helperDrop = Assert.Single(coverage.DroppedSelections!, drop => drop.Selection == "SupportHelper");
        string[] expectedOwners = includeLocalCaller ? ["LocalTests"] : [];
        Assert.Equal(expectedOwners, helperDrop.OwningClasses ?? []);
        AssertDrop(coverage);
        Assert.Equal(expectedOwners, checks.SelectMany(check => check.FocusedEvidenceTokens).Select(token => token.Value));
    }

    [Theory]
    [InlineData("HelperBase")]
    [InlineData("HelperBase|FirstTests")]
    public void AbstractBase_MapsToBothSubclassesOnce(string request)
    {
        using var fixture = new Fixture();
        fixture.Write("""
            public abstract class HelperBase {}
            public abstract class Intermediate : HelperBase {}
            public class SecondTests : Intermediate { [Xunit.Fact] public void Runs() {} }
            public class FirstTests : HelperBase { [Xunit.Fact] public void Runs() {} }
            """);

        var check = Assert.Single(fixture.Plan(request, out var coverage));

        AssertDrop(coverage, "HelperBase");
        Assert.Equal(["FirstTests", "SecondTests"], Assert.Single(coverage.DroppedSelections!).OwningClasses);
        Assert.Equal(["FirstTests", "SecondTests"], check.FocusedEvidenceTokens.Select(token => token.Value));
    }

    [Fact]
    public void OwnerlessTestedAndMisspelledSelectors_KeepTheirExistingOutcomes()
    {
        using var fixture = new Fixture();
        fixture.Write(SupportSource);

        Assert.Empty(fixture.Plan("SupportHelper", out var ownerlessCoverage));
        AssertDrop(ownerlessCoverage);
        Assert.Empty(Assert.Single(ownerlessCoverage.DroppedSelections!).OwningClasses ?? []);

        var mixed = Assert.Single(fixture.Plan("AlphaTests|SupportHelper", out var mixedCoverage));
        Assert.Equal("AlphaTests", Assert.Single(mixed.FocusedEvidenceTokens).Value);
        AssertDrop(mixedCoverage);
        AssertRetained(fixture, "AlphaTests");

        Assert.False(TryBuildFocusedEvidenceChecks("Infrastructure.Tests: SupportHelpr",
            new AcceptanceGateEngineSettings(), fixture.Root, out _, out var rejectedCoverage, out var rejection));
        Assert.Equal(FocusedEvidenceRejectionCode.UnresolvableSelection, rejection.Code);
        Assert.Null(rejectedCoverage.DroppedSelections);
    }

    [Fact]
    public void Receipt_OnlyIncludesOwnersWhenAMappingExists()
    {
        using var fixture = new Fixture();
        fixture.Write("public static class SupportHelper { public static int Value() => 1; }");
        fixture.Plan("SupportHelper", out var unmapped);
        fixture.Write("""
            public class ZebraTests { [Xunit.Fact] public void Uses() => SupportHelper.Value(); }
            public class CallerTests { [Xunit.Fact] public void Uses() => SupportHelper.Value(); }
            """, "Callers.cs");
        fixture.Plan("SupportHelper", out var mapped);

        var originalText = $"; dropped: {Project}:SupportHelper (declares-no-tests)";
        Assert.Equal(originalText, FocusedEvidenceTraitExcludedSelection.FormatDropped(unmapped));
        Assert.Equal(originalText + " mapped to: CallerTests, ZebraTests",
            FocusedEvidenceTraitExcludedSelection.FormatDropped(mapped));

        var unmappedDrop = Assert.Single(unmapped.DroppedSelections!);
        var legacyJson = JsonSerializer.SerializeToElement(unmappedDrop);
        Assert.False(legacyJson.TryGetProperty("OwningClasses", out _));
        Assert.Empty(legacyJson.Deserialize<FocusedEvidenceDroppedSelection>()!.OwningClasses ?? []);
        Assert.False(JsonSerializer.SerializeToElement(unmappedDrop with { OwningClasses = [] })
            .TryGetProperty("OwningClasses", out _));

        var mappedJson = JsonSerializer.SerializeToElement(Assert.Single(mapped.DroppedSelections!));
        Assert.Equal(["CallerTests", "ZebraTests"],
            mappedJson.GetProperty("OwningClasses").EnumerateArray().Select(owner => owner.GetString()));
    }

    [Fact]
    public void MixedPlan_SelectsOnlyTestedClassAndRecordsDrop()
    {
        using var fixture = new Fixture();
        fixture.Write(SupportSource);

        var checks = fixture.Plan("AlphaTests|SupportHelper", out var coverage);

        Assert.Equal("AlphaTests", Assert.Single(Assert.Single(checks).FocusedEvidenceTokens).Value);
        Assert.Single(coverage.TargetToChecks);
        AssertDrop(coverage);
        Assert.Contains("SupportHelper (declares-no-tests)", FocusedEvidenceTraitExcludedSelection.FormatDropped(coverage));
    }

    [Fact]
    public async Task MixedRun_SummaryCarriesTestlessDrop()
    {
        using var fixture = new Fixture();
        fixture.Write(SupportSource);

        var result = await fixture.Run("AlphaTests;SupportHelper");

        Assert.True(result.Passed, result.Summary);
        Assert.True(result.IsValidEvidence);
        AssertDrop(result.Coverage!);
        Assert.Contains("SupportHelper (declares-no-tests)", result.Summary);
        var call = Assert.Single(fixture.Calls.Where(args => args.Contains("--filter-class")));
        Assert.Equal("*AlphaTests*", call[Array.IndexOf(call, "--filter-class") + 1]);
        Assert.DoesNotContain(call, argument => argument.Contains("SupportHelper", StringComparison.Ordinal));
    }

    [Fact]
    public void BaseListedHelpers_DropWithRealSelectorRetainedAndMisspellingRejected()
    {
        using var fixture = new Fixture();
        fixture.Write("""
            global using System;
            namespace Sample
            {
                public class RootHelper {}
                public partial class HelperBase : RootHelper {}
                public class PlainHelper {}
                public class DerivedHelper : HelperBase {}
                public class QualifiedHelper : Sample.QualifiedBase {}
                public class QualifiedBase {}
            }
            namespace Other
            {
                public class QualifiedBase { [Xunit.Fact] public void Runs() {} }
            }
            """);
        fixture.Write("namespace Sample { public partial class HelperBase : RootHelper { public void Help() {} } }", "Other.cs");
        fixture.Write("using System; using HelperBase = System.Exception;", "Unrelated.cs");

        var checks = fixture.Plan("AlphaTests|PlainHelper|DerivedHelper|QualifiedHelper", out var coverage);

        Assert.Equal("AlphaTests", Assert.Single(Assert.Single(checks).FocusedEvidenceTokens).Value);
        var drops = coverage.DroppedSelections;
        Assert.NotNull(drops);
        Assert.Equal(new[] { "DerivedHelper", "PlainHelper", "QualifiedHelper" },
            drops.Select(drop => drop.Selection).Order(StringComparer.Ordinal));
        Assert.All(drops, drop => Assert.Equal(Reason, Assert.Single(drop.Reasons)));

        Assert.False(TryBuildFocusedEvidenceChecks("Infrastructure.Tests: DerivedHelpr",
            new AcceptanceGateEngineSettings(), fixture.Root, out _, out _, out var rejection));
        Assert.Equal(FocusedEvidenceRejectionCode.UnresolvableSelection, rejection.Code);
    }

    [Theory]
    [InlineData("public class HelperBase { [Xunit.Fact] public void Runs() {} } public class DerivedHelper : HelperBase {}", "")]
    [InlineData("public class DerivedHelper : System.Exception {}", "")]
    [InlineData("""
        using System;
        namespace Unrelated { public class Exception {} }
        public class DerivedHelper : Exception {}
        """, "")]
    [InlineData("""
        namespace Unrelated { public class Exception {} }
        public class DerivedHelper : Exception {}
        """, "global using System;")]
    [InlineData("public class HelperBase { [CustomFact] public void Runs() {} } public class DerivedHelper : HelperBase {}", "")]
    [InlineData("public class DerivedHelper : HelperBase {} public class HelperBase : DerivedHelper {}", "")]
    [InlineData("public class RootHelper { [Xunit.Fact] public void Runs() {} } public class HelperBase : RootHelper {} public class DerivedHelper : HelperBase {}", "")]
    [InlineData("namespace A { public class HelperBase {} } namespace B { public class HelperBase {} } public class DerivedHelper : HelperBase {}", "")]
    [InlineData("namespace Outer.Other { public class HelperBase {} } public class DerivedHelper : Other.HelperBase {}", "")]
    [InlineData("public interface IHelper {} public class DerivedHelper : IHelper {}", "")]
    [InlineData("public partial class HelperBase {} public class DerivedHelper : HelperBase {}",
        "public partial class HelperBase { [CustomTheory] public void Runs() {} }")]
    [InlineData("public partial class HelperBase {} public class DerivedHelper : HelperBase {}",
        "public partial class HelperBase : System.Exception {}")]
    [InlineData("public partial class HelperBase {} public class DerivedHelper : HelperBase {}",
        "#if HIDDEN\npublic partial class HelperBase { [Xunit.Fact] public void Runs() {} }\n#endif")]
    [InlineData("""
        using HelperBase = TestedParent;
        public class TestedParent { [Xunit.Fact] public void Runs() {} }
        namespace Other { public class HelperBase {} }
        public class DerivedHelper : HelperBase {}
        """, "")]
    [InlineData("""
        public class TestedParent { [Xunit.Fact] public void Runs() {} }
        namespace Other { public class HelperBase {} }
        public class DerivedHelper : HelperBase {}
        """, "global using HelperBase = TestedParent;")]
    [InlineData("""
        public class DerivedHelper : Client.IntermediateHelper {}
        namespace Bases { public class HelperBase {} }
        namespace Tested { public class HelperBase { [Xunit.Fact] public void Runs() {} } }
        """, "namespace Client { using Bases = Tested; public class IntermediateHelper : Bases.HelperBase {} }")]
    [InlineData("public class DerivedHelper : HelperBase {}", """
        using Check = Xunit.FactAttribute;
        public class HelperBase { [Check] public void Runs() {} }
        """)]
    [InlineData("""
        namespace Bases { public class HelperBase {} }
        namespace Outer
        {
            public class DerivedHelper : Bases.HelperBase {}
            namespace Bases { public class HelperBase { [Xunit.Fact] public void Runs() {} } }
        }
        """, "")]
    [InlineData("""
        public class DerivedHelper : Outer.Inner.IntermediateHelper {}
        namespace Bases { public class HelperBase {} }
        namespace Outer
        {
            namespace Inner { public class IntermediateHelper : Bases.HelperBase {} }
            namespace Bases { public class HelperBase { [Xunit.Fact] public void Runs() {} } }
        }
        """, "")]
    [InlineData("""
        namespace Parents { public class HelperBase {} }
        namespace Client
        {
            public class ParentRoot { public class HelperBase { [Xunit.Fact] public void Runs() {} } }
            public class Parents : ParentRoot {}
            public class DerivedHelper : Parents.HelperBase {}
        }
        """, "")]
    [InlineData("""
        namespace Shared.Parents { public class HelperBase {} }
        namespace Client.Shared
        {
            public class ParentRoot { public class HelperBase { [Xunit.Fact] public void Runs() {} } }
            public class Parents : ParentRoot {}
        }
        namespace Client { public class DerivedHelper : Shared.Parents.HelperBase {} }
        """, "")]
    [InlineData("""
        namespace Parents { public class HelperBase {} }
        public class ParentRoot
        {
            public class Parents { public class HelperBase { [Xunit.Fact] public void Runs() {} } }
        }
        public class Container : ParentRoot
        {
            public class DerivedHelper : Parents.HelperBase {}
        }
        """, "")]
    [InlineData("""
        namespace Bases { public class HelperBase {} }
        namespace Tested { public class Bases { public class HelperBase { [Xunit.Fact] public void Runs() {} } } }
        namespace Client
        {
            using Tested;
            public class DerivedHelper : Bases.HelperBase {}
        }
        """, "")]
    [InlineData("""
        namespace Bases { public class HelperBase {} }
        public static class Tested { public class Bases { public class HelperBase { [Xunit.Fact] public void Runs() {} } } }
        namespace Client
        {
            using static Tested;
            public class DerivedHelper : Bases.HelperBase {}
        }
        """, "")]
    [InlineData("""
        namespace Bases { public class HelperBase {} }
        namespace Tested { public class Bases { public class HelperBase { [Xunit.Fact] public void Runs() {} } } }
        namespace Client
        {
            using Tested;
            namespace Nested { public class DerivedHelper : Bases.HelperBase {} }
        }
        """, "")]
    [InlineData("""
        namespace Client;
        using Tested;
        public class DerivedHelper : Bases.HelperBase {}
        """, """
        namespace Bases { public class HelperBase {} }
        namespace Tested { public class Bases { public class HelperBase { [Xunit.Fact] public void Runs() {} } } }
        """)]
    [InlineData("""
        namespace Bases { public class HelperBase {} }
        namespace Client
        {
            using SomeLib;
            public class DerivedHelper : Bases.HelperBase {}
        }
        """, "")]
    public void UnprovenBaseChain_RemainsSelected(string source, string otherPart)
    {
        using var fixture = new Fixture();
        fixture.Write(DerivedSource);
        Assert.Empty(fixture.Plan("DerivedHelper", out var coverage));
        AssertDrop(coverage, "DerivedHelper");

        fixture.Write(source);
        if (otherPart.Length > 0) fixture.Write(otherPart, "Other.cs");

        AssertRetained(fixture, "DerivedHelper");
    }

    [Fact]
    public async Task MixedRun_BaseListedHelperDropKeepsRealSelectorVerdict()
    {
        using var fixture = new Fixture();
        fixture.Write(DerivedSource);

        var checks = fixture.Plan("AlphaTests|DerivedHelper", out var coverage);

        Assert.Equal("AlphaTests", Assert.Single(Assert.Single(checks).FocusedEvidenceTokens).Value);
        Assert.Single(coverage.TargetToChecks);
        AssertDrop(coverage, "DerivedHelper");

        var result = await fixture.Run("AlphaTests;DerivedHelper");

        Assert.True(result.Passed, result.Summary);
        Assert.True(result.IsValidEvidence);
        AssertDrop(result.Coverage!, "DerivedHelper");
        Assert.Contains("DerivedHelper (declares-no-tests)", result.Summary);
        var call = Assert.Single(fixture.Calls.Where(args => args.Contains("--filter-class")));
        Assert.Equal("*AlphaTests*", call[Array.IndexOf(call, "--filter-class") + 1]);
    }

    [Fact]
    public async Task BaseListedHelperOnly_PlansAndLaunchesNoCheck()
    {
        using var fixture = new Fixture();
        fixture.Write(DerivedSource);

        var checks = fixture.Plan("AlphaTests|DerivedHelper", out var mixedCoverage);
        Assert.NotEmpty(checks);
        Assert.DoesNotContain(checks.SelectMany(check => check.Arguments),
            argument => argument.Contains("DerivedHelper", StringComparison.Ordinal));
        AssertDrop(mixedCoverage, "DerivedHelper");
        Assert.Empty(fixture.Plan("DerivedHelper", out var coverage));
        AssertDrop(coverage, "DerivedHelper");

        var result = await fixture.Run("DerivedHelper");

        Assert.True(result.Accepted, result.Summary);
        Assert.Empty(result.Checks);
        Assert.Empty(fixture.Calls);
        Assert.Equal("no-runnable-selection", result.Coverage!.ExecutionMode);
    }

    [Fact]
    public void StaticSupportWithNestedStruct_DropsSelection()
    {
        using var fixture = new Fixture();
        fixture.Write(SupportSource);

        Assert.Empty(fixture.Plan("SupportHelper", out var coverage));
        AssertDrop(coverage);
    }

    [Theory]
    [InlineData("public class SupportHelper { [Xunit.Fact] public void A() {} }", "")]
    [InlineData("public class SupportHelper { [Xunit.Theory] public void A(int x) {} }", "")]
    [InlineData("public class SupportHelper : BaseTests { }", "")]
    [InlineData("public class SupportHelper : IDisposable { }", "")]
    [InlineData("public static class SupportHelper { public class Nested { [Xunit.Fact] public void A() {} } }", "")]
    [InlineData("public static class SupportHelper { public class Nested : BaseTests {} }", "")]
    [InlineData("public partial class SupportHelper { }", "public partial class SupportHelper { [Xunit.Fact] public void A() {} }")]
    [InlineData("public partial class SupportHelper { }", "public partial class SupportHelper : BaseTests { }")]
    [InlineData("class CustomFactAttribute : Xunit.FactAttribute {} public class SupportHelper { [CustomFact] public void A() {} }", "")]
    [InlineData("public partial class SupportHelper { }", "#if HIDDEN\npublic partial class SupportHelper { [Xunit.Fact] public void A() {} }\n#endif")]
    [InlineData("public class SupportHelper { }", "public class Broken {")]
    public void UnprovenOrTestedClass_RemainsSelected(string source, string otherPart)
    {
        using var fixture = new Fixture();
        fixture.Write("public class PlainHelper {}", "Plain.cs");
        Assert.Empty(fixture.Plan("PlainHelper", out var coverage));
        Assert.Equal(Reason, Assert.Single(Assert.Single(coverage.DroppedSelections!).Reasons));
        fixture.Write(source);
        if (otherPart.Length > 0) fixture.Write(otherPart, "Other.cs");

        AssertRetained(fixture, "SupportHelper");
    }

    [Fact]
    public void ProjectWithoutRecognisedTests_RemainsSelected()
    {
        using var fixture = new Fixture();
        fixture.Write("", "Known.cs");
        fixture.Write(SupportSource);
        AssertRetained(fixture, "SupportHelper");
    }

    [Theory]
    [InlineData("Alpha", "public class Alpha {}")]
    [InlineData("Runs", "public class Runs {}")]
    [InlineData("SupportHelper", "public class SupportHelper {} public class SupportHelperTests { [Xunit.Fact] public void A() {} }")]
    [InlineData("SupportHelper", "public class SupportHelper {} public class SupportHelperDerived : BaseTests {}")]
    public void SubstringCollision_RetainsSelector(string selector, string source)
    {
        using var fixture = new Fixture();
        fixture.Write(source);
        AssertRetained(fixture, selector);
    }

    [Fact]
    public void SubstringOnlyTestlessDeclaration_RetainsOriginalSelector()
    {
        using var fixture = new Fixture();
        fixture.Write("public static class SupportHelperHarness {}");

        AssertRetained(fixture, "SupportHelper");
    }

    [Fact]
    public void QualifiedPartialClass_DropsOnlyWhenEveryPartIsTestless()
    {
        using var fixture = new Fixture();
        fixture.Write("namespace Sample { public partial class SupportHelper {} }");
        fixture.Write("namespace Sample { public partial class SupportHelper { public void Help() {} } }", "Other.cs");
        Assert.Empty(fixture.Plan("Sample.SupportHelper", out var coverage));
        Assert.Equal("Sample.SupportHelper", Assert.Single(coverage.DroppedSelections!).Selection);

        fixture.Write("namespace Sample { public partial class SupportHelper { [Xunit.Fact] public void A() {} } }", "Other.cs");
        AssertRetained(fixture, "Sample.SupportHelper");
    }

    [Fact]
    public async Task OnlyTestlessClass_ReturnsNoRunnableSelectionWithoutLaunch()
    {
        using var fixture = new Fixture();
        fixture.Write(SupportSource);

        var result = await fixture.Run("SupportHelper");

        Assert.True(result.Accepted);
        Assert.False(result.Passed);
        Assert.False(result.IsValidEvidence);
        Assert.Empty(result.Checks);
        Assert.Empty(fixture.Calls);
        Assert.Equal(FindingEvidenceOutcomeReason.CandidateInconclusive, result.OutcomeReason);
        Assert.Equal("no-runnable-selection", result.Coverage!.ExecutionMode);
        AssertDrop(result.Coverage);
        Assert.Contains("no runnable selection", result.Summary);
        Assert.Contains("SupportHelper (declares-no-tests)", result.Summary);
    }

    [Fact]
    public async Task TestedClassMatchingZeroTests_RemainsApparatusFailure()
    {
        using var fixture = new Fixture();
        var result = await fixture.Run("AlphaTests", executed: false);

        Assert.True(result.Accepted);
        Assert.False(result.Passed);
        Assert.Equal(FindingEvidenceOutcomeReason.ApparatusFailure, result.OutcomeReason);
        Assert.Null(result.Coverage!.DroppedSelections);
        var failure = Assert.Single(result.Checks.Where(check =>
            check.FailureClassification == AcceptanceFailureClassifications.FocusedSelectionApparatusFailure));
        Assert.Contains("executed 0 tests", failure.OutputTail);
        Assert.Single(fixture.Calls.Where(args => args.Contains("--filter-class")));
    }

    [Theory]
    [InlineData("NotExecuted")]
    [InlineData("Skipped")]
    public void MixedReceipt_SkippedFactCannotSupplyExecutionCoverage(string skippedOutcome)
    {
        using var fixture = new Fixture();
        fixture.Write("""
            public class SkippedTests { [Xunit.Fact(Skip = "deliberate zero execution")] public void DoesNotRun() {} }
            public class FailedTests { [Xunit.Fact] public void Fails() {} }
            """);
        var check = Assert.Single(fixture.Plan("AlphaTests;SkippedTests;FailedTests", out var planCoverage));
        Assert.Null(planCoverage.DroppedSelections);
        Assert.Equal(3, check.FocusedEvidenceTokens.Count);
        var receipt = Path.Combine(fixture.Root, "mixed.trx");
        File.WriteAllText(receipt, $$"""
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>
                <UnitTestResult testId="passed" testName="AlphaTests.Runs" outcome="Passed" />
                <UnitTestResult testId="failed" testName="FailedTests.Fails" outcome="Failed" />
                <UnitTestResult testId="skipped" testName="SkippedTests.DoesNotRun" outcome="{{skippedOutcome}}" />
              </Results>
              <ResultSummary outcome="Failed">
                <Counters total="3" executed="2" passed="1" failed="1" notExecuted="1" />
              </ResultSummary>
            </TestRun>
            """);

        var execution = GoalAcceptanceVerifierTestTelemetry.ExtractTrxExecutedTestIdentities([receipt]);
        Assert.Empty(execution.UnreadableReceiptPaths);
        Assert.Equal(new[] { "AlphaTests.Runs", "FailedTests.Fails" }, execution.Identities);
        var coverage = GoalAcceptanceVerifierTestTelemetry.InspectFocusedEvidenceSelectionCoverage(
            check.FocusedEvidenceSelections, [receipt]);
        Assert.Empty(coverage.UnreadableReceiptPaths);
        Assert.Equal("FullyQualifiedName~SkippedTests", Assert.Single(coverage.UncoveredSelections));
    }

    [Fact]
    public void TraitAndTestlessDrops_PreserveBothReasonsInOrder()
    {
        using var fixture = new Fixture();
        fixture.Write(SupportSource + " public class HostTests { [Xunit.Fact, Xunit.Trait(\"Category\",\"HostIntegration\")] public void A() {} }");
        var checks = fixture.Plan("HostTests;SupportHelper;AlphaTests", out var coverage);
        Assert.Single(checks);
        Assert.Equal(new[] { "HostTests", "SupportHelper" }, coverage.DroppedSelections!.Select(drop => drop.Selection));
        Assert.Equal(new[] { "excluded-by-trait:Category=HostIntegration", Reason },
            coverage.DroppedSelections.Select(drop => Assert.Single(drop.Reasons)));
    }

    [Theory]
    [InlineData("HostIntegration", "")]
    [InlineData("Local", "&Category!=Local")]
    public void MappedOwners_HonorTheSameTraitExclusionsAsDirectSelectors(string category, string constraint)
    {
        using var fixture = new Fixture();
        fixture.Write($$"""
            public static class SupportHelper { public static int Value() => 1; }
            public class HostTests
            {
                [Xunit.Fact, Xunit.Trait("Category", "{{category}}")]
                public void Uses() => SupportHelper.Value();
            }
            """);

        Assert.Empty(fixture.Plan("HostTests" + constraint, out var direct));
        var traitReason = $"excluded-by-trait:Category={category}";
        Assert.Equal(traitReason, Assert.Single(Assert.Single(direct.DroppedSelections!).Reasons));

        Assert.Empty(fixture.Plan("SupportHelper" + constraint, out var allExcluded));
        var helperDrop = Assert.Single(allExcluded.DroppedSelections!, drop => drop.Selection == "SupportHelper");
        Assert.Equal(Reason, Assert.Single(helperDrop.Reasons));
        Assert.Equal(["HostTests"], helperDrop.OwningClasses);
        var ownerDrop = Assert.Single(allExcluded.DroppedSelections!, drop => drop.Selection == "HostTests");
        Assert.Equal(traitReason, Assert.Single(ownerDrop.Reasons));

        Assert.Empty(fixture.Plan("(SupportHelper|HostTests)" + constraint, out var alsoDirect));
        Assert.Equal(["HostTests", "SupportHelper"], alsoDirect.DroppedSelections!.Select(drop => drop.Selection));

        fixture.Write("""
            public class CallerTests { [Xunit.Fact] public void Uses() => SupportHelper.Value(); }
            """, "Caller.cs");
        var check = Assert.Single(fixture.Plan("SupportHelper" + constraint, out var mixed));
        Assert.Equal("CallerTests", Assert.Single(check.FocusedEvidenceTokens,
            token => token.Kind == FocusedEvidenceTokenKind.Class).Value);
        Assert.Equal(["CallerTests", "HostTests"],
            Assert.Single(mixed.DroppedSelections!, drop => drop.Selection == "SupportHelper").OwningClasses);
    }

    [Fact]
    public void MixedMethodArmAndNegativeTokens_RemainUnchanged()
    {
        using var fixture = new Fixture();
        fixture.Write(SupportSource);
        FocusedEvidenceFilterToken[] tokens =
        [
            new("SupportHelper", "SupportHelper", FocusedEvidenceTokenKind.Class, "SupportHelper", "SupportHelper"),
            new("Runs", "Runs", FocusedEvidenceTokenKind.Method, "Runs", "AlphaTests"),
            new("Alpha", "Alpha", FocusedEvidenceTokenKind.ExcludedClass, "Alpha", "Alpha"),
            new("Local", "Local", FocusedEvidenceTokenKind.ExcludedTrait, "Local", "")
        ];
        var filter = new FocusedEvidenceFilter("request", "request", tokens);
        var result = FocusedEvidenceTestlessClassSelection.Apply(fixture.Root,
            [("target", Project, filter)], [], out var dropped);
        Assert.Same(filter, Assert.Single(result).Filter);
        Assert.Empty(dropped);

        filter = filter with { Tokens = tokens.Skip(2).ToArray() };
        result = FocusedEvidenceTestlessClassSelection.Apply(fixture.Root,
            [("target", Project, filter)], [], out dropped);
        Assert.Same(filter, Assert.Single(result).Filter);
        Assert.Empty(dropped);
    }

    [Fact]
    public void TraitExcludedCollision_StillPreventsTestlessProof()
    {
        using var fixture = new Fixture();
        fixture.Write(SupportSource + " public class SupportHelperHost { [Xunit.Fact, Xunit.Trait(\"Category\",\"HostIntegration\")] public void A() {} }");
        var token = new FocusedEvidenceFilterToken("SupportHelper", "SupportHelper",
            FocusedEvidenceTokenKind.Class, "SupportHelper", "SupportHelper");
        var filter = new FocusedEvidenceFilter("SupportHelper", "SupportHelper", [token]);
        var result = FocusedEvidenceTestlessClassSelection.Apply(fixture.Root,
            [("target", Project, filter)], [], out var dropped);
        Assert.Same(filter, Assert.Single(result).Filter);
        Assert.Empty(dropped);
    }

    [Fact]
    public void MissingSource_CannotAuthorizeDrop()
    {
        using var fixture = new Fixture();
        File.Delete(Path.Combine(fixture.Root, Path.GetDirectoryName(Project)!, "Known.cs"));
        AssertRetained(fixture, "SupportHelper");
    }

    [Fact]
    public void PersistedFacts_SecondApplyMatchesFirstWithoutParsing()
    {
        using var fixture = new Fixture();
        Directory.CreateDirectory(Path.Combine(fixture.Root, ".orchestrator"));
        fixture.Write(SupportSource);
        var filter = ClassFilter("AlphaTests", "SupportHelper");
        using var parses = FocusedEvidenceParsedRootCache.Observe(fixture.Root);

        var first = Assert.Single(ApplyWithColdStores(out var firstDrops));
        Assert.Equal("AlphaTests", Assert.Single(first.Filter!.Tokens).Value);
        Assert.Equal("SupportHelper", Assert.Single(firstDrops).Selection);
        Assert.Equal(Reason, Assert.Single(firstDrops[0].Reasons));
        var sources = AssertPersistedSources(fixture);
        Assert.Equal(2, sources.Length);
        foreach (var source in sources)
            Assert.Equal(1, parses.CountFor(source));

        // RecordParse also increments ParseCount. Scoping the observation excludes other tests' parses.
        var beforeSecondApply = parses.Total;
        var second = Assert.Single(ApplyWithColdStores(out var secondDrops));
        Assert.Equal(beforeSecondApply, parses.Total);
        Assert.Equal((first.Target, first.Project), (second.Target, second.Project));
        Assert.NotNull(second.Filter);
        Assert.Equal((first.Filter.OriginalToken, first.Filter.CanonicalText),
            (second.Filter.OriginalToken, second.Filter.CanonicalText));
        Assert.Equal(first.Filter.Tokens.ToArray(), second.Filter.Tokens.ToArray());
        var firstDrop = Assert.Single(firstDrops);
        var secondDrop = Assert.Single(secondDrops);
        Assert.Equal((firstDrop.Target, firstDrop.Project, firstDrop.Selection),
            (secondDrop.Target, secondDrop.Project, secondDrop.Selection));
        Assert.Equal(firstDrop.Reasons.ToArray(), secondDrop.Reasons.ToArray());

        List<(string Target, string Project, FocusedEvidenceFilter? Filter)> ApplyWithColdStores(
            out IReadOnlyList<FocusedEvidenceDroppedSelection> dropped)
        {
            using var store = UseColdStores();
            return FocusedEvidenceTestlessClassSelection.Apply(fixture.Root, [("target", Project, filter)], [], out dropped);
        }
    }

    [Theory]
    [InlineData(TestedSource, SupportSource, "class Broken {", true)]
    [InlineData("", SupportSource, "", true)]
    [InlineData(TestedSource, "class SupportHelperHarness {}", "", true)]
    [InlineData(TestedSource, SupportSource, "class SupportHelperTests { [Fact] void Runs() {} }", true)]
    [InlineData(TestedSource, SupportSource, "#if HIDDEN\nclass SupportHelper {}\n#endif", true)]
    [InlineData(TestedSource, "#if HIDDEN\n#endif\nclass SupportH\\u0065lper {}", "", true)]
    [InlineData(TestedSource, "class SupportHelper : Base {}", "", true)]
    [InlineData(TestedSource, "class SupportHelper { [CustomFact] void Help() {} }", "", true)]
    [InlineData(TestedSource, "class SupportHelper { [Other.CustomTheoryAttribute] void Help() {} }", "", true)]
    [InlineData(TestedSource, SupportSource, "#if HIDDEN\nclass Unrelated {}\n#endif", false)]
    public void DecisionRule_PreservesPreChangeOutcome(string known, string selected, string other, bool retained)
    {
        using var fixture = new Fixture();
        Directory.CreateDirectory(Path.Combine(fixture.Root, ".orchestrator"));
        fixture.Write(SupportSource);
        AssertSelection(retained: false);

        fixture.Write(known, "Known.cs");
        fixture.Write(selected);
        fixture.Write(other, "Other.cs");
        AssertSelection(retained);
        Assert.Equal(3, AssertPersistedSources(fixture).Length);
        using var parses = FocusedEvidenceParsedRootCache.Observe(fixture.Root);
        AssertSelection(retained);
        Assert.Equal(0, parses.Total);

        void AssertSelection(bool retained)
        {
            using var store = UseColdStores();
            var filter = ClassFilter("SupportHelper");
            var result = FocusedEvidenceTestlessClassSelection.Apply(fixture.Root,
                [("target", Project, filter)], [], out var dropped);
            if (retained)
            {
                Assert.Same(filter, Assert.Single(result).Filter);
                Assert.Empty(dropped);
            }
            else
            {
                Assert.Empty(result);
                var drop = Assert.Single(dropped);
                Assert.Equal(("target", Project, "SupportHelper"), (drop.Target, drop.Project, drop.Selection));
                Assert.Equal(Reason, Assert.Single(drop.Reasons));
            }
        }
    }

    private static string[] AssertPersistedSources(Fixture fixture)
    {
        var directory = Path.Combine(fixture.Root, ".orchestrator", FocusedEvidenceDeclarationFactStore.DirectoryName);
        var sources = FocusedEvidenceRequestResolver.EnumerateFocusedEvidenceSourceFiles(fixture.Root, Project).ToArray();
        foreach (var source in sources)
        {
            var hash = AcceptanceTestClassSourceExtractStore.HashText(File.ReadAllText(source));
            Assert.True(File.Exists(FocusedEvidenceDeclarationFactStore.EntryPath(directory, hash)), source);
        }
        return sources;
    }

    private static FocusedEvidenceFilter ClassFilter(params string[] selectors)
    {
        var request = string.Join('|', selectors);
        return new(request, request, selectors.Select(selector =>
            new FocusedEvidenceFilterToken(selector, selector, FocusedEvidenceTokenKind.Class, selector, selector)).ToArray());
    }

    private static IDisposable UseColdStores() => FocusedEvidenceDeclarationFactStore.Use(
        new FocusedEvidenceDeclarationFactStore(new FocusedEvidenceParsedRootCache.Store(32)));

    private static void AssertRetained(Fixture fixture, string selector)
    {
        var checks = fixture.Plan(selector, out var coverage);
        Assert.Equal(selector, Assert.Single(Assert.Single(checks).FocusedEvidenceTokens).Value);
        Assert.Null(coverage.DroppedSelections);
    }

    private static void AssertDrop(FocusedEvidenceCoverage coverage, string selector = "SupportHelper")
    {
        var drop = Assert.Single(coverage.DroppedSelections!);
        Assert.Equal(Project, drop.Project);
        Assert.Equal(selector, drop.Selection);
        Assert.Equal(Reason, Assert.Single(drop.Reasons));
    }
    private sealed class Fixture : IDisposable
    {
        internal string Root { get; } = CreateManifestWorkspace("""
            {"version":1,"checks":[],"forbiddenChangedPathGlobs":[]}
            """);
        internal List<string[]> Calls { get; } = [];
        private readonly GoalId _goal = new(Guid.NewGuid().ToString("N"));

        internal Fixture()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(Root, Project))!);
            File.WriteAllText(Path.Combine(Root, Project), "<Project />");
            Write(TestedSource, "Known.cs");
        }

        internal void Write(string source, string name = "Tests.cs") =>
            File.WriteAllText(Path.Combine(Root, Path.GetDirectoryName(Project)!, name), source);

        internal IReadOnlyList<AcceptanceManifestCheck> Plan(string request, out FocusedEvidenceCoverage coverage)
        {
            Assert.True(TryBuildFocusedEvidenceChecks("Infrastructure.Tests: " + request,
                new AcceptanceGateEngineSettings(), Root, out var checks, out coverage, out var rejection), rejection.Detail);
            return checks;
        }

        internal Task<FocusedEvidenceRunResult> Run(string request, bool executed = true)
        {
            var verifier = new GoalAcceptanceVerifier((args, _, _, _) =>
            {
                Calls.Add(args);
                if (args.Contains("--report-trx-filename"))
                    WriteTrx(args, executed);
                return Task.FromResult(new CommandResult(0, "fixture command completed"));
            });
            return verifier.RunFocusedEvidenceAsync(Root, _goal, "Infrastructure.Tests: " + request);
        }

        private static void WriteTrx(string[] args, bool executed)
        {
            var directory = args[Array.IndexOf(args, "--results-directory") + 1];
            var filename = args[Array.IndexOf(args, "--report-trx-filename") + 1];
            Directory.CreateDirectory(directory);
            XNamespace trx = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
            new XDocument(new XElement(trx + "TestRun",
                new XElement(trx + "TestDefinitions", executed ? new XElement(trx + "UnitTest", new XAttribute("id", "one"), new XAttribute("name", "AlphaTests.Runs"),
                    new XElement(trx + "TestMethod", new XAttribute("className", "AlphaTests"), new XAttribute("name", "Runs"))) : null),
                new XElement(trx + "Results", executed ? new XElement(trx + "UnitTestResult", new XAttribute("testId", "one"),
                    new XAttribute("testName", "AlphaTests.Runs"), new XAttribute("outcome", "Passed")) : null),
                new XElement(trx + "ResultSummary", new XAttribute("outcome", "Completed"), new XElement(trx + "Counters",
                    new XAttribute("total", executed ? 1 : 0), new XAttribute("executed", executed ? 1 : 0),
                    new XAttribute("passed", executed ? 1 : 0), new XAttribute("failed", 0), new XAttribute("notExecuted", 0)))))
                .Save(Path.Combine(directory, filename));
        }

        public void Dispose()
        {
            DotnetBuildEnvironmentManager.TryDeleteGoalArtifacts(_goal);
            DeleteDirectoryWithRetry(Root);
        }
    }
}
