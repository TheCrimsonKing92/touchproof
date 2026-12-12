using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class ConductEventLogWriter
{
    public const string CurrentFileName = "conduct-events.log";
    internal const string TickLoadCountersKind = "tick-load-counters";
    internal const string PendingEventsDirectoryName = "pending-events";
    internal const long DefaultMaxBytes = 1_048_576;
    internal const int DefaultRotatedGenerationCount = 8;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly object RequiredEventDrainGate = new();
    private static readonly ConcurrentDictionary<string, byte> MigratedLegacyPendingPaths =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly string _path;
    private readonly long _maxBytes;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Action? _beforeRequiredEventDrain;
    private readonly Action? _beforeAppendCommit;
    private readonly int _rotatedGenerationCount;
    private readonly string _requiredEventMutexName;
    private readonly ChangeStreamWriter _changes;
    private readonly object _lock = new();
    private int _recordingLossReported;
    private LandingApprovalHoldEvents? _landingApprovalHoldEvents;
    private string[]? _landingApprovalArchives;
    private long _landingApprovalOffset;

    public ConductEventLogWriter(
        string path,
        long maxBytes = DefaultMaxBytes,
        Func<DateTimeOffset>? utcNow = null,
        Action? beforeRequiredEventDrain = null,
        Action? beforeAppendCommit = null,
        int rotatedGenerationCount = DefaultRotatedGenerationCount)
    {
        _path = path;
        _maxBytes = maxBytes;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _beforeRequiredEventDrain = beforeRequiredEventDrain;
        _beforeAppendCommit = beforeAppendCommit;
        _rotatedGenerationCount = Math.Max(0, rotatedGenerationCount);
        _requiredEventMutexName = RequiredEventMutexName(path);
        _changes = new ChangeStreamWriter(Path.Combine(Path.GetDirectoryName(path) ?? ".", ChangeStreamWriter.FileName),
            _maxBytes, _rotatedGenerationCount);
        MigrateLegacyPendingEvents();
    }

    public string CurrentPath => _path;
    internal LandingApprovalHoldEvents ApprovalHolds
    {
        get
        {
            lock (_lock)
                return _landingApprovalHoldEvents ??= new(this);
        }
    }

    internal void AppendRecord(ConductorLoopFirstTickRecord record)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path) ?? ".");
            _beforeRequiredEventDrain?.Invoke();
            WithRequiredEventGate(() =>
            {
                DrainRequiredEventsUnderGate();
                _beforeAppendCommit?.Invoke();
                RotateIfNeeded();
                var line = JsonSerializer.Serialize(record, JsonOptions) + Environment.NewLine;
                AppendActiveLogLine(line);
                _changes.AppendConductLine(line);
            });
        }
    }

    public void Append(string eventKind, string? goalId, string detail, DateTimeOffset? timestamp = null)
    {
        if (eventKind is not (TickLoadCountersKind or SourceCacheSizeDiagnostics.EventKind))
        {
            AppendGoalProgress(eventKind, goalId, detail, null, timestamp);
            return;
        }

        // The path mutex serializes this advisory append with regular writes and rotation.
        // Stdout and the tick receipt carry the counters even when the shared stream is busy.
        using var crossProcessGate = new Mutex(initiallyOwned: false, _requiredEventMutexName);
        if (!AcquireRequiredEventMutex(crossProcessGate, millisecondsTimeout: 0))
            return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path) ?? ".");
            AppendActiveLogLine(Serialize(eventKind, goalId, detail, timestamp));
        }
        finally
        {
            crossProcessGate.ReleaseMutex();
        }
    }

    internal void AppendGoalProgress(string eventKind, string? goalId, string detail,
        GoalProgressEventFields? fields, DateTimeOffset? timestamp = null)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path) ?? ".");
            _beforeRequiredEventDrain?.Invoke();
            WithRequiredEventGate(() =>
            {
                DrainRequiredEventsUnderGate();
                _beforeAppendCommit?.Invoke();
                RotateIfNeeded();

                var line = Serialize(eventKind, goalId, detail, timestamp, goalProgress: fields);
                AppendActiveLogLine(line);
                _changes.AppendConductLine(line);
            });
        }
    }

    public bool AppendRequired(string eventKind, string? goalId, string detail, DateTimeOffset? timestamp = null,
        string? eventId = null) =>
        AppendRequired(eventId, () => Serialize(eventKind, goalId, detail, timestamp, eventId));

    internal bool AppendLandingApproval(string eventKind, string goalId, string detail,
        LandingApprovalEventFields fields, string eventId) =>
        AppendRequired(eventId, () => Serialize(eventKind, goalId, detail, timestamp: null,
            eventId: eventId, landingApproval: fields));

    internal void WithLandingApprovalEventGate(Action observe)
    {
        lock (_lock)
            WithRequiredEventGate(observe);
    }

    // The caller holds the gate across refresh and publication of any resulting transitions.
    internal IReadOnlyList<ConductEventRecord> ReadLandingApprovalEvents()
    {
        DrainRequiredEventsUnderGate();
        RepairExistingActiveLogTail();
        var archives = ConductEventLogGenerations.RequiredEventFiles(_path, _rotatedGenerationCount)
            .Skip(1).Reverse().ToArray();
        var events = new List<ConductEventRecord>();
        var offset = _landingApprovalOffset;
        if (_landingApprovalArchives is null || !_landingApprovalArchives.SequenceEqual(archives, StringComparer.Ordinal))
        {
            // Rotation moves any unread part of the active log into an archive.
            foreach (var path in archives)
                ReadLandingApprovalFile(path, 0, events);
            offset = 0;
        }

        _landingApprovalOffset = ReadLandingApprovalFile(_path, offset, events);
        _landingApprovalArchives = archives;
        return events;
    }

    private static long ReadLandingApprovalFile(string path, long offset, List<ConductEventRecord> events)
    {
        FileStream stream;
        try { stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (FileNotFoundException) { return 0; }
        catch (DirectoryNotFoundException) { return 0; }
        using (stream)
        using (var reader = new StreamReader(stream))
        {
            if (offset <= stream.Length)
                stream.Position = offset;
            while (reader.ReadLine() is { } line)
            {
                if (!line.Contains("\"landingApproval\"", StringComparison.Ordinal)) continue;
                try
                {
                    if (JsonSerializer.Deserialize<ConductEventRecord>(line, JsonOptions) is
                        { LandingApproval: not null, EventId: not null } record)
                        events.Add(record);
                }
                catch (JsonException) { /* Ignore an incomplete log line. */ }
            }
            return stream.Position;
        }
    }

    internal bool AppendRequired(ConductEvidenceLifecycleEvent record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return AppendRequired(record.EventId, () => JsonSerializer.Serialize(record, JsonOptions) + Environment.NewLine);
    }

    internal Exception? AppendGateProgress(string goalId, string detail)
    {
        Exception? recordingLoss = null;
        AppendRequired(null, () => Serialize("gate-progress", goalId, detail, timestamp: null),
            failure => recordingLoss = failure);
        return recordingLoss;
    }

    internal bool TryClaimRecordingLossReport() =>
        Interlocked.Exchange(ref _recordingLossReported, 1) == 0;

    private bool AppendRequired(string? eventId, Func<string> serialize, Action<Exception>? captureRecordingLoss = null)
    {
        lock (_lock)
        {
            var staged = false;
            try
            {
                _beforeRequiredEventDrain?.Invoke();
                return WithRequiredEventGate(() =>
                {
                    var directory = Path.GetDirectoryName(_path) ?? ".";
                    Directory.CreateDirectory(directory);
                    var pendingDirectory = Path.Combine(directory, PendingEventsDirectoryName);
                    Directory.CreateDirectory(pendingDirectory);
                    var pendingId = eventId is null ? Guid.NewGuid().ToString("N") :
                        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(eventId)));
                    var logName = Path.GetFileName(_path);
                    var pendingPath = Path.Combine(
                        pendingDirectory,
                        $"{logName}.pending-{pendingId}.jsonl");
                    var alreadyStaged = File.Exists(pendingPath) &&
                        TryReadPendingEvent(pendingPath, out _, out var stagedEventId) && stagedEventId == eventId;
                    if (!alreadyStaged && (eventId is null || !RequiredEventAlreadyRecorded(eventId)))
                    {
                        // A stopped writer can leave this scratch file behind. The gate gives
                        // the next writer exclusive access and the drain only reads .jsonl files.
                        var stagingPath = Path.Combine(pendingDirectory, $"{logName}.pending-stage.tmp");
                        File.WriteAllText(stagingPath, serialize());
                        File.Move(stagingPath, pendingPath, overwrite: true);
                        staged = true;
                    }

                    DrainRequiredEventsUnderGate();
                    return !File.Exists(pendingPath);
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException || captureRecordingLoss is not null)
            {
                // After staging, the drain either leaves the pending file or has already
                // appended the event. Another writer may drain it before this catch runs.
                if (!staged)
                    captureRecordingLoss?.Invoke(ex);
                return false;
            }
        }
    }

    private string Serialize(string eventKind, string? goalId, string detail, DateTimeOffset? timestamp,
        string? eventId = null, GoalProgressEventFields? goalProgress = null,
        LandingApprovalEventFields? landingApproval = null)
    {
        var record = new ConductEventRecord(
            timestamp ?? _utcNow(),
            eventKind,
            string.IsNullOrWhiteSpace(goalId) ? null : goalId,
            detail,
            ConductEventOperatorClassifier.Classify(eventKind, detail), eventId, goalProgress, landingApproval);
        return ConductEventLineCeiling.Serialize(record, JsonOptions);
    }

    private void DrainRequiredEventsUnderGate()
    {
        var directory = Path.GetDirectoryName(_path) ?? ".";
        var pendingDirectory = Path.Combine(directory, PendingEventsDirectoryName);
        if (!Directory.Exists(pendingDirectory))
        {
            return;
        }

        var pattern = $"{Path.GetFileName(_path)}.pending-*.jsonl";
        foreach (var pendingPath in Directory.GetFiles(pendingDirectory, pattern).Order(StringComparer.Ordinal))
        {
            if (!TryReadPendingEvent(pendingPath, out var line, out var eventId))
            {
                System.Diagnostics.Trace.TraceWarning($"Discarding incomplete pending conduct event '{pendingPath}'.");
                File.Delete(pendingPath);
                continue;
            }

            if (eventId is not null && RequiredEventAlreadyRecorded(eventId))
            {
                File.Delete(pendingPath);
                continue;
            }

            RotateIfNeeded();
            var payload = line + Environment.NewLine;
            AppendActiveLogLine(payload);
            _changes.AppendConductLine(payload);
            File.Delete(pendingPath);
        }
    }

    private void AppendActiveLogLine(string line)
    {
        // Keep repair and append on the same handle, which excludes direct appenders
        // that do not use the conductor mutex.
        using var stream = new FileStream(_path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        RepairActiveLogTail(stream);
        stream.Seek(0, SeekOrigin.End);
        using var writer = new StreamWriter(stream, leaveOpen: true);
        writer.Write(line);
    }

    private void RepairExistingActiveLogTail()
    {
        if (!File.Exists(_path))
            return;

        using (var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (!HasUnterminatedTail(stream))
                return;
        }

        using var streamToRepair = new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        RepairActiveLogTail(streamToRepair);
    }

    private static void RepairActiveLogTail(FileStream stream)
    {
        if (!HasUnterminatedTail(stream))
            return;

        // Search backwards only on an unterminated tail, without reading the committed rows.
        Span<byte> buffer = stackalloc byte[4096];
        var tailStart = stream.Length;
        while (tailStart > 0)
        {
            var chunk = buffer[..(int)Math.Min(tailStart, buffer.Length)];
            tailStart -= chunk.Length;
            stream.Position = tailStart;
            stream.ReadExactly(chunk);
            var newline = chunk.LastIndexOf((byte)'\n');
            if (newline < 0)
                continue;

            tailStart += newline + 1;
            break;
        }

        stream.Position = tailStart;
        using var reader = new StreamReader(stream, leaveOpen: true);
        if (TryReadConductEvent(reader.ReadToEnd(), out _))
        {
            stream.Seek(0, SeekOrigin.End);
            stream.WriteByte((byte)'\n');
        }
        else
        {
            stream.SetLength(tailStart);
        }
    }

    private static bool HasUnterminatedTail(FileStream stream)
    {
        if (stream.Length == 0)
            return false;

        stream.Position = stream.Length - 1;
        return stream.ReadByte() != '\n';
    }

    private void WithRequiredEventGate(Action action) =>
        WithRequiredEventGate(() =>
        {
            action();
            return true;
        });

    private T WithRequiredEventGate<T>(Func<T> action)
    {
        lock (RequiredEventDrainGate)
        {
            using var crossProcessGate = new Mutex(initiallyOwned: false, _requiredEventMutexName);
            AcquireRequiredEventMutex(crossProcessGate, Timeout.Infinite);
            try
            {
                return action();
            }
            finally
            {
                crossProcessGate.ReleaseMutex();
            }
        }
    }

    private static bool AcquireRequiredEventMutex(Mutex gate, int millisecondsTimeout)
    {
        try
        {
            return gate.WaitOne(millisecondsTimeout);
        }
        catch (AbandonedMutexException)
        {
            return true;
        }
    }

    internal static string RequiredEventMutexName(string path)
    {
        var normalizedPath = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows())
        {
            normalizedPath = normalizedPath.ToUpperInvariant();
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedPath)));
        return $"Mcg.AgentOrchestrator.ConductEventLog.{hash}";
    }

    private bool RequiredEventAlreadyRecorded(string eventId)
    {
        foreach (var path in ConductEventLogGenerations.RequiredEventFiles(_path, _rotatedGenerationCount))
        {
            if (!ConductEventLogGenerations.ReadFileLines(path)
                    .Any(line => TryReadConductEvent(line, out var recordedId) && recordedId == eventId))
                continue;

            if (path == _path)
                RepairExistingActiveLogTail();

            return true;
        }

        return false;
    }

    private static bool TryReadPendingEvent(string path, out string line, out string? eventId)
    {
        line = File.ReadAllText(path).TrimEnd('\r', '\n');
        eventId = null;
        return line.AsSpan().IndexOfAny('\r', '\n') < 0 && TryReadConductEvent(line, out eventId);
    }

    private static bool TryReadConductEvent(string json, out string? eventId)
    {
        eventId = null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("eventKind", out var kind) || kind.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            if (root.TryGetProperty("event_id", out var value) && value.ValueKind != JsonValueKind.Null)
            {
                if (value.ValueKind != JsonValueKind.String)
                    return false;

                eventId = value.GetString();
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private void MigrateLegacyPendingEvents()
    {
        var directory = Path.GetDirectoryName(_path) ?? ".";
        if (!Directory.Exists(directory))
        {
            return;
        }

        var normalizedPath = Path.GetFullPath(_path);
        if (!MigratedLegacyPendingPaths.TryAdd(normalizedPath, 0))
        {
            return;
        }

        try
        {
            WithRequiredEventGate(() =>
            {
                var pattern = $"{Path.GetFileName(_path)}.pending-*.jsonl";
                var legacyPaths = Directory.GetFiles(directory, pattern, SearchOption.TopDirectoryOnly);
                if (legacyPaths.Length == 0)
                {
                    return;
                }

                var pendingDirectory = Path.Combine(directory, PendingEventsDirectoryName);
                Directory.CreateDirectory(pendingDirectory);
                foreach (var legacyPath in legacyPaths)
                {
                    File.Move(legacyPath, Path.Combine(pendingDirectory, Path.GetFileName(legacyPath)));
                }
            });
        }
        catch (IOException)
        {
            MigratedLegacyPendingPaths.TryRemove(normalizedPath, out _);
        }
        catch (UnauthorizedAccessException)
        {
            MigratedLegacyPendingPaths.TryRemove(normalizedPath, out _);
        }
    }

    private void RotateIfNeeded()
    {
        // On archive failure, keep appending to the active file and retry on the next append.
        _ = LogRotation.RotateTimestamped(_path, _maxBytes, _utcNow, beforeArchive: RepairExistingActiveLogTail);
    }
}

internal sealed record ConductEventRecord(
    DateTimeOffset Timestamp,
    string EventKind,
    string? GoalId,
    string Detail,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Operator = null,
    [property: JsonPropertyName("event_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EventId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GoalProgressEventFields? GoalProgress = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LandingApprovalEventFields? LandingApproval = null);

internal sealed record ConductEvidenceLifecycleEvent(
    DateTimeOffset Timestamp,
    string EventKind,
    string GoalId,
    [property: JsonPropertyName("goal")] string Goal,
    [property: JsonPropertyName("attempt")] string Attempt,
    [property: JsonPropertyName("ordinal")] int Ordinal,
    [property: JsonPropertyName("event_id")] string EventId,
    [property: JsonPropertyName("duration_s")] object? DurationSeconds = null,
    [property: JsonPropertyName("outcome")] string? Outcome = null,
    [property: JsonPropertyName("tests_executed")] object? TestsExecuted = null,
    [property: JsonPropertyName("superseded_by")] string? SupersededBy = null,
    [property: JsonPropertyName("cause")] string? Cause = null,
    [property: JsonPropertyName("detail")] string? Detail = null,
    [property: JsonPropertyName("candidate_sha")] string? CandidateSha = null,
    [property: JsonPropertyName("policy")] string? Policy = null,
    [property: JsonPropertyName("batch_id")] string? BatchId = null,
    [property: JsonPropertyName("member_requests")] IReadOnlyList<string>? MemberRequests = null,
    [property: JsonPropertyName("request_disposition")] string? RequestDisposition = null,
    [property: JsonPropertyName("finding_round_fingerprint")] string? FindingRoundFingerprint = null,
    [property: JsonPropertyName("finding_stable_id")] string? FindingStableId = null,
    [property: JsonPropertyName("request_identity")] string? RequestIdentity = null,
    [property: JsonPropertyName("receipt_id")] string? ReceiptId = null,
    [property: JsonPropertyName("request_dispositions")] IReadOnlyList<FindingEvidenceRequestDisposition>? RequestDispositions = null);
