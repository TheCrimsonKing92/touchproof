using System.Text;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Provenance = Mcg.AgentOrchestrator.App.Orchestration.PreTesterChangedFileGuardClasses.Provenance;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class PreTesterStructuralEditTriggers
{
    private const string InfrastructureTests = DeclaredTestProjectCatalog.InfrastructureRoot;
    private const string CoreSources = "src/Mcg.AgentOrchestrator.Core/";
    private const string GuidanceGuard = "GuidanceTextBudgetTests";
    private const string GuidanceGuardSource = DeclaredTestProjectCatalog.CoreRoot + GuidanceGuard + ".cs";
    // Keep the SQL marker split because the inventory scans source files for the literal statement.
    private const string SchemaStatement = "CREATE TABLE" + " IF NOT EXISTS";
    private static readonly HashSet<string> ExcludedSourceDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", ".scratch", ".orchestrator-prototype", "TestResults", "playwright-report"
    };

    private sealed record Trigger(string Class, Func<string, string, string, bool> Matches);

    private static readonly Trigger[] Triggers =
    [
        // StoreSchemaRegistryTests inventories every source file containing the statement.
        new("StoreSchemaRegistryTests", (path, before, after) =>
            IsInventorySource(path) && ContainsMarker(before, after, SchemaStatement)),
        // ConductorBatchLoopTestsStepLedger observes the ledger and its callers.
        new("ConductorBatchLoopTestsStepLedger", (path, before, after) =>
            IsCSharpSource(path) && ContainsMarker(before, after, nameof(ConductorTickStepLedger))),
        // EnvMutationLaneAuditGuardTestsForLaneA reads its citation and audit-row sources.
        new("EnvMutationLaneAuditGuardTestsForLaneA", Paths(
            InfrastructureTests + "WorkerDispatchTests.cs",
            InfrastructureTests + "InfrastructureTestSupport.cs",
            InfrastructureTests + "WorkerDispatchTestsWorkerResultClassification.cs",
            InfrastructureTests + "WorkerDispatchTestsSubscriptionTerminalContract.cs",
            InfrastructureTests + "WorkerDispatchTestsSubscriptionTerminalContractSubmission.cs"))
    ];

    internal static Provenance[] Select(string worktreePath, string mainRevision, IReadOnlyList<string> editedPaths,
        Action<string>? progress, Func<string, string, IReadOnlyList<string>, IReadOnlyDictionary<string, string>?>? diffReader)
    {
        var sourceEdits = editedPaths.Where(IsInventorySource).ToArray();
        var removed = sourceEdits.Length == 0 ? null :
            (diffReader ?? ReadRemovedText)(worktreePath, mainRevision, sourceEdits);
        if (sourceEdits.Length != 0 && removed is null)
            (progress ?? Console.WriteLine)("PRE_TESTER_GUARD_SELECTED class=none kind=live-tree-structural-edit-degraded");

        var report = progress ?? Console.WriteLine;
        var sourceText = sourceEdits.ToDictionary(path => path, path => ReadText(worktreePath, path, report),
            StringComparer.OrdinalIgnoreCase);
        var guidance = ReadGuidanceInputs(worktreePath, editedPaths, sourceText, removed, report);
        var selected = new List<Provenance>();
        foreach (var path in editedPaths)
        {
            if (guidance.Contains(path))
                selected.Add(new(GuidanceGuard, "live-tree-structural-edit", path));
            var after = sourceText.GetValueOrDefault(path) ?? "";
            var before = removed?.GetValueOrDefault(path) ?? "";
            foreach (var trigger in Triggers)
                if (trigger.Matches(path, before, after))
                    selected.Add(new(trigger.Class, "live-tree-structural-edit", path));
        }
        return selected.ToArray();
    }

    private static HashSet<string> ReadGuidanceInputs(string root, IReadOnlyList<string> editedPaths,
        IReadOnlyDictionary<string, string> editedSource, IReadOnlyDictionary<string, string>? removed, Action<string> report)
    {
        var inputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { GuidanceGuardSource };
        if (editedPaths.Count == 0 || !File.Exists(Path.Combine(root, GuidanceGuardSource))) return inputs;

        // The guard reads literal repository paths and measures text from Core members.
        var guard = ParseSource(ReadText(root, GuidanceGuardSource, report));
        foreach (var call in guard.DescendantNodes().OfType<InvocationExpressionSyntax>())
            if (call.Expression is IdentifierNameSyntax { Identifier.ValueText: "ReadRepositoryFile" } &&
                call.ArgumentList.Arguments.FirstOrDefault()?.Expression is LiteralExpressionSyntax literal &&
                literal.IsKind(SyntaxKind.StringLiteralExpression))
                inputs.Add(PreTesterChangedFileGuardClasses.Normalize(literal.Token.ValueText));

        var coreEdits = editedSource.Where(edit => IsCSharpSource(edit.Key) &&
            edit.Key.StartsWith(CoreSources, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (coreEdits.Length == 0) return inputs;

        var pathsByType = DeveloperDeferredTestSelections.EnumerateSourceFiles(Path.Combine(root, CoreSources))
            .Select(path => PreTesterChangedFileGuardClasses.Normalize(Path.GetRelativePath(root, path)))
            .ToLookup(path => Path.GetFileNameWithoutExtension(path), StringComparer.Ordinal);
        var editedTypes = coreEdits.SelectMany(edit => ParseSource(edit.Value)
            .DescendantNodes().OfType<TypeDeclarationSyntax>().Select(type => (Name: type.Identifier.ValueText, edit.Key)))
            .ToLookup(item => item.Name, item => item.Key, StringComparer.Ordinal);
        var visited = new HashSet<(string Type, string Member)>();
        var parsed = new Dictionary<string, SyntaxNode>(StringComparer.OrdinalIgnoreCase);

        VisitReferences(guard);
        return inputs;

        void VisitReferences(SyntaxNode source, string? declaringType = null)
        {
            foreach (var access in source.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
            {
                var type = access.Expression switch
                {
                    IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
                    MemberAccessExpressionSyntax qualified => qualified.Name.Identifier.ValueText,
                    _ => null
                };
                if (type is not null) Visit(type, access.Name.Identifier.ValueText);
            }
            if (declaringType is not null)
                foreach (var identifier in source.DescendantNodes().OfType<IdentifierNameSyntax>())
                    Visit(declaringType, identifier.Identifier.ValueText);
        }

        void Visit(string typeName, string memberName)
        {
            if (!visited.Add((typeName, memberName))) return;
            foreach (var path in pathsByType[typeName].Concat(editedTypes[typeName]).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!parsed.TryGetValue(path, out var source))
                {
                    source = ParseSource(editedSource.GetValueOrDefault(path) ?? ReadText(root, path, report));
                    parsed.Add(path, source);
                }
                foreach (var type in source.DescendantNodes().OfType<TypeDeclarationSyntax>()
                             .Where(type => type.Identifier.ValueText == typeName))
                foreach (var member in type.Members.Where(member => DeclaresMember(member, memberName)))
                {
                    inputs.Add(path);
                    VisitReferences(member, typeName);
                }

                // A removed declaration may no longer parse in the candidate.
                if (removed?.GetValueOrDefault(path) is { } previous &&
                    SyntaxFactory.ParseTokens(previous).Any(token => token.IsKind(SyntaxKind.IdentifierToken) &&
                        token.ValueText == memberName))
                    inputs.Add(path);
            }
        }
    }

    private static SyntaxNode ParseSource(string source) => CSharpSyntaxTree.ParseText(source).GetRoot();

    private static bool DeclaresMember(MemberDeclarationSyntax member, string name) => member switch
    {
        MethodDeclarationSyntax method => method.Identifier.ValueText == name,
        PropertyDeclarationSyntax property => property.Identifier.ValueText == name,
        FieldDeclarationSyntax field => field.Declaration.Variables.Any(variable => variable.Identifier.ValueText == name),
        _ => false
    };

    private static bool IsInventorySource(string path) =>
        path.StartsWith("src/", StringComparison.OrdinalIgnoreCase) &&
        !path.Split('/').SkipLast(1).Any(ExcludedSourceDirectories.Contains);

    private static bool IsCSharpSource(string path) =>
        path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && IsInventorySource(path);

    private static Func<string, string, string, bool> Paths(params string[] paths)
    {
        var set = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (path, _, _) => set.Contains(path);
    }

    private static bool ContainsMarker(string before, string after, string marker) =>
        after.Contains(marker, StringComparison.Ordinal) || before.Contains(marker, StringComparison.Ordinal);

    private static string ReadText(string worktreePath, string path, Action<string> report)
    {
        try { return File.ReadAllText(Path.Combine(worktreePath, path)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            report($"PRE_TESTER_GUARD_SELECTED class=none kind=live-tree-structural-edit-degraded path={path} reason={error.GetType().Name}");
            return "";
        }
    }

    private static IReadOnlyDictionary<string, string>? ReadRemovedText(
        string worktreePath, string mainRevision, IReadOnlyList<string> paths)
    {
        if (mainRevision.Length is not (40 or 64) || !mainRevision.All(Uri.IsHexDigit)) return null;
        var diff = GitCli.Run(worktreePath, ["--literal-pathspecs", "-c", "core.quotePath=true", "diff",
            "--no-renames", "--no-ext-diff", "--no-textconv", "--no-color", "--no-relative",
            "--src-prefix=a/", "--dst-prefix=b/", "--text", "--unified=0", "--inter-hunk-context=0",
            mainRevision, "HEAD", "--", .. paths]);
        if (!diff.Succeeded || diff.DrainTimedOut) return null;

        try { return ParseRemovedText(diff.Output, paths); }
        catch (IOException) { return null; }
    }

    internal static IReadOnlyDictionary<string, string> ParseRemovedText(string patch, IReadOnlyList<string> paths)
    {
        var requested = paths.ToHashSet(StringComparer.Ordinal);
        var removed = new Dictionary<string, StringBuilder>(StringComparer.Ordinal);
        using var lines = new StringReader(patch);
        StringBuilder? file = null;
        var inHunk = false;
        while (lines.ReadLine() is { } line)
        {
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                file = null;
                inHunk = false;
            }
            else if (line.StartsWith("@@ ", StringComparison.Ordinal))
            {
                inHunk = true;
                file?.Append('|'); // Separate noncontiguous hunks when matching declarations.
            }
            else if (inHunk && line.StartsWith('-'))
                file?.Append(line.AsSpan(1)).AppendLine();
            else if (!inHunk && line.StartsWith("--- ", StringComparison.Ordinal))
            {
                var oldPath = GitCli.UnquotePath(line[4..].TrimEnd('\t'));
                if (oldPath.StartsWith("a/", StringComparison.Ordinal) && requested.Contains(oldPath[2..]))
                    removed[oldPath[2..]] = file = new();
            }
        }
        return removed.ToDictionary(item => item.Key, item => item.Value.ToString(), StringComparer.OrdinalIgnoreCase);
    }
}
