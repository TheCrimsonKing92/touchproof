using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

public sealed class AttemptReceiptEnumeratorTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(true, 10)]
    [InlineData(false, 200)]
    public void Enumerate_filters_before_the_consumer_opens_receipts(bool bounded, int expectedCount)
    {
        using var fixture = new ReverseDependencyEvidenceCostHistoryAgeBoundTests.ReceiptFixture();
        DateTimeOffset? bound = bounded ? fixture.Bound.ToOffset(TimeSpan.FromHours(-6)) : null;
        var expected = bounded ? fixture.InWindowPaths : fixture.AllPaths;
        var opens = new List<string>();

        SelectionFileReadProbe.Observe((_, path, _) => opens.Add(path), () =>
        {
            var paths = AttemptReceiptEnumerator.Enumerate(fixture.AttemptsRoot, bound).ToArray();
            Assert.Empty(opens);
            Assert.Equal(expectedCount, paths.Length);
            Assert.Equal(expected.Order(StringComparer.Ordinal), paths.Order(StringComparer.Ordinal));

            foreach (var path in paths)
                SelectionFileReadProbe.ReadAllText(path);
            Assert.Equal(expectedCount, opens.Count);
            Assert.Equal(paths, opens.ToArray());
            output.WriteLine($"bounded={bounded} yielded={paths.Length} attempt_opens={opens.Count} result_opens=0");
            return true;
        });
    }
}
