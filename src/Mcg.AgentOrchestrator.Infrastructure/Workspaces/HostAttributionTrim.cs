using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class HostAttributionTrim
{
    private static ReadOnlySpan<byte> Prefix => "{\"observedAt\":\""u8;

    internal static void Run(string path, DateTimeOffset oldest,
        int bufferSize = 65536, Action<string, Action<Stream>>? write = null)
    {
        if (!File.Exists(path))
            return;

        var buffer = new char[bufferSize];
        // The prefix and a fully JSON-escaped ISO timestamp fit in this window.
        var window = new char[320];
        var bytes = new byte[Encoding.UTF8.GetMaxByteCount(window.Length)];
        long recent = 0;
        long skip = 0;
        var dropped = false;
        Scan(null);
        skip = Math.Max(0, recent - HostAttributionStore.MaxRetainedSamples);
        if (!dropped && skip == 0)
            return;

        write ??= Publish;
        write(path, stream =>
        {
            using var writer = new StreamWriter(stream, leaveOpen: true);
            Scan(writer);
        });

        void Scan(StreamWriter? writer)
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // Keep SharedJsonlFile's BOM detection and replacement of invalid input.
            using var reader = new StreamReader(file, Encoding.UTF8, detectEncodingFromByteOrderMarks: true,
                bufferSize: 65536);
            var length = 0;
            var pendingCr = false;
            var decided = false;
            var copying = false;
            StringBuilder? fallback = null;

            void Decide()
            {
                var head = window.AsSpan(0, length);
                var encoded = bytes.AsSpan(0, Encoding.UTF8.GetBytes(head, bytes));
                if (encoded.StartsWith(Prefix))
                {
                    copying = Keep(IsRecent(encoded, oldest));
                    if (copying)
                        writer!.Write(head);
                }
                else
                {
                    // Only a missing prefix requires the full sample parser.
                    fallback = new StringBuilder().Append(head);
                }
                decided = true;
            }

            void FinishLine()
            {
                if (!decided)
                    Decide();
                if (fallback != null)
                {
                    var line = fallback.ToString();
                    copying = Keep(HostAttributionStore.Parse(line)?.ObservedAt >= oldest);
                    if (copying)
                        writer!.Write(line);
                    fallback = null;
                }
                if (copying)
                    writer!.WriteLine();
                length = 0;
                decided = copying = false;
            }

            bool Keep(bool isRecent)
            {
                if (writer == null)
                {
                    if (isRecent)
                        recent++;
                    else
                        dropped = true;
                    return false;
                }
                if (!isRecent)
                    return false;
                if (skip == 0)
                    return true;
                skip--;
                return false;
            }

            int count;
            while ((count = reader.Read(buffer.AsSpan())) > 0)
            {
                var input = buffer.AsSpan(0, count);
                while (!input.IsEmpty)
                {
                    if (pendingCr)
                    {
                        pendingCr = false;
                        if (input[0] == '\n')
                        {
                            input = input[1..];
                            continue;
                        }
                    }

                    var end = input.IndexOfAny('\r', '\n');
                    var part = end < 0 ? input : input[..end];
                    if (!decided)
                    {
                        var take = Math.Min(window.Length - length, part.Length);
                        part[..take].CopyTo(window.AsSpan(length));
                        length += take;
                        part = part[take..];
                        if (length == window.Length)
                            Decide();
                    }
                    if (copying)
                        writer!.Write(part);
                    else
                        fallback?.Append(part);

                    if (end < 0)
                        break;
                    FinishLine();
                    pendingCr = input[end] == '\r';
                    input = input[(end + 1)..];
                }
            }
            if (length > 0)
                FinishLine();
        }
    }

    internal static void Publish(string path, Action<Stream> copy)
    {
        var copied = false;
        try
        {
            AtomicFile.Write(path, stream =>
            {
                copy(stream);
                copied = true;
            });
        }
        catch (IOException error) when (copied && OperatingSystem.IsWindows() &&
            (error.HResult & 0xFFFF) is 5 or 32 or 33)
        {
            // A reader can block replacement after AtomicFile's retries. The next hourly trim retries.
        }
    }

    private static bool IsRecent(ReadOnlySpan<byte> head, DateTimeOffset oldest)
    {
        var end = head[Prefix.Length..].IndexOf((byte)'"');
        if (end <= 0)
            return false;

        try
        {
            var quoted = head.Slice(Prefix.Length - 1, end + 2);
            var reader = new Utf8JsonReader(quoted);
            return reader.Read() && reader.TryGetDateTimeOffset(out var timestamp) && timestamp >= oldest;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
