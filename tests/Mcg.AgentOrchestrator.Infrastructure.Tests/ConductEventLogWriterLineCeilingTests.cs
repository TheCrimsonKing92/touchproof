using System.Globalization;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;

// Parallel-safe: each test owns its log directory and the writer uses a path-scoped mutex.
public sealed class ConductEventLogWriterLineCeilingTests : IDisposable
{
    private const int MaxLineBytes = 65_536;
    private const int OversizedDetailBytes = 200 * 1024;
    private const string EventKind = "line-ceiling";
    private const string GoalId = "test-goal";
    private const string Marker = " detail_truncated_bytes=";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("mcg-conduct-ceiling-");

    [Theory]
    [InlineData(false, "a")]
    [InlineData(true, "a")]
    [InlineData(false, "\U0001F680\"<\n ")]
    public void Append_OversizedDetail_WritesLongestFittingPrefix(bool required, string chunk)
    {
        var writer = CreateWriter();
        var detail = string.Concat(Enumerable.Repeat(chunk, OversizedDetailBytes / Encoding.UTF8.GetByteCount(chunk)));
        Assert.Equal(OversizedDetailBytes, Encoding.UTF8.GetByteCount(detail));

        if (required)
            Assert.True(writer.AppendRequired(EventKind, GoalId, detail));
        else
            writer.Append(EventKind, GoalId, detail);

        Assert.True(new FileInfo(writer.CurrentPath).Length <= MaxLineBytes);
        using var document = JsonDocument.Parse(Assert.Single(File.ReadLines(writer.CurrentPath)));
        var record = document.RootElement;
        Assert.Equal(EventKind, record.GetProperty("eventKind").GetString());
        Assert.Equal(GoalId, record.GetProperty("goalId").GetString());
        var writtenDetail = record.GetProperty("detail").GetString()!;
        var markerAt = writtenDetail.IndexOf(Marker, StringComparison.Ordinal);
        Assert.True(markerAt > 0);
        var prefix = writtenDetail[..markerAt];
        Assert.StartsWith(prefix, detail, StringComparison.Ordinal);

        var removedBytes = Encoding.UTF8.GetByteCount(detail.AsSpan(prefix.Length));
        Assert.Equal(FormatMarker(removedBytes), writtenDetail[markerAt..]);
        var nextScalar = Rune.GetRuneAt(detail, prefix.Length);
        var nextLength = prefix.Length + nextScalar.Utf16SequenceLength;
        var longerDetail = detail[..nextLength] + FormatMarker(removedBytes - nextScalar.Utf8SequenceLength);
        Assert.True(Encoding.UTF8.GetByteCount(SerializeLegacy(longerDetail)) > MaxLineBytes);
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(MaxLineBytes)]
    public void Append_LineWithinBudget_PreservesSerializedBytes(int lineBytes)
    {
        var writer = CreateWriter();
        const string prefix = "quoted=\"abc\"\n";
        var detail = prefix + new string('a', lineBytes - Encoding.UTF8.GetByteCount(SerializeLegacy(prefix)));
        var expected = Encoding.UTF8.GetBytes(SerializeLegacy(detail));
        Assert.Equal(lineBytes, expected.Length);

        writer.Append(EventKind, GoalId, detail);

        Assert.Equal(expected, File.ReadAllBytes(writer.CurrentPath));
    }

    [Fact]
    public void Append_OversizedNonDetailFields_WritesMarkerAlone()
    {
        var writer = CreateWriter();
        var detail = new string('a', 1_000);
        var reason = new string('r', 70_000);

        writer.AppendGoalProgress(EventKind, GoalId, detail, new(Reason: reason));

        Assert.True(new FileInfo(writer.CurrentPath).Length > MaxLineBytes);
        using var document = JsonDocument.Parse(Assert.Single(File.ReadLines(writer.CurrentPath)));
        var record = document.RootElement;
        Assert.Equal(EventKind, record.GetProperty("eventKind").GetString());
        Assert.Equal(GoalId, record.GetProperty("goalId").GetString());
        Assert.Equal(Marker + "1000", record.GetProperty("detail").GetString());
        Assert.Equal(reason, record.GetProperty("goalProgress").GetProperty("reason").GetString());
    }

    private static string FormatMarker(int removedBytes) => Marker + removedBytes.ToString(CultureInfo.InvariantCulture);

    private static string SerializeLegacy(string detail) =>
        JsonSerializer.Serialize(new ConductEventRecord(DateTimeOffset.UnixEpoch, EventKind, GoalId, detail), JsonOptions)
        + Environment.NewLine;

    private ConductEventLogWriter CreateWriter() => new(
        Path.Combine(_root.FullName, ConductEventLogWriter.CurrentFileName), utcNow: () => DateTimeOffset.UnixEpoch);

    public void Dispose() => _root.Delete(recursive: true);
}
