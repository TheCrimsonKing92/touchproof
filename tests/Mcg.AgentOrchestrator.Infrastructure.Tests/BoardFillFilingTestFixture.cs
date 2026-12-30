using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each fixture owns its draft, store and event log; all mutation seams are fakes.
internal sealed class BoardFillFilingTestFixture : IDisposable
{
    internal BoardFillAssessmentTestFixture Drafts { get; } = new();
    internal ConductorAutonomyPolicy Policy { get; set; } = ConductorAutonomyPolicy.Permissive with
        { BoardFillMode = ConductorBoardFillMode.File, BoardFillMaxDraftsPerDay = 1 };
    internal BoardFillGoalBoard Board { get; set; } = new(0, new HashSet<string>());
    internal string? Head { get; set; } = BoardFillAssessmentTestFixture.Head;
    internal Func<string, string, IReadOnlyList<string>?> ChangedPaths { get; set; } = (_, _) => null;
    internal Action? BeforeHead { get; set; }
    internal Action? BeforeBoard { get; set; }
    internal IntakeFake Intake { get; } = new();
    internal Func<IReadOnlyList<Mcg.AgentOrchestrator.Infrastructure.BacklogItem>, IReadOnlySet<string>> EpicMembership { get; set; } =
        items => items.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
    internal Func<BacklogItem, BacklogReadiness> Readiness { get; set; } = BoardFillAssessmentTestFixture.Ready;
    internal int ReadinessCalls { get; private set; }
    internal ConductorBoardFillHost Host { get; }
    internal BoardFillFilingTestFixture()
    {
        Intake.CheckCommit = expected => ConductorBoardFillHost.CheckBoardFillCommit(expected, [Drafts.Item], _ => Readiness);
        Host = new(Drafts.Store, (_, _) => throw new InvalidOperationException("No drafting expected."),
            () => [Drafts.Item], (_, _) => BoardFillAssessmentTestFixture.Ready, () => Policy,
            new(Drafts.EventPath, utcNow: () => Drafts.Clock.UtcNow), items => EpicMembership(items), () => Drafts.Clock.UtcNow,
            filing: new(Intake, () => { BeforeBoard?.Invoke(); return Board; }, () => { BeforeHead?.Invoke(); return Head; },
                (from, to) => ChangedPaths(from, to), _ => item =>
                {
                    ReadinessCalls++;
                    return Readiness(item);
                }));
    }

    internal void AddPrerequisite(string landingState)
    {
        var prerequisite = BoardFillReadyItems.Item('b');
        var owner = new AgentOrchestratorKernel().CreateGoal("Prerequisite owner");
        Drafts.Item = Drafts.Item with
        {
            Dependencies = [new(Drafts.Item.Id, prerequisite.Id, BacklogDependencyTargetKind.Backlog, Drafts.Clock.UtcNow)]
        };
        Readiness = item => BacklogDependencyReadiness.Evaluate(item, _ => null,
            id => id == prerequisite.Id ? prerequisite : null,
            id => new(id == prerequisite.Id ? owner : null), _ => landingState);
    }

    internal BoardFillDraftRound Assessed(bool fileable = true, BoardFillScopeProposal? scope = null,
        DateTimeOffset? at = null, BoardFillPremiseVerification? verification = null)
    {
        var round = Drafts.Finished(at);
        Drafts.Store.Assess(round.Id, new(verification ?? BoardFillAssessmentTestFixture.Verified,
            BoardFillPreflightChecks.Run(BoardFillAssessmentTestFixture.Brief), scope ?? BoardFillAssessmentTestFixture.NoDepends,
            fileable, fileable ? [] : ["changed"]));
        return Drafts.Store.ReadAll().Single(row => row.Id == round.Id);
    }

    internal string[] FilingEvents() => !System.IO.File.Exists(Drafts.EventPath) ? [] :
        System.IO.File.ReadAllLines(Drafts.EventPath).Where(line =>
        {
            using var json = JsonDocument.Parse(line);
            return json.RootElement.GetProperty("eventKind").GetString() == "board-fill-filed";
        }).ToArray();

    internal sealed class IntakeFake : IBoardFillGoalIntake
    {
        internal Action? BeforeCommit { get; set; }
        internal Func<BoardFillItemPrecondition, string?>? CheckCommit { get; set; }
        internal Dictionary<string, (string State, string Code)> Receipts { get; } = new();
        internal List<BoardFillIntakeRequest> Requests { get; } = [];
        internal List<(string Goal, string Dependency)> Dependencies { get; } = [];
        internal Dictionary<string, string> Goals { get; } = new();
        internal Func<BoardFillIntakeRequest, BoardFillIntakeResult>? Filing { get; set; }
        internal Func<string, BoardFillIntakeResult>? Dependency { get; set; }
        public string? FindCreatedGoal(string requestKey) => Goals.GetValueOrDefault(requestKey);
        public BoardFillIntakeResult File(BoardFillIntakeRequest request, CancellationToken token)
        {
            Requests.Add(request);
            if (Filing is not null) return Filing(request);
            if (BeforeCommit is not null && !Goals.ContainsKey(request.RequestKey))
            {
                BeforeCommit();
                if (CheckCommit!(request.CommitPrecondition!) is { } reason)
                {
                    Receipts[request.RequestKey] = (GoalIntakeRequestStates.Failed, BoardFillCommitFailure.Code(reason));
                    return new("failed", null, "", reason, 1, reason);
                }
            }
            var replay = Goals.TryGetValue(request.RequestKey, out var goal);
            goal ??= "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            Goals[request.RequestKey] = goal;
            return new(replay ? "replayed" : "filed", goal, "intake stdout", "intake stderr", 0);
        }
        public BoardFillIntakeResult Depend(string goalId, string dependencyGoalId, CancellationToken token)
        {
            Dependencies.Add((goalId, dependencyGoalId));
            return Dependency?.Invoke(dependencyGoalId) ?? new("applied", goalId, "dependency stdout", "", 0);
        }
    }

    public void Dispose() { Host.Stop(); Drafts.Dispose(); }
}
