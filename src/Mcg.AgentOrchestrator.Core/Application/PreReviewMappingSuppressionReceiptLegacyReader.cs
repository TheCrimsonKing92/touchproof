namespace Mcg.AgentOrchestrator.Core;

internal static class PreReviewMappingSuppressionReceiptLegacyReader
{
    // The caller has already checked the suppression kind and reviewer task.
    internal static bool MatchesDisplay(ProgressEvent evt, string candidateSha) =>
        evt.Message.Contains($"candidate_sha={candidateSha}", StringComparison.OrdinalIgnoreCase) &&
        evt.Message.Contains($"disposition={PreReviewEvidenceDisposition.MappingNeedsInput}", StringComparison.Ordinal);
}
