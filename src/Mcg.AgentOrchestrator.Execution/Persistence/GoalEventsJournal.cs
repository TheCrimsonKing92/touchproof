using System.Text.Json;
using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

// The save projection and ordinary lifecycle writers share a cross-process file boundary.
internal static class GoalEventsJournal
{
    private sealed record Tail(long Length, long Next, HashSet<string> Deliveries);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Tail> Tails =
        new(StringComparer.OrdinalIgnoreCase);

    internal static bool Append(string path, JsonObject line)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var mutex = new Mutex(false, "McgGoalEvents-" + Path.GetFileNameWithoutExtension(path));
        try { mutex.WaitOne(); }
        catch (AbandonedMutexException) { /* Ownership transferred. Inspect the durable tail. */ }
        try
        {
            using var file = SharedJsonlFile.OpenWithShareRetry(
                path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            var key = Path.GetFullPath(path);
            var delivery = line["deliveryId"]?.GetValue<string>();
            var cursor = 0L;
            // Another process invalidates the cached tail by extending the file.
            // Replay of a previously observed batch also checks the on-disk delivery id.
            if (Tails.TryGetValue(key, out var last) && last.Length == file.Length &&
                (delivery is null || !last.Deliveries.Contains(delivery)))
            {
                cursor = last.Next;
                file.Seek(0, SeekOrigin.End);
            }
            else
            {
                var deliveries = new HashSet<string>(StringComparer.Ordinal);
                using var tailReader = new StreamReader(file, leaveOpen: true);
                while (tailReader.ReadLine() is { } existing)
                {
                    cursor++;
                    try
                    {
                        using var parsed = JsonDocument.Parse(existing);
                        var root = parsed.RootElement;
                        if (root.ValueKind != JsonValueKind.Object) continue;
                        if (root.TryGetProperty("cursor", out var value) && value.ValueKind == JsonValueKind.Number &&
                            value.TryGetInt64(out var prior))
                            cursor = Math.Max(cursor, checked(prior + 1));
                        if (root.TryGetProperty("deliveryId", out var id) && id.ValueKind == JsonValueKind.String)
                            deliveries.Add(id.GetString()!);
                    }
                    catch (JsonException) { /* Preserve positions of malformed legacy lines. */ }
                }
                last = new Tail(file.Length, cursor, deliveries);
                if (delivery is not null && deliveries.Contains(delivery)) return false;
            }
            line["cursor"] = cursor;
            if (file.Length > 0)
            {
                file.Seek(-1, SeekOrigin.End);
                if (file.ReadByte() != '\n') file.WriteByte((byte)'\n');
            }
            file.Write(System.Text.Encoding.UTF8.GetBytes(line.ToJsonString() + "\n"));
            file.Flush(true);
            if (delivery is not null) last.Deliveries.Add(delivery);
            Tails[key] = last with { Length = file.Length, Next = checked(cursor + 1) };
            return true;
        }
        finally { mutex.ReleaseMutex(); }
    }

    internal static void Deliver(string directory, ProgressEvent progressEvent, string deliveryId,
        Action<GoalLifecycleCommit>? committed = null)
    {
        var line = new JsonObject
        {
            ["timestamp"] = DateTimeOffset.UtcNow,
            ["goalId"] = progressEvent.GoalId.Value,
            ["eventType"] = ToLifecycleEventType(progressEvent.Kind),
            ["deliveryId"] = deliveryId
        };
        AddProgressFields(progressEvent, line);
        if (!Append(Path.Combine(directory, progressEvent.GoalId.Value + ".jsonl"), line) || committed is null)
            return;

        // Notify only after the durable append releases its file lock. Replay skips this callback.
        try
        {
            committed(new GoalLifecycleCommit(progressEvent.GoalId, line["eventType"]!.GetValue<string>(),
                line["timestamp"]!.GetValue<DateTimeOffset>(), progressEvent.TaskId?.Value, null,
                progressEvent.OperatorIntentApplied is not null));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Goal lifecycle notification failed for {progressEvent.GoalId}: {ex.Message}");
        }
    }

    internal static void AddProgressFields(ProgressEvent progressEvent, JsonObject obj)
    {
        obj["progressKind"] = progressEvent.Kind.ToString();
        obj["message"] = progressEvent.Message;
        obj["occurredAt"] = progressEvent.OccurredAt;
        if (progressEvent.TaskId is not null)
        {
            obj["taskId"] = progressEvent.TaskId.Value;
        }

        if (progressEvent.RequeueSkipped is { } skipped)
        {
            obj["goalId"] = skipped.GoalId;
            obj["taskId"] = skipped.TaskId;
            obj["dispatchId"] = skipped.DispatchId;
            obj["blockingEntity"] = skipped.BlockingEntity;
            if (skipped.TerminalState is not null)
            {
                obj["terminalState"] = skipped.TerminalState;
            }
            obj["reason"] = skipped.Reason;
            if (skipped.Detail is not null)
            {
                obj["detail"] = skipped.Detail;
            }
        }

        if (progressEvent.OperatorIntentApplied is { } applied)
        {
            obj["operatorIntentApplied"] = new JsonObject
            {
                ["intentId"] = applied.IntentId,
                ["verb"] = applied.Verb,
                ["taskId"] = applied.TaskId,
                ["actor"] = applied.Actor,
                ["channel"] = applied.Channel,
                ["authenticationAssurance"] = applied.AuthenticationAssurance
            };
        }
    }

    internal static string ToLifecycleEventType(ProgressKind kind) =>
        kind switch
        {
            ProgressKind.TaskDelegated => "TaskDelegated",
            ProgressKind.TaskDispatchRecorded => "TaskDispatched",
            ProgressKind.TaskCompleted => "TaskCompleted",
            ProgressKind.TaskVerificationRecorded => "TaskVerified",
            ProgressKind.HumanInputRequested => "GoalEscalated",
            ProgressKind.GoalPolicyDecision => "GoalLifecycleDecision",
            _ => kind.ToString()
        };
}
