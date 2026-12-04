using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliResolveAttributionCommand
{
    internal static bool IsCommand(IReadOnlyList<string> args) => args.Count > 0 &&
        args[0].Equals(OperatorIntentVerbs.AttributionResolve, StringComparison.OrdinalIgnoreCase);

    internal static int Run(IReadOnlyList<string> args, OrchestratorWorkspace workspace, TimeProvider? time = null) =>
        Run(args, workspace, Console.Out, Console.Error, time);

    internal static int Run(IReadOnlyList<string> args, OrchestratorWorkspace workspace,
        TextWriter output, TextWriter error, TimeProvider? time = null)
    {
        try
        {
            CliCommandHelp.ThrowIfInvalidFlags(args);
            args = OperatorIntentSubmissionWait.Strip(args, out var json, out var waitSeconds);
            if (args.Count < 3 || args[1].StartsWith("--", StringComparison.Ordinal) ||
                args[2].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException(CliCommandHelp.ResolveAttributionUsage);
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var evidence = new List<string>();
            for (var index = 3; index < args.Count; index++)
            {
                var flag = args[index].ToLowerInvariant();
                if (flag is not ("--evidence" or "--text-file" or "--idempotency-key" or "--operator-actor" or "--actor-kind"))
                    throw new ArgumentException(CliCommandHelp.ResolveAttributionUsage);
                if (++index >= args.Count || args[index].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException($"{flag} requires a value. {CliCommandHelp.ResolveAttributionUsage}");
                if (flag == "--evidence") evidence.Add(args[index]);
                else values[flag] = args[index];
            }
            var path = values.GetValueOrDefault("--text-file");
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                throw new ArgumentException("resolve-attribution requires an existing --text-file.");
            var payload = new AttributionResolutionOperatorIntentPayload(args[2], File.ReadAllText(path), evidence);
            if (AttributionResolutionOperatorIntentPayload.RejectionReason(payload.Resolution, payload.Explanation, payload.Evidence)
                is { } rejection)
                throw new ArgumentException(rejection);

            var prefix = args[1];
            var matches = !File.Exists(workspace.SqliteStatePath) ? [] :
                SqliteOrchestratorStateRepository.OpenReadOnly(workspace.SqliteStatePath)
                    .ListGoalIdStatusesAsync().GetAwaiter().GetResult()
                    .Where(goal => goal.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .Select(goal => goal.Id).Order(StringComparer.Ordinal).ToArray();
            if (matches.Length == 0) throw new ArgumentException($"unknown-goal: {prefix}");
            if (matches.Length > 1) throw new ArgumentException($"ambiguous-goal-prefix: {string.Join(", ", matches)}");
            var attribution = CliPersistentStateRunner.ResolveOperatorIntentAttribution(args,
                CliPersistentStateRunner.OperatorIntentSubmissionSource.Cli);
            var id = Guid.NewGuid().ToString("N");
            var intent = new OperatorIntentRecord(id, values.GetValueOrDefault("--idempotency-key") ?? id,
                OperatorIntentVerbs.AttributionResolve, matches[0], null,
                JsonSerializer.Serialize(payload, OperatorIntentJson.Options), [],
                attribution.Actor, attribution.Channel, attribution.AuthenticationAssurance, (time ?? TimeProvider.System).GetUtcNow(),
                ActorKind: attribution.ActorKind);
            var store = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
            var persisted = store.EnqueueAsync(intent).GetAwaiter().GetResult();
            OperatorIntentSubmissionOutput.PrintAnswer(persisted, workspace.OrchestratorDirectory, matches[0], json, output, error);
            return OperatorIntentSubmissionWait.RunIfRequested(persisted.Id, store, output, waitSeconds);
        }
        catch (Exception exception)
        {
            error.WriteLine($"Error: {exception.Message}");
            return 1;
        }
    }
}
