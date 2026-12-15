using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using static Mcg.AgentOrchestrator.App.Orchestration.MainFullVerificationRerunStatus;

// Parallel-safe: each test owns its fixture's database and TRX file.
public sealed class MainFullVerificationEscapedFailureRecorderTests
{
    private const string Goal = "goal-1";
    private const string Landing = "main-1";
    private const string Main = "0123456789abcdef0123456789abcdef01234567";
    private const string Failure = "Candidate.X.First";
    private const string SecondFailure = "Candidate.X.Second";

    [Fact]
    public async Task RecordAsync_AttributedSkippedClass_RecordsLandingAndFullMainMissId()
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        var ledger = new EscapedFailureLedger(fixture.Events);
        var result = Failed();

        var recorded = await MainFullVerificationEscapedFailureRecorder.RecordAsync(
            ledger, result, Main, [new(1, Goal, Landing, true) { SkippedClasses = ["Candidate.X"] }], fixture.Now);

        Assert.Equal(1, recorded);
        Assert.Equal(1, await ledger.CountAsync(Goal));
        Assert.Equal(0, await ledger.CountAsync("goal-2"));
        Assert.Equal(new EscapedFailureLedger.Entry(Goal, Failure, Landing, $"main-full-verification:{Main}", fixture.Now),
            Assert.Single(await ledger.ReadEntriesAsync(Goal)));
    }

    [Theory]
    [InlineData(true, "Other.Y", Goal, Landing)]
    [InlineData(false, "Candidate.X", Goal, Landing)]
    [InlineData(true, "Candidate.X", Goal, "main-2")]
    [InlineData(true, "Candidate.X", "goal-2", Landing)]
    public async Task RecordAsync_LandingDoesNotEstablishEscape_LeavesLedgerEmpty(
        bool applied, string skippedClass, string goal, string commit)
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        var ledger = new EscapedFailureLedger(fixture.Events);

        var recorded = await MainFullVerificationEscapedFailureRecorder.RecordAsync(
            ledger, Failed(), Main, [new(1, goal, commit, applied) { SkippedClasses = [skippedClass] }], fixture.Now);

        Assert.Equal(0, recorded);
        Assert.Equal(0, await ledger.CountAsync(Goal));
        Assert.Equal(0, await ledger.CountAsync("goal-2"));
    }

    [Theory]
    [InlineData(null, Landing)]
    [InlineData(Goal, null)]
    [InlineData(null, null)]
    [InlineData(" ", Landing)]
    [InlineData(Goal, " ")]
    public async Task RecordAsync_IncompleteAttribution_LeavesLedgerEmpty(string? goal, string? commit)
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        var ledger = new EscapedFailureLedger(fixture.Events);

        var recorded = await MainFullVerificationEscapedFailureRecorder.RecordAsync(
            ledger, new("failed", Failures: [new(Failure, commit, goal)]), Main,
            [new(1, Goal, Landing, true) { SkippedClasses = ["Candidate.X"] }], fixture.Now);

        Assert.Equal(0, recorded);
        Assert.Empty(await fixture.Events.ReadByTypeSinceAsync(EscapedFailureLedger.EventType));
    }

    [Theory]
    [InlineData("incomplete")]
    [InlineData("passed-with-unconfirmed")]
    public async Task RecordAsync_OtherOutcomeWithAttributedFailures_LeavesLedgerEmpty(string outcome)
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        var ledger = new EscapedFailureLedger(fixture.Events);

        var recorded = await MainFullVerificationEscapedFailureRecorder.RecordAsync(
            ledger, Failed() with { Outcome = outcome }, Main,
            [new(1, Goal, Landing, true) { SkippedClasses = ["Candidate.X"] }], fixture.Now);

        Assert.Equal(0, recorded);
        Assert.Equal(0, await ledger.CountAsync(Goal));
    }

    [Fact]
    public async Task RecordAsync_ExistingGateMiss_KeepsOriginalEntry()
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        var ledger = new EscapedFailureLedger(fixture.Events);
        var coordinator = new SelectedExecutionBackstopCoordinator(
            fixture.Store, fixture.Items, fixture.Home, () => fixture.Now, _ => { }, ledger: ledger);
        await coordinator.NoteLandingAsync(Goal, Landing, SelectedExecutionBackstopFixture.Applied, "main-0");
        var detection = await new SelectedExecutionGateMissDetector(coordinator).ObserveAsync("gate-goal",
            GateArm(FindingEvidenceArm.Candidate), GateArm(FindingEvidenceArm.Baseline));
        var miss = Assert.Single(detection.Misses);
        Assert.Equal(1, await ledger.CountAsync(Goal));
        var rangeLandings = (await fixture.Store.ReadAsync())!.RangeLandings;

        var recorded = await MainFullVerificationEscapedFailureRecorder.RecordAsync(
            ledger, Failed(), Main, rangeLandings, fixture.Now);

        Assert.Equal(0, recorded);
        Assert.Equal(1, await ledger.CountAsync(Goal));
        Assert.Equal(miss.Id, Assert.Single(await ledger.ReadEntriesAsync(Goal)).MissId);
    }

    [Fact]
    public async Task ConcludeAndRecord_MixedReruns_RecordsOnlyConfirmedFailure()
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        await fixture.Land(Goal, Landing);
        var ledger = new EscapedFailureLedger(fixture.Events);
        var errors = new List<string>();
        Assert.Equal(0, await ledger.CountAsync(Goal));

        var result = MainFullVerificationRunner.ConcludeAndRecord(
            FailingVerification(fixture, Failure, SecondFailure), Attribute,
            (tests, _) => tests.ToDictionary(test => test,
                test => new MainFullVerificationRerun(test == Failure ? Confirmed : Unconfirmed)), Main,
            fixture.Store, ledger, () => fixture.Now, errors.Add, TestContext.Current.CancellationToken);

        Assert.Equal("failed", result.Outcome);
        Assert.Equal(new MainFullVerificationFailure(Failure, Landing, Goal), Assert.Single(result.Failures!));
        Assert.Equal(SecondFailure, Assert.Single(result.Unconfirmed!));
        Assert.Equal(1, await ledger.CountAsync(Goal));
        Assert.Equal(Failure, Assert.Single(await ledger.ReadEntriesAsync(Goal)).TestIdentity);
        Assert.Empty(errors);
    }

    [Theory]
    [InlineData(true, "incomplete")]
    [InlineData(false, "passed-with-unconfirmed")]
    public async Task ConcludeAndRecord_NoFailedOutcome_LeavesLedgerEmpty(bool unavailable, string outcome)
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        await fixture.Land(Goal, Landing);
        var ledger = new EscapedFailureLedger(fixture.Events);
        var errors = new List<string>();

        var result = MainFullVerificationRunner.ConcludeAndRecord(
            FailingVerification(fixture, Failure), Attribute, (tests, token) => tests.ToDictionary(test => test,
                _ => new MainFullVerificationRerun(unavailable ? Unavailable : Unconfirmed)),
            Main, fixture.Store, ledger, () => fixture.Now, errors.Add, TestContext.Current.CancellationToken);

        Assert.Equal(outcome, result.Outcome);
        Assert.Equal(0, await ledger.CountAsync(Goal));
        Assert.Empty(errors);
    }

    [Fact]
    public async Task RecordEscapedFailures_Success_ReturnsOriginalResult()
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        await fixture.Land(Goal, Landing);
        var ledger = new EscapedFailureLedger(fixture.Events);
        var errors = new List<string>();
        var original = Failed();

        var returned = MainFullVerificationRunner.RecordEscapedFailures(
            original, Main, fixture.Store, ledger, fixture.Now, errors.Add);

        Assert.Same(original, returned);
        Assert.Equal(1, await ledger.CountAsync(Goal));
        Assert.Empty(errors);
    }

    [Fact]
    public async Task ConcludeAndRecord_LedgerWriteFails_PreservesResultAndReportsError()
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        await fixture.Land(Goal, Landing);
        RejectLedgerAppends(fixture.RunEventsPath);
        var ledger = new EscapedFailureLedger(fixture.Events);
        var errors = new List<string>();
        var verification = FailingVerification(fixture, Failure);
        var token = TestContext.Current.CancellationToken;
        var expected = MainFullVerificationRunner.Conclude(verification, Attribute, ConfirmAll, token);

        var actual = MainFullVerificationRunner.ConcludeAndRecord(verification, Attribute, ConfirmAll,
            Main, fixture.Store, ledger, () => fixture.Now, errors.Add, token);

        Assert.Equal(expected.Outcome, actual.Outcome);
        Assert.Equal(expected.Detail, actual.Detail);
        Assert.Equal(expected.FromRunException, actual.FromRunException);
        Assert.Equal(expected.Failures!.ToArray(), actual.Failures!.ToArray());
        Assert.Equal(expected.Unconfirmed!.ToArray(), actual.Unconfirmed!.ToArray());
        AssertRecordingError(Assert.Single(errors));
        Assert.Equal(0, await ledger.CountAsync(Goal));

        errors.Clear();
        Assert.Same(expected, MainFullVerificationRunner.RecordEscapedFailures(
            expected, Main, fixture.Store, ledger, fixture.Now, errors.Add));
        AssertRecordingError(Assert.Single(errors));
    }

    private static IReadOnlyDictionary<string, MainFullVerificationRerun> ConfirmAll(
        IReadOnlyList<string> tests, CancellationToken cancellationToken) =>
        tests.ToDictionary(test => test, _ => new MainFullVerificationRerun(Confirmed));

    private static MainFullVerificationResult Failed() => new("failed", Failures: [new(Failure, Landing, Goal)]);

    private static IReadOnlyList<MainFullVerificationFailure> Attribute(IReadOnlyList<string> tests) =>
        tests.Select(test => new MainFullVerificationFailure(test, Landing, Goal)).ToArray();

    private static FindingEvidenceArmReceipt GateArm(FindingEvidenceArm arm) =>
        new(arm, "gate-sha", FindingEvidenceArmDisposition.Red, Accepted: true, Passed: false,
            Summary: "synthetic gate failure", FailingTestIdentities: [Failure], TestResultPaths: []);

    private static AcceptanceVerificationResult FailingVerification(
        SelectedExecutionBackstopFixture fixture, params string[] tests)
    {
        var path = Path.Combine(fixture.Home, "test-results.trx");
        new XElement("TestRun", new XElement("Results", tests.Select((test, index) =>
            new XElement("UnitTestResult", new XAttribute("testId", index), new XAttribute("testName", test),
                new XAttribute("outcome", "Failed"))))).Save(path);
        return new(false, false, 1, null, Checks: [new("tests", false, 1, null, TestResultPaths: [path])]);
    }

    private static void RejectLedgerAppends(string database)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = database,
            Pooling = false,
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER reject_escaped_failure BEFORE INSERT ON run_events
            WHEN NEW.event_type = 'acceptance.escaped-failure'
            BEGIN
                SELECT RAISE(ABORT, 'controlled escaped failure append error');
            END;
            """;
        command.ExecuteNonQuery();
    }

    private static void AssertRecordingError(string line)
    {
        Assert.StartsWith($"MainFullVerificationEscapedFailureRecordingFailed commit={Main} error=SqliteException:", line);
        Assert.Contains("controlled escaped failure append error", line);
    }
}
