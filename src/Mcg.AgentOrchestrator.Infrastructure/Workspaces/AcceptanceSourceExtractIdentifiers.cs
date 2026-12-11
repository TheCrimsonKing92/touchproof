using Mcg.AgentOrchestrator.Core;
using static Mcg.AgentOrchestrator.Infrastructure.AcceptanceTestClassSourceScanner;
using static Mcg.AgentOrchestrator.Infrastructure.AcceptanceTestClassSourceScannerFactAncestry;

namespace Mcg.AgentOrchestrator.Infrastructure;

// JSON restores string values but loses reference identity. Use these transforms
// on restored extracts and on extracts supplied by external cache callers.
internal static class AcceptanceSourceExtractIdentifiers
{
    internal static FileExtract Canonicalize(FileExtract extract) => extract with
    {
        Constants = extract.Constants.Select(item => item with { Key = Pool(item.Key) }).ToArray(),
        Classes = extract.Classes.Select(item => item with
        {
            FullName = Pool(item.FullName),
            ShortName = Pool(item.ShortName),
            BaseName = PoolOptional(item.BaseName),
            Collection = Canonicalize(item.Collection),
            Traits = item.Traits.Select(Canonicalize).ToArray()
        }).ToArray(),
        Ancestry = extract.Ancestry is { } ancestry ? ancestry with
        {
            GlobalUsings = ancestry.GlobalUsings.Select(Canonicalize).ToArray(),
            Classes = ancestry.Classes.Select(item => item with
            {
                FullName = Pool(item.FullName),
                LookupName = Pool(item.LookupName),
                BaseName = PoolOptional(item.BaseName),
                Attributes = item.Attributes.Select(Pool).ToArray(),
                Scopes = item.Scopes.Select(scope => scope with
                {
                    Prefix = Pool(scope.Prefix),
                    Usings = scope.Usings.Select(Canonicalize).ToArray()
                }).ToArray()
            }).ToArray()
        } : null
    };

    internal static CollectionExpression Canonicalize(CollectionExpression item) => item.Kind is
        CollectionExpressionKind.NameOf or CollectionExpressionKind.Member or CollectionExpressionKind.Identifier
        ? item with { Value = PoolOptional(item.Value) }
        : item;

    internal static TraitExtract Canonicalize(TraitExtract item) =>
        item with { Key = Canonicalize(item.Key), Value = Canonicalize(item.Value), Method = PoolOptional(item.Method) };

    private static AncestryUsing Canonicalize(AncestryUsing item) =>
        item with { Target = Pool(item.Target), Alias = PoolOptional(item.Alias) };

    internal static string Pool(string text) => IdentifierStringPool.Process.GetOrAdd(text);
    internal static string? PoolOptional(string? text) => text is null ? null : Pool(text);
}
