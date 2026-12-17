using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static partial class AuthorRecommendationActionClassifier
{
    internal static bool AssignsUnownedAction(string? recommendation) =>
        !string.IsNullOrWhiteSpace(recommendation) && Assignment().IsMatch(recommendation);

    // Without a modal, look for an affirmative work or decision verb.
    private const string ActionVerb = """
        (?:runs?|suppl(?:y|ies)|provides?|hands?|decides?|sends?|executes?|uploads?|
           delivers?|reviews?|approves?|chooses?|checks?|creates?|collects?|produces?|
           prepares?|schedules?|selects?|confirms?|publish(?:es)?|records?|verif(?:y|ies)|
           validates?|investigates?|signs?|makes?|picks?|settles?)
        """;

    private const string NonAssignment = """
        (?: (?:not|never|no|be)\b | do\s+nothing\b | take\s+no\s+action\b | refrain\s+from\b
          | under\s+(?:absolutely\s+)?no\s+circumstances\b | by\s+no\s+means\b
          | in\s+no\s+(?:case|way)\b | on\s+no\s+account\b )
        """;

    private const string ActionAdverbs = @"(?>(?:(?:also|then|later|first|still|only|probably|just)\s+)*)";

    [GeneratedRegex(
        $$"""
        (?:\A|[.!?;:,\r\n]|\b(?:and|but|then)\b)
        [\s"'“‘]* (?:[-*]\s+)? (?:the\s+)? (?:conductor|orchestrator|operator|owner)(?<pluralRole>s)?\b
        (?:
            \s+ (?:
                (?:should|will|must|shall|can|needs?\s+to|has\s+to|have\s+to|is\s+to|is\s+going\s+to)
                \s+ {{ActionAdverbs}} (?! {{NonAssignment}} ) [a-z]+
                | {{ActionAdverbs}} (?:
                    {{ActionVerb}}
                    # For this noun/verb pair, require subject-verb agreement and an explicit object.
                    | archive (?(pluralRole)\b|s\b) (?= \s+ (?:
                        the|a|an|this|that|these|those|my|your|his|her|its|our|their|it|them
                        | (?:(?:audit|build|deployment|incident|run|test)\s+)*
                            (?:artifacts|data|evidence|files|logs|metrics|outputs|records|reports|results|traces)
                    )\b )
                )
            )\b
            # A time bound like "no later than Friday" still permits the action.
            (?! \s+no\b (?! \s+(?:later|earlier)\s+than\b ) )
            | \s*[:,]\s* (?:please\s+)? (?: {{ActionVerb}} | archive )\b
        )
        """,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Assignment();
}
