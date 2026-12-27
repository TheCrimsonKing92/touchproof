using System.Text.Json;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

internal static class MergeTrainFocusedRecheckPaths
{
    internal static readonly string[] Paths = ["src/Mcg.AgentOrchestrator.Infrastructure/First.cs",
        "src/Mcg.AgentOrchestrator.Infrastructure/Second.cs",
        "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/CulpritTests.cs"];
    internal const string SharedPath = "src/Mcg.AgentOrchestrator.Infrastructure/Shared.cs";
}
