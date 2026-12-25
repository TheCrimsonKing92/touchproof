using System.Text.Json;
using Delivery = Mcg.AgentOrchestrator.Core.NotificationDeliverySpec;

namespace Mcg.AgentOrchestrator.Core;

/// <summary>One generation per continuous stall. Transport receipts never acknowledge the operator's notice.</summary>
public static class NotificationDeliverySpec
{
    public enum State { Due, Pending, Acknowledged, Alarmed }
    public enum Closure { Open, SourceRecovered, OwnerAcknowledged }
    public enum Outcome { Outstanding, Delivered, Failed }
    public enum Input { Pass, ConductWritten, ConductFailed, TimelineWritten, TimelineFailed, Acknowledge, Recover }

    public sealed record Key(string EscalationKey, string Addressee, long Generation)
    {
        public string CorrelationKey => $"{EscalationKey}:{Addressee}:{Generation}";
    }

    public sealed record Notice(Key Key, DateTimeOffset FirstDueAt)
    {
        public State State { get; init; } = State.Due;
        public Closure ClosedBy { get; init; }
        public int PassCount { get; init; }
        public DateTimeOffset? LastPassAt { get; init; }
        public Outcome Conduct { get; init; }
        public Outcome Timeline { get; init; }
        public bool Undelivered => ClosedBy == Closure.Open &&
            (State == State.Alarmed || Conduct != Outcome.Delivered || Timeline != Outcome.Delivered);
    }

    public sealed record Result(Notice Next, string? RejectionReason = null, bool RaiseQuestion = false);

    public static Result Transition(Notice current, Key key, Input input, DateTimeOffset at)
    {
        if (key != current.Key)
            return new(current, "Notification identity mismatch.");

        if (input == Input.Recover && current.ClosedBy == Closure.SourceRecovered ||
            input == Input.Acknowledge && current.ClosedBy == Closure.OwnerAcknowledged)
            return new(current);
        if (current.ClosedBy != Closure.Open)
            return new(current, "Notification generation is closed.");

        if (input == Input.Recover)
            return new(current with { ClosedBy = Closure.SourceRecovered });
        if (input == Input.Acknowledge)
            return new(current with { State = State.Acknowledged, ClosedBy = Closure.OwnerAcknowledged });

        if (input == Input.Pass)
        {
            if (at < current.FirstDueAt || at < current.LastPassAt)
                return new(current, "Pass precedes notification history.");
            if (at == current.LastPassAt || current.State == State.Alarmed)
                return new(current);

            int count = current.PassCount + 1;
            bool alarm = count >= 3 || at - current.FirstDueAt >= TimeSpan.FromMinutes(15);
            return new(current with
            {
                State = alarm ? State.Alarmed : State.Pending,
                PassCount = count,
                LastPassAt = at
            }, RaiseQuestion: current.State == State.Due);
        }

        if (current.State != State.Pending || at != current.LastPassAt)
            return new(current, "Channel result requires the current pending pass.");

        return input switch
        {
            Input.ConductWritten => new(current with { Conduct = Outcome.Delivered }),
            Input.TimelineWritten => new(current with { Timeline = Outcome.Delivered }),
            Input.ConductFailed when current.Conduct != Outcome.Delivered => new(current with { Conduct = Outcome.Failed }),
            Input.TimelineFailed when current.Timeline != Outcome.Delivered => new(current with { Timeline = Outcome.Failed }),
            _ => new(current, "Unsupported channel result or conflicting delivery evidence.")
        };
    }
}

/// <summary>Persists operator stall notices separately from the deterministic transition rules.</summary>
public static class OwnerlessStallDelivery
{
    public static void Recover(ICollaborationItemStore? store, string goalId, Action<string> progress)
    {
        try
        {
            if (store is not null)
                CloseRecoveredStalls(store, goalId, null);
        }
        catch (Exception ex)
        {
            progress($"GOAL_STALL_RECOVERY_FAILED goal={goalId} exception={ex.GetType().Name}");
        }
    }

    private static CollaborationItem? CloseRecoveredStalls(ICollaborationItemStore store, string goalId,
        Delivery.Key? active)
    {
        CollaborationItem? match = null;
        foreach (var item in store.ListAsync(goalId).GetAwaiter().GetResult())
        {
            if (item.CorrelationKey == active?.CorrelationKey && active is not null)
            {
                match = item;
                continue;
            }
            if (item.Status is CollaborationItemStatus.Raised or CollaborationItemStatus.Delivered &&
                item.CorrelationKey?.StartsWith($"ownerless-hold-stall:{goalId}:", StringComparison.Ordinal) == true)
            {
                var old = ReadStall(item);
                if (Delivery.Transition(old, old.Key, Delivery.Input.Recover, old.FirstDueAt).Next.ClosedBy
                    == Delivery.Closure.SourceRecovered)
                    store.TryResolveAsync(item.CorrelationKey, "source-recovered").GetAwaiter().GetResult();
            }
        }
        return match;
    }

    private static Delivery.Notice ReadStall(CollaborationItem item)
    {
        var notice = JsonSerializer.Deserialize<Delivery.Notice>(item.Body);
        if (notice?.Key is null || notice.Key.CorrelationKey != item.CorrelationKey)
            throw new InvalidDataException("Invalid ownerless stall notification identity.");
        return notice;
    }

    public static void DeliverStall(ICollaborationItemStore? store, string goalId, GoalHoldState hold,
        DateTimeOffset observedAt, (Action? Conduct, Action? Timeline) channels, Action<string> progress)
    {
        var stalledAt = hold.StalledAt ?? throw new InvalidOperationException("A stall generation requires a stall time.");
        var key = new Delivery.Key($"ownerless-hold-stall:{goalId}:{hold.Identity}", "operator", stalledAt.UtcTicks);
        var item = store is null ? null : CloseRecoveredStalls(store, goalId, key);
        var notice = item is null ? new Delivery.Notice(key, stalledAt) : ReadStall(item);
        if (item?.Status is CollaborationItemStatus.Resolved or CollaborationItemStatus.Closed)
        {
            Apply(item.Resolution == "source-recovered" ? Delivery.Input.Recover : Delivery.Input.Acknowledge);
            return;
        }
        var previous = notice;
        Apply(Delivery.Input.Pass);
        if (notice == previous)
            return;

        // Persist outstanding intent before either append. A crash can repeat only an unconfirmed channel.
        Save();
        if (notice.State == Delivery.State.Alarmed)
        {
            progress($"GOAL_STALL_NOTICE_ALARMED goal={goalId} correlation={key.CorrelationKey}");
            return;
        }
        if (notice.Conduct != Delivery.Outcome.Delivered)
            Write(channels.Conduct, Delivery.Input.ConductWritten, Delivery.Input.ConductFailed);
        if (notice.Timeline != Delivery.Outcome.Delivered)
            Write(channels.Timeline, Delivery.Input.TimelineWritten, Delivery.Input.TimelineFailed);
        if (!notice.Undelivered && store is not null && item?.Status != CollaborationItemStatus.Delivered)
            store.TryMarkDeliveredAsync(key.CorrelationKey).GetAwaiter().GetResult();

        void Apply(Delivery.Input input)
        {
            var result = Delivery.Transition(notice, key, input, observedAt);
            if (result.RejectionReason is { } reason)
                throw new InvalidOperationException(reason);
            notice = result.Next;
        }

        void Save()
        {
            if (store is null) return;
            store.RaiseAsync(CollaborationItemType.Notice, goalId, "Ownerless hold stalled",
                JsonSerializer.Serialize(notice), key.CorrelationKey).GetAwaiter().GetResult();
        }

        void Write(Action? append, Delivery.Input success, Delivery.Input failure)
        {
            if (append is null)
                return;
            try
            {
                append();
            }
            catch (Exception)
            {
                Apply(failure);
                Save();
                return;
            }
            Apply(success);
            Save();
        }
    }
}
