using Xunit;

namespace Mcg.TestAnalyzers.Tests;

public sealed class WallClockBaselineTests
{
    private const string Fixture = """
        using System.Diagnostics;
        using Xunit;
        namespace Fixture;
        class Cases
        {
            void Measure(string value) => Assert.NotNull(value);
            void Measure(int limit) =>
                Assert.True(Stopwatch.StartNew().ElapsedTicks < limit);
        }
        """;

    [Fact]
    public async Task UnbaselinedOccurrenceNamesFileMemberAndLineAndExactEntryPasses()
    {
        var diagnostics = await WallClockFixture.Analyze(Fixture);
        var mismatch = WallClockBaseline.Compare(diagnostics, [], cap: 1);

        Assert.Contains("tests/Fixture/ClockCases.cs:8: MCG0001 Fixture.Cases.Measure(System.Int32)", mismatch);
        Assert.Null(WallClockBaseline.Compare(diagnostics, [Entry()], cap: 1));
    }

    [Fact]
    public async Task LineShiftsAndDuplicateLinkedInputsPassButMovedAndFixedOccurrencesFail()
    {
        var diagnostics = await WallClockFixture.Analyze("\n" + Fixture);
        Assert.Equal(9, Assert.Single(diagnostics).Line);
        Assert.Null(WallClockBaseline.Compare(diagnostics.Concat(diagnostics), [Entry()], cap: 1));

        var moved = await WallClockFixture.Analyze(Fixture.Replace("Measure(int", "MeasureRenamed(int", StringComparison.Ordinal));
        var movedMismatch = WallClockBaseline.Compare(moved, [Entry()], cap: 1);
        Assert.Contains("MeasureRenamed(System.Int32) has 1 occurrence", movedMismatch);
        Assert.Contains("Measure(System.Int32) has 0 occurrence", movedMismatch);

        var fixedDiagnostics = await WallClockFixture.Analyze(
            Fixture.Replace("Stopwatch.StartNew().ElapsedTicks", "1", StringComparison.Ordinal));
        Assert.Contains("Remove the stale count", WallClockBaseline.Compare(fixedDiagnostics, [Entry()], cap: 1));
        Assert.Null(WallClockBaseline.Compare(fixedDiagnostics, [], cap: 0));
    }

    [Fact]
    public async Task ExactCountsAreRequiredAndMatchingCountsCannotExceedTheCap()
    {
        var diagnostics = await WallClockFixture.Analyze(
            Fixture.Replace("=>\n        Assert.True(Stopwatch.StartNew().ElapsedTicks < limit);",
                "{ Assert.True(Stopwatch.StartNew().ElapsedTicks < limit); Assert.True(Stopwatch.StartNew().ElapsedTicks < limit); }",
                StringComparison.Ordinal));
        Assert.Contains("has 2 occurrence(s), baseline has 1", WallClockBaseline.Compare(diagnostics, [Entry()], cap: 2));
        Assert.Contains("The committed cap is 1", WallClockBaseline.Compare(diagnostics, [Entry(2)], cap: 1));
        Assert.Null(WallClockBaseline.Compare(diagnostics, [Entry(2)], cap: 2));
    }

    private static ClockBaselineEntry Entry(int count = 1) =>
        new(WallClockFixture.Path, "Fixture.Cases.Measure(System.Int32)", WallClockAnalyzer.DiagnosticId, count);
}
