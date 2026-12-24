using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test owns its project and working directory.
public sealed class PlannerOutputContractProjectRelativeCitationTests : WorkerDispatchTestSupport
{
    [Xunit.Theory]
    [Xunit.InlineData("- In `tests/Consumer/Consumer.csproj:20` change the include to `../Sibling/Planned.cs`.", "tests/Sibling/Planned.cs")]
    [Xunit.InlineData("- In `tests/Consumer/Consumer.csproj:20` change the include to `./Planned.cs`.", "tests/Consumer/Planned.cs")]
    [Xunit.InlineData("- Check `..\\Sibling\\Planned.cs` in `tests/Consumer/Consumer.csproj:20`.", "tests/Sibling/Planned.cs")]
    public void Resolve_AcceptsProjectRelativeCitationMarkedElsewhere(string line, string markedPath)
    {
        var root = CreateProject();
        Xunit.Assert.False(File.Exists(Path.Combine(root, markedPath)));
        Xunit.Assert.False(File.Exists(Path.Combine(root, "Planned.cs")));
        var plan = PlanWithTargets($"{line}\n- `{markedPath}` (new file)");

        var result = PlannerOutputContract.Resolve(plan, string.Empty, root);

        Xunit.Assert.True(result.Succeeded, result.Diagnostic);
    }

    [Xunit.Fact]
    public void Resolve_AcceptsExistingSiblingInclude()
    {
        var root = CreateProject();
        Directory.CreateDirectory(Path.Combine(root, "tests/Sibling"));
        File.WriteAllText(Path.Combine(root, "tests/Sibling/Existing.cs"), "");
        Xunit.Assert.False(File.Exists(Path.Combine(root, "../Sibling/Existing.cs")));
        var plan = PlanWithTargets("- In `tests/Consumer/Consumer.csproj:20` change the include to `../Sibling/Existing.cs`.");

        var result = PlannerOutputContract.Resolve(plan, string.Empty, root);

        Xunit.Assert.True(result.Succeeded, result.Diagnostic);
    }

    [Xunit.Fact]
    public void Resolve_CollectsProjectRelativeMarkerForEarlierRepositoryCitation()
    {
        var root = CreateProject();
        var plan = PlanWithTargets("""
            - Inspect `tests/Sibling/Planned.cs`.
            - In `tests/Consumer/Consumer.csproj:20` include `../Sibling/Planned.cs` (new file).
            """);

        var result = PlannerOutputContract.Resolve(plan, string.Empty, root);

        Xunit.Assert.True(result.Succeeded, result.Diagnostic);
    }

    [Xunit.Theory]
    [Xunit.InlineData("- In `tests/Consumer/Consumer.csproj:20` change the include to `../Sibling/Missing.cs`.")]
    [Xunit.InlineData("- Inspect `tests/Consumer/Consumer.csproj:20`.\n- Check `../Sibling/Missing.cs`.\n- `tests/Sibling/Missing.cs` (new file)")]
    public void Resolve_RejectsMissingIncludeWithoutMatchingMarker(string targets)
    {
        var root = CreateProject();
        var result = PlannerOutputContract.Resolve(PlanWithTargets(targets), string.Empty, root);

        Xunit.Assert.False(result.Succeeded);
        Xunit.Assert.Contains(
            "target citation '../Sibling/Missing.cs' does not exist and is not marked as a new file",
            result.Diagnostic, StringComparison.Ordinal);
    }

    private static string CreateProject()
    {
        var root = CreateTempDirectory();
        Directory.CreateDirectory(Path.Combine(root, "tests/Consumer"));
        File.WriteAllText(Path.Combine(root, "tests/Consumer/Consumer.csproj"), "<Project />");
        return root;
    }

    private static string PlanWithTargets(string targets)
    {
        var plan = PlannerContractPlanFixture().ReplaceLineEndings("\n");
        const string heading = "## Target seams and symbols";
        var start = plan.IndexOf(heading, StringComparison.Ordinal) + heading.Length;
        var end = plan.IndexOf("\n## ", start, StringComparison.Ordinal);
        return plan[..start] + "\n\nValidate project includes.\n" + targets + "\n" + plan[end..];
    }
}
