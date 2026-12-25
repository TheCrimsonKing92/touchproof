using System.Text.Json.Serialization;

namespace Mcg.AgentOrchestrator.Infrastructure;

public sealed record ExperimentHostPrecondition(string Metric, string Statistic, string Arm, string Op,
    [property: JsonRequired] double Threshold);
