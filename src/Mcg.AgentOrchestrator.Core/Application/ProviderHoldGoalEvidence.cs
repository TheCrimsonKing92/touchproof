namespace Mcg.AgentOrchestrator.Core;

/// <summary>Detached binding history from one goal that has left the working set.</summary>
public sealed record ProviderHoldGoalEvidence
{
    // The existing hold readers accept Goal. This view contains only their input fields and
    // is constructed from scratch so deferred histories and unrelated receipts cannot follow it.
    internal Goal View { get; }
    public GoalId Id => View.Id;
    public GoalStatus Status => View.Status;
    public bool IsTerminal => View.IsTerminal;
    public bool IsMetadataOnly => View.IsMetadataOnly;

    private ProviderHoldGoalEvidence(Goal view) => View = view;

    internal static ProviderHoldGoalEvidence Project(Goal source)
    {
        var id = new GoalId(source.Id.Value);
        var timeline = source.Timeline.Select(evt => ProjectEvent(evt, id)).OfType<ProgressEvent>().ToArray();
        var probeTasks = timeline.Where(evt => evt.TaskId is not null &&
                ProviderBudgetHoldSchedules.TryParseProbe(evt, out _))
            .Select(evt => evt.TaskId!).ToHashSet();
        var tasks = source.Tasks.Select(task => ProjectTask(task, probeTasks.Contains(task.Id))).ToArray();
        return new(Goal.CreateProviderHoldView(id, source.Status, source.IsMetadataOnly, tasks, timeline));
    }

    private static TaskSpec ProjectTask(TaskSpec source, bool hasProbe)
    {
        var attempts = new Dictionary<TaskDispatchRecord, TaskDispatchRecord>();
        var variants = new Dictionary<DateTimeOffset, int>();
        var dispatches = source.DispatchHistory.Select(ProjectDispatch).ToArray();
        var last = source.LastDispatch is { } dispatch ? ProjectDispatch(dispatch) : null;
        var verifications = source.VerificationHistory.Select(verification => ProjectVerification(verification, hasProbe));
        return TaskSpec.CreateProviderHoldView(new(source.Id.Value), source.RequiredRole, source.Status,
            source.AssignedAgentId is { } agent ? new(agent.Value) : null,
            source.LatestProviderBudgetRecoveryAt, last, source.LastProcess is { IsRunning: true }, dispatches, verifications);

        TaskDispatchRecord ProjectDispatch(TaskDispatchRecord dispatch)
        {
            if (attempts.TryGetValue(dispatch, out var existing)) return existing;
            var variant = variants.GetValueOrDefault(dispatch.DispatchedAt);
            variants[dispatch.DispatchedAt] = variant + 1;
            var view = new TaskDispatchRecord(dispatch.WorkerName, "", "", dispatch.DispatchedAt,
                ProviderName: dispatch.ProviderName, ModelName: dispatch.ModelName, WorkerProviderKind: dispatch.WorkerProviderKind,
                ClaudeCredentialSourceDirectory: dispatch.ClaudeCredentialSourceDirectory,
                ClaudeApiHoldIdentity: dispatch.ClaudeApiHoldIdentity) { ProviderHoldAttemptVariant = variant };
            attempts.Add(dispatch, view);
            return view;
        }
    }

    private static TaskVerificationRecord ProjectVerification(TaskVerificationRecord source, bool hasProbe)
    {
        var view = new TaskVerificationRecord("", "", source.ExitCode, "", "", source.CompletedAt,
            StandardErrorPath: source.StandardErrorPath, ProviderFailureKind: source.ProviderFailureKind,
            DispatchStartedAt: source.DispatchStartedAt,
            OrchestratorFailureReason: string.IsNullOrWhiteSpace(source.OrchestratorFailureReason) ? null : "recorded",
            CompletionVerdictVerifiedSuccess: source.CompletionVerdictVerifiedSuccess,
            CompletionVerdictRule: source.CompletionVerdictRule, EvidenceSource: source.EvidenceSource,
            DispatchAttemptAt: source.DispatchAttemptAt);
        ProviderHoldEvidence.RegisterRetained(view, source);
        if (hasProbe) ProviderHoldProbeCompletion.RegisterRetained(view, source);
        return view;
    }

    private static ProgressEvent? ProjectEvent(ProgressEvent source, GoalId goalId)
    {
        var message = "";
        if (ProviderBudgetHoldSchedules.TryParseStandaloneResult(source, out var result))
            message = ProviderBudgetHoldSchedules.FormatStandaloneResult(result with { Reason = "" });
        else if (ProviderBudgetHoldSchedules.ReadMarkerBinding(source) is not null)
            message = source.Message;
        else if (source.Kind != ProgressKind.TaskDispatchRecorded &&
            !ProviderBudgetHoldSchedules.InvalidatesProbeReservation(source, source.TaskId))
            return null;

        return new(source.GoalId == goalId ? goalId : new(source.GoalId.Value),
            source.TaskId is { } taskId ? new(taskId.Value) : null, source.Kind, message, source.OccurredAt,
            OperatorIntentCreatedAt: source.OperatorIntentCreatedAt);
    }

    internal void AddEstimatedBytes(SizeEstimate estimate)
    {
        estimate.Add(this, 24);
        // Goal/task views include their fixed objects, empty collections and populated list headers.
        estimate.Add(View, 1536);
        estimate.ReferenceList(View.Tasks.Count);
        estimate.Add(Id, 24, Id.Value);
        foreach (var task in View.Tasks)
        {
            estimate.Add(task, 896);
            estimate.Add(task.Id, 24, task.Id.Value);
            if (task.AssignedAgentId is { } agent) estimate.Add(agent, 24, agent.Value);
            if (task.LastProcess is { } process) estimate.Add(process, 152);
            estimate.ReferenceList(task.DispatchHistory.Count);
            estimate.ReferenceList(task.VerificationHistory.Count);
            foreach (var dispatch in task.DispatchHistory) AddDispatch(dispatch);
            if (task.LastDispatch is { } last) AddDispatch(last);
            foreach (var verification in task.VerificationHistory)
            {
                estimate.Add(verification, 424, verification.StandardErrorPath, verification.CompletionVerdictRule);
                var evidence = ProviderHoldEvidence.Read(verification);
                estimate.Add(evidence, 72, evidence.RetainedModel);
                if (ProviderHoldProbeCompletion.GetRetained(verification) is { } completion)
                    estimate.Add(completion, 32, completion.TextDigest);
            }
        }
        foreach (var evt in View.Timeline)
        {
            estimate.Add(evt, 208, evt.Message); // Includes one immutable-list node.
            estimate.Add(evt.GoalId, 24, evt.GoalId.Value);
            if (evt.TaskId is { } taskId) estimate.Add(taskId, 24, taskId.Value);
        }

        void AddDispatch(TaskDispatchRecord dispatch) =>
            estimate.Add(dispatch, 448, dispatch.WorkerName, dispatch.ProviderName, dispatch.ModelName,
                dispatch.ClaudeCredentialSourceDirectory, dispatch.ClaudeApiHoldIdentity);
    }

    /// <summary>
    /// Approximate 64-bit managed layout, including 16-byte object headers, 8-byte references,
    /// 24-byte array headers and UTF-16 strings rounded to eight bytes. The per-type allowances
    /// include fixed adapter storage and assume power-of-two list capacity. Counts shared objects
    /// once by reference. Runtime cache and retention-index bookkeeping are outside this estimate.
    /// </summary>
    internal sealed class SizeEstimate
    {
        private readonly HashSet<object> _seen = new(ReferenceEqualityComparer.Instance);
        internal long Bytes { get; private set; }

        internal void Add(object value, int bytes, params string?[] strings)
        {
            if (!_seen.Add(value)) return;
            Bytes += bytes;
            foreach (var text in strings)
                if (!string.IsNullOrEmpty(text) && _seen.Add(text)) Bytes += (29L + 2L * text.Length) & ~7L;
        }

        internal void ReferenceList(int count)
        {
            if (count == 0) return;
            var capacity = System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(4, count));
            Bytes += 24L + 8L * capacity;
        }
    }
}
