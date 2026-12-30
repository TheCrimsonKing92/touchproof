using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each case owns a unique temporary directory.
public sealed class TrxDurationOutcomeRoutingTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();

    [Theory]
    [InlineData("Passed", 2, true, false)]
    [InlineData("PASSED", 2, true, false)]
    [InlineData("passed", 2, true, false)]
    [InlineData("NotExecuted", 1, false, true)]
    [InlineData("NOTEXECUTED", 1, false, true)]
    [InlineData("notexecuted", 1, false, true)]
    [InlineData("Skipped", 1, false, true)]
    [InlineData("SKIPPED", 1, false, true)]
    [InlineData("skipped", 1, false, true)]
    // The upstream acceptance completion check rejects padded outcomes before duration routing.
    [InlineData(" Passed ", null, true, false)]
    [InlineData(" NotExecuted ", null, false, true)]
    [InlineData(" Skipped ", null, false, true)]
    [InlineData("Failed", null, false, false)]
    [InlineData("Error", null, false, false)]
    [InlineData("Timeout", null, false, false)]
    [InlineData("Aborted", null, false, false)]
    [InlineData("NotRunnable", null, false, false)]
    [InlineData("Inconclusive", null, false, false)]
    [InlineData("Pending", null, false, false)]
    public void RoutesOutcomeByReader(string outcome, int? acceptedClasses, bool passed, bool skippedOnly)
    {
        var path = Path.Combine(_root.FullName, "durations.trx");
        File.WriteAllText(path, $"""
            <TestRun>
              <TestDefinitions>
                <UnitTest id="a"><TestMethod className="Fixture.Anchor" name="Run" /></UnitTest>
                <UnitTest id="b"><TestMethod className="Fixture.Probe" name="Run" /></UnitTest>
              </TestDefinitions>
              <Results>
                <UnitTestResult testId="a" outcome="Passed" duration="00:00:02" />
                <UnitTestResult testId="b" outcome="{outcome}" duration="00:00:03" />
              </Results>
              <ResultSummary outcome="Completed" />
            </TestRun>
            """);

        var durations = AcceptanceClassDurationResultReader.Read([path]);
        if (acceptedClasses is null)
        {
            Assert.Null(durations);
        }
        else
        {
            Assert.NotNull(durations);
            Assert.Equal(acceptedClasses.Value, durations.Count);
            Assert.Equal(2, durations["Fixture.Anchor"]);
            if (passed) Assert.Equal(3, durations["Fixture.Probe"]);
        }

        var snapshot = LaneTestDurationSnapshot.Read([path]);
        Assert.Null(snapshot.UnavailableReason);
        Assert.Equal(2000, snapshot.Tests["Fixture.Anchor.Run"]);
        Assert.Equal(passed, snapshot.Tests.ContainsKey("Fixture.Probe.Run"));
        if (passed) Assert.Equal(3000, snapshot.Tests["Fixture.Probe.Run"]);

        var replay = ImpactReplayTrxDurations.ReadDocument(XDocument.Load(path), [], out var skipped);
        Assert.True(replay.Complete);
        Assert.Contains(replay.Results, row => row.ClassName == "Fixture.Anchor" && row.Seconds == 2);
        if (skippedOnly)
        {
            Assert.Single(replay.Results);
            Assert.Equal("Fixture.Probe", Assert.Single(skipped));
        }
        else
        {
            Assert.Contains(replay.Results, row => row.ClassName == "Fixture.Probe" && row.Seconds == 3);
            Assert.Empty(skipped);
        }
    }

    public void Dispose() => _root.Delete(recursive: true);
}
