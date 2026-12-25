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
    private const int MaxTailLookupBytes = 65_536;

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
    private readonly string _trackedAppendPath;
    private readonly string _trackedPendingPrefix;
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
        var pendingDirectory = Path.Combine(Path.GetDirectoryName(path) ?? ".", PendingEventsDirectoryName);
        var logName = Path.GetFileName(path);
        _trackedAppendPath = Path.Combine(pendingDirectory, $"{logName}.tracked-append.json");
        _trackedPendingPrefix = $"{logName}.pending-tracked-";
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
            RecoverTrackedAppend();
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

    // The producer keeps this delivery across retries. Once staged, the pending file owns
    // delivery and its disappearance acknowledges a drain, even by another writer.
    internal sealed class TrackedRequiredEvent(string id)
    {
        internal string Id { get; } = id;
        internal bool IsStaged { get; set; }
    }

    internal bool AppendTrackedRequired(TrackedRequiredEvent delivery, string eventKind, string detail,
        DateTimeOffset timestamp)
    {
        lock (_lock)
        {
            try
            {
                _beforeRequiredEventDrain?.Invoke();
                return WithRequiredEventGate(() =>
                {
                    RecoverTrackedAppend();
                    var pendingDirectory = Path.GetDirectoryName(_trackedAppendPath)!;
                    var pendingId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(delivery.Id)));
                    var pendingPath = Path.Combine(pendingDirectory, $"{_trackedPendingPrefix}{pendingId}.jsonl");
                    if (!delivery.IsStaged)
                    {
                        Directory.CreateDirectory(pendingDirectory);
                        StageRequiredEvent(pendingPath, Serialize(eventKind, null, detail, timestamp, delivery.Id));
                        delivery.IsStaged = true;
                    }

                    if (TryReadTrackedPending(pendingPath, out var line, out var stagedId))
                    {
                        if (stagedId != delivery.Id)
                            throw new IOException($"Invalid tracked conduct event '{pendingPath}'.");

                        AppendTrackedPending(pendingPath, line);
                    }
                    return true;
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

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
                        StageRequiredEvent(pendingPath, serialize());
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
        if (record.Operator == ConductEventOperatorClassifier.Decision && goalProgress is null &&
            DecisionEventContext.From(eventKind, detail) is { } context)
        {
            // Optional evidence must never consume bytes previously available to the detail.
            var enriched = record with { DecisionContext = context };
            var line = ConductEventLineCeiling.Serialize(enriched, JsonOptions);
            if (line == JsonSerializer.Serialize(enriched, JsonOptions) + Environment.NewLine)
                return line;
        }
        return ConductEventLineCeiling.Serialize(record, JsonOptions);
    }

    private void DrainRequiredEventsUnderGate()
    {
        RecoverTrackedAppend();
        var directory = Path.GetDirectoryName(_path) ?? ".";
        var pendingDirectory = Path.Combine(directory, PendingEventsDirectoryName);
        if (!Directory.Exists(pendingDirectory))
        {
            return;
        }

        var pattern = $"{Path.GetFileName(_path)}.pending-*.jsonl";
        foreach (var pendingPath in Directory.GetFiles(pendingDirectory, pattern).Order(StringComparer.Ordinal))
        {
            if (Path.GetFileName(pendingPath).StartsWith(_trackedPendingPrefix, StringComparison.OrdinalIgnoreCase))
            {
                if (TryReadTrackedPending(pendingPath, out var trackedLine, out _))
                    AppendTrackedPending(pendingPath, trackedLine);
                continue;
            }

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

    private void StageRequiredEvent(string pendingPath, string line)
    {
        // The gate gives the next writer exclusive access to scratch files left by a stopped writer.
        var stagingPath = Path.Combine(Path.GetDirectoryName(pendingPath)!, $"{Path.GetFileName(_path)}.pending-stage.tmp");
        File.WriteAllText(stagingPath, line);
        File.Move(stagingPath, pendingPath, overwrite: true);
    }

    private void AppendTrackedPending(string pendingPath, string line)
    {
        RotateIfNeeded();
        using (var stream = new FileStream(_path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read))
        {
            RepairActiveLogTail(stream);
            var intent = new TrackedAppend(Path.GetFileName(pendingPath), stream.Length);
            var stagingPath = _trackedAppendPath + ".tmp";
            File.WriteAllText(stagingPath, JsonSerializer.Serialize(intent, JsonOptions));
            File.Move(stagingPath, _trackedAppendPath);
            stream.Position = intent.Offset;
            stream.Write(Encoding.UTF8.GetBytes(line + Environment.NewLine));
            stream.Flush(flushToDisk: true);
        }
        _changes.AppendConductLine(line);
        FinishTrackedAppend(pendingPath);
    }

    private void RecoverTrackedAppend()
    {
        // All writer paths settle this one outstanding append before appending or rotating.
        // Its offset identifies the only bytes that can belong to the interrupted append.
        string journal;
        try { journal = File.ReadAllText(_trackedAppendPath); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }

        var intent = JsonSerializer.Deserialize<TrackedAppend>(journal, JsonOptions);
        if (intent is not { PendingFileName: { } pendingName, Offset: >= 0 } ||
            pendingName != Path.GetFileName(pendingName) ||
            !pendingName.StartsWith(_trackedPendingPrefix, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"Invalid tracked append intent '{_trackedAppendPath}'.");

        var pendingPath = Path.Combine(Path.GetDirectoryName(_trackedAppendPath)!, pendingName);
        if (TryReadTrackedPending(pendingPath, out var line, out _))
        {
            var payload = Encoding.UTF8.GetBytes(line + Environment.NewLine);
            var completed = false;
            using (var stream = new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            {
                if (stream.Length < intent.Offset)
                    throw new IOException($"Conduct log ends before tracked append offset {intent.Offset}.");

                stream.Position = intent.Offset;
                var existing = new byte[(int)Math.Min(payload.Length, stream.Length - intent.Offset)];
                stream.ReadExactly(existing);
                if (!existing.AsSpan().SequenceEqual(payload.AsSpan(0, existing.Length)))
                    throw new IOException($"Conduct log changed at tracked append offset {intent.Offset}.");

                if (existing.Length < payload.Length)
                {
                    stream.Write(payload.AsSpan(existing.Length));
                    completed = true;
                }
                stream.Flush(flushToDisk: true);
            }
            if (completed)
                _changes.AppendConductLine(line);
        }
        FinishTrackedAppend(pendingPath);
    }

    private void FinishTrackedAppend(string pendingPath)
    {
        File.Delete(pendingPath);
        File.Delete(_trackedAppendPath);
    }

    private static bool TryReadTrackedPending(string path, out string line, out string? eventId)
    {
        try
        {
            if (TryReadPendingEvent(path, out line, out eventId) && eventId is not null)
                return true;
            throw new IOException($"Invalid tracked conduct event '{path}'.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        line = string.Empty;
        eventId = null;
        return false;
    }

    private sealed record TrackedAppend(string PendingFileName, long Offset);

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
        if (TryReadConductEvent(Encoding.UTF8.GetString(tail), out _))
            stream.WriteByte((byte)'\n');
        else
            stream.SetLength(offset + separator + 1);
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
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LandingApprovalEventFields? LandingApproval = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DecisionEventContext? DecisionContext = null);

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
