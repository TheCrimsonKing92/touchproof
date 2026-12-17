using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.App.Orchestration.MainFullVerificationRerunStatus;

public sealed class MainFullVerificationConfirmationTests
{
    private const string First = "Example.Tests.First";
    private const string Second = "Example.Tests.Second";
    private const string Third = "Example.Tests.Third";
    private const string Fourth = "Example.Tests.Fourth";
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void EveryDistinctFailureIsRerunInOneBatch()
    {
        string[] names = [Fourth, Second, First, Third];
        MainFullVerificationFailure[] failures = [new(Fourth, "landing", "goal"), new(Second), new(First), new(Third), new(Fourth)];
        var reruns = new List<string[]>();
        var result = MainFullVerificationConfirmation.Confirm(failures, (tests, token) =>
        {
            reruns.Add(tests.ToArray());
            return tests.ToDictionary(test => test, _ => new MainFullVerificationRerun(Confirmed));
        }, CancellationToken.None);

        Assert.Equal(names, Assert.Single(reruns));
        Assert.Equal("failed", result.Outcome);
        Assert.Equal(failures[..4], result.Failures);
    }

    [Fact]
    public void NoFailuresSkipTheRerun()
    {
        var calls = 0;
        var result = MainFullVerificationConfirmation.Confirm([], (_, _) =>
        {
            calls++;
            return new Dictionary<string, MainFullVerificationRerun>();
        }, CancellationToken.None);

        Assert.Equal(0, calls);
        Assert.Equal("passed-with-unconfirmed", result.Outcome);
        Assert.Empty(result.Failures!);
        Assert.Empty(result.Unconfirmed!);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData(null)]
    public async Task UnreadableNewestBackstopSnapshotStillRunsFocusedConfirmation(string? payload)
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace;
        var events = new SqliteRunEventStore(workspace.RunEventStorePath);
        var landings = new SelectedExecutionBackstopStore(events);
        await landings.WriteAsync("landing", new("previous", "current", 1), Now);
        await events.AppendAsync(new(SelectedExecutionBackstopStore.EventType, null, null, null, null, payload, Now));
        var verification = ReadFailures(fixture, First, Second);
        var reruns = new List<string>();

        var result = MainFullVerificationRunner.Conclude(verification,
            tests => MainFullVerificationRunner.Attribute(landings, tests, workspace.ExecutionDirectory, "current", "previous"),
            (tests, token) =>
            {
                reruns.AddRange(tests);
                return tests.ToDictionary(test => test, _ => new MainFullVerificationRerun(Confirmed));
            }, CancellationToken.None);

        Assert.Equal([First, Second], reruns);
        Assert.Equal("failed", result.Outcome);
        Assert.Equal(new[] { new MainFullVerificationFailure(First), new MainFullVerificationFailure(Second) }, result.Failures);
    }

    [Fact]
    public void MixedRerunsPreserveOnlyConfirmedFailuresWithAttribution()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var verification = ReadFailures(fixture, First, Second, Third);
        var result = Conclude(verification, (tests, _) => tests.ToDictionary(test => test,
            test => new MainFullVerificationRerun(test == Second ? Confirmed : Unconfirmed)));

        Assert.Equal("failed", result.Outcome);
        Assert.Equal(new MainFullVerificationFailure(Second, "landing", "goal"), Assert.Single(result.Failures!));
        Assert.Equal([First, Third], result.Unconfirmed);
    }

    [Fact]
    public void AllPassingRerunsProducePassedWithUnconfirmed()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var verification = ReadFailures(fixture, First, Second);
        var result = Conclude(verification, PassAll);

        Assert.Equal("passed-with-unconfirmed", result.Outcome);
        Assert.Empty(result.Failures!);
        Assert.Equal([First, Second], result.Unconfirmed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedCheckWithoutTestIdentityKeepsRunIncompleteAfterRerun(bool rerunFails)
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        const string unnamedCheck = "tests-with-missing-results";
        var absent = Path.Combine(fixture.Workspace.ExecutionDirectory, "absent.trx");
        var verification = ReadFailures(fixture, First);
        verification = verification with
        {
            Checks = [.. verification.Checks!, new(unnamedCheck, false, 1, null, TestResultPaths: [absent])]
        };
        var reruns = new List<string>();

        var result = Conclude(verification, (tests, token) =>
        {
            reruns.AddRange(tests);
            return tests.ToDictionary(test => test, _ => new MainFullVerificationRerun(rerunFails ? Confirmed : Unconfirmed));
        });

        Assert.Equal("incomplete", result.Outcome);
        Assert.Contains(unnamedCheck, result.Detail);
        Assert.Equal([First], reruns);
        Assert.Equal(rerunFails ? Array.Empty<string>() : [First], result.Unconfirmed);
        Assert.Null(result.Failures);
    }

    [Fact]
    public async Task CoordinatorReportsUnconfirmedNamesWithoutPublishingHold()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var (store, items) = Stores(fixture);
        var verification = ReadFailures(fixture, First, Second);
        var lines = new List<string>();
        using var coordinator = new MainFullVerificationCoordinator(store, items, 21600, () => "current",
            (_, _) => new((_, token) => Conclude(verification, PassAll, token)), () => Now, lines.Add);

        Assert.Equal(MainFullVerificationScheduler.Decision.Admit, coordinator.Service(0, () => true));
        // An older failure can still be awaiting publication when the current run completes.
        store.Write("completed", new("older", Now.AddDays(-1), 21600, CompletedAt: Now.AddDays(-1),
            Result: new("failed", Failures: [new(Third)], Unconfirmed: [])), Now.AddDays(-1));
        await Finish(coordinator);

        var result = store.Latest("completed")!.Result!;
        Assert.Equal("passed-with-unconfirmed", result.Outcome);
        Assert.Equal([First, Second], result.Unconfirmed);
        Assert.DoesNotContain(lines, line => line.StartsWith("MAIN_FULL_VERIFICATION_HOLD ", StringComparison.Ordinal));
        Assert.Empty(await items.ListAsync());
        var progress = Assert.Single(lines.Where(line =>
            line.StartsWith("MAIN_FULL_VERIFICATION result=passed-with-unconfirmed ", StringComparison.Ordinal)));
        Assert.Contains(First, progress);
        Assert.Contains(Second, progress);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnavailableRerunMakesRunIncompleteWithoutPublishingHold(bool executionThrows)
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var (store, items) = Stores(fixture);
        var verification = ReadFailures(fixture, First, Second, Third);
        var lines = new List<string>();
        using var coordinator = new MainFullVerificationCoordinator(store, items, 21600, () => "current",
            (_, _) => new((_, token) => Conclude(verification, (tests, _) =>
            {
                if (executionThrows)
                    throw new IOException("Rerun artifacts are unavailable.");
                return new Dictionary<string, MainFullVerificationRerun>
                {
                    [First] = new(Unavailable, "no readable result"),
                    [Second] = new(Confirmed),
                    [Third] = new(Unconfirmed)
                };
            }, token)), () => Now, lines.Add);

        Assert.Equal(MainFullVerificationScheduler.Decision.Admit, coordinator.Service(0, () => true));
        await Finish(coordinator);

        var result = store.Latest("completed")!.Result!;
        Assert.Equal("incomplete", result.Outcome);
        Assert.Equal(executionThrows
            ? $"confirmation-unavailable: {First} (IOException), {Second} (IOException), {Third} (IOException)"
            : $"confirmation-unavailable: {First} (no readable result)", result.Detail);
        Assert.Null(result.Failures);
        Assert.Equal(executionThrows ? Array.Empty<string>() : [Third], result.Unconfirmed);
        Assert.DoesNotContain(lines, line => line.StartsWith("MAIN_FULL_VERIFICATION_HOLD ", StringComparison.Ordinal));
        var item = Assert.Single(await items.ListAsync());
        Assert.Equal(Mcg.AgentOrchestrator.Core.CollaborationItemType.Verify, item.Type);
        Assert.Equal("main-full-verification-incomplete:current", item.CorrelationKey);
    }

    [Fact]
    public async Task PassedWithUnconfirmedIsTheLatestCleanCommitForAttribution()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var (store, items) = Stores(fixture);
        var verification = ReadFailures(fixture, First);
        store.Write("completed", new("older", Now.AddDays(-1), 21600, CompletedAt: Now.AddDays(-1),
            Result: new("passed")), Now.AddDays(-1));
        var tip = "first";
        var now = Now;
        string? attributedFrom = null;
        using var coordinator = new MainFullVerificationCoordinator(store, items, 21600, () => tip,
            (commit, _) => new((lastPassed, token) =>
            {
                if (commit == "first")
                    return Conclude(verification, PassAll, token);
                attributedFrom = lastPassed;
                return new("passed");
            }), () => now, _ => { });

        Assert.Equal(MainFullVerificationScheduler.Decision.Admit, coordinator.Service(0, () => true));
        await Finish(coordinator);
        Assert.Equal("passed-with-unconfirmed", store.Latest("completed")!.Result!.Outcome);
        tip = "second";
        now = now.AddHours(6);
        Assert.Equal(MainFullVerificationScheduler.Decision.Admit, coordinator.Service(0, () => true));
        await Finish(coordinator);

        Assert.Equal("first", attributedFrom);
    }

    [Theory]
    [InlineData(First, "Passed", true, "Unconfirmed")]
    [InlineData(First, "Failed", false, "Confirmed")]
    [InlineData(First, "Skipped", true, "Unavailable")]
    [InlineData(First, "Inconclusive", false, "Unavailable")]
    [InlineData(Second, "Passed", true, "Unavailable")]
    [InlineData(Second, "Failed", false, "Unavailable")]
    public void FocusedEvidenceMustShowTheRequestedTestOutcome(
        string reportedTest, string outcome, bool passed, string expected)
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var result = FocusedResult(fixture, passed, (reportedTest, outcome));
        var confirmation = MainFullVerificationConfirmation.Classify(result, [First]);

        Assert.Equal(expected, confirmation[First].Status.ToString());
    }

    [Fact]
    public void FocusedRunSubmitsOneRequestWithEverySelector()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        using var lease = AcquireFocusedSlot(fixture);
        var workspace = fixture.Workspace;
        var verification = ReadFailures(fixture, First, Second, Third, Fourth);
        var focused = FocusedResult(fixture, true, (First, "Passed"), (Second, "Passed"), (Third, "Passed"), (Fourth, "Passed"));
        var verifier = new RecordingVerifier(_ => focused);

        var results = MainFullVerificationConfirmation.RunFocused(verifier, workspace.ExecutionDirectory, lease,
            workspace, verification.Checks!, [First, Second, Third, Fourth], CancellationToken.None);

        var call = Assert.Single(verifier.FocusedCalls);
        Assert.Equal(new[] { First, Fourth, Second, Third }.Select(test => $"FullyQualifiedName~{test}"),
            call.Request.Split("; "));
        Assert.Equal(4, results.Count);
        Assert.All(results.Values, result => Assert.Equal(Unconfirmed, result.Status));
    }

    [Fact]
    public void ThirteenSelectableFailuresConfirmInTwoBatchesOnTheHeldLease()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        using var lease = AcquireFocusedSlot(fixture);
        var workspace = fixture.Workspace;
        var rows = ConfirmationBatchRows();
        var tests = rows.Select(row => row.Test).ToArray();
        var verification = ReadFailures(fixture, tests);
        var verifier = new RecordingVerifier(request => FocusedBatchResult(fixture, request, rows));
        string[] expectedRequests =
        [
            string.Join("; ", tests[..10].Select(test => $"FullyQualifiedName~{test}")),
            string.Join("; ", tests[10..].Select(test => $"FullyQualifiedName~{test}")),
        ];

        var results = MainFullVerificationConfirmation.RunFocused(verifier, workspace.ExecutionDirectory, lease,
            workspace, verification.Checks!, [.. Enumerable.Reverse(tests), tests[0]], CancellationToken.None);

        Assert.Equal(expectedRequests, verifier.FocusedCalls.Select(call => call.Request));
        Assert.All(verifier.FocusedCalls, call =>
        {
            Assert.Same(lease, call.Lease);
            Assert.True(call.LockHeld);
        });
        Assert.Equal(tests.Length, results.Count);
        Assert.All(rows, row => Assert.Equal(row.Outcome == "Failed" ? Confirmed : Unconfirmed, results[row.Test].Status));
    }

    [Fact]
    public void UnselectableDataCaseIsUnavailableAloneWhileOthersAreConfirmed()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        using var lease = AcquireFocusedSlot(fixture);
        var workspace = fixture.Workspace;
        const string dataCase = First + "(value: 1)";
        string[] tests = [dataCase, Second, Third];
        var verification = ReadFailures(fixture, tests);
        var verifier = new RecordingVerifier(_ => FocusedResult(fixture, false, (Second, "Failed"), (Third, "Passed")));

        var results = MainFullVerificationConfirmation.RunFocused(verifier, workspace.ExecutionDirectory, lease,
            workspace, verification.Checks!, tests, CancellationToken.None);

        Assert.Equal($"FullyQualifiedName~{Second}; FullyQualifiedName~{Third}", Assert.Single(verifier.FocusedCalls).Request);
        Assert.Equal(tests.Length, results.Count);
        Assert.Equal(new MainFullVerificationRerun(Unavailable, "focused selection unavailable"), results[dataCase]);
        Assert.Equal(Confirmed, results[Second].Status);
        Assert.Equal(Unconfirmed, results[Third].Status);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void UnusableBatchMarksOnlyItsOwnIdentitiesUnavailable(int unusableBatchIndex)
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        using var lease = AcquireFocusedSlot(fixture);
        var workspace = fixture.Workspace;
        var rows = ConfirmationBatchRows();
        var tests = rows.Select(row => row.Test).ToArray();
        var verification = ReadFailures(fixture, tests);
        const string detail = "focused-unusable";
        var unusableBatchStart = unusableBatchIndex * 10;
        var verifier = new RecordingVerifier(request =>
            request.StartsWith($"FullyQualifiedName~{tests[unusableBatchStart]}; ", StringComparison.Ordinal)
                ? new(request, true, false, detail, [])
                : FocusedBatchResult(fixture, request, rows));

        var results = MainFullVerificationConfirmation.RunFocused(verifier, workspace.ExecutionDirectory, lease,
            workspace, verification.Checks!, tests, CancellationToken.None);

        Assert.Equal(2, verifier.FocusedCalls.Count);
        Assert.Equal(tests.Length, results.Count);
        Assert.All(tests.Skip(unusableBatchStart).Take(10), test =>
            Assert.Equal(new MainFullVerificationRerun(Unavailable, detail), results[test]));
        var usableRows = unusableBatchIndex == 0 ? rows[10..] : rows[..10];
        Assert.All(usableRows, row =>
            Assert.Equal(row.Outcome == "Failed" ? Confirmed : Unconfirmed, results[row.Test].Status));
    }

    [Fact]
    public void MixedBatchMatchesEachIsolatedTestOutcome()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        string[] tests = [First, Second, Third, Fourth];
        (string Test, string Outcome)[] rows = [(First, "Failed"), (Second, "Passed"), (Third, "Failed"), (Fourth, "Passed")];
        var batch = MainFullVerificationConfirmation.Classify(FocusedResult(fixture, false, rows), tests);

        Assert.Equal(new[] { Confirmed, Unconfirmed, Confirmed, Unconfirmed }, tests.Select(test => batch[test].Status));
        foreach (var (test, outcome) in rows)
        {
            var isolated = MainFullVerificationConfirmation.Classify(
                FocusedResult(fixture, outcome == "Passed", (test, outcome)), [test]);
            Assert.Equal(isolated[test], batch[test]);
        }
    }

    [Theory]
    [InlineData("Passed", "Failed", false, "Confirmed")]
    [InlineData("Failed", "Skipped", false, "Confirmed")]
    [InlineData("Passed", "Skipped", true, "Unavailable")]
    [InlineData("Passed", "Passed", true, "Unconfirmed")]
    public void ClassificationConsidersEveryMatchingRow(string first, string second, bool passed, string expected)
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var result = FocusedResult(fixture, passed, (First, first), (First, second));

        var confirmation = MainFullVerificationConfirmation.Classify(result, [First]);

        Assert.Equal(expected, confirmation[First].Status.ToString());
    }

    [Fact]
    public void UnavailableSelectionPreservesTheDetailForEveryTest()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        using var lease = AcquireFocusedSlot(fixture);
        var workspace = fixture.Workspace;
        var verifier = new RecordingVerifier(_ => throw new InvalidOperationException("Selection should be unavailable."));
        const string firstCase = First + "(value: 1)";
        const string secondCase = Second + "(value: 2)";
        MainFullVerificationFailure[] failures = [new(firstCase), new(secondCase)];

        var result = MainFullVerificationConfirmation.Confirm(failures, (tests, token) =>
            MainFullVerificationConfirmation.RunFocused(verifier, workspace.ExecutionDirectory, lease, workspace,
                [], tests, token), CancellationToken.None);

        Assert.Empty(verifier.FocusedCalls);
        Assert.Equal("incomplete", result.Outcome);
        Assert.Equal($"confirmation-unavailable: {firstCase} (focused selection unavailable), {secondCase} (focused selection unavailable)",
            result.Detail);
        Assert.Null(result.Failures);
        Assert.Empty(result.Unconfirmed!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingDecisiveRowPreservesTheDetailAndMakesTheBatchIncomplete(bool includeUnrelatedRow)
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var focused = includeUnrelatedRow
            ? FocusedResult(fixture, true, (First, "Passed"), (Second + "Extra", "Passed"))
            : FocusedResult(fixture, true, (First, "Passed"));

        var result = MainFullVerificationConfirmation.Confirm([new(First), new(Second)], (tests, _) =>
            MainFullVerificationConfirmation.Classify(focused, tests), CancellationToken.None);

        Assert.Equal("incomplete", result.Outcome);
        Assert.Equal($"confirmation-unavailable: {Second} (focused result lacks a decisive outcome for the test)", result.Detail);
        Assert.Null(result.Failures);
        Assert.Equal([First], result.Unconfirmed);
    }

    [Theory]
    [InlineData(FindingEvidenceOutcomeReason.ApparatusFailure)]
    [InlineData(FindingEvidenceOutcomeReason.CandidateInconclusive)]
    public void UnusableFocusedRunDoesNotConfirmPartialRows(FindingEvidenceOutcomeReason reason)
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var focused = FocusedResult(fixture, false, (First, "Failed")) with { OutcomeReason = reason };
        var results = MainFullVerificationConfirmation.Classify(focused, [First, Second]);

        Assert.Equal(new MainFullVerificationRerun(Unavailable, focused.Summary), results[First]);
        Assert.Equal(new MainFullVerificationRerun(Unavailable, focused.Summary), results[Second]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CancellationPropagatesBeforeOrDuringTheBatch(bool cancelBeforeRerun)
    {
        using var stop = new CancellationTokenSource();
        if (cancelBeforeRerun) stop.Cancel();
        var calls = 0;

        Assert.Throws<OperationCanceledException>(() =>
            MainFullVerificationConfirmation.Confirm([new(First), new(Second)], (tests, token) =>
            {
                calls++;
                stop.Cancel();
                return PassAll(tests, token);
            }, stop.Token));
        Assert.Equal(cancelBeforeRerun ? 0 : 1, calls);
    }

    [Fact]
    public void CancellationExceptionFromTheRerunPropagates()
    {
        var cancelled = new OperationCanceledException();

        Assert.Same(cancelled, Assert.Throws<OperationCanceledException>(() =>
            MainFullVerificationConfirmation.Confirm([new(First)], (_, _) => throw cancelled, CancellationToken.None)));
    }

    private static MainFullVerificationResult Conclude(AcceptanceVerificationResult verification,
        Func<IReadOnlyList<string>, CancellationToken, IReadOnlyDictionary<string, MainFullVerificationRerun>> rerun,
        CancellationToken token = default) =>
        MainFullVerificationRunner.Conclude(verification,
            tests => tests.Select(test => new MainFullVerificationFailure(test, "landing", "goal")).ToArray(), rerun, token);

    private static IReadOnlyDictionary<string, MainFullVerificationRerun> PassAll(
        IReadOnlyList<string> tests, CancellationToken cancellationToken) =>
        tests.ToDictionary(test => test, _ => new MainFullVerificationRerun(Unconfirmed));

    private static DotnetBuildEnvironmentLease AcquireFocusedSlot(ConductorVerbStartTests.Fixture fixture) =>
        DotnetBuildEnvironmentManager.AcquireLeaseExecutionPermit(DotnetBuildEnvironmentManager.CreateStableSlotAttempt(
            0, storageRoot: new(Path.Combine(fixture.Workspace.ExecutionDirectory, "build-storage"))), timeout: TimeSpan.Zero);

    private static AcceptanceVerificationResult ReadFailures(ConductorVerbStartTests.Fixture fixture, params string[] tests) =>
        new(false, false, 1, null, Checks: [new("tests", false, 1, null,
            TestResultPaths: [WriteTrx(fixture, tests.Select(test => (test, "Failed")), "main.trx")])]);

    private static FocusedEvidenceRunResult FocusedResult(ConductorVerbStartTests.Fixture fixture, bool passed,
        params (string Test, string Outcome)[] rows)
    {
        var path = WriteTrx(fixture, rows, "focused.trx");
        return new("request", true, passed, "focused",
            [new("tests", passed, passed ? 0 : 1, null, TestResultPaths: [path], ExecutedTestCount: rows.Length)]);
    }

    private static string WriteTrx(ConductorVerbStartTests.Fixture fixture, IEnumerable<(string Test, string Outcome)> rows,
        string fileName)
    {
        var path = Path.Combine(fixture.Workspace.ExecutionDirectory, fileName);
        new XElement("TestRun", new XElement("Results", rows.Select((row, i) =>
            new XElement("UnitTestResult", new XAttribute("testId", i), new XAttribute("testName", row.Test),
                new XAttribute("outcome", row.Outcome))))).Save(path);
        return path;
    }

    private static (string Test, string Outcome)[] ConfirmationBatchRows() =>
        Enumerable.Range(0, 13).Select(i => ($"Example.Batch.Case{i:D2}", i % 2 == 0 ? "Failed" : "Passed")).ToArray();

    private static FocusedEvidenceRunResult FocusedBatchResult(ConductorVerbStartTests.Fixture fixture, string request,
        (string Test, string Outcome)[] rows)
    {
        var selectors = request.Split("; ");
        var selectedRows = rows.Where(row => selectors.Contains($"FullyQualifiedName~{row.Test}", StringComparer.Ordinal)).ToArray();
        return FocusedResult(fixture, selectedRows.All(row => row.Outcome == "Passed"), selectedRows);
    }

    private static (MainFullVerificationStore Store, CollaborationItemStore Items) Stores(ConductorVerbStartTests.Fixture fixture)
    {
        var workspace = fixture.Workspace;
        _ = new SqliteRunEventStore(workspace.RunEventStorePath);
        return (new(workspace.RunEventStorePath), CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory));
    }

    private static async Task Finish(MainFullVerificationCoordinator coordinator)
    {
        var execution = Assert.IsAssignableFrom<Task>(coordinator.ActiveExecution);
        await execution.WaitAsync(TimeSpan.FromSeconds(30));
        coordinator.Poll();
        coordinator.Poll();
    }

    internal sealed class RecordingVerifier(Func<string, FocusedEvidenceRunResult> focused,
        Func<DotnetBuildEnvironmentLease, AcceptanceVerificationResult>? verify = null) : IGoalAcceptanceVerifier
    {
        internal List<(string Request, DotnetBuildEnvironmentLease? Lease, bool LockHeld)> FocusedCalls { get; } = [];

        public Task<AcceptanceVerificationResult> RunOwnedAsync(string worktreePath, GoalId? goalId,
            IReadOnlyList<string>? changedFiles, int? stableSlotIndex, DotnetBuildEnvironmentLease? stableSlotLease,
            IAcceptanceAttemptExecutionOwner executionOwner) =>
            Task.FromResult((verify ?? throw new InvalidOperationException("Unexpected main verification."))(
                stableSlotLease ?? throw new InvalidOperationException("Expected a reserved main verification slot.")));

        public Task<FocusedEvidenceRunResult> RunFocusedEvidenceOwnedAsync(string worktreePath, GoalId? goalId,
            string request, IAcceptanceFocusedVerificationOwner executionOwner, int? stableSlotIndex = null,
            DotnetBuildEnvironmentLease? stableSlotLease = null, bool runBaselineArm = false)
        {
            FocusedCalls.Add((request, stableSlotLease, stableSlotLease?.IsExecutionLockHeld == true));
            return Task.FromResult(focused(request));
        }
    }
}
