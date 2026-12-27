using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.Core;

internal static class PlannerBriefAmendmentCriterionText
{
    private const string Ellipsis = @"(?:\.{3,}|\u2026)";
    private static readonly Regex MetaPhraseOpener = new(
        @"\A\s*(?<phrase>unchanged\s+criterion\s+text|criterion\s+text\s+unchanged|same\s+as\s+before)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex LeadingEllipsis = new(
        $@"^\s*(?:{Ellipsis}|\[\s*{Ellipsis}\s*\]|\(\s*{Ellipsis}\s*\))",
        RegexOptions.CultureInvariant);
    private static readonly Regex SentenceEnd = new(@"[.!?](?=\s|$)", RegexOptions.CultureInvariant);
    private static readonly Regex TrailingVerifiabilityTag = new(
        @"(?:\A|\s)(?:TEST-VERIFIABLE|REAL-WORLD-DEPENDENT)\.?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool HasTrailingVerifiabilityTag(string ownership) =>
        TrailingVerifiabilityTag.IsMatch(ownership);

    internal static bool LacksOnlyVerifiabilityTag(string? proposed)
    {
        if (string.IsNullOrWhiteSpace(proposed) || MetaPhraseOpener.IsMatch(proposed) ||
            LeadingEllipsis.IsMatch(proposed) ||
            AcceptanceCriterionOwnershipMarker.ReadExecutor(proposed) is "missing" or "ambiguous" or "other-role")
            return false;

        return !HasTrailingVerifiabilityTag(AcceptanceCriterionOwnershipMarker.ExtractTrailingRegion(proposed));
    }

    internal static string? GetIncompleteReason(
        string proposed, string proposedOwnership, string existing, string existingOwnership, int criterionIndex)
    {
        var opener = MetaPhraseOpener.Match(proposed);
        if (opener.Success)
            return $"The proposed text opens with the meta phrase '{opener.Groups["phrase"].Value}'. " +
                "Supply the complete criterion ending with its owner sentence and verifiability tag, " +
                "or file a ScopeGrant amendment (kind scope_grant) listing the Scope paths.";

        if (LeadingEllipsis.IsMatch(proposed))
            return "The proposed text is elided. Supply the complete criterion.";

        var executor = AcceptanceCriterionOwnershipMarker.ReadExecutor(proposed);
        if (executor == "missing")
            return "The proposed text has no owner sentence, so it is a note and not a criterion. " +
                "Supply the complete criterion ending with its owner sentence and verifiability tag, " +
                $"or request a Scope addition using 'Criterion {criterionIndex} unchanged; Scope adds `path`'.";

        if (executor is "ambiguous" or "other-role")
            return "The proposed text must end with exactly one owner sentence using supported roles, followed by its verifiability tag.";

        var existingBody = WithoutOwnership(existing, existingOwnership);
        var firstSentenceEnd = SentenceEnd.Match(existingBody);
        var firstSentenceLength = firstSentenceEnd.Success ? firstSentenceEnd.Index + 1 : existingBody.Length;
        var proposedLength = WithoutOwnership(proposed, proposedOwnership).Length;
        if (proposedLength < firstSentenceLength)
            return $"The proposed text is incomplete. Its body has {proposedLength} characters and the current criterion's first sentence has {firstSentenceLength}.";

        if (!HasTrailingVerifiabilityTag(proposedOwnership))
            return "The proposed text has no verifiability tag. Supply the complete criterion ending with its owner sentence and verifiability tag.";

        return null;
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
