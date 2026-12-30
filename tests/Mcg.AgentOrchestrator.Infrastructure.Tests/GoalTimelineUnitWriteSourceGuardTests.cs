using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Text.RegularExpressions;

public sealed class GoalTimelineUnitWriteSourceGuardTests
{
    [Theory]
    [InlineData("writer.AppendTimelineEvent(entry);")]
    [InlineData("writer?.AppendTimelineEvent(entry);")]
    [InlineData("_eventWriter.AppendTimelineEvent(progressEvent);")]
    [InlineData("GoalEventsJournal.AddProgressFields(entry, obj);")]
    [InlineData("var forged = new { progressKind = entry.Kind };")]
    [InlineData("GoalEventsJournal.Deliver(directory, entry, id);")]
    [InlineData("GoalEventsJournal.Deliver(workspace.GoalLifecycleEventsDirectory, payload.Event, message.Id);")]
    [InlineData("GoalEventsJournal.Append(path, line);")]
    [InlineData("var other = new GoalTimelineStore(options); other.WriteAsync(db, goal, token);")]
    [InlineData("QueueTimelineAsync(db, batch, acknowledge, token);")]
    [InlineData("new GoalTimelineStore(options).WriteAsync(db, goal, token);")]
    [InlineData("command.CommandText = \"INSERT INTO goal_timeline VALUES (...)\";")]
    [InlineData("obj[\"progressKind\"] = entry.Kind.ToString();")]
    [InlineData("File.AppendAllText(Path.Combine(root, \"goal-events\", id), json);")]
    public void RejectsBypass(string statement)
    {
        Assert.NotEmpty(Violations("Caller.cs", $"class Caller {{ void Run() {{ {statement} }} }}"));
    }

    [Fact]
    public void AllowsInMemoryAppendsAndReaders() =>
        Assert.Empty(Violations("Caller.cs", """class Caller { void Run() { goal.Append(entry); json.TryGetProperty("progressKind", out var kind); } }"""));

    [Fact]
    public void ProductionWritesUseTheSaveBoundary()
    {
        var root = Path.Combine(VerifiedRepositoryRoot.Find(), "src");
        var violations = new List<string>();
        foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.Split('/').Any(part => part is "bin" or "obj")) continue;
            var source = File.ReadAllText(file);
            if (Candidate.IsMatch(source)) violations.AddRange(Violations(relative, source));
        }
        Assert.Empty(violations);
    }

    private static readonly Regex Candidate = new(
        @"AppendTimelineEvent|GoalEventsJournal|GoalTimelineStore|timelineStore|goal_timeline|progressKind|goal-events|QueueTimelineAsync",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static IEnumerable<string> Violations(string path, string source)
    {
        const string persistence = "Mcg.AgentOrchestrator.Execution/Persistence/";
        var root = CSharpSyntaxTree.ParseText(source).GetRoot();
        foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
        {
            var name = method.Identifier.ValueText;
            var body = method.ToString();
            if (!Candidate.IsMatch(body)) continue;
            var isSave = path == persistence + "SqliteOrchestratorStateRepository.cs" && name == "UpsertGoalRowAsync";
            var stores = method.DescendantNodes().OfType<VariableDeclarationSyntax>()
                .Where(declaration => declaration.Type.GetLastToken().ValueText == "GoalTimelineStore" ||
                    declaration.Variables.Any(variable => variable.Initializer?.Value is ObjectCreationExpressionSyntax creation &&
                        creation.Type.GetLastToken().ValueText == "GoalTimelineStore"))
                .SelectMany(declaration => declaration.Variables.Select(variable => variable.Identifier.ValueText))
                .ToHashSet(StringComparer.Ordinal);
            foreach (var call in method.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var target = call.Expression.GetLastToken().ValueText;
                var receiver = (call.Expression as MemberAccessExpressionSyntax)?.Expression;
                // Both receivers are interface-typed. The concrete journal overload must
                // never receive these synchronous notifications.
                var forwardsTimeline = path == "Mcg.AgentOrchestrator.App/Orchestration/CriticalDispatchLifecycleEventGate.cs" &&
                    name is "Release" or "EndHold" or "AppendTimelineEvent" && receiver?.ToString() == "inner" ||
                    path == "Mcg.AgentOrchestrator.Core/Application/AgentOrchestratorKernel.DefaultTasks.cs" &&
                    name == "Append" && call.ToString() == "_eventWriter.AppendTimelineEvent(progressEvent)";
                if (target == "AppendTimelineEvent" && !forwardsTimeline ||
                    target == "Append" && receiver?.GetLastToken().ValueText == "GoalEventsJournal" &&
                        !(path == "Mcg.AgentOrchestrator.Infrastructure/GoalLifecycleEventWriter.cs" && name == "Append") ||
                    target == "AddProgressFields" &&
                        !(path == persistence + "GoalEventsJournal.cs" && name == "Deliver") &&
                        !(path == "Mcg.AgentOrchestrator.Infrastructure/GoalLifecycleEventWriter.cs" && name == "AppendTimelineEvent") ||
                    target is "Deliver" && call.Expression.ToString().Contains("GoalEventsJournal", StringComparison.Ordinal) &&
                        !(path == persistence + "SqliteOrchestratorStateRepository.Timeline.cs" && name == "DrainTimeline") &&
                        !(path == "Mcg.AgentOrchestrator.App/Cli/GoalLifecycleEventOutbox.cs" && name == "AppendForMessage") ||
                    target is "QueueTimelineAsync" && !isSave ||
                    target is "WriteAsync" && !isSave &&
                        (stores.Contains(receiver?.GetLastToken().ValueText ?? "") ||
                         Regex.IsMatch(call.Expression.ToString(), "GoalTimelineStore|timelineStore", RegexOptions.IgnoreCase)) ||
                    target is "AppendAllText" or "WriteAllText" or "AppendAllLines" &&
                        call.ToString().Contains("goal-events", StringComparison.OrdinalIgnoreCase))
                    yield return $"{path} {name} {target}";
            }

            if (method.DescendantNodes().OfType<AnonymousObjectMemberDeclaratorSyntax>().Any(field =>
                    field.NameEquals?.Name.Identifier.ValueText == "progressKind"))
                yield return $"{path} {name} raw progress record";

            foreach (var literal in method.DescendantTokens().Where(token => token.IsKind(SyntaxKind.StringLiteralToken) ||
                         token.IsKind(SyntaxKind.MultiLineRawStringLiteralToken) || token.IsKind(SyntaxKind.InterpolatedStringTextToken)))
            {
                if (Regex.IsMatch(literal.ValueText, @"(?i)\b(?:insert(?:\s+or\s+\w+)?\s+into|replace\s+into|update)\s+[`""\[]?goal_timeline\b") &&
                    !(path == persistence + "GoalTimelineStore.cs" && name is "WriteAsync" or "CreateSchema"))
                    yield return $"{path} {name} timeline SQL";
                if (literal.ValueText == "progressKind" && literal.Parent?.Ancestors().OfType<AssignmentExpressionSyntax>()
                        .Any(assignment => assignment.Left.Span.Contains(literal.Span)) == true &&
                    !(path == persistence + "GoalEventsJournal.cs" && name == "AddProgressFields"))
                    yield return $"{path} {name} progressKind";
            }
        }
    }
}
