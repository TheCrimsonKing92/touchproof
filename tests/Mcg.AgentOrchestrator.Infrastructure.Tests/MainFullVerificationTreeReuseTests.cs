using System.Text.Json;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test writes its own TRX files in a temporary workspace.
public sealed class MainFullVerificationTreeReuseTests
{
    private const string VerifiedTree = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string DifferentTree = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Fact]
    public void PlanTreeReuse_RefreshedSoloHeadMatchesAcrossBranches()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var checkout = fixture.Workspace.ExecutionDirectory;
        Git(checkout, "init", "-b", "main");
        var differentCommit = Commit(checkout, "different tree");
        File.WriteAllText(Path.Combine(checkout, "change.txt"), "verified contents");
        var check = CreateFullCheck(checkout);
        Git(checkout, "add", "change.txt", "fixture-tests");
        var verifiedCommit = Commit(checkout, "main tree");
        Git(checkout, "switch", "-c", "fixture-solo");
        var testedCommit = Commit(checkout, "same tree, different commit");
        Assert.NotEqual(testedCommit, verifiedCommit);
        var launchTree = Git(checkout, "rev-parse", $"{differentCommit}^{{tree}}");
        Assert.NotEqual(launchTree, Git(checkout, "rev-parse", "HEAD^{tree}"));

        var root = Path.Combine(checkout, "acceptance-gate-attempts");
        var goalDirectory = Directory.CreateDirectory(Path.Combine(root, "fixture-goal")).FullName;
        SeedSoloAttempt(goalDirectory, "matching", testedCommit, launchTree,
            ("Specs.Parser", "Runs", "Passed"), ("Specs.Writer", "Runs", "Passed"));
        SeedSoloAttempt(goalDirectory, "different", differentCommit, null, ("Specs.Other", "Runs", "Passed"));

        var result = ExecuteFixturePlan(checkout, verifiedCommit, root, check, ["Specs.Other"],
            ["Specs.Parser", "Specs.Writer"]);

        var eventPath = Path.Combine(checkout, "run-events.db");
        _ = new SqliteRunEventStore(eventPath);
        var store = new MainFullVerificationStore(eventPath);
        var record = new MainFullVerificationRecord(verifiedCommit, DateTimeOffset.UnixEpoch, 60, Result: result);
        store.Write("completed", record, DateTimeOffset.UnixEpoch);
        var persisted = Assert.IsType<MainFullVerificationResult>(store.Read(record, "completed")?.Result);
        Assert.Equal("passed", persisted.Outcome);
        Assert.Equal(2, persisted.ReusedClassCount);
        Assert.Equal("matching", Assert.Single(persisted.ReusedFromAttempts!));
        Assert.Equal(1, persisted.ExecutedClassCount);
    }

    [Fact]
    public void ExecutePlan_DifferentTreeAndFailedMatchingClass_BothStillRun()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var checkout = fixture.Workspace.ExecutionDirectory;
        Git(checkout, "init", "-b", "main");
        var differentCommit = Commit(checkout, "different tree");
        var check = CreateFullCheck(checkout);
        Git(checkout, "add", "fixture-tests");
        var verifiedCommit = Commit(checkout, "verified tree");
        var root = Directory.CreateDirectory(Path.Combine(checkout, "attempts")).FullName;
        SeedSoloAttempt(root, "different", differentCommit, null, ("Specs.Other", "Runs", "Passed"));
        var launchTree = Git(checkout, "rev-parse", $"{differentCommit}^{{tree}}");
        SeedSoloAttempt(root, "matching", verifiedCommit, launchTree, ("Specs.Parser", "Runs", "Passed"),
            ("Specs.Writer", "Runs", "Failed"));

        var result = ExecuteFixturePlan(checkout, verifiedCommit, root, check, ["Specs.Other", "Specs.Writer"],
            ["Specs.Parser"]);

        Assert.Equal(1, result.ReusedClassCount);
        Assert.Equal("matching", Assert.Single(result.ReusedFromAttempts!));
        Assert.Equal(2, result.ExecutedClassCount);
    }

    [Fact]
    public void ExecutePlan_CachedSoloPartitionStillRuns()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var checkout = fixture.Workspace.ExecutionDirectory;
        Git(checkout, "init", "-b", "main");
        var otherCommit = Commit(checkout, "different tree");
        var check = CreateFullCheck(checkout);
        Git(checkout, "add", "fixture-tests");
        var verifiedCommit = Commit(checkout, "verified tree");
        var root = Directory.CreateDirectory(Path.Combine(checkout, "attempts")).FullName;
        var cached = WriteTrx(root, "foreign.writer", ("Specs.Writer", "Runs", "Passed"));
        SeedSoloAttemptRecord(root, "foreign", otherCommit, null, [Path.GetFileName(cached)], ["Specs.Writer"]);
        var fresh = WriteTrx(root, "matching.parser", ("Specs.Parser", "Runs", "Passed"));
        SeedSoloAttemptRecord(root, "matching", verifiedCommit, null,
            [Path.GetFileName(fresh), Path.GetFileName(cached)], ["Specs.Parser", "Specs.Writer"]);

        var result = ExecuteFixturePlan(checkout, verifiedCommit, root, check,
            ["Specs.Other", "Specs.Writer"], ["Specs.Parser"]);

        Assert.Equal(1, result.ReusedClassCount);
        Assert.Equal("matching", Assert.Single(result.ReusedFromAttempts!));
        Assert.Equal(2, result.ExecutedClassCount);
    }

    [Fact]
    public void ExecutePlan_NoMatchingAttempt_LeavesFullPlanUnchanged()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var checkout = fixture.Workspace.ExecutionDirectory;
        Git(checkout, "init", "-b", "main");
        var differentCommit = Commit(checkout, "different tree");
        var check = CreateFullCheck(checkout);
        Git(checkout, "add", "fixture-tests");
        var verifiedCommit = Commit(checkout, "verified tree");
        var root = Directory.CreateDirectory(Path.Combine(checkout, "attempts")).FullName;
        var launchTree = Git(checkout, "rev-parse", "HEAD^{tree}");
        SeedSoloAttempt(root, "different", differentCommit, launchTree, ("Specs.Parser", "Runs", "Passed"));

        var result = ExecuteFixturePlan(checkout, verifiedCommit, root, check,
            ["Specs.Other", "Specs.Parser", "Specs.Writer"], []);

        Assert.Equal(0, result.ReusedClassCount);
        Assert.Null(result.ReusedFromAttempts);
        Assert.Equal(3, result.ExecutedClassCount);
    }

    [Fact]
    public void PlanTreeReuse_UnreadableSoloRecord_PreservesTrainEvidence()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var checkout = fixture.Workspace.ExecutionDirectory;
        Git(checkout, "init", "-b", "main");
        var commit = Commit(checkout, "verified tree");
        var attempts = Directory.CreateDirectory(Path.Combine(checkout, "attempts")).FullName;
        File.WriteAllText(Path.Combine(attempts, "broken.attempt.json"), "{");
        var trx = WriteTrx(checkout, "train", ("Specs.Parser", "Runs", "Passed"));
        var warnings = new List<string>();

        var result = MainFullVerificationRunner.PlanTreeReuse(checkout, commit, attempts,
            tree => [new("train", tree, [trx], ["Specs.Parser"])], warnings.Add);

        var reused = Assert.Single(result);
        Assert.Equal("Specs.Parser", reused.Key);
        Assert.Equal("train", Assert.Single(reused.Value.AttemptIds));
        var warning = Assert.Single(warnings);
        Assert.Contains("reason=solo-record-unavailable", warning, StringComparison.Ordinal);
        Assert.EndsWith("broken.attempt.json", warning, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecutePlan_UnavailableMatchingLanePlan_LeavesFullPlanUnchanged(bool malformedPlan)
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var checkout = fixture.Workspace.ExecutionDirectory;
        Git(checkout, "init", "-b", "main");
        var check = CreateFullCheck(checkout);
        Git(checkout, "add", "fixture-tests");
        var commit = Commit(checkout, "verified tree");
        var attempts = Directory.CreateDirectory(Path.Combine(checkout, "attempts")).FullName;
        SeedSoloAttempt(attempts, "complete", commit, null, ("Specs.Parser", "Runs", "Passed"));
        Assert.Equal("Specs.Parser", Assert.Single(MainFullVerificationRunner.PlanTreeReuse(checkout, commit, attempts)).Key);

        SeedSoloAttempt(attempts, "incomplete", commit, null, ("Specs.Writer", "Runs", "Passed"));
        var lanePlan = Path.Combine(attempts, "incomplete" + AcceptanceGateLanePlan.ArtifactSuffix);
        if (malformedPlan) File.WriteAllText(lanePlan, "{");
        else File.Delete(lanePlan);

        var result = ExecuteFixturePlan(checkout, commit, attempts, check,
            ["Specs.Other", "Specs.Parser", "Specs.Writer"], []);

        Assert.Equal(0, result.ReusedClassCount);
        Assert.Null(result.ReusedFromAttempts);
        Assert.Equal(3, result.ExecutedClassCount);
    }

    [Fact]
    public void ExecutePlan_MissingObligationRetainedClass_StillRunsThatClass()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var checkout = fixture.Workspace.ExecutionDirectory;
        Git(checkout, "init", "-b", "main");
        var check = CreateFullCheck(checkout);
        Git(checkout, "add", "fixture-tests");
        var commit = Commit(checkout, "verified tree");
        var attempts = Directory.CreateDirectory(Path.Combine(checkout, "attempts")).FullName;
        SeedSoloAttempt(attempts, "complete", commit, null,
            ("Specs.Parser", "Runs", "Passed"), ("Specs.Other", "Runs", "Passed"));
        SeedSoloAttempt(attempts, "retained", commit, null, ("Specs.Writer", "Runs", "Passed"));
        WriteLanePlan(attempts, "retained", ["Specs.Writer"], obligationRetainedClasses: ["Specs.Parser"]);

        var result = ExecuteFixturePlan(checkout, commit, attempts, check,
            ["Specs.Parser"], ["Specs.Other", "Specs.Writer"]);

        Assert.Equal(2, result.ReusedClassCount);
        Assert.Equal(["complete", "retained"], result.ReusedFromAttempts);
        Assert.Equal(1, result.ExecutedClassCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ReadTrainReuseSources_RequiresReceiptForTheRecordedTreeAndNativeTrx(bool matchingReceipt, bool cachedPartition)
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var root = fixture.Workspace.ExecutionDirectory;
        var evidenceDirectory = Directory.CreateDirectory(Path.Combine(root, "merge-train-evidence")).FullName;
        var trx = WriteTrx(evidenceDirectory, "00-inner-train.parser", ("Specs.Parser", "Reads", "Passed"));
        var paths = new List<string> { trx };
        var scheduledClasses = new List<string> { "Specs.Parser" };
        if (cachedPartition)
        {
            paths.Add(WriteTrx(evidenceDirectory, "01-other-attempt.writer", ("Specs.Writer", "Writes", "Passed")));
            scheduledClasses.Add("Specs.Writer");
        }
        var lanePlan = WriteLanePlan(root, "inner-train", scheduledClasses);
        var resultPath = Path.Combine(root, "train.result.json");
        var members = new[] { "one", "two" }.Select(id => new MergeTrainMemberBinding(new GoalId(id),
            DifferentTree, DifferentTree, [], [], default, ConductorTransitionDecision.Auto, "Clean", "", DifferentTree)).ToArray();
        var identity = MergeTrainIdentity.Create(members, DifferentTree, VerifiedTree, "manifest");
        var receiptIdentity = matchingReceipt ? identity : MergeTrainIdentity.Create(members, DifferentTree, DifferentTree, "manifest");
        var receipt = new MergeTrainReceipt("receipt", receiptIdentity, MergeTrainGateOutcome.Passed,
            DateTimeOffset.UnixEpoch, 0, [], 0, paths, ValidForLanding: true) with { GateLanePlanPath = lanePlan };
        var attempt = new ConductorGroupedGateAttempt("outer-train", "train", [], DifferentTree, VerifiedTree,
            "manifest", identity.Value, DateTimeOffset.UnixEpoch, 0, 0, "", resultPath, "", "", "", root, "");
        File.WriteAllText(resultPath, GroupedGateChildResultDocument.Serialize(identity.Value, new("passed", receipt.ReceiptId)));

        var sources = MainFullVerificationRunner.ReadTrainReuseSources(VerifiedTree, [attempt], key =>
        {
            Assert.Equal(identity.Value, key);
            return receipt;
        });
        var reuse = MainFullVerificationRunner.ResolveTreeReuse(VerifiedTree, sources);

        if (matchingReceipt)
        {
            var reused = Assert.Single(reuse);
            Assert.Equal("Specs.Parser", reused.Key);
            Assert.Equal("outer-train", Assert.Single(reused.Value.AttemptIds));
        }
        else
            Assert.Empty(reuse);
    }

    [Fact]
    public void ResolveTreeReuse_MatchingTrees_CombinePassingEvidenceAndIgnoreOtherTrees()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var first = WriteTrx(fixture.Workspace.ExecutionDirectory, "first",
            ("Specs.Parser", "Reads", "Passed"), ("Specs.Writer", "Writes", "Passed"));
        var second = WriteTrx(fixture.Workspace.ExecutionDirectory, "second",
            ("Specs.Parser", "Reads", "Passed"));

        var result = MainFullVerificationRunner.ResolveTreeReuse(VerifiedTree,
        [
            new("solo", VerifiedTree, [first], ["Specs.Parser", "Specs.Writer"]),
            new("train", VerifiedTree.ToUpperInvariant(), [second], ["Specs.Parser"]),
            new("divergent", DifferentTree, [first, "unavailable.trx"], null)
        ]);

        Assert.Equal(["Specs.Parser", "Specs.Writer"], result.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["solo", "train"], result["Specs.Parser"].AttemptIds.Order(StringComparer.Ordinal));
        Assert.Equal("solo", Assert.Single(result["Specs.Writer"].AttemptIds));
    }

    [Theory]
    [InlineData("Failed")]
    [InlineData("NotExecuted")]
    [InlineData(null)]
    public void ResolveTreeReuse_NonpassingCaseInAnyMatchingAttempt_VetoesTheClass(string? outcome)
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var first = WriteTrx(fixture.Workspace.ExecutionDirectory, "first",
            ("Specs.Parser", "Reads", "Passed"));
        var second = WriteTrx(fixture.Workspace.ExecutionDirectory, "second",
            ("Specs.Parser", "Reads", "Passed"), ("Specs.Parser", "OtherCase", outcome),
            ("Specs.Writer", "Writes", "Passed"));

        var result = MainFullVerificationRunner.ResolveTreeReuse(VerifiedTree,
            [new("solo", VerifiedTree, [first], ["Specs.Parser"]),
                new("train", VerifiedTree, [second], ["Specs.Parser", "Specs.Writer"])]);

        Assert.Equal("Specs.Writer", Assert.Single(result.Keys));
    }

    [Fact]
    public void ResolveTreeReuse_ExpectedClassWithNoRows_VetoesOnlyThatClass()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var first = WriteTrx(fixture.Workspace.ExecutionDirectory, "first",
            ("Specs.Parser", "Reads", "Passed"));
        var second = WriteTrx(fixture.Workspace.ExecutionDirectory, "second",
            ("Specs.Writer", "Writes", "Passed"));

        var result = MainFullVerificationRunner.ResolveTreeReuse(VerifiedTree,
            [new("solo", VerifiedTree, [first], ["Specs.Parser"]),
                new("train", VerifiedTree, [second], ["Specs.Parser", "Specs.Writer"])]);

        Assert.Equal("Specs.Writer", Assert.Single(result.Keys));
    }

    [Fact]
    public void ResolveTreeReuse_MissingExecutionIdForSharedTestId_VetoesTheClass()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var trx = WriteTrx(fixture.Workspace.ExecutionDirectory, "cases",
            ("Specs.Parser", "Reads", "Passed"), ("Specs.Writer", "Writes", "Passed"));
        var document = XDocument.Load(trx);
        var root = document.Root!;
        var ns = root.Name.Namespace;
        root.Element(ns + "Results")!.Elements().First().SetAttributeValue("executionId", "case1");
        root.Add(new XElement(ns + "TestEntries",
            new XElement(ns + "TestEntry", new XAttribute("testId", "0"), new XAttribute("executionId", "case1")),
            new XElement(ns + "TestEntry", new XAttribute("testId", "0"), new XAttribute("executionId", "case2"))));
        document.Save(trx);

        var result = MainFullVerificationRunner.ResolveTreeReuse(VerifiedTree,
            [new("solo", VerifiedTree, [trx], ["Specs.Parser", "Specs.Writer"])]);

        Assert.Equal("Specs.Writer", Assert.Single(result.Keys));
    }

    [Theory]
    [InlineData(false, "trx-paths-missing")]
    [InlineData(true, "trx-unavailable")]
    public void ResolveTreeReuse_MissingMatchingTrx_VetoesOnlyScheduledClasses(bool hasPath, string reason)
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var first = WriteTrx(fixture.Workspace.ExecutionDirectory, "first",
            ("Specs.Parser", "Reads", "Passed"), ("Specs.Writer", "Writes", "Passed"));
        var missing = Path.Combine(fixture.Workspace.ExecutionDirectory, "missing.trx");
        string[] paths = hasPath ? [missing] : [];
        var warnings = new List<string>();

        var result = MainFullVerificationRunner.ResolveTreeReuse(VerifiedTree,
            [new("solo", VerifiedTree, [first], ["Specs.Parser", "Specs.Writer"]),
                new("train", VerifiedTree, paths, ["Specs.Writer"])], warnings.Add);

        Assert.Equal("Specs.Parser", Assert.Single(result).Key);
        Assert.Contains($"reason={reason} attempt=train", Assert.Single(warnings), StringComparison.Ordinal);
    }

    private static void SeedSoloAttempt(string directory, string id, string commit, string? launchTree,
        params (string Class, string Method, string? Outcome)[] tests)
    {
        var trx = WriteTrx(directory, id + ".fixture-tests", tests);
        SeedSoloAttemptRecord(directory, id, commit, launchTree, [Path.GetFileName(trx)],
            tests.Select(test => test.Class).Distinct(StringComparer.Ordinal).ToArray());
    }

    private static void SeedSoloAttemptRecord(string directory, string id, string commit, string? launchTree,
        IReadOnlyList<string> paths, IReadOnlyList<string> scheduledClasses)
    {
        var metadata = Path.Combine(directory, id + ".attempt.json");
        var attempt = new ConductorParallelAcceptanceAttempt(id, "fixture-goal", "fixture", 0, commit, null,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 0, ConductorParallelAcceptanceAttemptOutcome.Passed,
            "", "", "", "", "", metadata, TestResultPaths: paths)
        {
            CandidateIdentity = launchTree is null ? null : new(launchTree, null, [])
        };
        File.WriteAllText(metadata, JsonSerializer.Serialize(attempt, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        WriteLanePlan(directory, id, scheduledClasses);
    }

    private static string WriteLanePlan(string directory, string attemptId, IReadOnlyList<string> classes,
        IReadOnlyList<string>? obligationRetainedClasses = null)
    {
        const string lane = "fixture tests";
        var plan = new AcceptanceGateLanePlan(AcceptanceGateLanePlan.CurrentSchemaVersion, attemptId, [lane], [])
        {
            SelectedExecution = new("Enforce", "plan", null, null, [], [], [], [new(lane, "selected", classes, [], null)],
                classes.Count, 0, classes.Count, 0, 0, StructuralCoverageScoped: true, Applied: true)
        };
        if (obligationRetainedClasses is not null)
        {
            const string retainedLane = "retained fixture tests";
            const string retainedProject = "fixture-tests/RetainedTests.csproj";
            plan = plan.WithObligationRetainedChecks(
                [new(retainedLane, retainedProject, obligationRetainedClasses, obligationRetainedClasses)],
                [new() { Name = retainedLane, Project = retainedProject, Type = "dotnet-test" }]);
        }

        var path = Path.Combine(directory, attemptId + AcceptanceGateLanePlan.ArtifactSuffix);
        File.WriteAllText(path, plan.ToJson());
        return path;
    }

    private static GoalAcceptanceVerifier.AcceptanceManifestCheck CreateFullCheck(string checkout)
    {
        var directory = Directory.CreateDirectory(Path.Combine(checkout, "fixture-tests")).FullName;
        File.WriteAllText(Path.Combine(directory, "Tests.csproj"), """<Project Sdk="Microsoft.NET.Sdk" />""");
        File.WriteAllText(Path.Combine(directory, "Cases.cs"), """
            namespace Specs;
            public class Parser { [Fact] public void Runs() { } }
            public class Writer { [Fact] public void Runs() { } }
            public class Other { [Fact] public void Runs() { } }
            """);
        return new() { Name = "fixture tests", Project = "fixture-tests/Tests.csproj", Type = "dotnet-test", Runner = "mtp" };
    }

    private static MainFullVerificationResult ExecuteFixturePlan(string checkout, string commit, string attempts,
        GoalAcceptanceVerifier.AcceptanceManifestCheck fullCheck, string[] expectedExecuted, string[] expectedReused)
    {
        string[] available = ["Specs.Other", "Specs.Parser", "Specs.Writer"];
        var evidence = MainFullVerificationRunner.PlanTreeReuse(checkout, commit, attempts);
        return MainFullVerificationRunner.ExecutePlan(evidence, reuse =>
        {
            var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Off, checkout, changedFiles: null);
            var (dispatch, _) = session.RemoveClassOverlap([fullCheck], [], [], reuse: reuse);
            var check = Assert.Single(dispatch);
            if (expectedReused.Length == 0) Assert.Same(fullCheck, check);
            var filter = AcceptanceCheckCommandBuilder.ExtractMtpCompatibleArguments(check.Arguments, []) ?? "";
            var includes = AcceptanceLaneMembership.CreateClassMatcher(new AcceptanceTestLane("fixture tests", filter));
            var executed = available.Where(includes).ToArray();
            Assert.Equal(expectedExecuted, executed);
            if (expectedReused.Length > 0)
            {
                var reused = Assert.IsAssignableFrom<IReadOnlySet<string>>(session.ReadTreeReusedClasses(fullCheck.Project!));
                Assert.Equal(expectedReused, reused.Order(StringComparer.Ordinal));
                var partition = GoalAcceptanceVerifier.WriteTreeReusePartition(Path.Combine(checkout, "verified"),
                    fullCheck.Project!, reused, reuse!.PassedClasses);
                Assert.True(partition.IsExplicitCrossAttemptReuse);
                Assert.Equal(expectedReused.Select(name => name + ".Runs"),
                    TestCoverageInvariant.ReadCompletedTests(partition.TestResultPaths).Order(StringComparer.Ordinal));
            }

            var trx = WriteTrx(checkout, "executed", executed.Select(name => (name, "Runs", (string?)"Passed")).ToArray());
            var attemptId = MainFullVerificationRunner.RunId(commit);
            var lanePlanPath = Path.Combine(checkout, "executed" + AcceptanceGateLanePlan.ArtifactSuffix);
            File.WriteAllText(lanePlanPath, new AcceptanceGateLanePlan(AcceptanceGateLanePlan.CurrentSchemaVersion,
                attemptId, [check.Name], []).ToJson());
            return new(true, false, 0, null, Checks: [new(check.Name, true, 0, null)], TestResultPaths: [trx])
            {
                AttemptId = attemptId,
                GateLanePlanPath = lanePlanPath,
                RequiredTestCheckNames = [fullCheck.Name]
            };
        }, verification => MainFullVerificationRunner.Interpret(verification,
            _ => throw new InvalidOperationException("The passing fixture must not attribute failures.")));
    }

    private static string Commit(string checkout, string message)
    {
        Git(checkout, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "--allow-empty", "--no-verify", "--no-gpg-sign", "-m", message);
        return Git(checkout, "rev-parse", "HEAD");
    }

    private static string Git(string checkout, params string[] args)
    {
        var result = InfrastructureTestSupport.RunGitProbe(checkout, args);
        Assert.True(result.Succeeded, result.StandardError);
        return result.StandardOutput.Trim();
    }

    private static string WriteTrx(string directory, string name, params (string Class, string Method, string? Outcome)[] tests)
    {
        XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
        var resultRows = tests.Select((test, index) => (test, index)).Where(row => row.test.Outcome is not null).ToArray();
        var path = Path.Combine(directory, name + ".trx");
        new XDocument(new XElement(ns + "TestRun",
            new XElement(ns + "TestDefinitions", tests.Select((test, index) =>
                new XElement(ns + "UnitTest", new XAttribute("id", index),
                    new XElement(ns + "TestMethod", new XAttribute("className", test.Class), new XAttribute("name", test.Method))))),
            new XElement(ns + "Results", resultRows.Select(row => new XElement(ns + "UnitTestResult",
                new XAttribute("testId", row.index), new XAttribute("outcome", row.test.Outcome!)))),
            new XElement(ns + "ResultSummary", new XElement(ns + "Counters", new XAttribute("total", resultRows.Length))))).Save(path);
        return path;
    }
}
