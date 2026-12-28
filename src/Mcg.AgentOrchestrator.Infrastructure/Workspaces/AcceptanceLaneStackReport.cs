using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mcg.AgentOrchestrator.Infrastructure;

public sealed partial record AcceptanceCheckResult
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AcceptanceLaneTimeoutStacks? TimeoutStackCapture { get; init; }
}

public sealed record AcceptanceLaneTimeoutStacks(
    string? UnavailableReason, IReadOnlyList<AcceptanceLaneProcessStacks> Processes, bool Truncated = false)
{
    public TimeSpan Elapsed { get; init; }
}

public sealed record AcceptanceLaneProcessStacks(
    int ProcessId, DateTimeOffset StartedAt, string Status, string? StackPath = null,
    int? ManagedThreadCount = null, int? TestThreadCount = null,
    IReadOnlyList<AcceptanceLaneTestThread>? Threads = null, bool Truncated = false,
    bool LocalHeapCaptured = false)
{
    public int DisplayedThreadCount => Threads?.Count ?? 0;
}

public sealed record AcceptanceLaneTestThread(
    string ThreadId, string TestMethod, IReadOnlyList<string> Frames, bool Truncated);

internal static class AcceptanceLaneStackReport
{
    internal const int RecordByteLimit = 64 * 1024;
    internal const int LaneThreadLimit = 32;
    private const int ThreadFrameLimit = 16;
    private const int TextLimit = 768;

    internal static AcceptanceLaneProcessStacks Parse(
        AcceptanceLaneProcessStacks process, string report, bool incomplete, int threadLimit, CancellationToken stop)
    {
        var displayed = new List<AcceptanceLaneTestThread>();
        var frames = new List<string>();
        var managedThreads = 0;
        var testThreads = 0;
        string? threadId = null;
        using var reader = new StringReader(report);
        while (reader.ReadLine() is { } line)
        {
            stop.ThrowIfCancellationRequested();
            line = line.Trim();
            if (IsThreadHeader(line))
            {
                EndThread();
                threadId = line[8..^2];
                managedThreads++;
                frames.Clear();
            }
            else if (threadId is not null && IsFrame(line))
            {
                frames.Add(line);
            }
        }
        // The last thread may be split at the stdout limit.
        if (!incomplete) EndThread();

        return process with
        {
            Status = managedThreads == 0 ? "analysis-failed" : incomplete ? "analysis-incomplete" : "captured",
            ManagedThreadCount = incomplete || managedThreads == 0 ? null : managedThreads,
            TestThreadCount = incomplete || managedThreads == 0 ? null : testThreads,
            Threads = displayed.ToArray(),
            Truncated = incomplete || displayed.Count < testThreads || displayed.Any(thread => thread.Truncated)
        };

        void EndThread()
        {
            if (threadId is null || FindTestFrame(frames) is not { } match) return;
            var (index, classOnly) = match;
            testThreads++;
            if (displayed.Count >= threadLimit) return;

            var test = frames[index];
            var selected = frames.Take(Math.Min(index + 1, ThreadFrameLimit - 1)).ToList();
            if (index >= selected.Count) selected.Add(test);
            var method = classOnly ? TestClass(test) : TestMethod(test);
            var truncated = index + 1 > selected.Count || method.Length > TextLimit || selected.Any(frame => frame.Length > TextLimit);
            displayed.Add(new(threadId, Bound(method), selected.Select(Bound).ToArray(), truncated));
        }
    }

    private static bool IsFrame(string line) => line == "[Native Frames]" ||
        (!line.StartsWith('#') && line.IndexOf('!') > 0 && !char.IsWhiteSpace(line[0]));

    private static bool IsThreadHeader(string line) =>
        line.StartsWith("Thread (", StringComparison.Ordinal) && line.EndsWith("):", StringComparison.Ordinal);

    internal static string StackText(string output, bool truncated, CancellationToken stop)
    {
        using var reader = new StringReader(output);
        var text = new StringBuilder();
        var inThread = false;
        while (reader.ReadLine() is { } line)
        {
            stop.ThrowIfCancellationRequested();
            line = line.Trim();
            if (IsThreadHeader(line))
            {
                inThread = true;
                text.AppendLine(line);
            }
            else if (inThread && IsFrame(line)) text.Append("  ").AppendLine(line);
        }
        if (inThread && truncated) text.AppendLine("# Output truncated");
        return text.ToString();
    }

    private static (int Index, bool ClassOnly)? FindTestFrame(IReadOnlyList<string> frames)
    {
        int? application = null;
        int? innermostTest = null;
        var outermostManaged = -1;
        for (var i = 0; i < frames.Count; i++)
        {
            var frame = frames[i];
            if (frame == "[Native Frames]") continue;
            outermostManaged = i;
            var module = frame.AsSpan(0, frame.IndexOf('!'));
            if (IsTestInvoker(module, frame)) return application is int index ? (index, false) : null;
            if (!IsFramework(module)) application = i;
            if (innermostTest is null)
            {
                if (module.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) module = module[..^4];
                if (module.EndsWith(".Tests", StringComparison.Ordinal))
                    innermostTest = i;
            }
        }
        // The outermost managed frame can be the test host entry point even when no test is active.
        return innermostTest is int fallback && fallback < outermostManaged ? (fallback, true) : null;
    }

    private static string TestClass(string frame)
    {
        var member = frame.AsSpan(frame.IndexOf('!') + 1);
        var signature = member.IndexOf('(');
        if (signature >= 0) member = member[..signature];
        var separator = member.IndexOf('+');
        if (separator < 0) separator = member.LastIndexOf('.');
        var type = separator < 0 ? member : member[..separator];
        var generic = type.IndexOf('`');
        return (generic >= 0 ? type[..generic] : type).ToString();
    }

    private static bool IsTestInvoker(ReadOnlySpan<char> module, string frame) =>
        (module.StartsWith("xunit", StringComparison.OrdinalIgnoreCase) &&
            (frame.Contains("TestRunner", StringComparison.Ordinal) ||
             frame.Contains("TestInvoker", StringComparison.Ordinal) ||
             frame.Contains("TestMethodRunner", StringComparison.Ordinal))) ||
        module.StartsWith("nunit.framework", StringComparison.OrdinalIgnoreCase) && frame.Contains("TestMethodCommand", StringComparison.Ordinal) ||
        module.StartsWith("Microsoft.VisualStudio.TestPlatform.MSTest", StringComparison.OrdinalIgnoreCase) &&
            frame.Contains("TestMethodInfo", StringComparison.Ordinal);

    private static bool IsFramework(ReadOnlySpan<char> module) =>
        module is "System" or "netstandard" or "mscorlib" ||
        module.StartsWith("System.", StringComparison.Ordinal) ||
        module.StartsWith("Microsoft.Testing.", StringComparison.Ordinal) ||
        module.StartsWith("Microsoft.TestPlatform.", StringComparison.Ordinal) ||
        module.StartsWith("Microsoft.VisualStudio.TestPlatform.", StringComparison.Ordinal) ||
        module.StartsWith("xunit", StringComparison.OrdinalIgnoreCase) ||
        module.StartsWith("nunit", StringComparison.OrdinalIgnoreCase);

    private static string TestMethod(string frame)
    {
        var method = frame[(frame.IndexOf('!') + 1)..];
        var signature = method.IndexOf('(');
        if (signature >= 0) method = method[..signature];
        if (!method.EndsWith(".MoveNext", StringComparison.Ordinal)) return method;
        var opening = method.LastIndexOf('<');
        var closing = method.LastIndexOf(">d__", StringComparison.Ordinal);
        return opening > 0 && closing > opening
            ? method[..opening].TrimEnd('+', '.') + "." + method[(opening + 1)..closing]
            : method;
    }

    private static string Bound(string text) => text.Length <= TextLimit ? text : text[..TextLimit];

    internal static AcceptanceLaneTimeoutStacks BoundRecord(AcceptanceLaneTimeoutStacks result)
    {
        // Leave room for the timeout label and for a reason added at the outer deadline.
        const int limit = RecordByteLimit - 256;
        var processes = result.Processes.ToArray();
        while (JsonSerializer.SerializeToUtf8Bytes(result).Length > limit)
        {
            var index = Array.FindLastIndex(processes, process => process.DisplayedThreadCount > 0);
            if (index >= 0)
            {
                var process = processes[index];
                processes[index] = process with { Threads = process.Threads!.Take(process.DisplayedThreadCount - 1).ToArray(), Truncated = true };
            }
            else
            {
                processes = processes[..^1];
            }
            result = result with { Processes = processes, Truncated = true };
        }
        return result;
    }
}
