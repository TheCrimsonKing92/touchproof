using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using static Mcg.AgentOrchestrator.Core.NotificationDeliverySpec;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// The delivery table is append-only. ContentHash carries the versioned snapshot JSON
// so neither the decision body nor the operator question list carries delivery metadata.
internal sealed class ExpiryNoticeDelivery(ICollaborationItemStore store, DateTimeOffset now,
    Action<string>? progress = null, CancellationToken cancellationToken = default)
{
    internal sealed record Snapshot(Notice Notice, string RequestId, int Revision, DateTimeOffset? ClosedAt = null,
        Guid? Claim = null, bool DeliveredAfterAlarm = false, bool RecoveredAfterAcknowledgement = false,
        bool ItemResolved = false);

    internal Snapshot? Read(string key)
    {
        var latest = store.ListNotificationDeliveriesAsync(key, cancellationToken).GetAwaiter().GetResult()
            .Where(row => row.Channel == "expiry-notice").MaxBy(row => row.Id, StringComparer.Ordinal);
        return latest is null ? null : JsonSerializer.Deserialize<Snapshot>(latest.ContentHash)
            ?? throw new InvalidDataException($"Invalid expiry delivery for {key}.");
    }

    private bool Append(string key, Snapshot snapshot)
    {
        // Two concurrent observations can otherwise propose identical snapshots.
        snapshot = snapshot with { Claim = Guid.NewGuid() };
        var row = new NotificationDelivery($"{key}#{snapshot.Revision:D10}", key, "expiry-notice",
            "operator", JsonSerializer.Serialize(snapshot), now);
        store.RecordNotificationDeliveryAsync(row, cancellationToken).GetAwaiter().GetResult();
        // Inserts ignore conflicting ids. Only the winning intent may write the decision.
        return Read(key) == snapshot;
    }

    private Notice Apply(Notice notice, Input input)
    {
        var result = NotificationDeliverySpec.Transition(notice, notice.Key, input, now);
        if (result.RejectionReason is { } reason) throw new InvalidOperationException(reason);
        return result.Next;
    }

    internal void Raise(string key, string goalId, HumanInputRequest request, DateTimeOffset source,
        string subject, string body, Func<Snapshot, Input> closure) =>
        Raise(key, request.Id.Value, source, goalId, CollaborationItemType.Decision, subject, body, closure);

    // A continuous outage has no request timestamp. Its first observation owns the clock.
    internal void Raise(string key, string sourceId, DateTimeOffset source, string? goalId,
        CollaborationItemType type, string subject, string body, Func<Snapshot, Input> closure,
        bool continuous = false)
    {
        var previous = Read(key);
        if (continuous && previous is { Notice.ClosedBy: not Closure.SourceRecovered, RecoveredAfterAcknowledgement: false })
        {
            if (previous.Notice.ClosedBy == Closure.OwnerAcknowledged) return;
            source = previous.Notice.FirstDueAt;
        }
        var revision = previous?.Revision ?? 0;
        Notice notice;
        if (previous is { } prior && prior.RequestId == sourceId &&
            prior.Notice.Key.Generation == source.UtcTicks && prior.Notice.ClosedBy == Closure.Open)
        {
            notice = prior.Notice;
        }
        else
        {
            if (previous is { Notice: var old })
            {
                if (now < previous.ClosedAt || (!continuous && now == previous.ClosedAt) || now < old.LastPassAt)
                    return;
                // Different requests can become blocking in any timestamp order.
                if (previous.RequestId == sourceId && !previous.RecoveredAfterAcknowledgement &&
                    (source.UtcTicks < old.Key.Generation ||
                     (source.UtcTicks == old.Key.Generation && old.ClosedBy == Closure.OwnerAcknowledged)))
                    return;
                if (old.ClosedBy == Closure.Open)
                {
                    revision++;
                    if (!Append(key, previous with { Notice = Apply(old, closure(previous)), Revision = revision, ClosedAt = now }))
                        return;
                }
            }
            // A recovered wait can stall again with the same persisted request timestamp.
            // Give that continuous episode its own identity while reusing the item key.
            var episode = previous is null ? key : $"{key}#{revision}";
            notice = new Notice(new Key(episode, "operator", source.UtcTicks), now);
        }

        if (now < notice.LastPassAt) return;
        var passed = Apply(notice, Input.Pass);
        if (passed != notice)
        {
            revision++;
            if (!Append(key, new Snapshot(passed, sourceId, revision))) return;
        }
        if (passed.State == State.Alarmed && (!continuous || passed != notice))
            (progress ?? Console.Error.WriteLine)($"EXPIRY_NOTICE_ALARMED goal={goalId} correlation={key} generation={source.UtcTicks}");
        else if (!continuous && passed == notice && notice.Conduct == Outcome.Delivered)
            return;
        if (continuous && (notice.Conduct == Outcome.Delivered ||
            (previous?.DeliveredAfterAlarm == true && passed == notice)))
            return;

        try
        {
            store.RaiseAsync(type, goalId, subject, body, key, cancellationToken).GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (passed.State == State.Pending && passed.Conduct != Outcome.Delivered)
                Append(key, new Snapshot(Apply(passed, Input.ConductFailed), sourceId, revision + 1));
            throw;
        }
        // The decision write is the only transport. There is no separate timeline write.
        if (passed.State == State.Pending && passed.Conduct != Outcome.Delivered)
        {
            var delivered = Apply(Apply(passed, Input.ConductWritten), Input.TimelineWritten);
            Append(key, new Snapshot(delivered, sourceId, revision + 1));
        }
        else if (continuous && passed.State == State.Alarmed)
        {
            // Alarmed is terminal for transport transitions. Remember the item without clearing the alarm.
            Append(key, new Snapshot(passed, sourceId, revision + 1, DeliveredAfterAlarm: true));
        }
    }

    internal void RecoverSource(string key, string reason)
    {
        if (Read(key) is { } current)
            Close(key, reason, _ => Input.Recover, expected: current.Notice.Key, continuous: true);
        else
        {
            // A pre-tracking outage can leave an open question without a snapshot.
            var items = store.ListCorrelationStatusesAsync(key, cancellationToken: cancellationToken).GetAwaiter().GetResult();
            if (items.Any(item => item.CorrelationKey == key &&
                item.Status is CollaborationItemStatus.Raised or CollaborationItemStatus.Delivered))
                Close(key, reason, _ => Input.Recover, continuous: true);
        }
    }

    internal void Close(string key, string reason, Func<Snapshot, Input> closure, bool resolveItem = true,
        Key? expected = null, bool continuous = false)
    {
        var current = Read(key);
        if (expected is not null && current?.Notice.Key != expected) return;
        if (current is not null)
        {
            if (now < current.Notice.LastPassAt) return;
            if (continuous && current.Notice.ClosedBy == Closure.OwnerAcknowledged)
            {
                if (!current.RecoveredAfterAcknowledgement)
                    Append(key, current with { RecoveredAfterAcknowledgement = true, Revision = current.Revision + 1, ClosedAt = now });
                return;
            }
            if (continuous && current.ItemResolved) return;
            if (current.Notice.ClosedBy == Closure.Open)
            {
                var closed = Apply(current.Notice, closure(current));
                current = current with { Notice = closed, Revision = current.Revision + 1, ClosedAt = now };
                if (!Append(key, current)) return;
            }
        }
        // Also finish interrupted resolutions and clear items created before delivery tracking.
        if (!resolveItem) return;
        store.TryResolveAsync(key, reason, cancellationToken).GetAwaiter().GetResult();
        if (continuous && current is not null)
            Append(key, current with { ItemResolved = true, Revision = current.Revision + 1 });
    }
}
