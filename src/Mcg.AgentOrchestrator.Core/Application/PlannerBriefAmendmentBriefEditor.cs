using System.Text;
using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.Core;

internal static class PlannerBriefAmendmentBriefEditor
{
    private const string ScopeChangesCriteria = "The scope grant changes the declared acceptance criteria.";
    internal const string ScopeOnlyNeedsPaths = "A Scope-only amendment requires Scope paths in proposed_text.";
    private const string ListedPath = @"`[^`\r\n]+`|[\w./\\-]+\.[\w-]+";
    private const string ScopeBullet = @"(?:(?:\r\n|[\r\n])[ \t]*)+[-+*][ \t]+(?:" + ListedPath + @")[ \t]*";
    private static readonly Regex BriefLineEnding = new(@"(\r\n|[\r\n\f\u0085\u2028\u2029])");
    private static readonly Regex ScopeOnlyProposal = new(
        @"\A\s*criterion\s*#?\s*(?<criterion>[0-9]+)(?:\s*[:–—-]\s*|\s+)(?:(?:is|remains)\s+)?unchanged\b[\s,.;:!?–—-]*" +
        @"(?:(?:and\s+)?(?:scope\s+(?:also\s+)?adds?\b|scope\s+additions?\b|(?:also\s+)?add\s+to\s+scope\b)" +
        @"\s*[:–—-]?\s*(?:files?\s+)?(?<files>(?:" + ListedPath + @")(?:\s*(?:,\s*(?:and\s+)?|\band\s+)(?:" +
        ListedPath + @"))*\s*[.!?]?|(?:" + ScopeBullet + @")+)?)?\s*\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex ScopePathToken = new(ListedPath);
    private static readonly Regex GrantPrefix = new(
        @"^\s*(?:[-+*]\s+)?(?:(?:(?:also\s+)?add(?:\s+(?:(?:these\s+)?files?\s+)?to\s+(?:the\s+)?scope)?|" +
        // Older saved grants use the "Unchanged criterion text" introduction.
        @"scope\s+(?:also\s+)?(?:adds?|additions?)|scope|unchanged criterion text; scope additionally authorizes a minimal edit to)" +
        @"(?:\s*:\s*|\s+[–—-]\s+|\s+))?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex GrantSeparator = new(@"\G\s*(?:,\s*(?:and\s+)?|\band\s+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    internal static readonly StringComparer ScopePathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    internal static (string? Text, string? Reason) Apply(GoalBriefVersion brief, PlannerBriefAmendmentPayload amendment,
        OperatorScopeGrantBriefEdit? scopeGrantEdit, IReadOnlyList<GoalBriefVersion> briefHistory)
    {
        if (amendment.Kind is not (PlannerBriefAmendmentKind.CriterionReplacement or PlannerBriefAmendmentKind.ScopeGrant))
            throw new PlannerBriefAmendmentAcceptRejectedException($"Unsupported Planner brief amendment kind '{amendment.Kind}'.");

        var proposed = amendment.ProposedText;
        if (string.IsNullOrWhiteSpace(proposed))
            throw new PlannerBriefAmendmentAcceptRejectedException(amendment.Kind == PlannerBriefAmendmentKind.ScopeGrant
                ? ScopeOnlyNeedsPaths
                : "The amendment has no stored proposed text.");
        var grant = scopeGrantEdit?.Target as PlannerAmendmentScopeGrant;
        if (brief.Version > amendment.RequestedBriefVersion && grant?.IsContinuation != true &&
            !TargetsUnchangedCriterion(brief, amendment, briefHistory))
            throw new PlannerBriefAmendmentAcceptRejectedException(
                $"The amendment targets brief v{amendment.RequestedBriefVersion}, but the current brief is v{brief.Version}.");

        var expected = AcceptanceCriteriaParser.ParseDeclared(brief.Text).ToArray();
        var index = amendment.CriterionIndex;
        if (index < 1 || index > expected.Length ||
            AcceptanceCriteriaParser.FindDeclaredSection(brief.Text) is not { } section)
            throw new PlannerBriefAmendmentAcceptRejectedException(
                $"Amendment criterion {index} is outside the brief's {expected.Length} declared criteria.");

        if (GetScopeOnlyAdditions(amendment) is { Length: > 0 } listed &&
            listed.All(path => path.Length > 0) &&
            PlannerScopeGrantRecordCheck.ReadDeclaredPaths(brief.Text).ToHashSet(ScopePathComparer).IsSupersetOf(listed))
            return (null, null);

        if (grant is not null)
        {
            var revisedScope = ApplyGrant(brief.Text, grant.Edit) ?? throw new PlannerBriefAmendmentAcceptRejectedException(
                $"The granted path `{grant.Path}` is already declared in Scope.");
            if (!AcceptanceCriteriaParser.ParseDeclared(revisedScope).SequenceEqual(expected, StringComparer.Ordinal) ||
                !HasSameDeclaredSection(brief.Text, revisedScope))
                throw new PlannerBriefAmendmentAcceptRejectedException(ScopeChangesCriteria);
            return (revisedScope, grant.Reason);
        }

        if (amendment.Kind == PlannerBriefAmendmentKind.ScopeGrant)
            throw new PlannerBriefAmendmentAcceptRejectedException(
                "Accepting a Scope-only amendment requires an explicit grant for a Scope path listed in proposed_text.");

        var existing = expected[index - 1];
        var existingOwnership = AcceptanceCriterionOwnershipMarker.ExtractTrailingRegion(existing);
        var proposedOwnership = AcceptanceCriterionOwnershipMarker.ExtractTrailingRegion(proposed);
        if (PlannerBriefAmendmentCriterionText.GetIncompleteReason(
                proposed, proposedOwnership, existing, existingOwnership, index) is { } reason)
            throw new PlannerBriefAmendmentAcceptRejectedException(reason);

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
                parts[partIndex] = originalLine[..^current.Length] + proposed;
            }
            else
            {
                parts[partIndex - 1] = string.Empty;
                parts[partIndex] = string.Empty;
            }
            previous = current;
        }

        var revised = string.Concat(parts);
        expected[index - 1] = proposed.Trim();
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

    private static bool TargetsUnchangedCriterion(GoalBriefVersion brief, PlannerBriefAmendmentPayload amendment,
        IReadOnlyList<GoalBriefVersion> briefHistory)
    {
        var requestedBrief = briefHistory.FirstOrDefault(version => version.Version == amendment.RequestedBriefVersion);
        if (requestedBrief is null)
            return false;

        var requestedCriteria = AcceptanceCriteriaParser.ParseDeclared(requestedBrief.Text);
        var currentCriteria = AcceptanceCriteriaParser.ParseDeclared(brief.Text);
        var index = amendment.CriterionIndex;
        return requestedCriteria.Count == currentCriteria.Count && index >= 1 && index <= currentCriteria.Count &&
            string.Equals(requestedCriteria[index - 1], currentCriteria[index - 1], StringComparison.Ordinal);
    }

    internal static string[]? GetScopeOnlyAdditions(PlannerBriefAmendmentPayload amendment)
    {
        if (GetScopeOnlyEntries(amendment) is not { } entries)
            return null;

        var paths = entries.Select(NormalizeScopePath).Distinct(ScopePathComparer);
        if (amendment.Kind == PlannerBriefAmendmentKind.CriterionReplacement)
            return paths.ToArray();

        var nonempty = paths.Where(path => path.Length > 0).ToArray();
        return nonempty.Length > 0 ? nonempty : null;
    }

    internal static IEnumerable<string>? GetScopeOnlyEntries(PlannerBriefAmendmentPayload amendment) =>
        ReadScopeEntryMatches(amendment)?.Select(match => match.Entry);

    internal sealed record ScopeEntryMatch(string Value, int Index, string Source)
    {
        internal string Entry => Value.Trim('`');
    }

    internal static IEnumerable<ScopeEntryMatch>? ReadScopeEntryMatches(PlannerBriefAmendmentPayload amendment)
    {
        if (GetScopeText(amendment) is not { } scope)
            return null;
        if (amendment.Kind == PlannerBriefAmendmentKind.ScopeGrant)
            return ReadGrantEntries(scope.Text);

        return ReadScopeEntries(scope.Text)
            .Select(match => new ScopeEntryMatch(match.Value, scope.Offset + match.Index, match.Value));
    }

    private static IEnumerable<ScopeEntryMatch> ReadGrantEntries(string text)
    {
        foreach (Match line in Regex.Matches(text, @"[^\r\n]+"))
        {
            var content = line.Value;
            var start = GrantPrefix.Match(content).Length;
            while (start < content.Length)
            {
                var token = ScopePathToken.Match(content, start);
                if (!token.Success || token.Index != start || !IsScopeEntry(token.Value))
                    break;

                // Only a balanced note can be followed by another inline entry.
                var end = start + token.Length;
                var depth = 0;
                while (end < content.Length)
                {
                    var ch = content[end];
                    if (ch == '(')
                        depth++;
                    else if (depth == 0 && !char.IsWhiteSpace(ch))
                        break;
                    else if (ch == ')')
                        depth--;
                    end++;
                }

                var separator = GrantSeparator.Match(content, end);
                var itemEnd = separator.Success ? end : content.Length;
                yield return new(token.Value, line.Index + start, content[start..itemEnd].TrimEnd());
                if (!separator.Success)
                    break;
                start = separator.Index + separator.Length;
            }
        }
    }

    internal static string RewriteScopeEntries(
        PlannerBriefAmendmentPayload amendment, IReadOnlyDictionary<string, string> resolved)
    {
        var proposed = amendment.ProposedText ?? string.Empty;
        if (ReadScopeEntryMatches(amendment) is not { } matches)
            return proposed;

        var rewritten = new StringBuilder(proposed);
        foreach (var match in matches.Reverse())
        {
            if (!resolved.TryGetValue(match.Value.Trim('`'), out var path))
                continue;

            var replacement = match.Value.StartsWith('`') || ScopePathToken.Match(path).Length != path.Length
                ? $"`{path}`"
                : path;
            rewritten.Remove(match.Index, match.Value.Length).Insert(match.Index, replacement);
        }
        return rewritten.ToString();
    }

    private static (string Text, int Offset)? GetScopeText(PlannerBriefAmendmentPayload amendment)
    {
        var proposed = amendment.ProposedText ?? string.Empty;
        switch (amendment.Kind)
        {
            case PlannerBriefAmendmentKind.CriterionReplacement:
                if (ScopeOnlyProposal.Match(proposed) is not { Success: true } proposal ||
                    !int.TryParse(proposal.Groups["criterion"].ValueSpan, out var target) || target != amendment.CriterionIndex)
                    return null;
                var files = proposal.Groups["files"];
                return (files.Value, files.Index);
            case PlannerBriefAmendmentKind.ScopeGrant:
                return (proposed, 0);
            default:
                return null;
        }
    }

    private static IEnumerable<Match> ReadScopeEntries(string text) =>
        ScopePathToken.Matches(text).Where(match => IsScopeEntry(match.Value));

    private static bool IsScopeEntry(string entry)
    {
        if (entry.StartsWith('`') || entry.IndexOfAny(['/', '\\']) >= 0)
            return true;

        var suffix = entry[(entry.LastIndexOf('.') + 1)..];
        return suffix.Length > 0 && suffix.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9'));
    }

    internal static string NormalizeScopePath(string path)
    {
        var relative = path.Trim().Replace('\\', '/');
        return relative.StartsWith('/') ? relative : string.Join('/',
            relative.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(segment => segment != "."));
    }

    internal static string DescribePaths(string[] paths) => paths.Length == 0 ? "none" : string.Join(", ", paths);

    internal static bool HasSameDeclaredSection(string original, string revised) =>
        AcceptanceCriteriaParser.FindDeclaredSection(original) is { } before &&
        AcceptanceCriteriaParser.FindDeclaredSection(revised) is { } after &&
        string.Equals(
            DeclaredSectionText(original, before.LineNumber, before.Body.Length),
            DeclaredSectionText(revised, after.LineNumber, after.Body.Length),
            StringComparison.Ordinal);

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

internal sealed class PlannerAmendmentScopeGrant(
    string path, string reason, bool isContinuation, int briefVersion, string? previousAnswerId,
    OperatorScopeGrantBriefEdit edit, bool briefAlreadyRevised)
{
    internal string Path { get; } = path;
    internal string Reason { get; } = reason;
    internal bool IsContinuation { get; } = isContinuation;
    internal int BriefVersion { get; } = briefVersion;
    internal string? PreviousAnswerId { get; } = previousAnswerId;
    internal bool BriefAlreadyRevised { get; } = briefAlreadyRevised;
    internal string? Edit(string brief) => edit(brief);
}

internal static class PlannerBriefAmendmentAnswer
{
    private static string ScopeGrantReasonPrefix(HumanInputRequestId requestId) =>
        $"Scope grant from human-input request {requestId.Value} for ";

    private static string ScopeGrantIntentMarker(string intentId) => $"\nScope grant answer intent {intentId}.";

    internal static bool HasScopeGrantAnswer(HumanInputRequest request, string intentId) =>
        request.AnswerHistory.Any(answer => answer.AmendmentDisposition == PlannerBriefAmendmentDisposition.Accept &&
            answer.Text.EndsWith(ScopeGrantIntentMarker(intentId), StringComparison.Ordinal));

    private static string ScopeGrantSummary(string[] granted, string[] listed) =>
        $"amendment Scope additions granted: {PlannerBriefAmendmentBriefEditor.DescribePaths(granted)}; " +
        $"remaining: {PlannerBriefAmendmentBriefEditor.DescribePaths(
            listed.Except(granted, PlannerBriefAmendmentBriefEditor.ScopePathComparer).ToArray())}";

    internal static bool HasRemainingScopeGrants(Goal goal, HumanInputRequest request)
    {
        if (PlannerBriefAmendmentBriefEditor.GetScopeOnlyAdditions(request.Amendment!) is not { } listed)
            return false;
        var granted = ReadGrantedPaths(goal, request, listed);
        return granted.Length > 0 && granted.Length < listed.Length;
    }

    internal static bool HasGrantedScopePaths(Goal goal, HumanInputRequest request, string[] listed) =>
        ReadGrantedPaths(goal, request, listed).Length > 0;

    private static string[] ReadGrantedPaths(Goal goal, HumanInputRequest request, string[] listed)
    {
        var granted = new List<string>();
        foreach (var answer in request.AnswerHistory)
        {
            if (answer.AmendmentDisposition != PlannerBriefAmendmentDisposition.Accept ||
                goal.BriefVersions.FirstOrDefault(version => version.Version == answer.BriefVersion)?.Reason is not { } reason ||
                !reason.StartsWith(ScopeGrantReasonPrefix(request.Id), StringComparison.Ordinal))
                continue;

            // The answer's brief version binds the recorded grant to this amendment, including answers
            // written before the amendment's resolution text included grant progress.
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (reason.EndsWith("; " + ScopeGrantSummary(listed, listed), comparison))
                return listed;
            var path = listed.Except(granted, PlannerBriefAmendmentBriefEditor.ScopePathComparer).FirstOrDefault(candidate =>
                reason.EndsWith("; " + ScopeGrantSummary([.. granted, candidate], listed), comparison));
            if (path is not null)
                granted.Add(path);
        }
        return granted.ToArray();
    }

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
        if (scopeGrantEdit?.Target is PlannerAmendmentScopeGrant grant &&
            (grant.BriefVersion != goal.AuthoritativeBrief.Version || grant.PreviousAnswerId != request.AuthoritativeAnswer?.Id))
            throw new PlannerBriefAmendmentAcceptRejectedException(
                "The brief or amendment changed while preparing the scope grant.");
        if (request.IsCompleted && scopeGrantEdit?.Target is not PlannerAmendmentScopeGrant { IsContinuation: true } &&
            kernel.GetPlannerBriefAmendmentRevisionPending(goal.Id)?.RequestId != request.Id)
            throw new PlannerBriefAmendmentAcceptRejectedException(
                "An answered amendment can only be accepted while it is waiting for a brief revision.");

        if (scopeGrantEdit?.Target is PlannerAmendmentScopeGrant { BriefAlreadyRevised: true })
            return;

        var (text, reason) = PlannerBriefAmendmentBriefEditor.Apply(
            goal.AuthoritativeBrief, request.Amendment!, scopeGrantEdit, goal.BriefVersions);
        if (text is null)
            return;
        try
        {
            kernel.ReviseGoalBrief(goal.Id, text, reason ?? note);
        }
        catch (Exception ex) when (ex is GoalBriefRevisionNotAllowedException or GoalBriefRevisionNoChangeException)
        {
            throw new PlannerBriefAmendmentAcceptRejectedException(ex.Message, ex);
        }
    }

    internal static bool TryApplyScopeOnlyAnswer(AgentOrchestratorKernel kernel, Goal goal, HumanInputRequest request,
        string note, string intentId, OperatorScopeGrant grant, Func<OperatorScopeGrantBriefEdit> prepareEdit,
        bool isDecisionReplay, IReadOnlyList<string>? validatedAdditions = null, bool bindBriefToIntent = false)
    {
        var amendment = request.Amendment!;
        if (PlannerBriefAmendmentBriefEditor.GetScopeOnlyAdditions(amendment) is not { } listed)
        {
            if (amendment.Kind == PlannerBriefAmendmentKind.ScopeGrant)
                throw new PlannerBriefAmendmentAcceptRejectedException(PlannerBriefAmendmentBriefEditor.ScopeOnlyNeedsPaths);
            return false;
        }

        var brief = goal.AuthoritativeBrief;
        var previousAnswer = request.AuthoritativeAnswer;
        if (HasScopeGrantAnswer(request, intentId))
            return true;

        var granted = ReadGrantedPaths(goal, request, listed);
        var isContinuation = granted.Length > 0 &&
            previousAnswer?.AmendmentDisposition == PlannerBriefAmendmentDisposition.Accept;
        if (request.IsCompleted && !isContinuation && kernel.GetPlannerBriefAmendmentRevisionPending(goal.Id)?.RequestId != request.Id)
            return false;

        var path = PlannerBriefAmendmentBriefEditor.NormalizeScopePath(grant.Path);
        var comparer = PlannerBriefAmendmentBriefEditor.ScopePathComparer;
        var listedPath = validatedAdditions is null
            ? listed.FirstOrDefault(candidate => comparer.Equals(candidate, path))
            : validatedAdditions.SequenceEqual(listed, comparer) && granted.Length == 0 ? listed.FirstOrDefault() : null;
        if (listedPath is null)
            throw new PlannerBriefAmendmentAcceptRejectedException(
                $"The scope grant `{path}` is not a Scope addition listed by the amendment " +
                $"(listed: {PlannerBriefAmendmentBriefEditor.DescribePaths(listed)}).");
        if (granted.Contains(listedPath, comparer))
        {
            if (isDecisionReplay)
                return true;
            throw new PlannerBriefAmendmentAcceptRejectedException(
                $"The scope grant `{path}` was already granted for this amendment.");
        }
        if (isContinuation &&
            goal.BriefVersions.FirstOrDefault(version => version.Version == previousAnswer!.BriefVersion) is { } previous &&
            previous.Version != brief.Version &&
            !PlannerBriefAmendmentBriefEditor.HasSameDeclaredSection(previous.Text, brief.Text))
            throw new PlannerBriefAmendmentAcceptRejectedException(
                "The declared acceptance criteria changed since the previous grant for this amendment.");

        var covered = PlannerScopeGrantRecordCheck.ReadDeclaredPaths(brief.Text).ToHashSet(comparer);
        covered.Add(listedPath);
        // Keep legacy partial-grant history in grant order until the whole list is covered.
        var summary = ScopeGrantSummary(validatedAdditions is not null || covered.IsSupersetOf(listed)
            ? listed : [.. granted, listedPath], listed);
        var intentMarker = ScopeGrantIntentMarker(intentId);
        var intentReason = bindBriefToIntent ? $"; answer intent {intentId}" : string.Empty;
        var reason = $"{ScopeGrantReasonPrefix(request.Id)}{grant.Purpose?.Trim()}{intentReason}; {summary}";
        // A persisted revision can precede persistence of the answer itself.
        var briefAlreadyRevised = bindBriefToIntent && string.Equals(brief.Reason, reason, StringComparison.Ordinal);
        OperatorScopeGrantBriefEdit edit;
        try
        {
            edit = briefAlreadyRevised ? static _ => null : prepareEdit();
        }
        catch (InvalidOperationException ex)
        {
            throw new PlannerBriefAmendmentAcceptRejectedException(ex.Message, ex);
        }

        var scopeOnlyEdit = new PlannerAmendmentScopeGrant(path, reason, isContinuation, brief.Version, previousAnswer?.Id,
            edit, briefAlreadyRevised);
        var resolution = $"{note.Trim()}\n{summary}{intentMarker}";
        if (request.IsCompleted)
            kernel.SupersedeHumanInput(goal.Id, request.Id, resolution, HumanInputAnswerOrigin.Operator,
                PlannerBriefAmendmentDisposition.Accept, scopeOnlyEdit.Edit);
        else
            kernel.SubmitHumanInput(request.Id, resolution, amendmentDisposition: PlannerBriefAmendmentDisposition.Accept,
                scopeGrantEdit: scopeOnlyEdit.Edit);
        return true;
    }
}
