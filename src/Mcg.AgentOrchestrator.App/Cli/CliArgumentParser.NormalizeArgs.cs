using System.Collections.ObjectModel;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static partial class CliArgumentParser
{
internal sealed record GoalScopedTaskTargetArgs(
    IReadOnlyList<string> Parts,
    string? ExplicitGoalSelector);

internal sealed class CriterionEvidenceSupersedeArgs(string[] args, string reason) : ReadOnlyCollection<string>(args)
{
    internal string Reason { get; } = reason;
}

public static IReadOnlyList<string> NormalizeArgs(string[] args)
{
    var command = args[0];

    if (args.Length == 1)
    {
        return [command];
    }

    if (command.Equals(OperatorIntentVerbs.CriterionEvidenceSupersede, StringComparison.OrdinalIgnoreCase))
        return NormalizeCriterionEvidenceSupersedeArgs(args);

    if (command.Equals("progress", StringComparison.OrdinalIgnoreCase))
    {
        if (args.Any(arg => arg.Equals("--json", StringComparison.OrdinalIgnoreCase)))
        {
            var withoutJson = args.Where(arg => !arg.Equals("--json", StringComparison.OrdinalIgnoreCase)).ToArray();
            return [.. NormalizeArgs(withoutJson), "--json"];
        }

        return NormalizeTaskTargetArgs(args, trailingArgumentCount: 2, allowTextFile: true);
    }

    if (command.Equals("retry", StringComparison.OrdinalIgnoreCase))
    {
        if (args.Any(arg => arg.Equals("--json", StringComparison.OrdinalIgnoreCase)))
        {
            var withoutJson = args.Where(arg => !arg.Equals("--json", StringComparison.OrdinalIgnoreCase)).ToArray();
            return [.. NormalizeArgs(withoutJson), "--json"];
        }

        return NormalizeRetryTaskTargetArgs(args);
    }

    if (command.Equals("adjudicate", StringComparison.OrdinalIgnoreCase))
    {
        var (commandArgs, metadata) = ExtractOperatorIntentMetadataArgs(args);
        return [.. commandArgs, .. metadata];
    }

    if (RecordControlReceiptCommand.IsCommand(args))
    {
        return args;
    }

    if (command.Equals("answer", StringComparison.OrdinalIgnoreCase))
    {
        if (args.Any(arg => arg.Equals("--text-file", StringComparison.OrdinalIgnoreCase)))
        {
            return args;
        }

        // Recognize switches before joining the shell's arguments into answer text.
        var answerArgs = new List<string>();
        var reopen = false;
        var routeDeveloper = false;
        for (var index = 1; index < args.Length; index++)
        {
            var arg = args[index];
            var isDeliverableId = args[index - 1].Equals("--gate-deliverable", StringComparison.OrdinalIgnoreCase);
            if (!isDeliverableId && arg.Equals(AnswerReopenFlag, StringComparison.OrdinalIgnoreCase))
                reopen = true;
            else if (!isDeliverableId && arg.Equals(AnswerRouteDeveloperFlag, StringComparison.OrdinalIgnoreCase))
                routeDeveloper = true;
            else
                answerArgs.Add(arg);
        }
        var parts = SplitAnswerCommand(command, string.Join(' ', answerArgs).Trim(), extractRetryOptions: false).ToList();
        if (reopen) parts.Add(AnswerReopenFlag);
        if (routeDeveloper) parts.Add(AnswerRouteDeveloperFlag);
        return parts;
    }

    if (command.Equals("note", StringComparison.OrdinalIgnoreCase) ||
        command.Equals("gate-satisfied", StringComparison.OrdinalIgnoreCase))
    {
        if (args.Any(arg => arg.Equals("--text-file", StringComparison.OrdinalIgnoreCase)))
        {
            return args;
        }

        return SplitCommand(string.Join(' ', args));
    }

    if (command.Equals("supersede", StringComparison.OrdinalIgnoreCase))
    {
        if (args.Any(arg => arg.Equals("--text-file", StringComparison.OrdinalIgnoreCase)) || args.Length < 4)
        {
            return args;
        }

        return [command, args[1], args[2], string.Join(' ', args.Skip(3))];
    }

    if (command.Equals("abandon-goal", StringComparison.OrdinalIgnoreCase) ||
        command.Equals("park-goal", StringComparison.OrdinalIgnoreCase) ||
        command.Equals("unpark-goal", StringComparison.OrdinalIgnoreCase) ||
        command.Equals("rollback-goal", StringComparison.OrdinalIgnoreCase) ||
        command.Equals("cancel-goal", StringComparison.OrdinalIgnoreCase) ||
        command.Equals("recover", StringComparison.OrdinalIgnoreCase) ||
        command.Equals("supersede-goal", StringComparison.OrdinalIgnoreCase))
    {
        return args.Length >= 3
            ? NormalizeGoalDispositionCommand(args)
            : args;
    }

    if (command.Equals("stop", StringComparison.OrdinalIgnoreCase))
    {
        return args.Length >= 3
            ? NormalizeStopAliasCommand(args)
            : args;
    }

    if (command.Equals("verification-plan", StringComparison.OrdinalIgnoreCase))
    {
        return NormalizeTaskTargetArgs(args, trailingArgumentCount: 1);
    }

    if (command.Equals("subscription-dispatch", StringComparison.OrdinalIgnoreCase))
    {
        return NormalizeFlagTextValueWithFileFlags(args, "--confirm-limit-review", "--text-file");
    }

    if (command.Equals("ask-goal", StringComparison.OrdinalIgnoreCase))
    {
        // Keep option boundaries until help and selector validation have completed.
        return args;
    }

    if (command.Equals("ask", StringComparison.OrdinalIgnoreCase))
    {
        return NormalizeTaskTargetArgs(args, trailingArgumentCount: 1);
    }

    if (command.Equals("attention", StringComparison.OrdinalIgnoreCase))
    {
        if (args[1].Equals("answer", StringComparison.OrdinalIgnoreCase) &&
            args.Skip(3).Any(AttentionAnswerMetadata.IsVerdictFlag))
            return args;

        if (args[1].Equals("answer", StringComparison.OrdinalIgnoreCase) &&
            args.Any(arg => arg.Equals("--json", StringComparison.OrdinalIgnoreCase)))
            return NormalizeAttentionAnswerJsonArgs(args);

        if (args.Length >= 4 &&
            args[1].Equals("answer", StringComparison.OrdinalIgnoreCase) &&
            args.Skip(3).Any(arg => arg.Equals("--text-file", StringComparison.OrdinalIgnoreCase) || arg == "--amendment"))
        {
            return NormalizeAttentionAnswerWithFlags(args);
        }

        if (args.Length >= 5 &&
            args[1].Equals("answer", StringComparison.OrdinalIgnoreCase) &&
            LooksLikeAttentionClarificationId(args[3]))
        {
            return [command, args[1], args[2], args[3], string.Join(' ', args.Skip(4))];
        }

        if (args.Length >= 4 && args[1].Equals("answer", StringComparison.OrdinalIgnoreCase))
        {
            return [command, args[1], args[2], string.Join(' ', args.Skip(3))];
        }

        return args;
    }

    if (command.Equals("backlog-add", StringComparison.OrdinalIgnoreCase))
    {
        if (args.Any(arg => arg.Equals("--title", StringComparison.OrdinalIgnoreCase)))
        {
            return NormalizeCommandWithValueFlags(args, "--title", "--bundled-reason");
        }

        return NormalizeCommandWithValueFlags(
            [.. NormalizeTargetTextCommandWithFileFlags(args, 1, "--body-file", "--text-file", "--epic",
                "--depends-on", "--no-similar", "--bundled-reason")],
            "--bundled-reason");
    }

    if (command.Equals("backlog-update", StringComparison.OrdinalIgnoreCase))
    {
        return NormalizeBacklogUpdateArgs(args);
    }

    if (command.Equals("goal-amend", StringComparison.OrdinalIgnoreCase))
    {
        return NormalizeTargetCommandWithValueFlags(args, 1, "--waive", "--reason", "--reason-file", "--text-file", "--actor");
    }

    if (command.Equals("goal-replace", StringComparison.OrdinalIgnoreCase))
    {
        // goal-replace has no inline free-text operands. Paths and option values are
        // already distinct argv entries and must not be folded into the predecessor.
        return args;
    }

    if (command.Equals("revise", StringComparison.OrdinalIgnoreCase))
    {
        return NormalizeTargetCommandWithValueFlags(
            args,
            1,
            "--brief-file",
            "--text-file",
            "--reason",
            "--reason-file",
            "--supersede-answer",
            "--correct-ruling");
    }

    if (command.Equals("backlog-close", StringComparison.OrdinalIgnoreCase))
    {
        return NormalizeTargetTextCommandWithFileFlags(args, 1, "--reason-file", "--text-file");
    }

    if (command.Equals("backlog-annotate", StringComparison.OrdinalIgnoreCase))
    {
        return NormalizeTargetTextCommandWithFileFlags(args, 1, "--text-file");
    }

    if (command.Equals("backlog-reopen", StringComparison.OrdinalIgnoreCase))
    {
        return args.Length >= 3
            ? [command, args[1], string.Join(' ', args.Skip(2))]
            : args;
    }

    if (command.Equals("verify", StringComparison.OrdinalIgnoreCase))
    {
        return NormalizeTaskTargetArgs(args, trailingArgumentCount: 1);
    }

    if (command.Equals("verify-manual", StringComparison.OrdinalIgnoreCase))
    {
        if (args.Any(arg => arg.Equals("--json", StringComparison.OrdinalIgnoreCase)))
        {
            var withoutJson = args.Where(arg => !arg.Equals("--json", StringComparison.OrdinalIgnoreCase)).ToArray();
            return [.. NormalizeArgs(withoutJson), "--json"];
        }

        return NormalizeTaskTargetArgs(args, trailingArgumentCount: 2, allowTextFile: true);
    }

    if (command.Equals("dispatch", StringComparison.OrdinalIgnoreCase) ||
        command.Equals("worker-dispatch", StringComparison.OrdinalIgnoreCase))
    {
        return NormalizeTaskTargetArgs(args, trailingArgumentCount: 2);
    }

    if (command.Equals("worker-profile", StringComparison.OrdinalIgnoreCase))
    {
        return args.Length >= 3
            ? [command, args[1], string.Join(' ', args.Skip(2))]
            : args;
    }

    if (command.Equals("worker-profile-export", StringComparison.OrdinalIgnoreCase) ||
        command.Equals("worker-profile-import", StringComparison.OrdinalIgnoreCase) ||
        command.Equals("worker-profile-check", StringComparison.OrdinalIgnoreCase))
    {
        return args;
    }

    if (command.Equals("goal", StringComparison.OrdinalIgnoreCase))
    {
        return NormalizeObjectiveCommandWithFlags(args);
    }

    if (command.Equals("simple-goal", StringComparison.OrdinalIgnoreCase))
    {
        return NormalizeObjectiveCommandWithFlags(args);
    }

    // Each positional argument is a separate filter for batch intake.
    if (command.Equals("backlog-intake", StringComparison.OrdinalIgnoreCase))
    {
        return args;
    }

    if (command.Equals("lifecycle-simple-goal", StringComparison.OrdinalIgnoreCase) ||
        command.Equals("lifecycle-goal", StringComparison.OrdinalIgnoreCase) ||
        command.Equals("goal-plan", StringComparison.OrdinalIgnoreCase) ||
        command.Equals("intent-template", StringComparison.OrdinalIgnoreCase))
    {
        return NormalizeObjectiveCommandWithFlags(args);
    }

    if (CliTaskGraphRepairCommand.IsCommand(args))
    {
        if (args.Any(arg => arg is "--help" or "-h")) return args;
        return CliTaskGraphRepairCommand.Normalize(args);
    }

    if (command.Equals("agent", StringComparison.OrdinalIgnoreCase) ||
        command.Equals("agent-add", StringComparison.OrdinalIgnoreCase))
    {
        return NormalizeAgentArgs(args);
    }

    if (command.Equals(GoalRefinementWorkCoordinator.CommandName, StringComparison.OrdinalIgnoreCase))
    {
        return args;
    }

    if (IsSimpleCommand(command))
    {
        return args;
    }

    return [command, string.Join(' ', args.Skip(1))];
}

private static IReadOnlyList<string> NormalizeAttentionAnswerWithFlags(string[] args)
{
    var textStartIndex = args.Length >= 5 && LooksLikeAttentionClarificationId(args[3])
        ? 4
        : 3;
    return NormalizeTargetTextCommandWithFileFlags(args, textStartIndex - 1, "--text-file", "--amendment");
}

private static IReadOnlyList<string> NormalizeAttentionAnswerJsonArgs(string[] args)
{
    var withoutJson = args.Where(arg => !arg.Equals("--json", StringComparison.OrdinalIgnoreCase)).ToArray();
    return [.. NormalizeArgs(withoutJson), "--json"];
}

private static IReadOnlyList<string> NormalizeTargetCommandWithValueFlags(string[] args, int targetIndex, params string[] valueFlags)
{
    if (args.Length <= targetIndex + 1)
        return args;

    var result = new List<string> { args[0], args[targetIndex] };
    for (var i = targetIndex + 1; i < args.Length; i++)
    {
        var token = args[i];
        if (!valueFlags.Any(flag => flag.Equals(token, StringComparison.OrdinalIgnoreCase)))
        {
            result.Add(token);
            continue;
        }

        result.Add(token);
        var value = new List<string>();
        for (i++; i < args.Length; i++)
        {
            if (args[i].StartsWith("--", StringComparison.Ordinal))
            {
                i--;
                break;
            }

            value.Add(args[i]);
        }

        if (value.Count > 0)
            result.Add(string.Join(' ', value));
    }

    return result;
}

private static IReadOnlyList<string> NormalizeCommandWithValueFlags(string[] args, params string[] valueFlags)
{
    var result = new List<string> { args[0] };
    for (var i = 1; i < args.Length; i++)
    {
        var token = args[i];
        if (!valueFlags.Any(flag => flag.Equals(token, StringComparison.OrdinalIgnoreCase)))
        {
            result.Add(token);
            continue;
        }

        result.Add(token);
        var value = new List<string>();
        for (i++; i < args.Length; i++)
        {
            if (args[i].StartsWith("--", StringComparison.Ordinal))
            {
                i--;
                break;
            }

            value.Add(args[i]);
        }

        if (value.Count > 0)
            result.Add(string.Join(' ', value));
    }

    return result;
}

private static IReadOnlyList<string> NormalizeFlagTextValueWithFileFlags(string[] args, string valueFlag, params string[] fileFlags)
{
    var flagIndex = Array.FindIndex(args, 1, arg => arg.Equals(valueFlag, StringComparison.OrdinalIgnoreCase));
    if (flagIndex < 0)
    {
        return args;
    }

    var valueStartIndex = flagIndex + 1;
    if (args.Length <= valueStartIndex)
    {
        return args;
    }

    var fileFlagIndex = Array.FindIndex(args, valueStartIndex, arg => fileFlags.Any(flag => arg.Equals(flag, StringComparison.OrdinalIgnoreCase)));
    if (fileFlagIndex >= 0)
    {
        var parts = args.Take(valueStartIndex).ToList();
        if (fileFlagIndex > valueStartIndex)
        {
            parts.Add(string.Join(' ', args.Skip(valueStartIndex).Take(fileFlagIndex - valueStartIndex)));
        }

        parts.AddRange(args.Skip(fileFlagIndex));
        return parts;
    }

    var nextFlagIndex = Array.FindIndex(args, valueStartIndex, arg => arg.StartsWith("--", StringComparison.Ordinal));
    if (nextFlagIndex < 0)
    {
        return [.. args.Take(valueStartIndex), string.Join(' ', args.Skip(valueStartIndex))];
    }

    if (nextFlagIndex == valueStartIndex)
    {
        return args;
    }

    return [.. args.Take(valueStartIndex), string.Join(' ', args.Skip(valueStartIndex).Take(nextFlagIndex - valueStartIndex)), .. args.Skip(nextFlagIndex)];
}

private static IReadOnlyList<string> NormalizeAgentArgs(string[] args)
{
    if (args.Length < 5)
    {
        return args;
    }

    var parts = new List<string> { args[0], args[1], args[2], args[3] };
    var flagIndex = Array.FindIndex(args, 4, arg => arg.StartsWith("--", StringComparison.Ordinal));
    if (flagIndex < 0)
    {
        parts.Add(string.Join(' ', args.Skip(4)));
        return parts;
    }

    if (flagIndex > 4)
    {
        parts.Add(string.Join(' ', args.Skip(4).Take(flagIndex - 4)));
    }

    parts.AddRange(args.Skip(flagIndex));
    return parts;
}

private static IReadOnlyList<string> NormalizeCriterionEvidenceSupersedeArgs(string[] args)
{
    if (args.Skip(1).Any(CliCommandHelp.IsHelpFlag))
        return args;

    var path = CliCriterionEvidenceIntents.ResolveFlagValue(args, "--reason-file")
        ?? throw new ArgumentException(CliCommandHelp.CriterionEvidenceSupersedeUsage);
    var reason = CliTextArgumentFile.Read("--reason-file", path).Trim();
    if (reason.Length == 0)
        throw new ArgumentException("--reason-file must contain a nonempty supersede reason.");

    return new CriterionEvidenceSupersedeArgs(args, reason);
}

private static IReadOnlyList<string> NormalizeTargetTextCommandWithFileFlags(string[] args, int targetIndex, params string[] fileFlags)
{
    var textStartIndex = targetIndex + 1;
    if (args.Length <= textStartIndex)
    {
        return args;
    }

    var flagIndex = Array.FindIndex(args, textStartIndex, arg => fileFlags.Any(flag =>
        arg.Equals(flag, StringComparison.OrdinalIgnoreCase) ||
        flag == "--epic" && arg.StartsWith("--epic=", StringComparison.OrdinalIgnoreCase) ||
        flag == "--bundled-reason" && arg.StartsWith(InlineBundledReasonPrefix, StringComparison.OrdinalIgnoreCase)));
    if (flagIndex < 0)
    {
        return [.. args.Take(textStartIndex), string.Join(' ', args.Skip(textStartIndex))];
    }

    var parts = args.Take(textStartIndex).ToList();
    if (flagIndex > textStartIndex)
    {
        parts.Add(string.Join(' ', args.Skip(textStartIndex).Take(flagIndex - textStartIndex)));
    }

    parts.AddRange(args.Skip(flagIndex));
    return parts;
}

private static IReadOnlyList<string> NormalizeGoalDispositionCommand(string[] args)
{
    var parts = NormalizeTargetTextCommandWithFileFlags(args, 1, "--text-file");
    if (parts.Count != 3 ||
        !TryGetGoalDispositionConfirmationFlag(args[0], out var confirmationFlag))
    {
        return parts;
    }

    var text = parts[2];
    var confirmationIndex = IndexOfStandaloneFlag(text, confirmationFlag);
    if (confirmationIndex < 0)
    {
        return parts;
    }

    var reason = text[..confirmationIndex].Trim();
    return string.IsNullOrWhiteSpace(reason)
        ? [parts[0], parts[1], confirmationFlag]
        : [parts[0], parts[1], reason, confirmationFlag];
}

private static IReadOnlyList<string> NormalizeStopAliasCommand(string[] args)
{
    var parts = new List<string> { args[0], args[1] };
    var reasonTokens = new List<string>();
    var flagParts = new List<string>();

    for (var index = 2; index < args.Length; index++)
    {
        var arg = args[index];
        if (IsStopAliasValueFlag(arg) && index + 1 < args.Length)
        {
            flagParts.Add(arg);
            flagParts.Add(args[++index]);
            continue;
        }

        if (arg.StartsWith("--", StringComparison.Ordinal))
        {
            flagParts.Add(arg);
            continue;
        }

        reasonTokens.Add(arg);
    }

    if (reasonTokens.Count > 0)
    {
        parts.Add(string.Join(' ', reasonTokens));
    }

    parts.AddRange(flagParts);
    return parts;
}

private static bool IsStopAliasValueFlag(string arg) =>
    arg.Equals("--as", StringComparison.OrdinalIgnoreCase) ||
    arg.Equals("--text-file", StringComparison.OrdinalIgnoreCase);

private static IReadOnlyList<string> NormalizeTaskTargetArgs(string[] args, int trailingArgumentCount, bool allowTextFile = false)
{
    if (args.Length <= 1)
    {
        return args;
    }

    var (commandArgs, metadata) = ExtractOperatorIntentMetadataArgs(args);
    var target = ParseGoalScopedTaskTargetArgs(commandArgs);
    if (allowTextFile && target.Parts.Any(arg => arg.Equals("--text-file", StringComparison.OrdinalIgnoreCase)))
    {
        return [.. target.Parts, .. metadata];
    }

    var remainder = string.Join(' ', target.Parts.Skip(1));
    var normalized = allowTextFile
        ? SplitTaskTargetCommandWithTextFileFlag(target.Parts[0], remainder, trailingArgumentCount)
        : SplitTaskTargetCommand(target.Parts[0], remainder, trailingArgumentCount);
    return [.. normalized, .. metadata];
}

private static (IReadOnlyList<string> CommandArgs, IReadOnlyList<string> Metadata) ExtractOperatorIntentMetadataArgs(string[] args)
{
    if (!args[0].Equals("progress", StringComparison.OrdinalIgnoreCase) &&
        !args[0].Equals("retry", StringComparison.OrdinalIgnoreCase) &&
        !args[0].Equals("verify-manual", StringComparison.OrdinalIgnoreCase) &&
        !args[0].Equals("adjudicate", StringComparison.OrdinalIgnoreCase))
        return (args, []);

    var commandArgs = new List<string> { args[0] };
    var metadata = new List<string>();
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    for (var index = 1; index < args.Length; index++)
    {
        var token = args[index];
        var separator = token.IndexOf('=');
        var option = separator > 0 ? token[..separator] : token;
        if (!option.Equals("--idempotency-key", StringComparison.OrdinalIgnoreCase) &&
            !option.Equals("--operator-actor", StringComparison.OrdinalIgnoreCase) &&
            !option.Equals("--actor-kind", StringComparison.OrdinalIgnoreCase) &&
            !option.Equals("--driver-session", StringComparison.OrdinalIgnoreCase))
        {
            commandArgs.Add(token);
            continue;
        }
        if (!seen.Add(option)) throw new ArgumentException($"Provide {option} only once.");
        var value = separator > 0 ? token[(separator + 1)..] : ++index < args.Length ? args[index] : null;
        if (string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException($"{option} requires a value.");
        metadata.Add(option.ToLowerInvariant());
        metadata.Add(value);
    }
    return (commandArgs, metadata);
}

private static IReadOnlyList<string> NormalizeRetryTaskTargetArgs(IReadOnlyList<string> args)
{
    var mechanical = args.Any(arg => arg.Equals("--mechanical", StringComparison.OrdinalIgnoreCase));
    var causeIndex = Enumerable.Range(0, args.Count)
        .FirstOrDefault(index => args[index].Equals("--cause", StringComparison.OrdinalIgnoreCase), -1);
    var cause = causeIndex >= 0 && causeIndex + 1 < args.Count ? args[causeIndex + 1] : null;
    var targetArgs = args
        .Where((_, index) => causeIndex < 0 || (index != causeIndex && index != causeIndex + 1))
        .Where(arg => !arg.Equals("--mechanical", StringComparison.OrdinalIgnoreCase))
        .ToArray();
    var normalized = NormalizeTaskTargetArgs(targetArgs, trailingArgumentCount: 1, allowTextFile: true);
    var withCause = cause is null ? normalized : [.. normalized, "--cause", cause];
    return mechanical ? [.. withCause, "--mechanical"] : withCause;
}

internal static GoalScopedTaskTargetArgs ParseGoalScopedTaskTargetArgs(IReadOnlyList<string> args)
{
    if (args.Count == 0)
    {
        return new GoalScopedTaskTargetArgs(args, ExplicitGoalSelector: null);
    }

    if (args.Skip(1).Any(arg => arg.StartsWith("--goal=", StringComparison.OrdinalIgnoreCase)))
    {
        throw new ArgumentException("Use --goal <goal-id-or-prefix>; inline --goal=<value> is not supported.");
    }

    var goalOptionIndices = Enumerable.Range(1, args.Count - 1)
        .Where(index => args[index].Equals("--goal", StringComparison.OrdinalIgnoreCase))
        .ToArray();
    if (goalOptionIndices.Length == 0)
    {
        return new GoalScopedTaskTargetArgs(args, ExplicitGoalSelector: null);
    }

    if (goalOptionIndices.Length > 1)
    {
        throw new ArgumentException("Provide --goal only once.");
    }

    var goalOptionIndex = goalOptionIndices[0];
    if (goalOptionIndex + 1 >= args.Count ||
        string.IsNullOrWhiteSpace(args[goalOptionIndex + 1]) ||
        args[goalOptionIndex + 1].StartsWith("--", StringComparison.Ordinal))
    {
        throw new ArgumentException("--goal requires a goal id or unique prefix.");
    }

    var selector = args[goalOptionIndex + 1];
    var canonical = new List<string>(args.Count)
    {
        args[0],
        "--goal",
        selector
    };
    for (var index = 1; index < args.Count; index++)
    {
        if (index == goalOptionIndex)
        {
            index++;
            continue;
        }

        canonical.Add(args[index]);
    }

    return new GoalScopedTaskTargetArgs(canonical, selector);
}

private static IReadOnlyList<string> NormalizeObjectiveCommandWithFlags(string[] args)
{
    var flagIndex = Array.FindIndex(args, 1, arg => arg.StartsWith("--", StringComparison.Ordinal));
    if (flagIndex < 0)
    {
        return [args[0], string.Join(' ', args.Skip(1))];
    }

    var objective = string.Join(' ', args.Skip(1).Take(flagIndex - 1));
    return string.IsNullOrWhiteSpace(objective)
        ? [args[0], .. args.Skip(flagIndex)]
        : [args[0], objective, .. args.Skip(flagIndex)];
}

private static bool LooksLikeAttentionClarificationId(string value)
{
    if (value.Length > 0 && value.Length <= 32 && value.All(Uri.IsHexDigit))
        return true;
    if (SpecClarificationKey.IsSpecClarification(value))
        return true;

    return value.Contains('-', StringComparison.Ordinal) &&
           value.All(character => char.IsAsciiLetterOrDigit(character) || character == '-');
}
}
