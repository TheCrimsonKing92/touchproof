using System.Text.Json;

namespace Mcg.AgentOrchestrator.Core;

public sealed record HumanInputDirective(
    string Question,
    string QuestionFingerprint,
    string? BlockerFingerprint = null,
    HumanWaitKind Kind = HumanWaitKind.SpecClarification,
    string? EvidenceOwner = null,
    PlannerEvidenceStoreReference? StoreReference = null,
    IReadOnlyList<string>? TestNames = null,
    PlannerEvidencePayload? PlannerEvidence = null,
    int? AmendmentCriterionIndex = null,
    string? AmendmentProposedText = null,
    PlannerBriefAmendmentKind AmendmentKind = PlannerBriefAmendmentKind.CriterionReplacement);

public sealed record HumanInputDirectiveParseResult(HumanInputDirective? Directive, string? Diagnostic)
{
    public bool IsMalformed => !string.IsNullOrWhiteSpace(Diagnostic);
    // Singular callers must never accidentally consume the first item of a batch.
    public IReadOnlyList<HumanInputDirective> Directives { get; init; } = Directive is null ? [] : [Directive];
    public int EvidenceLineCount { get; init; }

    public bool Equals(HumanInputDirectiveParseResult? other) => other is not null &&
        Directive == other.Directive && Diagnostic == other.Diagnostic && EvidenceLineCount == other.EvidenceLineCount &&
        Directives.SequenceEqual(other.Directives);

    public override int GetHashCode() => HashCode.Combine(Directive, Diagnostic, EvidenceLineCount);
}

public static class AgentOutputDirectives
{
    internal const int FindingClassDirectiveVersion = 1;

    private const string FindingClassDirective = "findings: <one-line JSON array of {stable_id,state:open|resolved,severity:blocking|advisory,class_id:none|dispositive-misclassification,category:spec-compliance|spec-defect|correctness|test-evidence|test-coverage|code-quality|operator-owned|acceptance-owned,location:{file,region,hunk?},description,evidence_request?:{selections:[{test_project,test_class}]}}; severity is required; Reviewer findings require class_id and a registered blocking class cannot be advisory; open blocking test-evidence requires evidence_request for Tester and Reviewer; [] when none>";

    public static int? GetFindingContractVersion(TaskBriefSource source, TaskBrief preparedPrompt)
    {
        if (source.Role is not (AgentRole.Reviewer or AgentRole.Tester) ||
            source.Segments.FirstOrDefault(segment =>
                segment.Lines.Contains("## Instructions", StringComparer.Ordinal)) is not { } instructions ||
            !instructions.Lines.Contains(FindingClassDirective, StringComparer.Ordinal))
        {
            return null;
        }

        using var reader = new StringReader(preparedPrompt.Content);
        while (reader.ReadLine() is { } line)
        {
            if (string.Equals(line, FindingClassDirective, StringComparison.Ordinal))
                return FindingClassDirectiveVersion;
        }

        return null;
    }

    internal static IReadOnlyList<string>? ResolveHumanInputTestNames(
        string? authoritativeOutput, AgentRole role, string question, IReadOnlyList<string>? parsedNames)
    {
        // Full stdout may include an ingested Planner plan. Recover names only for the
        // request already identified in the worker decision stream, never a new request.
        if (authoritativeOutput is { } fullOutput)
        {
            // The durable receipt repeats the plan, including its evidence directives.
            // Those copies are artifact content, not additional worker requests.
            var receiptStart = fullOutput.IndexOf("<!-- MCG_DURABLE_PLANNER_PLAN:BEGIN -->", StringComparison.Ordinal);
            if (receiptStart >= 0)
            {
                fullOutput = fullOutput[..receiptStart];
            }
            var fullDirective = ParseHumanInputRequest(fullOutput, role).Directives
                .SingleOrDefault(item => string.Equals(item.Question, question, StringComparison.Ordinal));
            if (fullDirective is { Kind: HumanWaitKind.ProspectiveAcceptanceEvidence } &&
                string.Equals(fullDirective.Question, question, StringComparison.Ordinal))
                return fullDirective.TestNames;
        }
        return parsedNames;
    }

    internal const string PlannerResponseFormat =
        "Planner: print the complete decision-changing plan in stdout before WORKER_RESULT; stdout is authoritative. " +
        "Artifacts are optional fallbacks if stdout parsing fails; a summary or private model-home file path alone is invalid. " +
        "Use these exact substantive headings: ## Premise validity; ## Acceptance criteria mapping; ## Target seams and symbols; " +
        "## Ownership and lifecycle; ## External and edge contracts; ## New files; ## Integration seams; ## Verification commands and classes; ## Risks and stop conditions. " +
        "Under ## New files, list each created path in backticks followed by " + NewFileCitationMarkerRule.ParenthesizedMarker + ", or write No files are created. " +
        "Mark only missing backticked paths (slash or extension) at first use with " + NewFileCitationMarkerRule.ParenthesizedMarker + ". " +
        "Map every numbered acceptance criterion, and state valid/invalid premise evidence, backticked file/symbol citations, the owner/lifecycle decision, external and unhappy-path contracts, integration sequence, " +
        "For every criterion mapping use `disposition=planned; plan=<mapping>` or `disposition=undecidable; would-settle=<evidence>; required-source=<producer/store>; unavailable-because=<reason>`. " +
        "Example: `1. disposition=planned; plan=<one sentence>`. " +
        "Use bare criterion number followed by a period. " +
        "`plan=`: non-empty one-sentence summary on that same line; detail bullets that follow must not begin with a digit and a period. " +
        "An undecidable criterion does not block other criteria and requires `blockers: none` when no operator action is needed. " +
        "Repeat `PLANNER_EVIDENCE_REQUEST:` JSON-object lines per criterion_index/evidence_key (max 16 lines/65536 UTF-8 payload bytes total). " +
        "Mix historical/future Acceptance/Operator items; none only alone; no substantive HUMAN_INPUT. " +
        "Each object requires criterion_index, evidence_key, availability, needed, and reason; needed is a non-empty string naming the evidence, never true or false. " +
        "In that directive criterion_index is the 1-based criterion number used on the mapping lines, so the first criterion is 1; this differs from the 0-based criterion_index of criteria_verdicts. " +
        "For an orchestrator record, add store_ref as <kind>:<locator>[#<selector>]. " +
        "store_ref alone suffices; omitted store uses its kind. " +
        "Unreadable store: availability=retrievable plus store. Never-recorded: prefer undecidable; operator action requires availability=never-recorded, no store. " +
        "Prerequisites block now; future obligations: availability=post-implementation plus owner, no store, never claim execution. " +
        "Landed build/live host only: availability=post-landing, owner=operator, no store/tests or landing hold. ";

    internal const string PlannerResponseValidation =
        "Host alone binds goal/task/dispatch brief version. Invalid batch/identity conflicts or out-of-range criteria reject all; fix diagnostics and replan. " +
        "PLANNER_BRIEF_AMENDMENT: JSON line per criterion that needs amending (at most one per criterion): criterion_index (1-based), defect, evidence (path:line), proposed_text, optional fallback_text, " +
        "kind: criterion_replacement (default) or scope_grant; " +
        "report the amendment in blockers; re-emit evidence lines after the ruling (only the owner questions). " +
        "backticked verification commands with TEST-VERIFIABLE or REAL-WORLD-DEPENDENT, and explicit stop conditions. " +
        "Cited repository paths must exist unless explicitly marked as a new file to create. " +
        "Cite each path as a backticked concrete repository-relative file, never a wildcard pattern. Verify each cited path with `git ls-files <path>` before finishing, unless it is marked as a new file. " +
        "Example `src/Mcg.AgentOrchestrator.Execution/Persistence/SqliteOrchestratorStateRepository.AttentionReads.cs:43`. " +
        "Describe a runtime output, a file name pattern, or a conventional path this repository lacks in prose, not in backticks. " +
        "Mark a new file with the exact token `" + NewFileCitationMarkerRule.ParenthesizedMarker + "` or `" + NewFileCitationMarkerRule.DashMarker + "` immediately after its backticked path, " +
        "or use `" + NewFileCitationMarkerRule.DescriptiveMarkerStart + "` followed by up to three descriptive words and an artifact-kind noun (`store`, `class`, `record`, `interface`, `test`, `fixture`, `script`, `document`, or `receipt`) that ends the clause. " +
        "The descriptive form must end at a period, semicolon, or the end of the line. Alternatively, use the words '" + NewFileCitationMarkerRule.NewFileWords + "', '" +
        NewFileCitationMarkerRule.CreateVerb + "', or '" + NewFileCitationMarkerRule.AddVerb + "' within 24 characters before the path containing no other backtick. " +
        "One marker per path covers every later mention of that same resolved path anywhere in the plan. " +
        NewFileCitationMarkerRule.LabelGuidance + " " +
        NewFileCitationMarkerRule.ExemplarLine + ". " +
        "No globs: add `(fixture path)` (dir) or `(string value)`. " +
        "To cite a symbol, use a double colon such as `Path/File.cs::SymbolName`, or `Path/File.cs:123`, or `Path/File.cs#L12`; " +
        "a single colon before a symbol name is not recognised and the whole string is then treated as a file path that does not exist. ";

    public const string PlannerStandingRules =
        "The literal text `disposition=` may appear only on mapping lines. " +
        "Only mapping lines may begin with a digit and a period. " +
        "Required sections must not contain the marker words `placeholder`, `TBD` or `TODO`. " +
        "Cite the root readme as `./README.md`; a bare `README.md` is rejected as ambiguous.";

    private static readonly string[] NoHumanInputMarkers = ["none", "no", "not needed", "no input needed"];
    private static readonly string[] BaseWorkerResultFields =
        ["files", "commands", "tests", "blockers", "model_fit", "skills", "confidence"];

    public static IReadOnlyList<string> WorkerResultTemplateLines =>
        WorkerResultTemplateLinesForRole(null);

    public const string WorkerWriteDenialExample = "blockers: exact-blocker - write-denials [{\"kind\":\"filesystem-write-denied\",\"path\":\"src/Feature.cs\",\"osDiagnostic\":\"Access is denied. (os error 5)\"},{\"kind\":\"filesystem-write-denied\",\"path\":\"src/Other.cs\",\"osDiagnostic\":\"Access is denied. (os error 5)\"}]";

    public const string WorkerWriteDenialGuidance =
        "Developer: for multiple denied writes, use one exact-blocker write-denials JSON array on the blockers line, with 1-8 entries. " +
        "For each entry assert kind=filesystem-write-denied, its exact worktree-relative path including directory (or absolute path), and the actual nonempty OS diagnostic in osDiagnostic. " +
        "JSON-escape paths and diagnostics; keep each path within 1024 characters, each diagnostic within 2048 characters, and the blockers value within 16384 characters. " +
        "Report every denied target once. Use the actual attempted paths and diagnostics in this example: " + WorkerWriteDenialExample +
        " The host independently establishes target labels and actual Low execution. Existing single-target Cannot write <path> reports remain supported.";

    public static IReadOnlyList<string> WorkerResultTemplateLinesForRole(AgentRole? role, string? contextDirectory = null,
        ProjectStack? stack = ProjectStack.Dotnet, IReadOnlyList<string?>? testCheckCommands = null)
    {
        var lines = new List<string>();
        if (role == AgentRole.Developer)
        {
            lines.Add(
                "Developer: set `assigned_scope_complete` to `true` only when your assigned implementation is complete; `false` requests bounded revision and excludes later Acceptance/operator evidence.");
            lines.Add("Developer: if the build host returned a queue deadline, a compile deadline or an apparatus failure and printed no compiler error, that is not a code blocker; finish the edits, put the host message and invocation id in `commands`, keep `blockers: none`, and set `assigned_scope_complete` from the edits alone; the conductor then builds the candidate.");
            // File-access workers receive the complete procedure in the existing standing-rules artifact.
            if (string.IsNullOrWhiteSpace(contextDirectory))
                lines.Add(WorkerWriteDenialGuidance);
        }
        else if (role == AgentRole.Planner)
        {
            var selectors = GateTestSelectorForm.DirectiveSentence(stack, testCheckCommands);
            lines.Add(string.IsNullOrWhiteSpace(contextDirectory)
                ? PlannerResponseFormat + selectors + PlannerResponseValidation + PlannerStandingRules
                : "Planner: Print the complete plan to stdout before WORKER_RESULT. Read " +
                    WorkerStandingRules.ContextReference(AgentRole.Planner) +
                    " in the context directory for plan headings, criterion mappings, evidence directives, and repository citations. " +
                    selectors);
        }
        else if (role == AgentRole.Researcher)
        {
            lines.Add(
                "Researcher: print the complete evidence-backed research artifact in stdout before WORKER_RESULT. " +
                "Use these exact substantive headings: ## Current source findings; ## Prior goal evidence; " +
                "## Upstream capabilities; ## Likely seams and risks. A summary or provider-private path alone is invalid.");
        }

        lines.Add("WORKER_RESULT:");
        lines.AddRange(WorkerResultFieldTemplateLinesForRole(role));
        lines.Add("END_WORKER_RESULT");
        return lines;
    }

    public static IReadOnlyList<string> WorkerResultFieldNames => BaseWorkerResultFields;

    public static IReadOnlyList<string> RequiredWorkerResultFieldNamesForRole(AgentRole role) =>
        role switch
        {
            AgentRole.Researcher => [.. BaseWorkerResultFields, "citations"],
            AgentRole.Reviewer => [.. BaseWorkerResultFields, "findings", "touched_anchors", "criteria_verdicts", "verdict"],
            _ => BaseWorkerResultFields
        };

    private static IReadOnlyList<string> WorkerResultFieldTemplateLinesForRole(AgentRole? role)
    {
        var lines = new List<string>
        {
            "files: <comma-separated changed files or none>",
            "commands: <commands run or none>",
            "tests: <pass|fail|not-run|deferred|inconclusive - token first, then current-round evidence>",
            "commit: <commit sha or none>",
            role == AgentRole.Reviewer
                ? "blockers: <none - token first when verdict is pass; otherwise one complete semicolon-delimited token per open blocking finding, each with file:line, severity blocking, and a violated acceptance criterion; no literal semicolons inside a token; blank is invalid; advisory findings belong only in findings>"
                : "blockers: <none|premise-invalid - fact and evidence (Planner/Researcher/Developer/Tester)|exact-blocker - token first; blank is invalid; put deferred-verification notes in tests>"
        };

        if (role == AgentRole.Researcher)
        {
            lines.Add("citations: <repository files, docs, or evidence sources used>");
        }
        else if (role == AgentRole.Developer)
        {
            lines.Add("assigned_scope_complete: <true|false>");
            lines.Add("criteria_self_check: <one-line JSON array, one entry per refined criterion: {criterion_index,status:proven|not-owned|unmet,evidence}; zero-based like criteria_verdicts; evidence <=200 chars: proven=test class.method + why its assertion fails without this round's change, not-owned=named owner role, unmet=missing work; whole field <3500 chars; [] when no refined criteria>");
            lines.Add($"reach_check: <optional one-line JSON array of {{symbol,reference,disposition}}; max {DeveloperReachCheck.MaxEntries} entries and {DeveloperReachCheck.MaxUtf8Bytes} UTF-8 bytes; [] allowed; omit and explain in report prose if still over the limits>");
        }
        else if (role is AgentRole.Reviewer or AgentRole.Tester)
        {
            lines.Add(FindingClassDirective);
            lines.Add("touched_anchors: <one-line JSON array of {file,region,hunk?} for prior finding anchors touched by this round's diff; [] when none>");
            if (role == AgentRole.Reviewer)
            {
                lines.Add("criteria_verdicts: <one-line JSON array of {criterion_index,verdict:met|not-met|not-verifiable,evidence}; [] when the goal has no refined acceptance criteria>");
                lines.Add("verdict: <pass|needs-work|fail>");
            }
        }

        lines.AddRange(
        [
            "model_fit: <provider/model - adequate|overkill|underpowered - task shape - reason>",
            "skills: <selected skills used or none>",
            "confidence: <high|medium|low>"
        ]);

        return lines;
    }

    public static string? TryParseHumanInputRequest(string output)
        => ParseHumanInputRequest(output).Directive?.Question;

    public static HumanInputDirectiveParseResult ParseHumanInputRequest(
        string output, AgentRole? role = null, Func<string, IReadOnlyList<string>?>? trackedFileLookup = null,
        string? briefText = null)
    {
        var receiptStart = output.IndexOf("<!-- MCG_DURABLE_PLANNER_PLAN:BEGIN -->", StringComparison.Ordinal);
        if (receiptStart >= 0) output = output[..receiptStart];
        var lines = output.Split(["\r\n", "\n"], StringSplitOptions.None);
        var evidenceLines = lines.Select(line => line.Trim())
            .Where(line => line.StartsWith("PLANNER_EVIDENCE_REQUEST:", StringComparison.OrdinalIgnoreCase))
            .Select(line => line["PLANNER_EVIDENCE_REQUEST:".Length..].Trim()).ToArray();
        var question = lines.Select(line => TryReadDirective(line.Trim(), "HUMAN_INPUT:") ??
            TryReadDirective(line.Trim(), "HUMAN INPUT:")).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        var amendment = PlannerBriefAmendmentRequest.TryParse(lines, trackedFileLookup, briefText);
        if (amendment is not null && role is { } emitter && emitter != AgentRole.Planner)
            return new(null, $"PLANNER_BRIEF_AMENDMENT may only be emitted by Planner. Emitting role: {emitter}.");
        if (amendment is { IsMalformed: true }) return amendment;
        if (amendment is not null && evidenceLines.Length == 0)
            return PlannerBriefAmendmentRequest.Resolve(amendment, question);
        if (evidenceLines.Length == 0)
            return new(question is null ? null : new HumanInputDirective(question,
                HumanInputRequest.BuildQuestionFingerprint(question)), null);
        if (role is not null && role != AgentRole.Planner || evidenceLines.Length > 1 && role is null && amendment is null)
            return new(null, "PLANNER_EVIDENCE_REQUEST is valid only for the Planner role");
        if (evidenceLines.Length > 16 || evidenceLines.Sum(value => (long)System.Text.Encoding.UTF8.GetByteCount(value)) > 65536)
            return MalformedEvidenceRequest("batch exceeds 16 lines or 65536 UTF-8 payload bytes; split the requirements in a new planning round");
        var requests = new List<HumanInputDirective>();
        foreach (var json in evidenceLines)
        {
            var parsed = ParsePlannerEvidenceRequest(json);
            if (parsed.IsMalformed) return parsed;
            if (parsed.Directive is null)
            {
                if (evidenceLines.Length > 1)
                    return MalformedEvidenceRequest("none is valid only alone; omit none when emitting evidence requests");
                continue;
            }
            requests.Add(parsed.Directive);
        }
        if (question is not null && requests.Count > 0 && (role != AgentRole.Planner || amendment is not null))
            return MalformedEvidenceRequest("substantive HUMAN_INPUT and Planner evidence are ambiguous; use evidence lines for every requirement");
        var validated = PlannerEvidenceRequestMerger.TryMerge(requests)!;
        if (validated.IsMalformed) return validated;
        if (amendment is not null) return PlannerBriefAmendmentRequest.Resolve(amendment, question);
        if (question is not null)
        {
            var clarification = new HumanInputDirective(question, HumanInputRequest.BuildQuestionFingerprint(question));
            if (requests.Count == 0) return new(clarification, null);
            return new(null, null)
            {
                Directives = [clarification, .. validated.Directives],
                EvidenceLineCount = evidenceLines.Length
            };
        }
        if (requests.Count == 0) return new(null, null);
        return validated with { EvidenceLineCount = evidenceLines.Length };
    }
    internal static HumanInputDirectiveParseResult ParsePlannerEvidenceRequest(string json)
    {
        if (json.StartsWith("none", StringComparison.OrdinalIgnoreCase) &&
            (json.Length == 4 || char.IsWhiteSpace(json[4]) || char.IsPunctuation(json[4])))
        {
            return new HumanInputDirectiveParseResult(null, null);
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return MalformedEvidenceRequest("payload must be a JSON object");
            }

            var root = document.RootElement;
            if (root.TryGetProperty("brief_version", out _) || root.TryGetProperty("BriefVersion", out _) ||
                root.TryGetProperty("goal_id", out _) || root.TryGetProperty("task_id", out _))
                return MalformedEvidenceRequest("goal, task and brief version are host-bound; omit worker provenance claims");
            if (root.TryGetProperty("criterion_index", out var criterionIndexProperty) &&
                criterionIndexProperty.ValueKind == JsonValueKind.Number &&
                criterionIndexProperty.TryGetInt32(out var nonPositiveIndex) &&
                nonPositiveIndex <= 0)
            {
                return MalformedEvidenceRequest(
                    "criterion_index is the 1-based criterion number from the mapping lines; use 1 for the first criterion");
            }

            if (root.TryGetProperty("needed", out var neededProperty) &&
                neededProperty.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return MalformedEvidenceRequest(
                    "needed must be a non-empty JSON string that names the evidence, not true or false");
            }

            if (!TryGetPositiveInt(root, "criterion_index", out var criterionIndex) ||
                !TryGetRequiredString(root, "evidence_key", out var evidenceKey) ||
                !TryGetRequiredString(root, "availability", out var availability) ||
                !TryGetRequiredString(root, "needed", out var needed) ||
                !TryGetRequiredString(root, "reason", out var reason))
            {
                return MalformedEvidenceRequest(
                    "criterion_index must be positive and evidence_key, availability, needed, and reason must be non-empty");
            }

            IReadOnlyList<string>? testNames = null;
            if (root.TryGetProperty("tests", out var tests))
            {
                if (!availability.Equals("post-implementation", StringComparison.OrdinalIgnoreCase))
                    return MalformedEvidenceRequest("tests requires availability=post-implementation");
                if (tests.ValueKind != JsonValueKind.Array || tests.GetArrayLength() == 0 ||
                    tests.EnumerateArray().Any(test =>
                        test.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(test.GetString())))
                    return MalformedEvidenceRequest("tests must be a non-empty array of non-empty strings");
                testNames = tests.EnumerateArray().Select(test => test.GetString()!).ToArray();
            }

            string? repository = null;
            if (root.TryGetProperty("repository", out var repositoryProperty) && repositoryProperty.ValueKind != JsonValueKind.Null)
            {
                if (repositoryProperty.ValueKind != JsonValueKind.String)
                    return MalformedEvidenceRequest("repository must be a declared repository key string");
                repository = repositoryProperty.GetString();
            }

            PlannerEvidenceStoreReference? storeReference = null;
            if (root.TryGetProperty("store_ref", out var storeRef))
            {
                if (!availability.Equals("retrievable", StringComparison.OrdinalIgnoreCase))
                    return MalformedEvidenceRequest($"store_ref requires availability=retrievable, not '{availability}'");
                if (storeRef.ValueKind != JsonValueKind.String ||
                    !PlannerEvidenceStoreReference.TryParse(evidenceKey, storeRef.GetString()!.Trim(), out storeReference))
                    return MalformedEvidenceRequest($"store_ref does not parse as <kind>:<locator>[#<selector>]: '{storeRef}'");
            }

            var hasStore = TryGetRequiredString(root, "store", out var store);
            string availabilityText;
            var kind = HumanWaitKind.PlannerPrerequisiteEvidence;
            string? evidenceOwner = null;
            if (availability.Equals("retrievable", StringComparison.OrdinalIgnoreCase))
            {
                if (storeReference is not null && !root.TryGetProperty("store", out _))
                {
                    store = storeReference.Kind;
                    hasStore = true;
                }

                if (!hasStore)
                {
                    return MalformedEvidenceRequest("retrievable evidence must name a non-empty store");
                }

                availabilityText = $"retrievable from store '{store}', which the worker cannot reach";
            }
            else if (availability.Equals("never-recorded", StringComparison.OrdinalIgnoreCase))
            {
                if (root.TryGetProperty("store", out _))
                {
                    return MalformedEvidenceRequest("never-recorded evidence must not name a store");
                }

                availabilityText = "never-recorded; the evidence does not exist in an available record";
            }
            else if (availability.Equals("post-implementation", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryGetRequiredString(root, "owner", out var owner))
                {
                    return MalformedEvidenceRequest("post-implementation evidence must name a non-empty owner");
                }

                if (root.TryGetProperty("store", out _))
                {
                    return MalformedEvidenceRequest("post-implementation evidence must not name a store");
                }

                availabilityText = $"post-implementation; produced after the candidate exists. Owner: {owner}";
                kind = HumanWaitKind.ProspectiveAcceptanceEvidence;
                evidenceOwner = owner;
            }
            else if (availability.Equals(PostLandingOperatorCheck.Availability, StringComparison.OrdinalIgnoreCase))
            {
                if (!TryGetRequiredString(root, "owner", out var owner) ||
                    !owner.Equals("operator", StringComparison.OrdinalIgnoreCase))
                {
                    return MalformedEvidenceRequest("post-landing evidence requires owner=operator");
                }

                if (root.TryGetProperty("store", out _))
                {
                    return MalformedEvidenceRequest("post-landing evidence must not name a store");
                }

                availabilityText = "post-landing; the operator checks it after the goal lands; it never holds landing. Owner: operator";
                kind = HumanWaitKind.ProspectiveAcceptanceEvidence;
                evidenceOwner = "operator";
            }
            else
            {
                return MalformedEvidenceRequest(
                    "availability must be retrievable, never-recorded, post-implementation, or post-landing");
            }

            evidenceOwner = GateTestObligation.IsAcceptanceGateOwner(evidenceOwner) ? "acceptance-gate" : evidenceOwner;
            var payload = new PlannerEvidencePayload(criterionIndex, evidenceKey, availability.ToLowerInvariant(),
                evidenceOwner, needed, reason, hasStore ? store : null, storeReference, testNames, repository);
            var question =
                $"Planner evidence request for criterion {criterionIndex}: {needed}. " +
                $"Availability: {availabilityText}. Reason: {reason}";
            var fingerprint = HumanInputRequest.BuildPlannerEvidenceFingerprint(criterionIndex, evidenceKey);
            return new HumanInputDirectiveParseResult(
                new HumanInputDirective(question, fingerprint, fingerprint, kind, evidenceOwner, storeReference, testNames, payload),
                null);
        }
        catch (JsonException error)
        {
            return MalformedEvidenceRequest($"payload is not valid JSON: {error.Message}");
        }
    }

    private static HumanInputDirectiveParseResult MalformedEvidenceRequest(string diagnostic) =>
        new(null, $"Malformed PLANNER_EVIDENCE_REQUEST: {diagnostic}.");

    private static bool TryGetPositiveInt(JsonElement root, string name, out int value)
    {
        value = 0;
        return root.TryGetProperty(name, out var property) &&
               property.ValueKind == JsonValueKind.Number &&
               property.TryGetInt32(out value) &&
               value > 0;
    }

    private static bool TryGetRequiredString(JsonElement root, string name, out string value)
    {
        value = string.Empty;
        if (!root.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = property.GetString()?.Trim() ?? string.Empty;
        return value.Length > 0;
    }

    private static string? TryReadDirective(string value, string prefix)
    {
        if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var directiveValue = value[prefix.Length..].Trim();
        return IsNoHumanInputMarker(directiveValue) ? null : directiveValue;
    }

    private static bool IsNoHumanInputMarker(string value)
    {
        var normalized = value.Trim().TrimEnd('.', '!', ';', ':').Trim();
        return NoHumanInputMarkers.Contains(normalized, StringComparer.OrdinalIgnoreCase);
    }
}
