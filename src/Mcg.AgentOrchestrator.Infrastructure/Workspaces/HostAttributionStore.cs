using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class HostAttributionStore(string path, Action<string, Action<Stream>>? trimWrite = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new HostAttributionCounterConverter(), new HostAttributionTimestampConverter() }
    };
    private static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    internal const int MaxRetainedSamples = 7 * 24 * 60 * 12;
    private DateTimeOffset _nextTrim;

    internal static string Beside(string gateStorePath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(gateStorePath))!, "attribution-samples.jsonl");

    internal void Append(HostAttributionSample sample)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        SharedJsonlFile.AppendLines(path, [JsonSerializer.Serialize(sample, JsonOptions)]);
        if (sample.ObservedAt < _nextTrim)
            return;

        _nextTrim = sample.ObservedAt + TimeSpan.FromHours(1);
        Trim(sample.ObservedAt - Retention);
    }

    internal static IEnumerable<HostAttributionSample> Read(string path)
    {
        foreach (var line in SharedJsonlFile.ReadLines(path))
            if (Parse(line) is { } sample)
                yield return sample;
    }

    internal static HostAttributionSample? Parse(string line)
    {
        try
        {
            var sample = JsonSerializer.Deserialize<HostAttributionSample>(line, JsonOptions);
            return sample is { Kind: "attribution", Version: 1, ConductorPid: > 0, Owners: not null } &&
                sample.ObservedAt != default && HostAttributionSample.OwnerNames.All(sample.Owners.ContainsKey)
                ? sample : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void Trim(DateTimeOffset oldest) =>
        HostAttributionTrim.Run(path, oldest, write: trimWrite);
}
