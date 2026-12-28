using System.Text.Json;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record ConductorStewardBriefRevision(
    IReadOnlyList<(string Name, string Path)> Classes, string RouteOutput, string FallbackOutput)
{
    internal string BriefLine => "Planned test classes: " +
        string.Join("; ", Classes.Select(item => $"{item.Name} — {item.Path}")) + ".";
}

internal sealed class ConductorStewardDeterministicRoute(
    IConductorStewardTrackedFileLister? files = null,
    IConductorStewardLaneSubstringResolver? lanes = null)
{
    internal const string RejectionMarker = "[orchestrator Planner output contract rejection]";
    private static readonly Regex MarkerLine = new(
        "^" + Regex.Escape(RejectionMarker) + @"\r?\n", RegexOptions.Multiline | RegexOptions.RightToLeft);
    private static readonly Regex SelectorRefusal = new(
        @"\bselectors match no declared test class:(?<list>[^;\r\n]*?)(?=\.(?:\s|$)|;|\r?$)",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);
    private static readonly Regex QuotedSelector = new(
        """(?:^|,)[ \t]*(?:'(?<name>[^'\r\n]*)'|"(?<name>[^"\r\n]*)")[ \t]*(?=,|$)""",
        RegexOptions.CultureInvariant);

    private static readonly Regex TestProject = new(
        @"(?<![\w./\\-])tests[/\\](?<project>[A-Za-z0-9_.-]+)(?:(?<separator>[/\\])|(?=[\s`'""),;:\]]|$))",
        RegexOptions.CultureInvariant);
    private const string MultipleEvidenceRequests = "Malformed PLANNER_EVIDENCE_REQUEST: exactly one evidence request may be emitted per round.";
    private const string SameLineRule = "Write the disposition and non-empty one-sentence plan summary on the same mapping line: N. maps to <subject>. disposition=planned; plan=<non-empty one-sentence summary>.";
    private const string ConcreteFileRule = "Cite a concrete repository-relative file path that exists at HEAD, without wildcards, or explicitly mark the path as new.";
    private static readonly Regex Unmapped = new(@"\bcriterion (?<number>\d+) is unmapped\b", RegexOptions.CultureInvariant);
    private static readonly Regex MissingPlan = new(@"acceptance criterion (?<number>\d+) with disposition=planned must include a non-empty plan", RegexOptions.CultureInvariant);
    private static readonly Regex Citation = new(
        @"target citation '(?<path>[^']+)' does not exist and is not marked as a new file(?:; source span \[\d+\.\.\d+\)\. Tracked match `(?<tracked>[^`\r\n]+)`)?",
        RegexOptions.CultureInvariant);
    private static readonly Regex AmbiguousCitation = new(@"target citation '(?<path>[^']+)' is ambiguous; at least these repository files match:[ \t]*(?<candidates>[^;\r\n]*)", RegexOptions.CultureInvariant);
    private static readonly Regex QuotedCandidate = new(@"'(?<path>[^']+)'", RegexOptions.CultureInvariant);
    private static readonly Regex Section = new(@"missing required section '(?<section>[^']+)'", RegexOptions.CultureInvariant);
    private static readonly Regex Class = new("Disabled-collection test class ['\"](?<name>[^'\"]+)['\"]", RegexOptions.CultureInvariant);

    internal string? TryBuild(ConductorStewardTrigger trigger, string worktree)
    {
        if (trigger.Kind is ConductorStewardTriggerKind.DeveloperNoChangeWithConfirmedRed or
            ConductorStewardTriggerKind.DeveloperGateReopenNoCommit or
            ConductorStewardTriggerKind.DeveloperReviewerFindingNoCommit)
            return null;
        var text = trigger.Kind switch
        {
            ConductorStewardTriggerKind.ReviewerOrTesterBlockerWithAnswer => BuildAnsweredBlockerText(trigger),
            ConductorStewardTriggerKind.AcceptanceCollectionGuardClass => BuildCollectionText(trigger, worktree),
            _ => BuildPlannerText(trigger, worktree)
        };
        if (string.IsNullOrWhiteSpace(text)) return null;
        return Route(trigger, text);
    }

    private static string Route(ConductorStewardTrigger trigger, string text) =>
        JsonSerializer.Serialize(new
        {
            kind = "route",
            targetTaskId = trigger.TaskId,
            cause = "ContractClarification",
            reversibility = "reversible",
            text,
            instruction = text,
            evidenceReferences = Array.Empty<string>()
        });

    internal ConductorStewardBriefRevision? TryBuildBriefRevision(
        ConductorStewardTrigger trigger, string worktree, string brief)
    {
        if (trigger.Kind != ConductorStewardTriggerKind.PlannerOutputContractRejected || files is null)
            return null;

        var evidence = LastRejectionPayload(trigger.Evidence) ?? trigger.Evidence;
        var names = SelectorRefusal.Matches(evidence).SelectMany(SelectorNames).Distinct(StringComparer.Ordinal).ToArray();
        if (names.Length == 0 || !names.All(PlannerCommandSelectorValidation.IsClassSelector) ||
            names.All(name => brief.Contains(name, StringComparison.Ordinal)))
            return null;

        var projects = TestProject.Matches(brief)
            .Where(match => match.Groups["separator"].Success ||
                !Regex.IsMatch(match.Value.TrimEnd('.'), @"\.(cs|csproj|md|json|sln)$", RegexOptions.IgnoreCase))
            .Select(match => match.Groups["project"].Value.TrimEnd('.'))
            .Where(project => project.Length > 0)
            .Distinct(StringComparer.Ordinal).ToArray();
        if (projects.Length != 1) return null;

        try
        {
            if (names.Any(name => files.MatchingFiles(worktree, name).Count != 0)) return null;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return null;
        }

        var fallback = TryBuild(trigger, worktree);
        if (fallback is null) return null;
        var classes = names.Select(name => (name, $"tests/{projects[0]}/{name}.cs")).ToArray();
        var text = $"The brief now names these new test classes with their paths: {string.Join(", ", names)}. " +
            "Use these selectors and replan.";
        return new(classes, Route(trigger, text), fallback);
    }

    private static IEnumerable<string> SelectorNames(Match refusal) =>
        QuotedSelector.Matches(refusal.Groups["list"].Value)
            .Select(match => match.Groups["name"].Value)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal);

    private static string? BuildAnsweredBlockerText(ConductorStewardTrigger trigger)
    {
        var blocker = trigger.EvidenceReferences.FirstOrDefault(reference => reference.StartsWith("blocker=", StringComparison.Ordinal))?["blocker=".Length..];
        var answer = trigger.EvidenceReferences.FirstOrDefault(reference => reference.StartsWith("clarification-answer=", StringComparison.Ordinal))?["clarification-answer=".Length..];
        if (string.IsNullOrWhiteSpace(blocker) || string.IsNullOrWhiteSpace(answer)) return null;
        return $"Resolve the Reviewer/Tester blocker on candidate {trigger.CandidateSha}: {blocker}\n" +
               $"Apply this authoritative clarification answer:\n{answer}\nRecheck the affected acceptance criteria.";
    }

    internal static string? LastRejectionPayload(string evidence)
    {
        var marker = MarkerLine.Match(evidence);
        return marker.Success ? evidence[(marker.Index + marker.Length)..] : null;
    }

    private string? BuildPlannerText(ConductorStewardTrigger trigger, string worktree)
    {
        var evidence = trigger.Evidence;
        var marker = evidence.LastIndexOf(RejectionMarker, StringComparison.Ordinal);
        var standaloneMarker = marker >= 0 &&
            (marker == 0 || evidence[marker - 1] == '\n') &&
            (evidence[(marker + RejectionMarker.Length)..].StartsWith("\n", StringComparison.Ordinal) ||
             evidence[(marker + RejectionMarker.Length)..].StartsWith("\r\n", StringComparison.Ordinal));
        if (marker >= 0) evidence = evidence[(marker + RejectionMarker.Length)..];
        if (string.IsNullOrWhiteSpace(evidence)) return null;
        if (trigger.Kind == ConductorStewardTriggerKind.PlannerOutputContractRejected && standaloneMarker &&
            string.Equals(evidence.Trim(), MultipleEvidenceRequests, StringComparison.Ordinal))
            return "Historical Planner contract recovery: the retained rejection used the former single-request protocol. " +
                "Mandatory read: read the complete rejected plan in the authoritative task/rejected-planner/stdout context artifact. " +
                "Preserve the research sections, source findings, " +
                "and every criterion mapping; change only evidence-directive formatting. " +
                "Emit a separate PLANNER_EVIDENCE_REQUEST JSON-object line for each distinct criterion_index/evidence_key requirement. " +
                "Retain each owner, availability, needed, reason, store/store_ref and exact ordered test selections, preserving their spelling. " +
                "Do not combine distinct Acceptance identities even when their test selections can run together. " +
                "Keep Operator obligations tracked as separate evidence directives with their required proof and pending status. " +
                "Clarify genuine payload conflicts or uncertain ownership through the existing clarification/escalation procedure; " +
                "never drop a requirement, guess a merge or invent evidence. " +
                "Self-check before resubmitting: validate the whole batch against the current schema and bounds " +
                "(at most 16 evidence lines and 64 KiB combined UTF-8 payload); none is valid only alone, " +
                "and substantive HUMAN_INPUT cannot accompany substantive evidence directives. " +
                "Compare every original identity, owner and payload with the resubmission, including the exact Acceptance selection union. " +
                "Confirm all research and mappings remain " +
                "and no pending test, review or Operator check is described as executed.";
        var corrections = new List<string>();
        var section = Section.Match(evidence);
        if (section.Success)
            corrections.Add($"Missing required section '{section.Groups["section"].Value}'. Include that exact heading and its substantive content. Required headings are premise validity; acceptance criterion mapping; target seams and symbols; ownership and lifecycle; integration seams; verification commands and classes; risks and stop conditions; external and edge contracts. Offending diagnostic: '{section.Value}'.");
        var unmapped = Unmapped.Match(evidence);
        if (unmapped.Success)
        {
            var number = unmapped.Groups["number"].Value;
            var unparsed = Regex.Match(evidence, @"was not parsed as a mapping: '(?<line>[^']*)'", RegexOptions.CultureInvariant);
            corrections.Add($"Acceptance criterion {number} is unmapped. {SameLineRule}" +
                (unparsed.Success ? $" Offending line: '{unparsed.Groups["line"].Value}'." : string.Empty));
        }
        var missingPlan = MissingPlan.Match(evidence);
        if (missingPlan.Success)
        {
            var number = missingPlan.Groups["number"].Value;
            corrections.Add($"Acceptance criterion {number} with disposition=planned must include a non-empty plan. {SameLineRule}");
        }
        var resolved = ReadResolvedCitation(evidence);
        var citation = Citation.Match(evidence);
        var tracked = citation.Groups["tracked"];
        if (resolved is not null || tracked.Success)
        {
            var path = resolved?.Citation ?? citation.Groups["path"].Value;
            corrections.Add(WithPlanLine($"Offending target citation: '{path}'. " +
                $"The tracked path '{resolved?.CanonicalPath ?? tracked.Value}' is unavailable as an existing target in this checkout. " +
                $"Verify that path before citing it. {ConcreteFileRule} {SameLineRule}",
                PlannerRejectionPlanLine.ForCitation(evidence, path)));
        }
        else if (citation.Success)
        {
            if (files is null) return null;
            var path = citation.Groups["path"].Value;
            var stem = CitationStem(path);
            var planLine = PlannerRejectionPlanLine.ForCitation(evidence, path);
            var correction = $"Offending target citation: '{path}'. {ConcreteFileRule} {SameLineRule}";
            if (stem.Length == 0)
            {
                if (planLine is null) return null;
            }
            else
            {
                IReadOnlyList<string> matches;
                try { matches = files.MatchingFiles(worktree, stem); }
                catch (Exception) { return null; }
                correction += " " + (matches.Count == 0
                    ? $"No tracked file matches the cited stem '{stem}'. That means the cited text is not a repository file: remove the backticks and describe it in prose, or mark it as a new file if the plan creates it."
                    : $"Tracked files matching the cited stem '{stem}': {string.Join(", ", matches)}.");
            }
            corrections.Add(WithPlanLine(correction, planLine));
        }
        foreach (var ambiguous in ReadAmbiguousCitations(evidence))
        {
            var usable = ambiguous.UsableCandidates ?? ambiguous.Candidates;
            var paths = usable.Length > 0 ? usable : ambiguous.Candidates;
            var alternatives = paths.Select(PlannerOutputContract.ExplicitCitationPath)
                .Select(path => path.Contains('\'') ? $"`{path}`" : $"'{path}'");
            var listedPaths = string.Join(", ", alternatives);
            var instruction = usable.Length > 0
                ? $"Cite exactly one of these full repository-relative paths on the same mapping line: {listedPaths}."
                : $"Check the tracked matches {listedPaths}. None can be cited as an existing target in this checkout.";
            corrections.Add(WithPlanLine(
                $"Offending ambiguous target citation: '{ambiguous.Citation}'. {instruction} {ConcreteFileRule} {SameLineRule}",
                PlannerRejectionPlanLine.ForCitation(evidence, ambiguous.Citation)));
        }
        if (trigger.Kind == ConductorStewardTriggerKind.PlannerOutputContractRejected)
        {
            foreach (Match refusal in SelectorRefusal.Matches(LastRejectionPayload(trigger.Evidence) ?? evidence))
            {
                var selectors = SelectorNames(refusal)
                    .Select(name => $"'{name}'").ToArray();
                if (selectors.Length == 0) continue;
                corrections.Add($"Unmatched test selectors: {string.Join(", ", selectors)}. " +
                    "Replace each with a declared test class or an exact Class.Method. " +
                    "For a new class this goal creates, name the class with its tests/ path in the brief " +
                    "or in a PLANNER_BRIEF_AMENDMENT request, then replan.");
            }
        }
        return corrections.Count == 0 ? null : string.Join(" ", corrections);
    }

    private static string WithPlanLine(string correction, PlannerRejectionPlanLine? planLine) =>
        planLine is null ? correction :
            $"{correction} Offending plan line {planLine.Number}: '{planLine.Text}'. " +
            "Rewrite any backticked pattern containing a wildcard, or a root-relative string value, in words or label it as a string value beside its full repository path.";

    private static PlannerOutputContract.ResolvedCitationEvidence? ReadResolvedCitation(string evidence)
    {
        var prefix = PlannerOutputContract.ResolvedCitationEvidencePrefix;
        var encoded = evidence.Split('\n').FirstOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal));
        if (encoded is null) return null;

        PlannerOutputContract.ResolvedCitationEvidence? resolved;
        try { resolved = JsonSerializer.Deserialize<PlannerOutputContract.ResolvedCitationEvidence>(encoded[prefix.Length..]); }
        catch (JsonException) { return null; }

        return resolved is not null && !string.IsNullOrWhiteSpace(resolved.Citation) &&
            !string.IsNullOrWhiteSpace(resolved.CanonicalPath) ? resolved : null;
    }

    private static IEnumerable<PlannerOutputContract.AmbiguousCitationEvidence> ReadAmbiguousCitations(string evidence)
    {
        var prefix = PlannerOutputContract.AmbiguousCitationEvidencePrefix;
        var encoded = evidence.Split('\n').FirstOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal));
        if (encoded is not null)
        {
            PlannerOutputContract.AmbiguousCitationEvidence? ambiguity;
            try { ambiguity = JsonSerializer.Deserialize<PlannerOutputContract.AmbiguousCitationEvidence>(encoded[prefix.Length..]); }
            catch (JsonException) { yield break; }

            if (ambiguity is { Candidates.Length: > 0 } && !string.IsNullOrWhiteSpace(ambiguity.Citation) &&
                ambiguity.Candidates.All(path => !string.IsNullOrWhiteSpace(path)) &&
                (ambiguity.UsableCandidates is null || ambiguity.UsableCandidates.All(path =>
                    ambiguity.Candidates.Contains(path, StringComparer.Ordinal))))
            {
                yield return ambiguity;
            }
            yield break;
        }

        // Retained rejection notes written before the structured evidence line.
        foreach (Match ambiguous in AmbiguousCitation.Matches(evidence))
        {
            var candidates = QuotedCandidate.Matches(ambiguous.Groups["candidates"].Value)
                .Select(match => match.Groups["path"].Value)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .ToArray();
            if (candidates.Length > 0)
                yield return new(ambiguous.Groups["path"].Value, candidates);
        }
    }

    private string? BuildCollectionText(ConductorStewardTrigger trigger, string worktree)
    {
        var className = trigger.EvidenceReferences.FirstOrDefault(reference => reference.StartsWith("offending-class=", StringComparison.Ordinal))?["offending-class=".Length..]
            ?? Class.Match(trigger.Evidence).Groups["name"].Value;
        var collection = trigger.EvidenceReferences.FirstOrDefault(reference => reference.StartsWith("collection=", StringComparison.Ordinal))?["collection=".Length..];
        if (string.IsNullOrWhiteSpace(className) || string.IsNullOrWhiteSpace(collection) || lanes is null) return null;
        string? substring;
        try { substring = lanes.RequiredSubstring(worktree, collection); }
        catch (Exception) { return null; }
        return string.IsNullOrWhiteSpace(substring) ? null :
            $"Disabled-collection test class '{className}' belongs to collection '{collection}'. Rename the class so its name contains the acceptance-lane substring '{substring}', then check the collection guard.";
    }

    private static string CitationStem(string citation)
    {
        var path = Regex.Split(citation, @"::|#L\d+|:\d+")[0].Replace('\\', '/');
        return Path.GetFileNameWithoutExtension(path).Trim('*', '?');
    }
}
