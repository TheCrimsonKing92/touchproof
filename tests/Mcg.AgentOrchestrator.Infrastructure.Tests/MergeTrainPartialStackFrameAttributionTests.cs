using System.Text.Json;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each case owns its repository, worktrees, stores, and verifier.
public sealed class MergeTrainPartialStackFrameAttributionTests : AcceptanceCohortWorkflowTests
{
    private const string BalancedClass = "ConductorDriverTestsPreTesterDeferredEvidence";
    private const string BalancedMethod = "NonLiveRecordedAttempt_ComputesSelectionAndKeepsOutcome";
    private const string BalancedReach = BalancedClass + ":reach";
    private const string OwnedIdentity = BalancedClass + "." + BalancedMethod;
    private const string QuotedIdentity = OwnedIdentity + " (state: \"reconciled\")";
    private const string UnselectableOwnedIdentity = BalancedClass + "<int>." + BalancedMethod + "(state: \"reconciled\")";
    private const string ReuseIdentity = "Ns.WorkerBuildTreeOutputReuseTests.ReusesOutput";
    private const string UnselectableReuseIdentity = "Ns.WorkerBuildTreeOutputReuseTests<int>.ReusesOutput(reuse: true)";
    private const string UnqualifiedIdentity = "UnqualifiedFailure";
    private const string UnchangedPath = "tests/Fixture/WorkerBuildTreeOutputReuseTests.cs";
    private const string ThrowPath = "tests/Mcg.AgentOrchestrator.Dashboard.Tests/Thrower.cs";
    private const string UnchangedSource = "public class WorkerBuildTreeOutputReuseTests { }\n";
    private const string ThrowerSource = "public class Thrower\n{\n    public int Value => throw new System.Exception();\n}\n";
    private static readonly string[] MemberPaths =
    [
        "tests/Mcg.AgentOrchestrator.Core.Tests/First.cs",
        "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Second.cs",
        ThrowPath
    ];
    // Distinct subsystem reservations let all three source changes enter the replay train.
    private static readonly string[] ReachMemberPaths =
    [
        "src/Mcg.AgentOrchestrator.Core/Application/First.cs",
        "src/Mcg.AgentOrchestrator.Infrastructure/Verification/Second.cs",
        "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/Thrower.cs"
    ];

    [Theory]
    [InlineData(UnchangedPath)]
    [InlineData("tests/Fixture/Missing.cs")]
    public void OwnedFrameAttributesOwnerAndReportsUnownedFrameUnexplained(string otherPath)
    {
        WithRepository(repo =>
        {
            var (main, members) = CommitMembers(repo);
            var paths = new[]
            {
                RedTrx(repo, "balanced-2-rerun", QuotedIdentity, Frame(ThrowPath, 3)),
                RedTrx(repo, "balanced-3", ReuseIdentity, Frame(otherPath, 1) + "\n" + Frame(ThrowPath, 3))
            };
            var result = MergeTrainPartialStackFrameAttribution.TryAttribute(Receipt(main, members, paths), repo, members);

            Assert.Equal(members[2].GoalId, result.Member?.GoalId);
            Assert.Equal(QuotedIdentity, Assert.Single(result.Owned));
            Assert.Equal(ReuseIdentity, Assert.Single(result.Unexplained));
            Assert.Equal(QuotedIdentity, Assert.Single(result.RoutedFailures).TestName);
        });
    }

    [Fact]
    public void ReplayTrain1197e550_AttributesThirdMemberAndLeavesOthersEligible()
    {
        WithTrain(UnselectableOwnedIdentity, UnselectableReuseIdentity, train =>
        {
            Assert.Equal(2, train.FailedReceipt.GateTestResultPaths.Count);
            Assert.Equal(0, train.PrefixCalls);
            var ejection = Assert.Single(train.Result.Ejections);
            Assert.Equal(train.Goals[2].Id, ejection.GoalId);
            Assert.Equal(MergeTrainEjectionReason.RedAttributedMember, ejection.Reason);
            var passingReceipt = Assert.IsType<MergeTrainReceipt>(train.Result.Receipt);
            Assert.Equal(MergeTrainGateOutcome.Passed, passingReceipt.Outcome);
            Assert.Equal(train.Goals.Take(2).Select(goal => goal.Id), passingReceipt.Identity.Members.Select(member => member.GoalId));
            Assert.Equal(2, train.Verifier.RunCount);
            var attribution = Assert.Single(Events(train, "train-attribution"));
            Assert.Equal(train.Goals[2].Id.Value, attribution.GoalId);
            Assert.All(train.Goals.Take(2), goal =>
            {
                Assert.Null(goal.LatestAcceptanceFailure);
                Assert.Equal(GoalStatus.Verified, goal.Status);
            });
            Assert.NotNull(train.Goals[2].LatestAcceptanceFailure);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DeclinesWhenTwoMembersOwnFramesOrNoMemberOwnsAny(bool twoOwners)
    {
        WithRepository(repo =>
        {
            var (main, members) = CommitMembers(repo);
            var paths = new[]
            {
                RedTrx(repo, "balanced-2-rerun", QuotedIdentity, twoOwners ? Frame(MemberPaths[0], 1) : Frame(UnchangedPath, 1)),
                RedTrx(repo, "balanced-3", ReuseIdentity, twoOwners ? Frame(ThrowPath, 3) : Frame(UnchangedPath, 1))
            };
            var result = MergeTrainPartialStackFrameAttribution.TryAttribute(Receipt(main, members, paths), repo, members);

            Assert.Null(result.Member);
            Assert.Empty(result.RoutedFailures);
            Assert.Equal(new[] { QuotedIdentity, ReuseIdentity }, twoOwners ? result.Owned : result.Unexplained);
            Assert.Empty(twoOwners ? result.Unexplained : result.Owned);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConductorAppliesPartialAttributionOnlyForUnselectableTests(bool unselectable)
    {
        var otherIdentity = unselectable ? UnqualifiedIdentity : ReuseIdentity;
        WithTrain(unselectable ? UnselectableOwnedIdentity : "Ns." + OwnedIdentity, otherIdentity, train =>
        {
            var reason = unselectable ? "unselectable-tests" : "unusable-result:runner-returned-no-result";
            var outcomes = Events(train, "train-bisection-outcome");
            Assert.Equal(3, outcomes.Length);
            Assert.All(outcomes, record => Assert.Contains($"prefix-bisection unavailable reason={reason}", record.Detail));
            Assert.Equal(unselectable ? 0 : 1, train.PrefixCalls);
            if (!unselectable)
            {
                Assert.Empty(train.Result.Ejections);
                Assert.Empty(Events(train, "train-attribution"));
                Assert.All(train.Goals, goal => Assert.Null(goal.LatestAcceptanceFailure));
                return;
            }

            var ejection = Assert.Single(train.Result.Ejections);
            Assert.Equal(train.Goals[2].Id, ejection.GoalId);
            Assert.Equal(MergeTrainEjectionReason.RedAttributedMember, ejection.Reason);
            Assert.Contains("attribution=stack-frame-partial", Assert.Single(Events(train, "train-attribution")).Detail);
            var routed = Assert.Single(MergeTrainPrefixBisection.ReadEjectionFailures(train.FailedReceipt, ejection.Detail)!);
            Assert.Equal(UnselectableOwnedIdentity, routed.TestName);
            Assert.Contains("owned=" + JsonSerializer.Serialize(new[] { UnselectableOwnedIdentity }), routed.Message);
            Assert.Contains("unexplained=" + JsonSerializer.Serialize(new[] { otherIdentity }), routed.Message);
        });
    }

    [Fact]
    public void UnselectableTestsEvidenceAndOutcomeLogNameEachIdentityWithReason()
    {
        WithTrain(UnselectableOwnedIdentity, UnqualifiedIdentity, train =>
        {
            var stored = train.Store.ReadBisectionOutcome(train.FailedReceipt.ReceiptId, train.FailedReceipt.Identity.Value);
            Assert.NotNull(stored);
            using var verdict = JsonDocument.Parse(stored);
            Assert.Equal("unselectable-tests", verdict.RootElement.GetProperty("Reason").GetString());
            var evidence = verdict.RootElement.GetProperty("Evidence");
            Assert.Equal("0", evidence.GetProperty("selectedCount").GetString());
            AssertRejections(evidence.GetProperty("unselectable").GetString()!);

            var outcomes = Events(train, "train-bisection-outcome");
            Assert.Equal(train.Goals.Select(goal => goal.Id.Value).Order(StringComparer.Ordinal),
                outcomes.Select(record => record.GoalId ?? "").Order(StringComparer.Ordinal));
            foreach (var outcome in outcomes)
            {
                const string marker = " unselectable=";
                var start = outcome.Detail.IndexOf(marker, StringComparison.Ordinal);
                Assert.True(start >= 0, outcome.Detail);
                AssertRejections(outcome.Detail[(start + marker.Length)..]);
            }
        });
    }

    [Fact]
    public void StackFreeFailureAttributesOnlyMemberReachingClass()
    {
        WithRepository(repo =>
        {
            var (main, members) = CommitMembers(repo, ReachMemberPaths);
            var path = RedTrx(repo, "balanced-2-rerun", OwnedIdentity, "");
            var result = MergeTrainPartialStackFrameAttribution.TryAttribute(Receipt(main, members, [path]), repo, members);

            Assert.Equal(members[2], result.Member);
            Assert.Equal(OwnedIdentity, Assert.Single(result.Owned));
            Assert.Equal(OwnedIdentity, Assert.Single(result.Reached));
            Assert.Empty(result.Unexplained);
            Assert.Equal("reach", result.RecheckSource);
            var routed = Assert.Single(result.RoutedFailures);
            Assert.Equal(OwnedIdentity, routed.TestName);
            Assert.Contains($"subject=reach:{BalancedClass}:reach", routed.Message);
        }, "_ = new Thrower().Value;");
    }

    [Theory]
    [InlineData("two-members", "_ = new Member1(); _ = new Thrower().Value;", BalancedReach, "", BalancedReach)]
    [InlineData("no-member", "", "", "", "")]
    [InlineData("different-frame-owner", "_ = new Member1();", BalancedReach, "", "")]
    [InlineData("unresolved-member", "_ = new Thrower().Value;", "", null, BalancedReach)]
    public void DeclinesClassReachWithAmbiguityNoOwnerOrConflictingFrame(
        string scenario, string dependencies, string firstReach, string? secondReach, string thirdReach)
    {
        WithRepository(repo =>
        {
            var (main, members) = CommitMembers(repo, ReachMemberPaths);
            if (scenario == "unresolved-member")
                members[1] = members[1] with { LandingPaths = [.. members[1].LandingPaths, "src/Mcg.AgentOrchestrator.Infrastructure/Missing.cs"] };
            var context = Assert.IsType<MergeTrainClassReachAttribution.FailingClassContext>(
                MergeTrainClassReachAttribution.TryReadFailingClassContext(repo, [BalancedClass]));
            Assert.Equal(new[] { firstReach, secondReach, thirdReach }, members.Select(member =>
                MergeTrainClassReachAttribution.EvaluateMember(context, member) is { } evidence
                    ? string.Join(",", evidence) : null));

            var paths = new List<string> { RedTrx(repo, "balanced-2-rerun", OwnedIdentity, "") };
            if (scenario != "no-member")
                paths.Add(RedTrx(repo, "owned-frame", UnqualifiedIdentity, Frame(ReachMemberPaths[2], 3)));
            var result = MergeTrainPartialStackFrameAttribution.TryAttribute(Receipt(main, members, paths.ToArray()), repo, members);

            Assert.Null(result.Member);
            Assert.Empty(result.RoutedFailures);
            if (scenario == "different-frame-owner")
            {
                Assert.Equal(OwnedIdentity, Assert.Single(result.Reached));
                Assert.Equal(new[] { OwnedIdentity, UnqualifiedIdentity }, result.Owned);
            }
            else
            {
                Assert.Equal(OwnedIdentity, Assert.Single(result.Unexplained));
                Assert.Empty(result.Reached);
            }
        }, dependencies);
    }

    [Fact]
    public void ReplayTrain1197e550StackFree_AttributesThirdMemberByClassReach()
    {
        WithTrain(UnselectableOwnedIdentity, UnselectableReuseIdentity, train =>
        {
            Assert.Equal(0, train.PrefixCalls);
            var bisection = Assert.Single(Events(train, "train-bisection-outcome"), record => record.GoalId == train.Goals[2].Id.Value);
            Assert.Contains("prefix-bisection unavailable reason=unselectable-tests", bisection.Detail);
            var ejection = Assert.Single(train.Result.Ejections);
            Assert.Equal(train.Goals[2].Id, ejection.GoalId);
            Assert.Equal(MergeTrainEjectionReason.RedAttributedMember, ejection.Reason);
            var passingReceipt = Assert.IsType<MergeTrainReceipt>(train.Result.Receipt);
            Assert.Equal(MergeTrainGateOutcome.Passed, passingReceipt.Outcome);
            Assert.Equal(train.Goals.Take(2).Select(goal => goal.Id), passingReceipt.Identity.Members.Select(member => member.GoalId));
            Assert.All(train.Goals.Take(2), goal => Assert.Equal(GoalStatus.Verified, goal.Status));
            Assert.Contains("attribution=stack-frame-partial", Assert.Single(Events(train, "train-attribution")).Detail);
            var routed = Assert.Single(MergeTrainPrefixBisection.ReadEjectionFailures(train.FailedReceipt, ejection.Detail)!);
            Assert.Equal(UnselectableOwnedIdentity, routed.TestName);
            Assert.Contains($"subject=reach:{BalancedClass}:reach", routed.Message);
            Assert.DoesNotContain("subject=stack-frame:", routed.Message);
            Assert.Contains("unexplained=" + JsonSerializer.Serialize(new[] { UnselectableReuseIdentity }), routed.Message);
        }, stackFree: true);
    }

    private static void AssertRejections(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Collection(document.RootElement.EnumerateArray(),
            item => AssertRejection(item, UnselectableOwnedIdentity, "not fully qualified"),
            item => AssertRejection(item, UnqualifiedIdentity, "not fully qualified"));
    }

    private static void AssertRejection(JsonElement entry, string identity, string reason)
    {
        Assert.Equal(identity, entry.GetProperty("identity").GetString());
        Assert.Equal(reason, entry.GetProperty("reason").GetString());
    }

    private static void WithTrain(string owned, string unexplained, Action<Train> assert, bool stackFree = false)
    {
        WithRepository(repo =>
        {
            var kernel = new AgentOrchestratorKernel();
            var goals = (stackFree ? ReachMemberPaths : MemberPaths).Select((path, index) =>
            {
                var goal = CreateCompletedGoal(kernel, $"Partial frame member {index + 1}", repo);
                kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective,
                    ["The full acceptance gate passes"], VerificationClass.TestVerifiable, [], [])
                { AcceptanceGateOwnedAcceptanceCriteria = ["The full acceptance gate passes"] });
                CreateWorktreeCandidate(repo, goal.Id, path, MemberSource(index));
                return goal;
            }).ToArray();
            var paths = new[]
            {
                RedTrx(repo, "balanced-2-rerun", owned, stackFree ? "" : Frame(ThrowPath, 3)),
                RedTrx(repo, "balanced-3", unexplained, stackFree ? "" : Frame(UnchangedPath, 1))
            };
            var verifier = new SequenceAcceptanceVerifier(
            [
                new(false, false, 1, "train failed",
                    Checks: [new AcceptanceCheckResult("train", false, 1, "train failed")], TestResultPaths: paths),
                new(true, false, 0, null, Checks: [new AcceptanceCheckResult("remainder", true, 0, null)],
                    TestResultPaths: [WritePassingTrx(repo, "pass.trx")])
            ]);
            var workspace = OrchestratorWorkspace.ForDirectory(repo);
            var calls = 0;
            var driver = new ConductorDriver(kernel, workspace, verifier, AgentCatalog.Default().Agents,
                WorkerProfileCatalog.Default(), cleanupHooks: CreateIsolatedCleanupContext(repo).Hooks)
            {
                MergeTrainBisectionRunner = (_, _, _, _) => { calls++; return null; },
                MergeTrainMemberRunner = (_, _, _, _) => null
            };
            var selection = ProjectTrainSelection(driver, goals);
            Assert.Equal(goals.Select(goal => goal.Id), selection.Members.Select(member => member.GoalId));
            var result = driver.RunMergeTrain(selection, goals, ConductorAutonomyPolicy.Permissive, gateOnly: true);
            var store = Assert.IsType<MergeTrainAcceptanceStore>(driver.MergeTrainReceiptStore);
            var red = Assert.Single(store.ReadReceiptsSince(DateTimeOffset.MinValue),
                receipt => receipt.Outcome == MergeTrainGateOutcome.Failed);
            assert(new(workspace, store, red, goals.Select(goal => kernel.GetGoal(goal.Id)).ToArray(), result, verifier, calls));
            AssertNoMergeTrainWorkspaces(repo);
        }, stackFree ? "_ = new Thrower().Value;" : null);
    }

    private static void WithRepository(Action<string> use, string? reachDependencies = null)
    {
        var repo = CreateReducedAcceptanceCohortRepository();
        try
        {
            AddAcceptanceManifest(repo);
            WriteSource(repo, UnchangedPath, UnchangedSource);
            RunGit(repo, "add", UnchangedPath);
            RunGit(repo, "commit", "-m", "Unchanged failure site");
            if (reachDependencies is not null)
            {
                RepositoryTestReachTests.RepositoryFixture.Populate(repo);
                WriteSource(repo, $"{RepositoryTestReachTests.RepositoryFixture.TestDirectory}/{BalancedClass}.cs",
                    $"public class {BalancedClass} {{ [Xunit.Fact] public void {BalancedMethod}() {{ {reachDependencies} }} }}\n");
                RunGit(repo, "add", "src", "tests");
                RunGit(repo, "commit", "-m", "Test class reach fixture");
            }
            use(repo);
        }
        finally { DeleteDirectory(repo); }
    }

    private static (string Main, MergeTrainMemberBinding[] Members) CommitMembers(string repo, string[]? memberPaths = null)
    {
        var main = RunGitOutput(repo, "rev-parse", "HEAD").Trim();
        var members = (memberPaths ?? MemberPaths).Select((path, index) =>
        {
            WriteSource(repo, path, MemberSource(index));
            RunGit(repo, "add", path);
            RunGit(repo, "commit", "-m", $"Fixture member {index + 1}");
            var revision = RunGitOutput(repo, "rev-parse", "HEAD").Trim();
            return new MergeTrainMemberBinding(new GoalId(new string((char)('a' + index), 32)), revision, revision,
                [path], [$"member:{index}"], ChangeRiskTier.Behavior, ConductorTransitionDecision.Auto, "Clean", "NoConflictsDetected", revision);
        }).ToArray();
        return (main, members);
    }

    private static string MemberSource(int index) => index == 2 ? ThrowerSource : $"public class Member{index + 1} {{ }}\n";

    private static MergeTrainReceipt Receipt(string main, MergeTrainMemberBinding[] members, string[] paths) =>
        new("red", MergeTrainIdentity.Create(members, main, members[2].RebasedTrainHeadRevision!, "manifest"),
            MergeTrainGateOutcome.Failed, DateTimeOffset.UtcNow, 0, ["train"], 1, paths);

    private static string Frame(string path, int line) => $"   at Fixture.Invoke() in /_/repo/{path}:line {line}";

    private static void WriteSource(string repo, string path, string source)
    {
        var fullPath = Path.Combine(repo, path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, source);
    }

    private static string RedTrx(string repo, string name, string identity, string stack)
    {
        var path = Path.Combine(repo, name + ".trx");
        XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
        new XDocument(new XElement(ns + "TestRun", new XElement(ns + "Results",
            new XElement(ns + "UnitTestResult", new XAttribute("testName", identity), new XAttribute("outcome", "Failed"),
                new XElement(ns + "Output", new XElement(ns + "ErrorInfo",
                    new XElement(ns + "Message", "train failure"), new XElement(ns + "StackTrace", stack))))),
            new XElement(ns + "ResultSummary", new XAttribute("outcome", "Failed"), new XElement(ns + "Counters",
                new XAttribute("total", 1), new XAttribute("executed", 1),
                new XAttribute("passed", 0), new XAttribute("failed", 1))))).Save(path);
        return path;
    }

    private static ConductEventRecord[] Events(Train train, string kind) =>
        File.ReadLines(train.Workspace.ConductEventsLogPath)
            .Select(line => JsonSerializer.Deserialize<ConductEventRecord>(line, new JsonSerializerOptions(JsonSerializerDefaults.Web))!)
            .Where(record => record.EventKind == kind).ToArray();

    private sealed record Train(OrchestratorWorkspace Workspace, MergeTrainAcceptanceStore Store,
        MergeTrainReceipt FailedReceipt, Goal[] Goals, ConductorMergeTrainRunResult Result,
        SequenceAcceptanceVerifier Verifier, int PrefixCalls);
}
