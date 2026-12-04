using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliEscapeCommands
{
    internal static bool IsCommand(IReadOnlyList<string> args) =>
        args.Count > 0 && args[0].Equals("escape", StringComparison.OrdinalIgnoreCase);

    internal static int Run(IReadOnlyList<string> args, OrchestratorWorkspace workspace,
        TextWriter? output = null)
    {
        try
        {
            CliCommandHelp.ThrowIfInvalidFlags(args);
            args = OperatorIntentSubmissionOutput.StripJsonFlag(args, out var emitAgentReadEnvelope);
            args = OperatorIntentSubmissionWait.Strip(args, out var waitSeconds);
            if (emitAgentReadEnvelope && waitSeconds.HasValue)
                throw new ArgumentException(CliCommandHelp.EscapeUsage);
            if (args.Count < 2 || !args[1].Equals("record", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException(CliCommandHelp.EscapeUsage);
            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "--goal", "--reason", "--evidence", "--found-by-goal", "--actor-kind",
                "--operator-actor", "--idempotency-key"
            };
            var values = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            for (var index = 2; index < args.Count; index++)
            {
                var flag = args[index];
                if (!allowed.Contains(flag)) throw new ArgumentException($"Unexpected escape argument '{flag}'.");
                if (++index >= args.Count || args[index].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException($"{flag} requires a value.");
                if (!values.TryGetValue(flag, out var list)) values[flag] = list = [];
                list.Add(args[index]);
            }
            string? One(string flag) => values.TryGetValue(flag, out var list) ? list.LastOrDefault() : null;
            string Required(string flag) => !string.IsNullOrWhiteSpace(One(flag)) ? One(flag)! :
                throw new ArgumentException($"{flag} requires non-empty text.");
            var payload = new EscapeRecordOperatorIntentPayload(Required("--goal"), Required("--reason"),
                values.TryGetValue("--evidence", out var evidence) ? evidence : [],
                One("--found-by-goal"), Environment.CurrentDirectory);
            var attribution = CliPersistentStateRunner.ResolveOperatorIntentAttribution(args,
                CliPersistentStateRunner.OperatorIntentSubmissionSource.Cli);
            var id = Guid.NewGuid().ToString("N");
            var intent = new OperatorIntentRecord(id, One("--idempotency-key") ?? id,
                OperatorIntentVerbs.EscapeRecord, OperatorIntentScopes.Workspace, null,
                JsonSerializer.Serialize(payload, OperatorIntentJson.Options), [], attribution.Actor,
                attribution.Channel, attribution.AuthenticationAssurance, DateTimeOffset.UtcNow,
                ActorKind: attribution.ActorKind);
            var store = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory,
                workspace.LogDirectory);
            var persisted = store.EnqueueAsync(intent).GetAwaiter().GetResult();
            OperatorIntentSubmissionOutput.PrintWorkspace(persisted, workspace.OrchestratorDirectory,
                emitAgentReadEnvelope, output);
            return OperatorIntentSubmissionWait.RunIfRequested(persisted.Id, store, output ?? Console.Out, waitSeconds);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }
}
