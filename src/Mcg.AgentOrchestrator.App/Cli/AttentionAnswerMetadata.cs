using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Cli;

// Owns the flags excluded from answer text and repeated evidence arguments.
internal static class AttentionAnswerMetadata
{
    internal static IReadOnlyList<string> StripScopeGrant(IReadOnlyList<string> parts, out OperatorScopeGrant? grant)
    {
        string? path = null;
        string? purpose = null;
        var isNew = false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var filtered = new List<string>();
        for (var index = 0; index < parts.Count; index++)
        {
            var part = parts[index];
            var equals = part.IndexOf('=');
            var flag = (equals < 0 ? part : part[..equals]).ToLowerInvariant();
            if (flag is not ("--grant-file" or "--grant-purpose" or "--grant-new"))
            {
                filtered.Add(part);
                if (equals < 0 && (IsAnswerMetadataValueFlag(flag) || flag == "--text-file") &&
                    index + 1 < parts.Count && !parts[index + 1].StartsWith("--", StringComparison.Ordinal))
                    filtered.Add(parts[++index]);
                continue;
            }

            if (!seen.Add(flag))
                throw new ArgumentException($"grant-repeated: {flag} may only be supplied once.");
            if (flag == "--grant-new")
            {
                if (equals >= 0)
                    throw new ArgumentException("grant-incomplete: --grant-new does not take a value.");
                isNew = true;
                continue;
            }

            if (equals < 0 && (index + 1 == parts.Count || parts[index + 1].StartsWith("--", StringComparison.Ordinal)))
                throw new ArgumentException($"grant-incomplete: {flag} requires a value.");
            var value = equals < 0 ? parts[++index] : part[(equals + 1)..];
            if (flag == "--grant-file") path = value;
            else purpose = value;
        }

        grant = null;
        if (seen.Count == 0) return parts;
        if (path is null || purpose is null)
            throw new ArgumentException("grant-incomplete: --grant-file and --grant-purpose are required together.");
        grant = new OperatorScopeGrant(path, purpose, isNew);
        return filtered;
    }

    private static bool IsAnswerMetadataValueFlag(string part) =>
        part is "--operator-actor" or "--actor-kind" or "--evidence" or "--precedent" or
            "--idempotency-key" or "--route" or "--cause" or "--amendment";

    internal static void ValidateScopeGrant(CliExecutionContext context, Goal goal,
        (OperatorAnswerTargetKind Kind, string Id) target, OperatorScopeGrant? grant,
        PlannerBriefAmendmentDisposition? amendmentDisposition)
    {
        if (grant is null) return;
        try
        {
            OperatorIntentCoordinator.RequireScopeGrantCategory(context.Kernel, goal, target.Kind, target.Id, amendmentDisposition);
            BriefScopeGrantEditor.Prepare(goal, grant, context.Workspace.ResolveExecutionDirectory(goal.Id));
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
