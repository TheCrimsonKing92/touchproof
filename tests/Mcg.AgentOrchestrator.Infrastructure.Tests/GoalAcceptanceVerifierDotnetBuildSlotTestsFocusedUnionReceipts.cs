using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static FocusedEvidenceUnionPlanningSupport;
using static Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier;

[Xunit.Collection(TestCollections.GoalAcceptanceLaneScheduling)] // Focused lane selection and execution receipts.
[Xunit.Trait("Isolation", "GoalAcceptanceVerifier")]
public sealed class GoalAcceptanceVerifierDotnetBuildSlotTestsFocusedUnionReceipts : GoalAcceptanceVerifierDotnetBuildSlotTests
{
    [Xunit.Fact]
    public void OmittedPartition_CannotCreditTheOriginalMixedTarget()
    {
        var original = new FindingEvidenceSelection("Infrastructure.Tests", Fqn(ClassA) + "|" + Fqn(MethodA));
        var request = $"{original.TestProject}:{original.TestClass}";
        var checks = Resolve(request, out var coverage);
        var classCheck = Assert.Single(checks, check => check.FocusedEvidenceTokens.Any(token => token.Value == ClassA));
        var methodCheck = Assert.Single(checks, check => check.FocusedEvidenceTokens.Any(token => token.Value == MethodA));
        using var worktree = new FocusedEvidenceUnexecutedClassCauseTests.Worktree();
        var report = Path.Combine(worktree.Root, "class.ctrf.json");
        NormalizedTestResultWriter.Write(report, "vstest",
            [FocusedEvidenceNotRunPlanRemainderTests.Result(ClassA + ".Executed", TestResultStatus.Passed)]);
        var completed = new AcceptanceCheckResult(classCheck.Name, true, 0, "passed", ExecutedTestCount: 1)
            { NormalizedTestResultPaths = [report] };
        var notRun = FocusedEvidenceNotRunPlan.Compare(checks, [completed], coverage, continueAfterFailure: true);
        var omission = Assert.Single(notRun.Checks);
        Assert.Equal(methodCheck.Name, omission.CheckName);
        Assert.Equal(original with { TestClass = Fqn(MethodA) }, Assert.Single(omission.UndemonstratedSelections!));
        Assert.Equal(original, Assert.Single(notRun.Selections));
        var arm = new FindingEvidenceArmReceipt(FindingEvidenceArm.Candidate, "candidate",
            FindingEvidenceArmDisposition.Inconclusive, true, false, "partial",
            ExecutedTestCount: 1, NotRunSelections: notRun.Selections);
        var receipt = new FindingEvidenceReceipt("receipt", "candidate", new([original]),
            true, false, "partial", Arms: [arm]);
        Assert.Empty(FindingEvidenceExecutedCoverage.ExecutedSelections(receipt,
            selection => $"{selection.TestProject}:{selection.TestClass}"));
    }

    [Xunit.Theory]
    [Xunit.InlineData(0)]
    [Xunit.InlineData(null)]
    [Xunit.InlineData(1)]
    public void RecordedResult_RequiresPositiveExecutionForItsMappedSelection(int? executed)
    {
        AcceptanceManifestCheck[] checks = [new() { Name = "Core" }, new() { Name = "Infrastructure" }];
        var coverage = new FocusedEvidenceCoverage([
            new("Core.Tests:DispatchExecutionTests", [checks[0].Name]),
            new("Infrastructure.Tests:ConductorDriverTests", [checks[1].Name])]);
        AcceptanceCheckResult[] results = [
            new(checks[0].Name, true, 0, "passed", ExecutedTestCount: 1),
            new(checks[1].Name, executed is > 0, executed is > 0 ? 0 : 8, "recorded",
                ExecutedTestCount: executed)];

        var notRun = FocusedEvidenceNotRunPlan.Compare(checks, results, coverage, continueAfterFailure: true);

        if (executed is > 0)
        {
            Assert.Empty(notRun.Checks);
            Assert.Empty(notRun.Selections);
        }
        else
        {
            var missing = Assert.Single(notRun.Checks);
            Assert.Equal(checks[1].Name, missing.CheckName);
            Assert.Equal("not-run:execution-not-demonstrated", missing.Reason);
            Assert.Equal(new FindingEvidenceSelection("Infrastructure.Tests", "ConductorDriverTests"),
                Assert.Single(notRun.Selections));
        }
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public void SingleSelectionGroup_RequiresEveryPositiveAndNeverCreditsExclusions(bool corrupt)
    {
        var check = Assert.Single(Resolve($"{Fqn(ClassA)}|{Fqn(ClassB)}", out _));
        var root = Directory.CreateTempSubdirectory("focused-union-receipt-").FullName;
        try
        {
            var path = Path.Combine(root, "partial.trx");
            WriteMtpTrx(Argv(check, path), 1, [ClassA + ".Executed"]);
            if (corrupt) File.WriteAllText(path, "<malformed");
            var coverage = GoalAcceptanceVerifierTestTelemetry.InspectFocusedEvidenceSelectionCoverage(check.FocusedEvidenceSelections, [path]);
            if (corrupt) Assert.Equal(path, Assert.Single(coverage.UnreadableReceiptPaths));
            else Assert.Equal(Fqn(ClassB), Assert.Single(coverage.UncoveredSelections));

            check = Assert.Single(Resolve($"{Fqn(ClassB)}&FullyQualifiedName!~{ClassA}", out _));
            coverage = GoalAcceptanceVerifierTestTelemetry.InspectFocusedEvidenceSelectionCoverage(check.FocusedEvidenceSelections, [path]);
            Assert.Contains(Fqn(ClassB), coverage.UncoveredSelections);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Xunit.Theory]
    [Xunit.InlineData(0)]
    [Xunit.InlineData(1)]
    public async Task FailedPartition_KeepsLaterPassingReceiptAndAllTargetMappings(int failingPartition)
    {
        var root = CreateManifestWorkspace("""{"version":1,"checks":[],"forbiddenChangedPathGlobs":[]}""");
        var goal = new GoalId(Guid.NewGuid().ToString("N"));
        var receipts = new List<(string InvocationPath, string CanonicalPath)>();
        try
        {
            var directory = Path.Combine(root, "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests");
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "MtpTestRunnerScriptTests.cs"),
                "public class MtpTestRunnerScriptTests { [Xunit.Fact] public void MtpScriptFilterTranslationAndFilenameBoundingMatchGateConventions() { } }");
            File.WriteAllText(Path.Combine(directory, ClassA + ".cs"), $"public class {ClassA} {{ [Xunit.Fact] public void Executed() {{ }} }}");
            var testLaunches = 0;
            var verifier = new GoalAcceptanceVerifier((argv, _, _, _) =>
            {
                if (!IsMtpExecutableCall(argv, "Mcg.AgentOrchestrator.Infrastructure.Tests"))
                    return Task.FromResult(new CommandResult(0, "Build succeeded."));
                var index = testLaunches++;
                var classIndex = Array.IndexOf(argv, "--filter-class");
                var identity = classIndex >= 0 ? ClassA + ".Executed" : MethodA;
                WriteMtpTrx(argv, 1, [identity]);
                var invocationDirectory = argv[Array.IndexOf(argv, "--results-directory") + 1];
                var trxFileName = argv[Array.IndexOf(argv, "--report-trx-filename") + 1];
                var invocationPath = Path.Combine(invocationDirectory, trxFileName);
                var canonicalPath = Path.Combine(Directory.GetParent(invocationDirectory)!.FullName, trxFileName);
                receipts.Add((invocationPath, canonicalPath));
                if (index == failingPartition)
                {
                    var trx = System.Xml.Linq.XDocument.Load(invocationPath);
                    trx.Descendants("UnitTestResult").Single().SetAttributeValue("outcome", "Failed");
                    trx.Descendants("Counters").Single().SetAttributeValue("passed", 0);
                    trx.Descendants("Counters").Single().SetAttributeValue("failed", 1);
                    trx.Save(invocationPath);
                }
                return Task.FromResult(new CommandResult(index == failingPartition ? 1 : 0, "Executed one test."));
            });
            var result = await verifier.RunFocusedEvidenceAsync(root, goal, $"{Fqn(ClassA)}|{Fqn(MethodA)}");
            Assert.True(result.Accepted);
            Assert.False(result.Passed);
            Assert.Equal(2, testLaunches);
            Assert.Equal(2, result.Checks.Count);
            Assert.Contains(result.Checks, check => !check.Passed);
            Assert.Contains(result.Checks, check => check.Passed);
            Assert.Equal(2, Assert.Single(result.Coverage!.TargetToChecks).CheckNames.Count);
            Assert.Equal(2, receipts.Select(receipt => receipt.CanonicalPath).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.Empty(Assert.Single(result.Arms!).NotRunSelections!);
            Assert.All(receipts, receipt =>
            {
                Assert.False(File.Exists(receipt.InvocationPath));
                Assert.True(File.Exists(receipt.CanonicalPath));
                Assert.Contains(result.Checks, check => (check.TestResultPaths ?? []).Contains(receipt.CanonicalPath));
                Assert.Contains(receipt.CanonicalPath, result.Summary, StringComparison.Ordinal);
            });
        }
        finally
        {
            DotnetBuildEnvironmentManager.TryDeleteGoalArtifacts(goal);
            DeleteDirectoryWithRetry(root);
        }
    }
}
