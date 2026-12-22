using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Xunit;

namespace Mcg.AgentOrchestrator.TestSupport;

public sealed class DotnetBuildLeaseCensusRecorder(IEnumerable<string> expectedClasses)
{
    public const string FileName = "dotnet-build-slots-lease-census.json";
    public const string CaptureFilter = "Isolation=DotnetBuildSlots";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly object sync = new();
    private readonly Dictionary<string, ClassMeasurement> classes =
        expectedClasses.ToDictionary(name => name, _ => new ClassMeasurement(), StringComparer.Ordinal);
    private int heldCount;
    private int unattributedLeaseEvents;

    public static string[] DiscoverClasses(Assembly assembly, string collection) =>
        assembly.GetTypes()
            .Where(type => type.IsClass && !type.IsAbstract &&
                type.GetCustomAttribute<CollectionAttribute>(inherit: true)?.Name == collection &&
                type.GetMethods().Any(method => method.IsDefined(typeof(FactAttribute), inherit: true)))
            .Select(type => type.FullName!)
            .Order(StringComparer.Ordinal)
            .ToArray();

    public static string? CaptureDirectory(string[] arguments)
    {
        var filterIndex = Array.IndexOf(arguments, "--filter-trait");
        if (filterIndex < 0 || filterIndex + 1 >= arguments.Length || arguments[filterIndex + 1] != CaptureFilter)
            return null;

        var resultsIndex = Array.IndexOf(arguments, "--results-directory");
        if (resultsIndex < 0 || resultsIndex + 1 >= arguments.Length)
            throw new InvalidOperationException("The lease census capture requires --results-directory.");

        return arguments[resultsIndex + 1];
    }

    public void MarkExecuted(string? className)
    {
        lock (sync)
        {
            if (className is not null && classes.TryGetValue(className, out var measurement))
                measurement.Executed = true;
        }
    }

    public void RecordLease(string? className, bool acquired, int held)
    {
        lock (sync)
        {
            if (string.IsNullOrWhiteSpace(className) || held != heldCount + (acquired ? 1 : -1))
            {
                unattributedLeaseEvents++;
            }
            // The trait filter also runs classes outside the census collection. Their leases
            // contribute to the process count without producing a census row.
            else if (classes.TryGetValue(className, out var measurement))
            {
                measurement.TookLease |= acquired;
                measurement.PeakHeldLeases = Math.Max(measurement.PeakHeldLeases, held);
            }

            heldCount = held;
        }
    }

    public bool WriteCapture(string resultsDirectory, string? captureHead, int observerFailures)
    {
        var unexecuted = classes.Where(entry => !entry.Value.Executed)
            .Select(entry => entry.Key).Order(StringComparer.Ordinal).ToArray();
        var complete = classes.Count > 0 && unexecuted.Length == 0 && heldCount == 0 &&
            unattributedLeaseEvents == 0 && observerFailures == 0 && !string.IsNullOrWhiteSpace(captureHead);
        var capture = new Capture(
            new CaptureMetadata(nameof(DotnetBuildLeaseCensusRecorder), complete ? "complete" : "incomplete",
                DateTimeOffset.UtcNow, CaptureFilter, captureHead, unattributedLeaseEvents, observerFailures,
                heldCount, unexecuted),
            classes.OrderBy(entry => entry.Key, StringComparer.Ordinal)
                .Select(entry => new ClassRecord(entry.Key, entry.Value.TookLease, entry.Value.PeakHeldLeases))
                .ToArray());

        var destination = Path.Combine(resultsDirectory, FileName);
        var temporary = destination + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(capture, JsonOptions) + "\n");
        File.Move(temporary, destination);
        return complete;
    }

    public static Capture ReadCapture(string json) =>
        JsonSerializer.Deserialize<Capture>(json, JsonOptions) ??
        throw new JsonException("The lease census document is null.");

    public sealed record Capture(
        [property: JsonRequired] CaptureMetadata Metadata,
        [property: JsonRequired] ClassRecord[] Classes);

    public sealed record CaptureMetadata(
        [property: JsonRequired] string Source,
        [property: JsonRequired] string Status,
        [property: JsonRequired] DateTimeOffset CapturedAtUtc,
        [property: JsonRequired] string CaptureFilter,
        [property: JsonRequired] string? CaptureHead,
        [property: JsonRequired] int UnattributedLeaseEvents,
        [property: JsonRequired] int ObserverFailures,
        [property: JsonRequired] int OutstandingLeases,
        [property: JsonRequired] string[] UnexecutedClasses);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record ClassRecord(
        [property: JsonRequired] string ClassName,
        [property: JsonRequired] bool TookLease,
        [property: JsonRequired] int PeakHeldLeases);

    private sealed class ClassMeasurement
    {
        internal bool Executed { get; set; }
        internal bool TookLease { get; set; }
        internal int PeakHeldLeases { get; set; }
    }
}
