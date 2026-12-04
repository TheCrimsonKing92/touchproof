using System.Text.Json.Serialization;

namespace Mcg.AgentOrchestrator.App.Cli;

internal sealed record GateHostOwnerCell(string Status, string Source,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? Peak = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? P95 = null);
