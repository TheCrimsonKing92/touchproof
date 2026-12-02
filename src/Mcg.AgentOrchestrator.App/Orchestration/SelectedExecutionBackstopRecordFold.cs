namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record SelectedExecutionBackstopRecord(string Kind, SelectedExecutionBackstopLanding? Landing = null,
    DateTimeOffset? RecordedAt = null, SelectedExecutionBackstopMissRecord? OpenMiss = null)
{
    internal const string LandingKind = "landing";
    internal const string OpenMissSetKind = "open-miss-set";
    internal const string OpenMissClearedKind = "open-miss-cleared";
    internal const string LegacyRequestClearedKind = "legacy-request-cleared";
}

internal static class SelectedExecutionBackstopRecordFold
{
    internal const int MaxRetainedLandings = 200;

    internal static SelectedExecutionBackstopState Apply(SelectedExecutionBackstopState state,
        SelectedExecutionBackstopRecord record) => record switch
    {
        { Kind: SelectedExecutionBackstopRecord.LandingKind, Landing: { } landing, RecordedAt: { } at, OpenMiss: null }
            when landing.Ordinal > 0 && !string.IsNullOrEmpty(landing.GoalId) &&
                !string.IsNullOrEmpty(landing.Commit) && landing.SkippedClasses is not null =>
            AppendLanding(state, landing, at),
        { Kind: SelectedExecutionBackstopRecord.OpenMissSetKind, OpenMiss: { } miss, Landing: null, RecordedAt: null }
            when !string.IsNullOrEmpty(miss.Id) && miss.CoveredFromCommit is not null && miss.CoveredToCommit is not null &&
                miss.GoalIds is not null && miss.FailingTests is not null && miss.FailedChecks is not null =>
            state with { OpenMiss = miss },
        { Kind: SelectedExecutionBackstopRecord.OpenMissClearedKind, Landing: null, RecordedAt: null, OpenMiss: null } =>
            state with { OpenMiss = null },
        { Kind: SelectedExecutionBackstopRecord.LegacyRequestClearedKind, Landing: null, RecordedAt: null, OpenMiss: null } =>
            state with { Request = null },
        _ => throw new InvalidDataException(SelectedExecutionBackstopStore.UnreadableStateMessage)
    };

    private static SelectedExecutionBackstopState AppendLanding(SelectedExecutionBackstopState state,
        SelectedExecutionBackstopLanding landing, DateTimeOffset recordedAt)
    {
        var retained = state.RangeLandings.Append(landing).TakeLast(MaxRetainedLandings).ToArray();
        var retainedOrdinals = retained.Select(value => value.Ordinal).ToHashSet();
        return state with
        {
            LastLandingOrdinal = landing.Ordinal,
            Landings = retained,
            LandingInstants = state.RecordedLandingInstants.Append(new(landing.Ordinal, recordedAt))
                .Where(instant => retainedOrdinals.Contains(instant.Ordinal)).ToArray()
        };
    }
}
