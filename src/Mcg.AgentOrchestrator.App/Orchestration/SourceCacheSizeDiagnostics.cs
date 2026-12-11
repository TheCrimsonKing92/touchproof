using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class SourceCacheSizeDiagnostics
{
    internal const string EventName = "SOURCE_CACHE_SIZES";
    internal const string EventKind = "source-cache-sizes";

    internal static string Format(int tick, ReverseDependencyIndexCache reverse,
        FocusedEvidenceParsedRootCache.Store roots, AcceptanceTestClassSourceCache acceptance,
        FocusedEvidenceDeclarationFactStore declarations) =>
        FormattableString.Invariant($"{EventName} tick={tick}") +
        FormatCache("reverse_dependency_index", reverse.MeasureSize) +
        FormatCache("focused_evidence_parsed_roots", roots.MeasureSize) +
        FormatCache("acceptance_test_class_sources", acceptance.MeasureSize) +
        FormatCache("focused_evidence_declaration_facts", declarations.MeasureSize) +
        FormatCache("identifier_pool", IdentifierStringPool.Process.MeasureSize);

    private static string FormatCache(string name, Func<SourceCacheSizeEstimate> measure)
    {
        try
        {
            var size = measure();
            return FormattableString.Invariant($" {name}_entries={size.Entries} {name}_estimated_bytes={size.EstimatedBytes}");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return $" {name}_entries=unknown {name}_estimated_bytes=unknown";
        }
    }
}
