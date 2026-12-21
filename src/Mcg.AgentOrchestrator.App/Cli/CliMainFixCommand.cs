using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static class CliMainFixCommand
{
    internal static bool IsCommand(IReadOnlyList<string> args) => args.Count > 0 &&
        args[0].Equals(OperatorIntentVerbs.MainFix, StringComparison.OrdinalIgnoreCase);

    internal static bool Execute(IReadOnlyList<string> args, CliExecutionContext context)
    {
        var exitCode = Run(args, context.Workspace);
        if (exitCode != 0) throw new CliExitException(exitCode);
        return false;
    }

    internal static int Run(IReadOnlyList<string> args, OrchestratorWorkspace workspace,
        TimeProvider? time = null, TextWriter? output = null)
    {
        try
        {
            CliCommandHelp.ThrowIfInvalidFlags(args);
            args = OperatorIntentSubmissionOutput.StripJsonFlag(args, out var json);
            args = OperatorIntentSubmissionWait.Strip(args, out var waitSeconds);
            if (json && waitSeconds.HasValue || args.Count < 2 || string.IsNullOrWhiteSpace(args[1]) ||
                args[1].StartsWith("-", StringComparison.Ordinal))
                throw new ArgumentException(CliCommandHelp.MainFixUsage);

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var index = 2; index < args.Count; index++)
            {
                var flag = args[index];
                if (flag.ToLowerInvariant() is not ("--text-file" or "--idempotency-key" or "--operator-actor" or "--actor-kind"))
                    throw new ArgumentException(CliCommandHelp.MainFixUsage);
                if (++index >= args.Count || args[index].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException($"{flag} requires a value. {CliCommandHelp.MainFixUsage}");
                values[flag] = args[index];
            }

            var path = values.GetValueOrDefault("--text-file");
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                throw new ArgumentException($"main-fix requires an existing --text-file. {CliCommandHelp.MainFixUsage}");
            var note = File.ReadAllText(path);
            var revision = args[1];
            // Persist the canonical ID when available. The tick rejects unresolved inputs rather
            // than following a symbolic ref that starts resolving after submission.
            var commit = MainFixIntentHandler.ResolveTarget(workspace.ExecutionDirectory, revision) ?? revision;
            var attribution = CliPersistentStateRunner.ResolveOperatorIntentAttribution(args,
                CliPersistentStateRunner.OperatorIntentSubmissionSource.Cli);
            var id = Guid.NewGuid().ToString("N");
            var intent = new OperatorIntentRecord(id, values.GetValueOrDefault("--idempotency-key") ?? id,
                OperatorIntentVerbs.MainFix, OperatorIntentScopes.Workspace, null,
                JsonSerializer.Serialize(new MainFixOperatorIntentPayload(commit, note), OperatorIntentJson.Options), [],
                attribution.Actor, attribution.Channel, attribution.AuthenticationAssurance,
                (time ?? TimeProvider.System).GetUtcNow(), ActorKind: attribution.ActorKind);
            var store = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
            var persisted = store.EnqueueAsync(intent).GetAwaiter().GetResult();
            OperatorIntentSubmissionOutput.PrintWorkspace(persisted, workspace.OrchestratorDirectory, json, output);
            return OperatorIntentSubmissionWait.RunIfRequested(persisted.Id, store, output ?? Console.Out, waitSeconds);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Error: {error.Message}");
            return 1;
        }
    }
}
