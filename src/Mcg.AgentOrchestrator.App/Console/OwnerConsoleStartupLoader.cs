namespace Mcg.AgentOrchestrator.App.OwnerConsole;

// Owns progressive startup and independent pane failures. UI mutations are dispatched as one merged snapshot.
internal sealed class OwnerConsoleStartupLoader(OwnerConsoleViewModelBuilder builder,
    IOwnerConsoleActivityLoader activity, Action<Action> dispatch, TimeProvider? clock = null,
    OwnerConsoleLoopOptions? options = null, OwnerActivityEvidenceLoader? evidence = null)
{
    private readonly OwnerActivityEvidenceLoader _evidence = evidence ?? new(null);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly OwnerConsoleLoopOptions _options = options ?? OwnerConsoleLoopOptions.Default;
    private Task _decisionRead = Task.CompletedTask;
    private Task _activityRead = Task.CompletedTask;
    // Capture after FillAsync has ended, so both underlying reads have been registered.
    internal Task Completion => Task.WhenAll(_decisionRead, _activityRead);

    internal async Task<Task> StartAsync(Action<OwnerConsoleViewModel> renderBoard,
        Action<OwnerConsoleViewModel> renderUpdate, OwnerConsoleViewInputs inputs,
        Action<OwnerConsoleActivityLoad> activityLoaded, CancellationToken token)
    {
        var model = LoadingBoard(await builder.BuildBoardAsync(token));
        token.ThrowIfCancellationRequested();
        renderBoard(model);
        return FillAsync(model, renderUpdate, inputs, activityLoaded, token);
    }

    internal static OwnerConsoleViewModel LoadingBoard(OwnerConsoleViewModel board) =>
        board with { DecisionsState = new(true), ActivityState = new(true) };

    internal Task FillAsync(OwnerConsoleViewModel model, Action<OwnerConsoleViewModel> renderUpdate,
        OwnerConsoleViewInputs inputs, Action<OwnerConsoleActivityLoad> activityLoaded, CancellationToken token,
        IReadOnlyCollection<string>? ownBoardGoalIds = null)
    {
        var ticket = _evidence.Begin();
        var sync = new object();
        OwnerConsoleViewInputs? loadedInputs = null;
        IReadOnlyDictionary<OwnerConductEvent, OwnerActivityTestEvidence?>? loadedEvidence = null;
        void Update(Func<OwnerConsoleViewModel, OwnerConsoleViewModel> change)
        {
            if (!_evidence.IsCurrent(ticket)) return;
            dispatch(() =>
            {
                if (token.IsCancellationRequested || !_evidence.IsCurrent(ticket)) return;
                lock (sync) { model = change(model); renderUpdate(model); }
            });
        }

        var decisions = Task.Run(async () =>
        {
            try
            {
                var (rows, hidden) = await LoadBoundedAsync(step => builder.ReadDecisionsAsync(step), "questions", token,
                    operation => _decisionRead = operation);
                Update(current =>
                {
                    var updated = builder.WithDecisions(current, rows, hidden) with { DecisionsState = null };
                    return loadedInputs is null ? updated : builder.WithActivity(updated, loadedInputs, loadedEvidence);
                });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { Update(current => current with { DecisionsState = new(Error: ex.Message) }); }
        }, token);
        var events = Task.Run(async () =>
        {
            try
            {
                var (loaded, resolved) = await LoadBoundedAsync(async step =>
                {
                    var result = await activity.LoadAsync(
                        ownBoardGoalIds ?? model.Board.Where(row => !row.IsForeign && !row.IsDiagnostic)
                            .Select(row => row.GoalId).ToArray(), step);
                    return (result, _evidence.Resolve(result.Recent));
                }, "activity", token, operation => _activityRead = operation);
                token.ThrowIfCancellationRequested();
                activityLoaded(loaded);
                Update(current =>
                {
                    loadedInputs = inputs with { RecentEvents = loaded.Recent, LastConductEvent = loaded.LastActivity,
                        LandedToday = loaded.LandedToday, RestartContext = loaded.RestartContext };
                    loadedEvidence = resolved;
                    return builder.WithActivity(current, loadedInputs, loadedEvidence) with { ActivityState = null };
                });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { Update(current => current with { ActivityState = new(Error: ex.Message) }); }
        }, token);
        return Task.WhenAll(decisions, events);
    }

    private async Task<T> LoadBoundedAsync<T>(Func<CancellationToken, Task<T>> load, string pane,
        CancellationToken token, Action<Task> track)
    {
        using var step = CancellationTokenSource.CreateLinkedTokenSource(token);
        var stepToken = step.Token;
        var operation = Task.Run(() => load(stepToken), CancellationToken.None);
        track(operation);
        try { return await operation.WaitAsync(_options.OperationBound, _clock, token); }
        catch (TimeoutException)
        {
            throw new TimeoutException($"{pane} did not finish within {_options.OperationBound.TotalSeconds:0.###}s; the console is still running");
        }
        finally
        {
            step.Cancel();
            // Cancellation-ignoring sources cannot keep the UI loading or publish late results.
            // Observe their eventual failure without overwriting the pane's timeout state.
            _ = ObserveAsync(operation);
        }
    }

    private static async Task ObserveAsync(Task operation)
    {
        try { await operation; }
        catch (Exception) { }
    }
}
