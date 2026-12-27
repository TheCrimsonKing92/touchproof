using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using System.Collections.Concurrent;

internal sealed class FakeCollaborationItemStore : ICollaborationItemStore
{
    private readonly List<CollaborationItem> _items = [];
    private readonly Dictionary<string, List<CollaborationBoundAction>> _actions = new(StringComparer.Ordinal);
    private readonly List<CollaborationDecisionAuditEntry> _audits = [];
    private readonly Dictionary<string, DecisionRequest> _decisionRequests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DecisionReceipt> _decisionReceipts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EffectReceipt> _effectReceipts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, NotificationDelivery> _notificationDeliveries = new(StringComparer.Ordinal);

    public IReadOnlyList<CollaborationItem> Items => _items;
    public Task<CollaborationItem>? PendingRaise { get; init; }
    public Func<CancellationToken, Task<CollaborationItem>>? RaiseOverride { get; init; }
    public Func<CancellationToken, Task<bool>>? ResolveOverride { get; init; }

    public void Add(CollaborationItem item) => _items.Add(item);

    public Task<CollaborationItem> RaiseAsync(
        CollaborationItemType type,
        string? goalId,
        string subject,
        string body,
        string? correlationKey = null,
        CancellationToken cancellationToken = default)
    {
        if (RaiseOverride is not null)
        {
            return RaiseOverride(cancellationToken);
        }

        if (PendingRaise is not null)
        {
            return PendingRaise;
        }

        var item = new CollaborationItem(
            Guid.NewGuid().ToString("n"),
            type, goalId, CollaborationItemStatus.Raised,
            subject, body, correlationKey, DateTimeOffset.UtcNow, null, null);
        _items.Add(item);
        return Task.FromResult(item);
    }

    public Task<CollaborationItem> RaiseWithActionsAsync(
        CollaborationItemType type,
        string? goalId,
        string subject,
        string body,
        string correlationKey,
        IReadOnlyList<CollaborationActionBinding> actions,
        CancellationToken cancellationToken = default)
    {
        var item = new CollaborationItem(
            Guid.NewGuid().ToString("n"),
            type, goalId, CollaborationItemStatus.Raised,
            subject, body, correlationKey, DateTimeOffset.UtcNow, null, null);
        _items.Add(item);
        _actions[correlationKey] = actions.Select((action, index) => new CollaborationBoundAction(
            correlationKey,
            index,
            action.Label,
            action.Command,
            action.RequiresConfirmation,
            action.RequiresInput,
            action.ExpectedGoalStateVersion,
            action.ExpiresAt ?? DateTimeOffset.UtcNow.AddHours(12),
            null,
            null)).ToList();
        return Task.FromResult(item);
    }

    public Task<bool> TryResolveAsync(
        string correlationKey,
        string resolution,
        CancellationToken cancellationToken = default,
        int? briefVersion = null)
    {
        if (ResolveOverride is not null)
        {
            return ResolveOverride(cancellationToken);
        }

        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            if (item.CorrelationKey == correlationKey && !CollaborationItemLifecycle.IsTerminal(item.Status))
            {
                var answeredAt = DateTimeOffset.UtcNow;
                var answer = new HumanInputAnswerRecord(
                    Guid.NewGuid().ToString("n"),
                    resolution,
                    answeredAt,
                    BriefVersion: briefVersion);
                _items[i] = item with
                {
                    Status = CollaborationItemStatus.Resolved,
                    Resolution = resolution,
                    ResolvedAt = answeredAt,
                    AnswerHistory = [answer]
                };
                return Task.FromResult(true);
            }
        }
        return Task.FromResult(false);
    }

    public Task<int> ResolveOpenForGoalAsync(
        string goalId,
        string resolution,
        CancellationToken cancellationToken = default)
    {
        var resolved = 0;
        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            if (item.GoalId == goalId &&
                CollaborationItemLifecycle.IsReachUpType(item.Type) &&
                !CollaborationItemLifecycle.IsTerminal(item.Status))
            {
                _items[i] = item with { Status = CollaborationItemStatus.Resolved, Resolution = resolution, ResolvedAt = DateTimeOffset.UtcNow };
                resolved++;
            }
        }

        return Task.FromResult(resolved);
    }

    public Task<bool> TryMarkDeliveredAsync(
        string correlationKey,
        CancellationToken cancellationToken = default)
    {
        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            if (item.CorrelationKey == correlationKey && item.Status == CollaborationItemStatus.Raised)
            {
                _items[i] = item with { Status = CollaborationItemStatus.Delivered };
                return Task.FromResult(true);
            }
        }
        return Task.FromResult(false);
    }

    public Task<IReadOnlyList<CollaborationItem>> GetAttentionQueueAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(CollaborationItemLifecycle.BuildAttentionQueue(_items));

    public Task<IReadOnlyList<CollaborationItem>> ListAsync(string? goalId = null, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<CollaborationItem>>(
            goalId is null ? _items : _items.Where(i => i.GoalId == goalId).ToList());

    public Task<IReadOnlyList<CollaborationItem>> ListForGoalIdsAsync(
        IEnumerable<string> goalIds,
        CancellationToken cancellationToken = default)
    {
        var scopedGoalIds = goalIds.ToHashSet(StringComparer.Ordinal);
        return Task.FromResult<IReadOnlyList<CollaborationItem>>(
            _items.Where(item => item.GoalId is not null && scopedGoalIds.Contains(item.GoalId)).ToList());
    }

    public Task<IReadOnlyList<CollaborationBoundAction>> ListActionsAsync(
        string correlationKey,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<CollaborationBoundAction>>(
            _actions.TryGetValue(correlationKey, out var actions) ? actions : []);

    public Task UpdateRenderedContentHashAsync(
        IEnumerable<string> correlationKeys,
        string renderedContentHash,
        CancellationToken cancellationToken = default)
    {
        foreach (var key in correlationKeys)
        {
            if (!_actions.TryGetValue(key, out var actions))
                continue;
            _actions[key] = actions.Select(action => action with { RenderedContentHash = renderedContentHash }).ToList();
        }

        return Task.CompletedTask;
    }

    public Task<CollaborationActionApplyResult> TryClaimActionAsync(
        string correlationKey,
        int actionIndex,
        string actorId,
        string interactionId,
        long? currentGoalStateVersion,
        DateTimeOffset decidedAt,
        CancellationToken cancellationToken = default)
    {
        var existing = _audits.FirstOrDefault(audit => audit.InteractionId == interactionId);
        if (existing is not null)
            return Task.FromResult(new CollaborationActionApplyResult(false, true, null, existing, "Duplicate interaction."));

        var action = _actions.TryGetValue(correlationKey, out var actions)
            ? actions.FirstOrDefault(candidate => candidate.ActionIndex == actionIndex)
            : null;
        if (action is null)
        {
            var audit = AddAudit(correlationKey, actionIndex, actorId, interactionId, "Rejected", null, "Unknown action reference.", null, currentGoalStateVersion, null, decidedAt);
            return Task.FromResult(new CollaborationActionApplyResult(false, false, null, audit, audit.RejectionReason));
        }

        var appliedAudit = AddAudit(correlationKey, actionIndex, actorId, interactionId, "Applied", action.Command, null, action.ExpectedGoalStateVersion, currentGoalStateVersion, action.RenderedContentHash, decidedAt);
        _actions[correlationKey] = actions.Select(candidate =>
            candidate.ActionIndex == actionIndex ? candidate with { ConsumedAt = decidedAt } : candidate).ToList();
        return Task.FromResult(new CollaborationActionApplyResult(true, false, action, appliedAudit, null));
    }

    public Task<CollaborationDecisionAuditEntry> RecordRejectedDecisionAsync(
        string correlationKey,
        int? actionIndex,
        string actorId,
        string interactionId,
        string reason,
        DateTimeOffset decidedAt,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(AddAudit(correlationKey, actionIndex, actorId, interactionId, "Rejected", null, reason, null, null, null, decidedAt));

    public Task<IReadOnlyList<CollaborationDecisionAuditEntry>> ListDecisionAuditAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<CollaborationDecisionAuditEntry>>(_audits);

    public Task<DecisionRequest> RaiseDecisionRequestAsync(
        DecisionRequest request,
        CancellationToken cancellationToken = default)
    {
        _decisionRequests.TryAdd(request.Id, request);
        return Task.FromResult(_decisionRequests[request.Id]);
    }

    public Task<DecisionState?> GetDecisionStateAsync(
        string requestId,
        CancellationToken cancellationToken = default)
    {
        if (!_decisionRequests.TryGetValue(requestId, out var request))
            return Task.FromResult<DecisionState?>(null);

        var receipt = _decisionReceipts.Values.FirstOrDefault(receipt => receipt.RequestId == requestId);
        var effect = _effectReceipts.Values.FirstOrDefault(effect => effect.RequestId == requestId);
        return Task.FromResult<DecisionState?>(DecisionState.Create(
            request,
            receipt is null ? null : receipt with { EffectResult = effect },
            effect));
    }

    public Task<IReadOnlyList<DecisionRequest>> ListDecisionRequestsAsync(
        string? goalId = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DecisionRequest>>(
            _decisionRequests.Values.Where(request => goalId is null || request.GoalId == goalId).ToList());

    public Task<NotificationDelivery> RecordNotificationDeliveryAsync(
        NotificationDelivery delivery,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(_notificationDeliveries.TryAdd(delivery.Id, delivery) ? delivery : _notificationDeliveries[delivery.Id]);

    public Task<IReadOnlyList<NotificationDelivery>> ListNotificationDeliveriesAsync(
        string requestId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<NotificationDelivery>>(
            _notificationDeliveries.Values.Where(delivery => delivery.RequestId == requestId).ToList());

    public Task<DecisionReceipt> RecordDecisionAsync(
        string requestId,
        string actorId,
        string channel,
        AuthorizationTier authenticationAssurance,
        long? expectedGoalStateVersion,
        DecisionResponse response,
        DateTimeOffset recordedAt,
        CancellationToken cancellationToken = default)
    {
        var request = _decisionRequests[requestId];
        var existing = _decisionReceipts.Values.FirstOrDefault(receipt => receipt.RequestId == requestId);
        if (existing is not null)
            return Task.FromResult(existing);

        var receipt = new DecisionReceipt(
            Guid.NewGuid().ToString("n"),
            requestId,
            request.RenderedText,
            request.TemplateVersion,
            request.EvidenceManifest.Entries,
            request.EvidenceManifest.ManifestHash,
            actorId,
            channel,
            authenticationAssurance,
            expectedGoalStateVersion,
            response,
            recordedAt,
            null);
        _decisionReceipts[receipt.Id] = receipt;
        return Task.FromResult(receipt);
    }

    public Task<DecisionReceipt> RecordExpiredDefaultDispositionAsync(
        string requestId,
        DateTimeOffset expiredAt,
        CancellationToken cancellationToken = default)
    {
        var request = _decisionRequests[requestId];
        var response = new DecisionResponse(new DecisionActionRef("expired-default"), $"default:{request.DefaultDisposition}", DecisionReuseScope.ThisOccurrence, false);
        return RecordDecisionAsync(requestId, "system:expiry", "system", AuthorizationTier.Answer, null, response, expiredAt, cancellationToken);
    }

    public Task<DecisionEffectApplyResult> TryApplyDecisionEffectAsync(
        string requestId,
        string decisionReceiptId,
        DecisionActionRef actionRef,
        long? currentGoalStateVersion,
        string result,
        DateTimeOffset appliedAt,
        CancellationToken cancellationToken = default)
    {
        var key = $"{requestId}:{decisionReceiptId}:{actionRef.Value}";
        if (_effectReceipts.TryGetValue(key, out var existing))
            return Task.FromResult(new DecisionEffectApplyResult(existing.Status == EffectReceiptStatus.Applied, true, existing, null));

        var effect = new EffectReceipt(
            Guid.NewGuid().ToString("n"),
            requestId,
            decisionReceiptId,
            actionRef,
            EffectReceiptStatus.Applied,
            null,
            currentGoalStateVersion,
            result,
            appliedAt);
        _effectReceipts[key] = effect;
        return Task.FromResult(new DecisionEffectApplyResult(true, false, effect, null));
    }

    private CollaborationDecisionAuditEntry AddAudit(
        string correlationKey,
        int? actionIndex,
        string actorId,
        string interactionId,
        string outcome,
        string? command,
        string? rejectionReason,
        long? expectedGoalStateVersion,
        long? actualGoalStateVersion,
        string? renderedContentHash,
        DateTimeOffset decidedAt)
    {
        var audit = new CollaborationDecisionAuditEntry(
            _audits.Count + 1,
            correlationKey,
            actionIndex,
            actorId,
            interactionId,
            outcome,
            command,
            rejectionReason,
            expectedGoalStateVersion,
            actualGoalStateVersion,
            renderedContentHash,
            decidedAt);
        _audits.Add(audit);
        return audit;
    }
}
