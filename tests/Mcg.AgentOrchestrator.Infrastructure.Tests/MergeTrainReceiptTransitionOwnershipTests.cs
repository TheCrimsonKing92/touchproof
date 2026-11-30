using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

public sealed class MergeTrainReceiptTransitionOwnershipTests
{
    private const string Owner = "src/Mcg.AgentOrchestrator.Execution/Persistence/MergeTrainReceiptTransitions.cs";
    private static readonly Regex SqlWrite = new(
        """\b(?:INSERT(?:\s+OR\s+\w+)?\s+INTO|REPLACE\s+INTO|UPDATE(?:\s+OR\s+\w+)?|DELETE\s+FROM|MERGE\s+INTO)\s+(?:(?:\w+|"[^"]+"|\[[^\]]+\])\s*\.\s*)?["\[\x60]?merge_train_(?:receipts|landings|receipt_members|pair_suppressions|implicated_candidates|guard_renewals)\b""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex LegacyHoldWrite = new(
        """\b(?:_heldTicks|_receiptHoldStates|_reportedStaleMergeTrainReceiptIds|reportedStaleReceiptIds)\s*(?:\[[^\]]+\]\s*(?:[+\-*/?]?=|\+\+|--)|\.(?:Add|TryAdd|Remove|RemoveWhere|Clear|UnionWith|ExceptWith|IntersectWith|SymmetricExceptWith|TryUpdate|GetOrAdd|AddOrUpdate)\s*\()""");
    private static readonly Regex OldTrackerWrite = new(
        """\b(?:_observed|_released)\s*\.(?:Add|TryAdd|Remove|RemoveWhere|Clear|UnionWith|ExceptWith|IntersectWith|SymmetricExceptWith)\s*\(""");

    [Fact]
    public void ApplyIsDeclaredInPersistenceAndOnlyUsesSuppliedTimeAndState()
    {
        var source = File.ReadAllText(Path.Combine(VerifiedRepositoryRoot.Find(), Owner));
        var declarations = CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes();
        var owner = Assert.Single(declarations.OfType<ClassDeclarationSyntax>()
            .Where(type => type.Identifier.ValueText == "MergeTrainReceiptTransitions"));
        var apply = Assert.Single(owner.Members.OfType<MethodDeclarationSyntax>()
            .Where(method => method.Identifier.ValueText == "Apply"));
        Assert.Contains(apply.ParameterList.Parameters,
            parameter => parameter.Type?.ToString() == "DateTimeOffset" && parameter.Identifier.ValueText == "now");
        var body = Assert.IsType<BlockSyntax>(apply.Body);
        Assert.Empty(body.DescendantNodes().OfType<ObjectCreationExpressionSyntax>());
        Assert.All(body.DescendantNodes().OfType<InvocationExpressionSyntax>(),
            call => Assert.Contains(call.Expression.ToString(),
                new[] { "Applied", "Replay", "Reject", "InvalidateWith", "passes.Contains" }));
        Assert.DoesNotContain(body.DescendantNodes().OfType<MemberAccessExpressionSyntax>(),
            access => access.Name.Identifier.ValueText is "Now" or "UtcNow" or "Today" or "TickCount" or "TickCount64" or "System");
    }

    [Fact]
    public void ProductionHoldAndSqlWritesBelongToTheTransitionFile()
    {
        var root = VerifiedRepositoryRoot.Find();
        Assert.True(File.Exists(Path.Combine(root, Owner)));
        var violations = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            var path = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (path == Owner || path.Split('/').Any(part => part is "obj" or "bin")) continue;
            var source = File.ReadAllText(file);
            if (SqlWrite.IsMatch(source) || LegacyHoldWrite.IsMatch(source) ||
                (source.Contains("class PassedMergeTrainReceiptHolds", StringComparison.Ordinal) &&
                 OldTrackerWrite.IsMatch(source)))
            {
                violations.Add(path);
            }
        }
        Assert.Empty(violations);
    }

    [Theory]
    [InlineData("INSERT OR IGNORE INTO merge_train_receipts VALUES(...)")]
    [InlineData("WITH stage AS (SELECT 1) UPDATE main.[merge_train_landings] SET state='finalized'")]
    [InlineData("REPLACE INTO \"merge_train_receipt_members\" VALUES(...)")]
    [InlineData("DELETE FROM [merge_train_receipts] WHERE train_id=$train")]
    public void OwnershipScanRecognizesSqlWriteForms(string sql) => Assert.Matches(SqlWrite, sql);
}
