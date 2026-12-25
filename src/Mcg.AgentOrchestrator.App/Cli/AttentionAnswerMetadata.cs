using System.Text.Json;
using System.Globalization;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Cli;

// Owns the flags excluded from answer text and repeated evidence arguments.
internal static class AttentionAnswerMetadata
{
    internal static IReadOnlyList<string> StripSupersede(IReadOnlyList<string> parts, out string? reason)
    {
        reason = null;
        var requested = false;
        string? file = null;
        var filtered = new List<string>();
        for (var index = 0; index < parts.Count; index++)
        {
            var part = parts[index];
            var equals = part.IndexOf('=');
            var flag = (equals < 0 ? part : part[..equals]).ToLowerInvariant();
            if (flag == "--supersede")
            {
                if (requested || equals >= 0)
                    throw new ArgumentException("Specify --supersede once without a value.");
                requested = true;
                continue;
            }
            if (flag is not ("--reason" or "--reason-file"))
            {
                filtered.Add(part);
                continue;
            }
            if (reason is not null || file is not null)
                throw new ArgumentException("Use --supersede with exactly one of --reason or --reason-file.");
            if (equals < 0 && (index + 1 == parts.Count || parts[index + 1].StartsWith("--", StringComparison.Ordinal)))
                throw new ArgumentException($"{flag} requires a value with --supersede.");
            var value = equals < 0 ? parts[++index] : part[(equals + 1)..];
            if (flag == "--reason-file") file = value;
            else reason = value;
        }

        if (!requested)
        {
            if (reason is not null || file is not null)
                throw new ArgumentException("--reason or --reason-file requires --supersede.");
            return parts;
        }
        if (filtered.Any(part => part.Split('=')[0].ToLowerInvariant() is
            "--route" or "--cause" or "--amendment" or "--verdict" or "--grant-file" or "--grant-purpose" or
            "--grant-new" or "--grant-all-listed" or "--map-criterion" or "--map-owner"))
            throw new ArgumentException("--supersede cannot be combined with routing, amendments, verdicts, grants or mappings.");
        if (file is not null)
        {
            try
            {
                reason = File.ReadAllText(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                throw new ArgumentException($"Cannot read --reason-file: {ex.Message}", ex);
            }
        }
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("--supersede requires non-empty --reason or --reason-file.");
        return filtered;
    }

    internal static IReadOnlyList<string> StripBriefEdits(IReadOnlyList<string> parts,
        out OperatorScopeGrant? grant, out OperatorScopeGrantAllListed? allListed, out OperatorCriterionOwnerMapping? mapping)
    {
        string? path = null;
        string? purpose = null;
        var isNew = false;
        string? criterion = null;
        string? owner = null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var filtered = new List<string>();
        for (var index = 0; index < parts.Count; index++)
        {
            var part = parts[index];
            var equals = part.IndexOf('=');
            var flag = (equals < 0 ? part : part[..equals]).ToLowerInvariant();
            var mappingFlag = flag is "--map-criterion" or "--map-owner";
            if (!mappingFlag && flag is not ("--grant-file" or "--grant-purpose" or "--grant-new" or "--grant-all-listed"))
            {
                filtered.Add(part);
                if (equals < 0 && (IsAnswerMetadataValueFlag(flag) || flag == "--text-file") &&
                    index + 1 < parts.Count && !parts[index + 1].StartsWith("--", StringComparison.Ordinal))
                    filtered.Add(parts[++index]);
                continue;
            }

            var prefix = mappingFlag ? "mapping" : "grant";
            if (!seen.Add(flag))
                throw new ArgumentException($"{prefix}-repeated: {flag} may only be supplied once.");
            if (flag == "--grant-all-listed")
            {
                if (equals >= 0)
                    throw new ArgumentException("grant-incomplete: --grant-all-listed does not take a value.");
                continue;
            }
            if (flag == "--grant-new")
            {
                if (equals >= 0)
                    throw new ArgumentException("grant-incomplete: --grant-new does not take a value.");
                isNew = true;
                continue;
            }

            if (equals < 0 && (index + 1 == parts.Count || parts[index + 1].StartsWith("--", StringComparison.Ordinal)))
                throw new ArgumentException($"{prefix}-incomplete: {flag} requires a value.");
            var value = equals < 0 ? parts[++index] : part[(equals + 1)..];
            switch (flag)
            {
                case "--grant-file": path = value; break;
                case "--grant-purpose": purpose = value; break;
                case "--map-criterion": criterion = value; break;
                case "--map-owner": owner = value; break;
            }
        }

        grant = null;
        allListed = null;
        mapping = null;
        if (seen.Count == 0) return parts;
        if (seen.Contains("--grant-all-listed"))
        {
            if (path is not null || isNew)
                throw new ArgumentException("grant-conflict: --grant-all-listed cannot be combined with --grant-file or --grant-new.");
            if (purpose is null)
                throw new ArgumentException("grant-incomplete: --grant-all-listed requires --grant-purpose.");
            allListed = new OperatorScopeGrantAllListed(purpose);
        }
        else if (path is not null || purpose is not null || isNew)
        {
            if (path is null || purpose is null)
                throw new ArgumentException("grant-incomplete: --grant-file and --grant-purpose are required together.");
            grant = new OperatorScopeGrant(path, purpose, isNew);
        }
        if (criterion is not null || owner is not null)
        {
            if (string.IsNullOrWhiteSpace(criterion) || string.IsNullOrWhiteSpace(owner))
                throw new ArgumentException("mapping-incomplete: --map-criterion and --map-owner are required together.");
            if (!int.TryParse(criterion, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
                throw new ArgumentException("mapping-criterion-invalid: --map-criterion requires an integer.");
            if (!BriefCriterionOwnerEditor.IsSupportedOwner(owner))
                throw new ArgumentException("mapping-owner-unsupported: --map-owner accepts only acceptance or operator.");
            mapping = new OperatorCriterionOwnerMapping(number, owner.ToLowerInvariant());
        }
        return filtered;
    }

    private static bool IsAnswerMetadataValueFlag(string part) =>
        part is "--operator-actor" or "--actor-kind" or "--evidence" or "--precedent" or
            "--idempotency-key" or "--route" or "--cause" or PlannerBriefAmendmentWaitSpec.AmendmentFlag or "--verdict";

    internal static string ResolveClarificationTarget(
        CollaborationItem clarification, string answer, bool routed, OperatorEvidenceVerdict? verdict)
    {
        if (verdict is not null)
            throw new ArgumentException(OperatorEvidenceWaitAnswerOutcome.VerdictTargetError);
        return FeasibilityAnswerForm.RequireSubmittable(clarification, answer, routed).Id;
    }

    internal static void ValidateAnswerMetadata(CliExecutionContext context, Goal goal,
        (OperatorAnswerTargetKind Kind, string Id) target, OperatorScopeGrant? grant,
        OperatorScopeGrantAllListed? allListed, HumanInputRequest? humanRequest,
        PlannerBriefAmendmentDisposition? amendmentDisposition,
        CollaborationItem? clarification, OperatorCriterionOwnerMapping? mapping,
        OperatorEvidenceVerdict? verdict, string? route, string answer)
    {
        try
        {
            if (verdict is { } value)
            {
                var request = target.Kind == OperatorAnswerTargetKind.HumanInput
                    ? context.Kernel.HumanInputRequests.FirstOrDefault(item => item.Id.Value == target.Id && item.GoalId == goal.Id)
                    : null;
                var obligation = OperatorEvidenceWaitAnswerOutcome.RequireVerdictObligation(goal, request, value);
                if (route is not null || amendmentDisposition is not null || grant is not null || mapping is not null || allListed is not null)
                    throw new InvalidOperationException(OperatorEvidenceWaitAnswerOutcome.VerdictCombinedEditError);

                // Completed waits can be submitted again with the original idempotency key.
                // The coordinator uses that answer's persisted gate selection when it replays.
                if (request is { IsCompleted: false } &&
                    (obligation.ReceiptId is not null || obligation.PriorReceipts is { Count: > 0 }))
                {
                    var attemptId = OperatorEvidenceWaitAnswerOutcome.ReadLatestPassedAttemptId(
                        context.Workspace.OrchestratorDirectory, goal.Id, obligation);
                    OperatorEvidenceWaitAnswerOutcome.ValidateVerdictReceipt(obligation, attemptId, value, answer);
                }
            }
            if (mapping is not null)
            {
                BriefCriterionOwnerEditor.RequireEligibleTarget(goal, clarification?.CorrelationKey);
                if (CollaborationItemLifecycle.IsTerminal(clarification!.Status))
                    throw new InvalidOperationException("mapping-answer-already-recorded: the clarification is already answered.");
                _ = BriefCriterionOwnerEditor.Apply(goal, mapping);
            }
            if (grant is not null)
            {
                OperatorIntentCoordinator.RequireScopeGrantCategory(context.Kernel, goal, target.Kind, target.Id, amendmentDisposition);
                OperatorIntentCoordinator.RequireSingleGrantCoversListed(goal, humanRequest, amendmentDisposition, grant);
                BriefScopeGrantEditor.Prepare(goal, grant, context.Workspace.ResolveExecutionDirectory(goal.Id));
            }
            if (allListed is not null)
            {
                _ = OperatorIntentCoordinator.RequireAllListedPaths(goal, humanRequest, amendmentDisposition);
                var edit = OperatorIntentCoordinator.PrepareAllListedEdit(goal, humanRequest!.Amendment!, allListed,
                    context.Workspace.ResolveExecutionDirectory(goal.Id));
                _ = edit(goal.AuthoritativeBrief.Text);
            }
        }
        catch (InvalidOperationException ex)
        {
            throw new ArgumentException(ex.Message, ex);
        }
    }

    internal static void RequireAmendmentAdmission(CliExecutionContext context, Goal goal,
        HumanInputRequest? request, PlannerBriefAmendmentDisposition? disposition, bool hasScopeGrant)
    {
        var hold = request is { IsCompleted: true } && PlannerBriefAmendmentWaitSpec.IsAmendmentWait(request)
            ? context.Kernel.GetPlannerBriefAmendmentRevisionPending(request.GoalId)
            : null;
        if (PlannerBriefAmendmentWaitSpec.AdmissionRejection(request, goal, hold, disposition, hasScopeGrant) is { } rejection)
            throw new ArgumentException(rejection);
    }

    internal static (string? Route, string? Cause) GetAnswerRoute(IReadOnlyList<string> parts)
    {
        var route = CliCommandHandlers.GetFlagValue(parts, "--route");
        var cause = CliCommandHandlers.GetFlagValue(parts, "--cause");
        if (route is null)
        {
            if (cause is not null) throw new ArgumentException("--cause requires --route developer.");
            return (null, null);
        }

        if (!route.Equals("developer", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("--route accepts only developer.");
        cause ??= nameof(RetryCause.ContractClarification);
        if (!Enum.TryParse<RetryCause>(cause, true, out var parsedCause) ||
            !Enum.IsDefined(parsedCause) || parsedCause == RetryCause.Unknown)
            throw new ArgumentException("--cause requires a supported explicit RetryCause.");
        return ("developer", parsedCause.ToString());
    }

    // NormalizeArgs uses this predicate to preserve individual tokens before answer text is joined.
    internal static string SerializeForSubmission(OrchestratorWorkspace workspace, AnswerOperatorIntentPayload payload,
        bool overrideAuthorHold)
    {
        var hold = new ConductorAuthorHoldReader(workspace.OrchestratorDirectory)
            .Read(payload.GoalId, payload.TargetKind, payload.TargetId);
        if (hold.Failure is not null || (hold.Held == true && !overrideAuthorHold))
        {
            var refused = hold.Held == true;
            var message = refused
                ? $"The Author holds {payload.TargetKind}:{payload.TargetId} since {hold.ClaimedAt:O} until {hold.ExpiresAt:O}. Retry after expiry or use --override-author-hold."
                : $"Warning: Author hold unknown ({hold.Failure}) for {payload.TargetKind}:{payload.TargetId}.";
            try
            {
                new ConductEventLogWriter(workspace.ConductEventsLogPath).Append(
                    refused ? "author-hold-answer-refused" : "author-hold-unknown", payload.GoalId,
                    $"target={payload.TargetKind}:{payload.TargetId} {hold.Describe()}");
            }
            catch (Exception ex)
            {
                message += $" Note: conduct event could not be recorded: {ex.Message}";
            }
            if (refused) throw new InvalidOperationException(message);
            Console.Error.WriteLine(message);
        }

        var body = JsonSerializer.SerializeToNode(payload, OperatorIntentJson.Options)!.AsObject();
        if (overrideAuthorHold) body["overrideAuthorHold"] = true;
        if (hold.Failure is not null) body["authorHoldUnknown"] = hold.Failure;
        return body.ToJsonString(OperatorIntentJson.Options);
    }

    private const string OverrideFlag = "--override-author-hold";

    internal static IReadOnlyList<string> StripAuthorHoldOverride(IReadOnlyList<string> parts, out bool requested)
    {
        var flags = parts.Where(part => IsAnswerOption(part, OverrideFlag)).ToArray();
        requested = flags.Length > 0;
        if (!requested) return parts;
        if (flags.Length > 1 || flags[0].Contains('='))
            throw new ArgumentException("Specify --override-author-hold once without a value.");
        return parts.Where(part => !IsAnswerOption(part, OverrideFlag)).ToArray();
    }

    internal static bool IsVerdictFlag(string part) => IsAnswerOption(part, OverrideFlag) || IsAnswerOption(part, "--verdict") ||
        IsAnswerOption(part, "--supersede") || IsAnswerOption(part, "--reason") || IsAnswerOption(part, "--reason-file");

    private static bool IsAnswerOption(string part, string option) =>
        part.Equals(option, StringComparison.OrdinalIgnoreCase) ||
        part.StartsWith(option + "=", StringComparison.OrdinalIgnoreCase);

    internal static IReadOnlyList<string> WithoutAnswerMetadataFlags(IReadOnlyList<string> parts,
        out OperatorEvidenceVerdict? verdict)
    {
        verdict = null;
        var filtered = new List<string>();
        for (var index = 0; index < parts.Count; index++)
        {
            var part = parts[index];
            if (IsAnswerOption(part, "--verdict"))
            {
                var inlineVerdict = part.Contains('=');
                if (!inlineVerdict && (index + 1 == parts.Count || parts[index + 1].StartsWith("--", StringComparison.Ordinal)))
                    throw new ArgumentException("--verdict requires a value.");
                var value = inlineVerdict ? part["--verdict=".Length..] : parts[++index];
                var parsed = value.ToLowerInvariant() switch
                {
                    "passed" => OperatorEvidenceVerdict.Passed,
                    "failed" => OperatorEvidenceVerdict.Failed,
                    _ => throw new ArgumentException("--verdict accepts only passed or failed.")
                };
                if (verdict is not null && verdict != parsed)
                    throw new ArgumentException("--verdict was supplied with conflicting values.");
                verdict = parsed;
                continue;
            }
            if (IsAnswerMetadataValueFlag(part))
            {
                if (++index >= parts.Count)
                    throw new ArgumentException($"{parts[index - 1]} requires a value.");
                continue;
            }
            filtered.Add(part);
        }
        return filtered;
    }

    internal static IReadOnlyList<string> GetAnswerEvidence(IReadOnlyList<string> parts)
    {
        var evidence = new List<string>();
        for (var index = 0; index < parts.Count - 1; index++)
            if (parts[index].Equals("--evidence", StringComparison.OrdinalIgnoreCase))
                evidence.Add(parts[++index]);
        return evidence;
    }
}
