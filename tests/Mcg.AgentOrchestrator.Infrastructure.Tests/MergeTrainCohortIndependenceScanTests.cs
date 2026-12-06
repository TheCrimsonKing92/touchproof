using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: reads the candidate source tree and writes only to per-test output.
public sealed class MergeTrainCohortIndependenceScanTests(ITestOutputHelper output)
{
    private const string OrchestrationDirectory = "src/Mcg.AgentOrchestrator.App/Orchestration";

    private static readonly string[] TrainFiles =
    [
        "LandingExecutor.MergeTrains.cs",
        "ConductorDriver.MergeTrains.cs",
        "ConductorMergeTrains.cs",
        "ConductorDriver.MergeTrainImplication.cs",
        "PassedMergeTrainReceiptAdmission.cs",
        "PassedMergeTrainReceiptSelector.cs",
        "MergeTrainUnattributedFailureSuppression.cs"
    ];

    private static readonly Regex ForbiddenIdentifiers = new(
        @"\b(AcceptanceCohortLandingOutcome|AcceptanceCohortLandingResult|AcceptanceCohortCoverage|BoundCohortDetail|ConductorAcceptanceCohortSelector)\b");

    [Fact]
    public void Train_sources_do_not_use_forbidden_cohort_identifiers()
    {
        var root = VerifiedRepositoryRoot.Find();
        var violations = new List<string>();
        foreach (var file in TrainFiles)
        {
            var relativePath = $"{OrchestrationDirectory}/{file}";
            var path = Path.Combine(root, relativePath);
            Assert.True(File.Exists(path), $"Missing train source file: {relativePath}");
            violations.AddRange(Scan(relativePath, File.ReadAllText(path)));
        }

        var report = string.Join(Environment.NewLine, violations);
        Assert.True(report is "", report);
    }

    [Fact]
    public void Scan_reports_forbidden_identifiers_with_source_locations()
    {
        const string sample = """
            var fingerprint = ConductorAcceptanceCohortSelector.PairFingerprint(a, b);
            AcceptanceCohortLandingResult result;
            var detail = BoundCohortDetailForReport(result);
            """;

        var report = Scan("negative-control.cs", sample);
        output.WriteLine(string.Join(Environment.NewLine, report));
        Assert.Equal(
            [
                "negative-control.cs:1: ConductorAcceptanceCohortSelector",
                "negative-control.cs:2: AcceptanceCohortLandingResult"
            ],
            report);
    }

    private static IReadOnlyList<string> Scan(string label, string text)
    {
        using var reader = new StringReader(text);
        var violations = new List<string>();
        for (var lineNumber = 1; reader.ReadLine() is { } line; lineNumber++)
        {
            foreach (Match match in ForbiddenIdentifiers.Matches(line))
            {
                violations.Add($"{label}:{lineNumber}: {match.Value}");
            }
        }

        return violations;
    }
}
