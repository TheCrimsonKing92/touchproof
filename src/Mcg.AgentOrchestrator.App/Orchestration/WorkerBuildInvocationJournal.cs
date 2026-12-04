using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class WorkerBuildInvocationJournal(string statePath, string executionDirectory, GoalId goalId, TaskId taskId)
{
    private const int FormatVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    // Tenants and other state stores can share an execution directory.
    private readonly string _directory = Path.GetFullPath(Path.Combine(executionDirectory, ".orchestrator",
        "worker-build-journals", PathKey(statePath), PathSegment(goalId.Value), PathSegment(taskId.Value)));

    internal T WithTaskLock<T>(Func<T> action)
    {
        using var mutex = new Mutex(false,
            (OperatingSystem.IsWindows() ? "Global\\" : "") + "mcg-worker-build-journal-" + PathKey(_directory));
        try { mutex.WaitOne(); }
        catch (AbandonedMutexException) { /* The next append recovers any incomplete frame. */ }
        try { return action(); }
        finally { mutex.ReleaseMutex(); }
    }

    // The sequence prefix preserves admission order even if a file's first frame is corrupt.
    internal string Start(WorkerBuildInvocation invocation)
    {
        Directory.CreateDirectory(_directory);
        var sequence = checked(Files().Select(path => Sequence(path)).DefaultIfEmpty().Max() + 1);
        var path = Path.Combine(_directory, sequence.ToString("D20", CultureInfo.InvariantCulture) + "-" +
            PathSegment(invocation.Id) + ".jsonl");
        Append(path, invocation, expectedVersion: null);
        return path;
    }

    // Callers hold the task lock across admission or an append.
    internal static void Append(string path, WorkerBuildInvocation invocation, int? expectedVersion)
    {
        var body = JsonSerializer.Serialize(new { format = FormatVersion, expectedVersion, invocation }, JsonOptions);
        var checksum = Checksum(body);
        using var line = new MemoryStream();
        using (var json = new Utf8JsonWriter(line))
        {
            json.WriteStartObject();
            json.WritePropertyName("body");
            json.WriteRawValue(body, skipInputValidation: true);
            json.WriteString("checksum", checksum);
            json.WriteEndObject();
            json.Flush();
        }
        using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        var end = stream.Length;
        while (end > 0)
        {
            stream.Position = end - 1;
            if (stream.ReadByte() == '\n') break;
            end--;
        }
        if (end != stream.Length) stream.SetLength(end);
        stream.Position = end;
        stream.Write(line.GetBuffer().AsSpan(0, (int)line.Length));
        stream.WriteByte((byte)'\n');
        stream.Flush(flushToDisk: true);
    }

    internal IEnumerable<string> Files()
    {
        try { return Directory.GetFiles(_directory, "*.jsonl").Order(StringComparer.Ordinal); }
        catch (DirectoryNotFoundException) { return []; }
    }

    internal IReadOnlyList<WorkerBuildInvocation> ReadLatest() =>
        Files().Select(path => Read(path).LastOrDefault().Invocation).OfType<WorkerBuildInvocation>().ToArray();

    internal IEnumerable<(WorkerBuildInvocation Invocation, int? ExpectedVersion)> Read(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        _ = Sequence(path);
        WorkerBuildInvocation? previous = null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var frame = new MemoryStream();
        for (var b = stream.ReadByte(); b >= 0; b = stream.ReadByte())
        {
            if (b != '\n')
            {
                frame.WriteByte((byte)b);
                continue;
            }
            var (invocation, expected) = Decode(frame, path);
            if (invocation.Id != name[21..] || invocation.GoalId != goalId.Value || invocation.TaskId != taskId.Value)
                throw new UnauthorizedAccessException($"Worker build journal identity mismatch: {path}");
            if (previous?.Version != expected || invocation.Version != (expected ?? 0) + 1)
                throw new InvalidOperationException($"Worker build journal lost expected-version authority: {path}");
            if (previous is null) invocation.RequireValid();
            else previous.RequireSuccessor(invocation);
            previous = invocation;
            frame.SetLength(0);
            yield return (invocation, expected);
        }
        // An unterminated frame was never committed.
    }

    private static (WorkerBuildInvocation, int?) Decode(MemoryStream frame, string path)
    {
        try
        {
            using var document = JsonDocument.Parse(frame.GetBuffer().AsMemory(0, (int)frame.Length));
            var body = document.RootElement.GetProperty("body");
            if (document.RootElement.GetProperty("checksum").GetString() != Checksum(body.GetRawText()))
                throw new InvalidDataException($"Worker build journal checksum mismatch: {path}");
            if (body.GetProperty("format").GetInt32() != FormatVersion)
                throw new InvalidDataException($"Unsupported worker build journal format: {path}");
            var expected = body.GetProperty("expectedVersion");
            var invocation = body.GetProperty("invocation").Deserialize<WorkerBuildInvocation>(JsonOptions)
                ?? throw new JsonException("Missing invocation.");
            return (invocation, expected.ValueKind == JsonValueKind.Null ? null : expected.GetInt32());
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException($"Malformed worker build journal record: {path}", error);
        }
    }

    internal static bool SameValue(WorkerBuildInvocation left, WorkerBuildInvocation right) =>
        JsonSerializer.Serialize(left, JsonOptions) == JsonSerializer.Serialize(right, JsonOptions);

    private static string Checksum(string body) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body)));

    private static string PathKey(string path)
    {
        var fullPath = Path.GetFullPath(path);
        return Checksum(OperatingSystem.IsWindows() ? fullPath.ToUpperInvariant() : fullPath);
    }

    private static long Sequence(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        if (name.Length <= 21 || name[20] != '-' ||
            !long.TryParse(name.AsSpan(0, 20), NumberStyles.None, CultureInfo.InvariantCulture, out var sequence) || sequence < 1)
            throw new InvalidDataException($"Invalid worker build journal filename: {path}");
        return sequence;
    }

    private static string PathSegment(string value) =>
        value.Length > 0 && value is not "." and not ".." && value == Path.GetFileName(value) &&
        value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            ? value : throw new ArgumentException("Invalid worker build journal identity.", nameof(value));
}
