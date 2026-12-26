using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: isolated temporary workspaces with fake repository and process seams.
public sealed class AuthorBriefDraftMultipleDocumentTests
{
    private const string Valid = CliAuthorDraftCommandTests.ValidMarkdown;
    private const string Pair = """{"kind":"draft","markdown":"first"} {"kind":"draft","markdown":"second"}""";

    private static string Draft(string markdown) => JsonSerializer.Serialize(new { kind = "draft", markdown });

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void Identical_documents_preserve_markdown(int copies)
    {
        const string markdown = "Résumé {nested} 🚀";
        var output = string.Join("\n\n", Enumerable.Repeat(Draft(markdown), copies));
        var result = AuthorBriefDraftResultParser.Parse(output);
        Assert.NotNull(result);
        Assert.Equal("draft", result.Kind);
        Assert.Equal(markdown, result.Markdown);
    }

    [Theory]
    [InlineData(Pair)]
    [InlineData("""{"kind":"draft","markdown":"one"} { "kind":"draft","markdown":"one"}""")]
    [InlineData("""{"kind":"draft","markdown":"one"} {"kind":"stale","reason":"obsolete","staleKind":"refused","evidenceReferences":["issue"]}""")]
    public void Different_documents_expose_reason(string output)
    {
        Assert.Null(AuthorBriefDraftResultParser.Parse(output, out var reason));
        Assert.Equal("multiple-draft-documents", reason);
    }

    [Theory]
    [InlineData("""{"kind":"draft","markdown":"cut" """)]
    [InlineData("""{"kind":"draft","markdown":"one"} {"kind":""")]
    [InlineData(Pair + " {")]
    [InlineData(Pair + " trailing")]
    [InlineData("Here is the result: " + Pair)]
    [InlineData("{}{}")]
    public void Incomplete_or_invalid_sequence_has_no_reason(string output)
    {
        Assert.Null(AuthorBriefDraftResultParser.Parse(output, out var reason));
        Assert.Null(reason);
    }

    [Fact]
    public void Conflicting_first_round_requests_one_replacement()
    {
        using var fixture = new CliAuthorDraftCommandTests.Fixture();
        var requests = new List<WorkerProcessRunRequest>();
        var outcome = Run(fixture, requests, Pair, Draft(Valid));

        Assert.Equal(2, requests.Count);
        Assert.Contains(requests[0].StandardInput!, requests[1].StandardInput!);
        Assert.Contains("multiple-draft-documents", requests[1].StandardInput!);
        Assert.Contains("exactly one document", requests[1].StandardInput!);
        Assert.Equal("draft", outcome.Kind);
        Assert.Equal(0, outcome.ExitCode);
        Assert.Equal(Valid, File.ReadAllText(outcome.DraftPath!));
        using var receipt = fixture.Receipt();
        Assert.Equal(2, receipt.RootElement.GetProperty("roundCount").GetInt32());
        var rounds = receipt.RootElement.GetProperty("rounds");
        Assert.Equal(2, rounds.GetArrayLength());
        Assert.Equal(1, rounds[0].GetProperty("round").GetInt32());
        Assert.False(rounds[0].GetProperty("checksRun").GetBoolean());
        Assert.Equal("multiple-draft-documents", rounds[0].GetProperty("roundFailure").GetString());
        Assert.Equal(2, rounds[1].GetProperty("round").GetInt32());
        Assert.True(rounds[1].GetProperty("checksRun").GetBoolean());
        Assert.Empty(rounds[1].GetProperty("failedChecks").EnumerateArray());
    }

    [Fact]
    public void Repeated_conflict_saves_second_output_and_stops()
    {
        using var fixture = new CliAuthorDraftCommandTests.Fixture();
        var requests = new List<WorkerProcessRunRequest>();
        var second = Draft("third") + "\n" + Draft("fourth");
        var outcome = Run(fixture, requests, Pair, second);

        Assert.Equal("failed", outcome.Kind);
        Assert.Equal(1, outcome.ExitCode);
        Assert.Equal(2, requests.Count);
        using var receipt = fixture.Receipt();
        var root = receipt.RootElement;
        Assert.Equal(2, root.GetProperty("roundCount").GetInt32());
        Assert.Equal("unparseable", root.GetProperty("rounds")[1].GetProperty("roundFailure").GetString());
        Assert.Equal(second, File.ReadAllText(root.GetProperty("rawOutputPath").GetString()!));
    }

    [Fact]
    public void Truncated_first_response_stops_immediately()
    {
        using var fixture = new CliAuthorDraftCommandTests.Fixture();
        var requests = new List<WorkerProcessRunRequest>();
        var outcome = Run(fixture, requests, Draft(Valid)[..^1]);
        Assert.Equal("failed", outcome.Kind);
        Assert.Single(requests);
    }

    [Fact]
    public void Identical_pair_needs_one_request()
    {
        using var fixture = new CliAuthorDraftCommandTests.Fixture();
        var requests = new List<WorkerProcessRunRequest>();
        var outcome = Run(fixture, requests, Draft(Valid) + "\n\n" + Draft(Valid));
        Assert.Equal("draft", outcome.Kind);
        Assert.Single(requests);
    }

    [Fact]
    public void Correction_preserves_both_check_revisions()
    {
        using var fixture = new CliAuthorDraftCommandTests.Fixture();
        var requests = new List<WorkerProcessRunRequest>();
        var invalid = Draft(Valid.Replace("docs/role-capability-matrix.md:1", "docs/role-capability-matrix.md:101"));
        var outcome = Run(fixture, requests, Pair, invalid, invalid, Draft(Valid));
        Assert.Equal(4, requests.Count);
        Assert.Equal(0, outcome.ExitCode);
        using var receipt = fixture.Receipt();
        Assert.Equal(new[] { 1, 2, 3, 4 }, receipt.RootElement.GetProperty("rounds").EnumerateArray()
            .Select(round => round.GetProperty("round").GetInt32()));
    }

    [Theory]
    [InlineData(Pair)]
    [InlineData("{")]
    public void Unparseable_replacement_preserves_first_conflict(string replacement)
    {
        using var fixture = new CliAuthorDraftCommandTests.Fixture();
        var outcome = Run(fixture, [], Pair, replacement);
        Assert.Equal("failed", outcome.Kind);
        Assert.Equal("multiple-draft-documents", outcome.DraftRejection);
    }

    [Fact]
    public void Valid_replacement_clears_conflict()
    {
        using var fixture = new CliAuthorDraftCommandTests.Fixture();
        var outcome = Run(fixture, [], Pair, Draft(Valid));
        Assert.Equal("draft", outcome.Kind);
        Assert.Null(outcome.DraftRejection);
    }

    [Fact]
    public void Truncated_document_has_no_conflict()
    {
        using var fixture = new CliAuthorDraftCommandTests.Fixture();
        var outcome = Run(fixture, [], Draft(Valid)[..^1]);
        Assert.Equal("failed", outcome.Kind);
        Assert.Null(outcome.DraftRejection);
    }

    private static AuthorBriefDraftOutcome Run(CliAuthorDraftCommandTests.Fixture fixture,
        List<WorkerProcessRunRequest> requests, params string[] responses) =>
        AuthorBriefDraftService.Run(fixture.Item.Id, fixture.Workspace, new((request, _) =>
        {
            requests.Add(request);
            var response = responses[Math.Min(requests.Count - 1, responses.Length - 1)];
            return Task.FromResult(new WorkerProcessRunResult(0, response, ""));
        }, fixture.Repository), fixture.Output, fixture.Error);
}
