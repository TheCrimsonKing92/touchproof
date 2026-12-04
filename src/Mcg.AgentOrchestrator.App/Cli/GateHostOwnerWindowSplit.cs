using System.Text.Json.Serialization;

namespace Mcg.AgentOrchestrator.App.Cli;

internal sealed record GateHostOwnerWindowSplit(string Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? SampleCount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, Dictionary<string, GateHostOwnerCell>>? Owners = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, string?>? Largest = null);
