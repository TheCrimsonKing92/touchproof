using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class DriverUsageIntentHandler(SqliteDriverUsageStore store, Func<IReadOnlyCollection<string>, IReadOnlySet<string>> findWorkers)
{
    internal bool Apply(AgentOrchestratorKernel kernel, OperatorIntentRecord intent, out string summary)
    {
        if (intent.GoalId != OperatorIntentScopes.Workspace) throw new InvalidOperationException("Driver usage requires a workspace intent.");
        if (intent.Verb == OperatorIntentVerbs.DriverSessionRegister)
        {
            var association = ReadPayload<DriverSessionAssociation>(intent);
            if (!association.IsValid || association.DriverSessionId != intent.DriverSessionId)
                throw new InvalidOperationException("Invalid driver-session association.");
            RejectWorker(kernel, association.SourceSessionId);
            var registered = store.Register(intent.Id, association);
            summary = $"association={intent.Id}";
            return !registered;
        }

        if (intent.Verb != OperatorIntentVerbs.DriverUsageRecord) throw new InvalidOperationException("Unknown driver usage intent.");
        var payload = ReadPayload<DriverUsageRecordOperatorIntentPayload>(intent);
        if (string.IsNullOrWhiteSpace(payload.AssociationId) || store.FindAssociation(payload.AssociationId) is not { } registeredSession)
            throw new InvalidOperationException("Unknown driver-session association.");
        RejectWorker(kernel, registeredSession.SourceSessionId);
        var collection = ReadSource(registeredSession);
        var collected = store.RecordCollection(payload.AssociationId, intent.Id, collection);
        summary = $"association={payload.AssociationId} observations={collection.Observations.Count} limitations={collection.Limitations.Count}";
        return !collected;
    }

    private void RejectWorker(AgentOrchestratorKernel kernel, string sessionId)
    {
        if (kernel.Goals.SelectMany(goal => goal.Tasks).SelectMany(task => task.DispatchHistory)
            .Any(dispatch => string.Equals(dispatch.ProviderSessionId, sessionId, StringComparison.OrdinalIgnoreCase)) ||
            findWorkers([sessionId]).Contains(sessionId))
            throw new InvalidOperationException("Source session belongs to a recorded worker dispatch.");
    }

    private static T ReadPayload<T>(OperatorIntentRecord intent) => JsonSerializer.Deserialize<T>(intent.PayloadJson, OperatorIntentJson.Options) ??
        throw new InvalidOperationException("Driver usage intent requires a payload.");

    internal static DriverUsageCollection ReadSource(DriverSessionAssociation association)
    {
        try
        {
            return association.Surface == DriverSurface.ClaudeCode
                ? ClaudeCodeDriverTranscriptReader.Read(association) : CodexSessionRolloutReader.Read(association);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new([], [ex is FileNotFoundException or DirectoryNotFoundException ? "source file unavailable" : "source file unreadable"]);
        }
    }

    internal static IReadOnlySet<string> FindWorkers(string statePath, IReadOnlyCollection<string> sessions) =>
        File.Exists(statePath) ? SqliteOrchestratorStateRepository.OpenReadOnly(statePath)
            .FindWorkerProviderSessionsAsync(sessions).GetAwaiter().GetResult() : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
}
