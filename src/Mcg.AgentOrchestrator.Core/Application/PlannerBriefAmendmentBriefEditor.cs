using System.Text;
using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.Core;

internal static class PlannerBriefAmendmentBriefEditor
{
    private const string ScopeChangesCriteria = "The scope grant changes the declared acceptance criteria.";
    private const string ListedPath = @"`[^`\r\n]+`|[\w./\\-]+\.[\w-]+";
    private static readonly Regex BriefLineEnding = new(@"(\r\n|[\r\n\f\u0085\u2028\u2029])");
    private static readonly Regex ScopeOnlyProposal = new(
        @"\A\s*criterion\s*#?\s*(?<criterion>[0-9]+)(?:\s*[:–—-]\s*|\s+)(?:(?:is|remains)\s+)?unchanged\b[\s,.;:!?–—-]*" +
        @"(?:(?:and\s+)?(?:scope\s+(?:also\s+)?adds?\b|scope\s+additions?\b|(?:also\s+)?add\s+to\s+scope\b)" +
        @"\s*[:–—-]?\s*(?:files?\s+)?(?<files>(?:" + ListedPath + @")(?:\s*(?:,\s*(?:and\s+)?|\band\s+)(?:" +
        ListedPath + @"))*)\s*[.!?]?)?\s*\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex ScopePathToken = new(ListedPath);
    private static readonly StringComparer ScopePathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    internal static (string Text, string? Reason) Apply(GoalBriefVersion brief, PlannerBriefAmendmentPayload amendment,
        OperatorScopeGrantBriefEdit? scopeGrantEdit)
    {
        var proposed = amendment.ProposedText;
        if (string.IsNullOrWhiteSpace(proposed))
            throw new PlannerBriefAmendmentAcceptRejectedException("The amendment has no stored proposed text.");
        if (brief.Version > amendment.RequestedBriefVersion)
            throw new PlannerBriefAmendmentAcceptRejectedException(
                $"The amendment targets brief v{amendment.RequestedBriefVersion}, but the current brief is v{brief.Version}.");

        var expected = AcceptanceCriteriaParser.ParseDeclared(brief.Text).ToArray();
        var index = amendment.CriterionIndex;
        if (index < 1 || index > expected.Length ||
            AcceptanceCriteriaParser.FindDeclaredSection(brief.Text) is not { } section)
            throw new PlannerBriefAmendmentAcceptRejectedException(
                $"Amendment criterion {index} is outside the brief's {expected.Length} declared criteria.");

        // The existing kernel API transports the grant edit as a delegate.
        if (scopeGrantEdit?.Target is PlannerAmendmentScopeGrant grant &&
            ScopeOnlyProposal.Match(proposed) is { Success: true } scopeOnly &&
            int.TryParse(scopeOnly.Groups["criterion"].ValueSpan, out var target) && target == index)
        {
            var revisedScope = ApplyScopeOnly(brief.Text, grant, scopeOnly.Groups["files"].Value, expected);
            if (AcceptanceCriteriaParser.FindDeclaredSection(revisedScope.Text) is not { } revisedSection ||
                !string.Equals(
                    DeclaredSectionText(brief.Text, section.LineNumber, section.Body.Length),
                    DeclaredSectionText(revisedScope.Text, revisedSection.LineNumber, revisedSection.Body.Length),
                    StringComparison.Ordinal))
                throw new PlannerBriefAmendmentAcceptRejectedException(ScopeChangesCriteria);
            return revisedScope;
        }

        var existing = expected[index - 1];
        var existingOwnership = AcceptanceCriterionOwnershipMarker.ExtractTrailingRegion(existing);
        var proposedOwnership = AcceptanceCriterionOwnershipMarker.ExtractTrailingRegion(proposed);
        if (PlannerBriefAmendmentCriterionText.GetIncompleteReason(
                proposed, proposedOwnership, existing, existingOwnership) is { } reason)
            throw new PlannerBriefAmendmentAcceptRejectedException(reason);

        var replacement = proposed;
        if (proposedOwnership.Length == 0 && existingOwnership.Length > 0)
        {
            var body = proposed.TrimEnd();
            var separator = body[^1] is '.' or '!' or '?' ? " " : ". ";
            replacement = body + separator + existingOwnership;
        }

        // Parse progressively to locate the criterion and its continuation lines
        // with the same rules used to count and read declared criteria.
        var parts = BriefLineEnding.Split(brief.Text);
        var prefix = new StringBuilder(section.Heading);
        string? previous = null;
        for (var line = section.LineNumber; line < section.LineNumber + section.Body.Length; line++)
        {
            var partIndex = 2 * line;
            prefix.Append('\n').Append(parts[partIndex]);
            var criteria = AcceptanceCriteriaParser.ParseDeclared(prefix.ToString());
            if (criteria.Count > index)
                break;
            if (criteria.Count < index || string.Equals(criteria[index - 1], previous, StringComparison.Ordinal))
                continue;

            var current = criteria[index - 1];
            if (previous is null)
            {
                var originalLine = parts[partIndex].TrimEnd();
                parts[partIndex] = originalLine[..^current.Length] + replacement;
            }
            else
            {
                parts[partIndex - 1] = string.Empty;
                parts[partIndex] = string.Empty;
            }
            previous = current;
        }

        var revised = string.Concat(parts);
        expected[index - 1] = replacement.Trim();
        if (!AcceptanceCriteriaParser.ParseDeclared(revised).SequenceEqual(expected, StringComparer.Ordinal))
            throw new PlannerBriefAmendmentAcceptRejectedException("The proposed text cannot be applied as a single declared criterion.");
        if (string.Equals(revised, brief.Text, StringComparison.Ordinal))
            throw new PlannerBriefAmendmentAcceptRejectedException("The proposed text leaves the brief unchanged.");

        if (scopeGrantEdit is null)
            return (revised, null);
        revised = ApplyGrant(revised, scopeGrantEdit) ?? revised;
        if (!AcceptanceCriteriaParser.ParseDeclared(revised).SequenceEqual(expected, StringComparer.Ordinal))
            throw new PlannerBriefAmendmentAcceptRejectedException(ScopeChangesCriteria);
        return (revised, null);
    }

    private static (string Text, string Reason) ApplyScopeOnly(
        string brief, PlannerAmendmentScopeGrant grant, string files, string[] expected)
    {
        var listed = ScopePathToken.Matches(files).Select(match => NormalizeScopePath(match.Value.Trim('`')))
            .Distinct(ScopePathComparer).ToArray();
        var path = NormalizeScopePath(grant.Path);
        if (!listed.Contains(path, ScopePathComparer))
            throw new PlannerBriefAmendmentAcceptRejectedException(
                $"The scope grant `{path}` is not a Scope addition listed by the amendment (listed: {DescribePaths(listed)}).");

        var revised = ApplyGrant(brief, grant.Edit) ?? throw new PlannerBriefAmendmentAcceptRejectedException(
            $"The granted path `{path}` is already declared in Scope.");
        if (!AcceptanceCriteriaParser.ParseDeclared(revised).SequenceEqual(expected, StringComparer.Ordinal))
            throw new PlannerBriefAmendmentAcceptRejectedException(ScopeChangesCriteria);

        var remaining = listed.Where(candidate => !ScopePathComparer.Equals(candidate, path)).ToArray();
        return (revised, $"{grant.Reason}; amendment Scope additions granted: {path}; remaining: {DescribePaths(remaining)}");
    }

    private static string NormalizeScopePath(string path)
    {
        var relative = path.Trim().Replace('\\', '/');
        return relative.StartsWith('/') ? relative : string.Join('/',
            relative.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(segment => segment != "."));
    }

    private static string DescribePaths(string[] paths) => paths.Length == 0 ? "none" : string.Join(", ", paths);

    private static string DeclaredSectionText(string brief, int bodyStart, int bodyLength) =>
        string.Concat(BriefLineEnding.Split(brief).Skip(2 * (bodyStart - 1)).Take(2 * (bodyLength + 1)));

    private static string? ApplyGrant(string brief, OperatorScopeGrantBriefEdit edit)
    {
        try
        {
            return edit(brief);
        }
        catch (InvalidOperationException ex)
        {
            throw new PlannerBriefAmendmentAcceptRejectedException(ex.Message, ex);
        }
    }
}

internal sealed class PlannerAmendmentScopeGrant(string path, string reason, OperatorScopeGrantBriefEdit edit)
{
    internal string Path { get; } = path;
    internal string Reason { get; } = reason;
    internal string? Edit(string brief) => edit(brief);
}

internal static class PlannerBriefAmendmentAnswer
{
    internal static void ValidateDisposition(HumanInputRequest request, PlannerBriefAmendmentDisposition? disposition)
    {
        if (disposition is null) return;
        if (request.Amendment is null || request.Kind != HumanWaitKind.PlannerBriefAmendment)
            throw new ArgumentException("--amendment requires a request carrying a Planner brief amendment payload.");
        if (!PlannerBriefAmendmentDispositions.IsSupported(disposition))
            throw new ArgumentException("--amendment accepts only accept or decline.");
    }

    internal static void Apply(AgentOrchestratorKernel kernel, Goal goal, HumanInputRequest request,
        string note, HumanInputAnswerOrigin origin, OperatorScopeGrantBriefEdit? scopeGrantEdit)
    {
        if (origin != HumanInputAnswerOrigin.Operator)
            throw new PlannerBriefAmendmentAcceptRejectedException("Accepting a Planner brief amendment requires an operator answer.");
        if (string.IsNullOrWhiteSpace(note))
            throw new PlannerBriefAmendmentAcceptRejectedException("Accepting a Planner brief amendment requires a note.");
        if (request.IsCompleted && kernel.GetPlannerBriefAmendmentRevisionPending(goal.Id)?.RequestId != request.Id)
            throw new PlannerBriefAmendmentAcceptRejectedException(
                "An answered amendment can only be accepted while it is waiting for a brief revision.");

        var (text, reason) = PlannerBriefAmendmentBriefEditor.Apply(goal.AuthoritativeBrief, request.Amendment!, scopeGrantEdit);
        try
        {
            kernel.ReviseGoalBrief(goal.Id, text, reason ?? note);
        }
        catch (Exception ex) when (ex is GoalBriefRevisionNotAllowedException or GoalBriefRevisionNoChangeException)
        {
            throw new PlannerBriefAmendmentAcceptRejectedException(ex.Message, ex);
        }
    }
}
