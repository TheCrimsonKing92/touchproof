using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ConductorTickPassRecovery
{
    internal static int Recover(string path, Action<string> append)
    {
        var ends = new HashSet<Guid>();
        var pending = new Dictionary<Guid, (int Tick, string Owner)>();
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            foreach (var line in ReverseLines(stream))
            {
                if (!TryRead(line, out var id, out var tick, out var end, out var owner)) continue;
                if (end)
                {
                    pending.Remove(id);
                    ends.Add(id);
                }
                else if (!ends.Remove(id))
                    pending.TryAdd(id, (tick, owner));
            }

            // A duplicate open older than an already paired record may have
            // re-entered pending. Only recheck the exceptional unmatched case.
            if (pending.Count > 0)
            {
                stream.Position = 0;
                using var reader = new StreamReader(stream);
                while (pending.Count > 0 && reader.ReadLine() is { } line)
                    if (TryRead(line, out var id, out _, out var end, out _) && end) pending.Remove(id);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A partial scan cannot establish that an open is unmatched.
            Console.Error.WriteLine("Tick pass recovery failed: {0}", error.Message);
            return 0;
        }

        var recovered = 0;
        foreach (var (id, pass) in pending)
        {
            // The incumbent can still be waiting for this successor's LOOP_START.
            if (HasLiveForeignWriter(pass.Owner)) continue;
            append($"{ConductorTickPassLifecycle.EndEvent} pass={id:N} tick={pass.Tick} mode=aborted reason=incomplete source=recovery steps=none");
            recovered++;
        }
        return recovered;
    }

    private static bool HasLiveForeignWriter(string owner)
    {
        var fields = owner.Split(' ');
        if (!fields[0].StartsWith("pid=", StringComparison.Ordinal) ||
            !int.TryParse(fields[0].AsSpan(4), out var pid) || pid == Environment.ProcessId) return false;

        DateTimeOffset? started = null;
        if (fields.Length > 1 && fields[1].StartsWith("started=", StringComparison.Ordinal) &&
            long.TryParse(fields[1].AsSpan(8), out var ticks) && ticks > 0 && ticks <= DateTime.MaxValue.Ticks)
            started = new DateTimeOffset(ticks, TimeSpan.Zero);
        return ProcessLivenessProbe.Probe(pid, started) != ProcessLiveness.Exited;
    }

    private static bool TryRead(string line, out Guid id, out int tick, out bool end, out string owner)
    {
        owner = "";
        id = default;
        tick = 0;
        end = false;
        if (!line.Contains("TICK_PASS_", StringComparison.Ordinal)) return false;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("eventKind", out var kind) || kind.ValueKind != JsonValueKind.String || !kind.ValueEquals("tick-pass") ||
                !root.TryGetProperty("detail", out var detail) || detail.ValueKind != JsonValueKind.String)
                return false;
            var fields = detail.GetString()!.Split(' ', 4);
            if (fields.Length < 3 || !fields[1].StartsWith("pass=", StringComparison.Ordinal) ||
                !Guid.TryParseExact(fields[1].AsSpan(5), "N", out id) ||
                !fields[2].StartsWith("tick=", StringComparison.Ordinal) ||
                !int.TryParse(fields[2].AsSpan(5), out tick) || tick < 1) return false;
            end = fields[0] == ConductorTickPassLifecycle.EndEvent;
            if (!end && fields.Length == 4) owner = fields[3];
            return end || fields[0] == ConductorTickPassLifecycle.OpenEvent;
        }
        catch (JsonException) { return false; }
    }

    // Decode only after joining fragments so UTF-8 characters may cross block boundaries.
    private static IEnumerable<string> ReverseLines(FileStream stream)
    {
        var buffer = new byte[65536];
        var remaining = stream.Length;
        using var fragments = new MemoryStream();
        while (remaining > 0)
        {
            var count = (int)Math.Min(remaining, buffer.Length);
            remaining -= count;
            stream.Position = remaining;
            stream.ReadExactly(buffer, 0, count);
            for (var i = count - 1; i >= 0; i--)
            {
                if (buffer[i] != (byte)'\n')
                {
                    fragments.WriteByte(buffer[i]);
                    continue;
                }
                if (fragments.Length > 0) yield return Decode();
            }
        }
        if (fragments.Length > 0) yield return Decode().TrimStart('\uFEFF');

        string Decode()
        {
            var bytes = fragments.GetBuffer();
            var length = (int)fragments.Length;
            Array.Reverse(bytes, 0, length);
            fragments.SetLength(0);
            return Encoding.UTF8.GetString(bytes, 0, length);
        }
    }
}
