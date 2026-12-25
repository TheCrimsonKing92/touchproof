using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal sealed class ConductEventFileSource(string path, TimeProvider clock) : IConductEventSource
{
    private long _position = File.Exists(path) ? new FileInfo(path).Length : 0;
    private DateTime? _creationUtc = File.Exists(path) ? File.GetCreationTimeUtc(path) : null;
    private readonly Queue<OwnerConductEvent> _available = new();
    private byte[] _partial = [];

    public DateTimeOffset? LastActivity { get; private set; } = ReadLastTimestamp(path);

    public async ValueTask<OwnerConductEvent> ReadAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_available.Count > 0) return _available.Dequeue();
            ReadAvailable();
            if (_available.Count > 0) return _available.Dequeue();
            await Task.Delay(TimeSpan.FromMilliseconds(200), clock, cancellationToken);
        }
    }

    private void ReadAvailable()
    {
        if (!File.Exists(path)) { _position = 0; _creationUtc = null; _partial = []; return; }
        FileStream stream;
        try { stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (FileNotFoundException) { _position = 0; _partial = []; return; }
        using (stream)
        {
        var creationUtc = File.GetCreationTimeUtc(path);
        if (_creationUtc != creationUtc) { _position = 0; _partial = []; _creationUtc = creationUtc; }
        if (stream.Length < _position) { _position = 0; _partial = []; }
        if (stream.Length == _position) return;
        stream.Position = _position;
        using var data = new MemoryStream();
        stream.CopyTo(data);
        _position = stream.Position;
        var bytes = new byte[_partial.Length + data.Length];
        _partial.CopyTo(bytes, 0);
        data.ToArray().CopyTo(bytes, _partial.Length);
        var start = 0;
        for (var index = 0; index < bytes.Length; index++)
        {
            if (bytes[index] != (byte)'\n') continue;
            var line = Encoding.UTF8.GetString(bytes, start, index - start).TrimEnd('\r');
            if (TryParse(line, out var item))
            { _available.Enqueue(item!); LastActivity = item!.Timestamp; }
            start = index + 1;
        }
        _partial = bytes[start..];
        }
    }

    internal static bool TryParse(string line, out OwnerConductEvent? item)
    {
        item = null;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            item = new OwnerConductEvent(
                root.GetProperty("timestamp").GetDateTimeOffset(),
                root.GetProperty("eventKind").GetString() ?? string.Empty,
                root.TryGetProperty("goalId", out var goalId) ? goalId.GetString() : null,
                root.TryGetProperty("detail", out var detail) ? detail.GetString() ?? string.Empty : string.Empty,
                GoalProgress: ReadGoalProgress(root),
                DecisionContext: ReadDecisionContext(root));
            return true;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        { return false; }
    }

    private static DecisionEventContext? ReadDecisionContext(JsonElement root)
    {
        if (!root.TryGetProperty("decisionContext", out var value) || value.ValueKind != JsonValueKind.Object) return null;
        try
        {
            var context = value.Deserialize<DecisionEventContext>(JsonSerializerOptions.Web);
            if (context is null || string.IsNullOrWhiteSpace(context.WaitingParty) || context.Evidence is null ||
                context.Evidence.Any(entry => entry is null || string.IsNullOrWhiteSpace(entry.Name) || entry.Value is null))
                return null;
            return context;
        }
        catch (JsonException) { return null; }
    }

    private static GoalProgressEventFields? ReadGoalProgress(JsonElement root)
    {
        if (!root.TryGetProperty("goalProgress", out var value) || value.ValueKind != JsonValueKind.Object) return null;
        try
        {
            var fields = value.Deserialize<GoalProgressEventFields>(JsonSerializerOptions.Web);
            if (fields is null || (fields.GoalId is null && fields.Result is null && fields.State is null &&
                fields.Slot is null && fields.Reason is null && fields.Decision is null && fields.Failure is null &&
                fields.WaitsOn is null)) return null;
            if (fields.Failure is { } failure && (failure.Evidence is null || failure.Evidence.Any(entry => entry is null))) return null;
            if (fields.Decision is { } decision && (decision.Facts is null || decision.Facts.Any(fact => fact is null))) return null;
            return fields;
        }
        catch (JsonException) { return null; } // An optional payload must never discard the original event.
    }

    private static DateTimeOffset? ReadLastTimestamp(string file)
    {
        if (!File.Exists(file)) return null;
        DateTimeOffset? latest = null;
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
            if (TryParse(line, out var item)) latest = item!.Timestamp;
        return latest;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class ConductorLeaseLiveness(string orchestratorDirectory) : IConductorLiveness
{
    public ConductorLiveness IsRunning() => ConductorLoopLease.ProbeLiveness(orchestratorDirectory);
}
