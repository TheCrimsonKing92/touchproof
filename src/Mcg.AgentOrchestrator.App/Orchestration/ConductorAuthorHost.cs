using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorAuthorHost
{
    internal const int MaxAttempts = 2;
    private readonly ConductorAuthorClaimStore _claims;
    private readonly Func<Goal, string>? _prospectiveBasis;
    private readonly ICollaborationItemStore _collaboration;
    private readonly IConductorAuthorModelRound _model;
    private readonly IOperatorIntentStore _intents;
    private readonly SpecRefinerPrecedentStore _precedents;
    private readonly StandingRulingStore? _standingRulings;
    private readonly StandingRulingActivityLog? _standingRulingActivity;
    private readonly Func<Goal, string> _workingDirectory;
    private readonly IGoalLifecycleEventWriter _lifecycle;
    private readonly ConductEventLogWriter _conduct;
    private readonly ConductorLessonSelector? _lessons;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly AuthorRecommendationApplication _recommendations;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Dictionary<string, (ConductorAuthorItem Item, Task<string> Round)> _rounds = new(StringComparer.Ordinal);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal ConductorAuthorHost(
        ConductorAuthorClaimStore claims, ICollaborationItemStore collaboration,
        IConductorAuthorModelRound model, IOperatorIntentStore intents,
        SpecRefinerPrecedentStore precedents, Func<Goal, string> workingDirectory,
        IGoalLifecycleEventWriter lifecycle, ConductEventLogWriter conduct,
        Func<DateTimeOffset>? utcNow = null, bool enabled = true,
        ConductorLessonSelector? lessons = null, Func<TimeSpan?>? recommendationWait = null,
        StandingRulingStore? standingRulings = null, StandingRulingActivityLog? standingRulingActivity = null,
        Func<Goal, string>? prospectiveBasis = null)
    {
        _claims = claims;
        _prospectiveBasis = prospectiveBasis;
        _collaboration = collaboration;
        _model = model;
        _intents = intents;
        _precedents = precedents;
        _standingRulings = standingRulings;
        _standingRulingActivity = standingRulingActivity;
        _workingDirectory = workingDirectory;
        _lifecycle = lifecycle;
        _conduct = conduct;
        _lessons = lessons;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _recommendations = new AuthorRecommendationApplication(collaboration, intents, conduct, _utcNow,
            recommendationWait ?? (() => TimeSpan.FromSeconds(
                Mcg.AgentOrchestrator.Core.Conductor.ConductorAutonomyPolicy.DefaultAuthorRecommendationWaitSeconds)));
        Enabled = enabled;
    }

    internal bool Enabled { get; set; }
    internal IReadOnlyCollection<Task<string>> CurrentRounds => _rounds.Values.Select(value => value.Round).ToArray();

    internal static ConductorAuthorHost CreateDefault(OrchestratorWorkspace workspace, bool enabled) => new(
        new ConductorAuthorClaimStore(Path.Combine(workspace.OrchestratorDirectory, "author-claims.db")),
        CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory),
        new ClaudeConductorAuthorModelRound(Path.Combine(workspace.OrchestratorDirectory, "author-rounds"),
            catalogLoader: () => ModelFunctionCatalogStore.Load(workspace.ModelFunctionCatalogPath)),
        SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory),
        new SpecRefinerPrecedentStore(workspace.SpecRefinerPrecedentsPath),
        goal => GoalWorktrees.TryResolve(workspace.ExecutionDirectory, goal.Id) ?? workspace.ExecutionDirectory,
        new GoalLifecycleEventWriter(workspace.GoalLifecycleEventsDirectory, integrationBranch: workspace.IntegrationBranch),
        new ConductEventLogWriter(workspace.ConductEventsLogPath),
        enabled: enabled,
        lessons: new ConductorLessonSelector(workspace.OperatorLessonsStorePath,
            message => new ConductEventLogWriter(workspace.ConductEventsLogPath)
                .Append("author-lessons", null, message)),
        recommendationWait: () => AuthorRecommendationApplication.LoadWait(workspace.OrchestratorDirectory),
        standingRulings: new StandingRulingStore(workspace.StandingRulingsPath),
        standingRulingActivity: new StandingRulingActivityLog(workspace.StandingRulingActivityPath),
        prospectiveBasis: goal => ConductorAuthorProspectiveDeferral.Basis(goal, workspace));

    private IReadOnlyList<StandingRuling> FindCoveringRulings(
        Goal goal, ConductorAuthorItem item, IReadOnlyList<CollaborationItem> collaborationItems,
        out string? correlationKey)
    {
        correlationKey = null;
        if (_standingRulings is null || item.TargetKind != OperatorAnswerTargetKind.Clarification)
            return [];

        correlationKey = collaborationItems.FirstOrDefault(candidate => candidate.Id == item.TargetId)?.CorrelationKey;
        if (correlationKey is null)
            return [];

        // Model forks that retain the original topic also retain their blast radius.
        // Older questions only stored the routing topic. Criterion questions also use routing topics.
        var forkId = correlationKey;
        var fork = goal.RefinedSpec?.OpenQuestions.FirstOrDefault(question =>
            question.Id == forkId &&
            string.Equals(question.Status, "Open", StringComparison.OrdinalIgnoreCase) &&
            question is { Criterion: null, BlastRadius: not null });
        if (fork is null)
            return [];

        return _standingRulings.FindCoveringAsync(fork.ForkKind, fork.TopicKey, fork.Question)
            .GetAwaiter().GetResult();
    }

    internal IReadOnlySet<GoalId> ServiceTick(AgentOrchestratorKernel kernel, string? onlyGoalId = null)
    {
        var changed = new HashSet<GoalId>();
        AuthorOwnerQuestionHoldReconciler.Reconcile(kernel, _collaboration, _conduct, onlyGoalId, changed);
        if (!Enabled) return changed;
        _recommendations.ServiceTick(kernel, onlyGoalId);
        (_model as IConductorModelBindingRefresh)?.RefreshBindings();
        Harvest(kernel, onlyGoalId, changed);
        foreach (var goal in kernel.Goals.Where(goal => !goal.IsTerminal &&
                     (onlyGoalId is null || goal.Id.Value == onlyGoalId)))
        {
            if (ConductorOwnerQuestionHolds.ExcludesFromWalk(goal.CurrentHold?.State)) continue;
            var items = _collaboration.ListAsync(goal.Id.Value).GetAwaiter().GetResult();
            if (!ConductorAuthorItems.Detect(goal, items, kernel.HumanInputRequests, []).Any()) continue;
            var intents = _intents.ListForGoalAsync(goal.Id.Value, int.MaxValue).GetAwaiter().GetResult();
            var pending = ConductorAuthorItems.Detect(goal, items, kernel.HumanInputRequests, intents, _prospectiveBasis);
            if (RestoreRejectedGrantHold(kernel, goal, pending, intents, changed))
                continue;
            foreach (var item in pending)
            {
                if (!_claims.TryClaim(item, _utcNow())) continue;
                try
                {
                    var precedent = string.IsNullOrWhiteSpace(item.ForkKind) ? null :
                        _precedents.TryGetPrecedentAsync(item.ForkKind).GetAwaiter().GetResult();
                    var coveringRulings = FindCoveringRulings(goal, item, items, out var correlationKey);
                    var attempt = _claims.Attempt(item.Identity);
                    var directory = _workingDirectory(goal);
                    var candidate = ScopeGrantCandidate(kernel, goal, item, _ => directory, includeWorkerRequests: true);
                    var comparison = candidate?.CriterionRewrite is { } rewrite
                        ? $"\n\nCurrent criterion:\n{rewrite.Current}\nProposed criterion:\n{rewrite.Proposed}"
                        : "";
                    if (candidate?.IsReviewerFinding == true)
                        comparison += "\nThis Reviewer finding requires a file edit. Use scope-add: if eligible or ask-owner with the reason.";
                    var promptItem = candidate is null ? item : item with
                    {
                        ForkKind = candidate.ForkKind,
                        Question = $"{item.Question}\n\nScope eligibility:\n{candidate.Describe()}\nRequest purpose: {candidate.Purpose}{comparison}"
                    };
                    var input = new ConductorAuthorRoundInput(promptItem, goal.Objective,
                        JsonSerializer.Serialize(goal.RefinedSpec, Json), precedent,
                        _lessons?.Select(ConductorLessonSelector.AuthorTags(item.ForkKind)), attempt,
                        () => _claims.TryConsumeFallbackAttempt(item.Identity, attempt), coveringRulings);
                    var round = Task.Run(() => _model.DispatchAsync(input, directory, _shutdown.Token), _shutdown.Token);
                    var runningItem = correlationKey is not null && coveringRulings.Count > 0
                        ? item with { StandingRulingCoverage = new(correlationKey,
                            coveringRulings.Select(ruling => ruling.Id).ToArray()) }
                        : item;
                    _rounds.Add(item.Identity, (runningItem, round));
                }
                catch (Exception ex)
                {
                    _claims.Complete(item.Identity, "model-failure");
                    Record(item, "model-failure", $"dispatch:{ex.GetType().Name}");
                }
            }
        }
        Harvest(kernel, onlyGoalId, changed);
        HarvestReady(kernel, onlyGoalId, changed);
        return changed;
    }

    internal void Stop()
    {
        var interrupted = _rounds.Where(entry => !entry.Value.Round.IsCompleted)
            .Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal);
        _shutdown.Cancel();
        var drained = true;
        try { drained = Task.WhenAll(_rounds.Values.Select(value => value.Round)).Wait(TimeSpan.FromSeconds(30)); }
        catch (AggregateException) { }
        foreach (var (identity, running) in _rounds)
        {
            if (running.Round.IsCompletedSuccessfully)
            {
                _claims.Preserve(running.Item, running.Round.Result);
                Record(running.Item, "ready", "conductor-stop");
            }
            else if (interrupted.Contains(identity) &&
                     (!running.Round.IsCompleted || running.Round.IsCanceled ||
                      running.Round.Exception?.GetBaseException() is OperationCanceledException))
            {
                var released = _claims.Release(identity);
                Record(running.Item, released ? "released" : "model-failure", "conductor-stop");
            }
            else
            {
                _claims.Complete(identity, "model-failure");
                Record(running.Item, "model-failure", "conductor-stop");
            }
        }
        _rounds.Clear();
        if (!drained)
            throw new InvalidOperationException("Author model rounds did not drain after conductor shutdown cancellation.");
    }

    private void Harvest(AgentOrchestratorKernel kernel, string? onlyGoalId, HashSet<GoalId> changed)
    {
        foreach (var (identity, running) in _rounds.ToArray())
        {
            if (onlyGoalId is not null && running.Item.GoalId != onlyGoalId) continue;
            if (!running.Round.IsCompleted) continue;
            _rounds.Remove(identity);
            var item = running.Item;
            if (!running.Round.IsCompletedSuccessfully)
            {
                var attempt = _claims.Attempt(identity);
                var failure = running.Round.Exception?.GetBaseException();
                var terminal = (failure as ConductorModelRoundException)?.TerminalReason;
                var retry = attempt < MaxAttempts && terminal is null;
                var reason = running.Round.IsCanceled ? "timeout" : ConductorRoundModelResolver.ConductReason(failure,
                    failure is ConductorModelRoundException ? nameof(InvalidOperationException) : failure?.GetType().Name ?? "model-failure");
                _claims.Complete(identity, retry ? "retryable" : "model-failure");
                Record(item, retry ? "retry-scheduled" : "model-failure", $"{reason} attempt={attempt}/{MaxAttempts}" +
                    (terminal is null ? "" : $" terminal={terminal}"));
                continue;
            }
            _claims.Preserve(item, running.Round.Result);
        }
    }

    private void HarvestReady(AgentOrchestratorKernel kernel, string? onlyGoalId, HashSet<GoalId> changed)
    {
        foreach (var ready in _claims.Ready()
                     .OrderByDescending(entry => RequiresOwner(kernel, entry.Item, entry.Output)))
        {
            if (onlyGoalId is not null && ready.Item.GoalId != onlyGoalId) continue;
            var goal = kernel.Goals.FirstOrDefault(candidate => candidate.Id.Value == ready.Item.GoalId);
            if (goal is not null && ConductorOwnerQuestionHolds.ExcludesFromWalk(goal.CurrentHold?.State) && (ConductorAuthorResultParser.Parse(ready.Output)?.Kind != "answer" || RequiresOwner(kernel, ready.Item, ready.Output))) continue;
            if (_rounds.Values.Any(running => running.Item.GoalId == ready.Item.GoalId)) continue;
            ProcessCompleted(kernel, ready.Item, ready.Output, changed);
        }
    }

    private bool RequiresOwner(AgentOrchestratorKernel kernel, ConductorAuthorItem item, string output)
    {
        var result = ConductorAuthorResultParser.Parse(output);
        var goal = kernel.Goals.FirstOrDefault(goal => goal.Id.Value == item.GoalId);
        var brief = goal?.Objective;
        var grantRequested = HasGrantDisposition(result?.Text);
        if (goal is not null &&
            ScopeGrantCandidate(kernel, goal, item, _workingDirectory, includeWorkerRequests: ChecksWorkerGrant(result)) is { } candidate)
        {
            if (!candidate.Eligible)
                return AmendmentRepair(kernel, item, candidate).Decline is null;
            return (candidate.IsReviewerFinding || result is not null) && GrantEscalationReason(item, result, candidate) is not null;
        }
        if (grantRequested)
            return true;
        return result?.Kind == "ask-owner" && ConductorAuthorAnswerRouting.SettleOwnedBrief(item, brief) is null ||
            result?.Kind == "answer" &&
            ConductorAuthorAnswerRouting.Decide(item, result.Text!, result.EvidenceReferences,
                brief, result.BriefCitations).EscalationReason is not null;
    }

    private void ProcessCompleted(AgentOrchestratorKernel kernel, ConductorAuthorItem item,
        string output, HashSet<GoalId> changed)
    {
            var identity = item.Identity;
            var goal = kernel.Goals.FirstOrDefault(candidate => candidate.Id.Value == item.GoalId);
            var result = ConductorAuthorResultParser.Parse(output, item.ForkKind);
            if (goal is null || goal.IsTerminal || !IsStillEligible(kernel, goal, item, result?.Kind == "defer"))
            {
                _claims.Complete(identity, "superseded");
                Record(item, "no-action", "item-superseded");
                return;
            }
            if (ConductorOwnerQuestionHolds.ExcludesFromWalk(goal.CurrentHold?.State) && (result?.Kind != "answer" || RequiresOwner(kernel, item, output)))
                throw new InvalidOperationException($"Cannot process Author item {identity} while an owner question holds its goal.");
            var candidate = ScopeGrantCandidate(kernel, goal, item, _workingDirectory,
                includeWorkerRequests: ChecksWorkerGrant(result));
            if (candidate is not null && (candidate.IsReviewerFinding || result is not null || !candidate.Eligible))
            {
                SubmitScopeGrant(kernel, goal, item, result, candidate, changed);
                return;
            }
            if (result is null)
            {
                _claims.Complete(identity, "unparseable");
                Record(item, "model-failure", string.IsNullOrWhiteSpace(output)
                    ? ConductorRoundModelResolver.WithModel("unparseable-output", _model.ModelAlias) : "unparseable-output");
                return;
            }
            if (result.Kind == "defer")
            {
                ConductorAuthorProspectiveDeferral.Complete(item, _claims, _conduct);
                return;
            }
            if (result.Kind == "ask-owner")
            {
                if (ConductorAuthorAnswerRouting.SettleOwnedBrief(item, goal.Objective) is { } settlement)
                {
                    var references = settlement.GroundedCitations!.Select(citation => $"brief-span={citation}")
                        .Append("grounded-reason=model-ask-owner").ToArray();
                    SubmitAnswer(item, settlement.SubmittedText, references, null, "grounded-answer");
                    return;
                }
                Escalate(kernel, goal, item, result.Question!, result.Recommendation!, "model-ask-owner", changed);
                _claims.Complete(identity, "owner-question");
                return;
            }
            if (result.Kind == "frozen-fact-ruling")
            {
                SubmitRuling(kernel, goal, item, result.Ruling!, changed);
                return;
            }
            SubmitCheckedAnswer(kernel, goal, item, result, changed);
    }

    private static AuthorScopeGrantEligibility.Candidate? ScopeGrantCandidate(AgentOrchestratorKernel kernel,
        Goal goal, ConductorAuthorItem item, Func<Goal, string> checkout, bool includeWorkerRequests)
    {
        if (item.TargetKind != OperatorAnswerTargetKind.HumanInput)
            return null;

        var request = kernel.HumanInputRequests.FirstOrDefault(request => request.Id.Value == item.TargetId);
        var reviewerFinding = ReviewFindingScopeGrantRoute.IsReviewerRequest(request);
        if (!includeWorkerRequests && !reviewerFinding && request?.Kind != HumanWaitKind.PlannerBriefAmendment)
            return null;

        var candidate = AuthorScopeGrantEligibility.ForRequest(request, goal, checkout);
        if (!reviewerFinding) return candidate;

        // Never turn an unparseable scope request into an ordinary prose clarification.
        candidate ??= new(AuthorScopeGrantEligibility.WorkerFork, "", [], "no eligible Reviewer file request");
        return candidate with { IsReviewerFinding = true };
    }

    private static bool ChecksWorkerGrant(ConductorAuthorResult? result) =>
        result?.Kind == "ask-owner" || HasGrantDisposition(result?.Text);

    private static bool HasGrantDisposition(string? text) =>
        text?.StartsWith(AuthorScopeGrantEligibility.Disposition, StringComparison.Ordinal) == true;

    private static string? GrantEscalationReason(ConductorAuthorItem item, ConductorAuthorResult? result,
        AuthorScopeGrantEligibility.Candidate candidate)
    {
        if (!candidate.Eligible)
            return AuthorScopeGrantEligibility.Rejection;
        if (result?.Kind == "ask-owner")
            return "author-grant-owner-requested";
        if (result?.Kind != "answer" || !HasGrantDisposition(result.Text))
            return "author-grant-disposition-required";
        return ConductorAuthorAnswerRouting.Decide(item, result.Text!, candidate.Paths.Select(path => path.Citation!).ToArray(),
            exemptQuestionAuthorityWidening: true).EscalationReason;
    }

    private static (string? Decline, string? History) AmendmentRepair(AgentOrchestratorKernel kernel,
        ConductorAuthorItem item, AuthorScopeGrantEligibility.Candidate candidate)
    {
        if (candidate.ForkKind != AuthorScopeGrantEligibility.AmendmentFork)
            return default;

        var classification = AuthorGrantRepairClassifier.Classify(candidate);
        if (classification.Repairable.Count == 0)
            return default;

        var request = kernel.HumanInputRequests.Single(request => request.Id.Value == item.TargetId);
        var history = AuthorGrantRepairClassifier.Recurrence(kernel.HumanInputRequests, request, classification.Repairable);
        return classification.AllRepairable && history is null
            ? (AuthorGrantRepairClassifier.Decline(request, classification.Repairable), null)
            : (null, history);
    }

    private void SubmitScopeGrant(AgentOrchestratorKernel kernel, Goal goal, ConductorAuthorItem item,
        ConductorAuthorResult? result, AuthorScopeGrantEligibility.Candidate candidate, HashSet<GoalId> changed)
    {
        if (GrantEscalationReason(item, result, candidate) is { } reason)
        {
            var question = candidate.ForkKind == AuthorScopeGrantEligibility.WorkerFork
                ? result?.Question ?? item.Question : item.Question;
            if (!candidate.Eligible && candidate.ForkKind == AuthorScopeGrantEligibility.AmendmentFork)
            {
                var repair = AmendmentRepair(kernel, item, candidate);
                if (repair.Decline is { } decline)
                {
                    SubmitAnswer(item, decline, [], null, "author-grant-repair",
                        amendmentDisposition: PlannerBriefAmendmentDisposition.Decline);
                    return;
                }
                question += $"\n{repair.History ?? "Scope eligibility"}:\n{candidate.Describe()}";
            }
            var explanation = result?.Recommendation ?? result?.Text;
            if (candidate.IsReviewerFinding)
            {
                question = item.Question;
                if (string.IsNullOrWhiteSpace(explanation))
                    explanation = "Author supplied no reason.";
            }
            Escalate(kernel, goal, item, question, $"{explanation}\n{candidate.Describe()}", reason, changed);
            _claims.Complete(item.Identity, "owner-question");
            return;
        }
        var paths = candidate.Paths.DistinctBy(path => path.CanonicalPath, AuthorScopeGrantEligibility.PathComparer).ToArray();
        var grants = paths.Select(path => new OperatorScopeGrant(path.CanonicalPath, candidate.Purpose, IsNew: false)).ToArray();
        SubmitAnswer(item, result!.Text!, paths.Select(path => path.Citation!).ToArray(), result.Precedent,
            AuthorScopeGrantEligibility.DecisionAction, grants[0],
            candidate.AcceptsAmendment ? PlannerBriefAmendmentDisposition.Accept : null,
            grants.Length > 1 ? grants[1..] : null);
    }

    private bool RestoreRejectedGrantHold(AgentOrchestratorKernel kernel, Goal goal, IReadOnlyList<ConductorAuthorItem> pending,
        IReadOnlyList<OperatorIntentRecord> intents, HashSet<GoalId> changed)
    {
        // The rejection can be durable even if the conductor has yet to checkpoint its owner hold.
        foreach (var intent in intents.Where(intent => intent is
            { Verb: OperatorIntentVerbs.Answer, ActorKind: OperatorActorKind.Agent, Actor: "author",
              Channel: "conductor-author", Status: OperatorIntentStatus.Rejected } &&
            intent.Outcome?.Contains(AuthorScopeGrantEligibility.Rejection + ":", StringComparison.Ordinal) == true))
        {
            AnswerOperatorIntentPayload? payload;
            try { payload = JsonSerializer.Deserialize<AnswerOperatorIntentPayload>(intent.PayloadJson, Json); }
            catch (JsonException) { continue; }
            if (payload is null)
                continue;
            var item = pending.FirstOrDefault(item => item.TargetKind == payload.TargetKind && item.TargetId == payload.TargetId);
            if (item is null)
                continue;
            Escalate(kernel, goal, item, item.Question, intent.Outcome!, AuthorScopeGrantEligibility.Rejection, changed);
            return true;
        }
        return false;
    }

    // Recheck request eligibility, but complete a deferral against the evidence seen at dispatch.
    private bool IsStillEligible(AgentOrchestratorKernel kernel, Goal goal, ConductorAuthorItem item, bool defer)
    {
        var items = _collaboration.ListAsync(goal.Id.Value).GetAwaiter().GetResult();
        var intents = _intents.ListForGoalAsync(goal.Id.Value, int.MaxValue).GetAwaiter().GetResult();
        return ConductorAuthorItems.Detect(goal, items, kernel.HumanInputRequests, intents,
                defer && item.EvidenceBasis is { } claimed ? _ => claimed : _prospectiveBasis)
            .Any(candidate => candidate.Identity == item.Identity);
    }

    private void SubmitCheckedAnswer(AgentOrchestratorKernel kernel, Goal goal,
        ConductorAuthorItem item, ConductorAuthorResult result, HashSet<GoalId> changed)
    {
        if (HasGrantDisposition(result.Text))
        {
            Escalate(kernel, goal, item, item.Question, result.Text!, "grant-category-unsupported", changed);
            _claims.Complete(item.Identity, "owner-question");
            return;
        }
        var route = ConductorAuthorAnswerRouting.Decide(item, result.Text!, result.EvidenceReferences,
            goal.Objective, result.BriefCitations);
        if (route.EscalationReason is { } reason)
        {
            Escalate(kernel, goal, item, item.Question, result.Text!, reason, changed);
            _claims.Complete(item.Identity, "owner-question");
            return;
        }
        if (route.GroundedCitations is { } citations)
        {
            var baselineReason = ConductorAuthorAnswerRouting.Decide(item, result.Text!, result.EvidenceReferences).EscalationReason;
            var references = (result.EvidenceReferences ?? []).Concat(citations.Select(citation => $"brief-span={citation}"))
                .Append($"grounded-reason={baselineReason}").ToArray();
            SubmitAnswer(item, route.SubmittedText, references, result.Precedent, "grounded-answer");
            return;
        }
        SubmitAnswer(item, route.SubmittedText, result.EvidenceReferences!, result.Precedent, "answer");
    }

    private void SubmitAnswer(ConductorAuthorItem item, string text, IReadOnlyList<string> evidenceReferences,
        string? precedent, string kind, OperatorScopeGrant? grant = null,
        PlannerBriefAmendmentDisposition? amendmentDisposition = null,
        IReadOnlyList<OperatorScopeGrant>? additionalGrants = null)
    {
        var references = evidenceReferences.Append($"author-item={item.Identity}").ToArray();
        var payload = new AnswerOperatorIntentPayload(item.TargetKind, item.TargetId, item.GoalId,
            text, OperatorActorKind.Agent, references, precedent, AmendmentDisposition: amendmentDisposition,
            ScopeGrant: grant, AdditionalScopeGrants: additionalGrants);
        try
        {
            var intent = _intents.EnqueueAsync(new OperatorIntentRecord(Guid.NewGuid().ToString("N"),
                $"author-{item.Identity}", OperatorIntentVerbs.Answer, item.GoalId, null,
                JsonSerializer.Serialize(payload, Json), [], "author", "conductor-author", "author",
                _utcNow(), ActorKind: OperatorActorKind.Agent)).GetAwaiter().GetResult();
            _claims.Complete(item.Identity, "answer-submitted", intent.Id);
            Record(item, kind, $"intent={intent.Id}");
        }
        catch
        {
            _claims.Complete(item.Identity, "submit-failed");
            throw;
        }

        if (_standingRulingActivity is not null && item.StandingRulingCoverage is { } coverage)
        {
            var entries = coverage.RulingIds.Where(id => StandingRulingActivityLog.CitesRulingId(text, id))
                .Select(id => StandingRulingActivity.Applied(item.GoalId, id, coverage.CorrelationKey,
                    "Author submitted an answer citing the ruling.")).ToArray();
            var recorded = _standingRulingActivity.AppendAsync(entries).GetAwaiter().GetResult();
            if (!recorded.Succeeded)
                Console.Error.WriteLine(recorded.Failure);
        }
    }

    private void Escalate(AgentOrchestratorKernel kernel, Goal goal, ConductorAuthorItem item,
        string question, string recommendation, string reason, HashSet<GoalId> changed)
    {
        new ConductorAuthorOwnerQuestion(item.GoalId, item.TargetKind, item.TargetId,
            question, recommendation, reason)
            .Raise(kernel, goal, _lifecycle, _conduct, _utcNow(), changed);
        Record(item, "ask-owner", reason);
    }

    private void Record(ConductorAuthorItem item, string kind, string reason) =>
        _conduct.Append("author", item.GoalId,
            $"item={item.Identity} kind={kind} reason={reason}");
}
