using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.Core;

internal static class PlannerBriefAmendmentCriterionText
{
    private const string Ellipsis = @"(?:\.{3,}|\u2026)";
    private static readonly Regex LeadingEllipsis = new(
        $@"^\s*(?:{Ellipsis}|\[\s*{Ellipsis}\s*\]|\(\s*{Ellipsis}\s*\))",
        RegexOptions.CultureInvariant);
    private static readonly Regex SentenceEnd = new(@"[.!?](?=\s|$)", RegexOptions.CultureInvariant);

    internal static string? GetIncompleteReason(
        string proposed, string proposedOwnership, string existing, string existingOwnership)
    {
        if (LeadingEllipsis.IsMatch(proposed))
            return "The proposed text is elided. Supply the complete criterion.";

        var existingBody = WithoutOwnership(existing, existingOwnership);
        var firstSentenceEnd = SentenceEnd.Match(existingBody);
        var firstSentenceLength = firstSentenceEnd.Success ? firstSentenceEnd.Index + 1 : existingBody.Length;
        var proposedLength = WithoutOwnership(proposed, proposedOwnership).Length;
        return proposedLength < firstSentenceLength
            ? $"The proposed text is incomplete. Its body has {proposedLength} characters and the current criterion's first sentence has {firstSentenceLength}."
            : null;
    }

    private static string WithoutOwnership(string criterion, string ownership)
    {
        var body = criterion.AsSpan().Trim();
        // The extractor joins trailing sentences with one space. Walk back over
        // the source whitespace so the character count still uses the original body.
        for (var index = ownership.Length - 1; index >= 0; index--)
            body = char.IsWhiteSpace(ownership[index]) ? body.TrimEnd() : body[..^1];

        return body.TrimEnd().ToString();
    }
}
