using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.Cli;

// Parallel-safe: in-process validator calls only; no processes, files or shared state.
public sealed class CliUsageFlagAllowListConventionTests
{
    [Fact]
    public void AdvertisedLongFlagsAreRecognized()
    {
        // These identities resolve directly in CliCommandHelp before its catalog fallback.
        string[] additionalCommands =
        [
            "add-task", "agent", "answer", "backlog-intake", "goal", "goal-replace", "progress",
            "recover", "repair-task-graph", "simple-goal", "stop",
            "attention answer", "attention show", "goals --board", "goals subscribe", "project event-sources",
            "workspace create"
        ];

        var checkedFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rejected = new List<string>();
        foreach (var identity in CliArgumentParser.RecognizedCommands.Concat(additionalCommands))
        {
            foreach (var args in GetAdvertisedFlagChecks(identity.Split(' ')))
            {
                var check = string.Join(' ', args);
                if (!checkedFlags.Add(check))
                    continue;

                var fleetAttention = CliFleetAttentionQueryCommand.IsCommand(args);
                var error = Record.Exception(() => CliCommandHelp.ThrowIfInvalidFlags(args));
                // Dedicated parsers may require additional arguments after recognizing an option.
                // Fleet attention has enough arguments here and uses its usage text for invalid options.
                if (error is not null && (fleetAttention || error is not ArgumentException ||
                    error.Message.StartsWith("Unknown option ", StringComparison.OrdinalIgnoreCase)))
                    rejected.Add($"{check}: {error.Message.Split('\n', 2)[0].TrimEnd()}");
            }
        }

        Assert.Contains("context-usage --usage-exceptions", checkedFlags);
        Assert.Contains(checkedFlags, check => check.StartsWith("directive ", StringComparison.Ordinal));
        Assert.Contains(checkedFlags, check => check.StartsWith("driver-usage ", StringComparison.Ordinal));
        Assert.True(rejected.Count == 0, string.Join(Environment.NewLine, rejected));
    }

    private static IEnumerable<string[]> GetAdvertisedFlagChecks(string[] command)
    {
        var syntax = Regex.Replace(CliCommandHelp.GetUsage(command), @"(?m)^[ \t]*Usage: ", "");
        var usageVerb = syntax.TrimStart().Split(' ', 2)[0];
        var alternatives = Regex.Split(syntax, $@"\r?\n| \| (?={Regex.Escape(usageVerb)}(?:\s|$))");

        foreach (var alternative in alternatives)
        {
            var words = alternative.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (!words.Skip(1).Take(command.Length - 1).SequenceEqual(command.Skip(1), StringComparer.OrdinalIgnoreCase))
                continue;

            // Use the dispatch identity for aliases and retain subcommands named in the synopsis.
            var context = command.Concat(words.Skip(command.Length).TakeWhile(word => Regex.IsMatch(word, "^[a-z][a-z0-9-]*$")))
                .ToArray();
            string[] literalArgs = [command[0], .. words.Skip(1)];
            // The summary form requires its JSON companion flag and is validated as a complete invocation.
            if (CliAttentionJsonQueryCommand.IsAttentionJsonCommand(literalArgs))
            {
                yield return literalArgs;
                continue;
            }

            var fleetAttention = CliFleetAttentionQueryCommand.IsCommand(context);
            foreach (Match match in Regex.Matches(alternative, @"(?<![=\w-])--[A-Za-z0-9][A-Za-z0-9-]*"))
            {
                var flag = match.Value;
                string[] args = context.Contains(flag, StringComparer.OrdinalIgnoreCase) ? context : [.. context, flag];
                if (fleetAttention && flag == "--limit")
                    args = [.. args, "1"];
                yield return args;
            }
        }
    }
}
