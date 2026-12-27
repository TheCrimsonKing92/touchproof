using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.App.Orchestration.PreTesterReverseDependencyObservation;

internal static class PreTesterResolverCorpusFiles
{
    internal static string CorpusPath(string root, Guid id) => Path.Combine(root, $"{id:D}.jsonl");

    internal static Seal Receipt(string path) =>
        JsonSerializer.Deserialize<Seal>(File.ReadAllText(path + ".receipt.json"))!;
}
