using System.Collections.Concurrent;
using System.Drawing;
using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core;
using Terminal.Gui.App;
using Terminal.Gui.Drivers;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;
using Attribute = Terminal.Gui.Drawing.Attribute;

// Parallel-safe: each case owns its application, driver, sources and clock.
[LiveTreeStructural]
public sealed class OwnerConsoleDecisionsViewTests
{
    private const int Width = 160, Height = 40;
    private const string FirstGoal = "11111111-first", SecondGoal = "22222222-second";
    private const string BaselineFile = "decisions-view-before-frame.txt";
    private const string EscalationLine = "11111111 operator escalation unhandled 42m";

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task MainViewHasNoDecisionsFrameAndBoardGainsItsRows()
    {
        using var scene = new Scene();
        using var screen = new Screen(scene);
        await scene.RenderAsync();

        var lines = screen.Lines();
        var (before, beforeRows) = Baseline();
        Assert.DoesNotContain(lines, line => line.Contains("┤DECISIONS"));
        Assert.DoesNotContain(lines, line => line.Contains("Nothing needs you right now."));
        Assert.Equal(OwnerConsolePane.Board, scene.View.FocusedPane);
        Assert.Equal(beforeRows, TitleRow(before, "SELECTED") - TitleRow(before, "BOARD") - BoardChrome(scene.View));
        var screenRows = TitleRow(lines, "SELECTED") - TitleRow(lines, "BOARD") - BoardChrome(scene.View);
        Assert.Equal(scene.View.BoardBodyRows(), screenRows);
        Assert.True(screenRows > beforeRows, $"BOARD body rows went from {beforeRows} to {screenRows}.");
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task HeaderDecisionsSegmentIsPlainAtZeroAndFlaggedAboveZero()
    {
        using var scene = new Scene();
        using var screen = new Screen(scene);
        await scene.RenderAsync();
        const string plain = "decisions: 0", flagged = "! decisions: 2";
        Assert.Equal(plain, DecisionSegment(scene.View));
        var plainLine = screen.Lines()[1];
        var plainColumn = plainLine.IndexOf(plain, StringComparison.Ordinal);
        Assert.True(plainColumn >= 0);
        var plainAttribute = screen.AttributeAt(1, plainColumn);
        Assert.NotNull(plainAttribute);

        scene.AddTwoDecisions();
        scene.Harness.Questions.Items.Add(new("author", FirstGoal, OwnerQuestionKind.HumanInput, "With Author", AuthorPending: true));
        await scene.RenderAsync();
        Assert.Equal(flagged, DecisionSegment(scene.View));
        var flaggedLine = screen.Lines()[1];
        var flagColumn = flaggedLine.IndexOf(flagged, StringComparison.Ordinal);
        var activeColumn = flaggedLine.IndexOf("active:", StringComparison.Ordinal);
        Assert.True(flagColumn >= 0 && activeColumn >= 0);
        Assert.Equal(plainAttribute, screen.AttributeAt(1, activeColumn));
        for (var x = flagColumn; x < flagColumn + flagged.Length; x++)
        {
            var attribute = screen.AttributeAt(1, x);
            Assert.NotNull(attribute);
            Assert.NotEqual(plainAttribute!.Value.Foreground, attribute.Value.Foreground);
        }
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task DKeyOpensDecisionsViewAndEscapeRestoresPaneAndBoardSelection()
    {
        using var scene = new Scene();
        scene.AddTwoDecisions();
        scene.View.Window.Layout(new Size(Width, Height));
        await scene.RenderAsync();
        await scene.PressAsync(Key.CursorDown);
        Assert.NotNull(scene.View.SelectedGoalId);
        Assert.Equal(1, scene.View.BoardPane.Value!.SelectedCell.Y);
        var board = (scene.View.SelectedGoalId, scene.View.BoardPane.Value!.SelectedCell.Y);

        await scene.PressAsync(new Key('d'));
        Assert.Equal(["DECISIONS"], scene.VisibleFrameNames());
        Assert.Equal(["[1] 11111111 HumanInput: Ship first?", "[2] 22222222 HumanInput: Retry second?"], scene.View.DecisionLines);
        Assert.Equal(OwnerConsolePane.Decisions, scene.View.FocusedPane);
        await scene.PressAsync(Key.CursorDown);
        Assert.Equal("second-question", scene.Controller.SelectedDecisionId);
        await scene.PressAsync(Key.Tab);
        await scene.PressAsync(Key.Tab.WithShift);
        await scene.PressAsync(new Key('d'));
        Assert.Equal(OwnerConsolePane.Decisions, scene.View.FocusedPane);
        Assert.Equal("second-question", scene.Controller.SelectedDecisionId);

        await scene.PressAsync(Key.Enter);
        var detail = Assert.Single(scene.Dialog.Texts);
        Assert.Equal("Decision", detail.Title);
        Assert.Contains("Retry second?", detail.Text);
        Assert.Equal(OwnerConsolePane.Decisions, scene.View.FocusedPane);
        await scene.PressAsync(new Key('r'));
        Assert.Equal(("second-question", "retry"), Assert.Single(scene.Harness.Answers.Calls));
        await scene.PressAsync(Key.CursorUp);
        await scene.PressAsync(new Key('a'));
        Assert.Equal(("Accept default?", "ship"), Assert.Single(scene.Dialog.Confirmations));
        Assert.Equal([("second-question", "retry"), ("first-question", "ship")], scene.Harness.Answers.Calls);
        await scene.PressAsync(Key.Esc);
        Assert.Equal(OwnerConsolePane.Board, scene.View.FocusedPane);
        Assert.Equal(["BOARD", "SELECTED", "ACTIVITY"], scene.VisibleFrameNames());
        Assert.Equal(board, (scene.View.SelectedGoalId, scene.View.BoardPane.Value!.SelectedCell.Y));

        await scene.PressAsync(Key.Tab);
        Assert.Equal(OwnerConsolePane.Activity, scene.View.FocusedPane);
        await scene.PressAsync(new Key(':'));
        scene.View.CommandLine.Text = "decisions";
        await scene.PressAsync(Key.Enter);
        Assert.Equal(OwnerConsolePane.Decisions, scene.View.FocusedPane);
        Assert.Equal("first-question", scene.Controller.SelectedDecisionId);
        await scene.PressAsync(Key.Esc);
        Assert.Equal(OwnerConsolePane.Activity, scene.View.FocusedPane);
        Assert.Equal(board, (scene.View.SelectedGoalId, scene.View.BoardPane.Value!.SelectedCell.Y));

        await scene.PressAsync(new Key('d'));
        scene.View.CommandLine.SetFocus();
        Assert.True(scene.View.CommandLine.HasFocus);
        Assert.Null(scene.View.CommandReturnFocus);
        await scene.PressAsync(Key.Esc);
        Assert.Equal(OwnerConsolePane.Board, scene.View.FocusedPane);
        Assert.False(scene.View.CommandLine.HasFocus);
        Assert.Equal(board, (scene.View.SelectedGoalId, scene.View.BoardPane.Value!.SelectedCell.Y));
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task EscapeFromFilterRestoresDecisionFocusBeforeClosingDecisionsView()
    {
        using var scene = new Scene();
        scene.AddTwoDecisions();
        await scene.RenderAsync();
        await scene.PressAsync(Key.Tab);
        Assert.Equal(OwnerConsolePane.Activity, scene.View.FocusedPane);
        await scene.PressAsync(new Key('d'));
        await scene.PressAsync(Key.CursorDown);
        Assert.Equal("second-question", scene.Controller.SelectedDecisionId);
        await scene.PressAsync(new Key('/'));
        Assert.True(scene.View.CommandLine.HasFocus);

        await scene.PressAsync(Key.Esc);

        Assert.False(scene.View.CommandLine.HasFocus);
        Assert.Equal(OwnerConsolePane.Decisions, scene.View.FocusedPane);
        Assert.Equal(["DECISIONS"], scene.VisibleFrameNames());
        Assert.Equal("second-question", scene.Controller.SelectedDecisionId);
        await scene.PressAsync(Key.Esc);
        Assert.Equal(OwnerConsolePane.Activity, scene.View.FocusedPane);
        Assert.Equal(["BOARD", "SELECTED", "ACTIVITY"], scene.VisibleFrameNames());
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task NewDecisionRaisesCountWithoutMovingFocusAndRingsTheSameTiers()
    {
        using var scene = new Scene();
        var before = await scene.RenderAsync();
        await scene.PressAsync(Key.Tab);
        Assert.Equal(OwnerConsolePane.Activity, scene.View.FocusedPane);
        Assert.Equal("decisions: 0", DecisionSegment(scene.View));

        scene.Harness.Questions.Items.Add(new("first-question", FirstGoal, OwnerQuestionKind.HumanInput, "Ship first?"));
        var after = await scene.RenderAsync();

        Assert.Equal("! decisions: 1", DecisionSegment(scene.View));
        Assert.Equal(OwnerConsolePane.Activity, scene.View.FocusedPane);
        Assert.Equal(["BOARD", "SELECTED", "ACTIVITY"], scene.VisibleFrameNames());
        var reference = new Notifier();
        using var viewless = scene.CreateController(reference);
        viewless.Apply(before);
        viewless.Apply(after);
        Assert.Equal([OwnerConsoleNotificationTier.Decision], scene.Bells.Tiers);
        Assert.Equal(reference.Tiers, scene.Bells.Tiers);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task EscalationRowFlagsHeaderWithoutMovingFocusOrBoardSelection()
    {
        using var scene = new Scene();
        using var screen = new Screen(scene);
        await scene.RenderAsync();
        Assert.Equal("decisions: 0", DecisionSegment(scene.View));
        var header = screen.Lines()[1];
        var plainColumn = header.IndexOf("decisions: 0", StringComparison.Ordinal);
        Assert.True(plainColumn >= 0);
        var plain = screen.AttributeAt(1, plainColumn);
        Assert.NotNull(plain);

        await scene.PressAsync(Key.CursorDown);
        Assert.Equal(SecondGoal, scene.View.SelectedGoalId);
        Assert.Equal(1, scene.View.BoardPane.Value!.SelectedCell.Y);
        Assert.Equal(OwnerConsolePane.Board, scene.View.FocusedPane);
        await scene.RenderAsync([PastBoundEscalation(scene)]);

        const string flagged = "! decisions: 1";
        Assert.Equal(flagged, DecisionSegment(scene.View));
        header = screen.Lines()[1];
        var flagColumn = header.IndexOf(flagged, StringComparison.Ordinal);
        Assert.True(flagColumn >= 0);
        for (var x = flagColumn; x < flagColumn + flagged.Length; x++)
        {
            var attribute = screen.AttributeAt(1, x);
            Assert.NotNull(attribute);
            Assert.NotEqual(plain!.Value.Foreground, attribute.Value.Foreground);
        }
        Assert.Equal(OwnerConsolePane.Board, scene.View.FocusedPane);
        Assert.Equal(SecondGoal, scene.View.SelectedGoalId);
        Assert.Equal(1, scene.View.BoardPane.Value!.SelectedCell.Y);
        Assert.Empty(scene.Bells.Tiers);

        await scene.SettlePreviewAsync();
        var beforeOpen = scene.Reads();
        await scene.PressAsync(new Key('d'));
        Assert.Equal(OwnerConsolePane.Decisions, scene.View.FocusedPane);
        Assert.Equal(EscalationLine, Assert.Single(scene.View.DecisionLines));
        await scene.SettlePreviewAsync();
        Assert.Equal(beforeOpen, scene.Reads());
        await scene.PressAsync(Key.CursorDown);
        await scene.PressAsync(Key.Enter);
        await scene.PressAsync(new Key('a'));
        Assert.Null(scene.Controller.SelectedDecisionId);
        Assert.Null(scene.View.DecisionsPane.SelectedItem);
        Assert.Empty(scene.Dialog.Texts);
        Assert.Empty(scene.Dialog.Confirmations);
        Assert.Empty(scene.Harness.Answers.Calls);
        await scene.PressAsync(Key.Esc);
        Assert.Equal(OwnerConsolePane.Board, scene.View.FocusedPane);
        Assert.Equal(SecondGoal, scene.View.SelectedGoalId);
    }

    [Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [InlineData(true, null, "loading...")]
    [InlineData(false, "question failed", "DECISIONS unavailable: question failed")]
    public async Task EscalationRowKeepsInitialQuestionReadStatusVisible(bool loading, string? error, string status)
    {
        using var scene = new Scene();
        using var screen = new Screen(scene);
        var model = await scene.RenderAsync([PastBoundEscalation(scene)], new(loading, error));
        await scene.PressAsync(new Key('d'));

        Assert.Equal([status, EscalationLine], scene.View.DecisionLines);
        var lines = screen.Lines();
        var title = TitleRow(lines, "DECISIONS");
        Assert.True(title >= 0);
        Assert.StartsWith("││" + status, lines[title + 1]);
        Assert.StartsWith("││" + EscalationLine, lines[title + 2]);

        scene.View.Render(model with { DecisionsState = null }, refreshPreview: false);
        Assert.Equal(EscalationLine, Assert.Single(scene.View.DecisionLines));
        Assert.StartsWith("││" + EscalationLine, screen.Lines()[title + 1]);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task PastBoundEscalationFramesMatchRecordedAfterFrames()
    {
        using var scene = new Scene();
        using var screen = new Screen(scene);
        await scene.RenderAsync();
        _ = screen.Lines();
        var escalation = PastBoundEscalation(scene);
        await scene.RenderAsync([escalation]);

        var main = screen.Lines();
        var activityRow = TitleRow(main, "ACTIVITY") + 1;
        Assert.True(activityRow > 0);
        var localTime = escalation.Timestamp.ToLocalTime().ToString("HH:mm:ss", System.Globalization.CultureInfo.CurrentCulture);
        Assert.StartsWith("││" + localTime + " 11111111 escalated: needs a rebase.", main[activityRow]);
        main[activityRow] = "││--:--:--" + main[activityRow][(2 + localTime.Length)..];
        var beforeMain = EscalationFrame("main-view-before-escalation-frame.txt");
        Assert.Equal(EscalationFrame("main-view-after-frame.txt"), main);
        Assert.Equal(beforeMain[1].Replace("decisions: 0", "! decisions: 1", StringComparison.Ordinal).TrimEnd('│', ' ')
            .PadRight(Width - 1) + "│", main[1]);
        Assert.True(beforeMain.Where((line, index) => index != 1).SequenceEqual(main.Where((line, index) => index != 1)),
            "Main view changes one line. The header answers \"does anything need me?\" and ACTIVITY still answers \"what happened?\".");

        await scene.PressAsync(new Key('d'));
        var decisions = screen.Lines();
        var beforeDecisions = EscalationFrame("decisions-view-before-escalation-frame.txt");
        var decisionRow = TitleRow(decisions, "DECISIONS") + 1;
        Assert.True(decisionRow > 0);
        Assert.Equal(EscalationFrame("decisions-view-after-frame.txt"), decisions);
        Assert.Equal(main[1], decisions[1]);
        Assert.Contains("Nothing needs you right now.", beforeDecisions[decisionRow]);
        Assert.StartsWith("││" + EscalationLine, decisions[decisionRow]);
        Assert.True(beforeDecisions.Where((line, index) => index != 1 && index != decisionRow)
            .SequenceEqual(decisions.Where((line, index) => index != 1 && index != decisionRow)),
            "Decisions changes two lines. The header flags the count and the row answers \"which goal and for how long?\".");
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task OpeningAndClosingTheDecisionsViewStartNoSourceReads()
    {
        using var scene = new Scene();
        using var screen = new Screen(scene);
        scene.AddTwoDecisions();
        await scene.RenderAsync();
        _ = screen.Lines();
        await scene.SettlePreviewAsync();
        var beforeOpen = scene.Reads();

        await scene.PressAsync(new Key('d'));
        Assert.Equal(OwnerConsolePane.Decisions, scene.View.FocusedPane);
        Assert.Contains(screen.Lines(), line => line.StartsWith("│╭┤DECISIONS", StringComparison.Ordinal));
        await scene.SettlePreviewAsync();
        Assert.Equal(beforeOpen, scene.Reads());

        var beforeClose = scene.Reads();
        await scene.PressAsync(Key.Esc);
        Assert.Equal(OwnerConsolePane.Board, scene.View.FocusedPane);
        Assert.Contains(screen.Lines(), line => line.StartsWith("│╭┤BOARD", StringComparison.Ordinal));
        await scene.SettlePreviewAsync();
        Assert.Equal(beforeClose, scene.Reads());
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task EveryMainFrameLineBelongsToAPermittedComponent()
    {
        using var scene = new Scene();
        using var screen = new Screen(scene);
        await scene.RenderAsync();
        var lines = screen.Lines();
        var (before, _) = Baseline();
        var beforeBoard = TitleRow(before, "BOARD");
        var beforeSelected = TitleRow(before, "SELECTED");
        var board = TitleRow(lines, "BOARD");
        var selected = TitleRow(lines, "SELECTED");
        var activity = TitleRow(lines, "ACTIVITY");
        var decisionsRows = beforeBoard - TitleRow(before, "DECISIONS");
        var gainedRows = (selected - board) - (beforeSelected - beforeBoard);
        var difference = $"Visible-line change vs {BaselineFile}: DECISIONS -{decisionsRows}, BOARD +{gainedRows}.";

        Assert.True(lines.Length == before.Length && gainedRows == decisionsRows && gainedRows > 0, difference);
        Assert.Equal(["BOARD", "SELECTED", "ACTIVITY"], scene.VisibleFrameNames());
        Assert.True(board == 3 && selected == beforeSelected && activity == TitleRow(before, "ACTIVITY"), difference);
        Assert.Equal(before[..2], lines[..2]); // Window border and header.
        Assert.Equal("│d decisions  F2 fields  Left/Right cell  Ctrl+C copy cell".PadRight(Width - 1) + "│", lines[2]);
        Assert.Equal(before[beforeBoard..(beforeSelected - 1)], lines[board..(selected - gainedRows - 1)]); // BOARD headings and rows.
        Assert.All(lines[(selected - gainedRows - 1)..(selected - 1)],
            line => Assert.Equal(before[beforeSelected - 2], line));
        Assert.Equal(before[(beforeSelected - 1)..^4], lines[(selected - 1)..^4]); // BOARD border, SELECTED and ACTIVITY.
        Assert.Equal(before[^4], lines[^4]); // Notice space.
        var hintWidth = ((IOwnerConsoleKeySurface)scene.View).HintWidth;
        var visibleHint = scene.View.HintText.PadRight(hintWidth)[..hintWidth];
        Assert.Equal("│" + visibleHint + before[^3][(1 + hintWidth)..], lines[^3]);
        Assert.Equal(before[^2..], lines[^2..]); // Command entry and bottom border.
    }

    private static int BoardChrome(OwnerConsoleFullScreenView view) =>
        3 + (view.BoardPane.Style.ShowHorizontalHeaderOverline ? 1 : 0) +
        (view.BoardPane.Style.ShowHorizontalHeaderUnderline ? 1 : 0);

    private static int TitleRow(string[] lines, string title) =>
        Array.FindIndex(lines, line => line.StartsWith($"│╭┤{title}", StringComparison.Ordinal));

    private static (string[] Frame, int BodyRows) Baseline()
    {
        var lines = File.ReadAllLines(Path.Combine(VerifiedRepositoryRoot.Find(),
            "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests", "OwnerConsole", BaselineFile));
        Assert.StartsWith($"size={Width}x{Height} state=three-goals-zero-decisions source=", lines[0]);
        Assert.Equal(Height + 1, lines.Length);
        return (lines[1..], int.Parse(lines[0].Split("boardBodyRows=")[1], System.Globalization.CultureInfo.InvariantCulture));
    }

    private static string DecisionSegment(OwnerConsoleFullScreenView view) =>
        Assert.Single(view.StatusText.Split(" | "), part => part.Contains("decisions:", StringComparison.Ordinal));

    private static OwnerConductEvent PastBoundEscalation(Scene scene) =>
        new(scene.Harness.Clock.GetUtcNow().AddMinutes(-42), "goal-escalation", FirstGoal, "reason=needs_a_rebase");

    private static string[] EscalationFrame(string filename)
    {
        var lines = File.ReadAllLines(Path.Combine(VerifiedRepositoryRoot.Find(),
            "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests", "OwnerConsole", filename));
        Assert.StartsWith($"size={Width}x{Height} state=three-goals-one-past-bound-escalation source=", lines[0]);
        Assert.Equal(Height + 1, lines.Length);
        return lines[1..];
    }

    private sealed class Scene : IDisposable
    {
        internal readonly IApplication App = Application.Create();
        internal readonly OwnerConsoleHarness Harness = new();
        internal readonly Notifier Bells = new();
        internal readonly Dialogs Dialog = new();
        private readonly CountingTail _tail = new();
        private readonly CountingQuestions _questions;
        private int _refreshes;
        internal OwnerConsoleScreenController Controller { get; }
        internal OwnerConsoleFullScreenView View { get; }

        internal Scene()
        {
            Harness.AddGoal(FirstGoal, "First review", AgentRole.Developer);
            Harness.AddGoal(SecondGoal, "Second review", AgentRole.Tester);
            Harness.AddGoal("33333333-third", "Third review", AgentRole.Reviewer);
            _questions = new(Harness.Questions);
            Controller = CreateController(Bells);
            View = new(App, Controller, () => { _refreshes++; return Task.CompletedTask; }, clock: Harness.Clock);
        }

        internal OwnerConsoleScreenController CreateController(Notifier notifier) =>
            OwnerConsoleControllerFactory.Create(_questions, Harness.Answers, Dialog, Harness.State, _tail,
                Harness.Conductor, Harness.DigestReport, Harness.Digest, Harness.Clock, notifier: notifier);

        internal void AddTwoDecisions()
        {
            Harness.Questions.Items.Add(new("first-question", FirstGoal, OwnerQuestionKind.HumanInput, "Ship first?", ProposedDefault: "ship"));
            Harness.Questions.Items.Add(new("second-question", SecondGoal, OwnerQuestionKind.HumanInput, "Retry second?"));
        }

        internal async Task<OwnerConsoleViewModel> RenderAsync(IReadOnlyList<OwnerConductEvent>? events = null,
            OwnerConsolePaneState? decisionsState = null)
        {
            var model = await new OwnerConsoleViewModelBuilder(Harness.State, _questions, Harness.Liveness, new Epics(), Harness.Clock)
                .BuildAsync(new(Harness.Clock.GetUtcNow(), null, events ?? [], 0));
            model = model with { DecisionsState = decisionsState };
            View.Render(model, refreshPreview: false);
            return model;
        }

        internal string[] VisibleFrameNames() => View.Window.SubViews.OfType<FrameView>().Where(frame => frame.Visible)
            .Select(frame => frame.Title.Split([' ', '·'])[0]).ToArray();

        internal async Task PressAsync(Key key)
        {
            await View.HandleKeyAsync(key);
            Assert.True(key.Handled);
        }

        internal async Task SettlePreviewAsync()
        {
            var load = View.PreviewLoad;
            var timers = App.TimedEvents;
            // Screen initializes the app without running its loop, so pump the queued preview apply.
            while (!load.IsCompleted && timers is not null)
            {
                var added = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void Wake(object? sender, EventArgs args) => added.TrySetResult();

                timers.Added += Wake;
                try
                {
                    timers.RunTimers();
                    if (!load.IsCompleted && timers.Timeouts.Count == 0)
                    {
                        await TestHangGuard.WaitAsync(Task.WhenAny(load, added.Task), "decisions view preview publication");
                    }
                }
                finally
                {
                    timers.Added -= Wake;
                }
            }
            await TestHangGuard.WaitAsync(load, "decisions view preview completion");
        }

        internal (int State, int Queue, int Questions, int Tail, int Refreshes, Task Preview) Reads() =>
            (Harness.State.Calls.Count, Harness.State.AcceptanceQueueReadCount, _questions.Reads, _tail.Reads, _refreshes, View.PreviewLoad);

        public void Dispose() { View.Dispose(); App.Dispose(); }
    }

    private sealed class Screen : IDisposable
    {
        private readonly IApplication _app;
        private readonly SessionToken _session;

        internal Screen(Scene scene)
        {
            _app = scene.App;
            OwnerConsoleFrameOutputInstaller.RequireFactoryMember(_app.GetType()).SetValue(_app, new ScreenFactory());
            // This screen never runs the GUI loop. Keep the preview pump's continuations
            // on the test runner's context so they can run before the next RunTimers call.
            var testContext = SynchronizationContext.Current;
            try
            {
                _app.Init();
                Assert.NotNull(_app.Driver);
                Assert.Equal(new Size(Width, Height), _app.Driver.Screen.Size);
                if (_app.Driver.AnsiStartupGate is { } startup)
                    foreach (var query in startup.PendingQueries.ToArray()) startup.MarkComplete(query);
                _session = _app.Begin(scene.View.Window) ?? throw new InvalidOperationException("The frame did not start.");
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(testContext);
            }
        }

        internal string[] Lines()
        {
            _app.LayoutAndDraw(forceRedraw: true);
            var cells = _app.Driver!.Contents!;
            return Enumerable.Range(0, Height).Select(y => string.Concat(Enumerable.Range(0, Width).Select(x =>
                string.IsNullOrEmpty(cells[y, x].Grapheme) ? " " : cells[y, x].Grapheme)).TrimEnd()).ToArray();
        }

        internal Attribute? AttributeAt(int row, int column) => _app.Driver!.Contents![row, column].Attribute;

        public void Dispose() => _app.End(_session);
    }

    private sealed class ScreenFactory() : AnsiComponentFactory(
        output: new OwnerConsoleFrameReproductionTests.RecordingOutput(Width, Height) { RecordOnly = true },
        sizeMonitor: new FixedSizeMonitor())
    {
        public override IInput<char> CreateInput() => new NoInput();
    }

    private sealed class NoInput : IInput<char>
    {
        public CancellationTokenSource? ExternalCancellationTokenSource { get; set; }
        public void Initialize(ConcurrentQueue<char> inputBuffer) { }
        public void Run(CancellationToken cancellationToken) => cancellationToken.WaitHandle.WaitOne();
        public void Dispose() { }
    }

    private sealed class FixedSizeMonitor : ISizeMonitor
    {
        public bool InitialSizeReceived => true;
        public int InitialCursorRow => 0;
        public event EventHandler<SizeChangedEventArgs>? SizeChanged { add { } remove { } }
        public void Initialize(IDriver? driver) => driver!.SetScreenSize(Width, Height);
        public bool Poll() => false;
    }

    private sealed class CountingQuestions(IOwnerQuestionSource source) : IOwnerQuestionSource
    {
        internal int Reads { get; private set; }
        public Task<IReadOnlyList<OwnerQuestion>> ListOpenAsync(CancellationToken token)
        {
            Reads++;
            return source.ListOpenAsync(token);
        }
    }

    private sealed class CountingTail : IGoalEventTail
    {
        internal int Reads { get; private set; }
        public IReadOnlyList<string> ReadLast(string goalId, int count)
        {
            Reads++;
            return ["recent event"];
        }
    }

    private sealed class Notifier : IOwnerConsoleNotifier
    {
        internal List<OwnerConsoleNotificationTier> Tiers { get; } = [];
        public void Notify(OwnerConsoleNotificationTier tier) => Tiers.Add(tier);
    }

    private sealed class Dialogs : IOwnerConsoleDialogs
    {
        internal List<(string Title, string Text)> Texts { get; } = [];
        internal List<(string Title, string Text)> Confirmations { get; } = [];

        public Task<bool> ConfirmAsync(string title, string text)
        {
            Confirmations.Add((title, text));
            return Task.FromResult(true);
        }
        public Task<string?> PromptTextAsync(string title, string text) => Task.FromResult<string?>("retry");
        public Task ShowTextAsync(string title, string text)
        {
            Texts.Add((title, text));
            return Task.CompletedTask;
        }
    }

    private sealed class Epics : IOwnerGoalEpicLookup
    {
        public Task<string> GetTitleAsync(string goalId, CancellationToken token) => Task.FromResult(string.Empty);
    }
}
