using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class AcceptanceEngineCircuitBreaker
{
    internal Action<string>? StateUnavailableAlarm { get; init; }

    private void RaiseStateUnavailableItem(
        Exception exception,
        AcceptanceEngineAcceptanceDecision decision,
        string failureReason)
    {
        if (_operatorItems is null)
        {
            return;
        }

        var detail = $"{exception.GetType().Name}: {exception.Message}";
        var body = failureReason == StateReadBudgetExpiredFailureReason
            ? FormattableString.Invariant(
                $"Canary state read exceeded its total budget of {_stateReadTotalBudget.TotalMilliseconds:0.###}ms before all {StateReadMaxAttempts} attempts completed; {decision.Reason}.\n{detail}")
            : $"Canary state could not be read after {StateReadMaxAttempts} attempts; {decision.Reason}.\n{detail}";
        try
        {
            using var cancellation = new CancellationTokenSource();
            var now = _utcNow();
            const string key = StateUnavailableOperatorItemCorrelationKey;
            var delivery = new ExpiryNoticeDelivery(_operatorItems, now, StateUnavailableAlarm, cancellation.Token);
            var write = Task.Run(() => WithItemOwnership(cancellation.Token, recovering: false,
                () => delivery.Raise(key, key, now, null, CollaborationItemType.Verify,
                "Post-landing canary state is unavailable", body, _ => NotificationDeliverySpec.Input.Recover,
                continuous: true)));
            WaitForOwnedWrite(write, cancellation);
        }
        catch (Exception itemException)
        {
            var fallback =
                $"CANARY_GATE result=operator-item-error reason={failureReason} " +
                $"decision=\"{decision.Reason}\" item-error={itemException.GetType().Name}: {itemException.Message}";
            try
            {
                _stateUnavailableFallback?.Invoke(fallback);
            }
            catch
            {
                // Stderr below remains the final non-database operator channel.
            }

            Console.Error.WriteLine(fallback);
            Console.Error.Flush();
        }
    }

    private void ResolveStateUnavailableItem()
    {
        if (_operatorItems is null)
        {
            return;
        }

        try
        {
            using var cancellation = new CancellationTokenSource();
            var delivery = new ExpiryNoticeDelivery(_operatorItems, _utcNow(), cancellationToken: cancellation.Token);
            var write = Task.Run(() => WithItemOwnership(cancellation.Token, recovering: true,
                () => delivery.RecoverSource(StateUnavailableOperatorItemCorrelationKey,
                    "Post-landing canary state is readable again.")));
            WaitForOwnedWrite(write, cancellation);
        }
        catch
        {
            // Operator-item cleanup is advisory and cannot change circuit health.
        }
    }

    // All generations share an item key. Keep a new raise out of the interval between
    // closing a generation and resolving its item, including across process boundaries.
    private void WithItemOwnership(CancellationToken token, bool recovering, Action write)
    {
        var identity = System.Text.Encoding.UTF8.GetBytes(_events.Identity.ToUpperInvariant());
        var name = "canary-item-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(identity));
        using var mutex = new Mutex(false, name);
        try
        {
            if (recovering)
            {
                if (!mutex.WaitOne(0)) return;
            }
            else if (WaitHandle.WaitAny([mutex, token.WaitHandle]) != 0)
            {
                token.ThrowIfCancellationRequested();
            }
        }
        catch (AbandonedMutexException)
        {
            // Ownership transferred. The durable snapshot determines the unfinished work.
        }
        try
        {
            token.ThrowIfCancellationRequested();
            write();
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private void WaitForOwnedWrite(Task write, CancellationTokenSource cancellation)
    {
        try
        {
            write.WaitAsync(_operatorItemWriteBudget).GetAwaiter().GetResult();
        }
        catch (TimeoutException)
        {
            try
            {
                cancellation.Cancel();
            }
            finally
            {
                try
                {
                    write.GetAwaiter().GetResult();
                }
                catch
                {
                    // Preserve the budget failure after observing the completed write.
                }
            }

            throw;
        }
    }
}
