namespace Mcg.AgentOrchestrator.Core;

// Estimates assume 64-bit object headers and references. Identifier strings owned by
// the process pool are attributed to the pool. These are per-cache estimates.
internal readonly record struct SourceCacheSizeEstimate(int Entries, long EstimatedBytes)
{
    internal static long StringBytes(string? value) => value is null ? 0 : 24L + 2L * value.Length;
}
