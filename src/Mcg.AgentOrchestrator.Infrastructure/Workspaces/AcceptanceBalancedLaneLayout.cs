namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record AcceptanceBalancedLaneLayout(int HistoryWindow, double DefaultClassSeconds,
    IReadOnlyList<AcceptanceBalancedLanePrediction> Lanes, string ResidualLaneName,
    IReadOnlyList<string> ResidualClasses, bool ResidualObserved = false)
{
    public int ResidualCount => ResidualClasses.Count;
    public string? HistoryReadFailure { get; init; }
    public string? HistoryWriteFailure { get; init; }
    public IReadOnlyList<AcceptanceBalancedLaneCommand> Commands { get; init; } = [];
}

internal sealed record AcceptanceBalancedLaneCommand(string Lane, int CommandLineCharacters, int Limit, bool UsesResponseFile);

internal sealed record AcceptanceBalancedLanePrediction(string Name, double PredictedSeconds,
    IReadOnlyList<string> Members)
{
    public double PredictedWallSeconds { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AcceptanceBalancedLaneUnit>? Units { get; init; }
}

internal sealed record AcceptanceBalancedLaneUnit(string Name, string Kind, IReadOnlyList<string> Members,
    double PredictedSeconds, double PredictedWallSeconds);

internal sealed record AcceptanceBalancedLaneExpansion(IReadOnlyList<AcceptanceTestLane> Lanes,
    AcceptanceBalancedLaneLayout? Layout)
{
    internal IReadOnlyDictionary<string, double>? ClassMedians { get; init; }
}
