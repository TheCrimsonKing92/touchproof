using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

[LiveTreeStructural]
public sealed class DispatchLaunchCallerGuardTests
{
    private const string BatchStartPath = "src/Mcg.AgentOrchestrator.App/Application/GoalDispatchOperationsStart.cs";
    private static readonly Caller[] AllowedCallers =
    [
        new(BatchStartPath, "GoalDispatchOperations", "StartDispatches", "TryStartLatestDispatch"),
        new("src/Mcg.AgentOrchestrator.App/Application/GoalAdvancementOperations.cs",
            "GoalAdvancementOperations", "AdvanceStartRecordedDispatch", "TryStartLatestDispatch"),
        new("src/Mcg.AgentOrchestrator.App/Cli/CliCommandHandlers.Workers.cs",
            "CliCommandHandlers", "LaunchLatestDispatch", "TryStartLatestDispatch"),
        new("src/Mcg.AgentOrchestrator.App/Orchestration/ProgressiveReviewSteeringCoordinator.cs",
            "ProgressiveReviewSteeringCoordinator", ".ctor", "StartLatestDispatch"),
        new("src/Mcg.AgentOrchestrator.Execution/Processes/BackgroundDispatchRunner.cs",
            "BackgroundDispatchRunner", "StartLatestDispatch", "TryStartLatestDispatch")
    ];

    [Fact]
    public void OnlyAllowlistedProductionMembersReferenceLaunchMethods()
    {
        var root = VerifiedRepositoryRoot.Find();
        var tracked = GitCli.RunWithRawUtf8Output(root, "ls-files", "-z", "--", ":(glob)src/**/*.cs");
        Assert.True(tracked.Succeeded && !tracked.DrainTimedOut, tracked.Error);
        var actual = tracked.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(path => !path.Split('/').Any(part => part is "bin" or "obj"))
            .SelectMany(path => FindCallers(path, File.ReadAllText(Path.Combine(root, path))))
            .ToArray();

        Assert.Empty(UnexpectedCallers(actual));
        Assert.Equal(AllowedCallers.OrderBy(caller => caller.Path, StringComparer.Ordinal),
            actual.OrderBy(caller => caller.Path, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("src/Sneaky.cs", "class Sneaky { void Go(BackgroundDispatchRunner r) => r.TryStartLatestDispatch(null!, default, default, \"\"); }")]
    [InlineData(BatchStartPath, "partial class GoalDispatchOperations { void Another(BackgroundDispatchRunner r) => r.StartLatestDispatch(null!, default, default, \"\"); }")]
    [InlineData(BatchStartPath, "partial class GoalDispatchOperations { void Another(BackgroundDispatchRunner r) { var launch = r.StartLatestDispatch; } }")]
    public void RejectsUnlistedCallers(string path, string source)
    {
        Assert.Equal(path, Assert.Single(UnexpectedCallers(FindCallers(path, source))).Path);
    }

    [Fact]
    public void IgnoresDeclarationsCommentsAndStringLiterals()
    {
        const string source = """
            class Example {
                // runner.TryStartLatestDispatch(k, goal, task, logs);
                string StartLatestDispatch() => "runner.StartLatestDispatch(k, goal, task, logs)";
            }
            """;
        Assert.Empty(FindCallers("src/Sneaky.cs", source));
    }

    private static IEnumerable<Caller> UnexpectedCallers(IEnumerable<Caller> callers) =>
        callers.Where(caller => !AllowedCallers.Contains(caller));

    private static IEnumerable<Caller> FindCallers(string path, string source)
    {
        var syntax = CSharpSyntaxTree.ParseText(source).GetRoot();
        foreach (var name in syntax.DescendantNodes().OfType<SimpleNameSyntax>())
        {
            var target = name.Identifier.ValueText;
            if (target is not (nameof(BackgroundDispatchRunner.TryStartLatestDispatch) or nameof(BackgroundDispatchRunner.StartLatestDispatch)))
                continue;

            var type = name.FirstAncestorOrSelf<TypeDeclarationSyntax>()?.Identifier.ValueText ?? "<top-level>";
            var enclosing = name.Ancestors().FirstOrDefault(node => node is MemberDeclarationSyntax or LocalFunctionStatementSyntax);
            var member = enclosing switch
            {
                MethodDeclarationSyntax method => method.Identifier.ValueText,
                ConstructorDeclarationSyntax => ".ctor",
                LocalFunctionStatementSyntax function => function.Identifier.ValueText,
                _ => "<other>"
            };
            yield return new Caller(path, type, member, target);
        }
    }

    private sealed record Caller(string Path, string Type, string Member, string Target);
}
