using System.Diagnostics;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class ReverseDependencyEvidenceCostHistoryAgeBoundTests(ITestOutputHelper output)
{
    [Fact]
    public void Read_matches_the_old_history_and_opens_only_in_window_receipts()
    {
        using var fixture = new ReceiptFixture();
        var oracle = Measure("pre-change", () => PreChangeReverseDependencyEvidenceCostHistory.Read(
            fixture.Root, fixture.StateRoot, ["Selected"], ["src/Widget.cs"], fixture.Root, () => fixture.Now));
        var candidate = Measure("candidate", () => ReverseDependencyEvidenceCostHistory.Read(
            fixture.Root, fixture.StateRoot, ["Selected"], ["src/Widget.cs"], fixture.Root, () => fixture.Now));

        Assert.Null(oracle.History.UnavailableReason);
        Assert.Equal(0.5, oracle.History.FailureRate);
        Assert.Equal(oracle.History, candidate.History);
        Assert.Equal(200, oracle.Attempts.Length);
        Assert.Equal(10, candidate.Attempts.Length);
        Assert.Equal(fixture.AllPaths.Order(StringComparer.Ordinal), oracle.Attempts);
        Assert.Equal(fixture.InWindowPaths.Order(StringComparer.Ordinal), candidate.Attempts);
        var expectedResults = fixture.InWindowPaths.Select(path => path[..^".attempt.json".Length] + ".result.json")
            .Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(expectedResults, oracle.Results);
        Assert.Equal(expectedResults, candidate.Results);
    }

    private (ReverseDependencyEvidenceCostInputs History, string[] Attempts, string[] Results) Measure(
        string label, Func<ReverseDependencyEvidenceCostInputs> read)
    {
        var opens = new List<string>();
        var (history, elapsed) = SelectionFileReadProbe.Observe((_, path, _) => opens.Add(path), () =>
        {
            var started = Stopwatch.GetTimestamp();
            var result = read();
            return (result, Stopwatch.GetElapsedTime(started));
        });
        var attempts = opens.Where(path => path.EndsWith(".attempt.json", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ToArray();
        var results = opens.Where(path => path.EndsWith(".result.json", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ToArray();
        output.WriteLine($"{label} invocations=1 attempt_opens={attempts.Length} result_opens={results.Length} " +
            FormattableString.Invariant($"elapsed_ms={elapsed.TotalMilliseconds:F3}"));
        return (history, attempts, results);
    }

    internal sealed class ReceiptFixture : IDisposable
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
        internal DateTimeOffset Now { get; } = new(2026, 11, 12, 12, 0, 0, TimeSpan.Zero);
        internal DateTimeOffset Bound => Now.AddDays(-14);
        internal string Root { get; } = InfrastructureTestSupport.CreateTempDirectory();
        internal string StateRoot => Path.Combine(Root, "state");
        internal string AttemptsRoot => Path.Combine(StateRoot, "acceptance-gate-attempts");
        internal List<string> AllPaths { get; } = [];
        internal List<string> InWindowPaths { get; } = [];

        internal ReceiptFixture()
        {
            var config = Directory.CreateDirectory(Path.Combine(Root, "config"));
            File.WriteAllText(Path.Combine(config.FullName, "acceptance-manifest.json"), """
                {"engine":{"balancedLanePool":{"historyWindow":1,"defaultClassSecondsWhenNoHistory":3}},
                 "checks":[{"name":"tests","type":"dotnet-test","project":"tests/One.Tests/One.Tests.csproj"}]}
                """);
            var project = Directory.CreateDirectory(Path.Combine(Root, "tests", "One.Tests"));
            File.WriteAllText(Path.Combine(project.FullName, "One.Tests.csproj"), "<Project />");
            File.WriteAllText(Path.Combine(project.FullName, "Selected.cs"),
                "public class Selected { [Fact] public void Works() {} }");

            var goal = Directory.CreateDirectory(Path.Combine(AttemptsRoot, "goal"));
            var deeper = goal.CreateSubdirectory("nested");
            for (var index = 0; index < 200; index++)
            {
                var inWindow = index >= 190;
                var completed = index == 190 ? Bound : inWindow ? Now.AddDays(-1) : Bound.AddDays(-1);
                var stem = Path.Combine((index % 2 == 0 ? goal : deeper).FullName, $"receipt-{index:D3}");
                var metadataPath = stem + ".attempt.json";
                var resultPath = stem + ".result.json";
                var passed = index % 2 == 0;
                var outcome = passed ? ConductorParallelAcceptanceAttemptOutcome.Passed
                    : ConductorParallelAcceptanceAttemptOutcome.Failed;
                var metadata = new ConductorParallelAcceptanceAttempt($"receipt-{index:D3}", "goal", "goal",
                    0, null, null, completed.AddMinutes(-1), completed, 0, outcome,
                    "", "", "", "", resultPath, metadataPath, CompletedAt: completed, Kind: "gate");
                var failure = new AcceptanceCheckResult("tests", false, 1, null,
                    FailingTestAttributions: [new("Selected.Works", AcceptanceTestFailureOrigin.Introduced, "receipt")]);
                var result = new ConductorParallelAcceptanceRunArtifact("accepted", null, null, null, null,
                    new(passed, passed ? [] : [failure]), null, null, null, null);
                File.WriteAllText(metadataPath, JsonSerializer.Serialize(metadata, Json));
                File.WriteAllText(resultPath, JsonSerializer.Serialize(result, Json));
                File.SetLastWriteTimeUtc(metadataPath, completed.UtcDateTime);
                File.SetLastWriteTimeUtc(resultPath, completed.UtcDateTime);
                AllPaths.Add(metadataPath);
                if (inWindow) InWindowPaths.Add(metadataPath);
            }
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
