using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Cli;

internal sealed record PreparedOperatorAdjudication(
    string Shape,
    string Text,
    IReadOnlyList<string> EvidenceReferences,
    string WorkingDirectory,
    string? Cause,
    string? Reversibility,
    string? Precedent,
    string? RulingText = null);

internal static partial class CliCommandHandlers
{
    private static GoalScopedTaskMutationCommand PrepareAdjudicationMutation(
        IReadOnlyList<string> parts,
        bool hasInlineGoalPrefix,
        OrchestratorWorkspace workspace)
    {
        var taskIndex = ResolveGoalScopedTaskArgumentIndex(parts, hasInlineGoalPrefix, CliCommandHelp.AdjudicateUsage);
        var shapeIndex = taskIndex + 1;
        RequireRemainingArgument(parts, shapeIndex, CliCommandHelp.AdjudicateUsage);
        var rulingTextFile = GetFlagValue(parts, "--ruling-text-file");
        if (rulingTextFile is not null && !AdjudicationRouteCause.IsRoute(parts[shapeIndex]))
            throw new ArgumentException("ruling-requires-route: --ruling-text-file is accepted only with route. " + CliCommandHelp.AdjudicateUsage);
        if (rulingTextFile is not null && !File.Exists(rulingTextFile))
            throw new FileNotFoundException($"Adjudication ruling text file not found: {rulingTextFile}", rulingTextFile);
        var textFile = GetFlagValue(parts, "--text-file")
            ?? throw new ArgumentException($"adjudicate requires --text-file <path>. {CliCommandHelp.AdjudicateUsage}");
        if (!File.Exists(textFile))
            throw new FileNotFoundException($"Adjudication text file not found: {textFile}", textFile);

        var prepared = new PreparedOperatorAdjudication(
            parts[shapeIndex],
            File.ReadAllText(textFile, System.Text.Encoding.UTF8),
            GetAdjudicationEvidence(parts),
            workspace.RootDirectory,
            AdjudicationRouteCause.Validate(parts[shapeIndex], GetFlagValue(parts, "--cause")),
            GetFlagValue(parts, "--reversibility"),
            GetFlagValue(parts, "--precedent"),
            rulingTextFile is null ? null : File.ReadAllText(rulingTextFile, System.Text.Encoding.UTF8));
        return new GoalScopedTaskMutationCommand(
            OperatorIntentVerbs.Adjudicate,
            parts,
            Text: null,
            ProgressStatus: null,
            ManualVerification: null,
            RetryRoundKind: null,
            RetryPolicy: AutonomyPolicy.Default,
            Adjudication: prepared);
    }

    internal static AdjudicateOperatorIntentPayload BuildAdjudicationPayload(
        GoalScopedTaskMutationCommand command,
        OrchestratorWorkspace workspace,
        Goal goal,
        TaskSpec task)
    {
        var prepared = command.Adjudication
            ?? throw new InvalidOperationException("Prepared adjudicate command is missing its typed payload.");
        var stateDbPath = Path.Combine(workspace.OrchestratorDirectory, "state.db");
        var expectedGoalStateVersion = SqliteOrchestratorStateRepository
            .TryLoadGoalStateVersionAsync(stateDbPath, goal.Id.Value)
            .GetAwaiter()
            .GetResult()
            ?? throw new InvalidOperationException($"Goal state version is unavailable for '{goal.Id.Value}'.");
        return new AdjudicateOperatorIntentPayload(
            prepared.Shape,
            prepared.Text,
            prepared.EvidenceReferences,
            expectedGoalStateVersion,
            prepared.WorkingDirectory,
            prepared.Cause,
            prepared.Reversibility,
            prepared.Precedent,
            Mcg.AgentOrchestrator.App.Orchestration.AdjudicationPrecondition.Capture(goal, task),
            RulingText: prepared.RulingText);
    }

    internal static OperatorActorKind ParseOperatorActorKind(string? value)
    {
        if (value is null)
            return OperatorActorKind.Human;
        if (!Enum.TryParse<OperatorActorKind>(value, ignoreCase: true, out var kind) || !Enum.IsDefined(kind))
            throw new ArgumentException("--actor-kind must be Human or Agent.");
        return kind;
    }

    private static IReadOnlyList<string> GetAdjudicationEvidence(IReadOnlyList<string> parts)
    {
        var evidence = new List<string>();
        for (var index = 1; index < parts.Count; index++)
        {
            if (!parts[index].Equals("--evidence", StringComparison.OrdinalIgnoreCase))
                continue;
            while (++index < parts.Count && !parts[index].StartsWith("--", StringComparison.Ordinal))
                evidence.Add(parts[index]);
            index--;
        }
        return evidence.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value.Trim()).ToArray();
    }
}
