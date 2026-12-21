using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: pure runner fixtures and privately owned history files.
public sealed class MergeTrainPrefixBisectionTests
{
    internal const string TestName = "Ns.UnchangedTests.Fails";
    private const string Main = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FourMembersFindThirdWithinThreePrefixesIncludingInteraction(bool interaction)
    {
        var members = Members(4);
        bool Fails(IReadOnlyList<MergeTrainMemberBinding> prefix) => prefix.Contains(members[2]) &&
            (!interaction || prefix.Contains(members[0]));
        if (interaction)
        {
            Assert.False(Fails([members[0]]));
            Assert.False(Fails([members[2]]));
            Assert.True(Fails([members[0], members[2]]));
        }
        var events = new List<MergeTrainPrefixBisection.Run>();
        var result = MergeTrainPrefixBisection.Search(members, Main, [TestName], false, (prefix, main, tests, _) =>
        {
            Assert.Equal(Main, main);
            Assert.Equal(new[] { TestName }, tests);
            Assert.Equal(members.Take(prefix.Count), prefix);
            return Execution(tests, Fails(prefix), prefix.Count);
        }, events.Add, CancellationToken.None);
        Assert.Equal("culprit", result.Outcome);
        Assert.Equal(members[2], result.Member);
        Assert.Equal(new[] { 0, 2, 3 }, events.Select(run => run.PrefixLength));
        Assert.All(events, run => Assert.Equal(1, run.Repetition));
        Assert.Equal(events, result.Runs);
        Assert.False(result.OrdinaryFallback);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void EveryPossibleFirstFailingMemberHasPassingPredecessor(int guilty)
    {
        var members = Members(4);
        var result = MergeTrainPrefixBisection.Search(members, Main, [TestName], false,
            (prefix, _, tests, _) => Execution(tests, prefix.Count > guilty, prefix.Count), _ => { }, CancellationToken.None);
        Assert.Equal(members[guilty], result.Member);
        Assert.Contains(result.Runs, run => run.PrefixLength == guilty && run.Verdict == "passing");
        Assert.InRange(result.Runs.Count, 1, 3);
    }

    [Theory]
    [InlineData("absent", "runner-absent")]
    [InlineData("exception", "runner-failed:IOException")]
    [InlineData("incomplete", "unusable-result:executed-tests-mismatch")]
    [InlineData("skipped", "unusable-result:non-fatal-outcome")]
    [InlineData("no-result", "unusable-result:runner-returned-no-result")]
    [InlineData("unrelated", "unusable-result:failure-outside-selection")]
    [InlineData("widened", "unusable-result:executed-tests-mismatch")]
    public void UnavailableEvidenceNeverNamesMember(string mode, string reason)
    {
        var events = new List<MergeTrainPrefixBisection.Run>();
        var result = MergeTrainPrefixBisection.Search(Members(3), Main, [TestName], false,
            mode == "absent" ? null : (_, _, tests, _) => mode switch
            {
                "exception" => throw new IOException("composition unavailable"),
                "incomplete" => new(new([], []), [], "incomplete"),
                "skipped" => new(new(tests, [new(TestName, "NotExecuted", "skipped", null)]), [], "skip"),
                "no-result" => null,
                "widened" => new(new([.. tests, "Ns.OtherTests.Passes"], []), [], "widened"),
                _ => new(new(tests, [new("Ns.OtherTests.Fails", "Failed", "other", null)]), [], "unrelated")
            }, events.Add, CancellationToken.None);
        Assert.Equal("prefix-bisection unavailable", result.Outcome);
        Assert.Equal(reason, result.Reason);
        Assert.Null(result.Member);
        Assert.Equal(Main, result.Evidence!["mainRevision"]);
        Assert.Equal(mode == "absent" ? 0 : 1, events.Count);
    }

    [Fact]
    public void UnrepresentableSelectionNeverInvokesRunner()
    {
        var result = MergeTrainPrefixBisection.Search(Members(3), Main, ["not a fully qualified identity"], false,
            (_, _, _, _) => throw new Xunit.Sdk.XunitException("runner must not execute"),
            _ => throw new Xunit.Sdk.XunitException("no invocation event"), CancellationToken.None);
        Assert.Equal("unselectable-tests", result.Reason);
        Assert.Null(result.Member);
    }

    [Fact]
    public void QuotedDataCaseSelectsMethodLevelSelectorWithoutDropping()
    {
        var input = MergeTrainPrefixBisection.SelectInput(
            [TestName + "(state: \"reconciled\")", TestName + " (state: \"pending\")", TestName], [], repetitions: 1);

        Assert.Null(input.Unavailable);
        Assert.Equal([TestName], input.Tests);
        Assert.Empty(input.Dropped);
    }

    [Fact]
    public void DataCaseFailureBisectsToCulpritWithoutSelectionMismatch()
    {
        var members = Members(3);
        string[] cases = [TestName + "(state: \"reconciled\")", TestName + "(state: \"pending\")"];
        var observed = new List<MergeTrainPrefixBisection.Run>();
        var result = MergeTrainPrefixBisection.Search(members, Main, [cases[0]], false, (prefix, _, tests, _) =>
        {
            Assert.Equal([TestName], tests);
            return Execution(cases, prefix.Contains(members[1]), prefix.Count);
        }, observed.Add, CancellationToken.None);

        Assert.Equal("culprit", result.Outcome);
        Assert.Equal(members[1], result.Member);
        Assert.Null(result.Reason);
        Assert.Equal(new[] { (0, "passing"), (1, "passing"), (2, "failing") },
            observed.Select(run => (run.PrefixLength, run.Verdict)));
    }

    [Fact]
    public void UnqualifiedDataCaseStaysUnselectableAndNeverInvokesRunner()
    {
        const string identity = "Fails(state: \"reconciled\")";
        var result = MergeTrainPrefixBisection.Search(Members(3), Main, [identity], false,
            (_, _, _, _) => throw new Xunit.Sdk.XunitException("runner must not execute"),
            _ => throw new Xunit.Sdk.XunitException("no invocation event"), CancellationToken.None);

        Assert.Equal("prefix-bisection unavailable", result.Outcome);
        Assert.Equal("unselectable-tests", result.Reason);
        Assert.Empty(result.Runs);
        using var evidence = JsonDocument.Parse(result.Evidence!["unselectable"]);
        var rejected = Assert.Single(evidence.RootElement.EnumerateArray());
        Assert.Equal(identity, rejected.GetProperty("identity").GetString());
        Assert.Equal("not fully qualified", rejected.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FlakeDisagreementAndConsistentSplitStopWithoutAttribution(bool split)
    {
        string[] tests = [TestName, "Ns.OtherTests.Fails"];
        var invocation = 0;
        var result = MergeTrainPrefixBisection.Search(Members(3), Main, tests, true, (_, _, selected, _) =>
        {
            invocation++;
            return new(new(selected, split || invocation == 1 ? [new(TestName, "Failed", "failed", null)] : []),
                [$"run-{invocation}.trx"], $"run-{invocation}");
        }, _ => { }, CancellationToken.None);
        Assert.Equal(split ? "inconclusive-split" : "inconclusive-flake", result.Outcome);
        Assert.True(result.OrdinaryFallback);
        Assert.Null(result.Member);
        Assert.Equal(2, invocation);
        Assert.Contains(TestName, result.Reason);
        Assert.Contains("run-1", result.Reason);
        Assert.Contains("run-2", result.Reason);
    }

    [Fact]
    public void RedMainCannotBeAttributedToAnyMember()
    {
        var result = MergeTrainPrefixBisection.Search(Members(3), Main, [TestName], false,
            (prefix, _, tests, _) => Execution(tests, true, prefix.Count), _ => { }, CancellationToken.None);
        Assert.Equal("main-baseline-red", result.Outcome);
        Assert.True(result.OrdinaryFallback);
        Assert.Null(result.Member);
        Assert.Equal(0, Assert.Single(result.Runs).PrefixLength);
    }

    [Theory]
    [InlineData(false, false, 0, false)]
    [InlineData(false, true, 0, true)]
    [InlineData(true, true, 14, true)]
    [InlineData(true, true, 15, false)]
    [InlineData(false, true, -1, false)]
    public void HistoryFlagsOnlyOtherGoalsWithinTheInclusiveWindow(bool ledger, bool external, int days, bool expected)
    {
        var root = Path.Combine(Path.GetTempPath(), "prefix-history-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var members = Members(3);
            var now = new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);
            var goal = external ? GoalId.New() : members[1].GoalId;
            var census = Path.Combine(root, "census.jsonl");
            if (ledger)
                new AcceptanceLaneFlakeLedger(root).Append(new(goal.Value, "attempt", "Remainder", "tree", "first", [],
                    [TestName], "failed", "rerun", [], [], null, "flake", now.AddDays(-days)));
            else
                File.WriteAllText(census, JsonSerializer.Serialize(new AcceptanceFailingTestIndexRecord(1, "gate-failure",
                    goal.Value, now.AddDays(-days), TestIdentity: TestName, InsideChangedPaths: false),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)) + "\n");
            var history = new CrossGoalTestFailureHistory(census, root, () => []);
            Assert.Equal(expected, MergeTrainPrefixBisection.HasExternalHistory(history, members, [TestName], now));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void CancellationPropagates()
    {
        var events = new List<MergeTrainPrefixBisection.Run>();
        Assert.Throws<OperationCanceledException>(() => MergeTrainPrefixBisection.Search(Members(3), Main,
            [TestName], false, (_, _, _, _) => throw new OperationCanceledException(), events.Add, CancellationToken.None));
        Assert.Equal("cancelled", Assert.Single(events).Verdict);
    }

    [Theory]
    [InlineData("selection-unrepresentable", "selections", "selected-identity")]
    [InlineData("partition-tree-mismatch-before-run", "expectedTree", "expected-tree")]
    [InlineData("focused-run-not-executed", "interpretation", "SelectionRejected")]
    [InlineData("focused-run-inconclusive", "outcomeReason", "CandidateInconclusive")]
    [InlineData("focused-run-apparatus-failure", "outcomeReason", "ApparatusFailure")]
    [InlineData("focused-run-not-run-selections", "notRunSelections", "missing-selection")]
    [InlineData("partition-tree-changed-during-run", "observedTree", "changed-tree")]
    [InlineData("invalid-provenance", "invalidReason", "foreign-assembly")]
    [InlineData("unreadable-execution", "provenance", "recorded-provenance")]
    public void TypedRunnerRefusalsSurviveOutcomePersistence(string reason, string evidenceKey, string evidenceValue)
    {
        WithStore((workspace, fixture, store) =>
        {
            var receipt = fixture.Receipt;
            var result = MergeTrainBisectionAttempts.Run(receipt, fixture.Members, workspace, [], (_, _, _, _) =>
                new(null, ["prefix-artifact.trx"], "refused-prefix-run",
                    new(reason, new Dictionary<string, string> { [evidenceKey] = evidenceValue })),
                receipt.CompletedAt, CancellationToken.None);
            var saved = MergeTrainAttributionTransitions.Decode<MergeTrainPrefixBisection.Result>(
                Assert.IsType<string>(store.ReadBisectionOutcome(receipt.ReceiptId, receipt.Identity.Value)));
            Assert.Equal("prefix-bisection unavailable", saved.Outcome);
            Assert.Equal(reason, saved.Reason);
            Assert.Equal(reason, result.Reason);
            Assert.Null(saved.Member);
            Assert.Equal(evidenceValue, saved.Evidence![evidenceKey]);
            Assert.Equal("refused-prefix-run", saved.Evidence["runId"]);
            Assert.Equal("prefix-artifact.trx", saved.Evidence["trx"]);
            Assert.Equal("0", saved.Evidence["prefix"]);
            Assert.Equal(receipt.ReceiptId, saved.Evidence["receipt"]);
            Assert.Equal(receipt.Identity.ObservedMainRevision, saved.Evidence["mainRevision"]);
        });
    }

    [Fact]
    public void CulpritRoutesOriginalDataCaseRowsAndListsTheirTrxPaths()
    {
        var firstCase = TestName + "(state: \"pending\")";
        var secondCase = TestName + " (state: \"reconciled\")";
        WithStore((workspace, fixture, store) =>
        {
            var first = fixture.WriteTrx((firstCase, "Failed"), ("Unqualified(x: 1)", "Failed"));
            var second = fixture.WriteTrx((secondCase, "Failed"));
            var receipt = store.SaveGateReceipt(fixture.Receipt with { GateTestResultPaths = [first, second] });
            var input = MergeTrainBisectionAttempts.SelectFinalInput(receipt, []);

            Assert.Null(input.Unavailable);
            Assert.Equal([TestName], input.Tests);
            Assert.Equal(2, receipt.GateTestResultPaths.Count);
            Assert.Equal(receipt.GateTestResultPaths.Order(StringComparer.Ordinal), input.TrxPaths!.Order(StringComparer.Ordinal));

            var result = MergeTrainBisectionAttempts.Run(receipt, fixture.Members, workspace, [], (prefix, _, tests, _) =>
            {
                Assert.Equal([TestName], tests);
                return Execution([firstCase, secondCase], prefix.Contains(fixture.Members[1]), prefix.Count);
            }, receipt.CompletedAt, CancellationToken.None);

            Assert.Equal("culprit", result.Outcome);
            var expectedMember = fixture.Members[1];
            var actualMember = Assert.IsType<MergeTrainMemberBinding>(result.Member);
            Assert.Equal(expectedMember.GoalId, actualMember.GoalId);
            Assert.Equal(expectedMember.BranchRevision, actualMember.BranchRevision);
            Assert.Equal(expectedMember.CandidateRevision, actualMember.CandidateRevision);
            Assert.Equal(new[] { firstCase, secondCase }.Order(StringComparer.Ordinal),
                result.RoutedFailures(receipt).Select(failure => failure.TestName!).Order(StringComparer.Ordinal));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PrefixZeroUsesRetainedFinalRunsAndDropsOnlyUnselectableIdentities(bool finalRunStillFails)
    {
        const string dataCase = "Cases(x: 1)";
        const string remaining = "Ns.OtherLane.Fails";
        WithStore((workspace, fixture, store) =>
        {
            var first = fixture.WriteTrx((dataCase, "Failed"));
            var rerun = fixture.WriteTrx((dataCase, finalRunStillFails ? "Failed" : "Passed"));
            var other = fixture.WriteTrx((remaining, "Failed"));
            var verifierAttempt = $"fixture-verifier-{Guid.NewGuid():N}";
            var rerunCoverage = new MergeTrainFailedCheckEvidence("rerun-lane", true,
                [AcceptanceTrxTestIdentityResolver.NormalizeSelector(dataCase)]);
            var otherCoverage = new MergeTrainFailedCheckEvidence("other-lane", true, [remaining]);
            var receipt = store.SaveGateReceipt(fixture.Receipt with
            {
                GateTestResultPaths = [rerun, other, first],
                FailedChecks = finalRunStillFails ? ["rerun-lane", "other-lane"] : ["other-lane"],
                FailedCheckEvidence = finalRunStillFails ? [rerunCoverage, otherCoverage] : [otherCoverage],
                GateLanePlanPath = Path.Combine(workspace.OrchestratorDirectory, verifierAttempt + AcceptanceGateLanePlan.ArtifactSuffix)
            });
            Assert.DoesNotContain(first, receipt.GateTestResultPaths);
            Assert.DoesNotContain(rerun, receipt.GateTestResultPaths);
            var droppedSource = finalRunStillFails ? rerun : first;
            var retainedDroppedPath = Assert.Single(receipt.GateTestResultPaths,
                path => Path.GetFileName(path).EndsWith("-" + Path.GetFileName(droppedSource), StringComparison.Ordinal));
            Assert.NotNull(MergeTrainRedAttribution.ReadConfirmedIdentities(receipt));
            new AcceptanceLaneFlakeLedger(workspace.ExecutionDirectory).Append(new(
                fixture.Members[0].GoalId.Value, verifierAttempt, "rerun-lane", receipt.Identity.TrainTreeRevision,
                "first", [first], [dataCase], "failing-trx", "final", [rerun], finalRunStillFails ? [dataCase] : [],
                finalRunStillFails ? "failing-trx" : null,
                finalRunStillFails ? AcceptanceLaneRerunEvidence.ConfirmedFailure : AcceptanceLaneRerunEvidence.Flake,
                receipt.CompletedAt));
            var calls = new List<int>();
            var result = MergeTrainBisectionAttempts.Run(receipt, fixture.Members, workspace, [], (prefix, _, tests, _) =>
            {
                calls.Add(prefix.Count);
                Assert.Equal([remaining], tests);
                return Execution(tests, fails: false, prefix.Count);
            }, receipt.CompletedAt, CancellationToken.None);
            Assert.NotEmpty(calls);
            Assert.Equal(0, calls[0]);
            Assert.Equal("culprit", result.Outcome);
            var saved = MergeTrainAttributionTransitions.Decode<MergeTrainPrefixBisection.Result>(
                Assert.IsType<string>(store.ReadBisectionOutcome(receipt.ReceiptId, receipt.Identity.Value)));
            Assert.Equal([remaining], saved.Input!);
            var dropped = Assert.Single(saved.Dropped!);
            Assert.Equal(dataCase, dropped.Identity);
            Assert.Equal(finalRunStillFails ? "unselectable-identity" : "superseded-by-passing-rerun", dropped.Reason);
            Assert.Equal([retainedDroppedPath], dropped.TrxPaths);
        });
    }

    [Fact]
    public void AmbiguousRetainedRerunArtifactsAreUnavailable()
    {
        WithStore((workspace, fixture, store) =>
        {
            var first = fixture.WriteTrx((TestName, "Failed"));
            var rerunPath = WriteDuplicate("rerun");
            var sameName = WriteDuplicate("other-lane");
            var receipt = store.SaveGateReceipt(fixture.Receipt with { GateTestResultPaths = [first, rerunPath, sameName] });
            var row = new AcceptanceLaneFlakeRow(fixture.Members[0].GoalId.Value, receipt.GateAttemptId!, "train",
                receipt.Identity.TrainTreeRevision, "first", [first], [TestName], "failing-trx", "final", [rerunPath],
                [TestName], "failing-trx", AcceptanceLaneRerunEvidence.ConfirmedFailure, receipt.CompletedAt);

            var input = MergeTrainBisectionAttempts.SelectFinalInput(receipt, [row]);

            Assert.Empty(input.Tests);
            Assert.NotNull(input.Unavailable);
            Assert.Equal("final-run-evidence-inconsistent", input.Unavailable.Reason);
            Assert.Equal("ambiguous-retained-trx", input.Unavailable.Evidence["detail"]);
            foreach (var retained in receipt.GateTestResultPaths.Where(path => path.EndsWith("-shared.trx", StringComparison.Ordinal)))
                Assert.Contains(retained, input.Unavailable.Evidence["trx"]);

            string WriteDuplicate(string directoryName) => MergeTrainFocusedRecheckTests.WriteTrx(
                Directory.CreateDirectory(Path.Combine(workspace.ExecutionDirectory, directoryName)).FullName,
                "shared.trx", [(TestName, "Failed")]);
        });
    }

    [Fact]
    public void MissingFinalArtifactCannotReuseFirstRun()
    {
        WithStore((workspace, fixture, store) =>
        {
            var first = fixture.WriteTrx((TestName, "Failed"));
            var missing = Path.Combine(workspace.ExecutionDirectory, "missing-final.trx");
            var receipt = fixture.Receipt with { GateTestResultPaths = [first, missing] };
            new AcceptanceLaneFlakeLedger(workspace.ExecutionDirectory).Append(new(
                fixture.Members[0].GoalId.Value, receipt.GateAttemptId!, "train", receipt.Identity.TrainTreeRevision,
                "first", [first], [TestName], "failing-trx", "final", [missing], [TestName], "failing-trx",
                AcceptanceLaneRerunEvidence.ConfirmedFailure, receipt.CompletedAt));
            var result = MergeTrainBisectionAttempts.Run(receipt, fixture.Members, workspace, [],
                (_, _, _, _) => throw new Xunit.Sdk.XunitException("missing final evidence invoked runner"),
                receipt.CompletedAt, CancellationToken.None);
            Assert.Equal("prefix-bisection unavailable", result.Outcome);
            Assert.Equal("final-run-evidence-unreadable", result.Reason);
            Assert.Equal(missing, result.Evidence!["trx"]);
            Assert.Null(result.Member);
            Assert.Empty(result.Runs);
            Assert.NotNull(store.ReadBisectionOutcome(receipt.ReceiptId, receipt.Identity.Value));
        });
    }

    internal static void WithStore(Action<OrchestratorWorkspace, MergeTrainMemberRecheckFixture, MergeTrainAcceptanceStore> action)
    {
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            using var fixture = new MergeTrainMemberRecheckFixture();
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            Directory.CreateDirectory(workspace.OrchestratorDirectory);
            action(workspace, fixture, new(Path.Combine(workspace.OrchestratorDirectory, "merge-train-acceptance.db")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    internal static MergeTrainMemberBinding[] Members(int count) => Enumerable.Range(1, count).Select(index =>
        new MergeTrainMemberBinding(new GoalId(index.ToString("x8").PadRight(32, '0')), new string((char)('b' + index), 40),
            new string((char)('b' + index), 40), [$"src/Member{index}.cs"], [$"member:{index}"], ChangeRiskTier.Behavior,
            ConductorTransitionDecision.Auto, "Clean", "NoConflictsDetected")).ToArray();

    internal static MergeTrainPrefixBisection.RunResult Execution(IReadOnlyList<string> tests, bool fails, int prefix) =>
        new(new(tests, fails ? tests.Select(test => new AcceptanceTrxFailure(test, "Failed", "confirmed failure", null)).ToArray() : []),
            [$"prefix-{prefix}.trx"], $"prefix-{prefix}");
}
