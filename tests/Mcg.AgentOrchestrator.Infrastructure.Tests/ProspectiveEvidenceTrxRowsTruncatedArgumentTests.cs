using Mcg.AgentOrchestrator.App.Orchestration;
using Xunit;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: rows are local and the TRX fixture owns a unique temporary root.
public sealed class ProspectiveEvidenceTrxRowsTruncatedArgumentTests
{
    private const string ShortClass = "TruncationSampleTests";
    private const string FullClass = "Mcg.Sample." + ShortClass;
    private const string Method = "Check";
    private const string IncidentValue = "ConductorDriverTestsFindingEvidenceApparatusFailure";
    private const string Ellipsis = "\u00B7\u00B7\u00B7";

    [Theory]
    [InlineData(IncidentValue)]
    [InlineData(IncidentValue + "WithAnAdditionalSuffixPastTheLimit")]
    public void Match_FullArgumentFindsTruncatedRow(string value)
    {
        var row = CreateRow(Arguments(value[..50], Ellipsis));

        Assert.Same(row, Assert.Single(ProspectiveEvidenceTrxRows.Match(
            $"{FullClass}.{Method}{Arguments(value)}", [row])));
        Assert.Same(row, Assert.Single(ProspectiveEvidenceTrxRows.Match(
            $"{ShortClass}.{Method}{Arguments(value)}", [row])));
    }

    [Fact]
    public void Match_OnlySelectsRowWhoseFirstFiftyCharactersAgree()
    {
        var row = CreateRow(Arguments(IncidentValue[..50], Ellipsis));
        var mismatchedValue = IncidentValue[..10] + "!" + IncidentValue[11..];

        Assert.Same(row, Assert.Single(ProspectiveEvidenceTrxRows.Match(
            $"{ShortClass}.{Method}{Arguments(IncidentValue)}", [row])));
        Assert.Empty(ProspectiveEvidenceTrxRows.Match(
            $"{ShortClass}.{Method}{Arguments(mismatchedValue)}", [row]));
    }

    [Fact]
    public void Match_ExactlyFiftyCharactersSelectsOnlyUntruncatedRow()
    {
        var value = IncidentValue[..50];
        var exactRow = CreateRow(Arguments(value));
        var truncatedRow = CreateRow(Arguments(value, Ellipsis));

        Assert.Same(exactRow, Assert.Single(ProspectiveEvidenceTrxRows.Match(
            $"{ShortClass}.{Method}{Arguments(value)}", [truncatedRow, exactRow])));
    }

    [Fact]
    public void Match_MethodSelectorReturnsAllRowsInOrder()
    {
        ProspectiveEvidenceTrxRows.Row[] rows =
        [
            CreateRow(Arguments(IncidentValue[..50], Ellipsis)),
            CreateRow(Arguments(IncidentValue[..50])),
            CreateRow(Arguments("short"))
        ];

        Assert.Equal(rows, ProspectiveEvidenceTrxRows.Match($"{ShortClass}.{Method}", rows));
    }

    [Fact]
    public void Match_TruncatesMultipleLiteralsAndPreservesUnterminatedSuffix()
    {
        var valueWithEscapedQuote = "escaped\\\"" + IncidentValue;
        var valueWithEscapedBackslash = IncidentValue + "\\\\";
        var unfinished = $"tail: \"{IncidentValue}";
        var selector = $"{ShortClass}.{Method}(a: \"{valueWithEscapedQuote}\", b: \"short\", " +
            $"c: \"{valueWithEscapedBackslash}\", {unfinished}";
        var row = CreateRow($"(a: \"{valueWithEscapedQuote[..50]}\"{Ellipsis}, b: \"short\", " +
            $"c: \"{valueWithEscapedBackslash[..50]}\"{Ellipsis}, {unfinished}");

        Assert.Same(row, Assert.Single(ProspectiveEvidenceTrxRows.Match(selector, [row])));
    }

    [Fact]
    public void Evaluate_TruncatedTrxRowSatisfiesAndPreservesFullSelector()
    {
        using var fixture = new ProspectiveEvidenceGateFixture();
        var path = GroupedGateTrxSamples.Write(fixture.Root, "truncated.trx",
            new GroupedGateTrxSamples.Row("t1", FullClass, Method,
                $"{FullClass}.{Method}{Arguments(IncidentValue[..50], Ellipsis)}", "Passed"));
        var selector = $"{FullClass}.{Method}{Arguments(IncidentValue)}";

        var evidence = Assert.Single(GroupedGateReceiptTrxEvidence.Evaluate([selector], [path], fixture.Root));

        Assert.True(evidence.Satisfied);
        Assert.Equal(1, evidence.Passed);
        Assert.Equal(0, evidence.Failed);
        Assert.Equal(selector, evidence.Selector);
        Assert.Equal(selector, evidence.ReportedEntry);
        Assert.Null(evidence.AmbiguousClassNames);
    }

    private static ProspectiveEvidenceTrxRows.Row CreateRow(string arguments) =>
        new($"{FullClass}.{Method}{arguments}", $"{ShortClass}.{Method}{arguments}",
            FullClass, "Passed", "direct.trx");

    private static string Arguments(string value, string suffix = "") => $"(className: \"{value}\"{suffix})";
}
