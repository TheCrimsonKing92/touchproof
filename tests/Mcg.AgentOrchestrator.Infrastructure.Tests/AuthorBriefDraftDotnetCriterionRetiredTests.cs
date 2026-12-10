using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class AuthorBriefDraftDotnetCriterionRetiredTests
{
    [Fact]
    public void DotnetDraftPassesAllChecksWithoutADeferredTestsCriterion()
    {
        using var fixture = new CliAuthorDraftCommandTests.Fixture();
        Assert.Equal(Toolchain.Dotnet, GoalIntakeTargetStack.For(fixture.Workspace));
        var markdown = string.Join("\n", CliAuthorDraftCommandTests.ValidMarkdown.ReplaceLineEndings("\n").Split('\n')
            .Where(line => !line.StartsWith("2. The Developer reports", StringComparison.Ordinal)))
            .Replace("3. The reviewer", "2. The reviewer", StringComparison.Ordinal);
        WorkerProcessRunRequest? captured = null;
        var seams = new AuthorBriefDraftSeams((request, _) =>
        {
            Assert.Null(captured);
            captured = request;
            return Task.FromResult(new WorkerProcessRunResult(0, JsonSerializer.Serialize(new { kind = "draft", markdown }), ""));
        }, fixture.Repository);

        var result = AuthorBriefDraftService.Run(fixture.Item.Id[..8], fixture.Workspace, seams,
            fixture.Output, fixture.Error);

        var prompt = Assert.IsType<WorkerProcessRunRequest>(captured).StandardInput!;
        Assert.DoesNotContain("tests: deferred - ", prompt);
        Assert.DoesNotContain("every test class it touched or added", prompt);
        var saved = Assert.Single(Directory.GetFiles(fixture.Drafts, "*.md"));
        Assert.DoesNotContain("tests: deferred", File.ReadAllText(saved));
        Assert.Equal(0, result.ExitCode);
        Assert.True(Assert.Single(result.Checks, check => check.Name == "developer-deferred-criterion").Passed);
        Assert.All(result.Checks, check => Assert.True(check.Passed, check.Detail));
        Assert.Empty(fixture.Error.ToString());
    }
}
