using System.Text;

namespace Mcg.AgentOrchestrator.Core;

public static class ActiveJsonlLogAppender
{
    private const int MaxTailLookupBytes = 65_536;
    private const int RetryDelayMilliseconds = 25;

    // The caller supplies the line ending. Repair and write share one handle to exclude other writers.
    public static void AppendLine(string path, string line, Func<string, bool> isCompleteEvent) =>
        AppendLine(path, line, isCompleteEvent, retryObserver: null);

    internal static void AppendLine(
        string path, string line, Func<string, bool> isCompleteEvent, Action<int>? retryObserver)
    {
        using var stream = OpenActiveLog(path, retryObserver);
        RepairTail(stream, isCompleteEvent);
        stream.Seek(0, SeekOrigin.End);
        using var writer = new StreamWriter(stream, leaveOpen: true);
        writer.Write(line);
    }

    private static FileStream OpenActiveLog(string path, Action<int>? retryObserver)
    {
        for (var retry = 0; ; retry++)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33 &&
                                         retry < SharedJsonlFile.MaximumShareViolationRetries)
            {
                var retryNumber = retry + 1;
                retryObserver?.Invoke(retryNumber);
                Thread.Sleep(RetryDelayMilliseconds * retryNumber);
            }
        }
    }

    public static void RepairTail(FileStream stream, Func<string, bool> isCompleteEvent)
    {
        if (!HasUnterminatedTail(stream))
            return;

        var length = stream.Length;
        var suffix = new byte[(int)Math.Min(length, MaxTailLookupBytes)];
        var offset = length - suffix.Length;
        stream.Position = offset;
        stream.ReadExactly(suffix);
        var separator = suffix.AsSpan().LastIndexOf((byte)'\n');
        if (separator < 0 && offset > 0)
        {
            // The boundary is outside the lookup window. Keep the bytes of a possible
            // legacy oversized event, and give the next event its own line.
            stream.WriteByte((byte)'\n');
            return;
        }

        var tail = suffix.AsSpan(separator + 1);
        if (tail.StartsWith(Encoding.UTF8.Preamble))
            tail = tail[Encoding.UTF8.Preamble.Length..];
        if (isCompleteEvent(Encoding.UTF8.GetString(tail)))
            stream.WriteByte((byte)'\n');
        else
            stream.SetLength(offset + separator + 1);
    }

    public static bool HasUnterminatedTail(FileStream stream)
    {
        if (stream.Length == 0)
            return false;

        stream.Position = stream.Length - 1;
        return stream.ReadByte() != '\n';
    }
}
