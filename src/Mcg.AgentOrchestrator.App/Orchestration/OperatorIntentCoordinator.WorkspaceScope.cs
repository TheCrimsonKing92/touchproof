using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record OperatorLessonIntentServices(
    SqliteOperatorLessonStore Store,
    AdjudicationEvidenceResolver EvidenceResolver,
    Func<string, Goal?> GoalLookup,
    Func<string, IReadOnlyList<string>>? GoalIdsByPrefix = null,
    Func<Goal, bool>? IsGoalLanded = null)
{
    internal bool HasLanded(Goal goal) => IsGoalLanded?.Invoke(goal) ?? goal.Status == GoalStatus.Completed;
}

internal sealed class OperatorLessonRejectedException(string message) : Exception(message);

internal sealed partial class OperatorIntentCoordinator
{
    internal OperatorLessonIntentServices? Lessons { get; init; }
    internal ExperimentFlagIntentHandler? ExperimentFlags { get; init; }
    internal ExperimentDecideIntentHandler? ExperimentDecisions { get; init; }
    internal EpicOutcomeIntentHandler? EpicOutcomes { get; init; }
    internal OperatorDirectiveIntentHandler? Directives { get; init; }
    internal ExecutorSettingIntentHandler? ExecutorSettings { get; init; }
    internal ExecutorSlotController? SlotController { get; init; }
    internal IReadOnlyList<string> EvaluateExecutorSlots() => SlotController?.Evaluate() ?? [];
    internal ProviderResetRetainedSourceRecorder? ProviderResets { get; init; }
    internal ClaudeUsageBackfillIntentHandler? ClaudeUsageBackfills { get; init; }
    internal DriverUsageIntentHandler? DriverUsage { get; init; }
    internal GoalCreationOperatorIntentHandler? GoalCreation { get; init; }
    internal RevertedLandingRefileApplier? RevertedLandingRefile { get; init; }
    internal MainFixIntentHandler? MainFix { get; init; }

    public IReadOnlyList<string> ExecuteWorkspacePending(AgentOrchestratorKernel kernel) =>
        ExecuteWorkspacePending(kernel, out _);

    internal IReadOnlyList<string> ExecuteWorkspacePending(AgentOrchestratorKernel kernel, out bool deferred,
        string? verb = null)
    {
        deferred = false;
        var lines = new List<string>();
        for (var count = 0; count < MaxIntentsPerGoalPerTick; count++)
        {
            var claim = verb is null
                ? _store.ClaimNextAsync(OperatorIntentScopes.Workspace, ClaimOwner)
                : _store.ClaimNextByVerbAsync(OperatorIntentScopes.Workspace, verb, ClaimOwner);
            var intent = claim.GetAwaiter().GetResult();
            if (intent is null) break;
            bool replayed;
            string? outcomeSummary = null;
            string? refiledGoalId = null;
            string? refiledEvent = null;
            try
            {
                if (Lessons is null && intent.Verb is OperatorIntentVerbs.LessonRecord or OperatorIntentVerbs.LessonRetire or OperatorIntentVerbs.EscapeRecord)
                    throw new InvalidOperationException("Workspace intent services are unavailable.");
                replayed = intent.Verb switch
                {
                    OperatorIntentVerbs.GoalCreate => ApplyGoalCreation(kernel, intent, out outcomeSummary),
                    OperatorIntentVerbs.RevertedLandingRefile =>
                        (RevertedLandingRefile ?? throw new InvalidOperationException("Reverted landing re-file intent services are unavailable."))
                            .Apply(kernel, intent, out outcomeSummary, out refiledGoalId, out refiledEvent),
                    OperatorIntentVerbs.MainFix =>
                        (MainFix ?? throw new InvalidOperationException("Main-fix intent services are unavailable."))
                            .Apply(kernel, intent, out outcomeSummary),
                    OperatorIntentVerbs.ExecutorSetSlots or OperatorIntentVerbs.ExecutorSetEnabled or OperatorIntentVerbs.FocusedEvidenceSet =>
                        ApplyExecutorSetting(intent, out outcomeSummary),
                    OperatorIntentVerbs.ClaudeUsageBackfill =>
                        (ClaudeUsageBackfills ?? throw new InvalidOperationException("Claude usage backfill intent services are unavailable."))
                            .Apply(kernel, intent, out outcomeSummary),
                    OperatorIntentVerbs.DriverSessionRegister or OperatorIntentVerbs.DriverUsageRecord =>
                        (DriverUsage ?? throw new InvalidOperationException("Driver usage intent services are unavailable."))
                            .Apply(kernel, intent, out outcomeSummary),
                    OperatorIntentVerbs.LessonRecord => ApplyLessonRecord(kernel, intent, Lessons!),
                    OperatorIntentVerbs.LessonRetire => ApplyLessonRetire(intent, Lessons!),
                    OperatorIntentVerbs.EscapeRecord => ApplyEscapeRecord(kernel, intent, Lessons!,
                        Escapes ?? throw new InvalidOperationException("Escape intent services are unavailable.")),
                    OperatorIntentVerbs.ExperimentApplyFlag => (ExperimentFlags ?? throw new InvalidOperationException("Experiment intent services are unavailable.")).Apply(intent),
                    OperatorIntentVerbs.ExperimentRevertFlag => (ExperimentFlags ?? throw new InvalidOperationException("Experiment intent services are unavailable.")).Revert(intent),
                    OperatorIntentVerbs.ExperimentToggleFlag => (ExperimentFlags ?? throw new InvalidOperationException("Experiment intent services are unavailable.")).Toggle(intent),
                    OperatorIntentVerbs.ExperimentDecide => (ExperimentDecisions ?? throw new InvalidOperationException("Experiment intent services are unavailable.")).Apply(intent),
                    OperatorIntentVerbs.EpicOutcomeDefine or OperatorIntentVerbs.EpicOutcomeRecord =>
                        (EpicOutcomes ?? throw new InvalidOperationException("Epic outcome intent services are unavailable.")).Apply(intent),
                    OperatorIntentVerbs.DirectiveRecord =>
                        (Directives ?? throw new InvalidOperationException("Directive intent services are unavailable.")).Apply(intent),
                    OperatorIntentVerbs.DirectiveRetire =>
                        (Directives ?? throw new InvalidOperationException("Directive intent services are unavailable.")).Apply(intent),
                    OperatorIntentVerbs.DirectiveHandoff =>
                        (Directives ?? throw new InvalidOperationException("Directive intent services are unavailable.")).Apply(intent),
                    OperatorIntentVerbs.ProviderReset =>
                        (ProviderResets ?? throw new InvalidOperationException("Provider reset intent services are unavailable.")).Apply(kernel, intent, _utcNow()),
                    _ => throw new OperatorLessonRejectedException($"unsupported-workspace-verb {intent.Verb}")
                };
            }
            catch (GoalCreationIntentDeferredException ex)
            {
                deferred = true;
                lines.Add($"OPERATOR_INTENT id={intent.Id} verb={intent.Verb} scope=workspace result=deferred reason={Sanitize(ex.Message)}");
                break;
            }
            catch (RevertedLandingRefileApplier.RejectedException ex)
            {
                var diagnostic = Sanitize(ex.Message);
                var rejection = new RevertedLandingRefileApplier.Rejection(ex.Code, diagnostic);
                var outcome = JsonSerializer.Serialize(rejection, OperatorIntentJson.Options);
                _store.CompleteAsync(intent.Id, ClaimOwner, OperatorIntentStatus.Rejected, outcome, _utcNow())
                    .GetAwaiter().GetResult();
                lines.Add($"OPERATOR_INTENT id={intent.Id} verb={intent.Verb} scope=workspace result=rejected code={ex.Code} detail={diagnostic}");
                continue;
            }
            catch (Exception ex)
            {
                var reason = Sanitize(ex.Message);
                _store.CompleteAsync(intent.Id, ClaimOwner, OperatorIntentStatus.Rejected,
                    $"Rejected {intent.Verb}: {reason}", _utcNow()).GetAwaiter().GetResult();
                lines.Add($"OPERATOR_INTENT id={intent.Id} verb={intent.Verb} scope=workspace result=rejected reason={reason}");
                continue;
            }
            _store.CompleteAsync(intent.Id, ClaimOwner, OperatorIntentStatus.Applied,
                outcomeSummary is not null
                    ? $"Applied {intent.Verb}; tier=Mutate; replayed={replayed}; {outcomeSummary}."
                    : intent.Verb is OperatorIntentVerbs.ExperimentApplyFlag or OperatorIntentVerbs.ExperimentRevertFlag or OperatorIntentVerbs.ExperimentToggleFlag or OperatorIntentVerbs.EpicOutcomeDefine or OperatorIntentVerbs.EpicOutcomeRecord or OperatorIntentVerbs.ProviderReset
                    ? $"Applied {intent.Verb}; tier=Mutate; replayed={replayed}."
                    : replayed ? $"Applied; recovered lesson intent {intent.Id}." : $"Applied {intent.Verb}.",
                _utcNow()).GetAwaiter().GetResult();
            var goalField = refiledGoalId is null ? "" : $" goal={refiledGoalId}";
            lines.Add($"OPERATOR_INTENT id={intent.Id} verb={intent.Verb} scope=workspace result={(replayed ? "applied-recovered" : "applied")}{goalField}");
            if (refiledEvent is not null)
                lines.Add(refiledEvent);
        }
        return lines;
    }

    private bool ApplyGoalCreation(AgentOrchestratorKernel kernel, OperatorIntentRecord intent, out string summary)
    {
        var handler = GoalCreation ?? throw new InvalidOperationException("Goal creation intent services are unavailable.");
        var payload = JsonSerializer.Deserialize<GoalCreationOperatorIntentPayload>(intent.PayloadJson, OperatorIntentJson.Options)
            ?? throw new InvalidOperationException("GOAL_INTAKE_PAYLOAD_INVALID reason=missing-payload");
        if (payload.RequestKey != intent.IdempotencyKey)
            throw new InvalidOperationException("GOAL_INTAKE_PAYLOAD_INVALID reason=unexpected-key-or-command");

        return handler.Apply(kernel, payload, out summary);
    }

    private bool ApplyExecutorSetting(OperatorIntentRecord intent, out string summary)
    {
        var change = (ExecutorSettings ?? throw new InvalidOperationException("Executor setting intent services are unavailable."))
            .Apply(intent, _utcNow());
        summary = change.Summary;
        return !change.Changed;
    }

    private bool ApplyLessonRecord(AgentOrchestratorKernel kernel, OperatorIntentRecord intent,
        OperatorLessonIntentServices services)
    {
        if (services.Store.HasRecordSource(intent.Id)) return true;
        var payload = DeserializeLesson<LessonRecordOperatorIntentPayload>(intent);
        if (string.IsNullOrWhiteSpace(payload.Situation) || string.IsNullOrWhiteSpace(payload.Rule))
            throw new OperatorLessonRejectedException("lesson-situation-and-rule-required");
        var untilGoalId = ResolveUntilGoal(payload.UntilGoal, kernel, services);
        var evidence = ResolveLessonEvidence(payload.EvidenceReferences, payload.WorkingDirectory,
            payload.GoalId, kernel, services, required: true);
        var lesson = new OperatorLesson(intent.Id, payload.Situation, payload.Rule,
            payload.AppliesTo ?? [], evidence, intent.Actor, intent.ActorKind, intent.Channel,
            _utcNow(), payload.GoalId, null, null, null, null, untilGoalId);
        return !services.Store.TryAppendLesson(lesson, intent.Id);
    }

    private static string? ResolveUntilGoal(string? prefix, AgentOrchestratorKernel kernel,
        OperatorLessonIntentServices services)
    {
        if (prefix is null) return null;
        if (string.IsNullOrWhiteSpace(prefix))
            throw new OperatorLessonRejectedException($"until-goal-unknown prefix={prefix}");
        var ids = kernel.Goals.Select(goal => goal.Id.Value)
            .Where(id => id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Concat(services.GoalIdsByPrefix?.Invoke(prefix) ?? [])
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (ids.Length == 0)
            throw new OperatorLessonRejectedException($"until-goal-unknown prefix={prefix}");
        if (ids.Length > 1)
            throw new OperatorLessonRejectedException($"until-goal-ambiguous prefix={prefix}");
        var goal = kernel.Goals.FirstOrDefault(goal => goal.Id.Value == ids[0]) ?? services.GoalLookup(ids[0]);
        if (goal is null)
            throw new OperatorLessonRejectedException($"until-goal-unknown prefix={prefix}");
        if (services.HasLanded(goal))
            throw new OperatorLessonRejectedException($"until-goal-already-landed prefix={prefix}");
        return goal.Id.Value;
    }

    internal IReadOnlyList<string> RetireLandedUntilGoalLessons(AgentOrchestratorKernel kernel)
    {
        if (Lessons is null) return [];
        var lines = new List<string>();
        foreach (var lesson in Lessons.Store.List())
        {
            if (lesson.UntilGoalId is not { } id) continue;
            Goal? goal;
            try
            {
                goal = kernel.Goals.FirstOrDefault(goal => goal.Id.Value == id) ?? Lessons.GoalLookup(id);
                if (goal is null || !Lessons.HasLanded(goal)) continue;
            }
            catch (Exception ex)
            {
                lines.Add($"LESSON_RETIREMENT id={lesson.Id} result=goal-unavailable reason={Sanitize(ex.Message)}");
                continue;
            }
            var reason = $"until-goal-landed goal={id}";
            var result = Lessons.Store.TryAppendRetirement(lesson.Id, "until-goal-landed:" + lesson.Id,
                reason, [], "conductor", OperatorActorKind.Agent, "conductor", _utcNow());
            if (result == OperatorLessonRetireResult.Retired)
                lines.Add($"LESSON_RETIRED id={lesson.Id} reason={reason}");
        }
        return lines;
    }

    internal static Func<Goal, bool> BuildLessonLandedPredicate(string executionDirectory) => goal =>
        goal.Status == GoalStatus.Completed &&
        GoalOperationJournal.HasDurableLandingIntent(GoalOperationJournal.Read(executionDirectory, goal.Id));

    private bool ApplyLessonRetire(OperatorIntentRecord intent, OperatorLessonIntentServices services)
    {
        if (services.Store.HasRetirementSource(intent.Id)) return true;
        var payload = DeserializeLesson<LessonRetireOperatorIntentPayload>(intent);
        if (string.IsNullOrWhiteSpace(payload.LessonId) || string.IsNullOrWhiteSpace(payload.Reason))
            throw new OperatorLessonRejectedException("lesson-id-and-reason-required");
        var evidence = ResolveLessonEvidence(payload.EvidenceReferences, payload.WorkingDirectory,
            null, null, services, required: false);
        var outcome = services.Store.TryAppendRetirement(payload.LessonId, intent.Id,
            payload.Reason, evidence, intent.Actor, intent.ActorKind, intent.Channel, _utcNow());
        return outcome switch
        {
            OperatorLessonRetireResult.Retired => false,
            OperatorLessonRetireResult.Replayed => true,
            OperatorLessonRetireResult.UnknownLesson => throw new OperatorLessonRejectedException($"lesson-not-found {payload.LessonId}"),
            _ => throw new OperatorLessonRejectedException($"lesson-already-retired {payload.LessonId}")
        };
    }

    private static IReadOnlyList<EvidenceManifestEntry> ResolveLessonEvidence(
        IReadOnlyList<string>? references, string workingDirectory, string? goalId,
        AgentOrchestratorKernel? kernel, OperatorLessonIntentServices services, bool required)
    {
        if (required && (references is null || references.Count == 0))
            throw new OperatorLessonRejectedException("lesson-evidence-required <none>");
        Goal? goal = null;
        if (!string.IsNullOrWhiteSpace(goalId))
            goal = kernel?.Goals.FirstOrDefault(g => g.Id.Value == goalId) ?? services.GoalLookup(goalId);
        var entries = new List<EvidenceManifestEntry>();
        foreach (var reference in references ?? [])
        {
            if (string.IsNullOrWhiteSpace(reference))
                throw new OperatorLessonRejectedException("evidence-reference-unresolved <empty>");
            if (!services.EvidenceResolver.TryResolveForLesson(reference, workingDirectory, goal,
                    out var entry, out var rejection))
            {
                if (goalId is not null && goal is null &&
                    AdjudicationEvidenceResolver.LessonReferenceRequiresGoal(reference))
                    rejection = $"evidence-reference-unresolved {reference}";
                throw new OperatorLessonRejectedException(rejection);
            }
            entries.Add(entry);
        }
        return entries;
    }

    private static T DeserializeLesson<T>(OperatorIntentRecord intent)
    {
        try { return Deserialize<T>(intent); }
        catch (InvalidOperationException ex)
        {
            throw new OperatorLessonRejectedException($"invalid-lesson-payload {Sanitize(ex.Message)}");
        }
    }
}
