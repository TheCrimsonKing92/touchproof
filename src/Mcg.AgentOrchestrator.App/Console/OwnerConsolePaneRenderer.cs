using System.Data;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal enum OwnerConsoleRepaint { Unchanged, StatusAndGate, Full }

internal sealed class OwnerConsolePaneRenderer
{
    private readonly OwnerConsoleRenderState _state;
    private readonly OwnerConsoleScreenController _controller;
    private readonly OwnerConsoleInputDiagnostics? _diagnostics;
    private readonly OwnerConsoleViewTrace _trace;
    private readonly OwnerConsoleBoardCollapse _collapse;
    private readonly TimeProvider _clock;
    private readonly OwnerConsoleRenderCoordinator _renderCoordinator;
    private readonly OwnerConsoleBoardSelection _selection;
    private readonly OwnerConsoleFullScreenLayout _layout;
    private readonly OwnerConsoleBoardPane _board;
    private readonly OwnerConsoleDecisionsPane _decisionsPane;
    private readonly ListView _decisions;
    private readonly OwnerConsoleActivityPane _activityPane;
    private readonly OwnerConsolePreviewPane _previewPane;
    private readonly Action _renderHints;
    private OwnerConsoleGateDialog GateView { get; }
    private Window Window { get; }
    private DataTable BoardTable { get; }
    private OwnerConsoleNoticeStrip NoticeStrip { get; }
    private string? SelectedGoalId => _selection.GoalId;
    private string? SelectedProject => _selection.Project;

    internal OwnerConsolePaneRenderer(OwnerConsoleRenderState state, OwnerConsoleScreenController controller,
        OwnerConsoleInputDiagnostics? diagnostics, OwnerConsoleViewTrace trace, OwnerConsoleBoardCollapse collapse,
        TimeProvider clock, OwnerConsoleRenderCoordinator renderCoordinator, OwnerConsoleBoardSelection selection,
        OwnerConsoleFullScreenLayout layout, OwnerConsoleBoardPane board, OwnerConsoleDecisionsPane decisionsPane,
        OwnerConsoleActivityPane activityPane, OwnerConsolePreviewPane previewPane, Action renderHints,
        OwnerConsoleGateDialog gateView, Window window, DataTable boardTable, OwnerConsoleNoticeStrip noticeStrip)
    {
        _state = state;
        _controller = controller;
        _diagnostics = diagnostics;
        _trace = trace;
        _collapse = collapse;
        _clock = clock;
        _renderCoordinator = renderCoordinator;
        _selection = selection;
        _layout = layout;
        _board = board;
        _decisionsPane = decisionsPane;
        _decisions = decisionsPane.List;
        _activityPane = activityPane;
        _previewPane = previewPane;
        _renderHints = renderHints;
        GateView = gateView;
        Window = window;
        BoardTable = boardTable;
        NoticeStrip = noticeStrip;
    }

    internal void Render(OwnerConsoleViewModel model, bool refreshPreview = true)
    {
        GateView.Render(model.Gate);
        using var trace = _diagnostics?.Begin("render", _trace.State);
        _state.Rendering = true;
        try
        {
            _state.ArrangedBoard = OwnerConsoleBoardSection.Arrange(model);
            model = _collapse.Apply(_state.ArrangedBoard);
            _controller.Apply(model);
            if (model.BoardScope is { } scope) Window.Title = $"Owner console - {OwnerConsoleProjectLabel.ForScope(scope)}";
            _state.RefreshedAt = _clock.GetUtcNow();
            RenderStatus();
            RenderDecisions();
            RenderBoard();
            var selectedHeader = OwnerConsoleBoardCollapse.Enabled(model) && SelectedGoalId is null && SelectedProject is not null;
            var index = Array.FindIndex(model.Board.ToArray(), row =>
                (selectedHeader ? row.IsDiagnostic : row.GoalId == SelectedGoalId) &&
                string.Equals(row.Project, SelectedProject, StringComparison.OrdinalIgnoreCase));
            if (SelectedGoalId is not null && index < 0) _selection.CopyValid = false;
            SelectBoard(index < 0 ? _selection.Index : index, refresh: true,
                allowHeader: selectedHeader && index >= 0, refreshPreview: refreshPreview);
            RenderActivity();
            RenderHints();
            NoticeStrip.RefreshSucceeded();
            RenderNotices();
            RenderOverflow();
        }
        finally { _state.Rendering = false; }
    }

    internal void MarkRefreshed()
    {
        _state.RefreshedAt = _clock.GetUtcNow();
        NoticeStrip.RefreshSucceeded();
        RenderStatus();
        RenderNotices();
    }

    internal void RenderStatusAndGate(OwnerConsoleViewModel model)
    {
        if (_controller.Model is not { } current || _state.ArrangedBoard is not { } arranged)
        {
            Render(model);
            return;
        }

        GateView.Render(model.Gate);
        using var trace = _diagnostics?.Begin("status-gate-render", _trace.State);
        _state.Rendering = true;
        try
        {
            _state.ArrangedBoard = arranged with { Status = model.Status, Gate = model.Gate };
            _controller.Apply(current with { Status = model.Status, Gate = model.Gate });
            _state.RefreshedAt = _clock.GetUtcNow();
            RenderStatus();
            RenderHints();
            NoticeStrip.RefreshSucceeded();
            RenderNotices();
        }
        finally { _state.Rendering = false; }
    }

    internal static OwnerConsoleRepaint Classify(OwnerConsoleViewModel left, OwnerConsoleViewModel right)
    {
        if (!OtherPanesEqual(left, right)) return OwnerConsoleRepaint.Full;
        return (left.Status with { LastEventAge = null }) == (right.Status with { LastEventAge = null }) &&
            OwnerConsoleBoardRenderer.Age(left.Status.LastEventAge) == OwnerConsoleBoardRenderer.Age(right.Status.LastEventAge) &&
            GateEquals(left.Gate, right.Gate)
            ? OwnerConsoleRepaint.Unchanged : OwnerConsoleRepaint.StatusAndGate;
    }

    private static bool OtherPanesEqual(OwnerConsoleViewModel left, OwnerConsoleViewModel right) =>
        left.Decisions.SequenceEqual(right.Decisions) &&
        left.Escalations.SequenceEqual(right.Escalations) &&
        // Copying board fields exposes the exact age, including fractions hidden by the board formatter.
        left.Board.SequenceEqual(right.Board) &&
        left.Activity.Length == right.Activity.Length && left.Activity.Zip(right.Activity).All(items =>
            ActivityEquals(items.First, items.Second)) &&
        left.DecisionsState == right.DecisionsState && left.ActivityState == right.ActivityState &&
        BoardScopeEquals(left.BoardScope, right.BoardScope);

    private static bool ActivityEquals(OwnerConsoleActivityItem left, OwnerConsoleActivityItem right) =>
        ReferenceEquals(left, right) ||
        (left with { GoalPrefixes = null, Evidence = null, Spans = null }) ==
            (right with { GoalPrefixes = null, Evidence = null, Spans = null }) &&
        SameItems(left.GoalPrefixes, right.GoalPrefixes) && SameItems(left.Evidence, right.Evidence) &&
        (left.Spans == right.Spans || left.Spans is { } leftSpans && right.Spans is { } rightSpans &&
            leftSpans.OutcomeStart == rightSpans.OutcomeStart && leftSpans.OutcomeLength == rightSpans.OutcomeLength &&
            SameItems(leftSpans.Titles, rightSpans.Titles));

    private static bool BoardScopeEquals(OwnerConsoleBoardScope? left, OwnerConsoleBoardScope? right) =>
        left == right || left is not null && right is not null &&
        (left with { Sections = null }) == (right with { Sections = null }) && SameItems(left.Sections, right.Sections);

    private static bool GateEquals(OwnerConsoleGateProgress? left, OwnerConsoleGateProgress? right) =>
        ReferenceEquals(left, right) || left is not null && right is not null &&
        IsIdleWithoutGateDetails(left) && IsIdleWithoutGateDetails(right) &&
        IdleGateFields(left) == IdleGateFields(right) &&
        CapacityEquals(left.Capacity, right.Capacity) &&
        SameItems(left.HostActivity, right.HostActivity) && SameItems(left.Ended, right.Ended) &&
        SameItems(left.EvidenceEnded, right.EvidenceEnded);

    // The gate dialogs also expose raw durations, evidence and per-execution fields.
    private static bool IsIdleWithoutGateDetails(OwnerConsoleGateProgress gate) =>
        gate is { Live: false, Members.Count: 0, Lanes.Count: 0, ConcurrentRuns: null,
            OtherLiveGates: null or { Count: 0 }, MemberViews: null or { Count: 0 }, Executions: null or { Count: 0 } };

    private static OwnerConsoleGateProgress IdleGateFields(OwnerConsoleGateProgress gate) => gate with
    {
        Members = Array.Empty<OwnerConsoleGateMember>(), Lanes = Array.Empty<OwnerConsoleGateLane>(),
        OtherLiveGates = null, MemberViews = null, Executions = null,
        Capacity = null, HostActivity = null, Ended = null, EvidenceEnded = null
    };

    private static bool CapacityEquals(OwnerConsoleGateCapacity? left, OwnerConsoleGateCapacity? right) =>
        left == right || left is not null && right is not null &&
        left.LocalBudget == right.LocalBudget && left.Owners == right.Owners && SameItems(left.Executors, right.Executors);

    private static bool SameItems<T>(IReadOnlyList<T>? left, IReadOnlyList<T>? right) =>
        ReferenceEquals(left, right) || left is not null && right is not null && left.SequenceEqual(right);

    internal void Fit(int activityWidth, int boardTitleWidth)
    {
        using var trace = _diagnostics?.Begin("fit", _trace.State);
        if (_state.Rendering) { if (trace is not null) trace.Outcome = "skipped-rendering"; return; }
        _state.ActivityWidth = activityWidth;
        _state.BoardTitleWidth = boardTitleWidth;
        _state.Rendering = true;
        try { RenderActivity(); RenderBoard(); }
        finally { _state.Rendering = false; }
        RenderOverflow();
    }

    public void RenderBoard()
    {
        using var trace = _diagnostics?.Begin("board-source-replacement", _trace.State);
        if (_controller.Model is not { } model) return;
        _layout.BoardFooterSegments = OwnerConsoleBoardSection.Footer(model);
        var footerVisible = _layout.BoardFooterSegments.Count > 0;
        if (_layout.BoardFooter.Visible != footerVisible)
        {
            _layout.BoardFooter.Visible = footerVisible;
            _board.Height = Dim.Fill(footerVisible ? 1 : 0);
        }
        _layout.BoardFooter.SetNeedsDraw();
        OwnerConsoleBoardRenderer.Render(BoardTable, _board, model.Board, _board.Viewport.Width, _state.BoardTitleWidth,
            model.BoardScope is { Sections: not null });
        var fieldColumn = OwnerConsoleBoardRenderer.FieldKeys.ToList().IndexOf(_state.SelectedFieldKey ?? "");
        if (fieldColumn < 0 || !_board.Style.GetOrCreateColumnStyle(fieldColumn).Visible) _state.SelectedFieldKey = null;
        if (fieldColumn >= 0 && _selection.Index >= 0 && _selection.Index < BoardTable.Rows.Count)
            _board.SetSelection(fieldColumn, _selection.Index, false);
        RenderPreview();
    }

    internal void RenderDecisions()
    {
        using var trace = _diagnostics?.Begin("decisions-source-replacement", _trace.State);
        if (_controller.Model is not { } model) return;
        _decisionsPane.Render(model, _controller.SelectedIndex, _decisions.Viewport.Width);
        RenderOverflow();
    }

    private void RenderActivity()
    {
        using var trace = _diagnostics?.Begin("activity-source-replacement", _trace.State);
        _activityPane.Render(_controller.Model, _state.ActivityWidth);
    }

    private void RenderStatus() => _renderCoordinator.RenderStatus();
    private void RenderNotices() => _renderCoordinator.RenderNotices();
    private void RenderOverflow() => _renderCoordinator.RenderOverflow();
    private void RenderPreview() => _previewPane.Render();
    private void RenderHints() => _renderHints();
    private void SelectBoard(int index, bool refresh = false, int direction = 0, bool allowHeader = false,
        bool refreshPreview = true) =>
        _selection.Select(index, refresh, direction, allowHeader, refreshPreview);
}
