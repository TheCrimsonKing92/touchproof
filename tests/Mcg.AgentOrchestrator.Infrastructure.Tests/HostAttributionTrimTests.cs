using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class HostAttributionTrimTests : IDisposable
{
    private static readonly DateTimeOffset Cutoff = new(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private string Ledger => Path.Combine(_root, "samples.jsonl");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static HostAttributionSample Sample(DateTimeOffset time, int pid) =>
        new(time, pid, true, HostAttributionMeters.Zero,
            HostAttributionSample.OwnerNames.ToDictionary(name => name, _ => HostAttributionMeters.Zero));

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new HostAttributionCounterConverter(), new HostAttributionTimestampConverter() }
    };

    private static string Row(DateTimeOffset time, int pid = 1) =>
        JsonSerializer.Serialize(Sample(time, pid), Options);

    private static IEnumerable<string> Reference(IEnumerable<string> lines, DateTimeOffset cutoff)
    {
        var queue = new Queue<string>();
        const string prefix = "{\"observedAt\":\"";
        foreach (var line in lines)
        {
            if (!Recent(line))
                continue;
            if (queue.Count == 120_960)
                queue.Dequeue();
            queue.Enqueue(line);
        }
        return queue;

        bool Recent(string line)
        {
            if (!line.StartsWith(prefix, StringComparison.Ordinal))
                return HostAttributionStore.Parse(line)?.ObservedAt >= cutoff;
            var end = line.AsSpan(prefix.Length).IndexOf('"');
            if (end <= 0)
                return false;
            try
            {
                return JsonSerializer.Deserialize<DateTimeOffset>(line.AsSpan(prefix.Length - 1, end + 2)) >= cutoff;
            }
            catch (JsonException)
            {
                return false;
            }
        }
    }

    [Fact]
    public void StartupReplaysSeedAndAppendedSample()
    {
        string[] seed = [Row(Cutoff.AddTicks(-1)), Row(Cutoff, 2)];
        File.WriteAllLines(Ledger, seed);
        var sample = Sample(Cutoff.AddDays(7), 3);
        new HostAttributionStore(Ledger).Append(sample);
        var actual = SharedJsonlFile.ReadAllLines(Ledger);
        Assert.Equal(3, HostAttributionStore.Read(Ledger).Last().ConductorPid);
        Assert.Equal(Reference(seed.Append(Row(sample.ObservedAt, 3)), Cutoff), actual);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(4096)]
    public void ReplayMatchesQueueAcrossSplits(int bufferSize)
    {
        var row = Row(Cutoff);
        var reordered = "{\"version\":1," + row[1..];
        string[] lines =
        [
            Row(Cutoff.AddTicks(-1)), row, Row(Cutoff.ToOffset(TimeSpan.FromHours(-5)), 2),
            "", "broken", "{\"observedAt\":\"\"}", "{\"observedAt\":\"invalid\"}",
            "{\"observedAt\":\"bad\\\"quote\"}", "{\"observedAt\":\"" + new string('x', 9000),
            reordered, " " + Row(Cutoff.AddTicks(-1)), new string(' ', 9000) + row,
            row.Replace("\\u002B", "+", StringComparison.Ordinal),
            row.Replace("2026", "\\u0032026", StringComparison.Ordinal),
            "{\"observedAt\":\"2026-12-10T00:00:00Z\"invalid tail",
            row + new string(' ', 10000)
        ];
        File.WriteAllText(Ledger, string.Join("\r\n", lines) + "\rfoo\n" + row, Encoding.UTF8);
        using (var file = new FileStream(Ledger, FileMode.Append))
            file.WriteByte(0xff);
        var expected = Reference(SharedJsonlFile.ReadLines(Ledger), Cutoff);
        HostAttributionTrim.Run(Ledger, Cutoff, bufferSize: bufferSize);
        Assert.Equal(expected, SharedJsonlFile.ReadAllLines(Ledger));
    }

    [Fact]
    public void OverflowSkipsOnlyLeadingRecentLines()
    {
        using (var writer = new StreamWriter(Ledger))
        {
            for (var i = 0; i < 120_997; i++)
            {
                if (i % 10000 == 0)
                    writer.WriteLine("{\"observedAt\":\"2000-01-01T00:00:00Z\"}");
                writer.WriteLine("{\"observedAt\":\"2026-12-10T00:00:00Z\",\"id\":" + i + "}");
            }
        }
        var expected = Reference(SharedJsonlFile.ReadLines(Ledger), Cutoff);
        HostAttributionTrim.Run(Ledger, Cutoff);
        Assert.Equal(expected, SharedJsonlFile.ReadAllLines(Ledger));
    }

    [Fact]
    public void NoOpPreservesBytesAndWriteTime()
    {
        File.WriteAllText(Ledger, Row(Cutoff) + "\r\n" + Row(Cutoff, 2), Encoding.UTF8);
        File.SetLastWriteTimeUtc(Ledger, Cutoff.UtcDateTime.AddYears(-5));
        var modified = File.GetLastWriteTimeUtc(Ledger);
        var original = File.ReadAllBytes(Ledger);
        HostAttributionTrim.Run(Ledger, Cutoff, bufferSize: 1);
        Assert.Equal(original, File.ReadAllBytes(Ledger));
        Assert.Equal(modified, File.GetLastWriteTimeUtc(Ledger));
    }

    [Fact]
    public void InterruptedRewriteCleansTemporaryOutput()
    {
        File.WriteAllLines(Ledger, new[] { "expired", Row(Cutoff) });
        var original = File.ReadAllBytes(Ledger);
        var failure = new IOException("Interrupted copy", unchecked((int)0x80070005));
        void Interrupt(string path, Action<Stream> copy) => HostAttributionTrim.Publish(path, stream =>
        {
            copy(stream);
            Assert.InRange(stream.Length, 1L, original.LongLength - 1);
            throw failure;
        });

        Assert.Same(failure, Assert.Throws<IOException>(() => HostAttributionTrim.Run(Ledger, Cutoff, write: Interrupt)));
        Assert.Equal(original, File.ReadAllBytes(Ledger));
        Assert.Equal(new[] { Ledger }, Directory.GetFiles(_root));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AppendTrimsOrDefersWhileReaderIsOpen(bool blockReplacement)
    {
        if (blockReplacement && !OperatingSystem.IsWindows())
            return;

        var rows = Enumerable.Range(1, 10).Select(i => Row(Cutoff.AddSeconds(i - 4), i)).ToArray();
        File.WriteAllLines(Ledger, rows);
        var now = Cutoff.AddDays(7);
        var appended = rows.Append(Row(now, 11)).ToArray();
        var intact = Encoding.UTF8.GetBytes(string.Join(Environment.NewLine, appended) + Environment.NewLine);
        var blockNextWrite = blockReplacement;
        var store = new HostAttributionStore(Ledger, WriteWithReader);
        using (var reader = SharedJsonlFile.ReadLines(Ledger).GetEnumerator())
        {
            Assert.True(reader.MoveNext());
            Assert.Equal(rows[0], reader.Current);
            AssertRows(rows);
            store.Append(Sample(now, 11));
            var deferred = File.ReadAllBytes(Ledger).AsSpan().SequenceEqual(intact);
            if (blockReplacement)
                Assert.True(deferred);
            AssertRows(deferred ? appended : Reference(appended, Cutoff));
        }

        var later = now.AddHours(2);
        store.Append(Sample(later, 12));
        AssertRows(Reference(appended.Append(Row(later, 12)), later.AddDays(-7)));

        void WriteWithReader(string path, Action<Stream> copy)
        {
            // FileShare.Read would block the append itself. Hold it only for the first publication.
            using var handle = blockNextWrite
                ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
                : null;
            blockNextWrite = false;
            HostAttributionTrim.Publish(path, copy);
        }

        void AssertRows(IEnumerable<string> expected)
        {
            var lines = expected.ToArray();
            Assert.Equal(lines, SharedJsonlFile.ReadAllLines(Ledger));
            Assert.Equal(lines.Select(line => HostAttributionStore.Parse(line)!.ConductorPid),
                HostAttributionStore.Read(Ledger).Select(sample => sample.ConductorPid));
            Assert.Equal(new[] { Ledger }, Directory.GetFiles(_root));
        }
    }

    [Fact]
    public void RewriteAllocationsStayBounded()
    {
        const int mib = 1024 * 1024;
        var row = Row(Cutoff).Replace("+", "\\u002B", StringComparison.Ordinal);
        long Measure(int size)
        {
            var bytes = Encoding.UTF8.GetByteCount(row + Environment.NewLine);
            var count = (size + bytes - 1) / bytes;
            File.WriteAllLines(Ledger, Enumerable.Repeat(row, count).Prepend(Row(Cutoff.AddDays(-1))));
            Assert.True(new FileInfo(Ledger).Length >= size);
            var before = GC.GetAllocatedBytesForCurrentThread();
            HostAttributionTrim.Run(Ledger, Cutoff);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal((long)count * bytes, new FileInfo(Ledger).Length);
            return allocated;
        }

        Measure(4096);
        var small = Measure(8 * mib);
        var large = Measure(32 * mib);
        Assert.True(small < 8 * mib && large < 8 * mib && large <= small + mib,
            $"8 MiB allocated {small} bytes, 32 MiB allocated {large} bytes.");
    }
}
