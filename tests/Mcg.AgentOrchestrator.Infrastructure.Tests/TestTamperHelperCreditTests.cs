using Xunit;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: in-memory diff and source fixtures with an injected git runner.
public sealed class TestTamperHelperCreditTests
{
    private const string Path = "tests/Example.Tests/ExampleTests.cs";
    private const string DeclaredTest = "ExampleTests.Removed";
    private const string BaseSource = """
        class ExampleTests
        {
            [Fact]
            public void Removed()
            {
                VerifyRemoved();
            }

            [Fact]
            public void Kept()
            {
                Keep();
            }

            private void VerifyRemoved()
            {
                Assert.NotNull(first);
                Assert.NotNull(second);
                Assert.NotNull(third);
            }
        }
        """;
    private const string RemovedTestHunk = """
        @@ -3,5 +2,0 @@ public class ExampleTests
        -    [Fact]
        -    public void Removed()
        -    {
        -        VerifyRemoved();
        -    }
        """;
    private const string RemovedHelper = """
        -    private void VerifyRemoved()
        -    {
        -        Assert.NotNull(first);
        -        Assert.NotNull(second);
        -        Assert.NotNull(third);
        -    }
        """;

    [Fact]
    public void DeclaredRemovalCreditsHelperOnlyThatTestCalled()
    {
        AssertHelperCredit(Analyze(Diff("@@ -15,6 +9,0 @@\n" + RemovedHelper), BaseSource));
    }

    [Fact]
    public void KeptCallerDeniesHelperCredit()
    {
        AssertHelperCredit(Analyze(Diff("@@ -15,6 +9,0 @@\n" + RemovedHelper), BaseSource));

        var source = BaseSource.Replace("Keep();", "VerifyRemoved();", StringComparison.Ordinal);
        var diff = Diff("@@ -12 +6,0 @@\n-        VerifyRemoved();\n@@ -15,6 +8,0 @@\n" + RemovedHelper);
        AssertUncredited(Analyze(diff, source), 3);
    }

    [Fact]
    public void PartlyRemovedHelperGetsNoCredit()
    {
        AssertHelperCredit(Analyze(Diff("@@ -15,6 +9,0 @@\n" + RemovedHelper), BaseSource));

        var diff = Diff("""
            @@ -15,4 +10,2 @@
            -    private void VerifyRemoved()
            -    {
            -        Assert.NotNull(first);
            -        Assert.NotNull(second);
            +    public void VerifyRemoved()
            +    {
            """);
        AssertUncredited(Analyze(diff, BaseSource), 2);
    }

    [Fact]
    public void ReferenceInUnchangedBaseFileDeniesHelperCredit()
    {
        var diff = Diff("@@ -15,6 +9,0 @@\n" + RemovedHelper);
        var sources = new Dictionary<string, string>
        {
            [Path] = BaseSource,
            ["tests/Example.Tests/OtherTests.cs"] = "class OtherTests { string Name => nameof(VerifyRemoved); }"
        };

        AssertUncredited(TestTamperAnalysis.AnalyzeTestFileDiff(diff, [DeclaredTest], sources), 3);
    }

    [Fact]
    public void UnrelatedDeclarationCommentsAndStringContentsDoNotCountAsReferences()
    {
        var diff = Diff("@@ -15,6 +9,0 @@\n" + RemovedHelper);
        var sources = new Dictionary<string, string>
        {
            [Path] = BaseSource,
            ["tests/Example.Tests/OtherTests.cs"] = """
                class OtherTests
                {
                    // VerifyRemoved();
                    private void VerifyRemoved() => Log("VerifyRemoved()");
                }
                """
        };

        AssertHelperCredit(TestTamperAnalysis.AnalyzeTestFileDiff(diff, [DeclaredTest], sources));
    }

    [Fact]
    public void FullyReplacedHelperBodyGetsNoCreditWhenDeclarationSurvives()
    {
        var diff = Diff("@@ -15,6 +10 @@\n" + RemovedHelper + "\n+    private void VerifyRemoved() { }");
        AssertUncredited(Analyze(diff, BaseSource), 3);
    }

    [Theory]
    [InlineData("CustomFact")]
    [InlineData("Fixtures.CustomFactAttribute<int>")]
    [InlineData("CustomTheory")]
    [InlineData("global::CustomTheoryAttribute")]
    public void UndeclaredDerivedTestGetsNoHelperCredit(string attribute)
    {
        var source = $$"""
            class ExampleTests
            {
                [{{attribute}}]
                public void Undeclared()
                {
                    Assert.NotNull(first);
                    Assert.NotNull(second);
                    Assert.NotNull(third);
                }
            }
            """;
        var removedLines = string.Join('\n', source.Split('\n').Skip(2).SkipLast(1).Select(line => "-" + line));
        var diff = DiffHeader(Path, Path) + "\n@@ -3,7 +2,0 @@ public class ExampleTests\n" + removedLines;

        AssertUncredited(Analyze(diff, source), 3);
    }

    [Fact]
    public void RemovedNestedTypeDoesNotCreditAssertionsInUndeclaredDerivedTest()
    {
        const string source = """
            class ExampleTests
            {
                [Fact]
                public void Removed() => new RemovedScenario();
                private class RemovedScenario
                {
                    [CustomFact]
                    public void Undeclared()
                    {
                        Assert.NotNull(first);
                    }
                }
            }
            """;
        var removedLines = string.Join('\n', source.Split('\n').Skip(2).SkipLast(1).Select(line => "-" + line));
        var diff = DiffHeader(Path, Path) + "\n@@ -3,10 +2,0 @@ public class ExampleTests\n" + removedLines;

        var result = Analyze(diff, source);

        Assert.StartsWith("diff-wide net -1 assertion(s) removed", Assert.Single(result.Degradations), StringComparison.Ordinal);
        Assert.Contains("RemovedScenario (assertions credited: 0;", Assert.Single(result.HelperCredits), StringComparison.Ordinal);
    }

    [Fact]
    public void NestedTypeAndRecursiveHelpersReportTransitiveProvenanceWithoutDoubleCounting()
    {
        const string source = """
            class ExampleTests
            {
                [Fact]
                public void Removed() => First();
                private void First() => Second();
                private void Second()
                {
                    First();
                    new RemovedScenario().Verify();
                }
                private class RemovedScenario
                {
                    public void Verify()
                    {
                        Assert.NotNull(first);
                    }
                }
            }
            """;
        var lines = source.Split('\n');
        var removedLines = string.Join('\n', lines.Skip(2).SkipLast(1).Select(line => "-" + line));
        var diff = DiffHeader(Path, Path) + "\n@@ -3,15 +2,0 @@ public class ExampleTests\n" + removedLines;

        var result = Analyze(diff, source);

        Assert.Empty(result.Degradations);
        Assert.Equal(4, result.HelperCredits.Count);
        Assert.All(result.HelperCredits, credit => Assert.Contains(DeclaredTest, credit, StringComparison.Ordinal));
        Assert.Single(result.HelperCredits, credit => credit.Contains("RemovedScenario (", StringComparison.Ordinal));
        Assert.Single(result.HelperCredits, credit => credit.Contains("assertions credited: 1;", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunnerReadsPinnedBaseSourcesAndReturnsPassingCreditOutput()
    {
        const string revision = "0123456789abcdef0123456789abcdef01234567";
        var diff = Diff("@@ -15,6 +9,0 @@\n" + RemovedHelper);
        var calls = new List<string[]>();

        var result = await TestTamperAnalysis.RunTestTamperCheckAsync((args, _, _, _) =>
        {
            calls.Add(args);
            var output = args switch
            {
                ["git", "diff", "--unified=0", "main...HEAD"] => diff,
                ["git", "merge-base", "main", "HEAD"] => revision + "\n",
                ["git", "diff", "--unified=0", revision, "HEAD"] => diff,
                ["git", "grep", .., revision, "--", ":(icase,glob)**/*.cs"] => $"{revision}:{Path}\0",
                ["git", "show", var blob] when blob == $"{revision}:{Path}" => BaseSource,
                _ => throw new InvalidOperationException(string.Join(' ', args))
            };
            return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, "combined output") { StandardOutput = output });
        }, new AcceptanceGateEngineSettings(), "worktree", "main", [DeclaredTest], CancellationToken.None);

        Assert.Equal(5, calls.Count);
        Assert.True(result.Passed, result.OutputTail);
        Assert.StartsWith("helper-credit: ", result.OutputTail, StringComparison.Ordinal);
        Assert.Contains(DeclaredTest, result.OutputTail, StringComparison.Ordinal);
    }

    private static string Diff(string helperHunks) => DiffHeader(Path, Path) + "\n" + RemovedTestHunk + "\n" + helperHunks;

    private static string DiffHeader(string before, string after) =>
        $"diff --git a/{before} b/{after}\n--- a/{before}\n+++ b/{after}";

    private static TestTamperAnalysis.TestTamperDiffAnalysis Analyze(string diff, string source) =>
        TestTamperAnalysis.AnalyzeTestFileDiff(diff, [DeclaredTest], new Dictionary<string, string> { [Path] = source });

    private static void AssertHelperCredit(TestTamperAnalysis.TestTamperDiffAnalysis result)
    {
        Assert.Empty(result.Degradations);
        var credit = Assert.Single(result.HelperCredits);
        Assert.StartsWith("helper-credit: ", credit, StringComparison.Ordinal);
        Assert.Contains("ExampleTests.VerifyRemoved() (assertions credited: 3;", credit, StringComparison.Ordinal);
        Assert.Contains(DeclaredTest, credit, StringComparison.Ordinal);
    }

    private static void AssertUncredited(TestTamperAnalysis.TestTamperDiffAnalysis result, int count)
    {
        Assert.Empty(result.HelperCredits);
        Assert.StartsWith($"diff-wide net -{count} assertion(s) removed", Assert.Single(result.Degradations), StringComparison.Ordinal);
    }
}
