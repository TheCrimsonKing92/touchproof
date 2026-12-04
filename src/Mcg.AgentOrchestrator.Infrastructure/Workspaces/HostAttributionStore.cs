using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class HostAttributionStore(string path)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new HostAttributionCounterConverter(), new HostAttributionTimestampConverter() }
    };
    private static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    private const int MaxRetainedSamples = 7 * 24 * 60 * 12;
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

    private static HostAttributionSample? Parse(string line)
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

    private void Trim(DateTimeOffset oldest)
    {
        var retained = new Queue<string>();
        var dropped = false;
        foreach (var line in SharedJsonlFile.ReadLines(path))
        {
            // Retention only needs the timestamp. Avoid deserializing the per-owner counters.
            if (!IsRecent(line, oldest))
            {
                dropped = true;
                continue;
            }
            if (retained.Count == MaxRetainedSamples)
            {
                retained.Dequeue();
                dropped = true;
            }
            retained.Enqueue(line);
        }

        if (!dropped)
            return;

        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllLines(temporary, retained);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static bool IsRecent(string line, DateTimeOffset oldest)
    {
        const string prefix = "{\"observedAt\":\"";
        if (!line.StartsWith(prefix, StringComparison.Ordinal))
            return Parse(line)?.ObservedAt >= oldest;
        var value = line.AsSpan(prefix.Length);
        var end = value.IndexOf('"');
        if (end <= 0)
            return false;

        try
        {
            // Decode the quoted timestamp because the JSON writer can escape the UTC offset's plus sign.
            var quotedTimestamp = line.AsSpan(prefix.Length - 1, end + 2);
            return JsonSerializer.Deserialize<DateTimeOffset>(quotedTimestamp) >= oldest;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
