using System.Collections.Immutable;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed partial record FocusedEvidenceDeclarationFacts
{
    internal FocusedEvidenceDeclarationFacts CanonicalizeIdentifiers() => this with
    {
        Usings = Usings.Select(item => item with { Name = PoolOptional(item.Name) }).ToImmutableArray(),
        Types = Types.Select(type => type with
        {
            SimpleName = Pool(type.SimpleName),
            QualifiedName = Pool(type.QualifiedName),
            TestMethodNames = type.TestMethodNames.Select(Pool).ToImmutableArray(),
            MethodAttributeNames = type.MethodAttributeNames.Select(Pool).ToImmutableArray(),
            Shape = type.Shape with
            {
                BaseTypeNames = type.Shape.BaseTypeNames.Select(Pool).ToImmutableArray(),
                Attributes = CanonicalizeAttributes(type.Shape.Attributes),
                Methods = type.Shape.Methods.Select(method => method with
                {
                    Name = Pool(method.Name),
                    Attributes = CanonicalizeAttributes(method.Attributes)
                }).ToImmutableArray()
            }
        }).ToImmutableArray()
    };

    private static ImmutableArray<FocusedEvidenceAttributeUsageFact> CanonicalizeAttributes(
        ImmutableArray<FocusedEvidenceAttributeUsageFact> attributes) =>
        attributes.Select(attribute => attribute with { Name = Pool(attribute.Name) }).ToImmutableArray();

    internal long EstimateRetainedBytes() => 96L + 40L * Usings.Length + Types.Sum(type =>
        232L + 8L * (type.TestMethodNames.Length + type.MethodAttributeNames.Length + type.Shape.BaseTypeNames.Length) +
        EstimateAttributes(type.Shape.Attributes) +
        type.Shape.Methods.Sum(method => 48L + EstimateAttributes(method.Attributes)));

    private static long EstimateAttributes(ImmutableArray<FocusedEvidenceAttributeUsageFact> attributes) =>
        attributes.Sum(attribute => 56L + SourceCacheSizeEstimate.StringBytes(attribute.FirstArgument) +
            SourceCacheSizeEstimate.StringBytes(attribute.SecondArgument));
}
