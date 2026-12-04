using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal static partial class CliPersistentStateRunner
{
    internal static bool SubmitPolicyChangeApprovalIntent(
        IReadOnlyList<string> args,
        ITransactionalOrchestratorStateRepository stateRepository,
        OrchestratorWorkspace workspace,
        ref Goal? currentGoal,
        OperatorIntentSubmissionSource submissionSource,
        TextWriter output)
    {
        CliCommandHelp.ThrowIfInvalidFlags(args);
        args = OperatorIntentSubmissionWait.Strip(args, out var emitAgentReadEnvelope, out var waitSeconds);
        if (args.Count < 4 || args[1].StartsWith("--", StringComparison.Ordinal) ||
            !AcceptancePolicyChangeDecision.IsFullSha(args[2]))
            throw new ArgumentException(CliCommandHelp.ApprovePolicyChangeUsage);
        var textFile = ResolveFlagValue(args, "--text-file")
            ?? throw new ArgumentException(CliCommandHelp.ApprovePolicyChangeUsage);
        var reason = File.ReadAllText(textFile, System.Text.Encoding.UTF8);
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("Approval reason file cannot be empty.");
        var attribution = ResolveOperatorIntentAttribution(args, submissionSource);
        if (attribution.ActorKind != OperatorActorKind.Human || attribution.AuthenticationAssurance != "local-process")
            throw new InvalidOperationException("Acceptance policy approval requires a human local operator.");
        var goalId = ResolveSingleGoalCommandGoalId(stateRepository, currentGoal?.Id.Value, args[1]);
        var intentId = Guid.NewGuid().ToString("N");
        var record = new OperatorIntentRecord(
            intentId, ResolveFlagValue(args, "--idempotency-key") ?? intentId,
            OperatorIntentVerbs.ApprovePolicyChange, goalId.Value, null,
            JsonSerializer.Serialize(new ApprovePolicyChangeOperatorIntentPayload(args[2].ToLowerInvariant(), reason), OperatorIntentJson.Options),
            [Path.GetFullPath(textFile)], attribution.Actor, attribution.Channel,
            attribution.AuthenticationAssurance, DateTimeOffset.UtcNow, ActorKind: attribution.ActorKind);
        var store = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        var persisted = store.EnqueueAsync(record).GetAwaiter().GetResult();
        OperatorIntentSubmissionOutput.PrintAnswer(persisted, workspace.OrchestratorDirectory,
            goalId.Value, emitAgentReadEnvelope, output);
        return OperatorIntentSubmissionWait.RunIfRequested(persisted, store, output, waitSeconds);
    }
}
