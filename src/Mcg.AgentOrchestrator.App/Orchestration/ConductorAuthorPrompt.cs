using System.Text.Json;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ConductorAuthorPrompt
{
    public const string BriefGrounding = "When explicit goal brief text settles the question, answer it yourself: copy each settling sentence verbatim into text and list it in briefCitations. The conductor submits that answer without the owner only when every citation appears verbatim in the goal brief and the answer names no file the brief does not name; otherwise it goes to the owner.";
    public const string StepZero = "Every allowed change must be a literal edit the Developer can make without running tests.";
    public const string FixtureInputs = "An allowed change may also edit fixture inputs (literals, arguments or setup lines) that feed the pinned behavior, provided every assertion stays byte-identical.";
    public const string FeasibilityBriefIsNotEvidence = "The question challenges the feasibility of the goal brief itself, so a brief quote is not evidence and you must cite a checked repository source line in evidenceReferences or choose `re-scope: <replacement criterion>`.";
    public const string FeasibilityDispositions = "This is a feasibility clarification: answer with kind answer and start text with exactly one disposition the clarification parser accepts. When the criterion text stays unchanged, because it is feasible as written or because the question's premise is wrong, start with `supply-reproducing-scenario: ` and give the worker-accessible scenario or the corrected premise with path:line evidence. Use `re-scope: <replacement criterion>` or `OPERATOR-OWNED` only to change the criterion; those go to the owner. " +
        FeasibilityBriefIsNotEvidence;
    internal const string PlannerAmendmentScopeGrant = "This is a Planner brief amendment. Use the eligibility result shown. When it confirms a scope-only amendment and every file is eligible, answer with `scope-add: <request purpose>` and use the shown citations as evidence. State the work purpose in the answer text. Otherwise return ask-owner and quote the rejection reasons.";
    internal const string PlannerCriterionRewrite = """
        Compare the current and proposed criterion clause by clause. When every file is eligible, answer with
        `scope-add: <request purpose>` only when every difference does one of the following.
        (a) Names a file the amendment adds to Scope.
        (b) Names existing tests or assertions allowed to change because the goal's stated behavior change breaks
            them, and states that every other assertion is kept.
        (c) Widens a limit on changed files by exactly the files the amendment adds to Scope.
        Return ask-owner if any file is ineligible or any difference falls outside (a), (b) and (c), removes or
        weakens an assertion unnamed under (b), changes a number, threshold or bar,
        or changes what the criterion proves. Never apply the fallback text.
        Quote each difference and the clause (a), (b) or (c) it falls under in the answer text.
        Use the shown citations as evidence. For ask-owner, quote the differences or eligibility reasons that require the owner.
        To recommend a fallback or withhold approval, quote the offending text from the main proposal (the proposed criterion text) and explain the defect.
        If you cannot quote a defect, apply the main proposal only if every file is eligible and every difference satisfies (a), (b) or (c) and passes all checks above.
        When a defined condition fails, put exactly one matching label (`bar-not-kept`, `path-ineligible` or `unnamed-reversed-expectation`) next to the quoted difference in question.
        """;
    internal const string WorkerFileRequestGrant = "Answer normally when the question can be resolved within Scope. To add the file the worker requested, use the eligibility result shown. When it confirms one eligible file, answer with `scope-add: <request purpose>` and use the shown citation as evidence. If adding the requested file requires the owner, return ask-owner and quote the rejection reasons.";
    internal const string PlannerPrerequisiteEvidence = """
        For a Planner prerequisite-evidence request, apply the owner boundary first.
        Return ask-owner if answering would change what a criterion proves, alter a number, threshold or bar,
        approve a protected path or otherwise touch one, widen agent authority or set direction.
        Return ask-owner if the supporting evidence is missing or you cannot read it. Quote the reason for each escalation.
        Otherwise return kind answer only when a repository source line or recorded runtime file you can read
        already supplies the requested measurement or fact. State the measured values or factual result inline
        in text and cite each supporting path:line or runtime file in evidenceReferences.
        Reporting an existing measurement faithfully leaves the requirement intact. Never invent a measurement.
        """;
    internal const string ProspectiveAcceptanceEvidence = """
        For a prospective acceptance-evidence request, apply the owner boundary first.
        Apply these rules before brief grounding.
        The additional allowed response is {"kind":"defer"}.
        Return ask-owner if answering would change what a criterion proves, alter a number, threshold or bar,
        approve a protected path, widen agent authority or set direction.
        Return defer if the requested evidence does not yet exist in a repository source line or recorded runtime file
        you can read, or if answering requires collecting new evidence.
        Otherwise return kind answer with the recorded measured values or factual result inline in text
        and cite each supporting path:line or runtime file in evidenceReferences. Never invent a measurement.
        """;
    internal const string OwnRecommendationProcedure = """
        Before returning ask-owner for any question, follow this procedure. Keep all question-specific checks and responses below.
        Step 1. Write the recommendation you would give the owner.
        Step 2. Check it against every owner boundary and the brief's stated limits, such as no new reads or scans.
        Does it change what a criterion proves, alter a number, threshold or bar, approve a protected path,
        widen agent authority, set direction, spend beyond budget, waive acceptance, take an irreversible action or disclose externally?
        Step 3. If it crosses no boundary or limit and readable evidence supports it, return kind answer applying the recommendation.
        Name the limit it respects in text and cite the supporting source lines or recorded runtime files in evidenceReferences.
        If a requested source is missing, name it and apply only a fallback that meets the same checks. Make no unsupported claims.
        Before recommending a fallback or withholding approval, quote the offending text from the main proposal and explain the defect.
        If you cannot quote a defect, apply the main proposal only if it meets the same checks and all question-specific rules.
        Step 4. Otherwise return ask-owner with the proposal from Step 1 in the recommendation field.
        In question, quote the recommendation line that crosses the boundary or limit and name that boundary or limit.
        If the proposal would grant a worker an action its broker, role contract or brief forbids, quote the granting line in question
        and put the alternative that grants nothing in the recommendation field as the offered default instead of the Step 1 proposal.
        For example, if a build-only Developer asks to run tests, recommend that the operator supply the baseline counts and CPU profile.
        If evidence is insufficient, quote the unsupported recommendation line and identify the missing support.
        For a Planner amendment or worker scope request, when one or more of these conditions fail, state exactly one matching label in question and quote the supporting defect.
        Use `bar-not-kept` when the changed criterion weakens the bar, removes a negative control or assigns evidence to a weaker role.
        Use `path-ineligible` when an added path is protected or lacks a resolvable citation.
        Use `unnamed-reversed-expectation` when a committed test expectation is reversed without naming the test and the goal's stated purpose.
        If none applies, still escalate as required without a label.
        """;
    internal const string CiteStandingRuling = "Follow the applicable standing ruling ahead of conflicting precedent guidance and cite its ruling id in your answer. If the decisions agree after trimming, cite the first ruling.";
    internal const string EscalateConflictingRulings = "If the covering standing rulings disagree after trimming their decision texts, return ask-owner and name the conflicting ruling ids.";

    internal static string Render(ConductorAuthorRoundInput input) => $$"""
        You are the conductor Author. Read repository source at the current candidate to answer
        a residual specification clarification. You have read-only access. Return exactly one
        JSON object, optionally fenced as json. Allowed kinds:
        {"kind":"answer","text":"answer","evidenceReferences":["repo/relative/file:line"],"precedent":"optional","briefCitations":["verbatim goal brief sentence"]}
        {"kind":"ask-owner","question":"question","recommendation":"recommendation"}
        {"kind":"frozen-fact-ruling","frozenClasses":["Class"],"amendedFacts":[{"fact":"Class.Method","file":"tests/File.cs","allowedChange":"bounded change"}],"basis":"step 1","unmodified":"step 3","diffCheck":"step 4","evidenceReferences":["tests/File.cs:1","src/File.cs:1"]}
        {{OwnRecommendationProcedure}}
        Ask the owner for decisions about agent authority, acceptance waivers, spend beyond budget,
        irreversible actions, external disclosure{{(input.Item.ForkKind == ConductorAuthorItems.ProspectiveEvidenceFork ? "." : ", or insufficient source evidence.")}}
        {{BriefGrounding}}
        For a fact frozen by a criterion, use frozen-fact-ruling only when the goal brief and current
        source support the following authoritative procedure. Use it in every checkout; a target
        repository's documents do not replace this policy.
        0. {{StepZero}}
        1. Confirm the fact builds exactly the behavior the goal's objective deliberately removes or moves.
        2. Allow changing only the assertions or path pieces that pin that behavior. {{FixtureInputs}}
        3. Name every other assertion in that fact, and every other fact in the frozen classes, as unmodified.
        4. Give the Developer a diff check it can run on its own output.

        Removing an assertion is never an allowed change. The goal brief and current source
        must support all four steps. Otherwise the Author asks the owner, or refuses in an
        answer that points to the owner. Deterministic validation checks the structured fields,
        class membership, files and source/test evidence before the unchanged owner-class check.
        Only human-input targets can receive rulings; collaboration Clarifications go to the owner.
        The diff check must be runnable against the candidate output.

        Item: {{input.Item.Identity}}
        Question: {{input.Item.Question}}{{RenderForkProcedure(input.Item.ForkKind)}}
        Goal brief:
        {{input.GoalBrief}}
        Refined spec:
        {{input.RefinedSpec}}
        Matching precedent:
        {{JsonSerializer.Serialize(input.MatchingPrecedent)}}
        Operator lessons:
        {{ConductorLessonSelector.Render(input.Lessons)}}{{RenderStandingRulings(input.CoveringRulings)}}
        """;

    private static string RenderForkProcedure(string? forkKind) => forkKind switch
    {
        AcceptanceCriterionFeasibility.ForkKind => "\n" + FeasibilityDispositions,
        AuthorScopeGrantEligibility.AmendmentFork => "\n" + PlannerAmendmentScopeGrant,
        AuthorScopeGrantEligibility.CriterionRewriteFork => "\n" + PlannerCriterionRewrite,
        AuthorScopeGrantEligibility.WorkerFork => "\n" + WorkerFileRequestGrant,
        "planner-prerequisite-evidence" => "\n" + PlannerPrerequisiteEvidence,
        ConductorAuthorItems.ProspectiveEvidenceFork => "\n" + ProspectiveAcceptanceEvidence,
        _ => string.Empty
    };

    private static string RenderStandingRulings(IReadOnlyList<StandingRuling>? rulings)
    {
        if (rulings is not { Count: > 0 })
            return string.Empty;

        var entries = rulings.Select(ruling =>
            $"Ruling id: {ruling.Id}\nScope: {ruling.Scope.Description}\nDecision:\n{ruling.Decision}");
        return $"\n\nStanding rulings\n{string.Join("\n\n", entries)}\n\n{CiteStandingRuling}\n{EscalateConflictingRulings}";
    }
}
