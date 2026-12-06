using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class BriefCriterionOwnerEditor
{
    private const string AcceptanceOwnerLine = "Developer owns; Acceptance executes. TEST-VERIFIABLE.";
    private const string OperatorOwnerLine = "Operator owns; Operator executes. REAL-WORLD-DEPENDENT.";
    private const string OwnershipQuestionKind = "ownership-lifecycle";
    private const string OwnerRole =
        @"(?:the\s+)?(?:operator|developer|researcher|reviewer|tester|planner|acceptance(?:[\s-]+gate)?|gate)";
    private const string OwnerDeclaration =
        $@"(?:{OwnerRole}\s+(?:owns(?:\s+execution)?|executes)|operator[ -]owned|acceptance-gate-owned|executed\s+by\s+the\s+acceptance\s+gate)";
    private const string OwnershipClause = $@"(?:{OwnerDeclaration}|TEST-VERIFIABLE|REAL-WORLD-DEPENDENT)";

    private static readonly Regex OwnerSuffix = new(
        $@"(?:^|(?<=[.!?])\s+)(?<owner>{OwnerDeclaration}(?:[.;]\s*{OwnershipClause})*\.)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Match the separators recognized by string.ReplaceLineEndings without losing their offsets.
    private static readonly Regex LineEnding = new(@"\r\n|[\r\n\f\u0085\u2028\u2029]");

    internal static bool IsSupportedOwner(string? owner) =>
        string.Equals(owner, OperatorCriterionOwnerMapping.Acceptance, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(owner, OperatorCriterionOwnerMapping.Operator, StringComparison.OrdinalIgnoreCase);

    internal static void RequireEligibleTarget(Goal goal, string? correlationKey)
    {
        if (correlationKey is null || goal.RefinedSpec?.OpenQuestions.Any(question =>
                question.Id == correlationKey && question.ForkKind == OwnershipQuestionKind) != true)
            throw new InvalidOperationException("mapping-target-ineligible: an ownership-lifecycle clarification is required.");
    }

    internal static string Apply(Goal goal, OperatorCriterionOwnerMapping mapping)
    {
        if (goal.IsTerminal)
            throw new InvalidOperationException("mapping-terminal-goal: terminal goals cannot be revised.");
        return Rewrite(goal.AuthoritativeBrief.Text, mapping);
    }

    internal static string Rewrite(string brief, OperatorCriterionOwnerMapping mapping)
    {
        if (!IsSupportedOwner(mapping.Owner))
            throw new InvalidOperationException("mapping-owner-unsupported: --map-owner accepts only acceptance or operator.");
        var ownerLine = string.Equals(mapping.Owner, OperatorCriterionOwnerMapping.Acceptance, StringComparison.OrdinalIgnoreCase)
            ? AcceptanceOwnerLine : OperatorOwnerLine;
        var criteria = AcceptanceCriteriaParser.ParseDeclared(brief).ToArray();
        if (mapping.CriterionNumber < 1 || mapping.CriterionNumber > criteria.Length)
            throw new InvalidOperationException($"mapping-criterion-out-of-range: criterion must be between 1 and {criteria.Length}.");

        var index = mapping.CriterionNumber - 1;
        var criterion = criteria[index];
        var owner = OwnerSuffix.Match(criterion).Groups["owner"];
        if (owner.Success &&
            !AcceptanceCriterionOwnershipMarker.HasConflictingDeclaredEvidenceOwners(criterion[..owner.Index] + ownerLine) &&
            AcceptanceCriteriaParser.FindDeclaredSection(brief) is { } section)
        {
            // Use a different line for the parser check when the requested text already matches.
            var replacement = ownerLine;
            if (owner.Value == ownerLine)
                replacement = ownerLine == AcceptanceOwnerLine ? OperatorOwnerLine : AcceptanceOwnerLine;
            criteria[index] = criterion[..owner.Index] + replacement;
            var lineEndings = LineEnding.Matches(brief);
            for (var line = section.LineNumber; line < section.LineNumber + section.Body.Length; line++)
            {
                var content = section.Body[line - section.LineNumber].TrimEnd();
                if (!content.EndsWith(owner.Value, StringComparison.Ordinal))
                    continue;

                var offset = lineEndings[line - 1].Index + lineEndings[line - 1].Length + content.Length - owner.Length;
                var before = brief[..offset];
                var after = brief[(offset + owner.Length)..];
                if (AcceptanceCriteriaParser.ParseDeclared(before + replacement + after)
                        .SequenceEqual(criteria, StringComparer.Ordinal))
                    return before + ownerLine + after;
            }
        }

        throw new InvalidOperationException(
            $"mapping-owner-sentence-missing: criterion {mapping.CriterionNumber} requires an identifiable trailing owner sentence on one line.");
    }
}
