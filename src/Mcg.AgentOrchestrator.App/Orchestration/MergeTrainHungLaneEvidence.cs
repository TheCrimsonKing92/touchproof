using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MergeTrainHungLaneEvidence
{
    internal const int MaxStdoutTailBytes = AcceptanceHungLaneSnapshot.MaxStdoutTailBytes;
    private const int Version = 1;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter<StopKind>(JsonNamingPolicy.KebabCaseLower),
            new JsonStringEnumConverter<TestUnavailable>(JsonNamingPolicy.KebabCaseLower) }
    };

    internal enum StopKind { Silence, Timeout }
    internal enum TestUnavailable { StackCaptureUnavailable, StackCaptureNoTest }
    internal sealed record Stop(StopKind Kind, double? SilenceSeconds, double? LimitSeconds, string? MeasurementUnavailableReason);
    internal sealed record TestIdentity(IReadOnlyList<string>? Tests, TestUnavailable? UnavailableReason, string? Detail = null);
    internal sealed record Record(int Version, string? Lane = null, string? InvocationId = null, Stop? Stop = null,
        string? StdoutTail = null, string? StdoutUnavailableReason = null, AcceptanceHungLaneSnapshot.Heartbeat? Heartbeat = null,
        string? HeartbeatUnavailableReason = null, TestIdentity? TestIdentity = null, string? RetentionUnavailableReason = null);

    internal static Record Build(AcceptanceHungLaneSnapshot snapshot)
    {
        var silence = snapshot.SilenceLimit is not null;
        var limit = silence ? snapshot.SilenceLimit : snapshot.Timeout;
        var stop = new Stop(silence ? StopKind.Silence : StopKind.Timeout, snapshot.Silence?.TotalSeconds, limit?.TotalSeconds,
            silence && snapshot.Silence is null ? "silence-measurement-unavailable" :
            limit is null ? "stop-limit-unavailable" : null);
        var testIdentity = snapshot.Tests.Length > 0
            ? new TestIdentity(snapshot.Tests, null)
            : snapshot.StackCaptureUnavailableReason is { } reason
                ? new TestIdentity(null, TestUnavailable.StackCaptureUnavailable, reason)
                : new TestIdentity(null, TestUnavailable.StackCaptureNoTest);
        return new Record(Version, snapshot.Lane, snapshot.InvocationId, stop, snapshot.StdoutTail,
            snapshot.StdoutUnavailableReason, snapshot.LastHeartbeat, snapshot.HeartbeatUnavailableReason, testIdentity);
    }

    internal static string Serialize(Record record) => JsonSerializer.Serialize(record, JsonOptions);

    internal static IReadOnlyList<string> Collect(string resultsPrefix)
    {
        string[] sources;
        try
        {
            sources = Directory.GetFiles(resultsPrefix, AcceptanceHungLaneSnapshot.SourcePattern);
        }
        catch (DirectoryNotFoundException)
        {
            return []; // Invocations only create the directory when they have evidence to publish.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [Serialize(new Record(Version, RetentionUnavailableReason: "snapshot-list-unavailable"))];
        }
        return sources.Order(StringComparer.Ordinal).Select(ReadSource).Select(Serialize).ToArray();

        static Record ReadSource(string path)
        {
            try
            {
                using var stream = File.OpenRead(path);
                if (JsonSerializer.Deserialize<AcceptanceHungLaneSnapshot>(stream) is
                    { Lane.Length: > 0, InvocationId.Length: > 0, Tests: not null } snapshot)
                    return Build(snapshot);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Preserve the presence of the stopped invocation even if its snapshot is unreadable.
            }
            return new Record(Version, InvocationId: Path.GetFileNameWithoutExtension(path),
                RetentionUnavailableReason: "snapshot-unavailable");
        }
    }

    internal static bool AddReferences(MergeTrainReceipt receipt, Dictionary<string, string> evidence)
    {
        var artifacts = receipt.GateEvidenceArtifacts.Where(artifact => artifact.Kind == MergeTrainReceipt.HungLaneArtifactKind)
            .OrderBy(artifact => artifact.Path, StringComparer.Ordinal).ToArray();
        if (artifacts.Length == 0) return false;

        evidence["hung-lane.count"] = artifacts.Length.ToString(CultureInfo.InvariantCulture);
        for (var index = 0; index < artifacts.Length; index++)
        {
            var artifact = artifacts[index];
            var key = "hung-lane." + index.ToString(CultureInfo.InvariantCulture);
            evidence[key + ".path"] = artifact.Path;
            var record = ReadBoundRecord(artifact);
            if (record?.TestIdentity?.Tests is { Count: > 0 } tests)
                evidence[key + ".tests"] = JsonSerializer.Serialize(tests);
            else
                evidence[key + ".unavailable"] = record?.RetentionUnavailableReason ?? (record?.TestIdentity?.UnavailableReason switch
                {
                    TestUnavailable.StackCaptureUnavailable => "stack-capture-unavailable",
                    TestUnavailable.StackCaptureNoTest => "stack-capture-no-test",
                    _ => "artifact-unavailable"
                });
        }
        return true;
    }

    private static Record? ReadBoundRecord(AcceptanceCohortEvidenceArtifact artifact)
    {
        try
        {
            if (!Path.IsPathFullyQualified(artifact.Path)) return null;
            using var stream = File.OpenRead(artifact.Path);
            if (stream.Length != artifact.Length ||
                Convert.ToHexStringLower(SHA256.HashData(stream)) != artifact.Sha256)
                return null;

            stream.Position = 0;
            return JsonSerializer.Deserialize<Record>(stream, JsonOptions) is { Version: Version } record ? record : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
