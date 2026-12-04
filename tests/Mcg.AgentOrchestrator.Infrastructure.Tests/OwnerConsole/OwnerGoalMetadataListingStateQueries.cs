using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

internal sealed class OwnerGoalMetadataListingStateQueries : IOrchestratorStateQueries
{
    private readonly OwnerConsoleHarness _harness = new(new OwnerConsoleTestClock());

    // A unique absent path keeps the console's optional side-store reads empty.
    internal string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), $"owner-metadata-{Guid.NewGuid():N}");
    internal TimeProvider Clock => _harness.Clock;
    private readonly List<GoalSummary> _rows = [];
    internal Func<IReadOnlyList<GoalSummary>, Task<IReadOnlyList<GoalSummary>>>? OnList { get; set; }
    internal int MetadataCalls { get; private set; }
    internal int BoardRowCalls { get; private set; }

    internal OwnerConsoleSession Session(OwnerConsoleHarness.FakeOutput output, bool useReadModel,
        OwnerGoalMetadataListing? listing = null) =>
        new(this, useReadModel ? new OwnerQuestionReadModel(this, DirectoryPath) : _harness.Questions,
            _harness.Answers, _harness.Liveness, _harness.Digest, _harness.Tail, output, Clock,
            createMetadataListing: () => listing ?? new OwnerGoalMetadataListing(this));

    internal OwnerQuestionResolutionReader ResolutionReader() =>
        new(this, _harness.Tail, DirectoryPath, DirectoryPath, Clock);

    internal Goal AddActiveGoal(int index)
    {
        var goal = _harness.AddGoal(GoalIdentifier(index), $"Active goal {index}", AgentRole.Planner);
        _rows.Add(new(goal.Id.Value, goal.Status.ToString(), goal.Objective, UpdatedAt(index)));
        return goal;
    }

    internal void AddTerminalGoal(int index, GoalStatus status, string? promotionProvenance = null)
    {
        var id = GoalIdentifier(index);
        var fact = promotionProvenance is null ? null : new GoalPromotionFact(id,
            new string('a', 40), new string('b', 40), new string('c', 40),
            Clock.GetUtcNow().AddMinutes(-index), promotionProvenance);
        _rows.Add(new(id, status.ToString(), $"Historical goal {index}", UpdatedAt(index), PromotionFact: fact));
    }

    internal void SetParked(GoalId id, bool parked)
    {
        var goal = parked ? _harness.Kernel.ParkGoal(id, "Hold this goal") : _harness.Kernel.UnparkGoal(id, "Resume this goal");
        var index = _rows.FindIndex(row => row.Id == id.Value);
        _rows[index] = _rows[index] with { Status = goal.Status.ToString() };
    }

    internal OwnerConsoleActivityItem DismissQuestion(Goal goal, string question)
    {
        var request = _harness.Kernel.RequestHumanInput(goal.Id, goal.Tasks[0].Id, question, isDismissible: true);
        _harness.Kernel.DismissHumanInput(request.Id);
        return new(request.AnsweredAt!.Value, "owner-question-resolved", "decision", goal.Id.Value[..8], question,
            OwnerQuestionId: request.Id.Value, Question: question);
    }

    private static string GoalIdentifier(int index) => $"{index:x8}".PadRight(32, '0');
    private string UpdatedAt(int index) => Clock.GetUtcNow().AddMinutes(-index).ToString("O");

    public Task<IReadOnlyList<GoalSummary>> ListGoalMetadataAsync(CancellationToken token = default)
    {
        MetadataCalls++;
        IReadOnlyList<GoalSummary> rows = _rows.ToArray();
        return OnList?.Invoke(rows) ?? Task.FromResult(rows);
    }

    public Task<IReadOnlyList<GoalSummary>> ListGoalBoardRowsAsync(GoalBoardRowQuery query, CancellationToken token = default)
    {
        BoardRowCalls++;
        return Task.FromResult<IReadOnlyList<GoalSummary>>(_rows.ToArray());
    }

    public Task<AgentOrchestratorKernel> LoadGoalsAsync(IReadOnlyCollection<GoalId> ids, CancellationToken token = default) =>
        _harness.State.LoadGoalsAsync(ids, token);

    public Task<IReadOnlyList<HumanInputRequestSnapshot>> ListOpenHumanInputRequestsAsync(CancellationToken token = default) =>
        _harness.State.ListOpenHumanInputRequestsAsync(token);

    public Task<IReadOnlyList<TerminalOwnerQuestionHold>> ListTerminalOwnerQuestionHoldsAsync(
        IReadOnlyCollection<GoalId> ids, CancellationToken token = default) =>
        _harness.State.ListTerminalOwnerQuestionHoldsAsync(ids, token);
}
