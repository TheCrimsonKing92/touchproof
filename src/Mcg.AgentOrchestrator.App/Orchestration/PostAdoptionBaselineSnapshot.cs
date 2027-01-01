using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using GoalDecision = Mcg.AgentOrchestrator.App.Orchestration.PostAdoptionRegressionEvaluator.GoalDecision;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class PostAdoptionBaselineSnapshot
{
    internal const string FileName = "post-adoption-baseline.json";
    internal sealed record Document(int Version, string BuildCommit, DateTimeOffset TickAt, GoalDecision[] Goals);

    private static readonly JsonSerializerOptions Options = new()
    {
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false
    };

    private static bool Valid(Document? document)
    {
        if (document is not { Version: 1, Goals: not null } || document.TickAt == default ||
            !HomeBuildAdoptionDetector.IsCommit(document.BuildCommit))
            return false;

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var goal in document.Goals)
        {
            if (goal is null || string.IsNullOrWhiteSpace(goal.GoalId) || !ids.Add(goal.GoalId) ||
                goal.EligibleBeforeAdoption != (goal.Decision is null))
                return false;
            if (goal.Decision is { } held &&
                (held.Action != "Hold" || string.IsNullOrWhiteSpace(held.Stage) ||
                 held.DiscriminatingEvidence is null || string.IsNullOrWhiteSpace(held.Reason) ||
                 held.Facts is null || held.Facts.Any(f => f?.Name is null || f.Value is null)))
                return false;
        }
        return true;
    }

    internal static Document? Read(string directory)
    {
        try
        {
            using var stream = new FileStream(Path.Combine(directory, FileName), FileMode.Open,
                FileAccess.Read, FileShare.Read | FileShare.Delete);
            var document = JsonSerializer.Deserialize<Document>(stream, Options);
            return Valid(document) ? document : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    internal static bool TryWrite(string directory, Document document)
    {
        var path = Path.Combine(directory, FileName);
        try
        {
            if (!Valid(document)) throw new InvalidDataException();
            AtomicFile.Write(path, stream => JsonSerializer.Serialize(stream, document, Options));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or NotSupportedException)
        {
            Console.Error.WriteLine($"POST_ADOPTION_BASELINE_WRITE_FAILED reason={ex.GetType().Name}");
            return false;
        }
    }

    // The next landing batch closes the previous tick, even for a driver without an active guard.
    internal sealed class Collector(string directory, PostAdoptionRegressionGuard.RunningBuild? initial,
        Func<DateTimeOffset, PostAdoptionRegressionGuard.RunningBuild?> refresh, Action<PostAdoptionRegressionGuard.RunningBuild?> activate,
        PostAdoptionRegressionGuard guard) : IPostAdoptionRegressionTickObserver
    {
        private readonly Dictionary<string, GoalDecision> _goals = new(StringComparer.Ordinal);
        private PostAdoptionRegressionGuard.RunningBuild? _build = initial;
        private int? _pendingTick;
        private int _completedTicks;
        private DateTimeOffset _tickAt;

        public void ObserveGoalResult(int tick, DateTimeOffset now, string goalId, PolicyDecisionRecord? decision,
            bool gateRunning, bool gateSlotFree, int verifiedGoalCount)
        {
            lock (_goals)
            {
                if (tick < _pendingTick) return;
                if (_pendingTick != tick)
                {
                    var current = refresh(now);
                    if (current != _build)
                    {
                        // Discard the prior batch on either side of a handoff, including guard evidence.
                        activate(current);
                        _build = current;
                        _completedTicks = 0;
                        _pendingTick = null;
                        _goals.Clear();
                    }
                }
                if (_build is not { } build) return;
                var (commit, adoptedAt) = build;
                guard.ObserveGoalResult(tick, now, goalId, decision, gateRunning, gateSlotFree, verifiedGoalCount);
                if (_pendingTick is int prior && tick > prior)
                {
                    _completedTicks += tick - prior;
                    var window = PostAdoptionRegressionGuard.AdoptionWindow;
                    if (adoptedAt is null || _completedTicks > window.MaxTicks || now - adoptedAt > window.MaxElapsed)
                    {
                        // A gap means the most recent completed tick had no observations.
                        var gap = tick - prior > 1;
                        TryWrite(directory, new(1, commit, gap ? now : _tickAt, gap ? [] : _goals.Values.ToArray()));
                    }
                    _goals.Clear();
                }
                _pendingTick = tick;
                _tickAt = now;
                _goals[goalId] = new(goalId, decision is null, decision);
            }
        }
    }
}
