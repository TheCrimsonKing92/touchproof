using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using static Mcg.AgentOrchestrator.Core.NotificationDeliverySpec;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// The delivery table is append-only. ContentHash carries the versioned snapshot JSON
// so neither the decision body nor the operator question list carries delivery metadata.
internal sealed class ExpiryNoticeDelivery(ICollaborationItemStore store, DateTimeOffset now, Action<string>? progress = null)
{
    internal sealed record Snapshot(Notice Notice, string RequestId, int Revision, DateTimeOffset? ClosedAt = null);

    internal Snapshot? Read(string key)
    {
        var latest = store.ListNotificationDeliveriesAsync(key).GetAwaiter().GetResult()
            .Where(row => row.Channel == "expiry-notice").MaxBy(row => row.Id, StringComparer.Ordinal);
        return latest is null ? null : JsonSerializer.Deserialize<Snapshot>(latest.ContentHash)
            ?? throw new InvalidDataException($"Invalid expiry delivery for {key}.");
    }

    private bool Append(string key, Snapshot snapshot)
    {
        var row = new NotificationDelivery($"{key}#{snapshot.Revision:D10}", key, "expiry-notice",
            "operator", JsonSerializer.Serialize(snapshot), now);
        store.RecordNotificationDeliveryAsync(row).GetAwaiter().GetResult();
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
        string subject, string body, Func<Snapshot, Input> closure)
    {
        var previous = Read(key);
        var revision = previous?.Revision ?? 0;
        Notice notice;
        if (previous is { } prior && prior.RequestId == request.Id.Value &&
            prior.Notice.Key.Generation == source.UtcTicks && prior.Notice.ClosedBy == Closure.Open)
        {
            notice = prior.Notice;
        }
        else
        {
            if (previous is { Notice: var old })
            {
                if (now <= previous.ClosedAt || now < old.LastPassAt)
                    return;
                // Different requests can become blocking in any timestamp order.
                if (previous.RequestId == request.Id.Value &&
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
            if (!Append(key, new Snapshot(passed, request.Id.Value, revision))) return;
        }
        if (passed.State == State.Alarmed)
            (progress ?? Console.Error.WriteLine)($"EXPIRY_NOTICE_ALARMED goal={goalId} correlation={key} generation={source.UtcTicks}");
        else if (passed == notice && notice.Conduct == Outcome.Delivered)
            return;

        try
        {
            store.RaiseAsync(CollaborationItemType.Decision, goalId, subject, body, key).GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (passed.State == State.Pending && passed.Conduct != Outcome.Delivered)
                Append(key, new Snapshot(Apply(passed, Input.ConductFailed), request.Id.Value, revision + 1));
            throw;
        }
        // The decision write is the only transport. There is no separate timeline write.
        if (passed.State == State.Pending && passed.Conduct != Outcome.Delivered)
        {
            var delivered = Apply(Apply(passed, Input.ConductWritten), Input.TimelineWritten);
            Append(key, new Snapshot(delivered, request.Id.Value, revision + 1));
        }
    }

    internal void Close(string key, string reason, Func<Snapshot, Input> closure, bool resolveItem = true, Key? expected = null)
    {
        var current = Read(key);
        if (expected is not null && current?.Notice.Key != expected) return;
        if (current is not null)
        {
            if (now < current.Notice.LastPassAt) return;
            if (current.Notice.ClosedBy == Closure.Open)
            {
                var closed = Apply(current.Notice, closure(current));
                if (!Append(key, current with { Notice = closed, Revision = current.Revision + 1, ClosedAt = now })) return;
            }
        }
        // Also finish interrupted resolutions and clear items created before delivery tracking.
        if (resolveItem) store.TryResolveAsync(key, reason).GetAwaiter().GetResult();
    }
}
