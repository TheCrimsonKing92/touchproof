using System.Collections.Immutable;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

// Owns refresh state under the rebuild gate; startup seeds it while holding that gate.
internal sealed class OwnerRefreshCoordinator(TimeProvider clock, CancellationToken token,
    OwnerConsoleViewModelBuilder builder, OwnerConsoleBoardSource? boardSource,
    OwnerConsoleRefreshGoalSnapshots snapshots, OwnerConsoleRefreshTimings timings,
    OwnerConsoleEventRefreshFilter refreshFilter, OwnerConsoleInputDiagnostics? diagnostics,
    Func<IReadOnlyCollection<string>, OwnerConsoleRefreshScope, IReadOnlyList<OwnerConductEvent>> readLifecycle,
    Func<int> landedToday, Action<string> writeTimings, Action<Action> invoke,
    Action<string, Action> post, Func<OwnerConsoleFullScreenView> view,
    OwnerActivityEvidenceLoader? evidence = null) : IDisposable
{
    private readonly OwnerActivityEvidenceLoader _evidence = evidence ?? new(null);
    private readonly SemaphoreSlim _rebuild = new(1, 1);
    internal DateTimeOffset Opened { get; } = clock.GetUtcNow();
    internal DateTimeOffset? Last { get; private set; }
    internal int Landings { get; private set; }
    internal DateTime LandingDate { get; private set; } = clock.GetLocalNow().Date;
    private readonly HashSet<OwnerConductEvent> _countedLandings = [];
    private List<OwnerConductEvent> _recent = [];
    private OwnerRestartHistory _restart = new();
    private OwnerConsoleViewModel? _published;
    private OwnerConsoleViewModel? _rendered;
    private int _pendingRenders;
    internal IReadOnlyCollection<OwnerConductEvent> CountedLandings => _countedLandings.ToArray();
    internal IReadOnlyList<OwnerConductEvent> Recent => _recent.ToArray();
    internal IReadOnlyCollection<string> BoardIds { get; private set; } = [];
    private readonly OwnerConsoleScreenOperation _operation = new(clock,
        label => invoke(() => { if (!token.IsCancellationRequested) view().SetWorking("refresh", label); }),
        message => invoke(() => { if (!token.IsCancellationRequested) view().ShowNotice(message, OwnerConsoleNoticeSeverity.Failure, OwnerConsoleNoticeSource.Refresh); }));

    internal void HoldForStartup() => _rebuild.Wait(token);
    internal void Release() => _rebuild.Release();
    internal Task Completion => _operation.Completion;
    public void Dispose() => _rebuild.Dispose();

    internal OwnerConsoleViewModel TrackBoard(OwnerConsoleViewModel board)
    {
        BoardIds = board.Board.Select(row => row.GoalId).ToArray();
        return board;
    }

    internal OwnerConsoleViewInputs StartupInputs() => new(Opened, Last, [], 0);

    // Startup posts can still be queued when the rebuild gate opens. Only seed
    // its completed panes, and never overwrite a model owned by a newer refresh.
    internal void SeedPublished(OwnerConsoleViewModel model)
    {
        Volatile.Write(ref _rendered, null);
        if (model.DecisionsState?.Loading != true && model.ActivityState?.Loading != true)
            Interlocked.CompareExchange(ref _published, model, null);
    }

    internal void Seed(OwnerConsoleActivityLoad loaded)
    {
        _recent = loaded.Recent.Select(builder.EnrichEvent).ToList();
        _restart = new(loaded.RestartContext);
        Last = loaded.LastActivity;
        Landings = loaded.LandedToday;
        if (landedToday.Target is OwnerConsoleLandedTodayScan scan) Landings = scan.Seed(Landings);
        timings.Triggers.Record(OwnerConsoleRefreshTrigger.Startup);
        foreach (var landing in loaded.Recent.Where(OwnerLandingNarration.IsLanding)) _countedLandings.Add(landing);
    }

    internal async Task RefreshAsync(IReadOnlyList<OwnerConductEvent>? items = null,
        bool skipIfBusy = false, OwnerConsoleRefreshScope? scope = null)
    {
        using var trace = diagnostics?.Begin("refresh-work", detail: skipIfBusy ? "skip-if-busy" : "queued");
        using (diagnostics?.Begin("refresh-admission"))
        {
            if (skipIfBusy)
            {
                if (!await _rebuild.WaitAsync(0, token)) return;
            }
            else await _rebuild.WaitAsync(token);
        }
        OwnerConsoleRefreshTrigger triggers = 0;
        try
        {
            triggers = OwnerConsoleRefreshTriggerCounts.Identify(items, skipIfBusy, scope);
            timings.Triggers.Record(triggers);
            OwnerConsoleViewInputs inputs;
            using (diagnostics?.Begin("refresh-fold")) inputs = Fold(items);
            await _operation.RunAsync(items is not { Count: > 0 } ? "refresh" : "refresh after conductor event",
                stepToken => _published is not null && ReferenceEquals(scope, OwnerConsoleRefreshScope.None) &&
                    items is { Count: > 0 } && items.All(OwnerConsoleEventRoute.IsPaneOnly)
                    ? RunPanesAsync(inputs, stepToken)
                    : RunStepsAsync(inputs, scope ?? OwnerConsoleRefreshScope.All,
                        triggers.HasFlag(OwnerConsoleRefreshTrigger.OwnerCommand), !skipIfBusy, stepToken), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        { invoke(() => view().ShowNotice(ex.Message, OwnerConsoleNoticeSeverity.Failure, OwnerConsoleNoticeSource.Refresh)); }
        finally
        {
            _rebuild.Release();
            diagnostics?.Mark("refresh-loaders", detail: timings.Detail());
            if ((triggers & ~OwnerConsoleRefreshTrigger.Periodic) != 0)
                writeTimings(timings.Line(snapshots.StoreLoadedGoals));
        }
    }

    private OwnerConsoleViewInputs Fold(IReadOnlyList<OwnerConductEvent>? items)
    {
        if (clock.GetLocalNow().Date != LandingDate)
        { LandingDate = clock.GetLocalNow().Date; Landings = 0; _countedLandings.Clear(); }
        var landed = timings.Time("landed-today", landedToday);
        foreach (var item in refreshFilter.TakeDeferred().Concat(items ?? []))
        {
            Last = item.Timestamp;
            if (OwnerLandingNarration.IsLanding(item) &&
                TimeZoneInfo.ConvertTime(item.Timestamp, clock.LocalTimeZone).Date == LandingDate && _countedLandings.Add(item) &&
                !(landedToday.Target is OwnerConsoleLandedTodayScan scan && scan.Includes(item))) Landings++;
            _restart.Append(_recent, item);
        }
        // The scan can already include this batch; reconcile after folding it.
        Landings = Math.Max(Landings, landed);
        Last = refreshFilter.FoldLast(Last);
        return new(Opened, Last, _recent.ToArray(), Landings);
    }

    private async Task RunStepsAsync(OwnerConsoleViewInputs inputs, OwnerConsoleRefreshScope scope, bool forceDecisions,
        bool progressive, CancellationToken stepToken)
    {
        var ticket = _evidence.Begin();
        var mode = builder.ObservePolicy();
        // Read questions outside the board generation. A question source must
        // not join a retained board load that predates its authoritative read.
        (ImmutableArray<OwnerConsoleDecision> decisions, int hidden) decisionRead;
        using (diagnostics?.Begin("refresh-decisions"))
            decisionRead = await timings.TimeAsync("decisions", () => builder.ReadDecisionsAsync(stepToken, forceDecisions, independent: true));
        var (decisions, hidden) = decisionRead;
        if (progressive && _published is { } previous &&
            (!previous.Decisions.SequenceEqual(decisions) || previous.Status.HiddenQuestions != hidden ||
                previous.DecisionsState is not null))
            Publish(builder.WithDecisions(previous, decisions, hidden) with { DecisionsState = null }, ticket, stepToken, complete: false);

        using var goalLoads = snapshots.BeginRefresh(reuseUnchanged: true);
        OwnerConsoleViewModel board;
        using (diagnostics?.Begin("refresh-board"))
            board = TrackBoard(await timings.TimeAsync("board", () => builder.BuildBoardAsync(stepToken, forceDecisions, mode)));
        if (boardSource is not null)
        {
            using var composition = diagnostics?.Begin("refresh-projects");
            board = await boardSource.ComposeAsync(board, stepToken, forceDecisions, view()?.CollapsedProjects);
        }
        board = builder.WithDecisions(board, decisions, hidden);
        // Activity evidence is independent of the usable board/decision rows.
        // Keep the previous activity until its replacement is ready. Periodic
        // idle refreshes retain their single render rather than adding paints.
        if (progressive && _published is { } current &&
            (!current.Board.SequenceEqual(board.Board) || current.Gate?.Live == true || board.Gate?.Live == true))
            Publish(board with { Activity = current.Activity, ActivityState = current.ActivityState,
                Status = board.Status with { Restart = current.Status.Restart } }, ticket, stepToken, complete: false);

        using var activityTrace = diagnostics?.Begin("refresh-activity");
        foreach (var lifecycle in timings.Time("lifecycle-tail", () => readLifecycle(BoardIds, scope).ToArray()))
            _restart.Append(_recent, builder.EnrichEvent(lifecycle));
        var programHealth = OwnerConsoleProgramHealthNotice.Current(_recent);
        invoke(() => { if (!token.IsCancellationRequested) view().NoticeStrip.SetProgramHealth(programHealth); });
        var model = timings.Time("activity", () =>
        {
            var resolved = _evidence.Resolve(_recent);
            return builder.WithActivity(board,
                inputs with { RecentEvents = _recent.ToArray(), LandedToday = Landings, RestartContext = _restart.Context }, resolved);
        });
        Publish(model, ticket, stepToken);
    }

    private void Publish(OwnerConsoleViewModel model, long ticket, CancellationToken stepToken, bool complete = true)
    {
        stepToken.ThrowIfCancellationRequested();
        if (!_evidence.IsCurrent(ticket)) return;
        Interlocked.Exchange(ref _published, model);

        var rendered = Volatile.Read(ref _pendingRenders) == 0 ? Volatile.Read(ref _rendered) : null;
        var repaint = rendered is null ? OwnerConsoleRepaint.Full : OwnerConsolePaneRenderer.Classify(rendered, model);
        if (repaint != OwnerConsoleRepaint.Unchanged) PostRender(ApplyRender);
        else invoke(() =>
        {
            if (!CanApply()) return;
            // A queued startup render can replace the baseline before this runs.
            if (!ReferenceEquals(Volatile.Read(ref _rendered), rendered)) { PostRender(ApplyRender); return; }
            var screen = view();
            screen.EvaluateNotifications();
            screen.MarkRefreshed();
        });

        bool CanApply() =>
            !token.IsCancellationRequested && !stepToken.IsCancellationRequested && _evidence.IsCurrent(ticket);

        void ApplyRender()
        {
            if (!CanApply()) return;
            var baseline = Interlocked.Exchange(ref _rendered, null);
            var screen = view();
            if (repaint == OwnerConsoleRepaint.StatusAndGate && ReferenceEquals(baseline, rendered))
            {
                screen.RenderStatusAndGate(model);
                screen.EvaluateNotifications();
            }
            else
                timings.Time("render", () => { screen.Render(model, refreshPreview: complete); return true; });
            // A progressive paint leaves preview refresh to the final publish.
            if (complete) Volatile.Write(ref _rendered, model);
        }
    }

    private void PostRender(Action render)
    {
        Interlocked.Increment(ref _pendingRenders);
        var finished = 0;
        try
        {
            post("refresh-render", () =>
            {
                try { render(); }
                finally { FinishRender(); }
            });
        }
        catch
        {
            FinishRender();
            throw;
        }

        // A synchronous post may propagate an exception from its callback.
        void FinishRender()
        {
            if (Interlocked.Exchange(ref finished, 1) == 0) Interlocked.Decrement(ref _pendingRenders);
        }
    }

    private Task RunPanesAsync(OwnerConsoleViewInputs inputs, CancellationToken stepToken)
    {
        var model = builder.WithPanes(_published!, inputs);
        var ticket = _evidence.Begin();
        Publish(model, ticket, stepToken);
        return Task.CompletedTask;
    }
}
