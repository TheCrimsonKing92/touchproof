using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliStandingRulingCommands
{
    internal static bool IsCommand(IReadOnlyList<string> args) =>
        args.Count > 0 && (args[0].Equals("standing-ruling", StringComparison.OrdinalIgnoreCase) ||
                           args[0].Equals("standing-rulings", StringComparison.OrdinalIgnoreCase));

    internal static int Run(IReadOnlyList<string> args, OrchestratorWorkspace workspace,
        TextWriter? output = null, TextWriter? error = null, Func<DateTimeOffset>? utcNow = null)
    {
        var writer = output ?? Console.Out;
        var errorWriter = error ?? Console.Error;
        utcNow ??= () => DateTimeOffset.UtcNow;

        try
        {
            CliCommandHelp.ThrowIfInvalidFlags(args);
            var store = new StandingRulingStore(workspace.StandingRulingsPath, utcNow);
            if (args[0].Equals("standing-rulings", StringComparison.OrdinalIgnoreCase))
            {
                var options = Parse(args, 1, valueless: true, "--all", "--json", "--activity");
                if (options.Has("--activity"))
                    WriteActivity(workspace, store, options, writer);
                else
                    WriteList(store, options, writer);
                return 0;
            }

            if (args.Count < 2) throw new ArgumentException(CliCommandHelp.StandingRulingUsage);
            var action = args[1].ToLowerInvariant();
            StandingRulingMutationResult result;
            string? confirmation = null;
            switch (action)
            {
                case "record":
                    var ruling = ParseRecord(args, utcNow);
                    result = store.RecordAsync(ruling).GetAwaiter().GetResult();
                    confirmation = $"recorded {ruling.Id}";
                    break;
                case "supersede":
                    var supersededId = RulingId(args);
                    var supersede = Parse(args, 3, valueless: false, "--by", "--reason");
                    result = store.SupersedeAsync(supersededId, supersede.Required("--by"),
                        supersede.Required("--reason")).GetAwaiter().GetResult();
                    confirmation = $"superseded {supersededId}";
                    break;
                case "retire":
                    var retiredId = RulingId(args);
                    var retire = Parse(args, 3, valueless: false, "--reason");
                    result = store.RetireAsync(retiredId, retire.Required("--reason")).GetAwaiter().GetResult();
                    confirmation = $"retired {retiredId}";
                    break;
                case "seed" when args.Count == 2:
                    result = StandingRulingSeedSet.ApplyAsync(store, utcNow, writer).GetAwaiter().GetResult();
                    break;
                default:
                    throw new ArgumentException(CliCommandHelp.StandingRulingUsage);
            }

            if (!result.Succeeded)
            {
                errorWriter.WriteLine(result.Failure);
                return 1;
            }

            if (confirmation is not null)
                writer.WriteLine(confirmation);
            return 0;
        }
        catch (ArgumentException ex)
        {
            errorWriter.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private static StandingRuling ParseRecord(IReadOnlyList<string> args, Func<DateTimeOffset> utcNow)
    {
        var options = Parse(args, 2, valueless: false, "--question-pattern", "--decision", "--scope",
            "--fork-kind", "--topic-key", "--source-answer", "--source-goal", "--decider", "--id");
        var forkKinds = options.All("--fork-kind");
        if (forkKinds is null)
            throw new ArgumentException("--fork-kind requires at least one value.");

        return new StandingRuling(
            options.Has("--id") ? options.Required("--id") : Guid.NewGuid().ToString("N"),
            options.Required("--question-pattern"),
            options.Required("--decision"),
            new StandingRulingScope(forkKinds, options.All("--topic-key"), options.Required("--scope")),
            options.Required("--source-answer"),
            options.Required("--source-goal"),
            options.Required("--decider"),
            utcNow());
    }

    private static string RulingId(IReadOnlyList<string> args) =>
        args.Count < 3 || string.IsNullOrWhiteSpace(args[2]) || args[2].StartsWith("--", StringComparison.Ordinal)
            ? throw new ArgumentException(CliCommandHelp.StandingRulingUsage)
            : args[2];

    private static void WriteList(StandingRulingStore store, Options options, TextWriter writer)
    {
        var rulings = store.ListAllAsync().GetAwaiter().GetResult();
        if (!options.Has("--all"))
            rulings = rulings.Where(ruling => ruling.Status == StandingRulingStatus.Active).ToArray();

        if (options.Has("--json"))
        {
            writer.WriteLine(JsonSerializer.Serialize(rulings.Select(ruling => new
            {
                ruling.Id,
                Status = StatusText(ruling),
                ScopeDescription = ruling.Scope.Description,
                ruling.DecidedBy,
                ruling.SourceGoalId,
                ruling.Decision,
                ruling.QuestionPattern,
                ruling.Scope.ForkKinds,
                ruling.Scope.TopicKeys,
                ruling.SourceAnswerId,
                ruling.RecordedAt,
                ruling.StatusReason,
                ruling.SupersededById,
                ruling.StatusChangedAt
            }), OperatorIntentJson.Options));
        }
        else if (rulings.Count == 0)
        {
            writer.WriteLine("No standing rulings recorded.");
        }
        else
        {
            foreach (var ruling in rulings)
                writer.WriteLine($"{ruling.Id} | {StatusText(ruling)} | scope={ruling.Scope.Description} | " +
                    $"decider={ruling.DecidedBy} | source-goal={ruling.SourceGoalId} | {ruling.Decision}");
        }
    }

    private static void WriteActivity(
        OrchestratorWorkspace workspace, StandingRulingStore store, Options options, TextWriter writer)
    {
        var rulings = store.ListAllAsync().GetAwaiter().GetResult();
        var history = new StandingRulingActivityLog(workspace.StandingRulingActivityPath).ListAllAsync().GetAwaiter().GetResult();
        IReadOnlyList<CollaborationItem> items = File.Exists(Path.Combine(workspace.OrchestratorDirectory, "collaboration-items.db"))
            ? CollaborationItemStore.OpenExisting(workspace.OrchestratorDirectory).ListAsync().GetAwaiter().GetResult()
            : [];
        var report = StandingRulingActivityReport.Build(rulings, items, history);

        if (options.Has("--json"))
        {
            writer.WriteLine(JsonSerializer.Serialize(report, OperatorIntentJson.Options));
            return;
        }

        writer.WriteLine($"firstRulingRecordedAt={report.FirstRulingRecordedAt?.ToString("O") ?? "none"}");
        foreach (var goal in report.Goals)
        {
            writer.WriteLine($"goalId={goal.GoalId} | clarificationsBefore={goal.ClarificationsBefore} | " +
                $"clarificationsAfter={goal.ClarificationsAfter} | applied={goal.Applied} | corrected={goal.Corrected}");
        }
        foreach (var ruling in report.Rulings)
            writer.WriteLine($"rulingId={ruling.RulingId} | corrected={ruling.Corrected}");
    }

    private static string StatusText(StandingRuling ruling) => ruling.Status.ToString().ToLowerInvariant();

    private static Options Parse(IReadOnlyList<string> args, int start, bool valueless, params string[] permitted)
    {
        var allowed = permitted.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var values = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        for (var index = start; index < args.Count; index++)
        {
            var flag = args[index];
            if (!allowed.Contains(flag))
                throw new ArgumentException($"Unexpected standing ruling argument '{flag}'.");
            if (!values.TryGetValue(flag, out var list)) values[flag] = list = [];
            if (valueless) continue;
            if (++index >= args.Count || args[index].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"{flag} requires a value.");
            list.Add(args[index]);
        }
        return new Options(values);
    }

    private sealed record Options(Dictionary<string, List<string>> Values)
    {
        public bool Has(string flag) => Values.ContainsKey(flag);

        public IReadOnlyList<string>? All(string flag) => Values.GetValueOrDefault(flag);

        public string Required(string flag)
        {
            var value = All(flag)?.LastOrDefault();
            return !string.IsNullOrWhiteSpace(value)
                ? value
                : throw new ArgumentException($"{flag} requires non-empty text.");
        }
    }
}
