namespace Mcg.TestAnalyzers.Tests;

internal static class WallClockBaselineCap
{
    internal const string RepositoryPath = "tests/Mcg.TestAnalyzers.Tests/MCG0001-baseline.json";

    // Shrink this cap when the total number of current occurrences goes down.
    internal const int Total = 191;
}
