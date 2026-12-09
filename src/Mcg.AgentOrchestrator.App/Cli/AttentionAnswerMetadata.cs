using System.Globalization;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Cli;

// Owns the flags excluded from answer text and repeated evidence arguments.
internal static class AttentionAnswerMetadata
{
    internal static IReadOnlyList<string> StripBriefEdits(IReadOnlyList<string> parts,
        out OperatorScopeGrant? grant, out OperatorCriterionOwnerMapping? mapping)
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
            if (!mappingFlag && flag is not ("--grant-file" or "--grant-purpose" or "--grant-new"))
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
        mapping = null;
        if (seen.Count == 0) return parts;
        if (path is not null || purpose is not null || isNew)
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
            "--idempotency-key" or "--route" or "--cause" or "--amendment";

    internal static void ValidateBriefEdits(CliExecutionContext context, Goal goal,
        (OperatorAnswerTargetKind Kind, string Id) target, OperatorScopeGrant? grant,
        PlannerBriefAmendmentDisposition? amendmentDisposition,
        CollaborationItem? clarification, OperatorCriterionOwnerMapping? mapping)
    {
        try
        {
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
                BriefScopeGrantEditor.Prepare(goal, grant, context.Workspace.ResolveExecutionDirectory(goal.Id));
            }
        }
        catch (InvalidOperationException ex)
        {
            throw new ArgumentException(ex.Message, ex);
        }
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

    internal static IReadOnlyList<string> WithoutAnswerMetadataFlags(IReadOnlyList<string> parts)
    {
        var filtered = new List<string>();
        for (var index = 0; index < parts.Count; index++)
        {
            if (IsAnswerMetadataValueFlag(parts[index]))
            {
                if (++index >= parts.Count)
                    throw new ArgumentException($"{parts[index - 1]} requires a value.");
                continue;
            }
            filtered.Add(parts[index]);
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
