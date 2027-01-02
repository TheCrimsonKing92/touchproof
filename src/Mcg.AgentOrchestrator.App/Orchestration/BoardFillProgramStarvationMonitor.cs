namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class BoardFillProgramStarvationMonitor
{
    internal static readonly TimeSpan StarvationThreshold = TimeSpan.FromHours(48);
    internal sealed record ProgramInput(string EpicId, int LiveGoals, bool HasReadyItems,
        string? OldestItemId, DateTimeOffset? OldestCreatedAt);
    internal sealed record Transition(string Detail, string EventId);

    private readonly Dictionary<string, string> _episodes = new(StringComparer.Ordinal);

    internal IReadOnlyList<Transition> Observe(IReadOnlyList<ProgramInput>? programs, DateTimeOffset now)
    {
        // An unavailable portfolio cannot establish recovery or removal.
        if (programs is null) return [];
        var transitions = new List<Transition>();
        var current = programs.Select(program => program.EpicId).ToHashSet(StringComparer.Ordinal);
        foreach (var removed in _episodes.Keys.Except(current, StringComparer.Ordinal).ToArray())
            _episodes.Remove(removed);

        foreach (var program in programs)
        {
            var epic = program.EpicId;
            if (program.LiveGoals > 0 || !program.HasReadyItems)
            {
                if (_episodes.Remove(epic, out var episode))
                    transitions.Add(new($"BOARD_FILL_PROGRAM_COVERED epic={Short(epic)}",
                        $"board-fill-program-covered-{epic}-{episode}"));
                continue;
            }

            if (_episodes.ContainsKey(epic) || program.OldestCreatedAt is not { } created ||
                program.OldestItemId is not { } item || now - created <= StarvationThreshold)
                continue;

            var token = Guid.NewGuid().ToString("N");
            _episodes.Add(epic, token);
            var detail = FormattableString.Invariant(
                $"BOARD_FILL_PROGRAM_STARVED epic={Short(epic)} backlog={Short(item)} oldest-open={(now - created).Days}d live-goals=0");
            transitions.Add(new(detail, $"board-fill-program-starved-{epic}-{token}"));
        }
        return transitions;
    }

    private static string Short(string id) => id[..Math.Min(8, id.Length)];
}
